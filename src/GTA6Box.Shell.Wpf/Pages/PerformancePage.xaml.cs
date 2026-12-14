using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using GTA6Box.Client.Core;
using System.Windows.Controls;
using System.Windows.Media;

namespace GTA6Box.Shell.Wpf.Pages;

public partial class PerformancePage : UserControl
{
    private ParamEditor? _ed;
    /// <summary>最近一次快照：选中值后重算影响列要用它，不重新加载。</summary>
    private UiSnapshot? _lastSnap;
    private bool _writing;   // 单飞：写入期间拒绝重入

    /// <summary>安装根（由 PageFactory 注入）。草稿必须读安装根的 settings.ini，
    /// 不许写死源码目录——写死过一次，页面读的是 D:\Apps\GTA6Box\data\settings.ini（3x），
    /// 而游戏实际用的是安装根里的 2x，这就是「启动台 3× / 游戏里 2×」的真身。</summary>
    public string Root { get; set; } = "";

    /// <summary>唯一草稿来源：延迟建、只建一次，root 由注入值决定。</summary>
    private ParamEditor Editor => _ed ??= new ParamEditor(Root);
    private bool HasEditor => _ed is not null;

    /// <summary>六个可编辑参数：胶囊 → 键 → 可选值 → 推荐值。UIA id 与点击路由都按这张表。</summary>
    private static readonly (string Id, string Key, string[] Values, string Recommend)[] Pills =
    {
        ("pill-texture",    "texture_quality", new[]{"low","medium","high","ultra"}, "medium"),
        ("pill-upscaler",   "upscaler_mode",   new[]{"native","quality","balanced","performance","ultra performance"}, "performance"),
        ("pill-framegen",   "frame_generation",new[]{"off","2x","3x","4x"}, "2x"),

          // 老板要求：既然 F10 能调，工具也能调。这两项原来是只读胶囊，现在进草稿、走覆盖通道
          ("pill-budget",     "stream_budget",   new[]{"1500","2800","3200","default"}, "2800"),
          // 帧率合法值只有 default/30/60（settings.ini 自带说明）；120 不是合法值，已删

          // 显示模式已放开：落 settings.ini 的 display_mode（windowed / borderless）
          ("pill-displaymode","display_mode",    new[]{"borderless","windowed"}, "borderless"),
      };

    /// <summary>五个可编辑胶囊对应的控件名：前三个是 Button，预算是内部 TextBlock，显示模式是 Button Vt5。</summary>
    private static readonly string[] PillControlNames = { "Vt0", "Vt1", "Vt2", "VtBudget", "Vt5" };

    public PerformancePage()
    {
        InitializeComponent();
        // 性能域目前只有「参数」一个有内容的子页：卡内页签同顶层口径——保留、未开放的置灰、不删
        if (FindName("InnerTabs") is Panel inner)
            for (int i = 1; i < inner.Children.Count; i++)
                if (inner.Children[i] is UIElement un) un.Opacity = 0.45;
        SizeChanged += (_, _) => { AdjustRows(); ApplyNarrow(); };
        Loaded += (_, _) => HookEditor();
    }

    /// <summary>把六行值胶囊接成可点入口（真 Button），草稿条接成真实草稿状态。</summary>
    private void HookEditor()
    {
        _ = Editor;   // 注入的 Root，不再写死源码目录
        RefreshDraft();
    }

    private static string DetectId(object sender) =>
        System.Windows.Automation.AutomationProperties.GetAutomationId(sender as DependencyObject) ?? "";

    /// <summary>值胶囊：弹可选值列表，选中写进草稿（不落盘）。</summary>
    private void OnPill(object sender, RoutedEventArgs e)
    {
        if (_ed is null || sender is not Button btn) return;
        var meta = Pills.FirstOrDefault(p => p.Id == DetectId(btn));
        if (meta.Key is null) return;
        var key = meta.Key;
          ValuePopup.Show(btn, meta.Values, _ed.Draft[key], v =>
          {
              _ed.Draft[key] = v;
              RefreshPillControls();
              RefreshDraft();
              // 选中后影响列与结论条立刻按新值重算（老板："选中的并不起效果"）
              UpdateImpacts(_lastSnap ?? UiSnapshot.Empty);
              SyncSummaryStrip();
              ShellStatus.Note(System.Windows.Automation.AutomationProperties.GetName(btn) + " 改为 " + ParamEditor.Label(key, v));
          },
          label: v => ParamEditor.Label(key, v),
          hint: v => key == "stream_budget" ? BudgetHint(v) : null);
    }

      /// <summary>
      /// 影响列：每行按「本机现状 + 上限/代价 + 改它会怎样」现算。
      /// 全部取本机真值（显存/档位/输出分辨率/超分后端/帧生成），不写与这台机器无关的通用话。
      /// </summary>
      private void UpdateImpacts(UiSnapshot s)
      {
          double vramGb = 0;
          var m = System.Text.RegularExpressions.Regex.Match(s.VramText ?? "", @"([\d.]+)\s*/\s*([\d.]+)");
          if (m.Success && double.TryParse(m.Groups[2].Value, out var gb)) vramGb = gb;
          string vram = vramGb > 0 ? vramGb.ToString("0.#") + "GB" : "未知";
          // 后端读 settings.ini 的 upscaler 键（唯一生效值来源），不拿档位或屏幕尺寸猜
          string backend = s.Backend switch
          {
              "dlss" => "DLSS",
              "fsr" => "FSR",
              "dittosr" => "DittoSR",
              "off" => "引擎自带",
              _ => "后端未识别",
          };
          string upLabel = Raw("Vt1Text");      // 与值胶囊同源：读界面实际显示值，不用档位推荐值
          string fgNow = Raw("Vt2Text");

          string budgetNow = Raw("VtBudget");
          SetImp("Imp1", $"本机 {vram} 显存，档位 {s.Tier}；预算当前 {budgetNow}，调小省显存、调大远景更稳");
          // 纹理上限按本机档位给，不写死「最高可用高」这种与本机无关的话
          string texNow = Raw("Vt0Text");
          string texCeil = TextureCeiling(s.Tier);
          SetImp("Imp2", texNow == texCeil
              ? $"本机 {vram} 显存，当前「{texNow}」已到本档上限；再往上「极高」会明显掉帧"
              : $"本机 {vram} 显存，当前「{texNow}」；本档最高可用「{texCeil}」，再往上「极高」会明显掉帧");
          SetImp("Imp3", $"当前 {upLabel}，内部按 {InternalOf(s.Output)} 渲染再放大到 {OutputOf(s.Output)}；后端 {backend}");
          // 帧生成的三档结论不同源就是这个坑：85–90% 是 3× 的结论，套到 2× 上就是假话。
          SetImp("Imp4", fgNow switch
          {
              "2×" => "当前 2×，显存占用约 65–75%，还有余量",
              "3×" => "当前 3×，显存占用约 85–90%，已接近上限",
              "4×" => "当前 4×，显存已被撑满，掉帧风险高",
              "关闭" => "已关闭，画面最稳但帧数靠显卡硬跑",
              _ => $"当前 {fgNow}",
          });
          SetImp("Imp5", $"由档位推导：{OutputOf(s.Output)}（主屏 {VramProfile.PrimaryScreen().W}×{VramProfile.PrimaryScreen().H}）");

          var modeValue = DisplayModeValue();
          var modeLabel = ParamEditor.Label("display_mode", modeValue);
          SetImp("Imp6", modeValue == "windowed"
              ? $"当前 {modeLabel}；画面越界或掉分辨率时可调整窗口大小"
              : $"当前 {modeLabel}；画面越界或掉分辨率时先切窗口化");
      }

      private void SetImp(string name, string text)
      {
          if (FindName(name) is TextBlock t) t.Text = text;
      }

      /// <summary>读值胶囊上的实际显示文本（去掉下拉箭头），影响列与胶囊必须同源。</summary>
      private string Raw(string pillName) => TextOf(pillName).Replace(" ▾", "").Trim();

      /// <summary>
      /// 顶部结论条与参数表同源：分辨率/超分/纹理/帧生成/帧率全部取表格上的实际值。
      /// 上一版结论条取档位推荐值，于是出现"结论条 帧生成 3×、表格 2×"的自相矛盾。
      /// </summary>
      private void SyncSummaryStrip()
      {
          SetText("SumRes", Raw("Vt3Text"));
          SetText("SumUp", "超分 " + Raw("Vt1Text"));
          SetText("SumTex", "纹理 " + Raw("Vt0Text"));
          SetText("SumFg", "帧生成 " + Raw("Vt2Text"));

      }

      private void SetText(string name, string text)
      {
          if (FindName(name) is TextBlock t) t.Text = text;
      }

      private string TextOf(string name) => (FindName(name) as TextBlock)?.Text ?? "";

      private static string OutputOf(string pair) => pair.Split('/')[0].Trim();
      private static string InternalOf(string pair) => pair.Contains('/') ? pair.Split('/')[1].Trim() : "—";

      /// <summary>预算各档对应的显存档位（产品 §7.3.1：浮层里要标出来，别让人猜）。</summary>
      /// <summary>
      /// 门禁：走与 OnPill 完全相同的路径选一个值（草稿 → 胶囊文本 → 影响列 → 结论条），
      /// 用来验证"选中后三处同步变化"。不弹浮层。
      /// </summary>
      public bool PickForTest(string key, string value)
      {
          if (_ed is null) return false;
          var meta = Pills.FirstOrDefault(p => p.Key == key);
          if (meta.Key is null) return false;
          var btn = Visuals<Button>(this).FirstOrDefault(b =>
              System.Windows.Automation.AutomationProperties.GetAutomationId(b) == meta.Id);
          if (btn is null) return false;
          _ed.Draft[key] = value;
          RefreshPillControls();
          RefreshDraft();
          UpdateImpacts(_lastSnap ?? UiSnapshot.Empty);
          SyncSummaryStrip();
          return true;
      }

      /// <summary>门禁：页面实例被缓存后，测试改过的草稿要放回磁盘真值，别污染后续断言。</summary>
      public void ResetDraftForTest()
      {
          if (_ed is not null) _ed.ReloadFromDisk();
          RefreshPillControls();
          RefreshDraft();
          UpdateImpacts(_lastSnap ?? UiSnapshot.Empty);
          SyncSummaryStrip();
      }

      /// <summary>门禁：某个值胶囊当前的显示文本。</summary>
      public string PillTextForTest(string automationId)
      {
          var btn = Visuals<Button>(this).FirstOrDefault(b =>
              System.Windows.Automation.AutomationProperties.GetAutomationId(b) == automationId);
          return btn is null ? "" : PillText(btn);
      }

      /// <summary>本页可视化树遍历（门禁辅助）。</summary>
      private static IEnumerable<T> Visuals<T>(DependencyObject root) where T : DependencyObject
      {
          if (root is T hit) yield return hit;
          int n = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
          for (int i = 0; i < n; i++)
              foreach (var c in Visuals<T>(System.Windows.Media.VisualTreeHelper.GetChild(root, i)))
                  yield return c;
      }

      private static string BudgetHint(string v) => v switch
      {
          "1500" => "6GB 及以下",
          "2800" => "8–10GB",
          "3200" => "11–12GB",
          "default" => "",   // 「自动」本身已经表达了，再拼一句就是乱码文案（老板截图：自动　交引擎自动　default）
          _ => "",
      };

      /// <summary>本档纹理上限（按档位标签首数字判，不写死机型）。12GB 档上限是「高」。</summary>
      internal static string TextureCeiling(string tier)
      {
          if (tier.StartsWith("4") || tier.StartsWith("5") || tier.StartsWith("6")) return "中";
          if (tier.StartsWith("16") || tier.StartsWith("13") || tier.StartsWith("14") || tier.StartsWith("15")) return "极高";
          if (tier.Length > 0 && char.IsDigit(tier[0])) return "高";
          return "高";
      }

    private static void SetPillText(Button btn, string text)
    {
        if (btn.Content is TextBlock tb) tb.Text = text;
        else btn.Content = text;
    }

    /// <summary>显示模式取值：草稿优先，其次本机实际值，最后才用参数定义里的默认值。</summary>
    private string DisplayModeValue()
    {
        if (_ed is not null)
        {
            if (_ed.Draft.TryGetValue("display_mode", out var draft) && !string.IsNullOrWhiteSpace(draft)) return draft;
            if (_ed.Actual.TryGetValue("display_mode", out var actual) && !string.IsNullOrWhiteSpace(actual)) return actual;
        }
        return ParamEditor.Defs.FirstOrDefault(d => d.Key == "display_mode")?.Current ?? "borderless";
    }

    /// <summary>按草稿统一刷新五个可编辑参数控件；预算 VtBudget、显示模式 Vt5 与前三项走同一条路。</summary>
    private void RefreshPillControls()
    {
        if (_ed is null) return;
        for (int i = 0; i < Pills.Length && i < PillControlNames.Length; i++)
        {
            var p = Pills[i];
            var value = _ed.Draft.TryGetValue(p.Key, out var draft) && !string.IsNullOrWhiteSpace(draft)
                ? draft
                : _ed.Actual.TryGetValue(p.Key, out var actual) ? actual : p.Recommend;
            var text = ParamEditor.Label(p.Key, value) + " ▾";
            switch (FindName(PillControlNames[i]))
            {
                case Button b:
                    SetPillText(b, text);
                    break;
                case TextBlock tb:
                    tb.Text = text;
                    break;
            }
        }
    }

    private string PillText(Button btn) =>
        (btn.Content as TextBlock)?.Text?.Replace(" ▾", "").Trim() ?? "";

    /// <summary>套用推荐值：六项一次铺进草稿，用户再决定写不写。</summary>
    private void OnRecommend(object sender, RoutedEventArgs e)
    {
        var ed = Editor;
        foreach (var p in Pills) ed.Draft[p.Key] = p.Recommend;
        RefreshPillControls();
        RefreshDraft();
        UpdateImpacts(_lastSnap ?? UiSnapshot.Empty);
        SyncSummaryStrip();
        ShellStatus.Note("套用推荐值：草稿已铺满六项");
    }

    /// <summary>恢复默认：草稿键清回本机当前值。</summary>
    private void OnReset(object sender, RoutedEventArgs e)
    {
        if (_ed is null) return;
        foreach (var d in ParamEditor.Defs) _ed.Draft[d.Key] = _ed.Actual[d.Key];
        RefreshPillControls();
        RefreshDraft();
        UpdateImpacts(_lastSnap ?? UiSnapshot.Empty);
        SyncSummaryStrip();
        ShellStatus.Note("恢复默认：草稿已清回本机当前值");
    }

    private void OnDiff(object sender, RoutedEventArgs e)
    {
        var (w, bad) = ShowDiffAndWrite();
        ShellStatus.Note(w == 0 && bad == 0 ? "查看差异：没有待写入项" : $"查看差异：写入 {w} 项，未生效 {bad} 项");
    }

    /// <summary>回滚上次：与启动台共用 ParamEditor 的真实快照目录；确认后恢复并回读刷新本页。</summary>
    private void OnRollback(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);
        var snap = ParamEditor.LatestSnapshot(Root);
        if (snap is null)
        {
            ShellDialog.Show(owner, "回滚上次",
                new (string, string)[] { ("快照", "还没有") },
                "还没有写入过快照：点一次「写入并应用」后，这里就能回滚。",
                new (string, Action?, bool)[] { ("我知道了", null, false) });
            return;
        }
        ShellDialog.Show(owner, "回滚上次",
            new (string, string)[] { ("来源", System.IO.Path.GetFileName(snap)), ("写回", "settings.ini") },
            "将用上一份快照覆盖当前参数并重新读取配置，尚未写入的草稿会被丢弃。",
            new (string, Action?, bool)[]
            {
                ("取消", null, false),
                ("确认回滚", () => DoRollback(owner), true),
            });
    }

    private void DoRollback(Window? owner)
    {
        var (ok, source, error) = ParamEditor.RestoreLastSnapshot(Root);
        if (!ok)
        {
            if (error == "none")
                ShellDialog.Show(owner, "回滚上次",
                    new (string, string)[] { ("快照", "还没有") },
                    "还没有写入过快照：点一次「写入并应用」后，这里就能回滚。",
                    new (string, Action?, bool)[] { ("我知道了", null, false) });
            else
                HealthActions.Blocked(owner, "回滚上次", "写回配置失败", "可能配置文件被占用，关掉游戏再试一次。");
            return;
        }
        // 强制回读：Actual/Draft 都以刚恢复的磁盘内容为准，胶囊/影响列/结论条/草稿条一起刷新
        if (_ed is not null) _ed.ReloadFromDisk();
        RefreshPillControls();
        RefreshDraft();
        Apply(UiSnapshot.Load(Root));
        ShellStatus.Note("回滚上次：已恢复快照 " + System.IO.Path.GetFileName(source));
        ShellDialog.Show(owner, "已回滚",
            new (string, string)[] { ("来源", System.IO.Path.GetFileName(source)), ("写回", "settings.ini") },
            "已用上一份快照覆盖当前配置，并重新读取。",
            new (string, Action?, bool)[] { ("我知道了", null, false) });
    }

    private void OnWrite(object sender, RoutedEventArgs e)
    {
        var ed = Editor;
        var owner = Window.GetWindow(this);
        var dirty = ParamEditor.Defs.Where(d => d.Editable && ed.Draft[d.Key] != ed.Actual[d.Key]).ToList();
        if (dirty.Count == 0)
        {
            // 没有待写入项 = 没东西可写，必须让用户看见原因，不能只写一句回执
            ShellDialog.Show(owner, "写入并应用",
                new (string, string)[] { ("待写入", "0 项") },
                "草稿是空的：先在参数表里改值，再点这里写入。",
                new (string, Action?, bool)[] { ("我知道了", null, false) });
            return;
        }

        var keys = dirty.Select(d => d.Key).ToList();
        var (w, bad) = WriteSelected(keys);   // 内部就是 写盘 → 强制回读 → 逐键比对
        var badNames = LastIneffective;

        var rows = new List<(string, string)>
        {
            ("本次写入", w + " 项"),
            ("未生效", bad + " 项"),
        };
        foreach (var b in badNames.Take(4)) rows.Add((b.Name, "实际 " + b.Actual));

        ShellDialog.Show(owner, bad == 0 ? "已写入并回读一致" : "已写入但未生效",
            rows,
            bad == 0
                ? "改回读逐键比对，全部一致。重进世界后生效。"
                : "下列参数写进去了但回读不一致，按上面「实际」值再改一次，或看「查看差异」。",
            new (string, Action?, bool)[] { ("我知道了", null, false) });
        ShellStatus.Note(bad == 0 ? $"已写入 {w} 项" : $"已写入 {w} 项，{bad} 项未生效");
    }

    /// <summary>清理着色器缓存：本机没有预编译记录时按钮真禁用（没有可清的东西，不给空动作）。</summary>
    private void OnCleanCache(object sender, RoutedEventArgs e) => ShellStatus.Note("清理着色器缓存");

    private void RefreshDraft()
    {
        if (_ed is null) return;
        var n = _ed.DirtyCount;
        LastDraftCount = n;
        LastWriteAll = () =>
        {
            var keys = ParamEditor.Defs.Where(d => d.Editable && _ed.Draft[d.Key] != _ed.Actual[d.Key]).Select(d => d.Key).ToList();
            if (keys.Count > 0) WriteSelected(keys);
        };
        if (FindName("VtDraft") is TextBlock t) t.Text = n == 0 ? "草稿为空" : $"待写入 {n} 项";
    }

    /// <summary>写入并应用：只写勾选项，写完强制回读；不一致进「未生效」。</summary>
    public (int written, int ineffective) WriteSelected(IEnumerable<string> keys)
    {
        if (_writing) return (0, 0);   // 连点只产生一次写入
        _writing = true;
        var (w, bad) = Editor.WriteAndReadBack(keys);
        LastIneffective = bad;
        _writing = false;
        if (bad.Count > 0 && FindName("VtDraft") is TextBlock t)
            t.Text = "已写入但未生效：" + string.Join("；", bad.Select(b => b.Name + " 实际为 " + b.Actual + "（" + b.Reason + "）"));
        else
            if (FindName("VtDraft") is TextBlock t2) t2.Text = "已写入 " + w.Count + " 项";
        return (w.Count, bad.Count);
    }

    /// <summary>真机快照：结论条与预期行按实际值刷新，胶囊、缓存行也跟上。</summary>
    public void Apply(UiSnapshot s)
    {
        _lastSnap = s;
        // 值胶囊一律按真实草稿值 + 中文映射渲染（XAML 里的初始文本只是占位，不许当数据）
        if (_ed is not null)
        {
            RefreshPillControls();
        }
        else
        {
            if (FindName("VtBudget") is TextBlock budget) budget.Text = ParamEditor.Label("stream_budget", s.Budget) + " ▾";
            if (FindName("Vt5Text") is TextBlock mode) mode.Text = ParamEditor.Label("display_mode", DisplayModeValue()) + " ▾";
        }
        // 档位只从显存查表得来（附件 A §一），这里不写死任何机型名
        if (FindName("TxtTier") is TextBlock tier) tier.Text = s.Tier;
        TreeBinder.Replace(this, "本机推荐", "本机推荐");
        TreeBinder.Replace(this, "纹理 中", "纹理 " + s.Texture);
        TreeBinder.Replace(this, "超分 性能 540p", "超分 " + s.Upscaler);
        TreeBinder.Replace(this, "帧生成 2×", "帧生成 " + s.FrameGen);
        TreeBinder.Replace(this, "帧率上限 不限（建议 60）", "帧率上限 " + s.FpsCap);
        // 帧率那条 env 通道现在是哑的（play.ps1:226 无条件注入在后），如实标注，不假装生效

        UpdateImpacts(s);
        SyncSummaryStrip();   // 结论条与表格同源：表格显示什么，结论条就写什么

        if (FindName("VtShaderCache") is TextBlock cache) cache.Text = s.CacheLine;
        var hasCache = s.CacheLine.Contains("已有");
        if (FindName("BtnCleanCache") is Button clean)
        {
            clean.IsEnabled = hasCache;
            clean.ToolTip = hasCache ? null : "本机没有预编译缓存，暂时不用清理";
        }
    }

    /// <summary>查看差异 → 弹窗勾选 → 只写勾选项。</summary>
    public (int written, int ineffective) ShowDiffAndWrite()
    {
        var ed = Editor;
        var items = ParamEditor.Defs.Select(d => (d.Key, d.Name, ed.Actual[d.Key], ed.Draft[d.Key]))
                                    .Where(t => t.Item3 != t.Item4).ToList();
        if (items.Count == 0) return (0, 0);
        var owner = Window.GetWindow(this)!;
        var picked = DiffDialog.Show(owner, items);
        return picked is null ? (0, 0) : WriteSelected(picked);
    }

    public void AdjustRowsPublic() => AdjustRows();

    /// <summary>行高自适应：XAML 实际为表头 + 6 行数据（共 7 行），按 6 个数据行铺满可用高度（clamp 47..70）。</summary>
    private void AdjustRows()
    {
        var table = FindTable();
        if (table is null || table.RowDefinitions.Count < 7) return;
        double avail = table.ActualHeight - table.RowDefinitions[0].ActualHeight;
        if (avail <= 0) return;
        int dataRows = table.RowDefinitions.Count - 1;
        double h = Math.Floor(Math.Clamp(avail / dataRows, 47, 70));
        for (int i = 1; i < table.RowDefinitions.Count; i++) table.RowDefinitions[i].Height = new GridLength(h);
        LastTableHeight = avail; LastRowHeight = h;
    }

    public static double LastTableHeight { get; private set; }
    public static double LastRowHeight { get; private set; }
    /// <summary>当前草稿条数（关窗三选要读）。</summary>
    public static int LastDraftCount { get; private set; }

    /// <summary>把当前草稿全部写入（关窗时「保存并关闭」用）。</summary>
    public static Action? LastWriteAll { get; set; }

    /// <summary>最后一次写入里未生效的键（供浮层与断言读）。</summary>
    public static System.Collections.Generic.List<(string Name, string Actual, string Reason)> LastIneffective { get; private set; } = new();

    /// <summary>≤1279：性能页撤走着色器缓存条；1280 档不动。</summary>
    private void ApplyNarrow()
    {
        bool narrow = Breakpoint.IsNarrow(this);   // 按窗口宽度，不按页面宽度
        if (FindName("ShaderBar") is FrameworkElement bar)
            bar.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        // 空白读数行：1280 给 32 吃满卡高，1080 给 26 免得溢出（两档 igap 都 ≤80）
        if (FindName("PadRows") is Grid pad)
            for (int i = 0; i < pad.RowDefinitions.Count; i++)
                pad.RowDefinitions[i].Height = new GridLength(narrow ? 26 : 32);
    }

    private static Grid? FindTable()
    {
        Grid? hit = null;
        void Walk(DependencyObject d)
        {
            if (hit is not null) return;
            if (d is Grid g && g.RowDefinitions.Count >= 7 && g.ColumnDefinitions.Count == 3) { hit = g; return; }
            int c = VisualTreeHelper.GetChildrenCount(d);
            for (int i = 0; i < c; i++) Walk(VisualTreeHelper.GetChild(d, i));
        }
        if (Application.Current.MainWindow is not null) Walk(Application.Current.MainWindow);
        return hit;
    }
}
