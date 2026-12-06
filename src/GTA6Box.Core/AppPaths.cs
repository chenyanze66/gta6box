namespace GTA6Box.Core;

/// <summary>安装目录布局：payload 与用户数据严格分离。</summary>
public sealed class AppPaths
{
    public string Root { get; }

    public AppPaths(string root) => Root = Path.GetFullPath(root);

    public string VersionsDir => Path.Combine(Root, "versions");
    public string DownloadsDir => Path.Combine(Root, "downloads");
    public string DataDir => Path.Combine(Root, "data");
    public string LogsDir => Path.Combine(Root, "logs");
    public string CurrentFile => Path.Combine(Root, "current.txt");
    public string PrevFile => Path.Combine(Root, "prev.txt");

    public string VersionDir(string version) => Path.Combine(VersionsDir, version);
    public string PartialDir(string version) => Path.Combine(DownloadsDir, version);

    public void EnsureLayout()
    {
        Directory.CreateDirectory(VersionsDir);
        Directory.CreateDirectory(DownloadsDir);
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(LogsDir);
    }

    public string? ReadCurrent() => ReadPointer(CurrentFile);
    public string? ReadPrev() => ReadPointer(PrevFile);
    public void WriteCurrent(string version) => WritePointer(CurrentFile, version);
    public void WritePrev(string? version) => WritePointer(PrevFile, version);

    private static string? ReadPointer(string file)
    {
        if (!File.Exists(file)) return null;
        var text = File.ReadAllText(file).Trim();
        return text.Length == 0 ? null : text;
    }

    /// <summary>指针原子写：先写临时文件再改名，断电只保留旧值。</summary>
    private static void WritePointer(string file, string? value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var tmp = file + ".tmp";
        File.WriteAllText(tmp, value ?? string.Empty);
        File.Move(tmp, file, overwrite: true);
    }
}
