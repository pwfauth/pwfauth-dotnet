using System;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace PWFAuth.Tests
{
    /// <summary>
    /// Protected files and modules: POST /api/auth/resource.php in the envelope, with the session id and the name.
    /// GetResourceAsync returns the bytes after checking the SHA-256 the server sent; LoadModuleAsync loads a .NET
    /// module from those bytes, in memory, and only when the server says the file is a module.
    /// </summary>
    public class ResourceTests
    {
        private const string ResPath = "/api/auth/resource.php";

        private static string Hex(byte[] b)
        {
            using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(b)).Replace("-", string.Empty).ToLowerInvariant();
        }

        private static string Reply(string name, byte[] data, bool module, string? sha = null)
        {
            return JsonSerializer.Serialize(new
            {
                success = true, name, size = data.Length, sha256 = sha ?? Hex(data), is_text = false, is_module = module,
                data = Convert.ToBase64String(data),
            });
        }

        private static async Task<Rig> SignedInRig(Func<RecordedRequest, HttpResponseMessage> onRes)
        {
            var rig = new Rig(r => r.Uri.AbsolutePath == ResPath ? onRes(r) : FakeServer.Enveloped(FakeServer.LoginOk()));
            await rig.Client.LoginAsync(FakeServer.LicenseKey);
            return rig;
        }

        private static byte[] ModuleBytes() => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "module", "PWFAuth.TestModule.dll"));

        [Fact]
        public async Task GetResource_TakesAFileOfSeveralMB_UnderItsOwn24MBLimit()
        {
            // 1.11.1: every other reply stops at 4 MB; this one carries the file, base64 twice
            byte[] file = new byte[6 * 1024 * 1024];
            new Random(7).NextBytes(file);
            using Rig rig = await SignedInRig(_ => FakeServer.Enveloped(Reply("big.pak", file, false)));

            Assert.Equal(file, await rig.Client.GetResourceAsync("big.pak"));
        }

        [Fact]
        public async Task GetResource_PostsSessionAndName_AndReturnsTheBytes()
        {
            byte[] file = { 1, 2, 3, 4, 5 };
            using Rig rig = await SignedInRig(_ => FakeServer.Enveloped(Reply("license-data.bin", file, false)));

            byte[] got = await rig.Client.GetResourceAsync("license-data.bin");

            Assert.Equal(file, got);
            RecordedRequest request = Assert.Single(rig.Handler.Requests, r => r.Uri.AbsolutePath == ResPath);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.True(CryptoEnvelope.LooksLikeEnvelope(request.Body!));
            using JsonDocument doc = JsonDocument.Parse(FakeServer.DecryptRequest(request));
            Assert.Equal("sess-123", doc.RootElement.GetProperty("session_id").GetString());
            Assert.Equal("license-data.bin", doc.RootElement.GetProperty("name").GetString());
        }

        [Fact]
        public async Task GetResource_RefusesBytesThatDoNotMatchTheirSha256()
        {
            using Rig rig = await SignedInRig(_ => FakeServer.Enveloped(Reply("x.bin", new byte[] { 9, 9 }, false, sha: new string('0', 64))));

            await Assert.ThrowsAsync<PwfSecurityException>(() => rig.Client.GetResourceAsync("x.bin"));
        }

        [Fact]
        public async Task GetResource_ARefusal_ThrowsPwfRefusedException_WithTheServersCode()
        {
            using Rig rig = await SignedInRig(_ => FakeServer.Enveloped("{\"success\":false,\"error_code\":\"NOT_FOUND\",\"message\":\"No such file.\"}"));

            PwfRefusedException ex = await Assert.ThrowsAsync<PwfRefusedException>(() => rig.Client.GetResourceAsync("nope.bin"));

            Assert.Equal("NOT_FOUND", ex.ErrorCode);
        }

        [Fact]
        public async Task LoadModule_LoadsTheAssemblyFromMemory_AndItsCodeRuns()
        {
            byte[] dll = ModuleBytes();
            // the server adds the customer's mark after the last byte (a PE file allows trailing data)
            byte[] marked = new byte[dll.Length + 40];
            Buffer.BlockCopy(dll, 0, marked, 0, dll.Length);
            byte[] mark = System.Text.Encoding.ASCII.GetBytes("\nPWFT-0123456789abcdef0123456789abcdef\n");
            Buffer.BlockCopy(mark, 0, marked, dll.Length, mark.Length);
            using Rig rig = await SignedInRig(_ => FakeServer.Enveloped(Reply("Core.dll", marked, true)));

            Assembly asm = await rig.Client.LoadModuleAsync("Core.dll");

            Assert.Equal("PWFAuth.TestModule", asm.GetName().Name);
            Assert.Equal(string.Empty, asm.Location);                    // loaded from memory: there is no file
            Type hello = asm.GetType("PWFAuth.TestModule.Hello", throwOnError: true)!;
            Assert.Equal("hello rana from the module", hello.GetMethod("Say")!.Invoke(null, new object[] { "rana" }));
        }

        [Fact]
        public async Task LoadModule_RefusesAFileThatIsNotAModule_AndNeverLoadsIt()
        {
            using Rig rig = await SignedInRig(_ => FakeServer.Enveloped(Reply("data.bin", ModuleBytes(), module: false)));

            PwfSecurityException ex = await Assert.ThrowsAsync<PwfSecurityException>(() => rig.Client.LoadModuleAsync("data.bin"));

            Assert.Contains("not a module", ex.Message);
        }

        [Fact]
        public async Task WithoutASession_OrWithoutAName_ItNeverCallsTheServer()
        {
            using var rig = new Rig(_ => FakeServer.Enveloped("{\"success\":true}"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Client.GetResourceAsync("a.bin"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Client.LoadModuleAsync("a.dll"));
            Assert.Empty(rig.Handler.Requests);

            using Rig signedIn = await SignedInRig(_ => FakeServer.Enveloped("{\"success\":true}"));
            await Assert.ThrowsAsync<ArgumentException>(() => signedIn.Client.GetResourceAsync(""));
            await Assert.ThrowsAsync<ArgumentException>(() => signedIn.Client.LoadModuleAsync(""));
            Assert.DoesNotContain(signedIn.Handler.Requests, r => r.Uri.AbsolutePath == ResPath);
        }
    }
}
