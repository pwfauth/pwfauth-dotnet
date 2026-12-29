using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PWFAuth
{
    /// <summary>
    /// Client for the PWF Auth API: activate a license, keep a session alive under the
    /// owner's kill switch, pull remote content, and check for updates.
    /// </summary>
    /// <remarks>
    /// Create one instance per application and keep it alive — it owns an
    /// <see cref="HttpClient"/> and the session state. Every method is thread-safe to
    /// call, but a session is single-holder by design.
    /// </remarks>
    /// <example>
    /// <code>
    /// var client = new PwfClient("your-64-char-app-secret");
    /// client.SessionEnded += (s, e) => { MessageBox.Show(e.Message); Application.Exit(); };
    ///
    /// var login = await client.LoginAsync("XXXXX-XXXXX-XXXXX-XXXXX");
    /// if (!login.Success) { MessageBox.Show(login.Message); return; }
    /// client.StartHeartbeat();   // on the UI thread, so SessionEnded is raised there too
    /// </code>
    /// </example>
    public sealed class PwfClient : IDisposable
    {
        // Sent on every request, e.g. "PWFAuth-dotnet/1.3.0 (+https://pwfauth.com)".
        private static readonly string UserAgent = BuildUserAgent();

        private const string DefaultResetReason = "Reset from app";
        private const int MaxResetReasonLength = 255;

        private const int TooManyRequests = 429;
        // 1.11.1: the most a reply may weigh. Every reply is a few KB; a protected file is base64 inside the sealed
        // reply, which is base64 again, so the 10 MB the server keeps at most comes to about 18 MB. The C++ client's
        // limits
        private const long MaxReplyBytes = 4 * 1024 * 1024;
        private const string ResourcePath = "/api/auth/resource.php";
        private const long MaxResourceReplyBytes = 24 * 1024 * 1024;
        private const string TooLargeMessage = "The license server's reply is too large, so it cannot be trusted";
        private const string CryptoErrorCode = "CRYPTO_ERROR";   // the server could not verify the request
        private const string NetworkLostMessage =
            "Cannot reach the license server. Please check your connection and sign in again.";
        private const string ClockSkewMessage =
            "Cannot verify your license because this computer's date and time are wrong. Correct them and sign in again.";

        private readonly PwfClientOptions _options;
        private readonly CryptoEnvelope _crypto;
        private readonly HttpClient _http;
        private readonly bool _ownsHttpClient;
        private readonly string _baseUrl;
        // 1.6.0: the same license server under a second name, used only when pwfauth.com gives
        // no reply at all (some networks block the name: Etisalat in the UAE answers "no such
        // domain"). Fixed here, never configurable; once it answers, the client stays on it.
        private const string BackupUrl = "https://pwfauth.net";
        private volatile string _activeBase;   // _baseUrl, or BackupUrl once that answered
        private int _answered;                 // 1 once any verified reply has arrived
        private readonly object _sync = new object();

        private CancellationTokenSource? _heartbeatCts;
        private Task? _heartbeatTask;
        private bool _disposed;

        /// <summary>Creates a client with the default base URL (https://pwfauth.com).</summary>
        /// <param name="appSecret">Your application's 64-character hex secret.</param>
        public PwfClient(string appSecret)
            : this(new PwfClientOptions { AppSecret = appSecret }) { }

        /// <summary>Creates a client with full configuration.</summary>
        /// <param name="options">Secret, base URL, timeouts, heartbeat policy.</param>
        /// <param name="httpClient">
        /// Supply your own (from IHttpClientFactory, or one with a proxy configured) and this
        /// client uses it as it is: it never disposes or reconfigures it. Set its
        /// <see cref="HttpClient.Timeout"/> yourself — <see cref="PwfClientOptions.Timeout"/>
        /// only applies to the HttpClient this client creates. Leave null to get a private one.
        /// </param>
        public PwfClient(PwfClientOptions options, HttpClient? httpClient = null)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            options.Validate();

            _options = options;
            _crypto = new CryptoEnvelope(options.AppSecret, options.MaxClockDriftSeconds);
            _baseUrl = options.BaseUrl.TrimEnd('/');
            _activeBase = _baseUrl;
            _ownsHttpClient = httpClient == null;
            // A caller's HttpClient is left alone: setting Timeout throws once it has sent a
            // request, and the caller may depend on the value it already has.
            _http = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = options.Timeout };
            // Read on first use: a PC without a machine id throws PwfHardwareIdException from the first call that sends
            // it, where the program already handles PwfException, and never from this constructor
            _ownHardwareId = !string.IsNullOrWhiteSpace(options.HardwareId);
            _hardwareId = _ownHardwareId ? options.HardwareId : null;
        }

        /// <summary>
        /// Fires when the session stops being valid. Sign the user out here — the server
        /// has already dropped the session, so continuing to run is not licensed use.
        /// </summary>
        /// <remarks>
        /// The handler runs on the <see cref="SynchronizationContext"/> that was current when
        /// <see cref="StartHeartbeat"/> (or <see cref="RunHeartbeatAsync"/>) was called. Start
        /// the heartbeat on a WinForms or WPF UI thread — for example right after
        /// <c>await client.LoginAsync(...)</c> in a button handler — and the handler may touch
        /// controls directly, with no <c>Invoke</c> or <c>Dispatcher</c> call. Without a context
        /// (console apps, services, a thread-pool thread) it runs on the heartbeat's own
        /// background thread. <see cref="PwfClientOptions.RaiseEventsOnCapturedContext"/>
        /// set to false always gives the background-thread behaviour.
        /// </remarks>
        public event EventHandler<SessionEndedEventArgs>? SessionEnded;

        /// <summary>The license key of the current session, or null when signed out.</summary>
        public string? LicenseKey { get; private set; }

        /// <summary>
        /// The Support ID of the signed-in key or customer account: an 8-digit number such as "48271935" that your
        /// customer gives your support instead of their key. Show it in your program (an About box, a label next to the
        /// time left); you find the key or account by typing it in the panel's search. Null when signed out, or when the
        /// server does not send one. It can't sign in or redeem anything. Docs: https://pwfauth.com/docs?p=licences#support-id
        /// </summary>
        public string? SupportId { get; private set; }

        /// <summary>The current session id, or null when signed out.</summary>
        public string? SessionId { get; private set; }

        private string? _hardwareId;
        private readonly bool _ownHardwareId;

        /// <summary>
        /// The machine identifier this client binds licenses to: <see cref="PwfClientOptions.HardwareId"/>, else
        /// <see cref="PWFAuth.HardwareId.Get"/>, read the first time a call sends it
        /// </summary>
        /// <exception cref="PwfHardwareIdException">No id could be read from this machine</exception>
        public string HardwareId => _hardwareId ??= PWFAuth.HardwareId.Get();

        /// <summary>
        /// <c>hwid</c>, plus <c>hwid_prev</c> when 1.9.0 and older sent another id from this PC (see
        /// <see cref="PWFAuth.HardwareId.GetPrevious"/>): the server then moves a key, an account or a trial bound to the
        /// old id to this one, once
        /// </summary>
        private Dictionary<string, object?> WithMachine(Dictionary<string, object?> body)
        {
            string hwid = HardwareId;
            body["hwid"] = hwid;
            if (!_ownHardwareId)
            {
                string? previous = PWFAuth.HardwareId.GetPrevious();
                if (!string.IsNullOrEmpty(previous) && !string.Equals(previous, hwid, StringComparison.Ordinal))
                    body["hwid_prev"] = previous;
            }
            return body;
        }

        /// <summary>Seconds between heartbeats, as dictated by the login response.</summary>
        public int HeartbeatIntervalSeconds { get; private set; } = 30;

        /// <summary>True while a session is open.</summary>
        public bool IsSignedIn { get { return !string.IsNullOrEmpty(SessionId); } }

        /// <summary>
        /// The add-ons the signed-in customer has (App settings → Add-ons in the panel), from the sign-in reply, every
        /// heartbeat and <see cref="RedeemAddonAsync"/>. Empty when signed out or when they have none.
        /// </summary>
        public IReadOnlyList<PwfAddon> Addons { get { return _addons; } }

        /// <summary>True when the signed-in customer has the add-on with this code now, e.g. <c>HasAddon("night_city")</c>.</summary>
        /// <param name="code">The add-on's code, as set in the panel.</param>
        public bool HasAddon(string code)
        {
            foreach (PwfAddon a in _addons)
            {
                if (string.Equals(a.Code, code, StringComparison.Ordinal)) return true;
            }
            return false;
        }

        /// <summary>
        /// Raised when a heartbeat brings a different list of <see cref="Addons"/>: the developer gave or took one in the
        /// panel, or one ran out. Raised like <see cref="SessionEnded"/>, through the context captured by
        /// <see cref="StartHeartbeat"/>, so a WinForms or WPF handler may touch controls directly.
        /// </summary>
        public event EventHandler? AddonsChanged;

        private IReadOnlyList<PwfAddon> _addons = new List<PwfAddon>().AsReadOnly();

        // ───────────────────────── session ─────────────────────────

        /// <summary>
        /// Activates the key on first use and opens a session. Check
        /// <see cref="PwfResponse.Success"/>; on failure <see cref="PwfResponse.Message"/>
        /// is safe to show the user.
        /// </summary>
        /// <param name="licenseKey">The customer's key, e.g. XXXXX-XXXXX-XXXXX-XXXXX.</param>
        /// <param name="cancellationToken">Cancels the request.</param>
        /// <remarks>
        /// When the key is bound to another machine the reply carries
        /// <see cref="PwfErrorCodes.HwidMismatch"/> (or <see cref="PwfErrorCodes.DeviceLimit"/>
        /// for multi-device keys). <see cref="ResetHardwareIdAsync"/> lets the customer move it
        /// to this PC; then call this method again.
        /// </remarks>
        /// <exception cref="PwfSecurityException">
        /// The reply was not encrypted yet claimed success — something other than the license
        /// server answered. The user is not signed in.
        /// </exception>
        /// <exception cref="PwfHttpException">The server could not be reached or answered with no API payload.</exception>
        /// <exception cref="PwfCryptoException">The encrypted reply failed verification (wrong app secret, or this machine's clock is off).</exception>
        /// <exception cref="PwfHardwareIdException">This machine has no id to bind the key to</exception>
        public async Task<PwfResponse> LoginAsync(string licenseKey, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrWhiteSpace(licenseKey)) throw new ArgumentException("License key is required.", nameof(licenseKey));

            PwfResponse response = await PostEnvelopeAsync("/api/auth/login.php", WithMachine(new Dictionary<string, object?>
            {
                ["license_key"] = licenseKey,
            }), cancellationToken).ConfigureAwait(false);

            if (response.Success)
            {
                LicenseKey = licenseKey;
                SessionId = response.GetString("session_id");
                SupportId = SupportIdFrom(response);
                HeartbeatIntervalSeconds = Math.Max(5, response.GetInt32("heartbeat_interval", 30));
                _addons = PwfAddon.ListFrom(response);
            }
            return response;
        }

        /// <summary>
        /// Reads a key's status and entitlements WITHOUT opening a session, so no device
        /// seat is consumed. Useful on a splash screen before the user signs in.
        /// </summary>
        /// <param name="licenseKey">The key to inspect.</param>
        /// <param name="cancellationToken">Cancels the request.</param>
        public Task<PwfResponse> CheckKeyAsync(string licenseKey, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrWhiteSpace(licenseKey)) throw new ArgumentException("License key is required.", nameof(licenseKey));
            return PostEnvelopeAsync("/api/auth/check-key.php", new Dictionary<string, object?>
            {
                ["license_key"] = licenseKey,
            }, cancellationToken);
        }

        /// <summary>
        /// Sends one heartbeat. Prefer <see cref="StartHeartbeat"/>, which also reacts to
        /// the kill switch — a single beat proves nothing about the next 30 seconds.
        /// </summary>
        /// <param name="cancellationToken">Cancels the request.</param>
        public Task<PwfResponse> HeartbeatAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            if (!IsSignedIn) throw new InvalidOperationException("No open session — call LoginAsync first.");
            return PostEnvelopeAsync("/api/auth/heartbeat.php", new Dictionary<string, object?>
            {
                ["session_id"] = SessionId,
                ["license_key"] = LicenseKey,
            }, cancellationToken);
        }

        /// <summary>
        /// Starts the background heartbeat loop. It keeps the session alive AND obeys the
        /// owner's kill switch: a ban, pause, expiry, HWID reset, revoke or maintenance
        /// window raises <see cref="SessionEnded"/> on the next beat. So does losing the
        /// server: only an encrypted success counts as an answer, and
        /// <see cref="PwfClientOptions.MaxHeartbeatFailures"/> beats in a row without one (no
        /// reply, a forged "success" (see <see cref="PwfSecurityException"/>), a plain refusal or
        /// a failure this client does not know) end the session with <see cref="PwfErrorCodes.NetworkLost"/>, or with
        /// <see cref="PwfErrorCodes.ClockSkew"/> when the server refused them because this
        /// computer's clock is wrong. Plain HTTP 429 replies have their own budget,
        /// <see cref="PwfClientOptions.MaxRateLimitedBeats"/>. Calling it twice is a no-op.
        /// </summary>
        /// <remarks>
        /// Call it on the UI thread in WinForms or WPF. The
        /// <see cref="SynchronizationContext"/> current at this call is captured and
        /// <see cref="SessionEnded"/> is raised through it, so the handler may touch controls
        /// directly. The beats themselves never run on the UI thread. Opt out with
        /// <see cref="PwfClientOptions.RaiseEventsOnCapturedContext"/>.
        /// </remarks>
        public void StartHeartbeat()
        {
            lock (_sync)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(PwfClient));
                if (!IsSignedIn) throw new InvalidOperationException("No open session — call LoginAsync first.");
                if (_heartbeatTask != null && !_heartbeatTask.IsCompleted) return;

                _heartbeatCts = new CancellationTokenSource();
                _heartbeatTask = HeartbeatLoopAsync(CaptureEventContext(), _heartbeatCts.Token);
            }
        }

        /// <summary>Stops the background heartbeat loop without ending the server session.</summary>
        public void StopHeartbeat()
        {
            CancellationTokenSource? cts;
            lock (_sync) { cts = _heartbeatCts; _heartbeatCts = null; }
            if (cts != null)
            {
                try { cts.Cancel(); } catch (ObjectDisposedException) { }
                cts.Dispose();
            }
        }

        /// <summary>
        /// The heartbeat loop itself, for callers that want to own the task (a console
        /// app can simply await it). <see cref="StartHeartbeat"/> wraps this.
        /// </summary>
        /// <param name="cancellationToken">Stops the loop.</param>
        /// <remarks>
        /// Like <see cref="StartHeartbeat"/>, it captures the <see cref="SynchronizationContext"/>
        /// current at the call and raises <see cref="SessionEnded"/> through it.
        /// </remarks>
        public Task RunHeartbeatAsync(CancellationToken cancellationToken)
        {
            return HeartbeatLoopAsync(CaptureEventContext(), cancellationToken);
        }

        private SynchronizationContext? CaptureEventContext()
        {
            return _options.RaiseEventsOnCapturedContext ? SynchronizationContext.Current : null;
        }

        private async Task HeartbeatLoopAsync(SynchronizationContext? eventContext, CancellationToken cancellationToken)
        {
            // Only an encrypted success confirms the session. Every other outcome is a beat without an answer: no
            // reply, a reply that fails verification or is too large, a forged plain "success" (PwfSecurityException), a
            // plain refusal (the server sends those when it cannot verify the request at all) and, since 1.11.1, an
            // encrypted failure this client does not know. The commonest plain refusal is the replay check rejecting a
            // clock more than five minutes off; treating it as transient let an app whose clock was moved run forever,
            // deaf to bans
            int unanswered = 0;      // beats in a row without an encrypted success (not 429)
            int plainRefusals = 0;   //   ...of which were plain refusals from the server
            int clockRefusals = 0;   //   ...of which blamed this computer's clock
            int rateLimited = 0;     // beats in a row answered with HTTP 429

            while (!cancellationToken.IsCancellationRequested && IsSignedIn)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(HeartbeatIntervalSeconds), cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { return; }

                if (!IsSignedIn) return;

                PwfResponse beat;
                try
                {
                    beat = await HeartbeatAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { return; }
                catch (PwfHttpException ex) when (ex.StatusCode == TooManyRequests)
                {
                    // A 429 page from something in front of the server (a CDN, say).
                    if (++rateLimited >= _options.MaxRateLimitedBeats)
                    {
                        EndSession(PwfErrorCodes.NetworkLost, NetworkLostMessage, eventContext);
                        return;
                    }
                    continue;
                }
                catch (Exception)
                {
                    // Transport failure: the server may be down, or someone may have
                    // blocked this domain to keep the app running. Either way the server
                    // has dropped (or will drop) the session, so we must not run forever.
                    if (++unanswered >= _options.MaxHeartbeatFailures)
                    {
                        EndUnansweredSession(plainRefusals, clockRefusals, eventContext);
                        return;
                    }
                    continue;
                }

                if (!beat.IsEnveloped)
                {
                    // A plain reply is a refusal (a plain success threw above). Shared IPs get
                    // rate limited legitimately, so 429 has its own, larger budget.
                    if (beat.StatusCode == TooManyRequests)
                    {
                        if (++rateLimited >= _options.MaxRateLimitedBeats)
                        {
                            EndSession(PwfErrorCodes.NetworkLost, NetworkLostMessage, eventContext);
                            return;
                        }
                        continue;
                    }

                    plainRefusals++;
                    if (IsClockRefusal(beat)) clockRefusals++;
                    if (++unanswered >= _options.MaxHeartbeatFailures)
                    {
                        EndUnansweredSession(plainRefusals, clockRefusals, eventContext);
                        return;
                    }
                    continue;
                }

                // Encrypted: the server is reachable and the clock is fine
                plainRefusals = clockRefusals = 0;

                if (beat.Success)
                {
                    // A success: every count starts over
                    unanswered = rateLimited = 0;
                    if (PwfAddon.Has(beat)) TakeAddons(PwfAddon.ListFrom(beat), eventContext);
                    continue;
                }

                string? code = beat.ErrorCode;
                if (PwfErrorCodes.EndsSession(code))
                {
                    EndSession(code!, beat.Message ?? "Your session has ended.", eventContext);
                    return;
                }
                // 1.11.1: a failure this client does not know (a code added later, a server error) is not an answer.
                // Up to 1.11.0 it started every count over, so a server that never confirmed the session again left
                // the app running for good. A rate limit keeps its own, larger budget, and neither count resets the
                // other, so alternating them cannot keep the loop alive either
                if (beat.StatusCode == TooManyRequests || string.Equals(code, PwfErrorCodes.RateLimited, StringComparison.Ordinal))
                {
                    if (++rateLimited >= _options.MaxRateLimitedBeats)
                    {
                        EndSession(PwfErrorCodes.NetworkLost, NetworkLostMessage, eventContext);
                        return;
                    }
                    continue;
                }
                if (++unanswered >= _options.MaxHeartbeatFailures)
                {
                    EndUnansweredSession(plainRefusals, clockRefusals, eventContext);
                    return;
                }
            }
        }

        // The failure budget ran out. When every plain refusal in the streak was the server's
        // replay check ("Request expired"), the clock is to blame — say so, since signing in
        // again cannot work until it is corrected.
        private void EndUnansweredSession(int plainRefusals, int clockRefusals, SynchronizationContext? eventContext)
        {
            if (plainRefusals > 0 && clockRefusals == plainRefusals)
                EndSession(PwfErrorCodes.ClockSkew, ClockSkewMessage, eventContext);
            else
                EndSession(PwfErrorCodes.NetworkLost, NetworkLostMessage, eventContext);
        }

        private static bool IsClockRefusal(PwfResponse reply)
        {
            string? message = reply.Message;
            return string.Equals(reply.ErrorCode, CryptoErrorCode, StringComparison.Ordinal)
                && message != null
                && message.IndexOf("expired", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// Ends this session on the server and stops the heartbeat. Safe to call when
        /// already signed out.
        /// </summary>
        /// <param name="cancellationToken">Cancels the request.</param>
        /// <remarks>
        /// Logging out does not unbind the key: it stays bound to this machine, which can
        /// sign in again at any time. To move the license to another computer, call
        /// <see cref="ResetHardwareIdAsync"/>.
        /// </remarks>
        public async Task<PwfResponse?> LogoutAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            if (!IsSignedIn) return null;
            StopHeartbeat();

            string session = SessionId!;
            string key = LicenseKey ?? string.Empty;
            SessionId = null;
            SupportId = null;
            _addons = new List<PwfAddon>().AsReadOnly();

            try
            {
                return await PostEnvelopeAsync("/api/auth/logout.php", new Dictionary<string, object?>
                {
                    ["session_id"] = session,
                    ["license_key"] = key,
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (PwfException)
            {
                // The local session is already gone; the server reaps it on timeout.
                return null;
            }
        }

        // ─────────────────── app content & updates ───────────────────

        /// <summary>
        /// App metadata and social links: display name, current version, download URL,
        /// login message, and the maintenance flags.
        /// </summary>
        /// <param name="cancellationToken">Cancels the request.</param>
        public Task<PwfResponse> GetAppInfoAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            return GetEnvelopeAsync("/api/app/info.php", null, cancellationToken);
        }

        /// <summary>
        /// Remote texts for the signed-in license, with per-key overrides applied over the
        /// application defaults. Edit them in the dashboard and shipped apps pick the
        /// change up without a release.
        /// </summary>
        /// <param name="cancellationToken">Cancels the request.</param>
        public Task<PwfResponse> GetTextsAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrEmpty(LicenseKey)) throw new InvalidOperationException("Sign in first — remote texts are resolved per license key.");
            return GetEnvelopeAsync("/api/app/text.php", LicenseKey, cancellationToken);
        }

        /// <summary>The active announcement slides configured for this application.</summary>
        /// <param name="cancellationToken">Cancels the request.</param>
        public Task<PwfResponse> GetSlidesAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            return PostEnvelopeAsync("/api/app/slides.php", new Dictionary<string, object?>
            {
                ["action"] = "get_slides",
            }, cancellationToken);
        }

        // ─────────────────── protected files ───────────────────

        /// <summary>
        /// Fetches a protected file: a file your program cannot run without, kept on the server and given only to a
        /// signed-in program (App settings → Files in the panel). Each customer's copy carries their own mark,
        /// so a copy of the file that turns up somewhere leads back to a key. The SHA-256 the server sends is checked
        /// before the bytes are returned. A file locked to an add-on is given only to customers who have it
        /// (<see cref="HasAddon"/>); for anyone else it does not exist (<c>NOT_FOUND</c>).
        /// </summary>
        /// <param name="name">The name you gave the file in the panel, e.g. "license-data.bin".</param>
        /// <param name="cancellationToken">Cancels the request.</param>
        /// <exception cref="InvalidOperationException">No open session.</exception>
        /// <exception cref="PwfRefusedException">The server refused (for example <c>SESSION_EXPIRED</c>, <c>NOT_FOUND</c>, <c>RATE_LIMITED</c>).</exception>
        /// <exception cref="PwfSecurityException">The bytes do not match the SHA-256 the server sent.</exception>
        public Task<byte[]> GetResourceAsync(string name, CancellationToken cancellationToken = default(CancellationToken))
        {
            return GetResourceAsync(name, cancellationToken, requireModule: false);
        }

        private async Task<byte[]> GetResourceAsync(string name, CancellationToken cancellationToken, bool requireModule)
        {
            if (!IsSignedIn) throw new InvalidOperationException("No open session — call LoginAsync or AccountLoginAsync first.");
            if (string.IsNullOrEmpty(name)) throw new ArgumentException("A file name is required.", "name");
            PwfResponse r = await PostEnvelopeAsync("/api/auth/resource.php", new Dictionary<string, object?>
            {
                ["session_id"] = SessionId,
                ["name"] = name,
            }, cancellationToken).ConfigureAwait(false);
            if (!r.Success) throw new PwfRefusedException(r);
            if (requireModule && !r.GetBoolean("is_module", false))
                throw new PwfSecurityException("\"" + name + "\" is not a module. Add it in the panel as a .NET module.");
            byte[] data = Convert.FromBase64String(r.GetString("data") ?? string.Empty);
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                string hex = BitConverter.ToString(sha.ComputeHash(data)).Replace("-", string.Empty).ToLowerInvariant();
                if (!string.Equals(hex, r.GetString("sha256"), StringComparison.OrdinalIgnoreCase))
                    throw new PwfSecurityException("The protected file does not match its SHA-256.");
            }
            return data;
        }

        /// <summary>
        /// Loads a .NET module from memory: a dll you added in the panel (App settings → Files, "A .NET module").
        /// The module is not in your update: the server gives it to a signed-in program only, with this customer's mark in
        /// it, and it is loaded straight from the bytes, never written to disk. A copy of your program that skipped the
        /// sign-in has nothing to load. Put the part of the program that matters in the module, and call it by reflection
        /// or through an interface your program already knows.
        /// </summary>
        /// <param name="name">The name you gave the module in the panel, e.g. "Core.dll".</param>
        /// <param name="cancellationToken">Cancels the request.</param>
        /// <returns>The loaded assembly.</returns>
        /// <exception cref="InvalidOperationException">No open session.</exception>
        /// <exception cref="PwfRefusedException">The server refused (for example <c>SESSION_EXPIRED</c>, <c>NOT_FOUND</c>).</exception>
        /// <exception cref="PwfSecurityException">The bytes do not match the SHA-256 the server sent, or the file is not a module.</exception>
        public async Task<System.Reflection.Assembly> LoadModuleAsync(string name, CancellationToken cancellationToken = default(CancellationToken))
        {
            byte[] bytes = await GetResourceAsync(name, cancellationToken, requireModule: true).ConfigureAwait(false);
            return System.Reflection.Assembly.Load(bytes);
        }

        // ─────────────────── add-ons ───────────────────

        /// <summary>
        /// Adds an add-on key on the session the customer is signed in with (a licence key or an account): the add-on is
        /// theirs at once, with the key's length or for good, and <see cref="Addons"/> is updated. No second sign-in. An
        /// add-on key never signs in by itself. A second key of the same add-on adds its days on top.
        /// </summary>
        /// <param name="addonKey">The add-on key the customer typed (any letter case).</param>
        /// <param name="cancellationToken">Cancels the request.</param>
        /// <returns>The add-on the key unlocked, with its new end date.</returns>
        /// <exception cref="InvalidOperationException">No open session.</exception>
        /// <exception cref="PwfRefusedException">
        /// The server refused: <see cref="PwfErrorCodes.AddonKeyNotFound"/>, <see cref="PwfErrorCodes.AddonKeyUsed"/>,
        /// <see cref="PwfErrorCodes.AddonUnavailable"/>, <see cref="PwfErrorCodes.SessionExpired"/>. Its message is safe to
        /// show the customer.
        /// </exception>
        public async Task<PwfAddon> RedeemAddonAsync(string addonKey, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (!IsSignedIn) throw new InvalidOperationException("No open session — call LoginAsync or AccountLoginAsync first.");
            if (string.IsNullOrWhiteSpace(addonKey)) throw new ArgumentException("An add-on key is required.", nameof(addonKey));
            PwfResponse r = await PostEnvelopeAsync("/api/auth/redeem-addon.php", new Dictionary<string, object?>
            {
                ["session_id"] = SessionId,
                ["addon_key"] = addonKey.Trim(),
            }, cancellationToken).ConfigureAwait(false);
            if (!r.Success) throw new PwfRefusedException(r);
            if (PwfAddon.Has(r)) _addons = PwfAddon.ListFrom(r);
            if (r.TryGetProperty("addon", out JsonElement one))
            {
                PwfAddon? added = PwfAddon.From(one);
                if (added != null) return added;
            }
            throw new PwfSecurityException("The reply did not name the add-on.");
        }

        /// <summary>
        /// Asks the server for the add-ons the signed-in customer has and updates <see cref="Addons"/>. Sign-in and every
        /// heartbeat bring the same list, so this is rarely needed.
        /// </summary>
        /// <param name="cancellationToken">Cancels the request.</param>
        /// <exception cref="InvalidOperationException">No open session.</exception>
        /// <exception cref="PwfRefusedException">The server refused (for example <c>SESSION_EXPIRED</c>).</exception>
        public async Task<IReadOnlyList<PwfAddon>> GetAddonsAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            if (!IsSignedIn) throw new InvalidOperationException("No open session — call LoginAsync or AccountLoginAsync first.");
            PwfResponse r = await PostEnvelopeAsync("/api/auth/addons.php", new Dictionary<string, object?>
            {
                ["session_id"] = SessionId,
            }, cancellationToken).ConfigureAwait(false);
            if (!r.Success) throw new PwfRefusedException(r);
            _addons = PwfAddon.ListFrom(r);
            return _addons;
        }

        // A heartbeat's list: kept, and AddonsChanged raised when the codes or end dates differ from the last one.
        private void TakeAddons(IReadOnlyList<PwfAddon> fresh, SynchronizationContext? eventContext)
        {
            IReadOnlyList<PwfAddon> old = _addons;
            _addons = fresh;
            if (SameAddons(old, fresh)) return;
            if (eventContext != null)
            {
                int started = 0;
                try
                {
                    eventContext.Post(_ =>
                    {
                        Interlocked.Exchange(ref started, 1);
                        AddonsChanged?.Invoke(this, EventArgs.Empty);
                    }, null);
                    return;
                }
                catch (Exception) when (Volatile.Read(ref started) == 0)
                {
                    // the captured context no longer accepts work: raise it right here instead
                }
            }
            AddonsChanged?.Invoke(this, EventArgs.Empty);
        }

        private static bool SameAddons(IReadOnlyList<PwfAddon> a, IReadOnlyList<PwfAddon> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
            {
                if (!string.Equals(a[i].Code, b[i].Code, StringComparison.Ordinal) || a[i].ExpiresAt != b[i].ExpiresAt) return false;
            }
            return true;
        }

        // ─────────────────── user variables ───────────────────

        /// <summary>
        /// Reads one user variable of the signed-in customer: a value your program (or you,
        /// in the panel) stored on the server for this key or account. Null when it was never
        /// set. See https://pwfauth.com/docs?p=variables.
        /// </summary>
        /// <param name="name">Letters, digits, '_', '.' or '-', up to 64 characters.</param>
        /// <param name="cancellationToken">Cancels the request.</param>
        /// <exception cref="InvalidOperationException">No open session.</exception>
        /// <exception cref="PwfRefusedException">The server refused (for example <c>SESSION_EXPIRED</c>, <c>INVALID_NAME</c>).</exception>
        public async Task<string?> GetVariableAsync(string name, CancellationToken cancellationToken = default(CancellationToken))
        {
            PwfResponse r = await VariableCallAsync("get", name, null, cancellationToken).ConfigureAwait(false);
            return r.GetString("value");
        }

        /// <summary>
        /// Stores one user variable for the signed-in customer on the server, making it or
        /// replacing its value. It follows the customer to a new PC, and you can see and edit
        /// it in the panel (Licences or Users, the side panel).
        /// </summary>
        /// <param name="name">Letters, digits, '_', '.' or '-', up to 64 characters.</param>
        /// <param name="value">Text, up to 4 KB. Keep structured data as JSON.</param>
        /// <param name="cancellationToken">Cancels the request.</param>
        /// <exception cref="InvalidOperationException">No open session.</exception>
        /// <exception cref="PwfRefusedException">The server refused (<c>INVALID_NAME</c>, <c>VALUE_TOO_LONG</c>, <c>TOO_MANY_VARS</c>, <c>SESSION_EXPIRED</c>).</exception>
        public async Task SetVariableAsync(string name, string value, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (value == null) throw new ArgumentNullException("value");
            await VariableCallAsync("set", name, value, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>Removes one user variable of the signed-in customer. True when there was one.</summary>
        /// <param name="name">The variable's name.</param>
        /// <param name="cancellationToken">Cancels the request.</param>
        /// <exception cref="InvalidOperationException">No open session.</exception>
        /// <exception cref="PwfRefusedException">The server refused.</exception>
        public async Task<bool> DeleteVariableAsync(string name, CancellationToken cancellationToken = default(CancellationToken))
        {
            PwfResponse r = await VariableCallAsync("delete", name, null, cancellationToken).ConfigureAwait(false);
            return r.GetBoolean("deleted", false);
        }

        /// <summary>Every user variable of the signed-in customer, name to value.</summary>
        /// <param name="cancellationToken">Cancels the request.</param>
        /// <exception cref="InvalidOperationException">No open session.</exception>
        /// <exception cref="PwfRefusedException">The server refused.</exception>
        public async Task<IReadOnlyDictionary<string, string>> GetVariablesAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            PwfResponse r = await VariableCallAsync("list", null, null, cancellationToken).ConfigureAwait(false);
            return r.GetStringMap("vars");
        }

        private async Task<PwfResponse> VariableCallAsync(string action, string? name, string? value, CancellationToken cancellationToken)
        {
            if (!IsSignedIn) throw new InvalidOperationException("No open session — call LoginAsync or AccountLoginAsync first.");
            if (name != null && name.Length == 0) throw new ArgumentException("A variable name is required.", "name");
            var body = new Dictionary<string, object?>
            {
                ["session_id"] = SessionId,
                ["action"] = action,
            };
            if (name != null) body["name"] = name;
            if (value != null) body["value"] = value;
            PwfResponse r = await PostEnvelopeAsync("/api/auth/var.php", body, cancellationToken).ConfigureAwait(false);
            if (!r.Success) throw new PwfRefusedException(r);
            return r;
        }

        /// <summary>
        /// Asks whether a newer build exists. The reply carries
        /// <c>update_available</c> and, when true, an <c>update</c> object with the
        /// version, SHA-256, size and download URL.
        /// </summary>
        /// <param name="currentVersion">The version running right now, e.g. "1.4.2".</param>
        /// <param name="channel">"stable", "beta" or "alpha". Defaults to stable.</param>
        /// <param name="cancellationToken">Cancels the request.</param>
        public Task<PwfResponse> CheckUpdateAsync(string currentVersion, string channel = "stable",
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrWhiteSpace(currentVersion)) throw new ArgumentException("Current version is required.", nameof(currentVersion));
            return PostEnvelopeAsync("/api/update/check.php", new Dictionary<string, object?>
            {
                ["v"] = currentVersion,
                ["channel"] = string.IsNullOrWhiteSpace(channel) ? "stable" : channel,
                ["hwid"] = HardwareId,
                ["license_key"] = LicenseKey ?? string.Empty,
            }, cancellationToken);
        }

        /// <summary>Counts a click on one of the app's social links.</summary>
        /// <param name="linkId">The numeric id from <see cref="GetAppInfoAsync"/>.</param>
        /// <param name="cancellationToken">Cancels the request.</param>
        public Task<PwfResponse> TrackSocialClickAsync(int linkId, CancellationToken cancellationToken = default(CancellationToken))
        {
            return PostEnvelopeAsync("/api/app/social-click.php", new Dictionary<string, object?>
            {
                ["link_id"] = linkId,
            }, cancellationToken);
        }

        // ───────────────── trials & self-service ─────────────────

        /// <summary>
        /// Requests a free trial key for this machine. Trials are opt-in per application;
        /// when they are off the reply carries <see cref="PwfErrorCodes.TrialDisabled"/>.
        /// </summary>
        /// <param name="cancellationToken">Cancels the request.</param>
        /// <exception cref="PwfHardwareIdException">This machine has no id to bind the trial to</exception>
        public async Task<PwfResponse> CreateTrialAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            return await PostPlainAsync("/api/auth/trial.php", WithMachine(new Dictionary<string, object?>()),
                cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Moves a license to a new PC, instantly and without waiting for the developer:
        /// unbinds the key from every machine it is bound to so the next
        /// <see cref="LoginAsync"/> binds it to this one. Subject to the application's
        /// self-service policy and cooldown.
        /// </summary>
        /// <param name="licenseKey">The customer's key.</param>
        /// <param name="reason">
        /// Optional note stored with the reset, e.g. "New laptop". At most 255 characters
        /// (longer text is cut); defaults to "Reset from app".
        /// </param>
        /// <param name="cancellationToken">Cancels the request.</param>
        /// <returns>
        /// On success <see cref="PwfResponse.Message"/> confirms the reset and
        /// <c>next_reset_at</c> (UTC, ISO 8601) says when the next one is allowed. On failure
        /// <see cref="PwfResponse.ErrorCode"/> is <see cref="PwfErrorCodes.InvalidKey"/>,
        /// <see cref="PwfErrorCodes.KeyNotActive"/>, <see cref="PwfErrorCodes.NoHwid"/>,
        /// <see cref="PwfErrorCodes.RateLimited"/> (the message says how many hours to wait) or
        /// <see cref="PwfErrorCodes.SelfResetDisabled"/>, and <see cref="PwfResponse.Message"/>
        /// is safe to show the user.
        /// </returns>
        /// <remarks>
        /// <para>
        /// The typical flow: <see cref="LoginAsync"/> fails with
        /// <see cref="PwfErrorCodes.HwidMismatch"/> or <see cref="PwfErrorCodes.DeviceLimit"/>,
        /// the user confirms they want to move the license here, you call this method, then
        /// call <see cref="LoginAsync"/> again.
        /// </para>
        /// <para>
        /// The developer decides whether self-service resets are allowed for the application
        /// and how long the cooldown between two resets is (12 hours by default). A reset
        /// unbinds every device of the key and ends all of its sessions on the server — a
        /// session this client holds on the same key included, which a running heartbeat then
        /// reports through <see cref="SessionEnded"/>.
        /// </para>
        /// </remarks>
        public Task<PwfResponse> ResetHardwareIdAsync(string licenseKey, string? reason = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrWhiteSpace(licenseKey)) throw new ArgumentException("License key is required.", nameof(licenseKey));
            return PostPlainAsync("/api/customer/reset-hwid.php", new Dictionary<string, object?>
            {
                ["key"] = licenseKey.Trim(),
                ["reason"] = ResetReason(reason),
            }, cancellationToken);
        }

        /// <summary>
        /// Queues a hardware-reset request for the owner to review. Obsolete: the PWF Auth
        /// dashboard does not show these requests yet, so nobody can approve one — use
        /// <see cref="ResetHardwareIdAsync"/> for an instant self-service reset.
        /// </summary>
        /// <param name="licenseKey">The customer's key.</param>
        /// <param name="reason">What the customer says happened.</param>
        /// <param name="cancellationToken">Cancels the request.</param>
        /// <remarks>
        /// The reply is deliberately identical whether or not the key exists, so it cannot
        /// be used to probe which keys are real.
        /// </remarks>
        [Obsolete("Reset requests are not shown in the PWF Auth dashboard yet. Use ResetHardwareIdAsync for an instant self-service reset.")]
        public Task<PwfResponse> RequestHardwareResetAsync(string licenseKey, string reason,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrWhiteSpace(licenseKey)) throw new ArgumentException("License key is required.", nameof(licenseKey));
            return PostPlainAsync("/api/auth/request-hwid-reset.php", new Dictionary<string, object?>
            {
                ["license_key"] = licenseKey,
                ["reason"] = reason ?? "Device changed",
            }, cancellationToken);
        }

        // ─────────────────── user accounts ───────────────────

        /// <summary>
        /// Registers an end-user account (the username/password half of the platform, as
        /// opposed to license keys).
        /// </summary>
        /// <param name="username">Desired username, unique per application.</param>
        /// <param name="password">Password; stored hashed server-side.</param>
        /// <param name="email">Contact e-mail.</param>
        /// <param name="cancellationToken">Cancels the request.</param>
        public Task<PwfResponse> RegisterAccountAsync(string username, string password, string? email = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrWhiteSpace(username)) throw new ArgumentException("Username is required.", nameof(username));
            if (string.IsNullOrWhiteSpace(password)) throw new ArgumentException("Password is required.", nameof(password));
            return PostPlainAsync("/api/auth/account-register.php", new Dictionary<string, object?>
            {
                ["username"] = username,
                ["password"] = password,
                ["email"] = email ?? string.Empty,
            }, cancellationToken);
        }

        /// <summary>
        /// Signs an end-user account in and opens a session bound to this machine, exactly
        /// like a license login — the heartbeat loop applies the same way.
        /// </summary>
        /// <param name="username">Account username.</param>
        /// <param name="password">Account password.</param>
        /// <param name="cancellationToken">Cancels the request.</param>
        public async Task<PwfResponse> AccountLoginAsync(string username, string password,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrWhiteSpace(username)) throw new ArgumentException("Username is required.", nameof(username));

            PwfResponse response = await PostPlainAsync("/api/auth/account-login.php", WithMachine(new Dictionary<string, object?>
            {
                ["username"] = username,
                ["password"] = password,
            }), cancellationToken).ConfigureAwait(false);

            if (response.Success)
            {
                SessionId = response.GetString("session_id");
                LicenseKey = response.GetString("license_key");
                SupportId = SupportIdFrom(response);
                HeartbeatIntervalSeconds = Math.Max(5, response.GetInt32("heartbeat_interval", 30));
                _addons = PwfAddon.ListFrom(response);
            }
            return response;
        }

        /// <summary>Send a 15-minute code to the verified customer email. Success does not confirm delivery.</summary>
        public Task<PwfResponse> ForgotPasswordAsync(string username, string email,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            return PostPlainAsync("/api/auth/forgot-password.php", new Dictionary<string, object?>
            {
                ["username"] = username,
                ["email"] = email,
            }, cancellationToken);
        }

        /// <summary>Reset a customer password with the emailed code. Sign in again afterwards.</summary>
        public Task<PwfResponse> ResetPasswordAsync(string code, string newPassword,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            return PostPlainAsync("/api/auth/reset-password.php", new Dictionary<string, object?>
            {
                ["code"] = code,
                ["new_password"] = newPassword,
            }, cancellationToken);
        }

        /// <summary>Also supply the six-digit authenticator code as text when two-step verification is on.</summary>
        public Task<PwfResponse> ResetPasswordWithOtpAsync(string code, string newPassword, string otp,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            return PostPlainAsync("/api/auth/reset-password.php", new Dictionary<string, object?>
            {
                ["code"] = code,
                ["new_password"] = newPassword,
                ["otp"] = otp,
            }, cancellationToken);
        }

        /// <summary>Changes an end-user account password.</summary>
        /// <param name="username">Account username.</param>
        /// <param name="currentPassword">Verified before the change.</param>
        /// <param name="newPassword">The replacement.</param>
        /// <param name="cancellationToken">Cancels the request.</param>
        public Task<PwfResponse> ChangeAccountPasswordAsync(string username, string currentPassword, string newPassword,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            return PostPlainAsync("/api/auth/change-password.php", new Dictionary<string, object?>
            {
                ["username"] = username,
                ["current_password"] = currentPassword,
                ["new_password"] = newPassword,
            }, cancellationToken);
        }

        /// <summary>
        /// Registers an end-user account with a license key: the account gets the key's time
        /// and device limit, and the key is used up (it can no longer sign in on its own, and
        /// <see cref="LoginAsync"/> with it answers <see cref="PwfErrorCodes.KeyRedeemed"/>).
        /// Required when the application turned on "Sign-up needs a license key" in App
        /// Settings; <see cref="RegisterAccountAsync"/> then fails with <see cref="PwfErrorCodes.KeyRequired"/>.
        /// </summary>
        /// <param name="username">Desired username, unique per application.</param>
        /// <param name="password">Password; stored hashed server-side.</param>
        /// <param name="licenseKey">An unused license key of this application.</param>
        /// <param name="email">Contact e-mail.</param>
        /// <param name="cancellationToken">Cancels the request.</param>
        /// <remarks>
        /// The reply's <c>user</c> object carries <c>expires_at</c>, <c>days_remaining</c> and
        /// <c>max_devices</c>. Refusals: <see cref="PwfErrorCodes.InvalidKey"/>,
        /// <see cref="PwfErrorCodes.KeyAlreadyUsed"/>, <see cref="PwfErrorCodes.KeyInUse"/>,
        /// <see cref="PwfErrorCodes.Banned"/>, <see cref="PwfErrorCodes.Paused"/>,
        /// <see cref="PwfErrorCodes.Expired"/>, <see cref="PwfErrorCodes.UsernameExists"/>.
        /// </remarks>
        public Task<PwfResponse> RegisterAccountWithKeyAsync(string username, string password, string licenseKey,
            string? email = null, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrWhiteSpace(username)) throw new ArgumentException("Username is required.", nameof(username));
            if (string.IsNullOrWhiteSpace(password)) throw new ArgumentException("Password is required.", nameof(password));
            if (string.IsNullOrWhiteSpace(licenseKey)) throw new ArgumentException("License key is required.", nameof(licenseKey));
            return PostPlainAsync("/api/auth/account-register.php", new Dictionary<string, object?>
            {
                ["username"] = username,
                ["password"] = password,
                ["email"] = email ?? string.Empty,
                ["license_key"] = licenseKey.Trim(),
            }, cancellationToken);
        }

        /// <summary>
        /// Adds a license key's time to an existing account, and uses the key up. Works while
        /// the account has expired too, when it cannot sign in. The application's settings
        /// decide whether the time goes on top of the time left or starts from now, and
        /// whether the account takes the key's device limit.
        /// </summary>
        /// <param name="username">Account username.</param>
        /// <param name="password">Account password.</param>
        /// <param name="licenseKey">An unused license key of this application.</param>
        /// <param name="cancellationToken">Cancels the request.</param>
        /// <remarks>
        /// The reply carries <c>days_added</c>, <c>lifetime</c>, <c>expires_at</c>,
        /// <c>days_remaining</c> and <c>max_devices</c>. Refusals:
        /// <see cref="PwfErrorCodes.InvalidCredentials"/>, <see cref="PwfErrorCodes.InvalidKey"/>,
        /// <see cref="PwfErrorCodes.KeyAlreadyUsed"/>, <see cref="PwfErrorCodes.KeyInUse"/>,
        /// <see cref="PwfErrorCodes.Banned"/>, <see cref="PwfErrorCodes.Paused"/>,
        /// <see cref="PwfErrorCodes.AlreadyLifetime"/>. Wrong passwords and unknown keys count
        /// toward the sign-in lockout (HTTP 429).
        /// </remarks>
        public Task<PwfResponse> RedeemKeyAsync(string username, string password, string licenseKey,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrWhiteSpace(username)) throw new ArgumentException("Username is required.", nameof(username));
            if (string.IsNullOrWhiteSpace(password)) throw new ArgumentException("Password is required.", nameof(password));
            if (string.IsNullOrWhiteSpace(licenseKey)) throw new ArgumentException("License key is required.", nameof(licenseKey));
            return PostPlainAsync("/api/auth/account-redeem.php", new Dictionary<string, object?>
            {
                ["username"] = username,
                ["password"] = password,
                ["license_key"] = licenseKey.Trim(),
            }, cancellationToken);
        }

        /// <summary>
        /// Adds a license key's time to the account signed in with <see cref="AccountLoginAsync"/>,
        /// through its session — no password needed. See the other overload for the rules.
        /// </summary>
        /// <param name="licenseKey">An unused license key of this application.</param>
        /// <param name="cancellationToken">Cancels the request.</param>
        /// <exception cref="InvalidOperationException">No session: call <see cref="AccountLoginAsync"/> first.</exception>
        /// <remarks>A session opened with <see cref="LoginAsync"/> (a license key, not an account) is refused with <see cref="PwfErrorCodes.SessionExpired"/>.</remarks>
        public Task<PwfResponse> RedeemKeyAsync(string licenseKey,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrWhiteSpace(licenseKey)) throw new ArgumentException("License key is required.", nameof(licenseKey));
            string? session = SessionId;
            if (string.IsNullOrEmpty(session))
                throw new InvalidOperationException("No account is signed in. Call AccountLoginAsync first, or pass the username and password.");
            return PostPlainAsync("/api/auth/account-redeem.php", new Dictionary<string, object?>
            {
                ["session_id"] = session,
                ["license_key"] = licenseKey.Trim(),
            }, cancellationToken);
        }

        // ─────────────────── transports ───────────────────

        /// <summary>
        /// POST with the AES envelope in both directions — the transport the session and
        /// app-content endpoints require.
        /// </summary>
        /// <param name="path">Endpoint path, e.g. "/api/auth/login.php".</param>
        /// <param name="body">Fields to send.</param>
        /// <param name="cancellationToken">Cancels the request.</param>
        /// <remarks>
        /// A plain JSON failure (a bad app secret, a rate limit) is returned as a failed
        /// <see cref="PwfResponse"/> as usual; a plain JSON <em>success</em> is refused.
        /// </remarks>
        /// <exception cref="PwfSecurityException">
        /// The reply was not encrypted but claimed success. These endpoints encrypt every
        /// reply once the app secret is accepted, so it did not come from the license server.
        /// </exception>
        public async Task<PwfResponse> PostEnvelopeAsync(string path, IDictionary<string, object?> body,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            PwfResponse reply = await PostEnvelopeOnceAsync(path, body, cancellationToken).ConfigureAwait(false);
            // A wrong clock on this machine: the server refused the timestamp and sent its own
            // time. Shift ours by the difference and send once more, freshly stamped.
            if (_options.AutoCorrectClock && TryCorrectClock(reply))
                reply = await PostEnvelopeOnceAsync(path, body, cancellationToken).ConfigureAwait(false);
            return reply;
        }

        private async Task<PwfResponse> PostEnvelopeOnceAsync(string path, IDictionary<string, object?> body,
            CancellationToken cancellationToken)
        {
            string payload = _crypto.Encrypt(SerializeBody(body));
            using (HttpRequestMessage request = CreateRequest(HttpMethod.Post, path))
            {
                request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
                return await SendAsync(request, true, cancellationToken).ConfigureAwait(false);
            }
        }

        // The server's plain refusal for a timestamp outside its window carries
        // "reason": "CLOCK_SKEW" and "server_time" (unix seconds). Only a plain reply qualifies:
        // the server never sends that refusal encrypted.
        private bool TryCorrectClock(PwfResponse reply)
        {
            JsonElement reason, serverTime;
            long seconds;
            if (reply.IsEnveloped
                || !reply.TryGetProperty("reason", out reason) || reason.ValueKind != JsonValueKind.String
                || !string.Equals(reason.GetString(), PwfErrorCodes.ClockSkew, StringComparison.Ordinal)
                || !reply.TryGetProperty("server_time", out serverTime) || serverTime.ValueKind != JsonValueKind.Number
                || !serverTime.TryGetInt64(out seconds) || seconds <= 0)
                return false;
            _crypto.ClockOffsetSeconds = seconds - DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return true;
        }

        /// <summary>
        /// GET whose reply is enveloped. Pass a license key for endpoints that read
        /// <c>Authorization: Bearer</c>.
        /// </summary>
        /// <param name="path">Endpoint path, e.g. "/api/app/info.php".</param>
        /// <param name="bearerLicenseKey">License key, or null when not required.</param>
        /// <param name="cancellationToken">Cancels the request.</param>
        /// <remarks>
        /// A plain JSON failure is returned as a failed <see cref="PwfResponse"/>; a plain
        /// JSON <em>success</em> is refused.
        /// </remarks>
        /// <exception cref="PwfSecurityException">
        /// The reply was not encrypted but claimed success, so it did not come from the
        /// license server.
        /// </exception>
        public async Task<PwfResponse> GetEnvelopeAsync(string path, string? bearerLicenseKey = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            using (HttpRequestMessage request = CreateRequest(HttpMethod.Get, path))
            {
                if (!string.IsNullOrEmpty(bearerLicenseKey))
                    request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + bearerLicenseKey);
                return await SendAsync(request, true, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// POST plain JSON — for the endpoints that do not speak the envelope (trials,
        /// hardware resets, user accounts).
        /// </summary>
        /// <param name="path">Endpoint path, e.g. "/api/auth/trial.php".</param>
        /// <param name="body">Fields to send.</param>
        /// <param name="cancellationToken">Cancels the request.</param>
        public async Task<PwfResponse> PostPlainAsync(string path, IDictionary<string, object?> body,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            using (HttpRequestMessage request = CreateRequest(HttpMethod.Post, path))
            {
                request.Content = new StringContent(SerializeBody(body), Encoding.UTF8, "application/json");
                return await SendAsync(request, false, cancellationToken).ConfigureAwait(false);
            }
        }

        // Headers go on each request, never on HttpClient.DefaultRequestHeaders: the
        // HttpClient may be the caller's, shared with the rest of their application.
        private HttpRequestMessage CreateRequest(HttpMethod method, string path)
        {
            ServerAuth.ValidatePath(path);
            var request = new HttpRequestMessage(method, _activeBase + path);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            request.Headers.TryAddWithoutValidation("X-App-Secret", _options.AppSecret);
            return request;
        }

        // Only from pwfauth.com itself, only once, and only when nothing came back: no
        // connection or name (HttpRequestException), or a timeout before any reply ever arrived.
        private bool CanTryBackup(Exception ex, HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!string.Equals(_activeBase, ServerAuth.Production, StringComparison.Ordinal) ||
                request.RequestUri == null ||
                !request.RequestUri.AbsoluteUri.StartsWith(ServerAuth.Production + "/", StringComparison.Ordinal))
                return false;
            if (ex is HttpRequestException)
                return true;
            return ex is OperationCanceledException && !cancellationToken.IsCancellationRequested &&
                Volatile.Read(ref _answered) == 0;
        }

        // How long to wait before the second try of a request that got no reply.
        private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(300);

        // A sent HttpRequestMessage cannot be sent again: the second try goes out as a copy with
        // the same headers (nonce included) and the same body bytes.
        private static HttpRequestMessage CopyRequest(HttpRequestMessage request, byte[] body, Uri? uri = null)
        {
            var copy = new HttpRequestMessage(request.Method, uri ?? request.RequestUri);
            foreach (KeyValuePair<string, IEnumerable<string>> header in request.Headers)
                copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
            if (request.Content != null)
            {
                copy.Content = new ByteArrayContent(body);
                foreach (KeyValuePair<string, IEnumerable<string>> header in request.Content.Headers)
                    copy.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            return copy;
        }

        private async Task<PwfResponse> SendAsync(HttpRequestMessage request, bool requireEnvelope, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string nonce = ServerAuth.Nonce();
            request.Headers.Remove("X-PWF-Nonce");
            request.Headers.TryAddWithoutValidation("X-PWF-Nonce", nonce);
            // 1.11.0: PWF-REPLY-V2, the reply's signature also covers the query string, the Authorization header
            // and the app secret this request carries
            request.Headers.Remove("X-PWF-Reply-Version");
            request.Headers.TryAddWithoutValidation("X-PWF-Reply-Version", "2");
            byte[] requestBody = request.Content == null ? Array.Empty<byte>() : await request.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            string method = request.Method.Method;
            string path = request.RequestUri!.AbsolutePath;
            string query = request.RequestUri.Query.StartsWith("?", StringComparison.Ordinal) ? request.RequestUri.Query.Substring(1) : request.RequestUri.Query;
            IEnumerable<string>? values;
            string authorization = request.Headers.TryGetValues("Authorization", out values) ? string.Join(",", values) : string.Empty;
            string appSecret = request.Headers.TryGetValues("X-App-Secret", out values) ? string.Join(",", values) : string.Empty;
            HttpResponseMessage httpResponse;
            HttpRequestMessage? second = null;
            HttpRequestMessage? backup = null;
            try
            {
                try
                {
                    try
                    {
                        httpResponse = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                    }
                    catch (HttpRequestException)
                    {
                        // 1.5.2: no reply at all, so send once more on a new connection. The usual cause
                        // is a connection that sat idle and was closed on the way (Windows error 10054,
                        // "connection reset"), and the second try goes through. A reply, even an error
                        // reply, is never sent twice, and neither is a timeout.
                        await Task.Delay(RetryDelay, cancellationToken).ConfigureAwait(false);
                        second = CopyRequest(request, requestBody);
                        httpResponse = await _http.SendAsync(second, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (CanTryBackup(ex, request, cancellationToken))
                {
                    // 1.6.0: still no reply from pwfauth.com (or a timeout before this client ever got
                    // one): the name may be blocked on this network. The same request goes to the same
                    // server under its second name; nothing reached the first one.
                    backup = CopyRequest(request, requestBody, new Uri(BackupUrl + request.RequestUri!.PathAndQuery));
                    httpResponse = await _http.SendAsync(backup, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                    _activeBase = BackupUrl;
                }
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new PwfHttpException(0, "The license server did not respond in time.", string.Empty, ex);
            }
            catch (HttpRequestException ex)
            {
                // No reply at all: offline, DNS, a firewall, a proxy or TLS. Until 1.3.1 this
                // escaped as a raw HttpRequestException, so code catching PwfHttpException (as
                // documented) missed it, and LogoutAsync threw instead of returning null.
                throw new PwfHttpException(0, "Cannot reach the license server: " + ex.Message, string.Empty, ex);
            }

            using (second)
            using (backup)
            using (httpResponse)
            {
                int status = (int)httpResponse.StatusCode;
                string raw;
                try
                {
                    // 1.11.1: read with a limit (only the headers are in when SendAsync returns)
                    byte[] body = await ReadCappedAsync(httpResponse.Content,
                        string.Equals(path, ResourcePath, StringComparison.Ordinal) ? MaxResourceReplyBytes : MaxReplyBytes,
                        cancellationToken).ConfigureAwait(false);
                    System.Collections.Generic.IEnumerable<string>? signatures;
                    string signature = httpResponse.Headers.TryGetValues("X-PWF-Signature", out signatures) ? string.Join("", signatures!) : string.Empty;
                    ServerAuth.Verify(nonce, method, path, requestBody, status, body, signature, query, authorization, appSecret, 2);
                    Interlocked.Exchange(ref _answered, 1);
                    raw = Encoding.UTF8.GetString(body);
                }
                catch (Exception ex) when (ex is HttpRequestException || ex is IOException)
                {
                    // The connection dropped while the reply was being read.
                    throw new PwfHttpException(status,
                        "The connection to the license server dropped while reading its reply.", string.Empty, ex);
                }

                if (string.IsNullOrWhiteSpace(raw))
                {
                    throw new PwfHttpException(status,
                        "License server returned HTTP " + status.ToString(CultureInfo.InvariantCulture) + " with an empty body.",
                        string.Empty);
                }

                if (CryptoEnvelope.LooksLikeEnvelope(raw))
                {
                    return PwfResponse.FromReply(_crypto.Decrypt(raw), true, status);
                }

                PwfResponse plain;
                try
                {
                    plain = PwfResponse.FromReply(raw, false, status);
                }
                catch (PwfException)
                {
                    // Not JSON at all — nearly always a proxy/CDN error page or a wrong base URL.
                    throw new PwfHttpException(status,
                        "License server returned HTTP " + status.ToString(CultureInfo.InvariantCulture)
                        + " with a non-JSON body. Check the API base URL.",
                        Snippet(raw));
                }

                // The API answers failures with its own {success,error_code,message}
                // shape; hand those back so callers can react. Anything else with a
                // failing status is a transport problem, not an API answer.
                JsonElement ignored;
                if (status >= 400 && !plain.TryGetProperty("success", out ignored))
                {
                    throw new PwfHttpException(status,
                        "License server returned HTTP " + status.ToString(CultureInfo.InvariantCulture) + ".",
                        Snippet(raw));
                }

                // Envelope endpoints encrypt EVERY reply once the request is verified; only
                // refusals that happen before that point (bad secret, rate limit, wrong
                // method, a clock too far off) travel as plain JSON, and those are all
                // failures. A plain success therefore came from a proxy, a hosts-file
                // redirect or a fake server — and accepting it would let any of them unlock
                // the application.
                if (requireEnvelope && plain.Success)
                {
                    throw new PwfSecurityException("The license server's reply was not encrypted, so it cannot be trusted.");
                }
                return plain;
            }
        }

        /// <summary>
        /// The reply's bytes, refused with <see cref="PwfSecurityException"/> past <paramref name="limit"/>: from its
        /// Content-Length before a byte is read, else as soon as more comes in. The signature covers the whole body, so
        /// it can only be checked once the body is in: without a limit a reply forged on the way could fill the memory
        /// first. The body has the HttpClient's own timeout, as it had when HttpClient read it
        /// </summary>
        private async Task<byte[]> ReadCappedAsync(HttpContent content, long limit, CancellationToken cancellationToken)
        {
            if (content.Headers.ContentLength > limit) throw new PwfSecurityException(TooLargeMessage);
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeout.CancelAfter(_http.Timeout);
                try
                {
                    using (Stream stream = await content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (var buffer = new MemoryStream())
                    {
                        byte[] chunk = new byte[81920];
                        int read;
                        while ((read = await stream.ReadAsync(chunk, 0, chunk.Length, timeout.Token).ConfigureAwait(false)) > 0)
                        {
                            if (buffer.Length + read > limit) throw new PwfSecurityException(TooLargeMessage);
                            buffer.Write(chunk, 0, read);
                        }
                        return buffer.ToArray();
                    }
                }
                catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new PwfHttpException(0, "The license server did not respond in time.", string.Empty, ex);
                }
            }
        }

        private static string SerializeBody(IDictionary<string, object?> body)
        {
            return JsonSerializer.Serialize(body);
        }

        private static string Snippet(string raw)
        {
            return raw.Length <= 200 ? raw : raw.Substring(0, 200);
        }

        private static string ResetReason(string? reason)
        {
            string text = string.IsNullOrWhiteSpace(reason) ? DefaultResetReason : reason!.Trim();
            if (text.Length <= MaxResetReasonLength) return text;

            // Never cut between the two halves of a surrogate pair (an emoji, say): a lone
            // surrogate is invalid UTF-16 and makes the whole JSON body unreadable to PHP.
            int length = MaxResetReasonLength;
            if (char.IsHighSurrogate(text[length - 1])) length--;
            return text.Substring(0, length);
        }

        private static string BuildUserAgent()
        {
            string version = string.Empty;
            try
            {
                Assembly assembly = typeof(PwfClient).Assembly;
                AssemblyInformationalVersionAttribute? info =
                    assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
                if (info != null) version = info.InformationalVersion ?? string.Empty;
                if (version.Length == 0)
                {
                    Version? assemblyVersion = assembly.GetName().Version;
                    if (assemblyVersion != null) version = assemblyVersion.ToString(3);
                }
            }
            catch (Exception)
            {
                // Reflection can be restricted in trimmed hosts; the header is informational only.
            }

            // Source Link appends "+<commit sha>" to the informational version.
            int plus = version.IndexOf('+');
            if (plus >= 0) version = version.Substring(0, plus);
            if (version.Length == 0) version = "0.0.0";

            return "PWFAuth-dotnet/" + version + " (+https://pwfauth.com)";
        }

        /// <summary>user.support_id of a sign-in reply, or null (an older server, or none sent).</summary>
        private static string? SupportIdFrom(PwfResponse response)
        {
            JsonElement root = response.Root, user, sid;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("user", out user) && user.ValueKind == JsonValueKind.Object
                && user.TryGetProperty("support_id", out sid) && sid.ValueKind == JsonValueKind.String)
            {
                string value = sid.GetString() ?? string.Empty;
                return value.Length > 0 ? value : null;
            }
            return null;
        }

        private void EndSession(string errorCode, string message, SynchronizationContext? eventContext)
        {
            SessionId = null;
            SupportId = null;
            _addons = new List<PwfAddon>().AsReadOnly();
            var args = new SessionEndedEventArgs(errorCode, message);

            if (eventContext != null)
            {
                int started = 0;
                try
                {
                    eventContext.Post(_ =>
                    {
                        Interlocked.Exchange(ref started, 1);
                        RaiseSessionEnded(args);
                    }, null);
                    return;
                }
                catch (Exception) when (Volatile.Read(ref started) == 0)
                {
                    // The captured context no longer accepts work — a WinForms UI thread
                    // that has already shut down throws here. A lost event would leave the
                    // app running unlicensed, so raise it right here instead.
                }
            }
            RaiseSessionEnded(args);
        }

        private void RaiseSessionEnded(SessionEndedEventArgs args)
        {
            EventHandler<SessionEndedEventArgs>? handler = SessionEnded;
            if (handler != null)
            {
                handler(this, args);
            }
        }

        /// <summary>
        /// Stops the heartbeat and releases the HTTP client. Call <see cref="LogoutAsync"/>
        /// first to end the server session now rather than at the server's session timeout.
        /// Neither one unbinds the key from this machine — see <see cref="ResetHardwareIdAsync"/>.
        /// </summary>
        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
            }
            StopHeartbeat();
            if (_ownsHttpClient) _http.Dispose();
        }
    }
}
