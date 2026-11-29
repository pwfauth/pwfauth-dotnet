using System.Threading.Tasks;
using Xunit;

namespace PWFAuth.Tests
{
    /// <summary>
    /// Support ID (1.9.0): the 8-digit number of the signed-in key or account, from user.support_id in the sign-in reply,
    /// for the program to show so customers give support that number instead of their key.
    /// </summary>
    public class SupportIdTests
    {
        private const string AccountLoginPath = "/api/auth/account-login.php";

        private static string LoginWithUser(string userJson)
        {
            string ok = FakeServer.LoginOk();
            return ok.Substring(0, ok.Length - 1) + ",\"user\":" + userJson + "}";
        }

        [Fact]
        public async Task KeySignIn_TakesTheSupportId()
        {
            using var rig = new Rig(_ => FakeServer.Enveloped(LoginWithUser("{\"license_key\":\"" + FakeServer.LicenseKey + "\",\"support_id\":\"48271935\"}")));
            Assert.Null(rig.Client.SupportId);
            await rig.Client.LoginAsync(FakeServer.LicenseKey);
            Assert.Equal("48271935", rig.Client.SupportId);
        }

        [Fact]
        public async Task AccountSignIn_TakesTheAccountsSupportId()
        {
            using var rig = new Rig(req => req.Path == AccountLoginPath
                ? FakeServer.Plain(LoginWithUser("{\"username\":\"alice\",\"support_id\":\"61837204\"}"))
                : FakeServer.Plain("{\"success\":true}"));
            await rig.Client.AccountLoginAsync("alice", "s3cret-pass");
            Assert.Equal("61837204", rig.Client.SupportId);
        }

        [Fact]
        public async Task AnOlderServer_WithoutIt_LeavesItNull()
        {
            using var rig = new Rig(_ => FakeServer.Enveloped(FakeServer.LoginOk()));
            await rig.Client.LoginAsync(FakeServer.LicenseKey);
            Assert.True(rig.Client.IsSignedIn);
            Assert.Null(rig.Client.SupportId);
        }

        [Fact]
        public async Task SigningOut_ForgetsIt()
        {
            using var rig = new Rig(r => r.Uri.AbsolutePath == "/api/auth/login.php"
                ? FakeServer.Enveloped(LoginWithUser("{\"support_id\":\"48271935\"}"))
                : FakeServer.Enveloped("{\"success\":true}"));
            await rig.Client.LoginAsync(FakeServer.LicenseKey);
            Assert.Equal("48271935", rig.Client.SupportId);
            await rig.Client.LogoutAsync();
            Assert.Null(rig.Client.SupportId);
        }

        [Fact]
        public async Task AFailedSignIn_DoesNotSetIt()
        {
            using var rig = new Rig(_ => FakeServer.Enveloped("{\"success\":false,\"error_code\":\"INVALID_KEY\",\"message\":\"Invalid license key\",\"user\":{\"support_id\":\"48271935\"}}"));
            await rig.Client.LoginAsync(FakeServer.LicenseKey);
            Assert.Null(rig.Client.SupportId);
        }
    }
}
