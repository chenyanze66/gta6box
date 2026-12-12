using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// 就地浮层：说明类动作（建议更新 / 查看版本 / 分页设置）用它给可感知结果。
/// 用非模态 <see cref="Window.Show"/> 而不是 ShowDialog —— 模态会把门禁的 Invoke 卡死在对话框消息环里。
/// </summary>
public static class ShellDialog
{
    /// <summary>当前打开的浮层（门禁收尾与换页时统一关掉）。</summary>
    public static readonly List<Window> Open = new();

    public static void CloseAll()
    {
        foreach (var w in Open.ToArray())
        {
            try { w.Close(); } catch { }
        }
        Open.Clear();
    }

    /// <summary>弹一个说明层。actions 里 Act 为 null 的按钮只关窗。</summary>
    public static Window Show(Window? owner, string title,
        IReadOnlyList<(string, string)> rows, string body,
        IReadOnlyList<(string Label, Action? Act, bool Primary)> actions)
    {
        var panel = new StackPanel { Margin = new Thickness(20, 16, 20, 16) };

        panel.Children.Add(new TextBlock
        {
            Text = title,
            Style = (Style)Application.Current.FindResource("T.Title"),
            Margin = new Thickness(0, 0, 0, 10),
        });

        foreach (var row in rows)
        {
            var label = row.Item1;
            var value = row.Item2;
            var grid = new Grid { Height = 30, MinWidth = 380 };
            grid.Children.Add(new TextBlock
            {
                Text = label,
                Style = (Style)Application.Current.FindResource("T.Dim"),
                VerticalAlignment = VerticalAlignment.Center,
            });
            grid.Children.Add(new TextBlock
            {
                Text = value,
                Style = (Style)Application.Current.FindResource("T.Sub"),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
            });
            panel.Children.Add(grid);
        }

        if (!string.IsNullOrWhiteSpace(body))
        {
            panel.Children.Add(new TextBlock
            {
                Text = body,
                Style = (Style)Application.Current.FindResource("T.Dim"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 10, 0, 0),
            });
        }

        var win = new Window
        {
            Title = title,
            Owner = owner,
            SizeToContent = SizeToContent.WidthAndHeight,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ShowInTaskbar = false,
        };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0),
        };
        foreach (var (label, act, primary) in actions)
        {
            var b = new Button
            {
                Content = label,
                Height = 32,
                Padding = new Thickness(16, 0, 16, 0),
                Margin = new Thickness(10, 0, 0, 0),
                Style = (Style)Application.Current.FindResource(primary ? "Btn.Main" : "Btn.MainGhost"),
            };
            System.Windows.Automation.AutomationProperties.SetName(b, label);
            System.Windows.Automation.AutomationProperties.SetAutomationId(b, "dlg-" + Guid.NewGuid().ToString("N").Substring(0, 6));
            b.Click += (_, _) =>
            {
                try { act?.Invoke(); } catch { }
                try { win.Close(); } catch { }
            };
            buttons.Children.Add(b);
        }
        panel.Children.Add(buttons);

        win.Content = new Border
        {
            CornerRadius = (CornerRadius)Application.Current.FindResource("R.Panel"),
            Background = (Brush)Application.Current.FindResource("B.Panel"),
            BorderBrush = (Brush)Application.Current.FindResource("B.Stroke"),
            BorderThickness = new Thickness(1),
            Child = panel,
        };

        win.Closed += (_, _) => Open.Remove(win);
        Dump("SHOW", title, rows, body);
        Open.Add(win);
        win.Show();
        return win;
    }

    /// <summary>取证：设了 GTA6BOX_DIALOG_DUMP 就把浮层内容追加写进该文件（浮层是独立窗口，截图抓不到）。</summary>
    private static void Dump(string kind, string title, IReadOnlyList<(string, string)> rows, string body)
    {
        var path = Environment.GetEnvironmentVariable("GTA6BOX_DIALOG_DUMP");
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"[{DateTime.Now:HH:mm:ss}] {kind} {title}");
            foreach (var r in rows) sb.AppendLine("  " + r.Item1 + " = " + r.Item2);
            if (!string.IsNullOrWhiteSpace(body)) sb.AppendLine("  · " + body);
            File.AppendAllText(path, sb.ToString(), System.Text.Encoding.UTF8);
        }
        catch { }
    }

    /// <summary>用系统默认程序打开一个 URL / 文件；失败返回 false（调用方给人话）。</summary>
    public static bool OpenExternal(string target)
    {
        ExternalCalls++;   // 门禁按这个数断言"点击不自动拉浏览器"，比数浏览器进程稳（Edge 后台会自己起进程）
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true });
            return true;
        }
        catch { return false; }
    }

    /// <summary>程序自己发起的外部打开次数（门禁断言用）。</summary>
    public static int ExternalCalls { get; private set; }

    public static void ResetExternalCallsForTest() => ExternalCalls = 0;
}
