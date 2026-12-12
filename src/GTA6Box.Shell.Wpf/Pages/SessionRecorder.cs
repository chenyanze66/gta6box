using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>一次运行会话的记录。帧数据拿不到就记 0 并标「采样不足」，不编数。</summary>
public sealed record SessionRecord(
    string At, string Duration, int DurationSeconds,
    double AvgFps, double LowFps, string VramPeak, string Tier, string Note)
{
    public string AvgText => AvgFps > 0 ? AvgFps.ToString("F0") : "—";
    public string LowText => LowFps > 0 ? LowFps.ToString("F0") : "—";
}

/// <summary>
/// 极简会话记录：游戏退出时写一条，落在 &lt;root&gt;\data\sessions\，保留最近 50 条。
/// 给「帧率历史」与「日志分析」两块用；没有帧采样时如实标「采样不足」。
/// </summary>
public static class SessionRecorder
{
    private const int Keep = 50;

    public static string Dir(string root) => Path.Combine(root, "data", "sessions");

    public static IReadOnlyList<SessionRecord> Load(string root)
    {
        var list = new List<SessionRecord>();
        try
        {
            var dir = Dir(root);
            if (!Directory.Exists(dir)) return list;
            foreach (var f in Directory.GetFiles(dir, "*.json").OrderByDescending(f => f).Take(Keep))
            {
                try
                {
                    var r = JsonSerializer.Deserialize<SessionRecord>(File.ReadAllText(f));
                    if (r is not null) list.Add(r);
                }
                catch { }
            }
        }
        catch { }
        return list;
    }

    /// <summary>写一条记录；没有帧采样会把 Note 标成「采样不足」。</summary>
    public static SessionRecord Record(string root, int durationSeconds, double avgFps, double lowFps,
        string vramPeak, string tier, string extraNote = "")
    {
        var hasSample = avgFps > 0 || lowFps > 0;
        var note = !string.IsNullOrWhiteSpace(extraNote) ? extraNote : (hasSample ? "" : "采样不足");
        var rec = new SessionRecord(
            DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
            Format(durationSeconds),
            durationSeconds,
            Math.Max(0, avgFps),
            Math.Max(0, lowFps),
            string.IsNullOrWhiteSpace(vramPeak) ? "—" : vramPeak,
            string.IsNullOrWhiteSpace(tier) ? "未知" : tier,
            note);
        try
        {
            var dir = Dir(root);
            Directory.CreateDirectory(dir);
            var name = "sess-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".json";
            File.WriteAllText(Path.Combine(dir, name),
                JsonSerializer.Serialize(rec, new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(false));

            foreach (var old in Directory.GetFiles(dir, "*.json").OrderByDescending(f => f).Skip(Keep))
                try { File.Delete(old); } catch { }
        }
        catch { }
        return rec;
    }

    private static string Format(int seconds)
    {
        if (seconds <= 0) return "—";
        var t = TimeSpan.FromSeconds(seconds);
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours} 小时 {t.Minutes} 分" : $"{t.Minutes} 分 {t.Seconds} 秒";
    }
}
