using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ALyricEase.Controls;
using ALyricEase.Infrastructure;
using ALyricEase.Models;
using ALyricEase.ViewModels;
using ALyricEase.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace ALyricEase.Headless;

/// <summary>排序/筛选共享状态与原版响应式控件的无网络回归探针。</summary>
public static class CollectionFilterProbe
{
    public static int Run()
    {
        try
        {
            VerifyTrackProjection();
            VerifyAlbumProjection();
            VerifyResponsiveControl();
            VerifyPlaylistComposition();
            Console.WriteLine("[collection-filter] PASS");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[collection-filter] FAIL: {ex.Message}");
            return 1;
        }
    }

    private static void VerifyTrackProjection()
    {
        var rows = new List<SongItemViewModel>
        {
            Row(1, "Zulu", "Beta", "Record C"),
            Row(2, "Alpha", "Gamma", "Record B"),
            Row(3, "Beta", "Alpha", "Record A"),
        };
        var state = CollectionSortAndFilterViewModel.ForTracks("在歌曲中搜索");

        state.SelectedSortIndex = 2;
        AssertSequence(state.ApplyToTracks(rows).Select(row => row.Name), "Beta", "Zulu", "Alpha");

        state.SearchText = "record b";
        AssertSequence(state.ApplyToTracks(rows).Select(row => row.Name), "Alpha");

        state.Reset();
        Assert(!state.IsActive && state.SelectedSortIndex == 0 && state.SearchText.Length == 0,
            "重置没有恢复原始状态");
        AssertSequence(state.ApplyToTracks(rows).Select(row => row.Name), "Zulu", "Alpha", "Beta");

        // 上游个别条目 name 为 null(实测"我喜欢的音乐"缓存里有:Id=2674433476, name/artist/album 全空)。
        // 旧实现 value.Contains 会在输入第一个字时抛 NRE,Avalonia 把异常消息显示在输入框下方
        // (用户看到"未将对象引用设置到对象的实例")。
        var withNullName = rows.Append(Row(4, null!, "Delta", "Record D")).ToList();
        state.SearchText = "delta";
        var nullNameMatch = state.ApplyToTracks(withNullName);
        Assert(nullNameMatch.Count == 1 && nullNameMatch[0].Artist == "Delta",
            "空歌名曲目没有按表演者命中(或在筛选时抛了 NRE)");
        state.SearchText = null!;
        Assert(state.ApplyToTracks(withNullName).Count == 4,
            "空查询串(文本框回收写成 null)没有返回全部曲目");
        state.Reset();
    }

    private static void VerifyAlbumProjection()
    {
        var albums = new[]
        {
            new AlbumCardViewModel(1, "Zulu", ""),
            new AlbumCardViewModel(2, "Alpha", ""),
            new AlbumCardViewModel(3, "Beta Live", ""),
        };
        var state = CollectionSortAndFilterViewModel.ForAlbums("在专辑中搜索");
        state.SelectedSortIndex = 1;
        state.SearchText = "a";
        AssertSequence(state.ApplyToAlbums(albums).Select(album => album.Title), "Alpha", "Beta Live");
    }

    private static void VerifyResponsiveControl()
    {
        var state = CollectionSortAndFilterViewModel.ForTracks("在歌单中搜索");
        var control = new TrackCollectionSortAndFilterControl { DataContext = state };
        var window = new Window { Width = 820, Height = 160, Content = control };
        window.Show();
        Drain();
        Assert(ReferenceEquals(control.DataContext, state), "控件没有接入筛选状态");
        Assert(control.Classes.Contains("wide"), "宽布局没有激活");

        window.Width = 500;
        Drain();
        Assert(!control.Classes.Contains("wide"), "窄布局没有激活");
        window.Close();
    }

    private static void VerifyPlaylistComposition()
    {
        var vm = ServiceLocator.Get<PlaylistViewModel>();
        vm.SelectedPlaylist = new PlaylistItemViewModel(new Playlist
        {
            Id = 123456,
            Name = "筛选布局测试歌单",
            TrackCount = 120,
            Description = "用于确认展开控件保持在头部容器内部。",
        });
        vm.CreatorName = "测试用户";
        vm.Filters.IsExpanded = false;

        var view = new PlaylistView { DataContext = vm };
        var window = new Window { Width = 520, Height = 760, Content = view };
        window.Show();
        Drain();

        var hero = view.FindControl<Border>("HeroCard")
                   ?? throw new InvalidOperationException("找不到歌单头部");
        var filter = hero.GetVisualDescendants()
            .OfType<TrackCollectionSortAndFilterControl>().SingleOrDefault()
            ?? throw new InvalidOperationException("歌单头部缺少排序筛选控件");
        var toggle = hero.GetVisualDescendants().OfType<ToggleButton>()
            .Single(button => button.Classes.Contains("filter-expander") && button.IsEffectivelyVisible);
        var play = hero.GetVisualDescendants().OfType<Button>()
            .Single(button => button.Classes.Contains("play-all") && button.IsEffectivelyVisible);
        var heart = hero.GetVisualDescendants().OfType<Button>()
            .Single(button => button.IsEffectivelyVisible
                              && button.GetVisualDescendants().OfType<TextBlock>()
                                  .Any(text => text.Text == "心动模式"));
        var more = hero.GetVisualDescendants().OfType<Button>()
            .Single(button => button.Classes.Contains("hero-action-more") && button.IsEffectivelyVisible);
        Assert(play.Bounds.Height == 36 && heart.Bounds.Height == 36
               && more.Bounds.Height == 36 && toggle.Bounds.Height == 36,
            $"头部按钮高度不统一：播放={play.Bounds.Height}, 心动={heart.Bounds.Height}, 更多={more.Bounds.Height}, 展开={toggle.Bounds.Height}");
        // 方角外观由全局 play-all-square / hero-action-more 提供(专辑页头部共用同一份),
        // 这里顺带守住:胶囊圆角回来就说明全局样式被页面局部值压掉了。
        Assert(Math.Abs(play.CornerRadius.TopLeft - 4) < 0.01 && Math.Abs(more.CornerRadius.TopLeft - 4) < 0.01,
            $"歌单头部按钮不是方角：播放={play.CornerRadius.TopLeft}, 更多={more.CornerRadius.TopLeft}");
        var morePosition = more.TranslatePoint(new Point(0, 0), hero)!.Value;
        var togglePosition = toggle.TranslatePoint(new Point(0, 0), hero)!.Value;
        Assert(togglePosition.X > morePosition.X + more.Bounds.Width,
            "展开按钮没有保持在操作行最右侧");
        var menu = more.Flyout as MenuFlyout
                   ?? throw new InvalidOperationException("更多按钮没有 MenuFlyout");
        Assert(menu.Items.OfType<MenuItem>().Select(item => item.Header?.ToString())
                   .SequenceEqual(new[] { "分享", "在浏览器中打开", "复制链接" }),
            "更多按钮的菜单结构与原版不一致");
        menu.ShowAt(more);
        Drain();
        Assert(menu.IsOpen, "更多按钮的 Flyout 没有正常打开");
        menu.Hide();
        Drain();
        var collapsedPosition = toggle.TranslatePoint(new Point(0, 0), window)
                                ?? throw new InvalidOperationException("无法读取收起按钮坐标");
        var collapsedLocalPosition = toggle.TranslatePoint(new Point(0, 0), hero)
                                     ?? throw new InvalidOperationException("无法读取按钮在头部内的坐标");
        var collapsedHeroHeight = hero.Bounds.Height;
        var collapsedBottomGap = collapsedHeroHeight - collapsedLocalPosition.Y - toggle.Bounds.Height;
        Assert(collapsedBottomGap <= 30,
            $"折叠状态仍有多余底部占位：{collapsedBottomGap:F1}px");

        vm.Filters.IsExpanded = true;
        Drain();
        var expandedPosition = toggle.TranslatePoint(new Point(0, 0), window)
                               ?? throw new InvalidOperationException("无法读取展开按钮坐标");
        Assert(Math.Abs(collapsedPosition.X - expandedPosition.X) < 0.5
               && Math.Abs(collapsedPosition.Y - expandedPosition.Y) < 0.5,
            $"展开前后按钮发生位移：{collapsedPosition} -> {expandedPosition}");
        Assert(hero.Bounds.Height > collapsedHeroHeight,
            "展开筛选区后头部没有向下增长");
        Assert(filter.IsVisible && filter.Bounds.Width > 0 && filter.Bounds.Height > 0,
            "歌单排序筛选控件展开后没有参与布局");
        var combo = filter.FindControl<ComboBox>("SortCombo")!;
        var search = filter.FindControl<TextBox>("SearchBox")!;
        Assert(combo.ItemCount == 4 && combo.SelectedIndex == 0,
            $"排序选项绑定异常：ItemCount={combo.ItemCount}, SelectedIndex={combo.SelectedIndex}");
        Assert(search.PlaceholderText == "在歌单中搜索", "搜索占位提示没有绑定到页面状态");
        var filterTop = filter.TranslatePoint(new Point(0, 0), hero)?.Y ?? double.NaN;
        Assert(filterTop >= 0 && filterTop + filter.Bounds.Height <= hero.Bounds.Height + 0.5,
            "歌单排序筛选控件超出了头部容器");

        var screenshot = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "aly-collection-filter.png");
        using (var bitmap = new RenderTargetBitmap(
                   new PixelSize((int)window.ClientSize.Width, (int)window.ClientSize.Height),
                   new Vector(96, 96)))
        {
            bitmap.Render(window);
            bitmap.Save(screenshot, PngBitmapEncoderOptions.Default);
        }
        Console.WriteLine($"[collection-filter] 截图: {screenshot}");
        window.Close();
        vm.SelectedPlaylist = null;
        vm.Filters.IsExpanded = false;
    }

    private static SongItemViewModel Row(long id, string name, string artist, string album) =>
        new(new Song { Id = id, Name = name, Artist = artist, Album = album },
            _ => Task.FromResult(true), index: (int)id);

    private static void Drain()
    {
        Dispatcher.UIThread.RunJobs();
        Dispatcher.UIThread.RunJobs();
        Dispatcher.UIThread.RunJobs();
    }

    private static void AssertSequence(IEnumerable<string> actual, params string[] expected)
    {
        var values = actual.ToArray();
        Assert(values.SequenceEqual(expected),
            $"序列不符：实际 [{string.Join(", ", values)}]，期望 [{string.Join(", ", expected)}]");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
