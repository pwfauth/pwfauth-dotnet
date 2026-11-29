using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace PWFAuth
{
    /// <summary>
    /// An add-on the signed-in customer has: extra content they unlocked with an add-on key, on top of their licence
    /// key or account (App settings → Add-ons in the panel). Check it by <see cref="Code"/>, which never changes.
    /// </summary>
    public sealed class PwfAddon
    {
        /// <summary>What your program checks, e.g. "night_city". Set in the panel; it does not change once keys use it.</summary>
        public string Code { get; }

        /// <summary>The name you gave it in the panel, e.g. "Night City map pack". Fine to show to the customer.</summary>
        public string Name { get; }

        /// <summary>True when the customer has it for good.</summary>
        public bool IsLifetime { get; }

        /// <summary>When it ends (UTC), or null when <see cref="IsLifetime"/>.</summary>
        public DateTimeOffset? ExpiresAt { get; }

        /// <summary>Whole days left, or null when <see cref="IsLifetime"/>.</summary>
        public int? DaysRemaining { get; }

        /// <summary>Creates an add-on; the client builds these from the server's replies.</summary>
        /// <param name="code">Its code.</param>
        /// <param name="name">Its name.</param>
        /// <param name="isLifetime">For good.</param>
        /// <param name="expiresAt">When it ends, or null.</param>
        /// <param name="daysRemaining">Days left, or null.</param>
        public PwfAddon(string code, string name, bool isLifetime, DateTimeOffset? expiresAt, int? daysRemaining)
        {
            Code = code ?? string.Empty;
            Name = name ?? string.Empty;
            IsLifetime = isLifetime;
            ExpiresAt = expiresAt;
            DaysRemaining = daysRemaining;
        }

        /// <inheritdoc/>
        public override string ToString()
        {
            return IsLifetime ? Name + " (" + Code + ", for good)" : Name + " (" + Code + ", " + DaysRemaining + " days)";
        }

        internal static PwfAddon? From(JsonElement e)
        {
            if (e.ValueKind != JsonValueKind.Object) return null;
            string? code = Str(e, "code");
            if (string.IsNullOrEmpty(code)) return null;
            bool lifetime = e.TryGetProperty("lifetime", out JsonElement l) && l.ValueKind == JsonValueKind.True;
            DateTimeOffset? expires = null;
            string? exp = Str(e, "expires_at");
            if (!string.IsNullOrEmpty(exp) && DateTimeOffset.TryParse(exp, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset parsed))
            {
                expires = parsed;
            }
            int? days = e.TryGetProperty("days_remaining", out JsonElement d) && d.ValueKind == JsonValueKind.Number && d.TryGetInt32(out int n) ? n : (int?)null;
            return new PwfAddon(code!, Str(e, "name") ?? code!, lifetime || expires == null, lifetime ? null : expires, lifetime ? null : days);
        }

        /// <summary>The "addons" array of a reply; empty when the reply has none (an older server, or a refusal).</summary>
        internal static IReadOnlyList<PwfAddon> ListFrom(PwfResponse reply, string property = "addons")
        {
            var list = new List<PwfAddon>();
            if (reply.TryGetProperty(property, out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in arr.EnumerateArray())
                {
                    PwfAddon? a = From(item);
                    if (a != null) list.Add(a);
                }
            }
            return list.AsReadOnly();
        }

        /// <summary>True when the reply carries an "addons" list at all (sign-in, heartbeat and the add-on calls of a current server).</summary>
        internal static bool Has(PwfResponse reply)
        {
            return reply.TryGetProperty("addons", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array;
        }

        private static string? Str(JsonElement e, string name)
        {
            return e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        }
    }
}
