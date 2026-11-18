using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Flow.Desktop;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

internal static class PrivateWinInetProbe
{
    [DllImport("advapi32.dll", CharSet=CharSet.Unicode)] static extern int RegLoadAppKeyW(
        string file, out SafeRegistryHandle result, int access, int options, int reserved);
    [DllImport("advapi32.dll")] static extern int RegOverridePredefKey(nint key, nint replacement);

    static void Need(int code) { if (code != 0) throw new Win32Exception(code); }

    public static int Run(string root)
    {
        var id = Guid.NewGuid().ToString("N");
        var directory = Directory.CreateDirectory(Path.GetFullPath(root)).FullName;
        var hiveName = Path.Combine(directory,"private-" + id + ".hiv");
        var marker = "probe-" + id + ".invalid:20444";
        var bypass = "bypass-" + id + ".invalid";
        if (File.Exists(hiveName)) throw new IOException("Expected a never-before-used app hive");
        Need(RegLoadAppKeyW(hiveName, out var hive, 0xF003F, 1, 0)); // REG_PROCESS_APPKEY, inaccessible by any other process.
        using (hive)
        using (var hiveRoot = RegistryKey.FromHandle(new SafeRegistryHandle(hive.DangerousGetHandle(), ownsHandle:false)))
        {
            // Populate through the private hive HANDLE only, without accessing or creating any actual HKCU key.
            const string sub = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
            using (var settings = hiveRoot.CreateSubKey(sub))
            {
                settings.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
                settings.SetValue("ProxyServer", marker);
                settings.SetValue("ProxyOverride", bypass);
                using var connections = settings.CreateSubKey("Connections");
                using var bytes = new MemoryStream();
                using var entry = new BinaryWriter(bytes, Encoding.ASCII, leaveOpen:true);
                entry.Write(70);
                entry.Write(1);
                entry.Write(3);
                foreach (var value in new[] { marker, bypass, "" })
                {
                    byte[] text = Encoding.ASCII.GetBytes(value);
                    entry.Write(text.Length);
                    entry.Write(text);
                }
                entry.Write(new byte[32]);
                connections.SetValue("DefaultConnectionSettings", bytes.ToArray(), RegistryValueKind.Binary);
            }
            var predefined = new IntPtr(unchecked((int)0x80000001)); // HKEY_CURRENT_USER in this process.
            Need(RegOverridePredefKey(predefined, hive.DangerousGetHandle()));
            try
            {
                var native = new WinInetSettings();
                var original = native.Read();
                if (original.Flags != 3 || original.Server != marker || original.Bypass != bypass)
                {
                    Console.WriteLine(JsonSerializer.Serialize(new { isolatedReadProven=false, nativeWrites=0,
                        flags=original.Flags, markerServer=original.Server==marker, markerBypass=original.Bypass==bypass }));
                    return 0;
                }
                var lease = new ProxyTakeover(native,original,24999);
                try
                {
                    lease.Attach();
                    using var settings = hiveRoot.OpenSubKey(sub);
                    if (!lease.IsCurrent() || !Equals(settings?.GetValue("ProxyServer"), lease.Target.Server))
                        throw new IOException("Attached route was not present in the private hive");
                }
                finally { lease.Release(); }
                if (native.Read()!=original) throw new IOException("Private hive did not round-trip");
                Console.WriteLine(JsonSerializer.Serialize(new { isolatedReadProven=true, nativeWrites=2, restored=true }));
                return 0;
            }
            finally { Need(RegOverridePredefKey(predefined,nint.Zero)); }
        }
    }
}
