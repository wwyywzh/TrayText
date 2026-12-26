using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using TrayText.Core.Models;
using TrayText.Core.Services;

namespace TrayText.Services;

/// <summary>
/// 将 TextDiffEngine 的对比结果渲染为 WPF FlowDocument（红底删除线表示删改，绿底表示新增/替换），自动适配深浅主题与字号预设。
/// </summary>
public static class DiffFlowRenderer
{
    public static FlowDocument Render(
        string? originalText,
        string? revisedText,
        bool? isDark = null,
        AppFontSizePreset? fontSizePreset = null)
    {
        var dark = isDark ?? ThemeService.IsDark;
        var metrics = ThemeService.GetFontMetrics(fontSizePreset ?? ThemeService.CurrentFontSizePreset);

        var primaryFg = CreateBrush(dark ? Color.FromRgb(0xF3, 0xF4, 0xF6) : Color.FromRgb(0x18, 0x18, 0x1B));
        var delFg = CreateBrush(dark ? Color.FromRgb(0xFC, 0xA5, 0xA5) : Color.FromRgb(0xB9, 0x1C, 0x1C));
        var delBg = CreateBrush(dark ? Color.FromRgb(0x45, 0x1A, 0x1A) : Color.FromRgb(0xFE, 0xE2, 0xE2));
        var insFg = CreateBrush(dark ? Color.FromRgb(0x86, 0xEF, 0xAC) : Color.FromRgb(0x15, 0x80, 0x3D));
        var insBg = CreateBrush(dark ? Color.FromRgb(0x14, 0x3B, 0x24) : Color.FromRgb(0xDC, 0xFC, 0xE7));

        var doc = new FlowDocument
        {
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI, sans-serif"),
            FontSize = metrics.Editor,
            Foreground = primaryFg,
            PagePadding = new Thickness(4, 2, 4, 8),
            LineHeight = metrics.LineHeight,
            TextAlignment = TextAlignment.Left
        };

        var segments = TextDiffEngine.ComputeDiff(originalText, revisedText);
        var paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 8) };

        foreach (var seg in segments)
        {
            var parts = seg.Text.Split('\n');
            for (var i = 0; i < parts.Length; i++)
            {
                if (parts[i].Length > 0)
                {
                    var run = new Run(parts[i]);
                    switch (seg.Op)
                    {
                        case DiffOp.Delete:
                            run.Foreground = delFg;
                            run.Background = delBg;
                            run.TextDecorations = TextDecorations.Strikethrough;
                            break;
                        case DiffOp.Insert:
                            run.Foreground = insFg;
                            run.Background = insBg;
                            run.FontWeight = FontWeights.Medium;
                            break;
                        default:
                            run.Foreground = primaryFg;
                            break;
                    }

                    paragraph.Inlines.Add(run);
                }

                if (i < parts.Length - 1)
                {
                    paragraph.Inlines.Add(new LineBreak());
                }
            }
        }

        doc.Blocks.Add(paragraph);
        return doc;
    }

    private static SolidColorBrush CreateBrush(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }
}
