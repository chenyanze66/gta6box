using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace GTA6Box.Client.Core;

/// <summary>设备指纹 + 本地凭据。指纹由 MachineGuid、主机名、系统卷序列号组成，重装系统才变。</summary>
public sealed class DeviceIdentity
{
    public string Fingerprint { get; set; } = "";
    public string DeviceId { get; set; } = "";
    public string Token { get; set; } = "";
    public string FirstSeen { get; set; } = "";

    public static string ComputeFingerprint()
    {
        var fake = Environment.GetEnvironmentVariable("GTA6BOX_FAKE_FINGERPRINT");
        if (!string.IsNullOrWhiteSpace(fake)) return fake.Trim();
        var machine = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Cryptography", "MachineGuid", null) as string ?? "";
        var host = Environment.MachineName;
        var vol = VolumeSerial(Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\");
        var raw = machine + "|" + host + "|" + vol.ToString("X8");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash).ToLowerInvariant()[..32];
    }

    public static DeviceIdentity Load(string file)
    {
        if (File.Exists(file))
        {
            try
            {
                var loaded = JsonSerializer.Deserialize<DeviceIdentity>(File.ReadAllText(file));
                if (loaded is not null && loaded.Fingerprint.Length > 0) return loaded;
            }
            catch { }
        }
        return new DeviceIdentity { Fingerprint = ComputeFingerprint() };
    }

    public void Save(string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }

    public bool Registered => DeviceId.Length > 0 && Token.Length > 0;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformation(string root, StringBuilder? label, int labelSize,
        out uint serial, out uint maxLen, out uint flags, StringBuilder? fs, int fsSize);

    private static uint VolumeSerial(string root)
    {
        try
        {
            if (GetVolumeInformation(root, null, 0, out var serial, out _, out _, null, 0)) return serial;
        }
        catch { }
        return 0;
    }
}
