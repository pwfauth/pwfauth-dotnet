using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace PWFAuth
{
    /// <summary>
    /// Produces the stable per-machine identifier a license binds to
    /// </summary>
    /// <remarks>
    /// <para>
    /// Deliberately free of extra package dependencies and of <c>wmic</c>, which is deprecated and has been removed from
    /// Windows 11 24H2. Windows reads the cryptography MachineGuid from the 64-bit view of the registry through the
    /// registry API itself, so a 32-bit process (a .NET Framework app with "Prefer 32-bit", the default for WinForms)
    /// reads the same value as a 64-bit one, and no reg.exe found on the PATH or in the working folder can answer in its
    /// place. Linux reads /etc/machine-id, macOS the platform UUID. Supply your own via
    /// <see cref="PwfClientOptions.HardwareId"/> if you need a different binding policy
    /// </para>
    /// <para>
    /// 1.10.0: no stand-in. When Windows gives no MachineGuid, <see cref="Get"/> throws
    /// <see cref="PwfHardwareIdException"/> instead of returning the machine name ("unknown-machine" when even that
    /// failed), which other PCs can share. Linux or macOS without a machine id (some containers) uses the machine name,
    /// and throws when there is none either
    /// </para>
    /// </remarks>
    public static class HardwareId
    {
        private const string CryptographyKey = @"SOFTWARE\Microsoft\Cryptography";
        private const string NoWindowsId = @"This PC has no Windows machine id (MachineGuid in HKLM\" + CryptographyKey + "), so a license cannot be bound to it";
        private const string NoOtherId = "This system has no machine id (/etc/machine-id) and no machine name, so a license cannot be bound to it";

        private static readonly object Gate = new object();
        private static string? _cached;
        private static string? _previous;
        private static bool _previousKnown;

        // What the id is read from. Fields so this library's own tests can stand in for a PC without a MachineGuid
        private static Func<string> _readMachineGuid = ReadMachineGuid;
        private static Func<string> _readLegacyWindowsId = LegacyWindowsId;
        private static Func<string> _machineName = () => Environment.MachineName;

        /// <summary>
        /// Returns the machine identifier, computed once per process
        /// </summary>
        /// <exception cref="PwfHardwareIdException">
        /// Windows gave no MachineGuid, or a Linux or macOS system has neither a machine id nor a machine name
        /// </exception>
        public static string Get()
        {
            string? cached = _cached;
            if (cached != null) return cached;

            bool windows = IsWindows();
            string value = Resolve().Trim();
            if (value.Length == 0 && !windows) value = SafeMachineName();
            if (value.Length == 0) throw new PwfHardwareIdException(windows ? NoWindowsId : NoOtherId);
            _cached = value;
            return value;
        }

        /// <summary>
        /// The id PWFAuth 1.9.0 and older sent from this machine, when it is not the one <see cref="Get"/> returns;
        /// otherwise null
        /// </summary>
        /// <remarks>
        /// Only Windows can differ. Those versions ran <c>reg</c> found on the PATH: in a 32-bit process on 64-bit
        /// Windows (a .NET Framework app with "Prefer 32-bit") that reads the 32-bit view of the registry, where
        /// MachineGuid is missing, so they sent the machine name, as they did where a policy blocks reg.exe.
        /// <see cref="PwfClient"/> sends this id as <c>hwid_prev</c> when it signs in, and the server moves a key, an
        /// account or a trial still bound to it to the new id once, so the customer keeps the same device seat
        /// </remarks>
        public static string? GetPrevious()
        {
            lock (Gate)
            {
                if (_previousKnown) return _previous;
                string? found = null;
                if (IsWindows())
                {
                    string current;
                    try { current = Get(); }
                    catch (PwfHardwareIdException) { current = string.Empty; }
                    string old = current.Length > 0 ? (_readLegacyWindowsId() ?? string.Empty).Trim() : string.Empty;
                    if (old.Length > 0 && !string.Equals(old, current, StringComparison.Ordinal)) found = old;
                }
                _previous = found;
                _previousKnown = true;
                return found;
            }
        }

        private static bool IsWindows()
        {
#if NET8_0_OR_GREATER
            return OperatingSystem.IsWindows();
#else
            return Environment.OSVersion.Platform == PlatformID.Win32NT;
#endif
        }

        private static string Resolve()
        {
            try
            {
#if NET8_0_OR_GREATER
                if (OperatingSystem.IsWindows()) return _readMachineGuid() ?? string.Empty;
                if (OperatingSystem.IsLinux()) return ReadFile("/etc/machine-id");
                if (OperatingSystem.IsMacOS()) return MacPlatformUuid();
#else
                PlatformID platform = Environment.OSVersion.Platform;
                if (platform == PlatformID.Win32NT) return _readMachineGuid() ?? string.Empty;
                if (File.Exists("/etc/machine-id")) return ReadFile("/etc/machine-id");
                if (Directory.Exists("/System/Library")) return MacPlatformUuid();
#endif
            }
            catch (Exception)
            {
                // A probe that fails gives no id: Windows then refuses, Linux and macOS use the machine name
            }
            return string.Empty;
        }

        // The registry API rather than Microsoft.Win32.Registry, which is a separate package on netstandard2.0
        private const int KeyQueryValue = 0x0001;
        private const int KeyWow64_64Key = 0x0100;   // the 64-bit view; ignored on 32-bit Windows
        private const int RegSz = 1;
        private static readonly IntPtr HkeyLocalMachine = new IntPtr(unchecked((int)0x80000002));

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int RegOpenKeyExW(IntPtr hKey, string lpSubKey, int ulOptions, int samDesired, out IntPtr phkResult);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int RegQueryValueExW(IntPtr hKey, string lpValueName, IntPtr lpReserved, out int lpType,
            [Out] byte[]? lpData, ref int lpcbData);

        [DllImport("advapi32.dll", ExactSpelling = true)]
        private static extern int RegCloseKey(IntPtr hKey);

        private static string ReadMachineGuid()
        {
            if (RegOpenKeyExW(HkeyLocalMachine, CryptographyKey, 0, KeyQueryValue | KeyWow64_64Key, out IntPtr key) != 0)
                return string.Empty;
            try
            {
                int size = 0;
                if (RegQueryValueExW(key, "MachineGuid", IntPtr.Zero, out int type, null, ref size) != 0
                    || type != RegSz || size <= 0 || size > 4096)
                    return string.Empty;
                var data = new byte[size];
                if (RegQueryValueExW(key, "MachineGuid", IntPtr.Zero, out type, data, ref size) != 0 || type != RegSz)
                    return string.Empty;
                string value = Encoding.Unicode.GetString(data, 0, Math.Min(size, data.Length));
                int end = value.IndexOf('\0');
                return (end >= 0 ? value.Substring(0, end) : value).Trim();
            }
            finally
            {
                RegCloseKey(key);
            }
        }

        // What 1.9.0 and older computed on Windows: reg.exe in the process's own view, else the machine name. reg.exe now
        // comes from the system folder by its full path, and their "unknown-machine" is never sent
        private static string LegacyWindowsId()
        {
            string output = RunCommand(Path.Combine(Environment.SystemDirectory, "reg.exe"),
                @"query HKLM\" + CryptographyKey + " /v MachineGuid");
            string value = RegSzValue(output);
            return value.Length > 0 ? value : SafeMachineName();
        }

        private static string RegSzValue(string output)
        {
            // "    MachineGuid    REG_SZ    2f5a1c8e-...."
            if (string.IsNullOrEmpty(output)) return string.Empty;
            int marker = output.IndexOf("REG_SZ", StringComparison.OrdinalIgnoreCase);
            return marker < 0 ? string.Empty : output.Substring(marker + "REG_SZ".Length).Trim();
        }

        private static string MacPlatformUuid()
        {
            string output = RunCommand("/usr/sbin/ioreg", "-rd1 -c IOPlatformExpertDevice");
            const string key = "IOPlatformUUID";
            int at = output.IndexOf(key, StringComparison.Ordinal);
            if (at < 0) return string.Empty;
            int open = output.IndexOf('"', at + key.Length);
            if (open < 0) return string.Empty;
            open = output.IndexOf('"', open + 1);
            if (open < 0) return string.Empty;
            int close = output.IndexOf('"', open + 1);
            return close > open ? output.Substring(open + 1, close - open - 1) : string.Empty;
        }

        private static string ReadFile(string path)
        {
            try { return File.Exists(path) ? File.ReadAllText(path).Trim() : string.Empty; }
            catch (Exception) { return string.Empty; }
        }

        private static string RunCommand(string fileName, string arguments)
        {
            try
            {
                var psi = new ProcessStartInfo(fileName, arguments)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,   // no console flash in a WinForms/WPF app
                };
                using (Process? proc = Process.Start(psi))
                {
                    if (proc == null) return string.Empty;
                    string output = proc.StandardOutput.ReadToEnd();
                    if (!proc.WaitForExit(5000))
                    {
                        try { proc.Kill(); } catch (Exception) { }
                        return string.Empty;
                    }
                    return output;
                }
            }
            catch (Exception) { return string.Empty; }
        }

        private static string SafeMachineName()
        {
            try { return (_machineName() ?? string.Empty).Trim(); }
            catch (Exception) { return string.Empty; }
        }
    }
}
