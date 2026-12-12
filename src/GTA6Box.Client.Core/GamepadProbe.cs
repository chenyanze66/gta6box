using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace GTA6Box.Client.Core;

/// <summary>一次手柄探测的结果。三路取并集：XInput / HID 设备枚举 / 名称兜底。</summary>
/// <param name="Connected">能用（XInput 有效槽，或 HID 设备在且驱动正常）</param>
/// <param name="Present">系统里能看到设备（哪怕驱动不认）</param>
/// <param name="Name">设备名；HID 通用名不入选，取不到具体名就用 VID/PID 兜底</param>
/// <param name="Kind">XInput / HID</param>
/// <param name="Transport">USB 直连 / 蓝牙无线 / 未知</param>
/// <param name="Count">台数：有 XInput 以有效槽数为准，HID-only 按 VID/PID 归组数</param>
public sealed record GamepadInfo(
    bool Connected,
    bool Present,
    string Name,
    string Kind,
    string Transport,
    string? Warning,
    int Count = 0)
{
    public static GamepadInfo None => new(false, false, "", "", "", null, 0);

    /// <summary>§4 三档文案（逐字）：通过 / 识别到但不可用 / 无手柄。</summary>
    public string HealthDetail =>
        Connected ? "已识别：" + Name + "（" + Kind + "）"
        : Present ? "识别到设备但不可用：" + Name + "。接 XInput 手柄或开映射工具；键鼠也能玩"
        : "未检测到手柄。接上手柄会自动识别；键鼠也能玩";
}

/// <summary>
/// 手柄探测（口径见 output/规格-输入设备识别.md）：
/// ① XInput 0–3 槽优先；② 设备枚举（注册表 Enum\HID|USB 两级）；
/// ③ 名字取 USB/XnaComposite 复合节点，不拿 HID 节点的通用名；取不到用 VID/PID 兜底。
/// 去重：XInput 有效槽优先，HID-only 按 VID/PID 归组算一台（本机 9 个节点 = 1 台）。
/// </summary>
public static class GamepadProbe
{
    /// <summary>门禁用：注入假探测结果，不碰真设备。</summary>
    public static Func<GamepadInfo>? Override { get; set; }

    /// <summary>门禁用：注入假设备树（含在线标记），用来验证"幽灵节点不算手柄"。</summary>
    public static Func<IReadOnlyList<DeviceNode>>? OverrideNodes { get; set; }

    /// <summary>门禁用：注入假 XInput 槽位。</summary>
    public static Func<IReadOnlyList<int>>? OverrideXInput { get; set; }

    public static GamepadInfo Probe() => Override?.Invoke() ?? Detect();

    // ── XInput ─────────────────────────────────────────────
    [StructLayout(LayoutKind.Sequential)]
    private struct XINPUT_STATE
    {
        public uint dwPacketNumber;
        public ushort wButtons;
        public byte bLeftTrigger, bRightTrigger;
        public short sThumbLX, sThumbLY, sThumbRX, sThumbRY;
    }

    [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
    private static extern uint XInputGetState14(uint index, out XINPUT_STATE state);

    [DllImport("xinput9_1_0.dll", EntryPoint = "XInputGetState")]
    private static extern uint XInputGetState910(uint index, out XINPUT_STATE state);

    private const int ApiUnset = 0, Api14 = 1, Api910 = 2, ApiNone = 3;
    private static int _api;

    /// <summary>有效的 XInput 槽位（0x0 = 已连接，0x48F = 该槽空）。</summary>
    public static IReadOnlyList<int> XInputSlots()
    {
        var list = new List<int>();
        for (uint i = 0; i < 4; i++)
            if (StateOk(i)) list.Add((int)i);
        return list;
    }

    private static bool StateOk(uint index)
    {
        if (_api is ApiUnset or Api14)
        {
            try
            {
                var r = XInputGetState14(index, out _);
                _api = Api14;
                return r == 0;
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            if (_api == ApiUnset) _api = Api910;
        }

        if (_api == Api910)
        {
            try { return XInputGetState910(index, out _) == 0; }
            catch (DllNotFoundException) { _api = ApiNone; }
            catch (EntryPointNotFoundException) { _api = ApiNone; }
        }
        return false;
    }

    // ── 设备枚举（注册表，不用 WMI，也不用 HID usage 值）─────────
    private static readonly string[] PadWords =
    {
        "game controller", "gamepad", "joypad", "joystick",
        "dualsense", "dualshock", "xbox", "controller",
    };

    /// <summary>
    /// 键盘/鼠标上也会出现带 "controller" 的节点（`HID-compliant system controller`、
    /// `HID-compliant consumer control device`），这些不是手柄，必须排掉。
    /// 老板换上新键盘后 VID_3554&PID_F58A 就是靠这条被误认成手柄的。
    /// </summary>
    private static readonly string[] NotPadWords =
    {
        "system controller", "consumer control", "vendor-defined",
        "keyboard", "mouse", "media", "touchpad", "digitizer",
    };

    private static bool IsPadName(string name) =>
        PadWords.Any(w => name.Contains(w, StringComparison.OrdinalIgnoreCase))
        && !NotPadWords.Any(w => name.Contains(w, StringComparison.OrdinalIgnoreCase));

    /// <summary>一个设备节点：名字 / 驱动服务 / 连接方式 / 总线 / VID&amp;PID / 是否真在线。</summary>
    public sealed record DeviceNode(string Name, string Service, string Transport, string Bus, string VidPid, bool Online)
    {
        public bool IsHidNode => Bus.Equals("HID", StringComparison.OrdinalIgnoreCase);
    }

    // ── 在位判定：cfg 管理器说了算 ───────────────────────────
    // 拔掉的设备会在注册表 Enum 下留一辈子的记录（幽灵节点），
    // 但 CM_Locate_DevNode 对不存在的实例返回 CR_NO_SUCH_DEVINST(13) —— 这是最干净的在位判据。
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Locate_DevNodeW(out uint devInst, string deviceId, uint flags);

    private static bool IsOnline(string instanceId)
    {
        try { return CM_Locate_DevNodeW(out _, instanceId, 0) == 0; }
        catch { return false; }   // 拿不准就当不在线：宁可不显示手柄，也不显示一只已经拔掉的手柄
    }

    private static readonly string[] EnumRoots = { "HID", "USB" };

    /// <summary>
    /// 枚举设备。注册表两级：总线\VID_xxx&amp;PID_xxx\实例号，名字与 Service 在实例层。
    /// 返回 (节点列表, 是否真的读到了枚举根)——读不到根时不能凭"没有节点"就判无手柄。
    /// </summary>
    private static (List<DeviceNode> Nodes, bool Readable) Devices()
    {
        var found = new List<DeviceNode>();
        bool readable = false;

        foreach (var bus in EnumRoots)
        {
            RegistryKey? root = null;
            try { root = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{bus}"); }
            catch { }
            if (root is null) continue;
            readable = true;

            foreach (var family in SafeNames(root))
            {
                RegistryKey? fk = null;
                try { fk = root.OpenSubKey(family); } catch { }
                if (fk is null) continue;

                var vidPid = VidPidOf(family);
                var direct = Make(fk, bus, family, vidPid);
                if (direct is not null) found.Add(direct);

                foreach (var inst in SafeNames(fk))
                {
                    RegistryKey? ik = null;
                    try { ik = fk.OpenSubKey(inst); } catch { }
                    if (ik is null) continue;
                    var node = Make(ik, bus, family + @"\" + inst, vidPid);
                    if (node is not null) found.Add(node);
                    ik.Dispose();
                }
                fk.Dispose();
            }
            root.Dispose();
        }
        return (found, readable);
    }

    /// <summary>从 `VID_3537&amp;PID_100F&amp;MI_00` 里取 `VID_3537&amp;PID_100F`，用作去重键。</summary>
    private static string VidPidOf(string family)
    {
        var m = System.Text.RegularExpressions.Regex.Match(family, @"VID_[0-9A-Fa-f]{4}&PID_[0-9A-Fa-f]{4}");
        return m.Success ? m.Value.ToUpperInvariant() : family.ToUpperInvariant();
    }

    private static DeviceNode? Make(RegistryKey k, string bus, string path, string vidPid)
    {
        var name = Clean(Read(k, "FriendlyName") ?? Read(k, "DeviceDesc"));
        if (name.Length == 0) return null;
        if (!IsPadName(name)) return null;

        var service = Read(k, "Service") ?? "";
        var all = (bus + @"\" + path).ToUpperInvariant();
        var transport = all.Contains("BTH") ? "蓝牙无线"
            : all.Contains("VID_") || bus.Equals("USB", StringComparison.OrdinalIgnoreCase) ? "USB 直连"
            : "未知";
        return new DeviceNode(name, service, transport, bus, vidPid, IsOnline(bus + @"\" + path));
    }

    private static IEnumerable<string> SafeNames(RegistryKey k)
    {
        string[] names;
        try { names = k.GetSubKeyNames(); } catch { yield break; }
        foreach (var n in names) yield return n;
    }

    private static string? Read(RegistryKey k, string name)
    {
        try { return k.GetValue(name) as string; } catch { return null; }
    }

    /// <summary>注册表里的名字常带 `@inf,%foo%;` 前缀，取分号后那段。</summary>
    private static string Clean(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var s = raw.Trim();
        int semi = s.LastIndexOf(';');
        if (semi >= 0 && semi + 1 < s.Length) s = s[(semi + 1)..];
        return s.Trim();
    }

    // ── 合并三路 + 去重 ────────────────────────────────────
    private static GamepadInfo Detect()
    {
        var slots = OverrideXInput?.Invoke() ?? XInputSlots();
        var (allNodes, readable) = Devices();
        var nodes = OverrideNodes?.Invoke() ?? allNodes;

        // 幽灵节点（拔掉后残留在设备树里的记录）一律不算：只用真在线的
        var online = nodes.Where(n => n.Online).ToList();

        // 按 VID/PID 归组：同一台手柄的 9 个节点（含两个 HID 输入组）只算一台
        var groups = online
            .GroupBy(n => n.VidPid)
            .Select(g => new
            {
                VidPid = g.Key,
                Nodes = g.ToList(),
                // 名字优先级：USB/XnaComposite 复合节点 > 其它非 HID 节点 > HID 通用名（最后手段）
                Best = g.Where(n => !n.IsHidNode && !IsGenericHidName(n.Name))
                        .Select(n => n.Name)
                        .FirstOrDefault()
                       ?? g.Where(n => !IsGenericHidName(n.Name)).Select(n => n.Name).FirstOrDefault()
                       ?? "",
                Service = g.Select(n => n.Service).FirstOrDefault(s => s.Length > 0) ?? "",
                Transport = g.FirstOrDefault()?.Transport ?? "未知",
            })
            .ToList();

        int xin = slots.Count;
        // XInput 与 PnP 交叉：XInput 有槽但没有任何在线节点 = 槽位缓存没释放（§5 坑 3），按已拔出
        bool xinputTrusted = xin > 0 && groups.Count > 0;

        var present = xinputTrusted || groups.Count > 0;
        var connected = xinputTrusted || groups.Any(g => g.Service.Length > 0);

        // 名字：有 XInput 时优先取"最不像通用名"的那个（本机 → Xbox 360 Controller for Windows）
        var group = groups
            .OrderByDescending(g => g.Best.Length > 0)
            .ThenByDescending(g => g.Best.Contains("xbox", StringComparison.OrdinalIgnoreCase)
                                || g.Best.Contains("dualsense", StringComparison.OrdinalIgnoreCase)
                                || g.Best.Contains("dualshock", StringComparison.OrdinalIgnoreCase))
            .FirstOrDefault();

        var name = group is not null && group.Best.Length > 0
            ? group.Best
            : xinputTrusted ? "Xbox 兼容控制器" : "";
        // 名字全空时按契约兜底：手柄（VID_xxxx&PID_xxxx）
        if (name.Length == 0 && group is not null) name = "手柄（" + group.VidPid + "）";

        var kind = xinputTrusted ? "XInput" : (groups.Count > 0 ? "HID" : "");
        var transport = group?.Transport ?? (xin > 0 ? "未知" : "");
        var count = xin > 0 ? xin : groups.Count;

        return new GamepadInfo(
            Connected: connected,
            Present: present,
            Name: name,
            Kind: kind,
            Transport: transport,
            Warning: present && !connected ? "识别到设备但不可用，检查驱动或换一个 USB 口" : null,
            Count: count);
    }

    private static bool IsGenericHidName(string name) =>
        name.Contains("hid-compliant", StringComparison.OrdinalIgnoreCase)
        || name.Contains("hid 符合", StringComparison.OrdinalIgnoreCase)
        || name.Equals("USB Input Device", StringComparison.OrdinalIgnoreCase);

    /// <summary>取证与断言用：写成人话（不出现内部实现名）。</summary>
    public static string Describe(GamepadInfo p) =>
        !p.Present ? "没接手柄"
        : !p.Connected ? "识别到设备但不可用：" + p.Name
        : p.Name + "（" + p.Kind + " · " + p.Transport + "，共 " + p.Count + " 台）";

    /// <summary>取证用：设备树里相关节点多少、其中真在线多少、XInput 有效槽。</summary>
    public static string Snapshot()
    {
        var (nodes, _) = Devices();
        int online = nodes.Count(n => n.Online);
        var slots = XInputSlots();
        return $"设备树相关节点 {nodes.Count} 个（在线 {online} 个、幽灵 {nodes.Count - online} 个），"
             + $"XInput 有效槽 {(slots.Count > 0 ? string.Join("、", slots) : "无")}";
    }
}
