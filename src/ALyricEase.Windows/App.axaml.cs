using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using ALyricEase.Infrastructure;
using ALyricEase.Services;
using ALyricEase.Services.Hotkeys;
using ALyricEase.Services.Smtc;
using ALyricEase.Services.Taskbar;
using ALyricEase.ViewModels;
using ALyricEase.Infrastructure.Logging;
using ALyricEase.Services.QQMusic;
using Microsoft.Extensions.Logging;

namespace ALyricEase;

public partial class App : Application
{
  private DesktopLifecycleController? _desktopLifecycle;
  private HotkeyService? _hotkeys;
  private DesktopLyricController? _desktopLyrics;
  private Win32GlobalHotkeyRegistrar? _globalHotkeys;
  /// <summary>QQ 凭据续签心跳的退出开关（空闲时只是每分钟一次时间比较）。</summary>
  private System.Threading.CancellationTokenSource? _qqRefreshLoop;

  /// <summary>快捷键分发:焦点元素决定是否让位(文本框里不抢空格/Ctrl+←)。</summary>
  private void OnHotkeyKeyDown(object? sender, Avalonia.Input.KeyEventArgs e)
  {
    if (_hotkeys is null) return;
    var focused = (sender as TopLevel)?.FocusManager?.GetFocusedElement();
    _hotkeys.TryHandle(focused, e);
  }
  public override void Initialize()
  {
    AvaloniaXamlLoader.Load(this);

#if DEBUG
    // Avalonia 12 Developer Tools:按 F12 连接独立的 avdt 调试进程
    this.AttachDeveloperTools();
#endif
  }

  public override void OnFrameworkInitializationCompleted()
  {
    if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
    {
      desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
      desktop.Exit += (_, _) => ServiceLocator.Get<AppStateStore>().Flush();
      desktop.Exit += (_, _) => _desktopLifecycle?.Dispose();
      desktop.Exit += (_, _) => _desktopLyrics?.Dispose();
      desktop.Exit += (_, _) => _globalHotkeys?.Dispose();
      desktop.Exit += (_, _) => _qqRefreshLoop?.Cancel();

      // 主窗口本身秒开:内部先显示启动画面(标题栏+图标+合成线程旋转指示),
      // 重内容壳层(MainWindowShell)在其首帧后由 MainWindow 自行挂载并原地收起启动画面。
      var mainWindow = new MainWindow
      {
        DataContext = ServiceLocator.Get<MainViewModel>(),
      };
      // 在显示前恢复几何,确保 Win32 窗口的第一个可见帧就是上次关闭时的大小、位置和状态。
      mainWindow.RestorePersistedWindowBounds();
      desktop.MainWindow = mainWindow;
      _desktopLifecycle = new DesktopLifecycleController(this, mainWindow,
          ServiceLocator.Get<SettingsViewModel>(), ServiceLocator.Get<AppStateStore>(), mainWindow.DesktopDialogHost);

      // 应用内快捷键(窗口级,不是系统全局热键):隧道阶段接管,焦点在输入框或
      // 有模态弹层打开时让位。必须注册在 DesktopLifecycleController 之后 ——
      // 关闭确认弹窗的隧道处理器要先跑,才能把按键关在弹窗里。
      _hotkeys = new HotkeyService(ServiceLocator.Get<AppStateStore>(),
          () => ServiceLocator.Get<MainViewModel>().IsAnyModalOpen ||
                _desktopLifecycle?.IsClosePromptPending == true);
      mainWindow.AddHandler(Avalonia.Input.InputElement.KeyDownEvent, OnHotkeyKeyDown,
          Avalonia.Interactivity.RoutingStrategies.Tunnel);
#if WINDOWS
      // 首次 Show 前监听 TaskbarButtonCreated，首次显示与托盘恢复共用同一条注册路径。
      var hwnd = mainWindow.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
      InitTaskbarThumbButtons(mainWindow, hwnd);
#endif
      mainWindow.Show();
      // 系统级热键(逐条勾选「全局」):必须在 Show 之后接 —— 注册要 HWND。
      // 注册失败的动作只是退回"仅应用内生效",不影响启动。
      _globalHotkeys = new Win32GlobalHotkeyRegistrar(mainWindow,
          id => _ = HotkeyService.ExecuteActionAsync(id));
      ServiceLocator.Get<GlobalHotkeyHost>().Attach(_globalHotkeys);
      // 桌面歌词窗口同样接入快捷键:焦点在它上面时(比如刚点了穿透按钮)
      // 主窗口的隧道处理器收不到按键,不解开穿透就彻底操作不了。
      _desktopLyrics = new DesktopLyricController(ServiceLocator.Get<DesktopLyricViewModel>(),
          ServiceLocator.Get<AppStateStore>(), _hotkeys);

      // 第二个进程(双击图标 / 开机自启撞车 / 更新重启)经命名事件请求激活:
      // 把它当成"再点一次图标"——托盘里就先还原窗口,已经可见就抬到前台。
      // 回调来自线程池等待,这里自己 post 回 UI 线程;启动期间收到的请求在 Attach 时补发。
      var instanceLogger = AppLogging.Factory.CreateLogger("SingleInstance");
      SingleInstanceGuard.AttachActivator(
          () =>
          {
              instanceLogger.LogInformation("Activation requested by another instance; restoring main window");
              Dispatcher.UIThread.Post(() => _desktopLifecycle?.RestoreWindow());
          },
          instanceLogger);

#if WINDOWS
      // SMTC 需要前台窗口 HWND,须在窗口创建后于 UI 线程初始化
      ServiceLocator.Get<ISmtcService>().Initialize(hwnd);
#endif

      // 本地音频文件启动(双击文件/打开方式):参数里的音频文件全部入队并起播第一个。
      // 放在 SMTC 初始化之后,避免 NowPlaying 元数据先于 SMTC 就绪。
      var audioFiles = LocalAudioFiles.FilterPaths(desktop.Args);
      if (audioFiles.Count > 0)
        _ = ServiceLocator.Get<PlayerViewModel>().PlayLocalFilesAsync(audioFiles);

      // 后台恢复登录态(已存 MUSIC_U 则拉资料+歌单),不阻塞 UI
      _ = RestoreLoginAsync();

      // QQ 原生凭据续签心跳:续签只挂在 QQ 业务请求上,长时间不用 QQ 就再也没有触发点
      // （2026-12-02 12:04 续签失败后三小时没一次 QQ 请求，key 直接老死）。空闲时零请求。
      _qqRefreshLoop = new System.Threading.CancellationTokenSource();
      _ = ServiceLocator.Get<QQMusicApiClient>().RunRefreshLoopAsync(_qqRefreshLoop.Token);
    }

    base.OnFrameworkInitializationCompleted();
  }

#if WINDOWS
  private void InitTaskbarThumbButtons(Avalonia.Controls.Window window, IntPtr hwnd)
  {
    try
    {
      var tb = new TaskbarThumbButtons(hwnd);
      if (!tb.Initialize())
      {
        tb.Dispose();
        return;
      }

      var player = ServiceLocator.Get<PlayerViewModel>();
      // 播放状态变化 → 更新播放/暂停按钮图标
      void OnPlayerPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
      {
        if (e.PropertyName == nameof(PlayerViewModel.IsPlaying))
          tb.SetPlaying(player.IsPlaying);
      }
      player.PropertyChanged += OnPlayerPropertyChanged;
      tb.SetPlaying(player.IsPlaying);
      window.Closed += (_, _) =>
      {
        player.PropertyChanged -= OnPlayerPropertyChanged;
        tb.Dispose();
      };
      tb.ButtonClicked += id =>
      {
        switch (id)
        {
          case TaskbarThumbButtons.IdPlayPause:
            player.TogglePlayPauseCommand.Execute(null);
            break;
          case TaskbarThumbButtons.IdNext:
            _ = player.PlayNextAsync();
            break;
          case TaskbarThumbButtons.IdPrevious:
            _ = player.PlayPreviousAsync();
            break;
        }
      };
    }
    catch (Exception ex)
    {
      AppLogging.Factory.CreateLogger("Taskbar").LogWarning(ex, "Taskbar buttons initialization failed");
      // 缩略图工具栏失败 → 静默降级
    }
  }
#endif

  private static async Task RestoreLoginAsync()
  {
    try
    {
      await ServiceLocator.Get<PlaylistViewModel>().EnsureLoadedAsync();
    }
    catch (Exception ex)
    {
      AppLogging.Factory.CreateLogger("LoginRestore").LogWarning(ex, "Login restoration failed");
      // 恢复登录失败不阻塞启动
    }
  }
}
