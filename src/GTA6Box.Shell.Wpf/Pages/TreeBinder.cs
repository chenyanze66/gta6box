using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>按定稿字面量就地替换成真值的绑定器：不改 XAML 结构，只在页面上找同名文案替换。</summary>
public static class TreeBinder
{
    public static IEnumerable<TextBlock> Texts(DependencyObject root)
    {
        if (root is TextBlock tb) yield return tb;
        int n = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < n; i++)
            foreach (var t in Texts(VisualTreeHelper.GetChild(root, i))) yield return t;
    }

    /// <summary>命中定稿字面量就换成真值；返回替换成功的条数。</summary>
    public static int Replace(DependencyObject root, string literal, string value)
    {
        int hit = 0;
        foreach (var tb in Texts(root).Where(t => t.Text == literal)) { tb.Text = value; hit++; }
        return hit;
    }

    /// <summary>按"符号开头"的顺序替换（体检/自检这类多行列表用）。</summary>
    public static int ReplaceSymbolRows(DependencyObject root,
        IReadOnlyList<(string Sym, string Title, string Right, bool Warn, bool Block)> rows, string resPrefix)
    {
        var targets = Texts(root)
            .Where(t => t.Text.StartsWith("✓ ") || t.Text.StartsWith("✗ ") || t.Text.StartsWith("! "))
            .ToList();
        int hit = 0;
        for (int i = 0; i < targets.Count && i < rows.Count; i++)
        {
            var r = rows[i];
            targets[i].Text = r.Sym + " " + r.Title + "　　" + r.Right;
            try
            {
                targets[i].Foreground = (Brush)Application.Current.FindResource(
                    r.Block ? "B.Block" : r.Warn ? "B.Warn" : "B.Ink2");
            }
            catch { }
            hit++;
        }
        return hit;
    }
}
