using System;
using System.Threading.Tasks;
using System.Windows;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// 体检执行器：启动台卡头「重新自检」与诊断页卡头「重新自检」共用**同一个执行器、同一把锁、同一份结论**。
/// 两个入口并发点击只真跑一次，后到的调用复用正在进行的那次（拿到同一份结果，不会重复加载）。
/// 结束后在 UI 线程广播一次 <see cref="Completed"/>，两页各自刷新自己的显示与时间戳。
/// </summary>
public static class HealthRunner
{
    private static readonly object Gate = new();

    /// <summary>正在进行（或最近一次）的体检；未完成的会被并发入口复用。</summary>
    private static Task<UiSnapshot>? _inflight;

    private static int _runCount;      // 真正执行过的轮数：并发点击只 +1，供门禁断言
    private static UiSnapshot? _last;
    private static DateTime _lastAt;

    /// <summary>每次体检结束在 UI 线程广播。发起方自己在收尾里处理，订阅方用 <c>_checking</c> 类标记跳过重复刷新。</summary>
    public static event Action<UiSnapshot, DateTime>? Completed;

    public static UiSnapshot? Last { get { lock (Gate) return _last; } }

    public static DateTime LastAt { get { lock (Gate) return _lastAt; } }

    /// <summary>真正执行过几轮体检（并发点击只算 1）。</summary>
    public static int RunCount { get { lock (Gate) return _runCount; } }

    /// <summary>门禁用：清掉上一轮的状态，让 RunCount 从 0 开始数。</summary>
    public static void ResetForTest()
    {
        lock (Gate)
        {
            _inflight = null;
            _runCount = 0;
            _last = null;
            _lastAt = default;
        }
    }

    /// <summary>
    /// 跑一次体检。<paramref name="sync"/> 为 true 时同步取数（取证/门禁用，返回前结果已就绪），
    /// 为 false 时后台取数，期间界面进「检测中…」。
    /// </summary>
    public static Task<UiSnapshot> RunAsync(string root, bool sync)
    {
        TaskCompletionSource<UiSnapshot> tcs;
        lock (Gate)
        {
            if (_inflight is { } cur && !cur.IsCompleted) return cur;   // 同一把锁：并发只跑一次

            tcs = new TaskCompletionSource<UiSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            _inflight = tcs.Task;
            _runCount++;
        }

        if (sync)
        {
            var snap = LoadAndPublish(root);
            lock (Gate) _inflight = Task.FromResult(snap);
            tcs.TrySetResult(snap);
            return Task.FromResult(snap);
        }

        _ = Task.Run(() =>
        {
            UiSnapshot snap;
            try { snap = LoadAndPublish(root); }
            catch { snap = UiSnapshot.Empty; }
            tcs.TrySetResult(snap);
        });
        return tcs.Task;
    }

    private static UiSnapshot LoadAndPublish(string root)
    {
        UiSnapshot snap;
        try { snap = UiSnapshot.Load(root); }
        catch { snap = UiSnapshot.Empty; }

        var at = DateTime.Now;
        lock (Gate) { _last = snap; _lastAt = at; }

        try
        {
            var app = Application.Current;
            if (app is null || app.Dispatcher.CheckAccess()) Completed?.Invoke(snap, at);
            else app.Dispatcher.Invoke(() => Completed?.Invoke(snap, at));
        }
        catch { /* 广播失败不影响结果 */ }

        return snap;
    }
}
