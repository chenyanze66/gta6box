using System.Threading;
using System.Threading.Tasks;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// 运行环境（payload）更新的跨入口单飞：更新页手动更新与后台定时检查共用同一道闸。
/// 非阻塞抢占（WaitAsync(0)），抢不到立即返回，绝不排队等待。
/// </summary>
internal static class UpdateGate
{
    internal const string BusyMessage = "已有更新在进行中";

    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>尝试拿闸；false 表示已有更新在进行中。</summary>
    internal static Task<bool> TryEnterAsync() => Gate.WaitAsync(0);

    /// <summary>释放闸；仅持有方在 finally 中调用。</summary>
    internal static void Exit() => Gate.Release();
}
