namespace GTA6Box.Client.Core;

/// <summary>客户端本地日志（环形截断，供 L1 摘要与诊断包使用）。</summary>
public static class ClientLog
{
    private const long MaxBytes = 2 * 1024 * 1024;

    public static string FileFor(string root) => Path.Combine(root, "logs", "client.log");

    public static void Append(string root, string message)
    {
        try
        {
            var path = FileFor(root);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var line = "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] " + message + Environment.NewLine;
            File.AppendAllText(path, line);
            Trim(path);
        }
        catch { }
    }

    private static void Trim(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Length <= MaxBytes) return;
            var keep = MaxBytes / 2;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            fs.Seek(-keep, SeekOrigin.End);
            using var reader = new StreamReader(fs);
            var tail = reader.ReadToEnd();
            File.WriteAllText(path, tail);
        }
        catch { }
    }

    public static string[] Tail(string path, int lines)
    {
        try
        {
            if (!File.Exists(path)) return Array.Empty<string>();
            var all = File.ReadAllLines(path);
            return all.Length <= lines ? all : all[^lines..];
        }
        catch { return Array.Empty<string>(); }
    }
}
