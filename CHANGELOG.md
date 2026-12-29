# Changelog

## 1.12.0

- Added customer password recovery by verified email, including a separate method for accounts with an authenticator.

## 1.11.1

### Fixed

- A reply was read whole before its signature was checked, with no limit (HttpClient buffers up to 2 GB), so a reply
  forged on the way (it takes TLS interception) could fill the memory first. Now a reply over 4 MB throws
  `PwfSecurityException` (24 MB for `GetResourceAsync`, whose file travels inside the reply), from its Content-Length
  before a byte is read or as soon as more comes in, and the connection is closed. The same limits as the C++ client.
  The body is read within the HttpClient's `Timeout`, as before
- Only a success keeps the heartbeat going. An encrypted failure with a code this client does not know (a code added
  later, a server error) started every count over, so a server that never confirmed the session again left the app
  running. It is now a beat without an answer: `MaxHeartbeatFailures` in a row end the session with `NETWORK_LOST`, as
  in the clients the SDK generator makes. An encrypted `RATE_LIMITED` uses the `MaxRateLimitedBeats` budget
- Same signing key and API as 1.11.0

## 1.11.0

### Changed

- **Signed replies, version 2 (PWF-REPLY-V2).** Every request sends `X-PWF-Reply-Version: 2`, and a reply only
  counts when its signature also covers the query string, the `Authorization` header and the app secret that request
  carried. A proxy that put another license key in `Authorization`, sent a plain call such as `AccountLoginAsync` to
  another app with that app's secret, or added a query string got a reply that 1.10.0 accepted: 1.11.0 throws
  `PwfSecurityException`. A reply signed the old way (PWF-REPLY-V1) is refused too, so taking the version header away
  on the way gets nothing past it
- Same signing key, same API. pwfauth.com signs both versions, so 1.10.0 and older keep working

## 1.10.0

### Changed

- **One machine id in every program on Windows.** The id is the MachineGuid of the 64-bit registry view, read through
  the registry API itself (`RegOpenKeyExW` with `KEY_WOW64_64KEY`, no extra package). A 32-bit program on 64-bit
  Windows, which is what a .NET Framework app with "Prefer 32-bit" (the WinForms default) is, now sends the same id as
  a 64-bit one and as the Python and Node clients. Before, the client ran `reg` found on the PATH or in the working
  folder: in a 32-bit process that reads the 32-bit view, where MachineGuid is missing, so it sent the machine name
- **No stand-in.** When Windows gives no MachineGuid, `HardwareId.Get()` throws `PwfHardwareIdException` (a
  `PwfException`) instead of returning the machine name, or `"unknown-machine"` when even that failed, which other PCs
  share. `PwfClient` no longer reads the id in its constructor: `HardwareId` is read on first use, so `LoginAsync`,
  `AccountLoginAsync` and `CreateTrialAsync` throw it. Linux sends `/etc/machine-id`, macOS its platform UUID
  (`/usr/sbin/ioreg` by its full path), and a Linux system without a machine id (some containers) its machine name

### Added

- **Customers keep their seat.** When this PC sent another id under 1.9.0 or older, `LoginAsync`, `AccountLoginAsync`
  and `CreateTrialAsync` send it along as `hwid_prev`, and the server moves a key, an account or a used trial still
  bound to it to the new id, once. `HardwareId.GetPrevious()` returns that old id (null when there is none). Nothing is
  sent when you set `PwfClientOptions.HardwareId` yourself

Same signing key, same API otherwise: `dotnet add package PWFAuth --version 1.10.0`

## 1.9.0

### Added

- **Support ID.** `SupportId` is the 8-digit number of the signed-in key or customer account (for example `48271935`),
  read from the sign-in reply (`user.support_id`) by `LoginAsync` and `AccountLoginAsync`, and null again after
  `LogoutAsync` or an ended session. Show it in your program so customers give your support that number instead of their
  key; type it in the panel's search (Licenses or Users) to find the key or the account, or use it in your Discord and
  Telegram bots' staff commands. It can't sign in or redeem anything. Docs: https://pwfauth.com/docs?p=licences#support-id

Nothing else changed: same signing key, same API. On a server that does not send it, `SupportId` stays null.

## 1.8.0

### Added

- **Add-ons.** Extra content the signed-in customer unlocks with an add-on key, on the same session (a map pack, a skin
  set, a Pro mode), made in the panel under App settings → Add-ons. `RedeemAddonAsync(key)` adds a key and returns the
  `PwfAddon` it unlocked; `Addons` is the list the customer has (from the sign-in reply, every heartbeat and the add-on
  calls), `HasAddon("night_city")` checks one by its code, and `AddonsChanged` is raised when a heartbeat brings a
  different list (the developer gave or took one in the panel, or one ran out), through the same context as
  `SessionEnded`. `GetAddonsAsync()` asks for the list on its own. Refusals: `PwfErrorCodes.AddonKeyNotFound`,
  `AddonKeyUsed`, `AddonUnavailable`. Docs: https://pwfauth.com/docs?p=applications#addons
- **Protected files and modules.** `GetResourceAsync(name)` fetches a file your program needs that is kept on the PWF Auth
  server and given only to a signed-in program (each customer's copy carries their own mark; the SHA-256 the server sends is
  checked). `LoadModuleAsync(name)` does the same for a .NET dll you flagged as a module in the panel and loads it straight
  from memory (`Assembly.Load(byte[])`): the part of your program that matters is then never in the update the customer
  downloads, and a copy that skipped the sign-in has nothing to load. Add them in the panel: App settings → Files. A file
  locked to an add-on goes only to customers who have it.

Nothing else changed: same signing key, same API.

## 1.7.0

### Added

- **User variables.** Small values your program keeps on the PWF Auth server for the signed-in
  customer (a key or an account), that follow them to a new PC and that you can see and edit in
  the panel: `SetVariableAsync(name, value)`, `GetVariableAsync(name)` (null when never set),
  `GetVariablesAsync()` and `DeleteVariableAsync(name)`. Docs: https://pwfauth.com/docs?p=variables
- `PwfRefusedException`: what those typed calls throw when the server refuses (`ErrorCode`,
  `Message`, `Response`). The calls that return a `PwfResponse` are unchanged.
- `User-Agent: PWFAuth-dotnet/1.7.0 (+https://pwfauth.com)`.

Nothing else changed: same signing key, same API.

## 1.6.0

### Added

- Some networks block the name `pwfauth.com` (Etisalat in the UAE answers "no such domain"), so
  the app could not reach the license server without a VPN. When a request gets no reply at all
  (after the second try of 1.5.2), it now goes to the same server under its second name,
  `https://pwfauth.net`, with the same headers, nonce and body.
- Only when nothing came back: no connection or name (`HttpRequestException`), or a timeout
  before this client ever got a reply. A reply, even an error reply, is never sent to the other
  name, and a timeout after the first reply is not either.
- Once `pwfauth.net` answers, the client stays on it. Both names are fixed in the library;
  `BaseUrl` still accepts only `https://pwfauth.com`.
- `User-Agent: PWFAuth-dotnet/1.6.0 (+https://pwfauth.com)`.

Nothing else changed: same signing key, same API. Update the package and rebuild.

## 1.5.2

### Fixed

- A request that got no reply at all, usually a connection that sat idle and was closed on the
  way (Windows error 10054, "An existing connection was forcibly closed by the remote host"),
  is now sent once more on a new connection, 300 ms later. Before, the first call after a pause
  could fail with `PwfHttpException` "Cannot reach the license server".
- Only that case is retried: a reply (even an error reply), a reply that drops while it is
  read, a timeout and a cancelled call are never sent twice.
- `User-Agent: PWFAuth-dotnet/1.5.2 (+https://pwfauth.com)`.

Nothing else changed: same signing key, same API. Update the package and rebuild.

## 1.5.1

### Changed

- `BaseUrl` accepts only `https://pwfauth.com`; every other address is rejected.
- `User-Agent: PWFAuth-dotnet/1.5.1 (+https://pwfauth.com)`.

Nothing else changed: same signing key, same API. Update the package and rebuild.

## 1.5.0

### Changed

- **New server signing key.** Replies are verified against the new pinned public key
  (RSA-3072, PWF-REPLY-V1 unchanged). 1.4.0 pins the previous key and cannot talk to the
  current server: update and rebuild.
- `User-Agent: PWFAuth-dotnet/1.5.0 (+https://pwfauth.com)`.

## 1.4.0

- Pin the production HTTPS origin and independently verify every server response.
- Reject missing, forged, tampered and replayed responses before parsing.
- Disable redirects in the default transport. Custom transports are trusted application code and must retain TLS validation and disable redirects.


All notable changes to the [`PWFAuth`](https://www.nuget.org/packages/PWFAuth) package.
Versions follow [semantic versioning](https://semver.org).

## 1.3.1 — 2026-10-05

### Fixed

- A request that gets no reply at all — no connection, DNS, a firewall, a proxy or TLS — now
  throws `PwfHttpException` with `StatusCode` 0 and the network error as `InnerException`, as
  the documentation always said. 1.3.0 let the raw `HttpRequestException` through, so an app
  that caught `PwfHttpException` (or `PwfException`) for "the server could not be reached"
  crashed instead when the PC was offline.
- `LogoutAsync` returns `null` when the server cannot be reached, as documented, instead of
  throwing `HttpRequestException`. The local session ends either way.
- A connection that drops while the reply is being read is a `PwfHttpException` too.
- A timeout keeps its `PwfHttpException` (`StatusCode` 0) and now carries the cancellation as
  `InnerException`. Cancelling through your own `CancellationToken` still throws
  `OperationCanceledException`, unchanged.

### Changed

- `User-Agent: PWFAuth-dotnet/1.3.1 (+https://pwfauth.com)`.

## 1.3.0 — 2026-10-02

### Added

- `PwfClient.RegisterAccountWithKeyAsync(username, password, licenseKey, email)` — creates an
  account with a license key (`POST /api/auth/account-register.php` with `license_key`). The
  account gets the key's time and device limit, and the key is used up: it turns `redeemed`
  and can no longer sign in on its own. Required when the application turned on "Sign-up needs
  a license key"; `RegisterAccountAsync` then fails with `KEY_REQUIRED`.
- `PwfClient.RedeemKeyAsync(username, password, licenseKey)` and
  `PwfClient.RedeemKeyAsync(licenseKey)` (the account signed in with `AccountLoginAsync`) —
  add a key's time to an account (`POST /api/auth/account-redeem.php`), also after it has
  expired. The application decides whether the time goes on top of the time left or starts
  from now, and whether the account takes the key's device limit. Banning a used key in the
  dashboard takes its time back.
- `PwfErrorCodes`: `KeyRequired`, `KeyAlreadyUsed`, `KeyInUse`, `KeyRedeemed`,
  `AlreadyLifetime`, `UsernameExists`.

### Changed

- `User-Agent: PWFAuth-dotnet/1.3.0 (+https://pwfauth.com)`.

## 1.2.0 — 2026-10-01

### Added

- A wrong system clock repairs itself. When a request's timestamp is more than five minutes
  off, the server's plain `CRYPTO_ERROR` refusal now also carries `"reason": "CLOCK_SKEW"` and
  `server_time`. The client shifts its timestamps by the difference
  (`CryptoEnvelope.ClockOffsetSeconds`) and sends the request once more, so signing in and the
  heartbeat work on a PC whose date or time is wrong. Only one retry per call, and only for a
  plain reply.
- `PwfClientOptions.AutoCorrectClock` (default `true`). Set it to `false` for the 1.1
  behaviour: nothing works until the clock is corrected, and the heartbeat ends the session
  with `CLOCK_SKEW`. The server's time in the refusal is not signed, so whoever controls the
  machine's network can move the client's clock with it — as they can by changing the system
  clock.
- `CryptoEnvelope.ClockOffsetSeconds`: the shift applied when stamping requests and checking
  replies.

### Changed

- `User-Agent: PWFAuth-dotnet/1.2.0 (+https://pwfauth.com)`.

## 1.1.0 — 2026-09-26

### Added

- `PwfClient.ResetHardwareIdAsync(licenseKey, reason)` — instant self-service hardware-ID
  reset (`POST /api/customer/reset-hwid.php`), so a customer can move a license to a new
  PC without waiting for the developer. It unbinds every device of the key and ends all of
  its sessions. Subject to the application's policy: the developer can turn it off and sets
  the cooldown between resets (12 hours by default). Typical use: `LoginAsync` fails with
  `HWID_MISMATCH` or `DEVICE_LIMIT` → `ResetHardwareIdAsync` → `LoginAsync` again.
- `PwfSecurityException` (a `PwfException`), raised when an encrypted endpoint's reply is
  not encrypted but claims success.
- `PwfClientOptions.RaiseEventsOnCapturedContext` (default `true`).
- `PwfClientOptions.MaxRateLimitedBeats` (default 10): how many heartbeats in a row may be
  answered with a plain HTTP 429 before the session ends with `NETWORK_LOST`.
- `PwfErrorCodes`: `DeviceLimit` (`DEVICE_LIMIT`), `OpenAccessLimit` (`OPEN_ACCESS_LIMIT`),
  `KeyNotActive` (`KEY_NOT_ACTIVE`), `NoHwid` (`NO_HWID`), `RateLimited` (`RATE_LIMITED`),
  `SelfResetDisabled` (`SELF_RESET_DISABLED`). None of them ends a session.
- `PwfErrorCodes.ClockSkew` (`CLOCK_SKEW`), raised by the client through `SessionEnded` when
  the server keeps refusing heartbeats because this computer's clock is wrong.
- Every request sends `User-Agent: PWFAuth-dotnet/1.1.0 (+https://pwfauth.com)`. It is set
  per request; a caller-supplied `HttpClient` keeps its `DefaultRequestHeaders`.
- Unit tests (`tests/PWFAuth.Tests`), run by the publish workflow before packing.

### Changed

- **Security:** `PostEnvelopeAsync` and `GetEnvelopeAsync` — and so `LoginAsync`,
  `CheckKeyAsync`, `HeartbeatAsync`, `LogoutAsync`, `GetAppInfoAsync`, `GetTextsAsync`,
  `GetSlidesAsync`, `CheckUpdateAsync` and `TrackSocialClickAsync` — throw
  `PwfSecurityException` when a reply is plain JSON with `"success": true`. The server
  encrypts every reply of these endpoints once it has verified the request, so such a reply
  came from a proxy, a hosts-file redirect or a fake server; before 1.1.0 it signed the
  user in. Inside the heartbeat it counts as a failed beat. Plain failure replies are still
  returned as failed responses.
- `SessionEnded` is raised through the `SynchronizationContext` that was current when
  `StartHeartbeat()` (or `RunHeartbeatAsync`) was called — the UI thread in WinForms/WPF,
  so handlers may touch controls directly. Without a context (console apps, services) it is
  raised on the heartbeat thread, as before.
- A caller-supplied `HttpClient` is no longer modified: its `Timeout` is left as it is
  (setting it threw once that client had sent a request). `PwfClientOptions.Timeout` now
  applies only to the `HttpClient` the client creates; set your own client's timeout yourself.

### Deprecated

- `RequestHardwareResetAsync` — it queues a request that the PWF Auth dashboard does not
  show yet, so nobody can approve it. It still works; use `ResetHardwareIdAsync`.

### Fixed

- **Security — the kill switch could be dodged by changing the clock.** The heartbeat
  treated plain (unencrypted) refusals as transient and reset its failure count on them.
  The server's replay check answers a clock more than five minutes off with exactly such a
  refusal (HTTP 400 `CRYPTO_ERROR`, "Request expired"), so moving the clock after signing in
  kept the application running forever and deaf to bans; a proxy answering plain failures
  did the same. Now only an encrypted reply counts as an answer and resets the counts:
  `MaxHeartbeatFailures` beats in a row without one end the session with `CLOCK_SKEW` when
  every plain refusal among them blamed the clock, otherwise with `NETWORK_LOST`. Plain
  HTTP 429 replies (and non-JSON 429 pages) use the separate `MaxRateLimitedBeats` budget,
  and the two kinds never reset each other. Encrypted replies with an unknown error code
  stay transient.
- The `LogoutAsync` and `Dispose` docs said logging out frees the device seat. It ends the
  session only; the key stays bound to the machine. `ResetHardwareIdAsync` moves it.
- The samples read the test app's secret and license key from the `PWFAUTH_APP_SECRET` and
  `PWFAUTH_TEST_KEY` environment variables instead of hard-coding them.

## 1.0.1 — 2026-08-02

Documentation only — no code change from 1.0.0.

- README: "What the login reply contains" — the licence fields `LoginAsync` returns
  (expiry, days remaining, status, feature flags), with C# and VB.NET samples that handle
  the `null` `expires_at` of lifetime keys correctly.

## 1.0.0 — 2026-08-02

First stable release; no API change from 1.0.0-preview.1.

- License-key activation with hardware-ID binding and multi-device support.
- Encrypted sessions over the AES-256-CBC + HMAC-SHA256 envelope.
- Server-driven kill switch (ban, pause, expire, HWID reset, maintenance) with a
  consecutive-failure guard, so an unreachable server ends the session instead of leaving
  the app running.
- Free trials, remote texts and slides, OTA update checks.

## 1.0.0-preview.1 — 2026-08-02

First public preview. Session kill switch (ban/pause/expire/HWID-reset/maintenance) plus a
consecutive-failure guard so an unreachable server ends the session instead of leaving the
app running.
