using System;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// 版本号唯一来源：取外壳程序集的版本（由 csproj 的 &lt;Version&gt; 决定），
/// 顶栏与「我的 → 关于」都从这里读，不许各写一份字面量。
/// </summary>
public static class AppVersion
{
    private static readonly Version V = typeof(AppVersion).Assembly.GetName().Version ?? new Version(0, 0, 0);

    /// <summary>顶栏用：v大版本.小版本.修订。</summary>
    public static string Display { get; } = $"v{V.Major}.{V.Minor}.{V.Build}";

    /// <summary>表格里用：不带 v 前缀。</summary>
    public static string Plain { get; } = $"{V.Major}.{V.Minor}.{V.Build}";
}
