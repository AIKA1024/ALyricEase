using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ALyricEase.Infrastructure;
using ALyricEase.Models;
using ALyricEase.Services;
using ALyricEase.Services.Auth;
using ALyricEase.Services.Crypto;
using ALyricEase.Services.NetEase;
using ALyricEase.Services.QQMusic;
using ALyricEase.ViewModels;
using ALyricEase.Views;
using Microsoft.Extensions.DependencyInjection;

namespace ALyricEase.Headless;

/// <summary>离线双平台主页回归：隔离凭证/缓存，验证来源、动态更新、导航、键盘筛选和响应式渲染。</summary>
internal static class PersonalHomeProbe
{
    public static async Task RunAsync(bool refreshOnly = false)
    {
        var root = Path.Combine(Path.GetTempPath(), "aly-personal-home-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        HeadlessApp.ConfigureServices(services =>
        {
            services.AddSingleton(new CookieStore(Path.Combine(root, "cookie.json")));
            services.AddSingleton(new AppStateStore(Path.Combine(root, "state.json")));
            services.AddSingleton(new MusicCacheService(64, Path.Combine(root, "cache"), new HttpClient(new OfflineHandler())));
            services.AddSingleton(sp =>
            {
                var api = new NetEaseApiClient(sp.GetRequiredService<CryptoService>(), sp.GetRequiredService<CnIpPool>(), sp.GetRequiredService<CookieStore>());
                typeof(NetEaseApiClient).GetField("_http", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(api, new HttpClient(new OfflineHandler()));
                return api;
            });
            services.AddSingleton(sp =>
            {
                var api = new QQMusicApiClient(sp.GetRequiredService<CookieStore>());
                typeof(QQMusicApiClient).GetField("_http", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(api, new HttpClient(new OfflineHandler()));
                return api;
            });
        });
        var home = ServiceLocator.Get<PersonalHomeViewModel>();
        var library = ServiceLocator.Get<PlaylistViewModel>();
        var account = home.Account;
        await home.EnsureLoadedAsync();
        Check(home.IsEmpty && !home.IsRefreshing, "无帐号时显示可操作空态");

        library.IsLoggedIn = library.IsQqLoggedIn = true;
        library.UserName = "晚风与海";
        library.QqUserName = "Aika";
        account.NetEase.Username = library.UserName;
        account.Qq.Username = library.QqUserName;
        account.NetEase.UserIdText = "10001";
        account.Qq.UserIdText = "20002";
        account.NetEase.MembershipName = "黑胶 VIP";
        account.Qq.MembershipName = "豪华绿钻";
        account.NetEase.AccountLevelText = "LV 10";
        account.Qq.AccountLevelText = "LV 12";
        typeof(NetEaseApiClient).GetField("_likedPlaylistId", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(ServiceLocator.Get<NetEaseApiClient>(), 10L);
        library.Playlists.Add(Item(10, "我喜欢的音乐", MusicSource.NetEase, 128));
        library.QqPlaylists.Add(Item(10, "我喜欢", MusicSource.QQ, 86, 201));
        library.Playlists.Add(Item(11, "把日子过成一首歌", MusicSource.NetEase, 42));
        library.Playlists.Add(Item(12, "晚风、耳机和回家的路", MusicSource.NetEase, 36));
        library.QqPlaylists.Add(Item(11, "每个晴天都值得收藏", MusicSource.QQ, 58, 1));
        library.QqPlaylists.Add(Item(12, "写给夜晚的温柔旋律", MusicSource.QQ, 27, 2));
        library.NetEaseCollectedPlaylists.Add(Item(13, "粤语经典老歌【好听到发疯，一次爱够】", MusicSource.NetEase, 80));
        library.QqPlaylists.Add(Item(13, "TV动画《薇薇-萤石眼之歌-》原声带vivy", MusicSource.QQ, 60));
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        Check(home.TastePlaylists.Count == 2 && home.CreatedPlaylists.Count == 4 && home.CollectedPlaylists.Count == 2,
            "同 ID 跨平台歌单均保留，并按喜欢、创建、收藏分组");

        var view = new PersonalHomeView { DataContext = home };
        var window = new Window { Width = 1120, Height = 1040, Content = view };
        window.Bind(Window.BackgroundProperty, new DynamicResourceExtension("AppBackground"));
        window.Show();
        await Task.Delay(150);
        if (refreshOnly)
        {
            try { await PersonalHomeRefreshProbe.RunAsync(window, home, library); }
            finally { window.Close(); }
            return;
        }
        Capture(window, root, "dual-light");
        CheckAccounts(window, stacked: false);
        Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
        await Task.Delay(60);
        Capture(window, root, "dual-dark");
        Application.Current.RequestedThemeVariant = ThemeVariant.Light;
        var cards = window.GetVisualDescendants().OfType<Button>();
        int CoversAtSize(string cardClass, int size) => cards.Where(b => b.Classes.Contains(cardClass))
            .SelectMany(b => b.GetVisualDescendants().OfType<Image>())
            .Count(image => ManagedCoverImage.GetDecodeSize(image) == size);
        Check(CoversAtSize("taste-card", 150) == 2, "喜欢小卡解码 150");
        // —— 创建/收藏区大图/列表切换 ——
        Check(!home.CreatedIsListMode && !home.CollectedIsListMode, "桌面默认大图显示");
        await CheckPlaylistCardLayoutAsync(window);
        home.CollectedIsListMode = true;
        await Task.Delay(40);
        var pageScroller = view.FindControl<ScrollViewer>("PageScroller")!;
        pageScroller.ScrollToEnd();
        await Task.Delay(40);
        Check(window.GetVisualDescendants().OfType<Button>()
                  .Count(button => button.Classes.Contains("home-playlist-row")) == 2,
            "收藏区切列表后按行实化");
        int VisibleRowBadges() => window.GetVisualDescendants()
            .OfType<Button>().Where(button => button.Classes.Contains("home-playlist-row"))
            .SelectMany(button => button.GetVisualDescendants().OfType<Panel>())
            .Count(panel => panel.Classes.Contains("source-badge") && panel.IsVisible);
        Check(VisibleRowBadges() == 2, "全部平台下列表行封面左下角显示音源角标");
        home.SourceIndex = 1;
        await Task.Delay(40);
        Check(VisibleRowBadges() == 0, "筛选单一平台后音源角标隐藏");
        home.SourceIndex = 0;
        home.CollectedIsListMode = false;
        await Task.Delay(40);
        foreach (var width in new[] { 700, 501, 500, 390, 700, 390 })
        {
            window.Width = width;
            window.Height = 920;
            await Task.Delay(60);
            CheckAccounts(window, stacked: true);
            CheckPlaylistDisplayMode(window, narrow: width <= 500, expectedRows: width <= 500 ? 6 : 0);
            if (width > 500) await CheckPlaylistCardLayoutAsync(window);
            Check(!home.CreatedIsListMode && !home.CollectedIsListMode, "窗口缩放不改写两个区域的大图偏好");
            var scroller = view.FindControl<ScrollViewer>("PageScroller")!;
            Check(scroller.Extent.Width <= scroller.Viewport.Width + 1, $"{width}px 无横向溢出");
            if (width == 390)
                Check(cards.Where(b => b.Classes.Contains("home-playlist-row") && b.IsEffectivelyVisible)
                          .All(b => b.GetVisualDescendants().OfType<Image>()
                              .Any(image => ManagedCoverImage.GetDecodeSize(image) == 100)),
                    "窄屏可见列表全部使用小图解码");
            Capture(window, root, "dual-" + width);
        }
        // 两个区域的偏好可以不同，强制列表不覆盖它们。
        home.CreatedIsListMode = true;
        await Task.Delay(40);
        CheckPlaylistDisplayMode(window, narrow: true, expectedRows: 6);
        window.Width = 700;
        await Task.Delay(60);
        CheckPlaylistDisplayMode(window, narrow: false, expectedRows: 4);
        Check(home.CreatedIsListMode && !home.CollectedIsListMode, "回到大屏恢复创建列表、收藏大图的独立偏好");
        home.CreatedIsListMode = false;
        window.Width = 390;
        await Task.Delay(60);
        var originalScroller = view.FindControl<ScrollViewer>("PageScroller")!;
        originalScroller.Offset = new Vector(0, 180);
        await Task.Delay(30);
        window.Content = null;
        home.RestoreScrollPosition();
        view = new PersonalHomeView { DataContext = home };
        window.Content = view;
        await Task.Delay(80);
        CheckPlaylistDisplayMode(window, narrow: true, expectedRows: 6);
        Check(Math.Abs(view.FindControl<ScrollViewer>("PageScroller")!.Offset.Y - 180) < 1,
            "离开后重建视图可恢复滚动位置");
        var filter = window.GetVisualDescendants().OfType<ListBox>().Single();
        var filterScroller = view.FindControl<ScrollViewer>("PageScroller")!;
        foreach (var index in new[] { 1, 2, 0 })
        {
            var item = (ListBoxItem)filter.Items[index]!;
            var point = item.TranslatePoint(new Point(item.Bounds.Width / 2, item.Bounds.Height / 2), window)!.Value;
            Check(point.Y > 0 && point.Y < window.ClientSize.Height, "筛选按钮位于可见区域");
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            await Task.Delay(60);
            Check(home.SourceIndex == index, $"点击平台筛选 {index} 生效");
            Check(Math.Abs(filterScroller.Offset.Y - 180) < 1,
                $"点击平台筛选 {index} 保持滚动位置 (offset={filterScroller.Offset.Y}, max={filterScroller.Extent.Height - filterScroller.Viewport.Height})");
        }
        filter.SelectedIndex = 0;
        ((ListBoxItem)filter.Items[0]!).Focus();
        window.KeyPress(Key.Right, RawInputModifiers.None, default, null);
        window.KeyRelease(Key.Right, RawInputModifiers.None, default, null);
        await Task.Delay(40);
        Check(home.SourceIndex == 1 && home.TastePlaylists.Count == 1
              && home.CreatedPlaylists.All(p => p.Playlist.Source == MusicSource.NetEase), "键盘可切换到网易云筛选并保留正确来源");
        Check(Math.Abs(filterScroller.Offset.Y - 180) < 1, "键盘切换筛选保持滚动位置");
        filter.SelectedIndex = 2;
        await Task.Delay(40);
        Check(home.SourceIndex == 2 && home.CreatedPlaylists.Count == 2 && home.CollectedPlaylists.Count == 1
              && home.CollectedPlaylists[0].Playlist.Source == MusicSource.QQ, "QQ 筛选保留正确来源与分类");
        Check(account.NetEase.IsLoggedIn && account.Qq.IsLoggedIn, "筛选不改变帐号状态");
        filter.SelectedIndex = 0;
        library.Playlists[1] = Item(11, "重命名后的歌单", MusicSource.NetEase, 42);
        library.QqPlaylists.RemoveAt(2);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        await Task.Delay(40);
        Check(home.CreatedPlaylists.Any(p => p.Name == "重命名后的歌单") && home.CreatedPlaylists.Count == 3,
            "歌单重命名与删除实时同步");

        library.QqLibraryError = "QQ 音乐同步失败，请稍后刷新。";
        Check(home.HasError && home.TastePlaylists.Any(p => p.Playlist.Source == MusicSource.NetEase),
            "单个平台失败不隐藏另一平台内容");
        library.QqLibraryError = null;
        var longName = account.NetEase.Username;
        account.NetEase.Username = "这是一个用来验证布局不会溢出的很长很长的音乐帐号昵称";
        window.Width = 320;
        await Task.Delay(50);
        var narrowScroller = view.FindControl<ScrollViewer>("PageScroller")!;
        Check(narrowScroller.Extent.Width <= narrowScroller.Viewport.Width + 1, "320px 长昵称无横向溢出");
        Capture(window, root, "long-name-320");
        account.NetEase.Username = longName;
        library.IsQqLoggedIn = false;
        window.Width = 1000;
        await Task.Delay(50);
        Capture(window, root, "netease-only");
        library.IsQqLoggedIn = true;
        library.LogoutNetEase();
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        await Task.Delay(40);
        Check(home.TastePlaylists.Count == 1 && home.CollectedPlaylists.Count == 1
              && home.CreatedPlaylists.All(p => p.Playlist.Source == MusicSource.QQ), "退出网易云同时清理其创建和收藏歌单");
        window.Width = 1000;
        Capture(window, root, "qq-only");
        library.LogoutQq();
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        await Task.Delay(40);
        Check(home.IsEmpty && !account.HasAnyLogin, "双退出回到登录空态");
        Capture(window, root, "signed-out");

        var main = ServiceLocator.Get<MainViewModel>();
        await main.OpenUserCommand.ExecuteAsync(null);
        Check(main.ActivePage == "PersonalHome" && ReferenceEquals(main.CurrentContent, home), "自己的主页入口导航到跨平台页");
        main.GoAccountCommand.Execute(null);
        main.GoBackCommand.Execute(null);
        Check(main.ActivePage == "PersonalHome", "管理帐号返回跨平台页");
        var loginButtons = window.GetVisualDescendants().OfType<Button>().Where(b => Equals(b.Content, "登录") && b.IsEffectivelyVisible).ToArray();
        Check(loginButtons.Length == 2, "两个未登录帐号均有登录入口");
        loginButtons[1].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Check(main.IsLoginDialogOpen && library.IsQQLoginTab, "QQ 登录按钮定位正确平台");
        main.CloseLoginDialogCommand.Execute(null);
        window.Close();

        var summary = new AccountPlatformViewModel("测试");
        summary.SetLoginState(true);
        var pending = new TaskCompletionSource<MusicAccountSummary>();
        var load = summary.LoadAsync(_ => pending.Task, CancellationToken.None);
        summary.SetLoginState(false);
        summary.SetLoginState(true, "新帐号");
        pending.SetResult(new MusicAccountSummary { Nickname = "旧帐号" });
        await load;
        Check(summary.Username == "新帐号", "迟到的帐号资料不会覆盖退出后重新登录的帐号");
        Console.WriteLine($"[personal-home] PASS; previews: {root}");
    }

    private static void CheckPlaylistDisplayMode(Window window, bool narrow, int expectedRows)
    {
        var buttons = window.GetVisualDescendants().OfType<Button>().Where(button => button.IsEffectivelyVisible).ToArray();
        var rows = buttons.Where(button => button.Classes.Contains("home-playlist-row")).ToArray();
        var rowCount = window.GetVisualDescendants().OfType<ItemsControl>()
            .Where(list => list.Classes.Contains("playlist-rows") && list.IsEffectivelyVisible)
            .Sum(list => list.ItemCount);
        Check(rowCount == expectedRows, $"{window.Width}px 列表包含 {expectedRows} 个条目");
        var cardCount = window.GetVisualDescendants().OfType<ALyricEase.Controls.CardGrid>()
            .Where(grid => grid.IsEffectivelyVisible).Sum(grid => grid.ItemsSource!.Cast<object>().Count());
        Check(cardCount == 6 - expectedRows,
            $"{window.Width}px 大图与列表显示互斥");
        Check(buttons.Count(button => button.Classes.Contains("playlist-mode-switch")) == (narrow ? 0 : 2),
            $"{window.Width}px 切换按钮按屏幕宽度显隐");
        if (narrow)
        {
            Check(rows.All(row => Math.Abs(row.Bounds.Width - rows[0].Bounds.Width) < 1), "窄屏长短标题的条目宽度一致");
            Check(window.GetVisualDescendants().OfType<Border>()
                    .Where(border => border.Classes.Contains("playlist-content"))
                    .All(border => border.Padding == new Thickness(16)), "窄屏使用列表容器样式");
        }
    }

    private static async Task CheckPlaylistCardLayoutAsync(Window window)
    {
        var scroller = window.GetVisualDescendants().OfType<ScrollViewer>().Single(x => x.Name == "PageScroller");
        var offset = scroller.Offset;
        var checkedCards = new HashSet<PlaylistItemViewModel>();
        for (double y = 0;; y += Math.Max(1, scroller.Viewport.Height * 0.8))
        {
            scroller.Offset = new Vector(0, Math.Min(y, scroller.ScrollBarMaximum.Y));
            await Dispatcher.UIThread.InvokeAsync(() => window.UpdateLayout(), DispatcherPriority.Background);
            foreach (var card in window.GetVisualDescendants().OfType<Button>()
                         .Where(b => b.Classes.Contains("playlist-card") && b.IsEffectivelyVisible))
            {
                if (card.DataContext is not PlaylistItemViewModel item || !checkedCards.Add(item)) continue;
                Check(card.GetVisualDescendants().OfType<Image>().Any(i => ManagedCoverImage.GetDecodeSize(i) == 300),
                    "常规卡封面使用 300 像素解码");
                var name = item.Name;
                var art = card.GetVisualDescendants().OfType<Border>().Single(border => border.Classes.Contains("playlist-art"));
                var badge = card.GetVisualDescendants().OfType<Panel>().Single(panel => panel.Classes.Contains("source-badge"));
                var artOrigin = art.TranslatePoint(default, card)!.Value;
                var badgeOrigin = badge.TranslatePoint(default, card)!.Value;
                Check(Math.Abs(art.Bounds.Width - 200) < 1, $"{name}: 封面尺寸正确");
                Check(Math.Abs(card.Bounds.Width - 200) < 1, $"{name}: 长标题不撑宽大图卡片（实际 {card.Bounds.Width}）");
                Check(Math.Abs(badgeOrigin.X - artOrigin.X - 2) < 1
                      && Math.Abs(badgeOrigin.Y + badge.Bounds.Height - (artOrigin.Y + art.Bounds.Height - 2)) < 1,
                    $"{name}: 平台 logo 保持在封面左下角");
            }
            if (y >= scroller.ScrollBarMaximum.Y) break;
        }
        Check(checkedCards.Count == 6, "滚动后六张卡片均可见且布局正确");
        scroller.Offset = offset;
        await Dispatcher.UIThread.InvokeAsync(() => window.UpdateLayout(), DispatcherPriority.Background);
    }

    private static PlaylistItemViewModel Item(long id, string name, MusicSource source, int count, long dirId = 0)
        => new(new Playlist { Id = id, Name = name, Source = source, TrackCount = count, DirId = dirId });

    private static void CheckAccounts(Window window, bool stacked)
    {
        var cards = window.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("identity-card") && b.IsEffectivelyVisible).Take(2).ToArray();
        Check(cards.Length == 2, "两个帐号始终可见");
        var a = cards[0].TranslatePoint(default, window)!.Value;
        var b = cards[1].TranslatePoint(default, window)!.Value;
        Check(stacked ? b.Y > a.Y + cards[0].Bounds.Height : Math.Abs(a.Y - b.Y) < 1,
            stacked ? "窄屏帐号卡片纵向排列" : "宽屏帐号卡片并排排列");
    }

    private static void Capture(Window window, string root, string state)
    {
        using var bitmap = new RenderTargetBitmap(new PixelSize((int)window.ClientSize.Width, (int)window.ClientSize.Height), new Vector(96, 96));
        bitmap.Render(window);
        bitmap.Save(Path.Combine(root, state + ".png"), PngBitmapEncoderOptions.Default);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("[personal-home] " + message);
    }

    private sealed class OfflineHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromException<HttpResponseMessage>(new HttpRequestException("offline probe"));
    }
}
