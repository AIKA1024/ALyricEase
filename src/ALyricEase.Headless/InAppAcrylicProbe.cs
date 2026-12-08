using ALyricEase.Controls;
using ALyricEase.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SkiaSharp;

namespace ALyricEase.Headless;

internal static class InAppAcrylicProbe
{
    public static void Run()
    {
        var left = new Border { HorizontalAlignment = HorizontalAlignment.Left };
        var anchor = new Button
        {
            Margin = new Thickness(120, 20, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top
        };
        var player = new PlayerBarView { VerticalAlignment = VerticalAlignment.Bottom };
        var page = new Grid { Children = { left, anchor, player } };
        var window = new Window { Width = 800, Height = 400, Content = page };
        var menu = new InAppMenuFlyout();
        var item = new MenuItem { Width = 200, Height = 60 };
        menu.Items.Add(item);
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            menu.ShowAt(anchor);
            Dispatcher.UIThread.RunJobs();
            var surfaces = window.GetVisualDescendants().OfType<ChromeAcrylicLayer>().ToArray();
            if (surfaces.Length != 2 || surfaces.Any(s => s.Material?.BackgroundSource != AcrylicBackgroundSource.None))
                throw new InvalidOperationException("播放栏和菜单均应使用应用内材质。");
            var center = item.TranslatePoint(new Point(item.Bounds.Width / 2, item.Bounds.Height / 2), window)!.Value;
            var x = (int)center.X;
            left.Width = x;
            var playerY = (int)player.TranslatePoint(new Point(0, player.Bounds.Height / 2), window)!.Value.Y;
            foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
            {
                window.RequestedThemeVariant = theme;
                foreach (var reverse in new[] { false, true })
                {
                    left.Background = reverse ? Brushes.Blue : Brushes.Red;
                    page.Background = reverse ? Brushes.Red : Brushes.Blue;
                    for (var i = 0; i < 20; i++)
                    {
                        Thread.Sleep(16);
                        Dispatcher.UIThread.RunJobs();
                        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    }
                    using var frame = window.CaptureRenderedFrame()!;
                    using var stream = new MemoryStream();
                    frame.Save(stream);
                    stream.Position = 0;
                    using var image = SKBitmap.Decode(stream);
                    foreach (var y in new[] { playerY, (int)center.Y })
                    {
                        int RedMinusBlue(int dx)
                        {
                            var pixel = image.GetPixel(x + dx, y);
                            if (pixel.Alpha != 255)
                                throw new InvalidOperationException($"Opaque page was erased at {x + dx},{y}: {pixel}");
                            return pixel.Red - pixel.Blue;
                        }
                        var sign = reverse ? -1 : 1;
                        var red = sign * RedMinusBlue(-40);
                        var blue = -sign * RedMinusBlue(40);
                        var edge = Math.Abs(RedMinusBlue(-2) - RedMinusBlue(2));
                        var tint = image.GetPixel(x - 40, y).Green;
                        if ((theme == ThemeVariant.Light) != (tint > 80))
                            throw new InvalidOperationException($"Acrylic tint at {x},{y} ({theme}): green={tint}");
                        // 纯红、纯蓝的通道差应只剩约一成半，同时仍能分辨两侧底色。
                        if (red is < 24 or > 54 || blue is < 24 or > 54 || edge >= red + blue - 20)
                            throw new InvalidOperationException($"Acrylic at {x},{y} ({theme}, reverse={reverse}): red={red}, blue={blue}, edge={edge}");
                    }
                }
            }
            Console.WriteLine("[inapp-acrylic] PASS 播放栏和菜单均保留页面底色、模糊边界和材质着色");
        }
        finally
        {
            menu.Hide();
            window.Close();
        }
    }
}
