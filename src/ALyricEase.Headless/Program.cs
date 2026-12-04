using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media.Imaging; // TEMP-DIAG
using Avalonia.Headless;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ALyricEase.Infrastructure;
using ALyricEase.ViewModels;
using ALyricEase.Views;

namespace ALyricEase.Headless;

/// <summary>响应式布局无头复现:不同窗口宽度下检查 PlayerBarView 的类应用与按钮可见性。</summary>
public static class Program
{
    private static Window? _window;

    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--desktop-lyrics")
        {
            AppBuilder.Configure<HeadlessApp>().UseSkia()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
            DesktopLyricProbe.Run();
            return;
        }
        if (args.Length > 0 && args[0] == "--longpress-click")
        {
            AppBuilder.Configure<HeadlessApp>().UseSkia()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .SetupWithoutStarting();
            Dispatcher.UIThread.Post(async () =>
            {
                try { await LongPressClickProbe.RunAsync(); }
                catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            Dispatcher.UIThread.MainLoop(CancellationToken.None);
            return;
        }
        if (args.Length > 0 && args[0] == "--logging")
        {
            LoggingProbe.Run();
            return;
        }
        if (args.Length > 0 && args[0] == "--song-download")
        {
            SongDownloadProbe.RunAsync().GetAwaiter().GetResult();
            return;
        }
        if (args.Length > 0 && args[0] is "--qq-user-failure" or "--login-close" or "--personal-home" or "--home-refresh" or "--playback-list-refresh" or "--login-idle-close" or "--page-refresh" or "--recommend-ops" or "--browse-ops")
        {
            AppBuilder.Configure<HeadlessApp>().UseSkia()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .SetupWithoutStarting();
            Dispatcher.UIThread.Post(async () =>
            {
                try
                {
                    if (args[0] == "--page-refresh") await PageRefreshProbe.RunAsync();
                    else if (args[0] == "--login-idle-close") await LoginIdleCloseProbe.RunAsync();
                    else if (args[0] == "--playback-list-refresh") await PlaybackListRefreshProbe.RunAsync();
                    else if (args[0] == "--home-refresh") await PersonalHomeProbe.RunAsync(refreshOnly: true);
                    else if (args[0] == "--personal-home") await PersonalHomeProbe.RunAsync();
                    else if (args[0] == "--recommend-ops") await RecommendCardOpsProbe.RunAsync();
                    else if (args[0] == "--browse-ops") await BrowseCardOpsProbe.RunAsync();
                    else if (args[0] == "--login-close") await LoginCloseProbe.RunAsync();
                    else await QqUserFailureProbe.RunAsync();
                }
                catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            Dispatcher.UIThread.MainLoop(CancellationToken.None);
            return;
        }

        if (args.Length > 0 && args[0] == "--user-relations")
        {
            AppBuilder.Configure<HeadlessApp>().UseSkia()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .SetupWithoutStarting();
            Dispatcher.UIThread.Post(async () =>
            {
                try { await UserRelationsProbe.RunAsync(); }
                catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            Dispatcher.UIThread.MainLoop(CancellationToken.None);
            return;
        }

        if (args.Length > 0 && args[0] == "--user-relations-live")
        {
            var uid = args.Length > 1 && long.TryParse(args[1], out var parsed) ? parsed : 368236520L;
            try { UserRelationsProbe.RunLiveAsync(uid).GetAwaiter().GetResult(); }
            catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
            return;
        }

        if (args.Length > 0 && args[0] == "--qq-login-response")
        {
            Environment.ExitCode = QqLoginResponseProbe.RunAsync().GetAwaiter().GetResult();
            return;
        }

        if (args.Length > 0 && args[0] == "--qq-native-credential")
        {
            Environment.ExitCode = QqNativeCredentialProbe.RunAsync().GetAwaiter().GetResult();
            return;
        }

        if (args.Length > 0 && args[0] == "--qq-native-refresh")
        {
            Environment.ExitCode = QqNativeRefreshProbe.RunAsync().GetAwaiter().GetResult();
            return;
        }

        if (args.Length > 0 && args[0] is "--submenu-animation" or "--submenu-animation-desktop"
            or "--submenu-hover" or "--submenu-hover-desktop")
        {
            var desktop = args[0].EndsWith("-desktop");
            var hover = args[0].StartsWith("--submenu-hover");
            var builder = AppBuilder.Configure<HeadlessApp>();
            if (desktop) builder.UsePlatformDetect();
            else builder.UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
            HeadlessApp.ConfigureServices();
            var exitCode = 0;
            Dispatcher.UIThread.Post(async () =>
            {
                try { await SubMenuAnimationProbe.RunAsync(desktop, hover); }
                catch (Exception ex) { Console.Error.WriteLine(ex); exitCode = 1; }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            builder.StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
            Environment.ExitCode = exitCode;
            return;
        }

        if (args.Length > 0 && args[0] == "--menuwidth-desktop")
        {
            var menuWidthBuilder = AppBuilder.Configure<HeadlessApp>().UsePlatformDetect();
            HeadlessApp.ConfigureServices();
            var menuWidthExitCode = 0;
            Dispatcher.UIThread.Post(() =>
            {
                try { MenuWidthProbe.RunDesktop(); }
                catch (Exception ex) { Console.Error.WriteLine(ex); menuWidthExitCode = 1; }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            menuWidthBuilder.StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
            Environment.ExitCode = menuWidthExitCode;
            return;
        }

        if (args.Length > 0 && args[0] == "--tray-restore")
        {
            Environment.ExitCode = TrayRestoreProbe.Run(args.Length > 1 ? args[1]
                : System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ale_tray_restore_probe.log"));
            return;
        }

        if (args.Length > 0 && args[0] == "--page-transition")
        {
            var transitionBuilder = AppBuilder.Configure<PageTransitionProbe.ProbeApp>()
                .UseSkia()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
            var transitionExitCode = 0;
            Dispatcher.UIThread.Post(async () =>
            {
                try { await PageTransitionProbe.RunAsync(); }
                catch (Exception ex) { Console.Error.WriteLine($"[page-transition] {ex}"); transitionExitCode = 1; }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            transitionBuilder.StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
            Environment.ExitCode = transitionExitCode;
            return;
        }

        // 按下/hover 画刷过渡时间线(--pressedtimeline):逐帧记录 overlay Border 的 Background 值序列。
        if (args.Length > 0 && args[0] == "--pressedtimeline")
        {
            var pressedBuilder = AppBuilder.Configure<HeadlessApp>()
                .UseSkia()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
            HeadlessApp.ConfigureServices();
            Dispatcher.UIThread.Post(async () =>
            {
                try { await PressedBrushTimelineProbe.RunAsync(); }
                catch (Exception ex) { Console.Error.WriteLine($"[pressedtimeline] 异常: {ex}"); Environment.ExitCode = 1; }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            pressedBuilder.StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
            return;
        }

        // 滑杆对齐行为探针(--slideralign):验证设置页不同时长、字号和宽度下的实际排布。
        if (args.Length > 0 && args[0] == "--slideralign")
        {
            var alignBuilder = AppBuilder.Configure<HeadlessApp>()
                .UseSkia()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
            HeadlessApp.ConfigureServices();
            Dispatcher.UIThread.Post(() =>
            {
                try { SliderAlignProbe.Run(); }
                catch (Exception ex) { Console.Error.WriteLine($"[slideralign] 异常: {ex}"); Environment.ExitCode = 1; }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            alignBuilder.StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
            return;
        }

        // 音量滑杆刻度命中探针(--sliderhit):刻度区域是否参与命中/按下是否改值。
        if (args.Length > 0 && args[0] == "--sliderhit")
        {
            var hitBuilder = AppBuilder.Configure<HeadlessApp>()
                .UseSkia()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
            HeadlessApp.ConfigureServices();
            Dispatcher.UIThread.Post(() =>
            {
                try { SliderHitProbe.Run(); }
                catch (Exception ex) { Console.Error.WriteLine($"[sliderhit] 异常: {ex}"); Environment.ExitCode = 1; }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            hitBuilder.StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
            return;
        }

        // 封面取色回归(--palette):直接像素采样路径 + 缺失槽位同色相变体规则。
        if (args.Length > 0 && args[0] == "--palette")
        {            var paletteBuilder = AppBuilder.Configure<HeadlessApp>()
                .UseSkia()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
            HeadlessApp.ConfigureServices();
            Dispatcher.UIThread.Post(() =>
            {
                try { PaletteProbe.Run(); }
                catch (Exception ex) { Console.Error.WriteLine($"[palette] 异常: {ex}"); Environment.ExitCode = 1; }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            paletteBuilder.StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
            return;
        }

        // TEMP-DIAG:真窗口+真合成器变体(--lyricswitch-real):GDI 抓屏对比
        if (args.Length > 0 && args[0] == "--lyricswitch-real")
        {
            var realBuilder = AppBuilder.Configure<HeadlessApp>()
                .UsePlatformDetect();
            HeadlessApp.ConfigureServices();
            Dispatcher.UIThread.Post(async () =>
            {
                try { await LyricSwitchProbe.RunRealAsync(); }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            realBuilder.StartWithClassicDesktopLifetime(Array.Empty<string>(), ShutdownMode.OnExplicitShutdown);
            return;
        }

        // 网易云 -462 验证页真窗口 DOM 自查(--necaptcha):确认伪装 UA 后到底渲染滑块还是提示装 App
        if (args.Length > 0 && args[0] == "--necaptcha")
        {
            var captchaBuilder = AppBuilder.Configure<HeadlessApp>()
                .UsePlatformDetect();
            HeadlessApp.ConfigureServices();
            var captchaExitCode = 1;
            Dispatcher.UIThread.Post(async () =>
            {
                try { captchaExitCode = await NetEaseCaptchaProbe.RunAsync(); }
                catch (Exception ex) { Console.Error.WriteLine($"[necap] 异常: {ex}"); }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            captchaBuilder.StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
            Environment.ExitCode = captchaExitCode;
            return;
        }

        // 真窗口+真合成器版内存回归(--memloop-real):无头没有 GPU 纹理,封面内存必须真机验证
        if (args.Length > 0 && args[0] == "--memloop-real")
        {
            var realBuilder = AppBuilder.Configure<HeadlessApp>()
                .UsePlatformDetect();
            HeadlessApp.ConfigureServices();
            var exitCode = 1;
            Dispatcher.UIThread.Post(async () =>
            {
                try { exitCode = await PageLoopMemoryProbe.RunRealAsync(); }
                catch (Exception ex) { Console.Error.WriteLine($"[memloop] 异常: {ex}"); }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            realBuilder.StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
            Environment.ExitCode = exitCode;
            return;
        }

        // 真实 shell 播放期 CPU 对照(--shell-cpu-real):真 AppShell + 真播放链路,
        // 量"页面 × 窗口可见性 × 循环开关"下的进度动画循环净代价
        if (args.Length > 0 && args[0] == "--shell-cpu-real")
        {
            var shellBuilder = AppBuilder.Configure<HeadlessApp>()
                .UsePlatformDetect();
            HeadlessApp.ConfigureServices();
            var shellExitCode = 1;
            Dispatcher.UIThread.Post(async () =>
            {
                try { shellExitCode = await ShellPlaybackCpuProbe.RunRealAsync(); }
                catch (Exception ex) { Console.Error.WriteLine($"[shell-cpu] 异常: {ex}"); }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            shellBuilder.StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
            Environment.ExitCode = shellExitCode;
            return;
        }

        // 真窗口可见性对照(--progress-visibility):最小化/隐藏时进度动画循环是否仍在跑
        if (args.Length > 0 && args[0] == "--progress-visibility")
        {
            var visBuilder = AppBuilder.Configure<HeadlessApp>()
                .UsePlatformDetect();
            HeadlessApp.ConfigureServices();
            var visExitCode = 1;
            Dispatcher.UIThread.Post(async () =>
            {
                try { visExitCode = await ProgressVisibilityProbe.RunRealAsync(); }
                catch (Exception ex) { Console.Error.WriteLine($"[progress-visibility] 异常: {ex}"); }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            visBuilder.StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
            Environment.ExitCode = visExitCode;
            return;
        }

        // 播放详情页背景动画可见性回归(--album-motion-visibility):
        // 最小化/隐藏时必须停止 RAF 与音频分析，恢复后必须从暂停位置继续。
        if (args.Length > 0 && args[0] == "--album-motion-visibility")
        {
            var albumMotionBuilder = AppBuilder.Configure<HeadlessApp>()
                .UsePlatformDetect();
            HeadlessApp.ConfigureServices();
            var albumMotionExitCode = 1;
            Dispatcher.UIThread.Post(async () =>
            {
                try { albumMotionExitCode = await AlbumMotionVisibilityProbe.RunRealAsync(); }
                catch (Exception ex) { Console.Error.WriteLine($"[album-motion-visibility] 异常: {ex}"); }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            albumMotionBuilder.StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
            Environment.ExitCode = albumMotionExitCode;
            return;
        }

        // 真窗口进度动画 CPU 对照(--progress-cpu-real):循环开/关单变量对照 + 窗口不可见时是否仍出帧
        if (args.Length > 0 && args[0] == "--progress-cpu-real")
        {
            var cpuBuilder = AppBuilder.Configure<HeadlessApp>()
                .UsePlatformDetect();
            HeadlessApp.ConfigureServices();
            var cpuExitCode = 1;
            Dispatcher.UIThread.Post(async () =>
            {
                try { cpuExitCode = await ProgressFrameCpuProbe.RunRealAsync(); }
                catch (Exception ex) { Console.Error.WriteLine($"[progress-cpu] 异常: {ex}"); }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            cpuBuilder.StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
            Environment.ExitCode = cpuExitCode;
            return;
        }

        // 转圈是否真的在转(--spinner-motion-real):合成动画的结果不写回 UI 属性、截图也拍不到,
        // 只能用真窗口 + 外部抓屏数像素变化;顺带验"停下后逐像素相同"。
        if (args.Length > 0 && args[0] == "--spinner-motion-real")
        {
            var spinBuilder = AppBuilder.Configure<HeadlessApp>().UsePlatformDetect();
            HeadlessApp.ConfigureServices();
            var spinExitCode = 1;
            Dispatcher.UIThread.Post(async () =>
            {
                try { spinExitCode = await SpinnerMotionProbe.RunAsync(); }
                catch (Exception ex) { Console.Error.WriteLine($"[spinner-motion] 异常: {ex}"); }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            spinBuilder.StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
            Environment.ExitCode = spinExitCode;
            return;
        }

        // 浏览页「关注新歌」渲染(--browse-followed):真数据截图 + 徽章/溢出断言。
        if (args.Length > 0 && args[0] == "--browse-followed")
        {
            var followedUiBuilder = AppBuilder.Configure<HeadlessApp>().UsePlatformDetect();
            HeadlessApp.ConfigureServices();
            var followedUiExit = 1;
            Dispatcher.UIThread.Post(async () =>
            {
                try { followedUiExit = await BrowseFollowedProbe.RunAsync(); }
                catch (Exception ex) { Console.Error.WriteLine($"[browse-followed] 异常: {ex}"); }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            followedUiBuilder.StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
            Environment.ExitCode = followedUiExit;
            return;
        }

        // 关注歌手新歌(--followed-new-songs):联网只读,验两源关注列表 + 按时间取最新 + 3 个月窗口。
        if (args.Length > 0 && args[0] == "--followed-new-songs")
        {
            var feedBuilder = AppBuilder.Configure<HeadlessApp>().UsePlatformDetect();
            HeadlessApp.ConfigureServices();
            var feedExitCode = 1;
            Dispatcher.UIThread.Post(async () =>
            {
                try { feedExitCode = await FollowedNewSongProbe.RunAsync(); }
                catch (Exception ex) { Console.Error.WriteLine($"[followed-new] 异常: {ex}"); }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            feedBuilder.StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
            Environment.ExitCode = feedExitCode;
            return;
        }

        // 专辑卡悬停操作(--album-card):▶/••• 是否存在、曲目能否拉、菜单结构。
        if (args.Length > 0 && args[0] == "--album-card")
        {
            var albumCardBuilder = AppBuilder.Configure<HeadlessApp>().UsePlatformDetect();
            HeadlessApp.ConfigureServices();
            var albumCardExit = 1;
            Dispatcher.UIThread.Post(async () =>
            {
                try { albumCardExit = await AlbumCardProbe.RunAsync(); }
                catch (Exception ex) { Console.Error.WriteLine($"[album-card] 异常: {ex}"); }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            albumCardBuilder.StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
            Environment.ExitCode = albumCardExit;
            return;
        }

        // 搜索页"滚到底自动续页"端到端(--search-paging-ui):真实 SearchView + 真实滚动。
        if (args.Length > 0 && args[0] == "--search-paging-ui")
        {
            var pagingUiBuilder = AppBuilder.Configure<HeadlessApp>().UsePlatformDetect();
            HeadlessApp.ConfigureServices();
            var pagingUiExit = 1;
            Dispatcher.UIThread.Post(async () =>
            {
                try { pagingUiExit = await SearchPagingUiProbe.RunAsync(); }
                catch (Exception ex) { Console.Error.WriteLine($"[search-paging-ui] 异常: {ex}"); }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            pagingUiBuilder.StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
            Environment.ExitCode = pagingUiExit;
            return;
        }

        // 搜索页分页(--search-paging [关键词]):两源单类型第二页是否真的换了一批。
        if (args.Length > 0 && args[0] == "--search-paging")
        {
            var pagingBuilder = AppBuilder.Configure<HeadlessApp>().UsePlatformDetect();
            HeadlessApp.ConfigureServices();
            var pagingExit = 1;
            Dispatcher.UIThread.Post(async () =>
            {
                try
                {
                    pagingExit = await SearchPagingProbe.RunAsync(
                        args.Length > 1 ? args[1] : "周杰伦");
                }
                catch (Exception ex) { Console.Error.WriteLine($"[search-paging] 异常: {ex}"); }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            pagingBuilder.StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
            Environment.ExitCode = pagingExit;
            return;
        }

        // 私人FM 双源逐首交替(--fm-mix):真实登录态下起播,看相邻两首是否换源。
        if (args.Length > 0 && args[0] == "--fm-mix")
        {
            var fmMixBuilder = AppBuilder.Configure<HeadlessApp>().UsePlatformDetect();
            HeadlessApp.ConfigureServices();
            var fmMixExit = 1;
            Dispatcher.UIThread.Post(async () =>
            {
                try { fmMixExit = await FmMixProbe.RunAsync(); }
                catch (Exception ex) { Console.Error.WriteLine($"[fm-mix] 异常: {ex}"); }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            fmMixBuilder.StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
            Environment.ExitCode = fmMixExit;
            return;
        }

        // QQ 私人FM 对标物(--qq-fm):五条候选通道哪条能回成批曲目、连打两次是否换歌。
        if (args.Length > 0 && args[0] == "--qq-fm")
        {
            var fmBuilder = AppBuilder.Configure<HeadlessApp>().UsePlatformDetect();
            HeadlessApp.ConfigureServices();
            var fmExit = 1;
            Dispatcher.UIThread.Post(async () =>
            {
                try { fmExit = await QqPersonalFmProbe.RunAsync(); }
                catch (Exception ex) { Console.Error.WriteLine($"[qq-fm] 异常: {ex}"); }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            fmBuilder.StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
            Environment.ExitCode = fmExit;
            return;
        }

        // QQ 歌手专辑 order 语义(--qq-albums [关键词]):最新专辑为什么不在第一屏。
        if (args.Length > 0 && args[0] == "--qq-albums")
        {
            var qqAlbumBuilder = AppBuilder.Configure<HeadlessApp>().UsePlatformDetect();
            HeadlessApp.ConfigureServices();
            var qqAlbumExit = 1;
            Dispatcher.UIThread.Post(async () =>
            {
                try
                {
                    qqAlbumExit = await QqArtistAlbumProbe.RunAsync(
                        args.Length > 1 ? args[1] : "鸣潮先约电台");
                }
                catch (Exception ex) { Console.Error.WriteLine($"[qq-albums] 异常: {ex}"); }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            qqAlbumBuilder.StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
            Environment.ExitCode = qqAlbumExit;
            return;
        }

        // QQ 歌单页分页回归:首屏先出、余下几页补齐、滚动续页不重复(用户报"滑到底不加载剩下的歌")
        if (args.Length > 1 && args[0] == "--qq-pl-paging" && long.TryParse(args[1], out var pagingTid))
        {
            var pagingBuilder = AppBuilder.Configure<HeadlessApp>().UsePlatformDetect();
            HeadlessApp.ConfigureServices();
            var pagingExitCode = 1;
            Dispatcher.UIThread.Post(async () =>
            {
                try { pagingExitCode = await QqPlaylistPagingProbe.RunAsync(pagingTid); }
                catch (Exception ex) { Console.Error.WriteLine($"[qq-pl] 异常: {ex}"); }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            pagingBuilder.StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
            Environment.ExitCode = pagingExitCode;
            return;
        }

        // QQ 关注歌手新歌(--qq-singer-songs):关注列表 MID 能否直接查歌 + order 哪个是时间序。
        if (args.Length > 0 && args[0] == "--qq-singer-songs")
        {
            var qqBuilder = AppBuilder.Configure<HeadlessApp>().UsePlatformDetect();
            HeadlessApp.ConfigureServices();
            var qqExitCode = 1;
            Dispatcher.UIThread.Post(async () =>
            {
                try { qqExitCode = await QqSingerSongProbe.RunAsync(); }
                catch (Exception ex) { Console.Error.WriteLine($"[qq-singer] 异常: {ex}"); }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            qqBuilder.StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
            Environment.ExitCode = qqExitCode;
            return;
        }

        // 淡入时序(--fade-timing-real):验证"变可见那一帧"有没有先闪一帧全亮再淡入。
        // 结构照抄用户页(Panel > ScrollViewer > 内容根),只看屏幕像素的亮度序列。
        if (args.Length > 0 && args[0] == "--fade-timing-real")
        {
            var fadeBuilder = AppBuilder.Configure<HeadlessApp>().UsePlatformDetect();
            HeadlessApp.ConfigureServices();
            var fadeExitCode = 1;
            Dispatcher.UIThread.Post(async () =>
            {
                try { fadeExitCode = await FadeTimingProbe.RunAsync(); }
                catch (Exception ex) { Console.Error.WriteLine($"[fade-timing] 异常: {ex}"); }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            fadeBuilder.StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
            Environment.ExitCode = fadeExitCode;
            return;
        }

        // 真窗口进度条帧节奏对照(--progress-cadence-real):同窗口同播放状态下,只改
        // "Win32 消息队列里放什么"(空 / 非输入消息 / 持续鼠标移动),量 RAF 交付间隔的分布。
        // 用来定性"进度条卡顿感 vs 鼠标是否在动"这条用户反馈。
        // 诊断旋钮:ALY_DISPATCH_STARVE=<秒> 改 DispatcherOptions.InputStarvationTimeout
        // (给个很大的值等于关掉"渲染降级到 Input 优先级"那条路径)。
        if (args.Length > 0 && args[0] == "--progress-cadence-real")
        {
            var cadBuilder = AppBuilder.Configure<HeadlessApp>()
                .UsePlatformDetect();
            if (double.TryParse(Environment.GetEnvironmentVariable("ALY_DISPATCH_STARVE"), out var starveSeconds)
                && starveSeconds > 0)
                cadBuilder = cadBuilder.With(new DispatcherOptions
                {
                    InputStarvationTimeout = TimeSpan.FromSeconds(starveSeconds),
                });
            HeadlessApp.ConfigureServices();
            var cadExitCode = 1;
            Dispatcher.UIThread.Post(async () =>
            {
                try { cadExitCode = await ProgressCadenceProbe.RunRealAsync(); }
                catch (Exception ex) { Console.Error.WriteLine($"[cadence] 异常: {ex}"); }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            cadBuilder.StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
            Environment.ExitCode = cadExitCode;
            return;
        }

        // 真窗口歌单页后台 CPU 归因(--pl-cpu-real):空页基线 vs 歌单页顶部/底部 vs 离屏
        if (args.Length > 0 && args[0] == "--pl-cpu-real")
        {
            var plBuilder = AppBuilder.Configure<HeadlessApp>()
                .UsePlatformDetect();
            HeadlessApp.ConfigureServices();
            var plExitCode = 1;
            Dispatcher.UIThread.Post(async () =>
            {
                try { plExitCode = await PlaylistPageCpuProbe.RunRealAsync(); }
                catch (Exception ex) { Console.Error.WriteLine($"[pl-cpu] 异常: {ex}"); }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            plBuilder.StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
            Environment.ExitCode = plExitCode;
            return;
        }

        // 静止底座 CPU(--idle-cpu-real):真窗口(TestMainWindow=真 MainWindow 结构)+ 真外壳,
        // 无播放、不做任何操作时到底有没有占用。--pl-cpu-real 用裸 Window 量不到外壳(透明窗/
        // 亚克力/常驻 NowPlaying 覆盖层)的常驻成本,这一条专门补上那个缺口。
        // ⚠ 窗口会置顶约一分钟(GPU 计数只在真的提交到屏幕时才有值)。
        if (args.Length > 0 && args[0] == "--idle-cpu-real")
        {
            var idleBuilder = AppBuilder.Configure<HeadlessApp>()
                .UsePlatformDetect();
            HeadlessApp.ConfigureServices();
            var idleExitCode = 1;
            Dispatcher.UIThread.Post(async () =>
            {
                try { idleExitCode = await ShellIdleCpuProbe.RunRealAsync(); }
                catch (Exception ex) { Console.Error.WriteLine($"[idle-cpu] 异常: {ex}"); }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            idleBuilder.StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
            Environment.ExitCode = idleExitCode;
            return;
        }

        // QQ 歌单生产路径打开(--qqopen [tid] [dirId] [名]):真 DI + 生产的 OpenQqPlaylistCommand,
        // 复现"个别歌单加载不出来"(默认开听歌吧 tid=2660913991 dirId=5 + BGM 对照)
        if (args.Length > 0 && args[0] == "--qqopen")
        {
            // 与 --pl-cover-flash 同款:UsePlatformDetect(UseHeadless 会在 Setup 前踩静态标志报
            // "Setup was already called",实测 2026-10-03);exitCode 经局部变量带出(lambda 内直赋不稳定)
            var openBuilder = AppBuilder.Configure<HeadlessApp>()
                .UsePlatformDetect();
            HeadlessApp.ConfigureServices();
            var openExitCode = 1;
            long tid = args.Length > 1 && long.TryParse(args[1], out var ot) ? ot : 2660913991;
            long dirId = args.Length > 2 && long.TryParse(args[2], out var od) ? od : 5;
            string name = args.Length > 3 ? args[3] : "听歌吧";
            Dispatcher.UIThread.Post(async () =>
            {
                try { openExitCode = await QqOpenProbe.RunAsync(tid, dirId, name); }
                catch (Exception ex) { Console.Error.WriteLine($"[qqopen] 异常: {ex}"); }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            openBuilder.StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
            Environment.ExitCode = openExitCode;
            return;
        }

        // MenuFlyout 打开动画逐帧观察(--menu-frames):后台线程抓屏,不打扰动画帧。
        if (args.Length > 0 && args[0] == "--menu-frames")
        {
            var menuBuilder = AppBuilder.Configure<HeadlessApp>()
                .UsePlatformDetect();
            HeadlessApp.ConfigureServices();
            var menuExitCode = 1;
            Dispatcher.UIThread.Post(async () =>
            {
                try { menuExitCode = await MenuFramesProbe.RunAsync(); }
                catch (Exception ex) { Console.Error.WriteLine($"[menu-frames] 异常: {ex}"); }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            menuBuilder.StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
            Environment.ExitCode = menuExitCode;
            return;
        }

        // WinUI 风格 ComboBox 弹出层(--combobox):真窗口 + 抓屏,量边距/选中项对齐/展开动画时序。
        if (args.Length > 0 && args[0] == "--combobox")
        {
            var comboBuilder = AppBuilder.Configure<HeadlessApp>()
                .UsePlatformDetect();
            HeadlessApp.ConfigureServices();
            var comboExitCode = 1;
            Dispatcher.UIThread.Post(async () =>
            {
                try { comboExitCode = await ComboBoxProbe.RunAsync(); }
                catch (Exception ex) { Console.Error.WriteLine($"[combobox] 异常: {ex}"); }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            comboBuilder.StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
            Environment.ExitCode = comboExitCode;
            return;
        }

        // 打开别的歌单时曲目封面"又加载一遍"(--pl-cover-flash):真窗口 + 真歌单页 + 真实封面,
        // 同进程对照"清空重建 vs 逐位替换"两档下"本该显示封面却没显示"的可见行数逐帧曲线。
        if (args.Length > 0 && args[0] == "--pl-cover-flash")
        {
            var flashBuilder = AppBuilder.Configure<HeadlessApp>()
                .UsePlatformDetect();
            HeadlessApp.ConfigureServices();
            var flashExitCode = 1;
            Dispatcher.UIThread.Post(async () =>
            {
                try { flashExitCode = await PlaylistCoverFlashProbe.RunRealAsync(); }
                catch (Exception ex) { Console.Error.WriteLine($"[flash] 异常: {ex}"); }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            flashBuilder.StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
            Environment.ExitCode = flashExitCode;
            return;
        }

        // 个人主页滚动的 GPU 归因(--home-scroll-gpu):真窗口 + 真主页 + 程序化滚动,
        // 同轮四档消融(静止 / 滚动 / 滚动·无封面 / 静止·无封面),拆开"滚动出帧本身"与
        // "这页的卡片封面位图"各值多少显卡;收尾再单量一次滚动帧率(RAF 计数放最后,不污染 GPU 采样)。
        // ⚠ 窗口会置顶约一分钟(GPU 计数只在真的提交到屏幕时才有值)。
        if (args.Length > 0 && args[0] == "--home-scroll-gpu")
        {
            var homeBuilder = AppBuilder.Configure<HeadlessApp>()
                .UsePlatformDetect();
            HeadlessApp.ConfigureServices();
            var homeExitCode = 1;
            Dispatcher.UIThread.Post(async () =>
            {
                try { homeExitCode = await HomeScrollGpuProbe.RunRealAsync(); }
                catch (Exception ex) { Console.Error.WriteLine($"[home-scroll] 异常: {ex}"); }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            homeBuilder.StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
            Environment.ExitCode = homeExitCode;
            return;
        }

        // 真窗口播放详情页 GPU 归因(--np-gpu-real):同轮消融矩阵,逐项摘掉
        // 封面色团层 / 被盖住的底层页 / 进度自续订循环 / 歌词逐行模糊,量各自吃多少显卡。
        // ⚠ 窗口会置顶约一分半(GPU 计数只在真的提交到屏幕时才有值)。
        if (args.Length > 0 && args[0] == "--np-gpu-real")
        {
            var gpuBuilder = AppBuilder.Configure<HeadlessApp>()
                .UsePlatformDetect()
                .WithCompositionSwapChainOverride();
            HeadlessApp.ConfigureServices();
            var gpuExitCode = 1;
            Dispatcher.UIThread.Post(async () =>
            {
                try { gpuExitCode = await NowPlayingGpuProbe.RunRealAsync(); }
                catch (Exception ex) { Console.Error.WriteLine($"[np-gpu] 异常: {ex}"); }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            gpuBuilder.StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
            Environment.ExitCode = gpuExitCode;
            return;
        }

        // 真窗口歌单页返回延迟(--pl-return-real):量 UI 冻结峰值与恢复各阶段耗时
        if (args.Length > 0 && args[0] == "--pl-return-real")
        {
            var realBuilder = AppBuilder.Configure<HeadlessApp>()
                .UsePlatformDetect();
            HeadlessApp.ConfigureServices();
            var exitCode = 1;
            Dispatcher.UIThread.Post(async () =>
            {
                try { exitCode = await PlaylistReturnLatencyProbe.RunRealAsync(); }
                catch (Exception ex) { Console.Error.WriteLine($"[pl-latency] 异常: {ex}"); }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            realBuilder.StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
            Environment.ExitCode = exitCode;
            return;
        }

        AppBuilder.Configure<HeadlessApp>()
            .UseSkia()
            // 关闭 headless 假绘制:走 Skia 真渲染,RenderTargetBitmap 截图才有像素(默认 true 时 Save 出 0 字节 PNG)
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .SetupWithoutStarting();

        HeadlessApp.ConfigureServices();

        if (args.Length > 0 && args[0] == "--collected-playlists")
        {
            Environment.ExitCode = CollectedPlaylistsProbe.Run();
            return;
        }

        if (args.Length > 0 && args[0] == "--hotkeys")
        {
            Environment.ExitCode = HotkeyProbe.Run();
            return;
        }

        if (args.Length > 0 && args[0] == "--hero-ring")
        {
            // 要往窗口里注入鼠标(验悬停暂停),必须走标准 headless 平台:自建 UsePlatformDetect 的
            // 那条路没有 compositor,MouseMove 直接抛 "Compositor is not initialized"。
            Dispatcher.UIThread.Post(async () =>
            {
                try { Environment.ExitCode = await HeroRingProbe.RunAsync(); }
                catch (Exception ex) { Console.Error.WriteLine($"[hero-ring] 异常: {ex}"); }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            Dispatcher.UIThread.MainLoop(CancellationToken.None);
            return;
        }

        if (args.Length > 0 && args[0] == "--browse")
        {
            // 真实接口 + 截图 + 断点交互:走 dispatcher 主循环,await 才有续体可以跑
            Dispatcher.UIThread.Post(async () =>
            {
                try { Environment.ExitCode = await BrowseProbe.RunAsync(); }
                catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            Dispatcher.UIThread.MainLoop(CancellationToken.None);
            return;
        }

        if (args.Length > 0 && args[0] == "--personal-fm")
        {
            Environment.ExitCode = PersonalFmProbe.Run();
            return;
        }

        if (args.Length > 0 && args[0] == "--cover-fallback")
        {
            Environment.ExitCode = CoverFallbackProbe.Run();
            return;
        }

        if (args.Length > 0 && args[0] == "--desktop-lifecycle")
        {
            Environment.ExitCode = DesktopLifecycleProbe.Run();
            return;
        }

        // 默认封面资源可加载性:avares:// 经 AssetLoader 直读(ManagedCoverImage 本地分支同机制)。
        if (args.Length > 0 && args[0] == "--default-cover")
        {
            using var stream = Avalonia.Platform.AssetLoader.Open(
                new Uri("avares://ALyricEase/Assets/Placeholders/AlbumCoverPlaceholder.png"));
            var bmp = new Avalonia.Media.Imaging.Bitmap(stream);
            Console.WriteLine($"[default-cover] {bmp.PixelSize.Width}x{bmp.PixelSize.Height}");
            Environment.ExitCode = bmp.PixelSize.Width > 0 ? 0 : 1;
            return;
        }

        // 单例歌单页重数据回归：离页归零，返回从一次性内存快照恢复内容/筛选/滚动状态。
        if (args.Length > 0 && args[0] == "--playlist-lifetime")
        {
            Environment.ExitCode = PlaylistPageLifetimeProbe.Run();
            return;
        }

        // 歌手/专辑及“查看全部”页面：离页释放，返回从一次性内存快照恢复。
        if (args.Length > 0 && args[0] == "--detail-lifetime")
        {
            Environment.ExitCode = DetailPageLifetimeProbe.Run();
            return;
        }

        // 个性推荐 ↔ 歌手页 往返循环：每轮往返后上一轮视图必须被回收，托管堆不得逐轮上涨。
        if (args.Length > 0 && args[0] == "--memloop")
        {
            Environment.ExitCode = PageLoopMemoryProbe.Run();
            return;
        }

        // 歌曲/专辑网格批量追加回归：同一 UI 周期只允许一次全量分块。
        if (args.Length > 0 && args[0] == "--grid-batching")
        {
            Environment.ExitCode = GridBatchingProbe.Run();
            return;
        }

        // 侧栏收起态(图标栏)内容回归:只留 7 个静态入口,不许出现"看不见却能点"的歌单空行。
        if (args.Length > 0 && args[0] == "--compact-nav")
        {
            Environment.ExitCode = CompactNavigationProbe.Run();
            return;
        }

        // 图片租约/LRU/取消与 SearchView 事件退订回归。
        if (args.Length > 0 && args[0] == "--image-lifetime")
        {
            Environment.ExitCode = ImageLifetimeProbe.Run();
            return;
        }

        // 歌词点击回归：鼠标按下不得先触发 ListBox 选中滚动，单次点击必须直接请求跳转。
        if (args.Length > 0 && args[0] == "--lyric-click")
        {
            Environment.ExitCode = LyricClickProbe.Run();
            return;
        }

        // 歌词手动滚动暂停跟随回归：滚轮打标 → 4 秒内切句不拉回，过期后恢复。
        if (args.Length > 0 && args[0] == "--lyrscroll")
        {
            Environment.ExitCode = LyricUserScrollProbe.Run();
            return;
        }

        // 切歌后歌词回到开头回归：上一首滚到底 → 新歌第一句之前(CurrentIndex=-1)也要拉回顶部。
        if (args.Length > 0 && args[0] == "--lyricreset")
        {
            Environment.ExitCode = LyricSwitchResetProbe.Run();
            return;
        }

        // 歌词手动滚动模糊渐隐/渐显回归：共享 BlurEffect 半径渐变 + blur-suspended 摘 Effect。
        if (args.Length > 0 && args[0] == "--lyrblur")
        {
            Environment.ExitCode = LyricUserScrollProbe.RunBlur();
            return;
        }

        // 播放进度条回归：60 FPS 渲染推进、拖动 seek 与 hover 气泡必须使用同一视觉坐标。
        if (args.Length > 0 && args[0] == "--player-progress")
        {
            Environment.ExitCode = PlayerProgressProbe.Run();
            return;
        }

        // 进度时间轴:喂实测的安卓量化台阶样本,画出来的位置必须单调不减（不触 UI/网络）。
        if (args.Length > 0 && args[0] == "--progressclock")
        {
            Environment.ExitCode = ProgressClockProbe.Run();
            return;
        }

        // 封面 single-flight/LRU 回归：32 个同 URL 请求应只下载一次并共享同一解码实例。
        if (args.Length > 0 && args[0] == "--cover-cache")
        {
            Environment.ExitCode = System.Threading.Tasks.Task.Run(CoverLoaderProbe.RunAsync)
                .GetAwaiter().GetResult();
            return;
        }

        // 缓存写路径成本:每写一张封面是否要全目录扫描(随缓存规模放大?)
        if (args.Length > 0 && args[0] == "--cache-write-cost")
        {
            Environment.ExitCode = System.Threading.Tasks.Task.Run(CacheWriteCostProbe.RunAsync)
                .GetAwaiter().GetResult();
            return;
        }

        // 统一媒体缓存回归：音质升级/复用、封面、歌词翻译与清理。
        if (args.Length > 0 && args[0] == "--music-cache")
        {
            Environment.ExitCode = System.Threading.Tasks.Task.Run(MusicCacheProbe.RunAsync)
                .GetAwaiter().GetResult();
            return;
        }

        // 缓存读是否被 _mutationGate 堵住：强制裁剪占锁期间量各读路径耗时。
        if (args.Length > 0 && args[0] == "--cache-read-gate")
        {
            Environment.ExitCode = System.Threading.Tasks.Task.Run(CacheReadGateProbe.RunAsync)
                .GetAwaiter().GetResult();
            return;
        }

        // 档位上限记忆：服务端降级证据的落盘、夹档、TTL、换号清空与孤儿清理。
        if (args.Length > 0 && args[0] == "--quality-ceiling")
        {
            Environment.ExitCode = System.Threading.Tasks.Task.Run(QualityCeilingProbe.RunAsync)
                .GetAwaiter().GetResult();
            return;
        }

        // 最近播放回归：去重置顶、容量上限、元数据持久化与清空。
        if (args.Length > 0 && args[0] == "--recent-history")
        {
            Environment.ExitCode = RecentPlaybackProbe.Run();
            return;
        }

        // 集合排序/筛选回归：歌曲/专辑匹配、稳定排序、重置与响应式控件布局。
        if (args.Length > 0 && args[0] == "--collection-filter")
        {
            Environment.ExitCode = CollectionFilterProbe.Run();
            return;
        }

        // TEMP-DIAG:歌单接口"最后修改"时间字段实测(网易云/QQ 匿名公开歌单)
        if (args.Length > 0 && args[0] == "--pltime")
        {
            Environment.ExitCode = System.Threading.Tasks.Task.Run(PlaylistTimeProbe.RunAsync)
                .GetAwaiter().GetResult();
            return;
        }

        // 聚合歌单流式加载回归:本地成员批次会经 Dispatcher 上屏,须走异步泵(与 personal-home 同款)。
        if (args.Length > 0 && args[0] == "--aggregate-load")
        {
            // 共用的 AppBuilder/ConfigureServices 已在上方初始化;本地成员批次会经
            // Dispatcher 上屏,这里只需异步泵驱动(MainLoop),不能同步阻塞等待。
            Dispatcher.UIThread.Post(async () =>
            {
                try { Environment.ExitCode = await AggregateLoadingProbe.RunAsync(); }
                catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            Dispatcher.UIThread.MainLoop(CancellationToken.None);
            return;
        }

        // 侧栏"本地音乐歌单"右键菜单回归:菜单分支 + 重命名/删除的本地实体与聚合引用联动。
        if (args.Length > 0 && args[0] == "--local-pl-menu")
        {
            Dispatcher.UIThread.Post(async () =>
            {
                try { Environment.ExitCode = await LocalPlaylistMenuProbe.RunAsync(); }
                catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            Dispatcher.UIThread.MainLoop(CancellationToken.None);
            return;
        }

        // 本地音频标签读取回归:FLAC Vorbis/STREAMINFO + MP3 ID3v2 文本帧 + 文件名兜底。
        if (args.Length > 0 && args[0] == "--local-tags")
        {
            Environment.ExitCode = LocalTagsProbe.Run(args.Length > 1 ? args[1] : null);
            return;
        }

        // 懒歌单播放回归：完整随机范围、未显示歌曲按需解析、缓存有界。
        if (args.Length > 0 && args[0] == "--lazy-playback")
        {
            Environment.ExitCode = System.Threading.Tasks.Task.Run(LazyPlaybackQueueProbe.RunAsync)
                .GetAwaiter().GetResult();
            return;
        }

        if (args.Length > 0 && args[0] == "--probe")
        {
            PerfProbe.Run();
            return;
        }

        // 虚拟化换行网格探针:外部 ScrollViewer + 横向 VirtualizingStackPanel 是否真虚拟化
        if (args.Length > 0 && args[0] == "--vgrid")
        {
            VGridProbe.Run();
            return;
        }

        // SongGridView 实机探针:小屏滚到不足一列的末尾仍保持完整高度，且不在滚动中构造容器
        if (args.Length > 0 && args[0] == "--sg")
        {
            Environment.ExitCode = SongGridProbe.Run();
            return;
        }

        // 账号页登录态矩阵:未登录平台应有占位卡片 + 该平台登录按钮(不触网)
        if (args.Length > 0 && args[0] == "--accountstates")
        {
            AccountStatesProbe.Run();
            return;
        }

        // 换号后红心状态必须清空(不触网,用临时 cookie 文件,不碰真实登录态)
        if (args.Length > 0 && args[0] == "--accountlike")
        {
            Environment.ExitCode = AccountLikeStateProbe.Run();
            return;
        }

        // 音频输出设备设置回归(不碰真实声卡与真实 state.json):选项/索引映射、落盘与恢复、
        // Id 失配按名回退、设备缺失回落默认、应用失败回滚、不支持后端隐藏
        if (args.Length > 0 && args[0] == "--audiodevice")
        {
            Environment.ExitCode = AudioOutputDeviceProbe.Run();
            return;
        }

        // 应用网络代理回归(不碰真实用户配置、不触网):三态解析、动态出口、草稿校验与拒绝、
        // 保存落盘、重载恢复、旧配置回落
        if (args.Length > 0 && args[0] == "--proxy")
        {
            Environment.ExitCode = ProxySettingsProbe.Run();
            return;
        }

        // 交叉淡化包装层语义探针:双 Stub 驱动 CrossfadeAudioPlayer,验证切换/斜坡/停旧/转发
        if (args.Length > 0 && args[0] == "--crossfade")
        {
            Dispatcher.UIThread.Post(async () =>
            {
                try { Environment.ExitCode = await CrossfadeProbe.RunAsync(); }
                catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            Dispatcher.UIThread.MainLoop(CancellationToken.None);
            return;
        }

        // 全部专辑页：显示模式持久化、响应式列表和虚拟化。
        if (args.Length > 0 && args[0] == "--album-display")
        {
            Environment.ExitCode = AlbumDisplayModeProbe.Run();
            return;
        }

        // 专辑卡片几何探针:全部专辑页/歌手页卡片内封面与标题的实际矩形与间距
        if (args.Length > 0 && args[0] == "--albumgrid")
        {
            AlbumGridProbe.Run();
            return;
        }

        // 专辑详情页响应式探针:窄屏头部切换、标题宽度与按钮边界
        if (args.Length > 0 && args[0] == "--albumpage")
        {
            Environment.ExitCode = AlbumPageProbe.Run();
            return;
        }

        // 歌手卡片/推荐横向区块虚拟化探针:真实 ArtistView/RecommendView 懒加载改造验证
        if (args.Length > 0 && args[0] == "--acards")
        {
            ArtistCardsProbe.Run();
            return;
        }

        // 歌手页关注按钮 Fluent 2 两态回归(纯 UI,不发网络请求)
        if (args.Length > 0 && args[0] == "--artist-follow")
        {
            Environment.ExitCode = ArtistFollowProbe.Run();
            return;
        }

        // 滚动条主题是否仍按项目设计(窄线常显 + 悬停展开),而不是 Fluent2 的"静止隐藏"
        if (args.Length > 0 && args[0] == "--scrollbar")
        {
            Dispatcher.UIThread.Post(async () =>
            {
                try { await ScrollBarThemeProbe.RunAsync(); }
                catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            Dispatcher.UIThread.MainLoop(CancellationToken.None);
            return;
        }

        // page-scroll 预留带不得外溢:页根纵向滚动条抬起 100,嵌套容器的横/纵条必须原样
        if (args.Length > 0 && args[0] == "--pagescroll")
        {
            PageScrollReserveProbe.Run();
            return;
        }

        // SongGridView 底部横向滚动条被 RenderTransform 下移后是否被 Border 的 ClipToBounds 切掉
        if (args.Length > 0 && args[0] == "--sgbottom")
        {
            Environment.ExitCode = SongGridBottomProbe.Run();
            return;
        }

        // 内容页底部播放条预留是否还在(推荐/最近播放/搜索结果 × 三个断点)
        if (args.Length > 0 && args[0] == "--pagereserve")
        {
            Environment.ExitCode = PageBottomReserveProbe.Run();
            return;
        }

        if (args.Length > 0 && args[0] == "--ne-quality")
        {
            var id = args.Length > 1 && long.TryParse(args[1], out var parsed) ? parsed : 1372314553;
            Environment.ExitCode = System.Threading.Tasks.Task.Run(() =>
                NetEaseQualityProbe.RunAsync(id, args.Contains("--cloud"))).GetAwaiter().GetResult();
            return;
        }

        if (args.Length > 0 && args[0] == "--qq-quality")
        {
            Environment.ExitCode = System.Threading.Tasks.Task.Run(QqApiProbe.RunQualityProbeAsync)
                .GetAwaiter().GetResult();
            return;
        }

        // QQ 音乐 API 冒烟:匿名打真实接口验证歌单修复(不依赖登录 Cookie)
        if (args.Length > 0 && args[0] == "--qqapi")
        {
            // 放线程池执行:STA Main + Avalonia SyncContext 下直接阻塞等待会与 await 延续互等(死锁)
            Environment.ExitCode = System.Threading.Tasks.Task.Run(QqApiProbe.RunAsync)
                .GetAwaiter().GetResult();
            return;
        }

        // QQ 音乐红心端到端实测(需本机有效 Cookie):AddSonglist→云端复检→DelSonglist 还原
        if (args.Length > 0 && args[0] == "--qqlike")
        {
            Environment.ExitCode = System.Threading.Tasks.Task.Run(QqApiProbe.RunLikeProbeAsync)
                .GetAwaiter().GetResult();
            return;
        }

        // QQ 搜索冒烟:歌曲(client_search_cp)+ 歌单(musicu SearchCgiService)各打一发,打印真实错误
        if (args.Length > 0 && args[0] == "--qqsearch")
        {
            Environment.ExitCode = System.Threading.Tasks.Task.Run(QqApiProbe.RunSearchProbeAsync)
                .GetAwaiter().GetResult();
            return;
        }

        // QQ 歌单失效条目:几个候选通道各拉一遍,看能不能拿到官方剔掉的歌(决定显示+禁用还是隐藏)
        if (args.Length > 1 && args[0] == "--qqdiss" && long.TryParse(args[1], out var dissTid))
        {
            Environment.ExitCode = System.Threading.Tasks.Task
                .Run(() => QqApiProbe.RunDissVariantsProbeAsync(dissTid))
                .GetAwaiter().GetResult();
            return;
        }

        // QQ 歌单分页语义:同歌单分别按"返回条数"与"请求条数"推进 song_begin,比较集合差异
        if (args.Length > 1 && args[0] == "--qqpage" && long.TryParse(args[1], out var pageTid))
        {
            var pageNum = args.Length > 2 && int.TryParse(args[2], out var n) ? n : 300;
            Environment.ExitCode = System.Threading.Tasks.Task
                .Run(() => QqApiProbe.RunPlaylistPageProbeAsync(pageTid, pageNum))
                .GetAwaiter().GetResult();
            return;
        }

        // QQ 用户歌单逐个试读:列出全部歌单并对每个读首页,定位个别歌单加载失败的真实错误码;
        // 带 tid 参数(--qqplaylist 2660913991)时对该歌单做全量拉取计时
        if (args.Length > 0 && args[0] == "--qqplaylist")
        {
            long? fullTid = args.Length > 1 && long.TryParse(args[1], out var t) ? t : null;
            Environment.ExitCode = System.Threading.Tasks.Task.Run(() => QqApiProbe.RunPlaylistProbeAsync(fullTid))
                .GetAwaiter().GetResult();
            return;
        }

        // QQ 用户主页歌单逐个试读:定位"某个歌单点进去加载不出歌曲"
        if (args.Length > 0 && args[0] == "--qq-user-pl")
        {
            Environment.ExitCode = System.Threading.Tasks.Task
                .Run(() => QqApiProbe.RunUserPlaylistsProbeAsync(args.Length > 1 ? args[1] : null))
                .GetAwaiter().GetResult();
            return;
        }

        // QQ 用户歌单原始响应 dump:确认服务端字段名(播放量等)后补 DTO 映射
        if (args.Length > 0 && args[0] == "--qqdumppl")
        {
            Environment.ExitCode = System.Threading.Tasks.Task.Run(QqApiProbe.RunDumpPlaylistsAsync)
                .GetAwaiter().GetResult();
            return;
        }

        // 创建/删除歌单端到端实测(需本机有效 Cookie):两平台 Create→复检→Delete 还原
        if (args.Length > 0 && args[0] == "--createpl")
        {
            Environment.ExitCode = System.Threading.Tasks.Task.Run(CreatePlaylistProbe.RunAsync)
                .GetAwaiter().GetResult();
            return;
        }

        // QQ 扫码登录管线探针:QIMEI/会话/二维码/MQTT 全链路(不真实扫码)
        if (args.Length > 0 && args[0] == "--qqqr")
        {
            Environment.ExitCode = System.Threading.Tasks.Task.Run(QqQrLoginProbe.RunAsync)
                .GetAwaiter().GetResult();
            return;
        }

        // 网易云歌单加载计时:v6 概览 + 分批补页逐步耗时(复刻歌单页加载路径)
        if (args.Length > 0 && args[0] == "--nefill")
        {
            Environment.ExitCode = System.Threading.Tasks.Task.Run(NetEasePlaylistFillProbe.RunAsync)
                .GetAwaiter().GetResult();
            return;
        }

        // 推荐歌单创建者验证:v6 概览的 creator.nickname 映射(--necreator [id])
        if (args.Length > 0 && args[0] == "--necreator")
        {
            Environment.ExitCode = System.Threading.Tasks.Task.Run(
                    () => NetEaseCreatorProbe.RunAsync(
                        args.Length > 1 && long.TryParse(args[1], out var cid) ? cid : null))
                .GetAwaiter().GetResult();
            return;
        }

        // 专辑可播性预判验证:GetAlbumAsync 映射后 IsNoCopyright 应对无版权专辑全灰(--necopyright [albumId])
        if (args.Length > 0 && args[0] == "--necopyright")
        {
            Environment.ExitCode = System.Threading.Tasks.Task.Run(
                    () => NetEaseCopyrightProbe.RunAsync(
                        args.Length > 1 && long.TryParse(args[1], out var aid) ? aid : 18893,
                        args.Length > 2 && long.TryParse(args[2], out var pid) ? pid : null))
                .GetAwaiter().GetResult();
            return;
        }

        // 版权/VIP/单曲购买权益分层预判；不确定状态仍由真实播放地址裁决。
        if (args.Length > 0 && args[0] == "--playability")
        {
            Environment.ExitCode = System.Threading.Tasks.Task.Run(PlaybackAvailabilityProbe.RunAsync)
                .GetAwaiter().GetResult();
            return;
        }

        // QQRefreshKey 真机探针:用本机有效凭据验证移动端 refresh_key 是否被接受、expired_in 的单位
        if (args.Length > 0 && args[0] == "--qqrefreshkey")
        {
            Environment.ExitCode = System.Threading.Tasks.Task.Run(
                    () => QqRefreshKeyProbe.RunAsync(args.Length > 1 ? args[1] : null))
                .GetAwaiter().GetResult();
            return;
        }

        // QQ 凭证过期诊断:同一份 Cookie 打 校验/账号摘要/红心写入 三条链路,打印真实错误码
        if (args.Length > 0 && args[0] == "--qqdiag")
        {
            Environment.ExitCode = System.Threading.Tasks.Task.Run(QqCredentialDiagProbe.RunAsync)
                .GetAwaiter().GetResult();
            return;
        }

        // QQ 收藏(AddSonglist)被拒分变体诊断:固定曲目逐个参数形状打 Add,打印真实错误码
        if (args.Length > 0 && args[0] == "--qqadd")
        {
            Environment.ExitCode = System.Threading.Tasks.Task.Run(QqAddDiagProbe.RunAsync)
                .GetAwaiter().GetResult();
            return;
        }

        // QQ 关注歌手写接口诊断:对已关注歌手重发一次关注(幂等),比较明文/加密与两种 comm 的真实返回码
        if (args.Length > 0 && args[0] == "--qqconcern")
        {
            Environment.ExitCode = System.Threading.Tasks.Task.Run(() => QqConcernDiagProbe.RunAsync(args))
                .GetAwaiter().GetResult();
            return;
        }

        // QQ 音乐歌单重命名逆向:盲试 PlaylistBaseWrite 下的候选 method(建→改名→复检→删除还原)
        if (args.Length > 0 && args[0] == "--qqrename")
        {
            Environment.ExitCode = System.Threading.Tasks.Task.Run(QqRenameProbe.RunAsync)
                .GetAwaiter().GetResult();
            return;
        }

        // 重命名歌单端到端实测(需本机有效 Cookie):两平台 Create→Rename→复检→Delete 还原(生产代码路径)
        if (args.Length > 0 && args[0] == "--renamepl")
        {
            Environment.ExitCode = System.Threading.Tasks.Task.Run(RenamePlaylistProbe.RunAsync)
                .GetAwaiter().GetResult();
            return;
        }

        // 重命名弹窗渲染自查(不触网):预填 QQ 测试歌单打开弹窗,输出 PNG 供人工核对
        if (args.Length > 0 && args[0] == "--renamedlg")
        {
            RenameDialogProbe.Run();
            return;
        }

        // 菜单默认观感渲染自查(不触网):裸 MenuItem 填 MenuFlyoutPresenter,输出 PNG
        if (args.Length > 0 && args[0] == "--menustyle")
        {
            MenuStyleProbe.Run();
            return;
        }

        // 行拉伸排查(不触网):搜索结果歌单行 + 添加到歌单弹窗行,输出 PNG 供人工核对
        if (args.Length > 0 && args[0] == "--stretch")
        {
            StretchProbe.Run();
            return;
        }

        // 播放条歌曲菜单结构自查(不触网):菜单分组、多歌手子菜单、来源与公开链接
        if (args.Length > 0 && args[0] == "--playerbarmenu")
        {
            PlayerBarMenuProbe.Run();
            return;
        }

        if (args.Length > 0 && args[0] == "--menuwidth")
        {
            MenuWidthProbe.Run();
            return;
        }

        if (args.Length > 0 && args[0] == "--inapp-acrylic")
        {
            InAppAcrylicProbe.Run();
            return;
        }

        // 菜单高度探针(不触网):实测各处菜单高度,核对入场偏移的"遮掉比例"
        if (args.Length > 0 && args[0] == "--menuheight")
        {
            MenuHeightProbe.Run();
            return;
        }

        // 菜单滑入动画自查(不触网):仿 WinUI3 打开动画,采样一级/子菜单 Transform 起点/终点与重放
        if (args.Length > 0 && args[0] == "--menuanim")
        {
            MenuAnimProbe.Run();
            return;
        }

        // 网易云加密通道诊断:定位 playlist/create 空响应成因(匿名注册晴雨表/明文写/weapi 原始响应)
        if (args.Length > 0 && args[0] == "--nediag")
        {
            Environment.ExitCode = System.Threading.Tasks.Task.Run(NetEaseDiagProbe.RunAsync)
                .GetAwaiter().GetResult();
            return;
        }

        // eapi 播放地址端到端:验证三段式 eapi + Android 身份能否拿到目标音质档(--neplayurl [id] [level])
        if (args.Length > 0 && args[0] == "--neplayurl")
        {
            Environment.ExitCode = System.Threading.Tasks.Task.Run(
                    () => NetEasePlayUrlProbe.RunAsync(
                        args.Length > 1 && long.TryParse(args[1], out var pid) ? pid : 3406947013,
                        args.Length > 2 ? args[2] : "lossless"))
                .GetAwaiter().GetResult();
            return;
        }

        // 文字描边可行性:FormattedText 折行 + 几何轮廓是否可用(--text-geometry)
        if (args.Length > 0 && args[0] == "--text-geometry")
        {
            Environment.ExitCode = TextGeometryProbe.Run();
            return;
        }

        // 逐字位置流畅度:采样抖动/回退是否会造亮区停顿或倒退(--karaoke-smooth)
        if (args.Length > 0 && args[0] == "--karaoke-smooth")
        {
            Environment.ExitCode = KaraokeSmoothProbe.Run();
            return;
        }

        // 逐字歌词渲染:detail 模板里的 KaraokeText 亮区是否随位置前进(--karaoke)
        if (args.Length > 0 && args[0] == "--karaoke")
        {
            Environment.ExitCode = KaraokeProbe.Run();
            return;
        }

        // 逐字歌词真实数据版:线上 yrc → LrcParser → detail 模板,像素验证双色高亮(--karaoke-real [id])
        if (args.Length > 0 && args[0] is "--karaoke-real" or "--qq-karaoke-real")
        {
            var qq = args[0] == "--qq-karaoke-real";
            Environment.ExitCode = KaraokeProbe.RunReal(
                args.Length > 1 ? long.Parse(args[1]) : qq ? 97773 : 1901371647, qq);
            return;
        }

        // 逐字歌词端到端:weapi/song/lyric/v1 返回 yrc → YrcParser → 按行贴到 LRC(--yrc [id...])
        if (args.Length > 0 && args[0] == "--yrc")
        {
            Environment.ExitCode = System.Threading.Tasks.Task.Run(
                    () => YrcProbe.RunAsync(args.Length > 1 ? args[1..] : []))
                .GetAwaiter().GetResult();
            return;
        }

        // 官方客户端代理登录端到端:CopycatProxy MITM 捕获伪造 eapi 请求的 MUSIC_U(验证器注入,不碰存档)
        if (args.Length > 0 && args[0] == "--neproxy")
        {
            Environment.ExitCode = System.Threading.Tasks.Task.Run(NetEaseProxyLoginProbe.RunAsync)
                .GetAwaiter().GetResult();
            return;
        }

        // 网易云扫码/手机验证码登录:真实 eapi 生成二维码、轮询一次并验证短信端点可达
        if (args.Length > 0 && args[0] == "--nelogin")
        {
            Environment.ExitCode = System.Threading.Tasks.Task.Run(NetEaseLoginProbe.RunAsync)
                .GetAwaiter().GetResult();
            return;
        }

        // TEMP-DIAG:切歌后歌词容器残留旧词复现(A→B 时序/连切变体)
        if (args.Length > 0 && args[0] == "--lyricswitch")
        {
            LyricSwitchProbe.Run();
            return;
        }

        // TEMP-DIAG:正在播放覆盖层是否盖住标题栏
        if (args.Length > 0 && args[0] == "--npcover")
        {
            NpCoverProbe.Run(args.Length > 1 && args[1] == "anim");
            return;
        }

        // TEMP-DIAG:手机尺寸下正在播放覆盖层是否盖住 Android 顶部横幅
        if (args.Length > 0 && args[0] == "--npmobile")
        {
            NpMobileProbe.Run();
            return;
        }

        // 回归:正在播放覆盖层"关闭位"是否跟随自身高度(宿主不发 SizeChanged 的那一路)
        if (args.Length > 0 && args[0] == "--npoverlay")
        {
            Environment.ExitCode = NpOverlayPinProbe.Run();
            return;
        }

        // 回归:详情页的歌词/播放列表面板不许吃掉返回(桌面侧键 vs Android 手势两种语义)
        if (args.Length > 0 && args[0] == "--npback")
        {
            NpBackProbe.Run();
            return;
        }

        // TEMP-DIAG:搜索页导航行为验证(返回/重进/下钻三场景)
        if (args.Length > 0 && args[0] == "--searchnav")
        {
            SearchNavProbe.Run();
            return;
        }

        // 综合搜索去重算法纯内存回归（不触网）。
        if (args.Length > 0 && args[0] == "--searchmerge")
        {
            SearchMergeProbe.Run();
            return;
        }

        // 顶部横幅标题:非侧栏入口打开歌单时必须显示歌单名（不触网）。
        if (args.Length > 0 && args[0] == "--shelltitle")
        {
            Environment.ExitCode = ShellTitleProbe.Run();
            return;
        }

        // 搜索来源持久化与 Fluent 下拉选择器渲染回归（不触网）。
        if (args.Length > 0 && args[0] == "--searchsource")
        {
            SearchSourcePreferenceProbe.Run();
            return;
        }

        // Fluent 2 综合搜索红心平台选择对话框（桌面/窄屏，不触网）。
        if (args.Length > 0 && args[0] == "--download-dialog")
        {
            DownloadSongDialogProbe.Run(args.Length > 1 ? args[1] : System.IO.Path.Combine("work", "download-dialog"));
            return;
        }

        if (args.Length > 0 && args[0] == "--likesourcedlg")
        {
            LikeSourceDialogProbe.Run();
            return;
        }

        // 图标字体子集自查:三套字体各画一行,确认子集化后家族名/码位仍可解析
        if (args.Length > 0 && args[0] == "--iconsubset")
        {
            IconSubsetProbe.Run(args.Length > 1 ? args[1] : System.IO.Path.Combine("work", "iconsubset.png"));
            return;
        }

        if (args.Length > 0 && args[0] == "--search-continuation")
        {
            Environment.ExitCode = SearchContinuationProbe.Run();
            return;
        }

        // TEMP-DIAG:搜索页改版渲染探针(落地页两态 + 结果页,输出临时 PNG)
        if (args.Length > 0 && args[0] == "--searchpage")
        {
            SearchPageProbe.Run();
            return;
        }

        // TEMP-DIAG:真实 MainWindow.axaml 解析验证
        if (args.Length > 0 && args[0] == "--realwin")
        {
            RealWindowProbe.Run();
            return;
        }

        // 登录弹窗三种 QQ 登录方式渲染自查（不触网、不发送验证码）。
        if (args.Length > 0 && args[0] == "--logindlg")
        {
            LoginDialogProbe.Run();
            return;
        }

        // Fluent 2 账号页双平台卡片渲染自查（使用内存预览数据，不读取真实凭证）。
        if (args.Length > 0 && args[0] == "--accountview")
        {
            AccountViewProbe.Run();
            return;
        }

        // 应用网络代理弹窗渲染自查(跟随系统 / 手动展开 / 最小窗口高度)
        if (args.Length > 0 && args[0] == "--proxydialog")
        {
            ProxySettingsDialogProbe.Run();
            return;
        }

        // 模态弹层动效回归:Fluent 2 ContentDialog 曲线(卡片 1.05 起跳/退场放大,淡入淡出 83ms)
        if (args.Length > 0 && args[0] == "--modalanim")
        {
            Dispatcher.UIThread.Post(async () =>
            {
                try { Environment.ExitCode = await ModalAnimationProbe.RunAsync(); }
                catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
                finally { Dispatcher.UIThread.InvokeShutdown(); }
            });
            Dispatcher.UIThread.MainLoop(CancellationToken.None);
            return;
        }

        _window = new Window
        {
            Content = new AppShell { DataContext = ServiceLocator.Get<MainViewModel>() },
        };
        _window.Show();
        Dispatcher.UIThread.RunJobs();

        foreach (var width in new[] { 400.0, 640.0, 700.0, 1200.0 })
        {
            _window.Width = width;
            _window.Height = 800;
            Dispatcher.UIThread.RunJobs();
            Dispatcher.UIThread.RunJobs();
            Dump(width);
        }

        SyntheticTest();
        TapBackgroundTest();
    }

    /// <summary>窄屏下点播放条空白区(非按钮)应打开正在播放页。</summary>
    private static void TapBackgroundTest()
    {
        _window!.Width = 400;
        _window.Height = 800;
        Dispatcher.UIThread.RunJobs();
        Dispatcher.UIThread.RunJobs();

        var bar = _window.GetVisualDescendants().OfType<PlayerBarView>().FirstOrDefault();
        var shellVm = _window.GetVisualDescendants().OfType<AppShell>().FirstOrDefault()?.DataContext as MainViewModel;
        if (bar is null || shellVm is null)
        {
            Console.WriteLine("[tap] 找不到 PlayerBarView/AppShell");
            return;
        }

        // 播放条内容行空白处(标题左侧与封面之间偏上,避开按钮/文本也可命中:Grid 有透明背景)
        var point = bar.TranslatePoint(new Point(200, 45), _window);
        if (point is null)
        {
            Console.WriteLine("[tap] 坐标换算失败");
            return;
        }

        _window.MouseMove(point.Value);
        _window.MouseDown(point.Value, Avalonia.Input.MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        _window.MouseUp(point.Value, Avalonia.Input.MouseButton.Left);
        Dispatcher.UIThread.RunJobs();

        Console.WriteLine($"[tap] 点击播放条空白区后 ShowNowPlaying={shellVm.ShowNowPlaying} (期望 True)");

        DragProgressTest(bar, shellVm);
    }

    /// <summary>窄屏下拖动紧凑进度条:球和 ScrubPositionMs 应跟随。</summary>
    private static void DragProgressTest(PlayerBarView bar, MainViewModel shellVm)
    {
        shellVm.CloseNowPlayingCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();

        var vm = (bar.DataContext as ViewModels.PlayerViewModel)!;
        var point = bar.TranslatePoint(new Point(100, 2), _window!)!.Value;
        _window!.MouseMove(point);
        _window.MouseDown(point, Avalonia.Input.MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        var moved = bar.TranslatePoint(new Point(300, 2), _window)!.Value;
        _window.MouseMove(moved);
        Dispatcher.UIThread.RunJobs();
        DumpAndShot(bar, "CompactPlayer", "aly-narrow-drag"); // TEMP-DIAG
        _window.MouseUp(moved, Avalonia.Input.MouseButton.Left);
        Dispatcher.UIThread.RunJobs();

        // 按父容器区分宽/紧凑实例:父级隐藏时子元素自身 IsVisible 仍为 true,不能用它筛
        var progress = bar.GetVisualDescendants().OfType<PlayerProgressBar>()
            .FirstOrDefault(p => p.GetVisualParent() is Grid { Name: "CompactPlayer" });
        var thumb = progress?.FindControl<Grid>("Thumb");
        var bubble = progress?.FindControl<Border>("Bubble");
        Console.WriteLine($"[drag] 拖到 300/400 处: ScrubPositionMs={vm.ScrubPositionMs:F0} (期望≈135000) " +
            $"球Margin.Left={thumb?.Margin.Left:F0} (期望≈290) 气泡可见={bubble?.IsVisible} (期望 True)");
        var fill = progress?.FindControl<Ellipse>("ThumbFill");
        Console.WriteLine($"[ball] 静止内球大小: {fill?.Width:F0}x{fill?.Height:F0} (期望 10x10)");

        WideBubbleTest();
    }

    /// <summary>宽屏下拖动进度条时应显示时间气泡。</summary>
    private static void WideBubbleTest()
    {
        _window!.Width = 1200;
        _window.Height = 800;
        Dispatcher.UIThread.RunJobs();
        Dispatcher.UIThread.RunJobs();

        var bar = _window.GetVisualDescendants().OfType<PlayerBarView>().FirstOrDefault();
        var shellVm = _window.GetVisualDescendants().OfType<AppShell>().FirstOrDefault()?.DataContext as MainViewModel;
        if (bar is null || shellVm is null) return;

        var progress = bar.GetVisualDescendants().OfType<PlayerProgressBar>()
            .FirstOrDefault(p => p.GetVisualParent() is Grid { Name: "WidePlayer" });
        if (progress is null)
        {
            Console.WriteLine("[bubble] 找不到宽屏进度条");
            return;
        }

        var point = bar.TranslatePoint(new Point(600, 0), _window)!.Value;
        _window.MouseMove(point);
        _window.MouseDown(point, Avalonia.Input.MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        DumpAndShot(bar, "WidePlayer", "aly-wide-drag"); // TEMP-DIAG

        var bubble = progress.FindControl<Border>("Bubble");
        Console.WriteLine($"[bubble] 拖动中 Bubble.IsVisible={bubble?.IsVisible} margin=({bubble?.Margin.Left:F0},{bubble?.Margin.Top:F0}) (期望 True)");

        _window.MouseUp(point, Avalonia.Input.MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Console.WriteLine($"[bubble] 松开后 Bubble.IsVisible={bubble?.IsVisible} (期望 False)");
    }

    /// <summary>TEMP-DIAG:打印指定播放条实例中气泡状态并渲染窗口截图。</summary>
    private static void DumpAndShot(PlayerBarView bar, string parentGrid, string name)
    {
        var prog = bar.GetVisualDescendants().OfType<PlayerProgressBar>()
            .FirstOrDefault(p => p.GetVisualParent() is Grid g && g.Name == parentGrid);
        var bub = prog?.FindControl<Border>("Bubble");
        var thumb = prog?.FindControl<Grid>("Thumb");
        Console.WriteLine($"[diag:{name}] prog={prog?.Bounds} thumb.Margin=({thumb?.Margin.Left:F0},{thumb?.Margin.Top:F0}) " +
            $"bubble.IsVisible={bub?.IsVisible} bubble.Margin=({bub?.Margin.Left:F0},{bub?.Margin.Top:F0}) bubble.Bounds={bub?.Bounds}");
        if (bub is { IsVisible: true } && prog is not null)
        {
            var tl = bub.TranslatePoint(new Point(0, 0), _window!);
            Console.WriteLine($"[diag:{name}] bubble 窗口坐标 TL={tl}");
        }
        var px = new PixelSize((int)_window!.ClientSize.Width, (int)_window!.ClientSize.Height);
        using var rtb = new RenderTargetBitmap(px, new Vector(96, 96));
        rtb.Render(_window);
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), name + ".png");
        rtb.Save(path, PngBitmapEncoderOptions.Default);
        Console.WriteLine($"[diag:{name}] 截图: {path}");
    }

    /// <summary>合成用例:UserControl.Styles 里 "UserControl.class 后代" 选择器是否能激活。</summary>
    private static void SyntheticTest()
    {
        var host = new SyHost();
        var grid = new Grid { Name = "SynGrid" };
        host.Content = grid;

        // 与 PlayerBarView 相同的结构:基样式设 False,带 UserControl 前缀的样式设 True
        host.Styles.Add(new Style(s => s.OfType<Grid>().Name("SynGrid"))
        {
            Setters = { new Setter(Visual.IsVisibleProperty, false) },
        });
        host.Styles.Add(new Style(s => s.OfType<UserControl>().Class("sy").Descendant().OfType<Grid>().Name("SynGrid"))
        {
            Setters = { new Setter(Visual.IsVisibleProperty, true) },
        });

        var win = new Window { Content = host, Width = 300, Height = 200 };
        win.Show();
        Dispatcher.UIThread.RunJobs();
        Console.WriteLine($"[synthetic] 未加类: grid.IsVisible={grid.IsVisible} (期望 False)");

        host.Classes.Add("sy");
        Dispatcher.UIThread.RunJobs();
        Console.WriteLine($"[synthetic] 加类后: grid.IsVisible={grid.IsVisible} (期望 True; 若为 False 则前缀选择器失效)");

        // 变体A:去掉类型名,只用 .sy 类选择器做前缀
        var hostA = new SyHost();
        var gridA = new Grid { Name = "SynGridA" };
        hostA.Content = gridA;
        hostA.Styles.Add(new Style(s => s.Class("sy").Descendant().OfType<Grid>().Name("SynGridA"))
        {
            Setters = { new Setter(Visual.IsVisibleProperty, true) },
        });
        var winA = new Window { Content = hostA, Width = 300, Height = 200 };
        winA.Show();
        Dispatcher.UIThread.RunJobs();
        hostA.Classes.Add("sy");
        Dispatcher.UIThread.RunJobs();
        Console.WriteLine($"[synthetic] 变体A(.sy 前缀): gridA.IsVisible={gridA.IsVisible} (期望 True)");

        // 变体B:类放在 UserControl 内部的中间层 Grid 上,前缀匹配该中间层(非样式宿主)
        var hostB = new SyHost();
        var middle = new Grid { Name = "Middle" };
        var gridB = new Grid { Name = "SynGridB" };
        middle.Children.Add(gridB);
        hostB.Content = middle;
        hostB.Styles.Add(new Style(s => s.OfType<Grid>().Name("Middle").Class("sy").Descendant().OfType<Grid>().Name("SynGridB"))
        {
            Setters = { new Setter(Visual.IsVisibleProperty, true) },
        });
        var winB = new Window { Content = hostB, Width = 300, Height = 200 };
        winB.Show();
        Dispatcher.UIThread.RunJobs();
        middle.Classes.Add("sy");
        Dispatcher.UIThread.RunJobs();
        Console.WriteLine($"[synthetic] 变体B(内部中间层带类): gridB.IsVisible={gridB.IsVisible} (期望 True)");
    }

    private sealed class SyHost : UserControl
    {
    }

    private static void Dump(double width)
    {
        var bar = _window?.GetVisualDescendants().OfType<PlayerBarView>().FirstOrDefault();

        // 模拟有歌曲播放:让进度区可见,验证紧凑条进度球位置计算
        var vm = bar?.DataContext as ViewModels.PlayerViewModel;
        if (vm is { CurrentSong: null })
        {
            vm.CurrentSong = new Models.Song { Id = 1, Name = "测试歌曲", DurationMs = 180_000 };
            vm.DurationMs = 180_000;
            vm.PositionMs = 60_000;
            Dispatcher.UIThread.RunJobs();
        }
        if (bar is null)
        {
            Console.WriteLine($"[{width}] PlayerBarView NOT FOUND");
            return;
        }

        var classes = string.Join(",", new[] { "wide", "compact", "narrow" }.Where(c => bar.Classes.Contains(c)));
        var wide = bar.FindControl<Grid>("WidePlayer");
        var compact = bar.FindControl<Grid>("CompactPlayer");

        Console.WriteLine($"--- width={width} window={_window!.ClientSize.Width:F0} bounds={bar.Bounds.Width:F0} classes=[{classes}]");
        Console.WriteLine($"    WidePlayer.IsVisible={wide?.IsVisible} CompactPlayer.IsVisible={compact?.IsVisible}");

        if (wide is { IsVisible: true })
            Console.WriteLine($"    Wide 按钮数: {CountButtons(wide)}");
        if (compact is { IsVisible: true })
        {
            Console.WriteLine($"    Compact 按钮数: {CountButtons(compact)} bar高={bar.Bounds.Height:F0}");
            var progress = compact.GetVisualDescendants().OfType<PlayerProgressBar>()
                .FirstOrDefault(p => p.IsVisible);
            var thumb = progress?.FindControl<Grid>("Thumb");
            var track = progress?.FindControl<Grid>("Track");
            if (thumb is not null && track is not null)
                Console.WriteLine($"    紧凑进度球: track宽={track.Bounds.Width:F0} 球Margin.Left={thumb.Margin.Left:F0} 球可见={thumb.IsVisible}");

            // 无真实歌曲时强制显示按钮组和图标,检查布局与字形
            var panel = compact.GetVisualDescendants().OfType<StackPanel>()
                .FirstOrDefault(p => p.Orientation == Orientation.Horizontal);
            if (panel is not null)
            {
                panel.IsVisible = true;
                Dispatcher.UIThread.RunJobs();
                foreach (var b in panel.Children.OfType<Button>())
                {
                    var icons = b.GetVisualDescendants().OfType<TextBlock>()
                        .Where(t => t.Text?.Length > 0).ToList();
                    foreach (var icon in icons) icon.IsVisible = true;
                }
                Dispatcher.UIThread.RunJobs();
                foreach (var b in panel.Children.OfType<Button>())
                {
                    var icon = b.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t => t.Text?.Length > 0);
                    Console.WriteLine($"    按钮 {b.Bounds.Width:F0}x{b.Bounds.Height:F0} 图标='{Describe(icon?.Text)}' 图标bounds={icon?.Bounds.Width:F0}x{icon?.Bounds.Height:F0}");
                }
            }
        }
    }

    private static string Describe(string? text) =>
        text is null ? "(无)"
            : text.All(c => c > 0x7F) && text.Length > 0 ? $"U+{(int)text[0]:X4}"
            : text;

    private static int CountButtons(Grid root) =>
        root.GetVisualDescendants().OfType<Button>().Count(b => b.IsVisible);
}
