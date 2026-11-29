using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Win32;
using Xunit;

namespace PWFAuth.Tests
{
    /// <summary>
    /// 1.10.0: the hardware id has no stand-in any more, Windows reads the MachineGuid of the 64-bit view through the
    /// registry API, and the id 1.9.0 and older sent from this PC goes along as hwid_prev at sign-in
    /// </summary>
    public class HardwareIdTests
    {
        private const string Guid = "6f1c2b3a-0d4e-4f5a-8b6c-7d8e9f0a1b2c";
        private const string AccountLoginPath = "/api/auth/account-login.php";
        private const string TrialPath = "/api/auth/trial.php";
        private const string UpdatePath = "/api/update/check.php";

        /// <summary>Stands in for what this PC answers, and puts the real readers and caches back afterwards</summary>
        private sealed class MachineScope : IDisposable
        {
            private static readonly string[] Names =
                { "_cached", "_previous", "_previousKnown", "_readMachineGuid", "_readLegacyWindowsId", "_machineName" };
            private readonly object?[] _saved;

            public MachineScope(Func<string>? guid = null, Func<string>? legacy = null, Func<string>? name = null)
            {
                _saved = Names.Select(n => Field(n).GetValue(null)).ToArray();
                Field("_cached").SetValue(null, null);
                Field("_previous").SetValue(null, null);
                Field("_previousKnown").SetValue(null, false);
                if (guid != null) Field("_readMachineGuid").SetValue(null, guid);
                if (legacy != null) Field("_readLegacyWindowsId").SetValue(null, legacy);
                if (name != null) Field("_machineName").SetValue(null, name);
            }

            public static Func<string> RealLegacyReader => (Func<string>)Field("_readLegacyWindowsId").GetValue(null)!;

            private static FieldInfo Field(string name) =>
                typeof(HardwareId).GetField(name, BindingFlags.NonPublic | BindingFlags.Static)
                ?? throw new InvalidOperationException("HardwareId has no field " + name);

            public void Dispose()
            {
                for (int i = 0; i < Names.Length; i++) Field(Names[i]).SetValue(null, _saved[i]);
            }
        }

        private static string RegQuery(string exe, string extra = "")
        {
            var psi = new ProcessStartInfo(exe, @"query HKLM\SOFTWARE\Microsoft\Cryptography /v MachineGuid " + extra)
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            };
            using Process proc = Process.Start(psi)!;
            string output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit();
            int at = output.IndexOf("REG_SZ", StringComparison.OrdinalIgnoreCase);
            return at < 0 ? string.Empty : output.Substring(at + 6).Trim();
        }

        private static Rig MachineRig()
        {
            return new Rig(req =>
            {
                if (req.Path == FakeServer.LoginPath) return FakeServer.Enveloped(FakeServer.LoginOk());
                if (req.Path == AccountLoginPath) return FakeServer.Plain(FakeServer.LoginOk());
                if (req.Path == TrialPath) return FakeServer.Plain("{\"success\":true,\"license_key\":\"T\"}");
                return FakeServer.Enveloped("{\"success\":true}");
            }, o => o.HardwareId = null);
        }

        private static JsonElement Sent(Rig rig, string path)
        {
            RecordedRequest request = rig.Handler.Requests.Single(r => r.Path == path);
            string json = path == FakeServer.LoginPath || path == UpdatePath ? FakeServer.DecryptRequest(request) : request.Body!;
            return JsonDocument.Parse(json).RootElement.Clone();
        }

        [Fact]
        public void Windows_SendsTheMachineGuidOfThe64BitView()
        {
            if (!OperatingSystem.IsWindows()) return;
            using var scope = new MachineScope();
            using RegistryKey hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using RegistryKey? key = hive.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            Assert.Equal(key?.GetValue("MachineGuid") as string, HardwareId.Get());
        }

        [Fact]
        public void Windows_WithoutAMachineGuid_ThrowsInsteadOfSendingTheMachineName()
        {
            if (!OperatingSystem.IsWindows()) return;
            using var scope = new MachineScope(guid: () => string.Empty, name: () => "DESKTOP-OLD");
            PwfHardwareIdException e = Assert.Throws<PwfHardwareIdException>(() => HardwareId.Get());
            Assert.IsAssignableFrom<PwfException>(e);
            Assert.Contains("MachineGuid", e.Message);
            Assert.NotEqual('.', e.Message[e.Message.Length - 1]);
        }

        [Fact]
        public void Windows_WhenTheRegistryReadFails_Throws()
        {
            if (!OperatingSystem.IsWindows()) return;
            using var scope = new MachineScope(guid: () => throw new UnauthorizedAccessException("denied"));
            Assert.Throws<PwfHardwareIdException>(() => HardwareId.Get());
        }

        [Fact]
        public void TheIdIsReadOnce()
        {
            int reads = 0;
            using var scope = new MachineScope(guid: () => { reads++; return Guid; });
            if (!OperatingSystem.IsWindows()) return;
            Assert.Equal(Guid, HardwareId.Get());
            Assert.Equal(Guid, HardwareId.Get());
            Assert.Equal(1, reads);
        }

        [Fact]
        public void Previous_IsTheMachineName_WhenTheOldReadFoundNothing()
        {
            if (!OperatingSystem.IsWindows()) return;
            using var scope = new MachineScope(guid: () => Guid, legacy: () => " DESKTOP-OLD ");
            Assert.Equal("DESKTOP-OLD", HardwareId.GetPrevious());
        }

        [Fact]
        public void Previous_IsNull_WhenTheOldReadFoundTheSameGuid()
        {
            if (!OperatingSystem.IsWindows()) return;
            using var scope = new MachineScope(guid: () => Guid, legacy: () => Guid);
            Assert.Null(HardwareId.GetPrevious());
        }

        [Fact]
        public void Previous_IsNull_WhenThisPcHasNoIdNow()
        {
            if (!OperatingSystem.IsWindows()) return;
            using var scope = new MachineScope(guid: () => string.Empty, legacy: () => "DESKTOP-OLD");
            Assert.Null(HardwareId.GetPrevious());
        }

        [Fact]
        public void NoMachineName_GivesNothing_NeverUnknownMachine()
        {
            using var scope = new MachineScope(name: () => throw new InvalidOperationException("no name"));
            MethodInfo safeName = typeof(HardwareId).GetMethod("SafeMachineName", BindingFlags.NonPublic | BindingFlags.Static)!;
            Assert.Equal(string.Empty, safeName.Invoke(null, null));
        }

        [Fact]
        public void A64BitProcess_HasNothingToMove()
        {
            if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess) return;
            using var scope = new MachineScope();
            Assert.Equal(HardwareId.Get(), MachineScope.RealLegacyReader());
            Assert.Null(HardwareId.GetPrevious());
        }

        [Fact]
        public void The32BitRegistryView_HasNoMachineGuid_WhichIsWhyOldVersionsSentTheMachineName()
        {
            if (!OperatingSystem.IsWindows()) return;
            string wow = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SysWOW64", "reg.exe");
            if (!File.Exists(wow)) return;
            string inThe32BitView = RegQuery(wow);
            if (inThe32BitView.Length > 0) return;   // this PC has one there too
            Assert.NotEmpty(RegQuery(Path.Combine(Environment.SystemDirectory, "reg.exe"), "/reg:64"));
        }

        [Fact]
        public async Task LoginAccountLoginAndTrial_SendThePreviousId()
        {
            if (!OperatingSystem.IsWindows()) return;
            using var scope = new MachineScope(guid: () => Guid, legacy: () => "DESKTOP-OLD");
            using Rig rig = MachineRig();
            Assert.True((await rig.Client.LoginAsync(FakeServer.LicenseKey)).Success);
            Assert.True((await rig.Client.AccountLoginAsync("alice", "s3cret-pass")).Success);
            Assert.True((await rig.Client.CreateTrialAsync()).Success);
            foreach (string path in new[] { FakeServer.LoginPath, AccountLoginPath, TrialPath })
            {
                JsonElement body = Sent(rig, path);
                Assert.Equal(Guid, body.GetProperty("hwid").GetString());
                Assert.Equal("DESKTOP-OLD", body.GetProperty("hwid_prev").GetString());
            }
        }

        [Fact]
        public async Task CheckUpdate_SendsOnlyTheId()
        {
            if (!OperatingSystem.IsWindows()) return;
            using var scope = new MachineScope(guid: () => Guid, legacy: () => "DESKTOP-OLD");
            using Rig rig = MachineRig();
            await rig.Client.CheckUpdateAsync("1.0.0");
            JsonElement body = Sent(rig, UpdatePath);
            Assert.Equal(Guid, body.GetProperty("hwid").GetString());
            Assert.False(body.TryGetProperty("hwid_prev", out _));
        }

        [Fact]
        public async Task AnIdOfYourOwn_SendsNoPreviousId_AndReadsNothingFromThePc()
        {
            int reads = 0;
            using var scope = new MachineScope(guid: () => { reads++; return Guid; }, legacy: () => { reads++; return "DESKTOP-OLD"; });
            using var rig = new Rig(_ => FakeServer.Enveloped(FakeServer.LoginOk()));
            await rig.Client.LoginAsync(FakeServer.LicenseKey);
            JsonElement body = Sent(rig, FakeServer.LoginPath);
            Assert.Equal(FakeServer.HardwareId, body.GetProperty("hwid").GetString());
            Assert.False(body.TryGetProperty("hwid_prev", out _));
            Assert.Equal(0, reads);
        }

        [Fact]
        public async Task TheSameIdAsBefore_SendsNoPreviousId()
        {
            if (!OperatingSystem.IsWindows()) return;
            using var scope = new MachineScope(guid: () => Guid, legacy: () => Guid);
            using Rig rig = MachineRig();
            await rig.Client.LoginAsync(FakeServer.LicenseKey);
            Assert.False(Sent(rig, FakeServer.LoginPath).TryGetProperty("hwid_prev", out _));
        }

        [Fact]
        public async Task APcWithoutAnId_FailsAtSignIn_NotInTheConstructor()
        {
            if (!OperatingSystem.IsWindows()) return;
            using var scope = new MachineScope(guid: () => string.Empty, legacy: () => "DESKTOP-OLD");
            using Rig rig = MachineRig();
            await Assert.ThrowsAsync<PwfHardwareIdException>(() => rig.Client.LoginAsync(FakeServer.LicenseKey));
            await Assert.ThrowsAsync<PwfHardwareIdException>(() => rig.Client.AccountLoginAsync("alice", "s3cret-pass"));
            await Assert.ThrowsAsync<PwfHardwareIdException>(() => rig.Client.CreateTrialAsync());
            Assert.Throws<PwfHardwareIdException>(() => rig.Client.HardwareId);
            Assert.Empty(rig.Handler.Requests);
            Assert.False(rig.Client.IsSignedIn);
        }
    }
}
