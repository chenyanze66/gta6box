using System;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// 点击回执：每个真按钮点下去都要留下一句可见回执（底部运行轨道右端显示「最近动作：X」）。
/// 有真实后端的动作同时改自身区块状态；没有后端的最小动作也必须有这条回执，
/// 否则「点得动」只证明事件通了，用户看不到任何反应。
/// </summary>
public static class ShellStatus
{
    public const string Idle = "就绪";

    private static string _last = Idle;

    /// <summary>最近一次动作的可见文案。</summary>
    public static string Last => _last;

    /// <summary>回执变化（订阅方负责把文案放上界面）。</summary>
    public static event Action<string>? Changed;

    /// <summary>记一次动作回执。</summary>
    public static void Note(string action)
    {
        _last = string.IsNullOrWhiteSpace(action) ? Idle : action.Trim();
        Changed?.Invoke(_last);
    }

    /// <summary>回到就绪（换页、自测前置零用）。</summary>
    public static void Reset() => Note(Idle);
}
