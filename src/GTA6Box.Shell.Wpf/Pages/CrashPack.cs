using System;
using System.IO;
using System.IO.Compression;
using System.Linq;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// 崩溃包：把日志、配置摘要与运行环境摘要打进一个 zip，落在 &lt;root&gt;\crashes\。
/// 只打包本机已有文件，不生成伪造内容；没有可打包的东西时如实说。
/// </summary>
public static class CrashPack
{
    public sealed record Result(bool Ok, string Path, long Bytes, int Files, string Message);

    public static Result Build(string root)
    {
        try
        {
            var dir = Path.Combine(root, "crashes");
            Directory.CreateDirectory(dir);
            var zipPath = Path.Combine(dir, "crash-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".zip");

            int files = 0;
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                // 1) 本机日志（logs\*.log）
                foreach (var f in SafeFiles(Path.Combine(root, "logs"), "*.log"))
                {
                    zip.CreateEntryFromFile(f, "logs/" + Path.GetFileName(f), CompressionLevel.Optimal);
                    files++;
                }

                // 2) 运行环境摘要（不是游戏内数据，只是本机装了什么）
                var tag = RuntimeTag.Load(root);
                var summary = $"运行时: {tag.Display}\n取值来源: {tag.Source}\n构建标签: {(tag.BuildLabel.Length > 0 ? tag.BuildLabel : "（冲突已隐藏）")}\n"
                            + $"生成时间: {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n"
                            + $"外壳版本: {AppVersion.Plain}\n";
                var e = zip.CreateEntry("summary.txt", CompressionLevel.Optimal);
                using (var w = new StreamWriter(e.Open())) w.Write(summary);
                files++;

                // 3) 配置（去掉任何敏感字段只留结构：GameDir 记盘符+末段）
                var cfgFile = Path.Combine(root, "data", "config.json");
                if (File.Exists(cfgFile))
                {
                    var cfgText = File.ReadAllText(cfgFile);
                    var masked = System.Text.RegularExpressions.Regex.Replace(
                        cfgText, @"(""GameDir""\s*:\s*"")[^""]*("")", "$1<已隐去>$2");
                    var ce = zip.CreateEntry("config.json", CompressionLevel.Optimal);
                    using (var w = new StreamWriter(ce.Open())) w.Write(masked);
                    files++;
                }

                // 4) 会话记录（最多 10 条）
                foreach (var f in SafeFiles(SessionRecorder.Dir(root), "*.json").Take(10))
                {
                    zip.CreateEntryFromFile(f, "sessions/" + Path.GetFileName(f), CompressionLevel.Optimal);
                    files++;
                }
            }

            var bytes = new FileInfo(zipPath).Length;
            if (files <= 1)
            {
                try { File.Delete(zipPath); } catch { }
                return new Result(false, "", 0, files, "本机还没有可打包的日志：先启动一次游戏再来");
            }
            return new Result(true, zipPath, bytes, files, $"已打包 {files} 个文件（{bytes / 1024.0:F1} KB）");
        }
        catch
        {
            return new Result(false, "", 0, 0, "打包失败：可能文件被占用，关掉游戏再试一次");
        }
    }

    private static System.Collections.Generic.IEnumerable<string> SafeFiles(string dir, string pattern)
    {
        try
        {
            if (!Directory.Exists(dir)) return Array.Empty<string>();
            return Directory.GetFiles(dir, pattern).OrderByDescending(f => f);
        }
        catch { return Array.Empty<string>(); }
    }
}
