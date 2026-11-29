using System.Threading.Tasks;
using Xunit;

namespace PWFAuth.Tests
{
    /// <summary>
    /// PWF-REPLY-V2 (1.11.0): every request asks for it, and a reply counts only when its signature also covers the
    /// query string, the Authorization header and the app secret that request carried. The replies are signed by
    /// tests/run-regression.py, honestly or with the lie the handler's SignAs names
    /// </summary>
    public class ReplyV2Tests
    {
        private const string AccountLoginPath = "/api/auth/account-login.php";
        private const string TextPath = "/api/app/text.php";

        [Fact]
        public async Task EveryRequestAsksForV2_AndAnHonestV2SignatureCounts()
        {
            using var rig = new Rig(_ => FakeServer.Enveloped(FakeServer.LoginOk()));
            var res = await rig.Client.LoginAsync(FakeServer.LicenseKey);
            Assert.True(res.Success);
            Assert.Equal("2", rig.Handler.Requests[0].Header("X-PWF-Reply-Version"));
        }

        [Fact]
        public async Task ABearerCallWithAnHonestSignatureWorks()
        {
            using var rig = new Rig(_ => FakeServer.Enveloped("{\"success\":true,\"texts\":{}}"));
            var res = await rig.Client.GetEnvelopeAsync(TextPath, FakeServer.LicenseKey);
            Assert.True(res.Success);
            Assert.Equal("Bearer " + FakeServer.LicenseKey, rig.Handler.Requests[0].Header("Authorization"));
        }

        [Fact]
        public async Task AV1SignatureForAV2Request_IsRefused()
        {
            using var rig = new Rig(_ => FakeServer.Enveloped(FakeServer.LoginOk()));
            rig.Handler.SignAs = "v1";
            await Assert.ThrowsAsync<PwfSecurityException>(() => rig.Client.LoginAsync(FakeServer.LicenseKey));
            Assert.False(rig.Client.IsSignedIn);
        }

        [Fact]
        public async Task APlainReplySignedForAnotherApp_IsRefused()
        {
            // a proxy that points account sign-in at its own app gets a reply signed for that app's secret
            using var rig = new Rig(req => FakeServer.Plain(FakeServer.LoginOk()));
            rig.Handler.SignAs = "other_app";
            await Assert.ThrowsAsync<PwfSecurityException>(() => rig.Client.AccountLoginAsync("alice", "s3cret-pass"));
            Assert.False(rig.Client.IsSignedIn);
        }

        [Fact]
        public async Task AReplySignedForAnotherBearerKey_IsRefused()
        {
            using var rig = new Rig(_ => FakeServer.Enveloped("{\"success\":true,\"texts\":{}}"));
            rig.Handler.SignAs = "other_key";
            await Assert.ThrowsAsync<PwfSecurityException>(() => rig.Client.GetEnvelopeAsync(TextPath, FakeServer.LicenseKey));
        }

        [Fact]
        public async Task AReplySignedOverAQueryStringTheRequestDidNotCarry_IsRefused()
        {
            using var rig = new Rig(_ => FakeServer.Enveloped("{\"success\":true}"));
            rig.Handler.SignAs = "added_query";
            await Assert.ThrowsAsync<PwfSecurityException>(() => rig.Client.GetAppInfoAsync());
        }
    }
}
