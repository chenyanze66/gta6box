using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// 参数编辑内核：草稿 → 差异清单 → 写入 → 强制回读（A37）。
/// 只碰 <root>\data\settings.ini 这类用户配置文件；只读/覆盖通道的键写入一律判「未生效」。
/// </summary>
public sealed class ParamEditor
{
    /// <summary>
    /// 一项参数。<paramref name="OverridesKey"/> 非空表示它不走 settings.ini，
    /// 而是写 `data\launch-overrides.json`（`options.ini` 每次启动被整份重写，那条路无效）。
    /// </summary>
    public sealed record Def(string Key, string Name, string[] Values, string Current, bool Editable,
        string? ReadOnlyReason, string? OverridesKey = null);

    /// <summary>写盘值 → 界面显示的映射（引擎里叫 borderless，用户看得懂的是「无边框全屏」）。</summary>
    public static string Label(string key, string value) => key switch
    {
        "texture_quality" => value switch
        {
            "low" => "低",
            "medium" => "中",
            "high" => "高",
            "ultra" => "极高",
            _ => value,
        },
        "upscaler_mode" => value switch
        {
            "native" => "原生",
            "quality" => "质量",
            "balanced" => "平衡",
            "performance" => "性能",
            "ultra performance" => "极致性能",
            _ => value,
        },
        // 帧生成：写盘是 2x/3x，界面按定稿用乘号
        "frame_generation" => value switch
        {
            "off" => "关闭",
            "2x" => "2×",
            "3x" => "3×",
            "4x" => "4×",
            _ => value,
        },
        "display_mode" => value switch
        {
            "borderless" => "无边框全屏",
            "windowed" => "窗口化",
            _ => value,
        },
        "frame_rate" => value == "default" ? "不限" : value,
        "stream_budget" => value == "default" ? "自动" : value,
        _ => value,
    };

    /// <summary>七行参数（A/B/C/D 四类：Editable=false 的写不进去，用于 A37 的「未生效」路径）。</summary>
    public static readonly Def[] Defs =
    {
        // 流式加载预算：走覆盖通道（launch-overrides.json 的 budget），不再写 settings.ini
        new("stream_budget", "流式加载预算", new[] { "1500", "2800", "3200", "default" }, "2800", true, null, "budget"),
        new("texture_quality", "纹理品质", new[] { "low", "medium", "high", "ultra" }, "low", true, null),
        new("upscaler_mode", "超分模式", new[] { "native", "quality", "balanced", "performance", "ultra performance" }, "performance", true, null),
        new("frame_generation", "帧生成倍数", new[] { "off", "2x", "3x", "4x" }, "2x", true, null),
        new("resolution", "分辨率", new[] { "1920x1080", "2560x1440", "1664x936", "1280x720" }, "1920x1080", false, "由档位推导"),
        // 帧率上限：本期**不上线也不给调**（老板裁定）。合法值只有 default/30/40/60，
        // 且 play.ps1:226 无条件注入 env 会把写入改回 1000 —— 通道是哑的。
        // 这里保留定义只作契约记录，Editable=false：它绝不能出现在「查看差异」里被写。
        // 将来放开走能力探测（读 versions\<v>\play.ps1 是否含 $overrides['frame_rate']），不按版本号。
        new("frame_rate", "帧率上限", new[] { "default", "30", "60" }, "default", false, "本期不上线，运行环境更新后可调"),
        // 显示模式：落 settings.ini 的 display_mode，值 windowed / borderless；play.ps1 不碰这个键
        new("display_mode", "显示模式", new[] { "borderless", "windowed" }, "borderless", true, null),
    };

    public readonly Dictionary<string, string> Draft = new();

    /// <summary>
    /// 本机实际生效值（真读 settings.ini / launch-overrides.json）。
    /// 草稿与「当前值」列都必须以它为基准：「当前值」显示的是磁盘上的值，
    /// 不是 <see cref="Defs"/> 里那串代码默认值——两者混用就会出现
    /// 「界面写 3×、游戏里 2×」这种同源事故。
    /// </summary>
    public readonly Dictionary<string, string> Actual = new();

    private readonly string _ini;
    private readonly string _root;

    /// <summary>仅自测用：写 <root>\data\settings.ini，不碰真实游戏配置。</summary>
    public static bool Sandbox => Environment.GetEnvironmentVariable("GTA6BOX_SANDBOX_CONFIG") == "1";

    /// <summary>真实落点：%LOCALAPPDATA%\GTA6Box\data\game\<游戏ID>\settings.ini（与 play/quality-preset 同目录）。</summary>
    /// <summary>真实 settings.ini 路径（回滚要按同一个文件覆盖）。</summary>
    public static string RealIniPath(string root) => Sandbox ? Path.Combine(root, "data", "settings.ini") : RealIni();

    /// <summary>不吃沙箱开关的真实落点：门禁要拿它跟「游戏实际读的那份」比对，
    /// 否则断言只是在跟自己的沙箱文件对答案（纹理 中 vs 磁盘 高 就是这么出的）。</summary>
    public static string RealIniPathNoSandbox() => RealIni();

    /// <summary>写盘前把当前 ini 备一份，供「回滚上次」用；最多留 10 份。</summary>
    private void SnapshotBeforeWrite()
    {
        try
        {
            if (!File.Exists(_ini)) return;
            var snapDir = Path.Combine(Path.GetDirectoryName(_ini)!, "snapshots");
            Directory.CreateDirectory(snapDir);
            var name = "settings-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + ".ini";
            File.Copy(_ini, Path.Combine(snapDir, name), true);
            foreach (var old in Directory.GetFiles(snapDir, "settings-*.ini").OrderByDescending(f => f).Skip(10))
                try { File.Delete(old); } catch { }
        }
        catch { }
    }

    private static string RealIni()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var game = Path.Combine(local, "GTA6Box", "data", "game");
        try
        {
            if (Directory.Exists(game))
            {
                foreach (var dir in Directory.GetDirectories(game))
                {
                    var f = Path.Combine(dir, "settings.ini");
                    if (File.Exists(f)) return f;
                }
                return Path.Combine(Directory.GetDirectories(game).FirstOrDefault() ?? game, "settings.ini");
            }
        }
        catch { }
        return Path.Combine(game, "settings.ini");
    }

    /// <summary>写入前快照的真实目录：与 settings.ini 同级的 snapshots（沙箱模式下同规则）。</summary>
    public static string SnapshotDir(string root) => Path.Combine(Path.GetDirectoryName(RealIniPath(root))!, "snapshots");

    /// <summary>最新一份可回滚快照；没有返回 null。按时间戳文件名倒序，与 SnapshotBeforeWrite 的命名一致。</summary>
    public static string? LatestSnapshot(string root)
    {
        try
        {
            var dir = SnapshotDir(root);
            if (!Directory.Exists(dir)) return null;
            // 只认 ParamEditor.SnapshotBeforeWrite 生成的 settings-yyyyMMdd-HHmmss-fff.ini；
            // 同目录还有 IniCleanup 的 settings-before-normalize-*.ini，不能让归一份排到写入快照前面。
            var nameRe = new Regex(@"^settings-\d{8}-\d{6}-\d{3}\.ini$", RegexOptions.IgnoreCase);
            return Directory.GetFiles(dir, "settings-*.ini")
                .Where(f => nameRe.IsMatch(Path.GetFileName(f)))
                .OrderByDescending(f => Path.GetFileName(f), StringComparer.Ordinal)
                .FirstOrDefault();
        }
        catch { return null; }
    }

    /// <summary>
    /// 「回滚上次」唯一实现：取 ParamEditor 实际写入的快照目录里最新一份，覆盖回真实 settings.ini。
    /// Error：none = 没有快照；其它为异常类型名。不依赖 payload 的 prev 指针。
    /// </summary>
    public static (bool Ok, string Source, string Error) RestoreLastSnapshot(string root)
    {
        try
        {
            var snap = LatestSnapshot(root);
            if (snap is null) return (false, "", "none");
            var target = RealIniPath(root);
            var dir = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.Copy(snap, target, true);
            return (true, snap, "");
        }
        catch (Exception ex) { return (false, "", ex.GetType().Name); }
    }

    public ParamEditor(string root)
    {
        _root = root;
        _ini = Sandbox ? Path.Combine(root, "data", "settings.ini") : RealIni();
        ReloadFromDisk();
    }

    /// <summary>从磁盘重新读取生效值，并把草稿重置为磁盘值（回滚/外部写入后回读用）。</summary>
    public void ReloadFromDisk()
    {
        var eff = EffectiveValues.Read(_root);
        foreach (var d in Defs)
        {
            var cur = eff.Get(d.Key) ?? d.Current;   // 文件里没有这个键才退代码默认
            Actual[d.Key] = cur;
            Draft[d.Key] = cur;
        }
    }

    /// <summary>覆盖通道的落点：data\launch-overrides.json（字典键直接是参数名）。</summary>
    public string OverridesPath => Path.Combine(_root, "data", "launch-overrides.json");

    private void WriteOverride(string key, string value)
    {
        var dict = new Dictionary<string, string>();
        try
        {
            if (File.Exists(OverridesPath))
                dict = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(
                    File.ReadAllText(OverridesPath)) ?? new();
        }
        catch { dict = new(); }
        dict[key] = value;
        Directory.CreateDirectory(Path.GetDirectoryName(OverridesPath)!);
        File.WriteAllText(OverridesPath,
            System.Text.Json.JsonSerializer.Serialize(dict, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }

    private string? ReadOverride(string key)
    {
        try
        {
            if (!File.Exists(OverridesPath)) return null;
            var dict = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(
                File.ReadAllText(OverridesPath));
            return dict is not null && dict.TryGetValue(key, out var v) ? v : null;
        }
        catch { return null; }
    }

    public int DirtyCount => Defs.Count(d => d.Editable && Draft[d.Key] != Actual[d.Key]);

    public IEnumerable<(string Name, string Old, string New)> Diff()
        => Defs.Where(d => Draft[d.Key] != Actual[d.Key]).Select(d => (d.Name, Actual[d.Key], Draft[d.Key]));

    /// <summary>写入 + 回读：只写可编辑键；回读不一致的键进「未生效」。</summary>
    public (List<string> Written, List<(string Name, string Actual, string Reason)> Ineffective) WriteAndReadBack(
        IEnumerable<string> selectedKeys)
    {
        var written = new List<string>();
        var bad = new List<(string, string, string)>();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_ini)!);
            SnapshotBeforeWrite();
            var lines = File.Exists(_ini) ? File.ReadAllLines(_ini).ToList() : new List<string>();

            foreach (var key in selectedKeys)
            {
                var def = Defs.FirstOrDefault(d => d.Key == key);
                if (def is null) continue;

                // 只读/覆盖通道：不动文件，按 A37 直接判未生效并给原因
                if (!def.Editable)
                {
                    bad.Add((def.Name, Actual[def.Key], def.ReadOnlyReason ?? "不在可写落点"));
                    continue;
                }

                // 覆盖通道：写 launch-overrides.json，再回读该文件的这个键
                if (def.OverridesKey is not null)
                {
                    WriteOverride(def.OverridesKey, Draft[key]);
                    written.Add(key);
                    var back = ReadOverride(def.OverridesKey);
                    if (!string.Equals(back, Draft[key], StringComparison.OrdinalIgnoreCase))
                        bad.Add((def.Name, back ?? "（没有读到）", "写入后回读不一致"));
                    else
                        Actual[key] = Draft[key];   // 回读一致才算生效，界面「当前值」跟着走
                    continue;
                }

                var idx = lines.FindIndex(l => Regex.IsMatch(l, "^" + Regex.Escape(def.Key) + @"\s*="));
                var newLine = def.Key + " = " + Draft[def.Key];
                if (idx >= 0) lines[idx] = newLine; else lines.Add(newLine);
                File.WriteAllLines(_ini, lines);
                written.Add(key);

                // 强制回读
                var actual = ReadBack(def.Key);
                if (!string.Equals(actual, Draft[def.Key], StringComparison.OrdinalIgnoreCase))
                    bad.Add((def.Name, string.IsNullOrEmpty(actual) ? "（没有读到）" : actual, "写入后回读不一致"));
                else
                    Actual[def.Key] = Draft[def.Key];   // 回读一致才算生效
            }
        }
        catch (Exception ex)
        {
            bad.Add(("写入", "—", ex.GetType().Name));
        }
        return (written, bad);
    }

    /// <summary>
    /// 只用于「把非法值归一」的写：绕过 Editable 闸（帧率本期不上线，所以是只读），
    /// 但同样走 ini 通道 + 回读逐键比对。合法值一律不许调用本方法。
    /// </summary>
    public bool NormalizeInvalid(string key, string value)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_ini)!);
            SnapshotBeforeWrite();
            var lines = File.Exists(_ini) ? File.ReadAllLines(_ini).ToList() : new List<string>();
            var idx = lines.FindIndex(l => Regex.IsMatch(l, "^" + Regex.Escape(key) + @"\s*="));
            var newLine = key + " = " + value;
            if (idx >= 0) lines[idx] = newLine; else lines.Add(newLine);
            File.WriteAllLines(_ini, lines);          // UTF-8 无 BOM，与其它写入同一通道
            var back = ReadBack(key);
            if (string.Equals(back, value, StringComparison.OrdinalIgnoreCase))
            {
                Actual[key] = value;
                Draft[key] = value;
                return true;
            }
            return false;
        }
        catch { return false; }
    }

    private string ReadBack(string key)
    {
        try
        {
            if (!File.Exists(_ini)) return "";
            foreach (var l in File.ReadAllLines(_ini))
            {
                var m = Regex.Match(l, @"^\s*" + Regex.Escape(key) + @"\s*=\s*(.+)$");
                if (m.Success) return m.Groups[1].Value.Trim();
            }
        }
        catch { }
        return "";
    }
}

/// <summary>值浮层：宽 220、最多 6 项、↑↓ 选、回车确认、Esc 取消，定位在值下方不出窗。</summary>
public static class ValuePopup
{
    /// <summary>最近一次浮层每项的渲染形态（主文本 + 灰小字原值），门禁据此断言。</summary>
    public static readonly List<(string Main, string Value, string Sub)> Rendered = new();

    /// <summary>当前打开的值浮层（自测收尾与换页时统一关掉，避免浮层残留挡住下一步）。</summary>
    public static Popup? Current { get; private set; }

    public static void CloseAll()
    {
        if (Current is not null) Current.IsOpen = false;
        Current = null;
    }

    public static void Show(FrameworkElement anchor, string[] values, string current, Action<string> onPick,
        Func<string, string>? label = null, Func<string, string>? hint = null)
    {
        Rendered.Clear();   // 门禁读它：浮层每项的最后渲染形态（主文本, 灰小字）
        var list = new ListBox
        {
            Width = 220,
            Background = (Brush)Application.Current.FindResource("B.Panel"),
            BorderBrush = (Brush)Application.Current.FindResource("B.Stroke"),
            BorderThickness = new Thickness(1),
            MaxHeight = 6 * 30 + 2,
            Padding = new Thickness(2),
            Foreground = (Brush)Application.Current.FindResource("B.Ink"),
        };
        foreach (var v in values.Take(6))
        {
            // 中文为主、原值灰小字右对齐（UI-v3 §7.3.1：界面上不许出现裸英文枚举）
            var row = new Grid { Margin = new Thickness(0) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var main = new TextBlock
            {
                Text = (label is null ? v : label(v)) + (v == current ? "  ✓" : ""),
                FontFamily = new FontFamily("Microsoft YaHei UI"),
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = v == current ? (Brush)Application.Current.FindResource("B.Pink")
                                          : (Brush)Application.Current.FindResource("B.Ink"),
            };
            row.Children.Add(main);
            // 中文为主时，右侧灰小字给原值，便于技术对照
            // 主值与原值相同就不显示原值（预算那几个 1500/2800/3200 属这类，重复纯噪音）
            var mainText = label is null ? v : label(v);
            var raw = label is null || mainText == v ? null : v;
            if (raw is not null)
            {
                var sub = new TextBlock
                {
                    Text = raw,
                    FontSize = 10,
                    Opacity = 0.55,
                    Margin = new Thickness(10, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetColumn(sub, 1);
                row.Children.Add(sub);
            }
            var hintText = hint?.Invoke(v) ?? "";
            if (hintText.Length > 0) main.Text += "　" + hintText;
            Rendered.Add((main.Text, v, raw ?? ""));
            list.Items.Add(new ListBoxItem { Content = row, Tag = v, Padding = new Thickness(8, 5, 8, 5) });
        }

        var popup = new Popup
        {
            PlacementTarget = anchor,
            Placement = PlacementMode.Bottom,
            StaysOpen = false,
            AllowsTransparency = true,
            Child = new Border
            {
                Background = (Brush)Application.Current.FindResource("B.Panel"),
                BorderBrush = (Brush)Application.Current.FindResource("B.Stroke"),
                BorderThickness = new Thickness(1),
                CornerRadius = (CornerRadius)Application.Current.FindResource("R.Panel"),
                Child = list,
            },
        };

        list.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && list.SelectedItem is ListBoxItem it)
            {
                onPick((it.Tag as string) ?? "");   // 取原值，不是控件对象的 ToString
                popup.IsOpen = false;
            }
            else if (e.Key == Key.Escape) popup.IsOpen = false;
        };
        list.MouseLeftButtonUp += (_, _) =>
        {
            if (list.SelectedItem is ListBoxItem it)
            {
                onPick((it.Tag as string) ?? "");   // 取原值，不是控件对象的 ToString
                popup.IsOpen = false;
            }
        };

        popup.IsOpen = true;
        Current = popup;
        popup.Closed += (_, _) => { if (ReferenceEquals(Current, popup)) Current = null; };
        list.Focus();
        if (list.Items.Count > 0) list.SelectedIndex = 0;
    }
}

/// <summary>差异清单：逐项 参数名：旧值 → 新值，可取消勾选；只写勾选项。</summary>
public static class DiffDialog
{
    public static List<string>? Show(Window owner, IEnumerable<(string Key, string Name, string Old, string New)> items)
    {
        var list = items.ToList();
        var panel = new StackPanel { Margin = new Thickness(16) };
        var checks = new List<(string Key, CheckBox Box)>();
        foreach (var it in list)
        {
            var cb = new CheckBox
            {
                IsChecked = true,
                Content = it.Name + "：" + it.Old + " → " + it.New,
                Foreground = (Brush)Application.Current.FindResource("B.Ink"),
                FontFamily = new FontFamily("Microsoft YaHei UI"),
                FontSize = 12.5,
                Margin = new Thickness(0, 6, 0, 6),
            };
            checks.Add((it.Key, cb));
            panel.Children.Add(cb);
        }
        List<string>? result = null;
        var ok = new Button
        {
            Content = "写入勾选项",
            Height = 30,
            Margin = new Thickness(8),
            HorizontalAlignment = HorizontalAlignment.Right,
            Padding = new Thickness(16, 0, 16, 0),
        };
        var cancel = new Button
        {
            Content = "取消",
            Height = 30,
            Margin = new Thickness(8),
            Padding = new Thickness(16, 0, 16, 0),
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        panel.Children.Add(buttons);

        var dlg = new Window
        {
            Title = "查看差异",
            Owner = owner,
            Width = 460,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (Brush)Application.Current.FindResource("B.Panel"),
            Content = panel,
            ResizeMode = ResizeMode.NoResize,
        };
        ok.Click += (_, _) => { result = checks.Where(c => c.Box.IsChecked == true).Select(c => c.Key).ToList(); dlg.Close(); };
        cancel.Click += (_, _) => dlg.Close();
        dlg.ShowDialog();
        return result;
    }
}
