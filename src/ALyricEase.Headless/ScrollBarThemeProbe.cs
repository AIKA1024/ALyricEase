using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Headless;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace ALyricEase.Headless;

/// <summary>
/// 滚动条是否还是"静止时可见的细线、悬停变宽"(--scrollbar)。
///
/// 背景(2026-12-02 用户报告):切 Fluent 2 后,滚动条静止时整条看不见,鼠标放上去才浮现。
/// 不是模板失效 —— Scrolling.axaml 的隐含 ControlTheme 照样命中(模板部件 TrackRect /
/// PART_LineUpButton 都在),真正的原因是滑块的静止填充引用了 **Fluent 1 有、Fluent 2 已删除**
/// 的 `ScrollBarPanningThumbBackground`:动态资源解析不到就成了 null,Fill=null 的 Rectangle
/// 什么都不画 ⇒ 静止态"隐形";指针移到滑块上时 `^:pointerover` 换成仍然存在的
/// `ScrollBarThumbFillPointerOver` 才重新画出来 —— 恰好复现"悬停才显示"。
/// 同类键 `ScrollBarTrackBorderThemeThickness` 在 Fluent 2 也改名为 `ScrollBarTrackThemeBorderThickness`。
///
/// 回归线(任一条不满足即 FAIL):
///   1. Scrolling.axaml 引用的主题资源键在当前主题里必须全部解析得到(防再次静默透明);
///   2. 静止态:Thumb 的 Fill 是可见实色(alpha&gt;0)、实宽 ~2.8px(12px 轨道里的细线);
///   3. 悬停后 ScrollBar 自己起 ShowDelay 定时器置 IsExpanded:轨道/箭头浮现、Thumb 恢复 8px;
///   4. 指针移开(HideDelay 压到 0)后收回细线。
/// </summary>
internal static class ScrollBarThemeProbe
{
    /// <summary>Scrolling.axaml 依赖的**主题**资源键(文件内 Styles.Resources 自定义的键不在此列)。
    /// 改 Scrolling.axaml 的 DynamicResource 时同步这份清单。</summary>
    private static readonly string[] ThemeKeys =
    [
        "ScrollBarBackground", "ScrollBarBackgroundPointerOver", "ScrollBarBorderBrush",
        "ScrollBarButtonArrowForeground", "ScrollBarButtonArrowForegroundDisabled",
        "ScrollBarButtonArrowForegroundPointerOver", "ScrollBarButtonArrowForegroundPressed",
        "ScrollBarButtonBackground", "ScrollBarButtonBorderBrush",
        "ScrollBarThumbFillDisabled", "ScrollBarThumbFillPointerOver", "ScrollBarThumbFillPressed",
        "ScrollBarTrackFill", "ScrollBarTrackFillPointerOver", "ScrollBarTrackStroke",
        "ScrollBarTrackStrokePointerOver", "ScrollBarTrackThemeBorderThickness",
        "ScrollViewerScrollBarsSeparatorBackground",
        // 项目自己的键(Colors.axaml),同样必须存在
        "ScrollBarThumbRest",
    ];

    public static async Task RunAsync()
    {
        var include = new StyleInclude(new Uri("avares://ALyricEase/"))
        {
            Source = new Uri("avares://ALyricEase/Styles/Controls/Scrolling.axaml"),
        };
        Application.Current!.Styles.Add(include);

        var host = new UserControl
        {
            Content = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = new Border { Height = 2000, Background = Brushes.SlateGray },
            },
        };
        var win = new Window { Width = 480, Height = 360, Content = host };
        win.Show();
        await Task.Delay(80);

        // 主题变体要等窗口起来才定下来(ThemeDictionaries 里的键此时才解析得到)
        var failed = AuditThemeKeys(win.ActualThemeVariant);

        var sv = host.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        var bar = sv?.GetVisualDescendants().OfType<ScrollBar>()
            .FirstOrDefault(b => b.Orientation == Orientation.Vertical && b.IsEffectivelyVisible);
        var thumb = bar?.GetVisualDescendants().OfType<Thumb>().FirstOrDefault();
        var visual = thumb?.GetVisualDescendants().OfType<Rectangle>().FirstOrDefault(r => r.Name == "ThumbVisual");
        if (sv is null || bar is null || thumb is null)
        {
            Console.Error.WriteLine("[scrollbar] [FAIL] 夹具里没有可见的纵向滚动条/滑块");
            Environment.ExitCode = 1;
            win.Close();
            return;
        }

        // 模板归属:项目的模板才有 TrackRect
        var trackRect = bar.GetVisualDescendants().OfType<Rectangle>().FirstOrDefault(r => r.Name == "TrackRect");
        failed += Check(trackRect is not null, "滚动条用的是项目模板(有 TrackRect)");

        // 静止态
        var restAlpha = visual?.Fill is ISolidColorBrush { Color.A: > 0 } restFill ? restFill.Color.A : (byte)0;
        failed += Check(restAlpha > 0,
            $"静止时滑块填充可见(alpha={restAlpha},Fill={visual?.Fill?.ToString() ?? "null"})");
        var restWidth = VisualWidth(thumb, bar);
        failed += Check(restWidth is > 1.5 and < 4.5, $"静止是细线(实宽 {restWidth:F1}px,轨道 {bar.Bounds.Width:F0}px)");

        // 展开态:ScrollBar 自己在 OnPointerEntered 里起 ShowDelay(0.5s)定时器才置 IsExpanded
        var hover = bar.TranslatePoint(new Point(bar.Bounds.Width / 2, Math.Min(20, bar.Bounds.Height / 2)), win);
        if (hover is not { } point)
        {
            Console.Error.WriteLine("[scrollbar] [FAIL] 算不出滚动条上的悬停点");
            Environment.ExitCode = 1;
            win.Close();
            return;
        }
        win.MouseMove(point);
        await Task.Delay(bar.ShowDelay + TimeSpan.FromMilliseconds(350));

        var expandedWidth = VisualWidth(thumb, bar);
        var trackOpacity = trackRect?.Opacity ?? 0;
        var arrowOpacity = bar.GetVisualDescendants().OfType<RepeatButton>()
            .Where(b => b.Name is "PART_LineUpButton" or "PART_LineDownButton")
            .Select(b => b.Opacity).DefaultIfEmpty(0).Max();
        failed += Check(bar.IsExpanded, $"悬停 {bar.ShowDelay.TotalMilliseconds:F0}ms 后展开(IsExpanded={bar.IsExpanded}, pointerOver={bar.IsPointerOver})");
        failed += Check(expandedWidth is > 6 and < 10, $"展开后滑块恢复全宽(实宽 {expandedWidth:F1}px)");
        failed += Check(trackOpacity > 0.99, $"展开后轨道浮现(Opacity={trackOpacity:F2})");
        failed += Check(arrowOpacity > 0.99, $"展开后步进箭头出现(Opacity={arrowOpacity:F2})");
        failed += Check(expandedWidth > restWidth + 2, $"宽窄两态可区分(静止 {restWidth:F1}px → 展开 {expandedWidth:F1}px)");

        // 收起:把 HideDelay 压到 0,指针移开后必须回到细线
        bar.HideDelay = TimeSpan.Zero;
        win.MouseMove(new Point(4, 4));
        await Task.Delay(400);
        failed += Check(!bar.IsExpanded && VisualWidth(thumb, bar) < 4.5,
            $"移开指针后收回细线(IsExpanded={bar.IsExpanded}, 实宽 {VisualWidth(thumb, bar):F1}px)");

        Console.WriteLine(failed == 0
            ? "[scrollbar] [PASS] 静止是可见细线、悬停变宽,配色键全部可解析"
            : $"[scrollbar] [FAIL] {failed} 项不符");
        Environment.ExitCode = failed == 0 ? 0 : 1;
        win.Close();
    }

    private static int AuditThemeKeys(ThemeVariant variant)
    {
        var missing = ThemeKeys.Where(k => !Application.Current!.TryFindResource(k, variant, out _)).ToList();
        foreach (var key in missing)
            Console.WriteLine($"[scrollbar] [FAIL] 主题里没有资源键 {key} —— 动态资源会静默解析成 null");
        Console.WriteLine($"[scrollbar] 主题资源键 {ThemeKeys.Length - missing.Count}/{ThemeKeys.Length} 可解析(变体 {variant})");
        return missing.Count;
    }

    /// <summary>控件在祖先坐标系里的实际绘制宽度(RenderTransform 也算进去,收缩态比布局宽度窄)。</summary>
    private static double VisualWidth(Visual target, Visual ancestor)
    {
        var left = target.TranslatePoint(new Point(0, 0), ancestor);
        var right = target.TranslatePoint(new Point(target.Bounds.Width, 0), ancestor);
        if (left is not { } l || right is not { } r) return target.Bounds.Width;
        return Math.Abs(r.X - l.X);
    }

    private static int Check(bool ok, string message)
    {
        Console.WriteLine($"[scrollbar]   {(ok ? "OK  " : "FAIL")} {message}");
        return ok ? 0 : 1;
    }
}
