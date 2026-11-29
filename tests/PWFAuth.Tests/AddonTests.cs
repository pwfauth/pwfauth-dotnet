using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace PWFAuth.Tests
{
    /// <summary>
    /// Add-ons (1.8.0): extra content the signed-in customer unlocks with an add-on key, on the same session.
    /// POST /api/auth/redeem-addon.php and /api/auth/addons.php in the envelope, with the session id; the sign-in reply
    /// and every heartbeat carry the list.
    /// </summary>
    public class AddonTests
    {
        private const string RedeemPath = "/api/auth/redeem-addon.php";
        private const string ListPath = "/api/auth/addons.php";
        private const string NightCity = "{\"code\":\"night_city\",\"name\":\"Night City map pack\",\"lifetime\":true,\"expires_at\":null,\"days_remaining\":null}";
        private const string ProMode = "{\"code\":\"pro_mode\",\"name\":\"Pro mode\",\"lifetime\":false,\"expires_at\":\"2026-11-27T10:00:00Z\",\"days_remaining\":30}";

        private static string LoginWith(string addons)
        {
            string ok = FakeServer.LoginOk();
            return ok.Substring(0, ok.Length - 1) + ",\"addons\":[" + addons + "]}";
        }

        private static async Task<Rig> SignedInRig(Func<RecordedRequest, HttpResponseMessage> onAddon, string loginAddons = "")
        {
            var rig = new Rig(r => r.Uri.AbsolutePath == RedeemPath || r.Uri.AbsolutePath == ListPath
                ? onAddon(r)
                : FakeServer.Enveloped(LoginWith(loginAddons)));
            await rig.Client.LoginAsync(FakeServer.LicenseKey);
            return rig;
        }

        private static JsonElement Body(RecordedRequest request)
        {
            using JsonDocument doc = JsonDocument.Parse(FakeServer.DecryptRequest(request));
            return doc.RootElement.Clone();
        }

        [Fact]
        public async Task SignIn_TakesTheAddons_AndHasAddonChecksByCode()
        {
            using Rig rig = await SignedInRig(_ => FakeServer.Enveloped("{\"success\":true}"), NightCity + "," + ProMode);

            Assert.Equal(new[] { "night_city", "pro_mode" }, rig.Client.Addons.Select(a => a.Code).ToArray());
            Assert.True(rig.Client.HasAddon("night_city"));
            Assert.False(rig.Client.HasAddon("Night_City"));          // codes are exact
            Assert.False(rig.Client.HasAddon("neon_skins"));
            PwfAddon night = rig.Client.Addons[0];
            Assert.Equal("Night City map pack", night.Name);
            Assert.True(night.IsLifetime);
            Assert.Null(night.ExpiresAt);
            PwfAddon pro = rig.Client.Addons[1];
            Assert.False(pro.IsLifetime);
            Assert.Equal(new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero), pro.ExpiresAt);
            Assert.Equal(30, pro.DaysRemaining);
        }

        [Fact]
        public async Task AnOlderServer_WithoutAddons_LeavesTheListEmpty()
        {
            using var rig = new Rig(_ => FakeServer.Enveloped(FakeServer.LoginOk()));
            await rig.Client.LoginAsync(FakeServer.LicenseKey);
            Assert.Empty(rig.Client.Addons);
            Assert.False(rig.Client.HasAddon("night_city"));
        }

        [Fact]
        public async Task RedeemAddon_PostsSessionAndKey_InTheEnvelope_AndUpdatesTheList()
        {
            using Rig rig = await SignedInRig(_ => FakeServer.Enveloped(
                "{\"success\":true,\"message\":\"Night City map pack is yours\",\"addon\":" + NightCity + ",\"addons\":[" + NightCity + "]}"));

            PwfAddon added = await rig.Client.RedeemAddonAsync("  ncabc-12345-67890-xyzab ");

            RecordedRequest request = Assert.Single(rig.Handler.Requests, r => r.Uri.AbsolutePath == RedeemPath);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(new Uri(FakeServer.BaseUrl + RedeemPath), request.Uri);
            Assert.True(CryptoEnvelope.LooksLikeEnvelope(request.Body!));
            JsonElement body = Body(request);
            Assert.Equal("sess-123", body.GetProperty("session_id").GetString());
            Assert.Equal("ncabc-12345-67890-xyzab", body.GetProperty("addon_key").GetString());   // trimmed; the server upper-cases
            Assert.Equal(2, body.EnumerateObject().Count());
            Assert.Equal("night_city", added.Code);
            Assert.True(rig.Client.HasAddon("night_city"));
        }

        [Fact]
        public async Task RedeemAddon_Refused_ThrowsWithTheCode_AndKeepsTheList()
        {
            using Rig rig = await SignedInRig(_ => FakeServer.Enveloped(
                "{\"success\":false,\"error_code\":\"ADDON_KEY_USED\",\"message\":\"This add-on key has already been used\"}"), ProMode);

            PwfRefusedException ex = await Assert.ThrowsAsync<PwfRefusedException>(() => rig.Client.RedeemAddonAsync("USED-KEY"));
            Assert.Equal(PwfErrorCodes.AddonKeyUsed, ex.Response.ErrorCode);
            Assert.Equal("This add-on key has already been used", ex.Response.Message);
            Assert.Equal(new[] { "pro_mode" }, rig.Client.Addons.Select(a => a.Code).ToArray());
        }

        [Fact]
        public async Task AddonCalls_NeedASession_AndAKey()
        {
            using var rig = new Rig(r => FakeServer.Enveloped(r.Path == FakeServer.LoginPath ? FakeServer.LoginOk() : "{\"success\":true}"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Client.RedeemAddonAsync("ANY-KEY"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Client.GetAddonsAsync());
            await rig.Client.LoginAsync(FakeServer.LicenseKey);
            await Assert.ThrowsAsync<ArgumentException>(() => rig.Client.RedeemAddonAsync("  "));
            Assert.DoesNotContain(rig.Handler.Requests, r => r.Uri.AbsolutePath == RedeemPath);
        }

        [Fact]
        public async Task GetAddons_PostsTheSession_AndReplacesTheList()
        {
            using Rig rig = await SignedInRig(_ => FakeServer.Enveloped("{\"success\":true,\"addons\":[" + ProMode + "]}"), NightCity);

            IReadOnlyList<PwfAddon> list = await rig.Client.GetAddonsAsync();

            JsonElement body = Body(Assert.Single(rig.Handler.Requests, r => r.Uri.AbsolutePath == ListPath));
            Assert.Equal("sess-123", body.GetProperty("session_id").GetString());
            Assert.Equal(new[] { "pro_mode" }, list.Select(a => a.Code).ToArray());
            Assert.False(rig.Client.HasAddon("night_city"));
        }

        [Fact]
        public async Task Logout_ForgetsTheAddons()
        {
            using Rig rig = await SignedInRig(_ => FakeServer.Enveloped("{\"success\":true}"), NightCity);
            Assert.NotEmpty(rig.Client.Addons);
            await rig.Client.LogoutAsync();
            Assert.Empty(rig.Client.Addons);
        }

        [Fact]
        public async Task Heartbeats_UpdateTheList_AndRaiseAddonsChangedOnlyWhenItChanges()
        {
            Func<HttpResponseMessage> beat(string addons) => () => FakeServer.Enveloped("{\"success\":true,\"message\":\"Heartbeat received\",\"addons\":[" + addons + "]}");
            using var script = new HeartbeatScript(
                beat(string.Empty),                 // same as the sign-in: nothing new
                beat(NightCity),                    // given in the panel
                beat(NightCity),                    // unchanged
                beat(string.Empty));                // taken away
            using var rig = new Rig(script.Reply);
            await rig.Client.LoginAsync(FakeServer.LicenseKey);
            TestHelpers.SetHeartbeatInterval(rig.Client, 0);

            var seen = new List<string>();
            rig.Client.AddonsChanged += (sender, e) => { lock (seen) seen.Add(string.Join(",", rig.Client.Addons.Select(a => a.Code))); };

            Task loop = TestHelpers.RunWithContext(null, () => rig.Client.RunHeartbeatAsync(script.Stop.Token));
            await TestHelpers.WithTimeout(loop);

            lock (seen)
            {
                Assert.Equal(new[] { "night_city", string.Empty }, seen.ToArray());
            }
            Assert.True(rig.Client.IsSignedIn);
        }

        [Fact]
        public async Task AHeartbeatWithoutAList_KeepsTheOneFromSignIn()
        {
            using var script = new HeartbeatScript(() => FakeServer.Enveloped("{\"success\":true,\"message\":\"Heartbeat received\"}"));
            using var rig = new Rig(r => r.Path == FakeServer.LoginPath ? FakeServer.Enveloped(LoginWith(NightCity)) : script.Reply(r));
            await rig.Client.LoginAsync(FakeServer.LicenseKey);
            TestHelpers.SetHeartbeatInterval(rig.Client, 0);
            Task loop = TestHelpers.RunWithContext(null, () => rig.Client.RunHeartbeatAsync(script.Stop.Token));
            await TestHelpers.WithTimeout(loop);
            Assert.True(rig.Client.HasAddon("night_city"));
        }
    }
}
