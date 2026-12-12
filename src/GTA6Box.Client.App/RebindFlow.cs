using GTA6Box.Client.Core;

namespace GTA6Box.Client.App;

/// <summary>
/// 换码（D-01）的共享客户端逻辑。
/// `ActivationForm` 的换码模式与 `--rebind-selftest` 走的是**同一条路**，
/// 这样自测跑通的就不只是"代码里写了什么"，而是界面按钮真会走的那段。
///
/// 规则：先 `check-code` 试码（不占码），通过才 `rebind`；
/// **绝不调 `register`**（已注册的机器再注册会撞一码一机）。
/// 旧码由服务端在 rebind 时置停用、绑定清空，这里不做任何"复活"动作。
/// </summary>
internal static class RebindFlow
{
    public sealed record Result(bool Ok, string Masked, string Message, string State);

    public static async Task<Result> RunAsync(ApiClient api, DeviceIdentity id, string? rawCode)
    {
        var code = (rawCode ?? "").Trim().ToUpperInvariant();
        if (code.Length < 8) return new Result(false, "", "激活码不完整，检查一下", "short");

        var probe = await api.CheckCodeAsync(code, id.Fingerprint).ConfigureAwait(false);
        if (probe.State is "disabled" or "invalid")
            return new Result(false, "",
                probe.State == "disabled" ? "这个激活码已被停用" : "激活码无效，核对一下", probe.State);

        var rb = await api.RebindAsync(id.DeviceId, id.Token, code).ConfigureAwait(false);
        if (!rb.Ok)
            return new Result(false, "", rb.Detail.Length > 0 ? rb.Detail : "换码没成功，稍后再试", rb.State);

        return new Result(true, rb.Code, "", "rebound");
    }
}
