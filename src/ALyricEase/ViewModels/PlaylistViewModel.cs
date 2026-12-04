using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ALyricEase.Infrastructure;
using ALyricEase.Models;
using ALyricEase.Services;
using ALyricEase.Services.Auth;
using ALyricEase.Services.NetEase;
using ALyricEase.Services.QQMusic;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ALyricEase.ViewModels;

public enum QqLoginMethod
{
    Qr,
    Phone,
    Cookie,
}

/// <summary>网易云登录方式:扫码、手机验证码、官方客户端代理(Windows)与 MUSIC_U 粘贴并列。</summary>
public enum NetEaseLoginMethod
{
    Qr,
    Phone,
    Cookie,
    Proxy,
}

/// <summary>歌单 VM:MUSIC_U 粘贴登录 → 用户歌单 → 点开歌单看曲目(双击播放)。
/// 未登录显示登录卡片;已登录显示用户信息 + 歌单列表 + 选中歌单的曲目。
/// 登录对话框支持双音源切换:网易云(MUSIC_U)与 QQ 音乐(uin+qqmusic_key cookie,解锁 VIP 音质)。</summary>
public sealed partial class PlaylistViewModel : ViewModelBase
{
    private readonly ILogger<PlaylistViewModel> _logger;
    internal const int AggregateNetEaseBatchSize = 100;
    internal const int TrackDetailBatchSize = 100;
    internal const int AggregateQqPageSize = 300;
    /// <summary>QQ 歌单详情一页的条数(与 uniform_get_Dissinfo 的 song_num 粒度一致)。</summary>
    internal const int QqPlaylistPageSize = 300;
    private const int AggregateUiBatchSize = 50;

    /// <summary>诊断钩子(默认 null,零开销):离页捕获与返回恢复的各阶段耗时。
    /// 由探针挂载后才会创建 Stopwatch,生产路径不付任何成本。</summary>
    internal static Action<string>? RestoreTimingTrace;

    /// <summary>登录恢复完成后"自动打开我喜欢的音乐"的守卫(由 MainViewModel 注入):
    /// 返回 false 时跳过自动打开 —— 启动页改为用户页后,恢复流程不得把用户顶离用户页。</summary>
    public Func<bool>? AutoOpenFavoritesGuard { get; set; }

    private readonly NetEaseApiClient _api;
    private readonly QQMusicApiClient _qqApi;
    private readonly CookieStore _cookie;
    private readonly PlayerViewModel _player;
    private readonly MusicCacheService _musicCache;
    private bool _netEaseRestoredFromCache;
    private bool _qqRestoredFromCache;

    public PlaylistViewModel(
        NetEaseApiClient api,
        QQMusicApiClient qqApi,
        CookieStore cookie,
        PlayerViewModel player,
        MusicCacheService musicCache,
        ILogger<PlaylistViewModel>? logger = null)
    {
        _logger = logger ?? NullLogger<PlaylistViewModel>.Instance;
        _api = api;
        _qqApi = qqApi;
        _cookie = cookie;
        _player = player;
        _musicCache = musicCache;
        Filters = CollectionSortAndFilterViewModel.ForTracks("在歌单中搜索");
        Filters.FilterChanged += OnTrackFiltersChanged;
        RestoreCachedLibraries();
    }

    [ObservableProperty] private string _musicUInput = "";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string? _message;

    /// <summary>曲目列表为空时卡片中央的说明(隐私歌单/加载失败/真空歌单)。歌单页原本没有空态文案,
    /// 读不到歌与"这个歌单是空的"在界面上完全一样。</summary>
    [ObservableProperty] private string? _emptyTracksHint;
    [ObservableProperty] private bool _isLoggedIn;
    [ObservableProperty] private string _userName = "";
    [ObservableProperty] private string _avatarUrl = "";
    [ObservableProperty] private string _playlistTitle = "";
    [ObservableProperty] private PlaylistItemViewModel? _selectedPlaylist;
    [ObservableProperty] private SongItemViewModel? _selectedTrack;

    // ---- 登录对话框双音源 ----

    /// <summary>登录弹窗当前选中的音源页签:false=网易云(默认),true=QQ音乐。</summary>
    [ObservableProperty] private bool _isQQLoginTab;

    /// <summary>网易云登录方式:默认手机扫码;代理登录仅 Windows 可用。</summary>
    [ObservableProperty] private NetEaseLoginMethod _netEaseLoginMethod = NetEaseLoginMethod.Qr;

    /// <summary>网易云扫码登录:二维码图片、轮询状态与取消源。</summary>
    [ObservableProperty] private IImage? _netEaseQrImage;
    [ObservableProperty] private bool _isNetEaseQrLoginActive;
    [ObservableProperty] private string _netEaseQrStatus = "使用网易云音乐扫描二维码";
    private CancellationTokenSource? _netEaseQrLoginCancellation;

    /// <summary>网易云风控(-462)返回的行为验证页(st.music.163.com/encrypt-pages);
    /// UI 层订阅 <see cref="NetEaseCaptchaOpenRequested"/> 后用 WebView 打开,完成后重试扫码。</summary>
    [ObservableProperty] private string? _netEaseCaptchaUrl;

    /// <summary>打开验证页时要带给 WebView 的设备身份(deviceId/MUSIC_A),验证结果才会落在
    /// 主客户端这台"设备"上;为空表示不种 cookie。</summary>
    public IReadOnlyDictionary<string, string>? NetEaseCaptchaCookies { get; private set; }

    public event EventHandler? NetEaseCaptchaOpenRequested;

    private void RaiseNetEaseCaptchaOpenRequested()
        => NetEaseCaptchaOpenRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>网易云手机验证码登录输入与倒计时状态。</summary>
    [ObservableProperty] private string _netEasePhoneCountryCode = "86";
    [ObservableProperty] private string _netEasePhoneNumber = "";
    [ObservableProperty] private string _netEasePhoneCode = "";
    [ObservableProperty] private string _netEasePhoneStatus = "验证码将发送到你的手机";
    [ObservableProperty] private int _netEasePhoneCountdown;
    [ObservableProperty] private bool _isNetEasePhoneCodeSent;
    private CancellationTokenSource? _netEasePhoneOperationCancellation;
    private CancellationTokenSource? _netEasePhoneCountdownCancellation;

    /// <summary>官方客户端代理登录:代理是否在监听、监听端口与状态文案。</summary>
    [ObservableProperty] private bool _isNetEaseProxyLoginActive;
    [ObservableProperty] private int _netEaseProxyPort;
    [ObservableProperty] private string _netEaseProxyStatus = "在网易云音乐客户端中设置下方代理并登录";
    private NetEaseProxyLoginService? _netEaseProxyLogin;
    private Task _netEaseProxyShutdown = Task.CompletedTask;
    private int _netEaseProxyGeneration;

    public bool HasNetEaseQrImage => NetEaseQrImage is not null;
    public bool IsNetEaseQrMethod => NetEaseLoginMethod == NetEaseLoginMethod.Qr;
    public bool IsNetEasePhoneMethod => NetEaseLoginMethod == NetEaseLoginMethod.Phone;
    public bool IsNetEaseProxyMethod => NetEaseLoginMethod == NetEaseLoginMethod.Proxy;
    public bool IsNetEaseCookieMethod => NetEaseLoginMethod == NetEaseLoginMethod.Cookie;
    public string NetEasePhoneSendButtonText => NetEasePhoneCountdown > 0 ? $"{NetEasePhoneCountdown} 秒后重试" : "发送验证码";
    public bool CanSendNetEasePhoneCode => !IsBusy && NetEasePhoneCountdown == 0;
    public bool CanUseNetEaseProxyLogin => NetEaseProxyLoginService.IsSupported;
    /// <summary>代理端口框内容:IP 由相邻只读框固定显示 127.0.0.1,这里只出端口号,避免重复。</summary>
    public string NetEaseProxyAddress => NetEaseProxyPort > 0 ? NetEaseProxyPort.ToString() : "—";

    /// <summary>QQ音乐登录输入:y.qq.com 的整段完整 Cookie(客户端解析 uin/qqmusic_key 并原文保存;
    /// 账号接口依赖完整字段,精简两项过不了服务端校验)。</summary>
    [ObservableProperty] private string _qqCookieInput = "";

    /// <summary>QQ 登录方式。默认使用原生扫码，手机号验证码与浏览器 Cookie 作为并列入口。</summary>
    [ObservableProperty] private QqLoginMethod _qqLoginMethod;

    [ObservableProperty] private string _qqPhoneCountryCode = "86";
    [ObservableProperty] private string _qqPhoneNumber = "";
    [ObservableProperty] private string _qqPhoneCode = "";
    [ObservableProperty] private string _qqPhoneStatus = "验证码将发送到你的手机";
    [ObservableProperty] private int _qqPhoneCountdown;
    [ObservableProperty] private bool _isQqPhoneCodeSent;
    private CancellationTokenSource? _qqPhoneOperationCancellation;
    private CancellationTokenSource? _qqPhoneCountdownCancellation;

    /// <summary>QQ 音乐风控返回的安全验证页(腾讯防水墙 securityURL),UI 层订阅 <see cref="QqCaptchaOpenRequested"/> 后弹出验证窗口。</summary>
    [ObservableProperty] private string? _qqCaptchaUrl;

    /// <summary>触发于发送验证码被风控拦截(20276):桌面端应弹出验证窗口,无窗口平台回退系统浏览器。</summary>
    public event EventHandler? QqCaptchaOpenRequested;

    private void RaiseQqCaptchaOpenRequested() => QqCaptchaOpenRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>QQ 音乐客户端原生登录二维码与当前扫码状态。</summary>
    [ObservableProperty] private IImage? _qqQrImage;
    [ObservableProperty] private bool _isQqQrLoginActive;
    [ObservableProperty] private string _qqQrStatus = "使用手机 QQ 音乐扫描二维码";
    private CancellationTokenSource? _qqQrLoginCancellation;

    public bool HasQqQrImage => QqQrImage is not null;
    public bool IsQqQrLoginMethod => QqLoginMethod == QqLoginMethod.Qr;
    public bool IsQqPhoneLoginMethod => QqLoginMethod == QqLoginMethod.Phone;
    public bool IsQqCookieLoginMethod => QqLoginMethod == QqLoginMethod.Cookie;
    public string QqPhoneSendButtonText => QqPhoneCountdown > 0 ? $"{QqPhoneCountdown} 秒后重试" : "发送验证码";
    public bool CanSendQqPhoneCode => !IsBusy && QqPhoneCountdown == 0;

    partial void OnQqQrImageChanged(IImage? value) => OnPropertyChanged(nameof(HasQqQrImage));

    partial void OnNetEaseQrImageChanged(IImage? value) => OnPropertyChanged(nameof(HasNetEaseQrImage));

    partial void OnNetEasePhoneCountdownChanged(int value)
    {
        OnPropertyChanged(nameof(NetEasePhoneSendButtonText));
        OnPropertyChanged(nameof(CanSendNetEasePhoneCode));
    }

    partial void OnQqLoginMethodChanged(QqLoginMethod value)
    {
        OnPropertyChanged(nameof(IsQqQrLoginMethod));
        OnPropertyChanged(nameof(IsQqPhoneLoginMethod));
        OnPropertyChanged(nameof(IsQqCookieLoginMethod));
        Message = null;
        if (value != QqLoginMethod.Qr) CancelQqQrLogin();
        if (value != QqLoginMethod.Phone)
        {
            var operation = _qqPhoneOperationCancellation;
            _qqPhoneOperationCancellation = null;
            operation?.Cancel();
            IsBusy = false;
        }
    }

    partial void OnQqPhoneCountdownChanged(int value)
    {
        OnPropertyChanged(nameof(QqPhoneSendButtonText));
        OnPropertyChanged(nameof(CanSendQqPhoneCode));
    }

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSendQqPhoneCode));
        OnPropertyChanged(nameof(CanSendNetEasePhoneCode));
    }

    /// <summary>QQ音乐已登录(本地 cookie 有效;解锁 VIP/320k 播放)。</summary>
    [ObservableProperty] private bool _isQqLoggedIn;

    /// <summary>QQ 登录用户昵称(歌单详情页创建者显示用;拉歌单时顺带缓存)。</summary>
    [ObservableProperty] private string _qqUserName = "";

    /// <summary>歌单详情页 hero 显示的创建者:网易云歌单 = 网易云昵称,QQ 歌单 = QQ 昵称。</summary>
    [ObservableProperty] private string _creatorName = "";

    /// <summary>当前展示歌单的创建者用户 id(v6 接口返回;0 = 未知,QQ 歌单恒 0 —— 创建者是登录账号自己)。</summary>
    [ObservableProperty] private long _creatorId;

    /// <summary>创建者按钮可点:网易云歌单有创建者 id;QQ 仅"自己的歌单"(有资产目录 dirId,
    /// 创建者 = 登录账号)可跳 QQ 用户页 —— 搜索结果等他人歌单没有跳转协议入口,禁用。
    /// 聚合歌单恒可点:打开"选择成员歌单"窗口。</summary>
    public bool CanOpenCreator => IsAggregate
        || CreatorId > 0
        || (SelectedPlaylist?.Playlist is { Source: MusicSource.QQ } p && p.DirId != 0);

    partial void OnCreatorIdChanged(long value) => OnPropertyChanged(nameof(CanOpenCreator));

    /// <summary>创建者按钮 → 用户页:QQ 歌单走 QQ 用户页(自己),网易云按创建者 id 进他人主页。
    /// 经 MainViewModel 统一导航;无头/探针环境静默。</summary>
    [RelayCommand]
    private void OpenCreator()
    {
        try
        {
            var main = ServiceLocator.Get<MainViewModel>();
            if (IsAggregate && _currentAggregate is not null)
            {
                // 聚合歌单:创建者芯片 = "选择成员歌单"窗口(编辑模式,预勾现有成员)
                main.OpenEditAggregateDialogCommand.Execute(_currentAggregate);
                return;
            }
            if (SelectedPlaylist?.Playlist.Source == MusicSource.QQ)
                main.OpenQqUserCommand.Execute(null);
            else if (CreatorId > 0)
                main.OpenUserCommand.Execute(CreatorId);
        }
        catch { /* SelfTest/Headless 等无宿主环境 */ }
    }

    public bool IsNetEaseLoginTab => !IsQQLoginTab;
    partial void OnIsQQLoginTabChanged(bool value)
    {
        OnPropertyChanged(nameof(IsNetEaseLoginTab));
        if (!value)
        {
            CancelLoginActivities();
            return;
        }
        // 切到 QQ 页签时,网易云扫码/手机验证码/代理全部停止。
        CancelNetEaseQrLogin();
        CancelNetEasePhoneOperation();
        CancelNetEaseProxyLogin();
    }

    [RelayCommand] private void SelectNetEaseLoginTab() => IsQQLoginTab = false;

    [RelayCommand] private void SelectQQLoginTab() => IsQQLoginTab = true;

    [RelayCommand] private void SelectQqQrLoginMethod() => QqLoginMethod = QqLoginMethod.Qr;

    [RelayCommand] private void SelectQqPhoneLoginMethod() => QqLoginMethod = QqLoginMethod.Phone;

    [RelayCommand] private void SelectQqCookieLoginMethod() => QqLoginMethod = QqLoginMethod.Cookie;

    [RelayCommand] private void SelectNetEaseQrMethod() => NetEaseLoginMethod = NetEaseLoginMethod.Qr;

    [RelayCommand] private void SelectNetEasePhoneMethod() => NetEaseLoginMethod = NetEaseLoginMethod.Phone;

    [RelayCommand] private void SelectNetEaseProxyMethod() => NetEaseLoginMethod = NetEaseLoginMethod.Proxy;

    [RelayCommand] private void SelectNetEaseCookieMethod() => NetEaseLoginMethod = NetEaseLoginMethod.Cookie;

    partial void OnNetEaseLoginMethodChanged(NetEaseLoginMethod value)
    {
        OnPropertyChanged(nameof(IsNetEaseQrMethod));
        OnPropertyChanged(nameof(IsNetEasePhoneMethod));
        OnPropertyChanged(nameof(IsNetEaseProxyMethod));
        OnPropertyChanged(nameof(IsNetEaseCookieMethod));
        Message = null;
        if (value != NetEaseLoginMethod.Qr) CancelNetEaseQrLogin();
        if (value != NetEaseLoginMethod.Phone) CancelNetEasePhoneOperation();
        if (value != NetEaseLoginMethod.Proxy)
        {
            CancelNetEaseProxyLogin();
            return;
        }
        // 对齐 Cirrus 的体验:切到代理方式即自动起代理,端口立刻可见,
        // 不留"地址显示 — 还得再点一下启动"的空档。失败时按钮仍在,可手动重试。
        if (CanUseNetEaseProxyLogin && !IsNetEaseProxyLoginActive)
            _ = StartNetEaseProxyLoginAsync();
    }

    /// <summary>启动本地 MITM 代理开始监听官方客户端登录;端口与状态经属性呈现给引导 UI。</summary>
    [RelayCommand]
    private async Task StartNetEaseProxyLoginAsync()
    {
        if (!CanUseNetEaseProxyLogin || IsNetEaseProxyLoginActive) return;
        var generation = ++_netEaseProxyGeneration;
        IsNetEaseProxyLoginActive = true;
        NetEaseProxyStatus = "正在准备代理…";
        Message = null;
        try
        {
            // 原生代理使用共享运行时；等旧实例完成关闭，再启动新实例，避免快速重开互相干扰。
            await _netEaseProxyShutdown;
            if (generation != _netEaseProxyGeneration) return;
            IProgress<NetEaseProxyLoginUpdate> progress =
                new Progress<NetEaseProxyLoginUpdate>(update =>
                {
                    if (generation == _netEaseProxyGeneration) OnNetEaseProxyLoginUpdate(update);
                });
            _netEaseProxyLogin = new NetEaseProxyLoginService(_api);
            NetEaseProxyPort = _netEaseProxyLogin.Start(progress.Report);
            OnPropertyChanged(nameof(NetEaseProxyAddress));
        }
        catch (Exception ex)
        {
            if (generation != _netEaseProxyGeneration) return;
            CancelNetEaseProxyLogin();
            NetEaseProxyStatus = "代理启动失败";
            Message = $"代理登录启动失败:{ex.Message}";
        }
    }

    /// <summary>代理登录状态推进(Progress 已封送到 UI 线程)。
    /// Ready 时登录态已由服务持久化,这里复用粘贴登录的完整加载链路 —— IsLoggedIn 翻 true
    /// 后 AppShell 自动关闭登录弹窗,与 Cookie 登录同一出口。</summary>
    private void OnNetEaseProxyLoginUpdate(NetEaseProxyLoginUpdate update)
    {
        switch (update.Stage)
        {
            case NetEaseProxyLoginStage.Listening:
                IsNetEaseProxyLoginActive = true;
                NetEaseProxyStatus = "代理已就绪,请在网易云音乐客户端设置代理并登录";
                break;
            case NetEaseProxyLoginStage.Verifying:
                NetEaseProxyStatus = "已捕获登录凭证,正在验证…";
                break;
            case NetEaseProxyLoginStage.Ready:
                IsNetEaseProxyLoginActive = false;
                NetEaseProxyStatus = $"已登录:{update.Nickname}";
                break;
            case NetEaseProxyLoginStage.Rejected:
                NetEaseProxyStatus = "凭证验证未通过,继续等待客户端请求…";
                break;
        }
        if (update.Error is { } error)
            Message = update.Stage == NetEaseProxyLoginStage.Rejected
                ? $"捕获的凭证无效:{error}"
                : $"代理登录异常:{error}";
        if (update.Stage == NetEaseProxyLoginStage.Ready)
        {
            CompleteNetEaseProxyLogin();
            _ = LoadProfileAndPlaylistsAsync(); // 网络失败时此方法自己兜底提示,不吞登录态
        }
    }

    /// <summary>登录成功后收尾:停掉代理,提醒用户还原官方客户端的代理设置。</summary>
    private void CompleteNetEaseProxyLogin()
    {
        CancelNetEaseProxyLogin();
        NetEaseProxyStatus = "完成!请记得关闭网易云音乐客户端中的代理设置";
    }

    /// <summary>关闭弹层/切换登录方式时停止代理监听;再次启动会分配新端口。</summary>
    public void CancelNetEaseProxyLogin()
    {
        ++_netEaseProxyGeneration;
        var service = _netEaseProxyLogin;
        _netEaseProxyLogin = null;
        if (service is not null) _netEaseProxyShutdown = service.DisposeAsync().AsTask();
        IsNetEaseProxyLoginActive = false;
        NetEaseProxyPort = 0;
        OnPropertyChanged(nameof(NetEaseProxyAddress));
        NetEaseProxyStatus = "在网易云音乐客户端中设置下方代理并登录";
    }

    /// <summary>生成网易云登录二维码并轮询:803 授权后凭证已由 API 持久化并验证,
    /// 这里补登录态并复用既有歌单加载链路(失败由该链路统一提示)。</summary>
    [RelayCommand]
    private async Task StartNetEaseQrLoginAsync()
    {
        CancelNetEaseQrLogin();
        var cancellation = new CancellationTokenSource();
        _netEaseQrLoginCancellation = cancellation;
        IsNetEaseQrLoginActive = true;
        IsBusy = true;
        Message = null;
        NetEaseQrStatus = "正在生成登录二维码…";
        try
        {
            var session = await _api.CreateQrLoginAsync(cancellation.Token);
            if (!ReferenceEquals(_netEaseQrLoginCancellation, cancellation)) return;
            SetNetEaseQrImage(session.QrPng);
            NetEaseQrStatus = "请使用网易云音乐扫码并确认";

            while (true)
            {
                var status = await _api.CheckQrLoginAsync(session.Key, cancellation.Token);
                if (!ReferenceEquals(_netEaseQrLoginCancellation, cancellation)) return;
                switch (status.Stage)
                {
                    case NetEaseQrLoginStage.Waiting:
                        NetEaseQrStatus = "请使用网易云音乐扫码并确认";
                        break;
                    case NetEaseQrLoginStage.Scanned:
                        NetEaseQrStatus = "已扫码，请在手机上确认登录";
                        break;
                    case NetEaseQrLoginStage.Authorized:
                        NetEaseQrStatus = "登录成功";
                        ApplyNetEaseProfile(status.Profile);
                        _ = LoadProfileAndPlaylistsAsync();
                        return;
                    case NetEaseQrLoginStage.Expired:
                        NetEaseQrStatus = "二维码已过期，请点击重新获取";
                        return;
                }
                await Task.Delay(TimeSpan.FromSeconds(2), cancellation.Token);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // 关闭弹窗/切换方式属于正常取消。
        }
        catch (ApiException ex) when (ex.VerifyUrl is { Length: > 0 })
        {
            if (!ReferenceEquals(_netEaseQrLoginCancellation, cancellation)) return;
            NetEaseCaptchaUrl = ex.VerifyUrl;
            NetEaseCaptchaCookies = _api.GetCaptchaCookies();
            NetEaseQrStatus = "需要完成安全验证";
            Message = null;
            _logger.LogInformation("NetEase QR login requires captcha. Code={Code}", ex.Code);
            RaiseNetEaseCaptchaOpenRequested();
        }
        catch (ApiException ex)
        {
            if (!ReferenceEquals(_netEaseQrLoginCancellation, cancellation)) return;
            Message = DescribeNetEaseLoginError("扫码登录失败", ex);
            _logger.LogWarning("NetEase QR login failed. Code={Code}", ex.Code);
            NetEaseQrStatus = IsNetEaseRiskCode(ex.Code)
                ? "网易风控拦截:换网络重试,或改用 MUSIC_U 粘贴登录"
                : "二维码不可用，请点击重新获取";
        }
        catch (Exception ex)
        {
            if (!ReferenceEquals(_netEaseQrLoginCancellation, cancellation)) return;
            Message = $"网络连接失败：{ex.Message}";
            NetEaseQrStatus = "连接失败，请点击重新获取";
            _logger.LogWarning(ex, "NetEase QR login connection failed");
        }
        finally
        {
            if (ReferenceEquals(_netEaseQrLoginCancellation, cancellation))
            {
                _netEaseQrLoginCancellation = null;
                IsNetEaseQrLoginActive = false;
                IsBusy = false;
            }
            cancellation.Dispose();
        }
    }

    /// <summary>WebView 里完成行为验证后重新生成二维码(风控状态已解除)。</summary>
    [RelayCommand]
    private async Task RetryNetEaseQrAfterCaptchaAsync()
    {
        NetEaseCaptchaUrl = null;
        NetEaseCaptchaCookies = null;
        // 验证结果在服务端生效有几百毫秒延迟,立刻重试常常再吃一次 -462。
        await Task.Delay(700);
        await StartNetEaseQrLoginAsync();
    }

    private void SetNetEaseQrImage(byte[] png)
    {
        using var stream = new MemoryStream(png, writable: false);
        var next = new Bitmap(stream);
        var previous = NetEaseQrImage as IDisposable;
        NetEaseQrImage = next;
        previous?.Dispose();
    }

    /// <summary>关闭登录弹层/离开扫码方式时停止轮询并释放二维码。</summary>
    public void CancelNetEaseQrLogin()
    {
        var cancellation = _netEaseQrLoginCancellation;
        _netEaseQrLoginCancellation = null;
        cancellation?.Cancel();
        IsNetEaseQrLoginActive = false;
        IsBusy = false;
        (NetEaseQrImage as IDisposable)?.Dispose();
        NetEaseQrImage = null;
        NetEaseCaptchaUrl = null;
        NetEaseQrStatus = "使用网易云音乐扫描二维码";
    }

    [RelayCommand]
    private async Task SendNetEasePhoneCodeAsync()
    {
        if (!CanSendNetEasePhoneCode) return;
        var countryCode = NormalizeCountryCode(NetEasePhoneCountryCode);
        var phone = NormalizePhoneNumber(NetEasePhoneNumber);
        NetEasePhoneCountryCode = countryCode;
        NetEasePhoneNumber = phone;
        if (phone.Length == 0)
        {
            Message = "请输入手机号";
            return;
        }

        var cancellation = ReplaceNetEasePhoneOperation();
        IsBusy = true;
        Message = null;
        NetEasePhoneStatus = "正在安全发送验证码…";
        try
        {
            await _api.SendPhoneCodeAsync(phone, countryCode, cancellation.Token);
            if (!ReferenceEquals(_netEasePhoneOperationCancellation, cancellation)) return;
            IsNetEasePhoneCodeSent = true;
            NetEasePhoneStatus = $"验证码已发送至 +{countryCode} {MaskPhone(phone)}";
            StartNetEasePhoneCountdown();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (ApiException ex)
        {
            IsNetEasePhoneCodeSent = false;
            NetEasePhoneStatus = IsNetEaseRiskCode(ex.Code) ? "网易风控拦截" : "验证码发送失败";
            Message = DescribeNetEaseLoginError("验证码发送失败", ex);
            _logger.LogWarning("NetEase phone code send failed. Code={Code}", ex.Code);
        }
        catch (Exception ex)
        {
            IsNetEasePhoneCodeSent = false;
            NetEasePhoneStatus = "验证码发送失败";
            Message = $"网络连接失败：{ex.Message}";
            _logger.LogWarning(ex, "NetEase phone code send connection failed");
        }
        finally
        {
            if (ReferenceEquals(_netEasePhoneOperationCancellation, cancellation))
            {
                _netEasePhoneOperationCancellation = null;
                IsBusy = false;
            }
            cancellation.Dispose();
        }
    }

    [RelayCommand]
    private async Task LoginNetEasePhoneAsync()
    {
        var countryCode = NormalizeCountryCode(NetEasePhoneCountryCode);
        var phone = NormalizePhoneNumber(NetEasePhoneNumber);
        var code = NetEasePhoneCode.Trim();
        NetEasePhoneCountryCode = countryCode;
        NetEasePhoneNumber = phone;
        NetEasePhoneCode = code;
        if (phone.Length == 0)
        {
            Message = "请输入手机号";
            return;
        }
        if (code.Length is < 4 or > 8 || !code.All(char.IsDigit))
        {
            Message = "请输入短信中的验证码";
            return;
        }

        var cancellation = ReplaceNetEasePhoneOperation();
        IsBusy = true;
        Message = null;
        NetEasePhoneStatus = "正在验证并登录…";
        try
        {
            var profile = await _api.LoginWithPhoneCodeAsync(phone, countryCode, code, cancellation.Token);
            if (!ReferenceEquals(_netEasePhoneOperationCancellation, cancellation)) return;
            ApplyNetEaseProfile(profile);
            NetEasePhoneNumber = "";
            NetEasePhoneCode = "";
            IsNetEasePhoneCodeSent = false;
            NetEasePhoneStatus = "登录成功";
            _ = LoadProfileAndPlaylistsAsync();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (ApiException ex)
        {
            NetEasePhoneStatus = IsNetEaseRiskCode(ex.Code) ? "网易风控拦截" : "登录未完成";
            Message = DescribeNetEaseLoginError("手机号登录失败", ex);
            _logger.LogWarning("NetEase phone login failed. Code={Code}", ex.Code);
        }
        catch (Exception ex)
        {
            NetEasePhoneStatus = "登录未完成";
            Message = $"网络连接失败：{ex.Message}";
            _logger.LogWarning(ex, "NetEase phone login connection failed");
        }
        finally
        {
            if (ReferenceEquals(_netEasePhoneOperationCancellation, cancellation))
            {
                _netEasePhoneOperationCancellation = null;
                IsBusy = false;
            }
            cancellation.Dispose();
        }
    }

    /// <summary>扫码/手机验证码拿到资料后的公共收尾:立即翻登录态让弹窗自动关闭,歌单随后异步加载。</summary>
    private void ApplyNetEaseProfile(Models.Dtos.UserProfile? profile)
    {
        IsLoggedIn = true;
        _netEaseRestoredFromCache = false;
        if (profile is null) return;
        UserName = profile.Nickname;
        AvatarUrl = profile.AvatarUrl;
        _netEaseUserId = profile.UserId;
        RefreshPlayability();
        NotifyAccountChanged();
    }

    private CancellationTokenSource ReplaceNetEasePhoneOperation()
    {
        _netEasePhoneOperationCancellation?.Cancel();
        var next = new CancellationTokenSource();
        _netEasePhoneOperationCancellation = next;
        return next;
    }

    private void CancelNetEasePhoneOperation()
    {
        var operation = _netEasePhoneOperationCancellation;
        _netEasePhoneOperationCancellation = null;
        operation?.Cancel();
        _netEasePhoneCountdownCancellation?.Cancel();
        IsBusy = false;
    }

    /// <summary>网易按 IP/设备判定风险的登录返回码:-462 请完成验证操作;8821 提示切换登录方式或升级版本;
    /// -460/8810 网络环境风险。这类错误换代码解决不了,必须给用户可执行的兜底指引。</summary>
    private static bool IsNetEaseRiskCode(int code) => code is 8821 or 8810 or -460 or -462;

    private static string DescribeNetEaseLoginError(string prefix, ApiException ex)
    {
        var message = $"{prefix}({ex.Code}):{ex.Message}";
        return IsNetEaseRiskCode(ex.Code)
            ? $"{message}。网易风控拦截，可换网络（如手机热点）或稍后重试，也可改用 MUSIC_U 粘贴登录"
            : message;
    }

    private void StartNetEasePhoneCountdown() => _ = RunNetEasePhoneCountdownAsync();

    private async Task RunNetEasePhoneCountdownAsync()
    {
        _netEasePhoneCountdownCancellation?.Cancel();
        _netEasePhoneCountdownCancellation?.Dispose();
        var cancellation = new CancellationTokenSource();
        _netEasePhoneCountdownCancellation = cancellation;
        try
        {
            for (NetEasePhoneCountdown = 60; NetEasePhoneCountdown > 0; NetEasePhoneCountdown--)
                await Task.Delay(TimeSpan.FromSeconds(1), cancellation.Token);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_netEasePhoneCountdownCancellation, cancellation))
            {
                _netEasePhoneCountdownCancellation = null;
                NetEasePhoneCountdown = 0;
            }
            cancellation.Dispose();
        }
    }

    public bool ShowLogin => !IsLoggedIn;

    /// <summary>歌单详情页内容可见性:任一音源登录即可(只登 QQ 时网易云未登录也要能看 QQ 歌单)。</summary>
    public bool HasAnyLogin => IsLoggedIn || IsQqLoggedIn;

    /// <summary>本地是否存有任一音源的登录凭证(CookieStore 在构造函数同步读盘,构造期即可用)。
    /// 区别于 HasAnyLogin(异步恢复后的在线登录态):决定启动页 —— 有凭证走用户页(等异步恢复),
    /// 完全没有则启动即打开账号页+登录弹层。</summary>
    public bool HasStoredCredentials =>
        _cookie.MusicU is { Length: > 0 } || _cookie.QQCookieRaw is { Length: > 0 };

    /// <summary>本地是否存有网易云登录凭证(启动页选用户页音源用;与 HasStoredCredentials 同口径)。</summary>
    public bool HasNetEaseCredential => _cookie.MusicU is { Length: > 0 };

    /// <summary>登录后保留歌单页的“请选择”空态；未登录时只要从推荐/搜索打开了公共歌单也应显示详情。</summary>
    public bool ShowPlaylistContent => HasAnyLogin || SelectedPlaylist is not null;

    public ObservableCollection<PlaylistItemViewModel> Playlists { get; } = new();

    /// <summary>网易云里收藏的他人歌单(Subscribed=true):不进侧栏分组,「我的收藏」页消费。
    /// 离线恢复按缓存的写权限保持创建/收藏分组，在线刷新后校准。</summary>
    public ObservableCollection<PlaylistItemViewModel> NetEaseCollectedPlaylists { get; } = new();

    /// <summary>按 Subscribed 拆分网易云用户歌单:自己创建的进侧栏(Playlists),
    /// 收藏的他人歌单进「我的收藏」页。相同歌单原地更新，避免缓存转在线时重建封面。</summary>
    private void SplitNetEasePlaylists(System.Collections.Generic.IEnumerable<Models.Dtos.LegacyPlaylistItem> items)
    {
        var existing = Playlists.Concat(NetEaseCollectedPlaylists).ToDictionary(p => p.Id);
        var created = new List<PlaylistItemViewModel>();
        var collected = new List<PlaylistItemViewModel>();
        foreach (var item in items)
        {
            var pvm = new PlaylistItemViewModel(new Playlist
            {
                Id = item.Id,
                Name = item.Name,
                CoverUrl = item.CoverUrl,
                TrackCount = item.TrackCount,
                PlayCount = item.PlayCount,
                Source = MusicSource.NetEase,
                CanAddTracks = !item.Subscribed,
            })
            {
                CreatorName = item.Creator?.Nickname,
                CreatorId = item.Creator?.UserId ?? 0,
            };
            if (existing.TryGetValue(item.Id, out var retained))
            {
                retained.UpdateFrom(pvm);
                pvm = retained;
            }
            (item.Subscribed ? collected : created).Add(pvm);
        }
        CollectionSync.Apply(Playlists, created);
        CollectionSync.Apply(NetEaseCollectedPlaylists, collected);
        LibraryOverviewVersion++;
    }

    /// <summary>QQ 登录用户的歌单(侧边栏"QQ音乐"分组;一次全量拉取,失败静默可重试)。</summary>
    public ObservableCollection<PlaylistItemViewModel> QqPlaylists { get; } = new();

    [ObservableProperty] private string? _netEaseLibraryError;
    [ObservableProperty] private string? _qqLibraryError;

    /// <summary>一次资料库同步完成（含仅元数据/喜欢歌单身份变化），通知投影合并刷新。</summary>
    [ObservableProperty] private int _libraryOverviewVersion;

    /// <summary>把歌曲追加到选定歌单，按歌单音源路由至对应账号客户端。</summary>
    public Task AddSongToPlaylistAsync(Playlist playlist, Song song)
        => playlist.Source == MusicSource.QQ
            ? _qqApi.AddSongToPlaylistAsync(playlist, song)
            : _api.AddSongToPlaylistAsync(playlist, song);

    /// <summary>歌曲行菜单"从歌单中移除"(仅自己的歌单注入行,见 AttachRemoveCommandIfNeeded):
    /// 服务端删曲成功后原地摘行。行列表是 _trackIds 的前缀窗口,同步摘除 trackId 并回退 _materialized;
    /// 播放队列整体重建(懒队列持 _trackIds 同一引用,原地改会让缓存索引错位),
    /// 删除点之后的行原地改绑播放委托并重排序号 —— 不重建行容器,避免封面重载(同 ApplyFreshRows 口径)。</summary>
    /// <summary>本地音乐歌单"从歌单中移除":纯本地操作 —— 从 LocalTracks 摘路径并持久化,
    /// 行/队列同步摘除,删除点之后的行序号 -1(不重建行容器,避免封面重载)。</summary>
    private void RemoveLocalTrack(SongItemViewModel row)
    {
        var local = _currentLocalPlaylist!;
        var path = row.Song.LocalFilePath;
        var removed = local.Tracks.RemoveAll(candidate =>
            string.Equals(candidate, path, StringComparison.OrdinalIgnoreCase));
        if (removed == 0) return;

        var rowIndex = _allTrackRows.IndexOf(row);
        _allTrackRows.Remove(row);
        _queueSongs.Remove(row.Song);
        _known.Remove(row.Song.Id);
        for (var i = rowIndex; i < _allTrackRows.Count; i++)
            _allTrackRows[i].Renumber(i + 1);
        RefreshVisibleTracks();
        SelectedPlaylist?.UpdateTrackCount(_allTrackRows.Count);
        ServiceLocator.Get<MainViewModel>().AppState.Save();
    }

    [RelayCommand]
    private async Task RemoveSongFromPlaylistAsync(SongItemViewModel row)
    {
        if (SelectedPlaylist is null || !CanRemoveTracksNow) return;
        if (IsLocalPlaylist && _currentLocalPlaylist is not null)
        {
            RemoveLocalTrack(row);
            return;
        }
        var playlist = SelectedPlaylist.Playlist;
        try
        {
            if (playlist.Source == MusicSource.QQ)
                await _qqApi.RemoveSongFromPlaylistAsync(playlist, row.Song);
            else
                await _api.RemoveSongFromPlaylistAsync(playlist, row.Song);
        }
        catch (Exception ex) when (ex is ApiException || IsConnectivityFailure(ex))
        {
            Message = ex is ApiException { Code: NetEaseApiClient.ThrottledCode }
                ? "网易云限速中,请稍后再试"
                : $"移除失败:{ex.Message}";
            return;
        }

        var rowIndex = _allTrackRows.IndexOf(row);
        if (rowIndex < 0) return;
        _allTrackRows.RemoveAt(rowIndex);
        _queueSongs.Remove(row.Song);
        _known.Remove(row.Song.Id);
        if (rowIndex < _trackIds.Count && _trackIds[rowIndex] == row.Song.Id)
        {
            _trackIds.RemoveAt(rowIndex);
            if (rowIndex < _materialized) _materialized--;
        }
        if (_playbackQueue is not null)
            _playbackQueue = new IndexedSongQueue(_trackIds, _queueSongs, _api.GetSongsByIdsAsync);

        // 删除点之后的行:序号 -1,播放委托改绑到新队列/新下标(删除点之前的行下标未变,不用动)
        var lazyQueue = _playbackQueue;
        for (var i = rowIndex; i < _allTrackRows.Count; i++)
        {
            var remaining = _allTrackRows[i];
            remaining.Renumber(i + 1);
            if (lazyQueue is not null)
            {
                var queue = lazyQueue;
                var lazyIndex = i;
                remaining.RebindPlayback(
                    (candidate, _, _) => _player.PlayFromLazyList(
                        candidate, queue, lazyIndex, _queueSongs, PlaylistTitle),
                    null, PlaylistTitle);
            }
            else
            {
                remaining.RebindPlayback(
                    (candidate, _, source) => _player.PlayFromList(candidate, _queueSongs, source),
                    _queueSongs, PlaylistTitle);
            }
        }
        RefreshVisibleTracks();
        Message = $"已从「{playlist.Name}」移除「{row.Name}」";
    }

    private bool _qqPlaylistsLoaded;

    public RangeObservableCollection<SongItemViewModel> Tracks { get; } = new();

    private readonly List<SongItemViewModel> _allTrackRows = new();
    private Task? _loadAllForFilterTask;
    private double _pageScrollOffset;
    private double _pendingScrollRestoreOffset;

    /// <summary>递增即表示视图应在下一次布局后恢复滚动位置。</summary>
    [ObservableProperty] private int _scrollRestoreVersion;

    public CollectionSortAndFilterViewModel Filters { get; }

    /// <summary>登录态变化后重算各曲目行可播性(登录成会员后 VIP 歌曲行恢复可点)。</summary>
    public void RefreshPlayability()
    {
        foreach (var t in _allTrackRows) t.RefreshPlayability();
    }

    partial void OnIsLoggedInChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowLogin));
        OnPropertyChanged(nameof(HasAnyLogin));
        OnPropertyChanged(nameof(ShowPlaylistContent));
    }

    partial void OnIsQqLoggedInChanged(bool value)
    {
        OnPropertyChanged(nameof(HasAnyLogin));
        OnPropertyChanged(nameof(ShowPlaylistContent));
    }

    public bool CanShareCurrentPlaylist => SelectedPlaylist?.Id > 0;

    partial void OnSelectedPlaylistChanged(PlaylistItemViewModel? value)
    {
        OnPropertyChanged(nameof(ShowPlaylistContent));
        OnPropertyChanged(nameof(CanShareCurrentPlaylist));
        OnPropertyChanged(nameof(CanOpenCreator)); // 按钮可用性随当前歌单音源变化
    }

    /// <summary>进入页面时调用:恢复本地登录态(网易云拉资料,不阻塞 UI,失败静默),QQ 侧由 EnsureQqLoadedAsync 处理。</summary>
    /// <param name="forceCredentialCheck">用户主动刷新时为 true：即使内存里刚校验过，也让服务端重新确认
    /// 一次 QQ 凭据并按需续签（"刷新"应当包含"顺便确认我还登录着"）。</param>
    public async Task EnsureLibraryOverviewAsync(bool forceCredentialCheck = false)
    {
        await Task.WhenAll(EnsureQqLoadedAsync(forceCredentialCheck),
            (!IsLoggedIn || _netEaseRestoredFromCache) && _cookie.MusicU is { Length: > 0 }
                ? LoadProfileAndPlaylistsAsync() : Task.CompletedTask);
    }

    public async Task EnsureLoadedAsync()
    {
        await EnsureQqLoadedAsync();
        // QQ 单独登录且未选中歌单时,自动打开"我喜欢"——"我的收藏"页直出喜欢列表
        // (与网易云登录后自动打开"我喜欢的音乐"行为对齐;双登录时网易云分支优先)
        if (IsQqLoggedIn && !IsLoggedIn && SelectedPlaylist is null)
        {
            var liked = QqPlaylists.FirstOrDefault(p => p.Playlist.DirId == QQMusicApiClient.LikedDirId)
                        ?? QqPlaylists.FirstOrDefault(p => p.Playlist.Name == "我喜欢")
                        ?? QqPlaylists.FirstOrDefault();
            if (liked is not null)
                await OpenQqPlaylistAsync(liked);
        }
        if ((!IsLoggedIn || _netEaseRestoredFromCache) && _cookie.MusicU is not null)
            await LoadProfileAndPlaylistsAsync();
    }

    /// <summary>恢复 QQ 登录态时先让服务端验证凭证；过期则由客户端最多刷新一次并持久化，
    /// 验证通过后才呈现已登录并拉取用户歌单。</summary>
    /// <param name="force">用户点了刷新：不做"内存里已验证过"的短路，强制与服务端对一次。</param>
    public async Task EnsureQqLoadedAsync(bool force = false)
    {
        QqLibraryError = null;
        if ((force || !IsQqLoggedIn || _qqRestoredFromCache) && _cookie.QQCookieRaw is { Length: > 0 })
        {
            try
            {
                await _qqApi.EnsureCredentialValidAsync(force: force);
                IsQqLoggedIn = true;
                _qqRestoredFromCache = false;
            }
            catch (ApiException ex) when (QQMusicApiClient.RequiresFreshLogin(ex.Code))
            {
                _logger.LogWarning("QQ login expired. Code={Code}", ex.Code);
                // 1000 这类通用失败码只提示不删档：凭据里的 refresh_key 是唯一能自愈的东西。
                if (QQMusicApiClient.ShouldDiscardCredential(ex.Code)) _qqApi.ClearCookie();
                IsQqLoggedIn = false;
                QqLibraryError = "QQ 音乐登录已失效，请重新登录。";
                return;
            }
            catch (ApiException ex)
            {
                _logger.LogWarning(ex, "QQ login restoration failed");
                QqLibraryError = "QQ 音乐暂时无法同步，请稍后刷新。";
                // 网络/服务端瞬时异常保留本地 Cookie 与离线快照，下次进入再验证。
                return;
            }
            catch (Exception ex) when (IsConnectivityFailure(ex))
            {
                _logger.LogWarning(ex, "QQ login restoration connection failed");
                QqLibraryError = "QQ 音乐暂时无法连接，请检查网络后刷新。";
                // HttpClient 在完全断网时不会包装成 ApiException；保留已恢复的离线账号。
                return;
            }
        }
        if (!IsQqLoggedIn || _qqPlaylistsLoaded) return;
        await LoadQqPlaylistsAsync();
    }

    /// <summary>拉取 QQ 用户歌单填入 QqPlaylists(一次全量),昵称一并缓存。失败静默且不标记已加载。</summary>
    private async Task LoadQqPlaylistsAsync()
    {
        QqLibraryError = null;
        try
        {
            var profile = await _qqApi.GetUserProfileAsync();
            QqUserName = profile.Nickname;
            var playlists = await _qqApi.GetUserPlaylistsAsync();
            ApplyQqPlaylists(playlists);
            _qqPlaylistsLoaded = true;
            _qqRestoredFromCache = false;
            await _musicCache.CachePlaylistListAsync(MusicSource.QQ, QqUserName, playlists);
        }
        catch (Exception ex) when (ex is ApiException || IsConnectivityFailure(ex))
        {
            // Cookie 失效/网络失败:分组保持空,下次进入或重启重试
            _logger.LogWarning(ex, "QQ library synchronization failed");
            QqLibraryError = "QQ 音乐歌单同步失败，已保留现有歌单。请稍后刷新。";
        }
    }

    private void ApplyQqPlaylists(IReadOnlyList<Playlist> playlists)
    {
        var existing = QqPlaylists.ToDictionary(p => (p.Id, p.Playlist.DirId));
        var updated = playlists.Select(p =>
        {
            var fresh = new PlaylistItemViewModel(p);
            if (!existing.TryGetValue((p.Id, p.DirId), out var retained)) return fresh;
            retained.UpdateFrom(fresh);
            return retained;
        }).ToList();
        CollectionSync.Apply(QqPlaylists, updated);
        LibraryOverviewVersion++;
    }

    [RelayCommand]
    private async Task LoginAsync()
    {
        if (IsQQLoginTab)
        {
            await LoginQQAsync();
            return;
        }
        var raw = MusicUInput.Trim();
        if (raw.Length == 0) { Message = "请粘贴 MUSIC_U cookie"; return; }

        IsBusy = true;
        Message = null;
        try
        {
            _api.SetMusicUCookie(raw); // 解析并持久化(容错:容忍贴整段 cookie)
            await LoadProfileAndPlaylistsAsync();
            MusicUInput = "";
        }
        catch (ApiException ex)
        {
            Message = $"登录失败:{ex.Message}";
            _logger.LogWarning(ex, "NetEase login failed");
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>QQ音乐 Cookie 登录:粘贴 y.qq.com 的整段完整 Cookie(含 uin/qqmusic_key/p_skey 等)。
    /// 本地解析通过后立即调一次服务端资料接口验证 —— 现网对不完整/失效的 Cookie 会"静默保存成登录态",
    /// 不验证会出现 UI 已登录而账号接口全 401 型假象;验证失败回滚本地与持久化 Cookie。
    /// AppShell 监听 IsQqLoggedIn 自动关弹窗。</summary>
    private async Task LoginQQAsync()
    {
        var raw = QqCookieInput.Trim();
        if (raw.Length == 0) { Message = "请粘贴 y.qq.com 的整段 Cookie"; return; }

        IsBusy = true;
        Message = null;
        try
        {
            _qqApi.SetCookie(raw);
            await _qqApi.EnsureCredentialValidAsync();
            var profile = await _qqApi.GetUserProfileAsync();
            IsQqLoggedIn = true;
            QqUserName = profile.Nickname;
            NotifyAccountChanged(); // 换号后播放条红心按新账号重判
            _ = LoadQqPlaylistsAsync(); // 侧边栏"QQ音乐"分组随后出现(MainViewModel 监听集合变化)
            QqCookieInput = "";
        }
        catch (ApiException ex)
        {
            _qqApi.ClearCookie(); // 服务端不认:不留半残登录态(内存 + 存档一并清)
            _logger.LogWarning(ex, "QQ cookie login failed");
            IsQqLoggedIn = false;
            Message = $"登录失败:{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task SendQqPhoneCodeAsync()
    {
        if (!CanSendQqPhoneCode) return;
        var countryCode = NormalizeCountryCode(QqPhoneCountryCode);
        var phone = NormalizePhoneNumber(QqPhoneNumber);
        QqPhoneCountryCode = countryCode;
        QqPhoneNumber = phone;

        var cancellation = ReplaceQqPhoneOperation();
        IsBusy = true;
        Message = null;
        QqPhoneStatus = "正在安全发送验证码…";
        try
        {
            var result = await _qqApi.SendPhoneCodeAsync(phone, countryCode, cancellation.Token);
            if (!ReferenceEquals(_qqPhoneOperationCancellation, cancellation)) return;
            switch (result.Stage)
            {
                case QQMusicPhoneCodeStage.Sent:
                    IsQqPhoneCodeSent = true;
                    QqPhoneStatus = $"验证码已发送至 +{countryCode} {MaskPhone(phone)}";
                    StartQqPhoneCountdown();
                    break;
                case QQMusicPhoneCodeStage.CaptchaRequired:
                    IsQqPhoneCodeSent = false;
                    if (!string.IsNullOrEmpty(result.SecurityUrl))
                    {
                        QqCaptchaUrl = result.SecurityUrl;
                        QqPhoneStatus = "触发了安全验证，请在弹出的验证窗口中完成滑块";
                        Message = null;
                        RaiseQqCaptchaOpenRequested();
                    }
                    else
                    {
                        QqPhoneStatus = "当前号码触发了安全验证，请改用扫码登录";
                        Message = "QQ 音乐要求额外安全验证，手机客户端扫码登录更稳妥。";
                    }
                    break;
                case QQMusicPhoneCodeStage.FrequencyLimited:
                    IsQqPhoneCodeSent = false;
                    QqPhoneStatus = "请求过于频繁，请稍后再试";
                    Message = "验证码发送次数受限，请稍后重试或改用扫码登录。";
                    break;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (ApiException ex)
        {
            QqPhoneStatus = "验证码发送失败";
            Message = ex.Message;
        }
        catch (Exception ex)
        {
            QqPhoneStatus = "验证码发送失败";
            Message = $"网络连接失败：{ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_qqPhoneOperationCancellation, cancellation))
            {
                _qqPhoneOperationCancellation = null;
                IsBusy = false;
            }
            cancellation.Dispose();
        }
    }

    [RelayCommand]
    private async Task LoginQqPhoneAsync()
    {
        var countryCode = NormalizeCountryCode(QqPhoneCountryCode);
        var phone = NormalizePhoneNumber(QqPhoneNumber);
        var code = QqPhoneCode.Trim();
        QqPhoneCountryCode = countryCode;
        QqPhoneNumber = phone;
        QqPhoneCode = code;
        if (code.Length is < 4 or > 8 || !code.All(char.IsDigit))
        {
            Message = "请输入短信中的验证码";
            return;
        }

        var cancellation = ReplaceQqPhoneOperation();
        IsBusy = true;
        Message = null;
        QqPhoneStatus = "正在验证并登录…";
        try
        {
            var credential = await _qqApi.LoginWithPhoneCodeAsync(phone, countryCode, code, cancellation.Token);
            if (!ReferenceEquals(_qqPhoneOperationCancellation, cancellation)) return;
            QqUserName = credential.Nickname.Length > 0 ? credential.Nickname : $"QQ {credential.MusicId}";
            IsQqLoggedIn = true;
            _qqPlaylistsLoaded = false;
            RefreshPlayability();
            QqPhoneNumber = "";
            QqPhoneCode = "";
            QqPhoneStatus = "登录成功";
            _ = LoadQqPlaylistsAsync();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (ApiException ex)
        {
            QqPhoneStatus = "登录未完成";
            Message = ex.Message;
        }
        catch (Exception ex)
        {
            QqPhoneStatus = "登录未完成";
            Message = $"网络连接失败：{ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_qqPhoneOperationCancellation, cancellation))
            {
                _qqPhoneOperationCancellation = null;
                IsBusy = false;
            }
            cancellation.Dispose();
        }
    }

    private CancellationTokenSource ReplaceQqPhoneOperation()
    {
        _qqPhoneOperationCancellation?.Cancel();
        var next = new CancellationTokenSource();
        _qqPhoneOperationCancellation = next;
        return next;
    }

    private void StartQqPhoneCountdown() => _ = RunQqPhoneCountdownAsync();

    private async Task RunQqPhoneCountdownAsync()
    {
        _qqPhoneCountdownCancellation?.Cancel();
        _qqPhoneCountdownCancellation?.Dispose();
        var cancellation = new CancellationTokenSource();
        _qqPhoneCountdownCancellation = cancellation;
        try
        {
            for (QqPhoneCountdown = 60; QqPhoneCountdown > 0; QqPhoneCountdown--)
                await Task.Delay(TimeSpan.FromSeconds(1), cancellation.Token);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_qqPhoneCountdownCancellation, cancellation))
            {
                _qqPhoneCountdownCancellation = null;
                QqPhoneCountdown = 0;
            }
            cancellation.Dispose();
        }
    }

    private static string NormalizeCountryCode(string value) => value.Trim().TrimStart('+');

    private static string NormalizePhoneNumber(string value)
        => new(value.Where(char.IsDigit).ToArray());

    private static string MaskPhone(string phone)
        => phone.Length >= 7 ? $"{phone[..3]}****{phone[^4..]}" : phone;

    /// <summary>创建 QQ 音乐客户端二维码，持续监听扫码/确认事件，成功后落入现有登录态。</summary>
    [RelayCommand]
    private async Task StartQqQrLoginAsync()
    {
        CancelQqQrLogin();
        var cancellation = new CancellationTokenSource();
        _qqQrLoginCancellation = cancellation;
        IsQqQrLoginActive = true;
        IsBusy = true;
        Message = null;
        QqQrStatus = "正在准备安全登录环境…";
        try
        {
            var progress = new Progress<QQMusicQrLoginUpdate>(update =>
            {
                if (!ReferenceEquals(_qqQrLoginCancellation, cancellation)) return;
                if (update.QrPng is { Length: > 0 }) SetQqQrImage(update.QrPng);
                QqQrStatus = update.Stage switch
                {
                    QQMusicQrLoginStage.Preparing => "正在准备安全登录环境…",
                    QQMusicQrLoginStage.Waiting => "请使用手机 QQ 音乐扫码并确认",
                    QQMusicQrLoginStage.Scanned => "已扫码，请在手机上确认登录",
                    QQMusicQrLoginStage.Exchanging => "已确认，正在获取账号凭证…",
                    _ => QqQrStatus,
                };
            });
            var credential = await _qqApi.LoginWithQrAsync(progress, cancellation.Token);
            if (!ReferenceEquals(_qqQrLoginCancellation, cancellation)) return;
            QqUserName = credential.Nickname.Length > 0 ? credential.Nickname : $"QQ {credential.MusicId}";
            IsQqLoggedIn = true;
            _qqPlaylistsLoaded = false;
            RefreshPlayability();
            _ = LoadQqPlaylistsAsync();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // 用户关闭弹窗或切换页签，属于正常取消。
        }
        catch (ApiException ex)
        {
            if (ReferenceEquals(_qqQrLoginCancellation, cancellation))
            {
                Message = $"扫码登录失败:{ex.Message}";
                _logger.LogWarning(ex, "QQ QR login failed");
                QqQrStatus = "二维码不可用，请点击重新获取";
            }
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_qqQrLoginCancellation, cancellation))
            {
                Message = $"扫码登录失败:{ex.Message}";
                QqQrStatus = "连接失败，请点击重新获取";
                _logger.LogWarning(ex, "QQ QR login connection failed");
            }
        }
        finally
        {
            if (ReferenceEquals(_qqQrLoginCancellation, cancellation))
            {
                _qqQrLoginCancellation = null;
                IsQqQrLoginActive = false;
                IsBusy = false;
            }
            cancellation.Dispose();
        }
    }

    private void SetQqQrImage(byte[] png)
    {
        using var stream = new MemoryStream(png, writable: false);
        var next = new Bitmap(stream);
        var previous = QqQrImage as IDisposable;
        QqQrImage = next;
        previous?.Dispose();
    }

    /// <summary>关闭登录弹层/离开 QQ 页签时释放 MQTT 连接；再次打开会生成新二维码。</summary>
    public void CancelQqQrLogin()
    {
        var cancellation = _qqQrLoginCancellation;
        _qqQrLoginCancellation = null;
        cancellation?.Cancel();
        IsQqQrLoginActive = false;
        IsBusy = false;
        (QqQrImage as IDisposable)?.Dispose();
        QqQrImage = null;
        QqQrStatus = "使用手机 QQ 音乐扫描二维码";
    }

    public void CancelLoginActivities()
    {
        CancelQqQrLogin();
        CancelNetEaseQrLogin();
        CancelNetEaseProxyLogin();
        CancelNetEasePhoneOperation();
        NetEasePhoneNumber = "";
        NetEasePhoneCode = "";
        IsNetEasePhoneCodeSent = false;
        NetEasePhoneStatus = "验证码将发送到你的手机";
        var operation = _qqPhoneOperationCancellation;
        _qqPhoneOperationCancellation = null;
        operation?.Cancel();
        _qqPhoneCountdownCancellation?.Cancel();
        QqPhoneNumber = "";
        QqPhoneCode = "";
        IsQqPhoneCodeSent = false;
        QqCaptchaUrl = null;
        QqPhoneStatus = "验证码将发送到你的手机";
        IsBusy = false;
    }

    [RelayCommand]
    public void LogoutNetEase()
    {
        _api.ClearCookie();
        NetEaseLibraryError = null;
        IsLoggedIn = false;
        UserName = "";
        AvatarUrl = "";
        Playlists.Clear();
        NetEaseCollectedPlaylists.Clear();
        if (SelectedPlaylist?.Playlist.Source == MusicSource.NetEase)
            ClearCurrentPlaylistContent();
        NotifyAccountChanged();
    }

    /// <summary>登录/登出后让播放器重新判定当前曲红心。
    /// 红心状态是按账号缓存的,而播放条不属于任何页面、不随页面重载刷新 —— 不通知就会显示旧账号的红心。</summary>
    private static void NotifyAccountChanged()
    {
        try { ServiceLocator.Get<PlayerViewModel>().RefreshCurrentLiked(); }
        catch { /* 宿主未初始化(探针/自检环境):忽略 */ }
    }

    [RelayCommand]
    public void LogoutQq()
    {
        _qqApi.ClearCookie();
        QqLibraryError = null;
        IsQqLoggedIn = false;
        QqUserName = "";
        QqPlaylists.Clear();
        _qqPlaylistsLoaded = false;
        if (SelectedPlaylist?.Playlist.Source == MusicSource.QQ)
            ClearCurrentPlaylistContent();
        NotifyAccountChanged();
    }

    /// <summary>兼容旧入口：同时退出两个平台。</summary>
    [RelayCommand]
    public void Logout()
    {
        CancelLoginActivities();
        _loadGeneration++;
        _loadCancellation?.Cancel();
        _loadCancellation?.Dispose();
        _loadCancellation = null;
        IsLoadingMore = false;
        LogoutNetEase();
        LogoutQq();
        PlaylistTitle = "";
        CreatorName = "";
        ClearCurrentPlaylistContent();
    }

    private void ClearCurrentPlaylistContent()
    {
        PlaylistTitle = "";
        CreatorName = "";
        CreatorId = 0;
        SelectedPlaylist = null;
        ClearTrackRows();
        Filters.Reset();
        _trackIds = new List<long>();
        _known.Clear();
        _queueSongs.Clear();
        _playbackQueue = null;
        _aggregatePlaybackQueue = null;
        _aggregateLoad = null;
        _materialized = 0;
        _isCloud = false;
        _currentAggregate = null;
        IsAggregate = false;
        IsLocalPlaylist = false;
    }

    // 增量加载状态:trackIds 是全量权威顺序;仅已解析的歌曲会物化进 Tracks。
    private List<long> _trackIds = new();
    private readonly Dictionary<long, Song> _known = new();
    // 当前页已物化歌曲窗口：供“接下来播放”直接展示；完整的随机/顺序范围由 _playbackQueue
    // 保存轻量 trackId/成员分页描述，命中未显示下标时再解析 Song。
    private readonly List<Song> _queueSongs = new();
    private ILazySongQueue? _playbackQueue;
    private AggregateSongQueue? _aggregatePlaybackQueue;
    private int _materialized;          // 已物化进 Tracks 的曲目数(按 trackIds 顺序)
    [ObservableProperty] private bool _isLoadingMore;

    /// <summary>QQ 歌单的分页游标(网易云那套 _trackIds/_materialized 只在"已知全量 id"时成立;
    /// QQ 没有全量 id 协议,只能按 song_begin 逐页取)。null = 当前页不是 QQ 歌单/已拉完。</summary>
    private QqPlaylistPaging? _qqPaging;
    /// <summary>QQ 补页的单飞任务:打开时的首屏之后与滚动到底共用,避免重复请求同一页。</summary>
    private Task? _qqPagingTask;

    private sealed class QqPlaylistPaging
    {
        public required long PlaylistId { get; init; }
        public required int TotalCount { get; init; }
        public int NextBegin { get; set; }
        public bool HasMore { get; set; }
    }

    /// <summary>补页指示条文案:正常"正在加载更多歌曲…",命中网易云账号限速(405)时改为退避提示。</summary>
    [ObservableProperty] private string _loadingMoreText = "正在加载更多歌曲…";
    private int _loadGeneration;        // 打开新歌单时自增,使旧歌单的加载失效
    private CancellationTokenSource? _loadCancellation;
    private bool _isCloud;              // 当前展示的是音乐云盘(而非用户歌单)
    private long _netEaseUserId;        // 登录网易云账号的用户 id(云盘页创建者芯片跳自己主页用)

    private sealed class AggregateLoadState
    {
        public required IReadOnlyList<AggregatePlaylistMember> Members { get; init; }
        public int MemberIndex { get; set; }
        public IReadOnlyList<long>? NetEaseTrackIds { get; set; }
        public Dictionary<long, Song> NetEaseKnown { get; } = new();
        public int NetEaseCursor { get; set; }
        public int QqBegin { get; set; }
        public int FailedCount { get; set; }
        public bool CoverSet { get; set; }
        public bool HasMore => MemberIndex < Members.Count;

        public void AdvanceMember()
        {
            MemberIndex++;
            NetEaseTrackIds = null;
            NetEaseKnown.Clear();
            NetEaseCursor = 0;
            QqBegin = 0;
        }
    }

    private sealed record AggregateSongBatch(MusicSource Source, int MemberIndex, IReadOnlyList<Song> Songs);
    private AggregateLoadState? _aggregateLoad;

    /// <summary>聚合歌单打开时按成员歌单曲数加总的预估总数(成员元数据自带 trackCount,接口即得)。
    /// 仅为"一进页面即显示总数"的估计值——成员曲数漂移/成员拉取失败都会造成偏差,
    /// 全部成员拉完后清零,改显实际行数。0 = 无预估(非聚合页/已拉完)。</summary>
    private int _aggregateEstimatedTotal;

    /// <summary>聚合歌单的成员离线缓存预填(成员序号 → 预建行):让首屏不用等网络,
    /// 与直接打开平台歌单的"缓存秒开 + 静默刷新"同款体验。网络批次按成员整段替换
    /// (AppendAggregateBatchAsync),全部成员拉完后列表 = 纯网络行。</summary>
    private List<(int MemberIndex, List<SongItemViewModel> Rows)>? _aggregateCachePrefill;

    /// <summary>本次聚合打开已从网络拉到的行(仅缓存预填激活时维护):
    /// 显示列表 = 网络行 + 尚未被网络覆盖的成员预填行;网络行序号(懒队列 Remember 键)按它计。</summary>
    private readonly List<SongItemViewModel> _aggregateNetworkRows = new();

    /// <summary>当前展示的本地音乐歌单(null = 非本地歌单页)。齿轮设置按钮按它显隐。</summary>
    private Models.LocalPlaylist? _currentLocalPlaylist;

    /// <summary>当前展示的本地音乐歌单(null = 非本地歌单页)。</summary>
    public Models.LocalPlaylist? CurrentLocalPlaylist => _currentLocalPlaylist;

    /// <summary>当前展示的聚合歌单(null = 非聚合页)。齿轮设置按钮按它显隐/定位。</summary>
    private Models.AggregatePlaylist? _currentAggregate;

    /// <summary>当前页是否为聚合歌单(驱动右上角齿轮设置按钮显隐)。</summary>
    [ObservableProperty] private bool _isAggregate;

    /// <summary>当前页是否为本地音乐歌单(驱动"导入歌曲/导入文件夹"按钮与设置齿轮显隐)。</summary>
    [ObservableProperty] private bool _isLocalPlaylist;

    /// <summary>心动模式占位按钮显隐:平台歌单页显示(待接入),聚合页与本地歌单页都不显示。</summary>
    public bool ShowHeartbeatButton => !IsAggregate && !IsLocalPlaylist;

    /// <summary>创建者芯片提示:聚合页 = 选择成员歌单,其余 = 打开用户页。</summary>
    public string CreatorToolTip => IsAggregate ? "选择成员歌单" : "打开用户页";

    partial void OnIsAggregateChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowHeartbeatButton));
        OnPropertyChanged(nameof(CanOpenCreator));
        OnPropertyChanged(nameof(CreatorToolTip));
    }

    partial void OnIsLocalPlaylistChanged(bool value) => OnPropertyChanged(nameof(ShowHeartbeatButton));

    /// <summary>当前展示的聚合歌单(供设置弹窗引用;null = 非聚合页)。</summary>
    public Models.AggregatePlaylist? CurrentAggregate => _currentAggregate;

    /// <summary>聚合歌单页右上角齿轮:打开排列顺序设置弹窗(经宿主 MainViewModel 弹窗状态)。</summary>
    [RelayCommand]
    private void OpenAggregateSettings()
    {
        if (_currentAggregate is null) return;
        try { ServiceLocator.Get<MainViewModel>().OpenAggregateSettingsCommand.Execute(_currentAggregate); }
        catch { /* SelfTest/Headless 等无宿主环境 */ }
    }

    /// <summary>开始新的详情页加载并取消旧页面仍在进行的 HTTP 请求。</summary>
    private (int Generation, CancellationToken Token) BeginLoad()
    {
        _loadCancellation?.Cancel();
        _loadCancellation?.Dispose();
        _loadCancellation = new CancellationTokenSource();
        // 旧代次的 finally 不会再改新页面状态，必须在这里解除它持有的单飞标记。
        IsLoadingMore = false;
        _pageScrollOffset = 0;
        _aggregateEstimatedTotal = 0;
        _aggregateCachePrefill = null;
        _aggregateNetworkRows.Clear();
        return (++_loadGeneration, _loadCancellation.Token);
    }

    /// <summary>页面离开时停止当前网络与增量任务；导航恢复对应入口时会建立新的加载代次。</summary>
    public void CancelCurrentLoad()
    {
        _loadGeneration++;
        _loadCancellation?.Cancel();
        _loadCancellation?.Dispose();
        _loadCancellation = null;
        _isCloud = false;
        IsBusy = false;
        IsLoadingMore = false;
    }

    /// <summary>由 PlaylistView 记录当前位置；只保存一个 double，不持有视图或容器。</summary>
    internal void UpdatePageScrollOffset(double offset)
        => _pageScrollOffset = double.IsFinite(offset) ? Math.Max(0, offset) : 0;

    internal bool TryGetPendingScrollRestore(
        int appliedVersion, out int version, out double offset)
    {
        version = ScrollRestoreVersion;
        offset = _pendingScrollRestoreOffset;
        return version > 0 && version != appliedVersion;
    }

    /// <summary>导航前冻结重数据到磁盘并立即断开页面引用；返回历史仅保留本方法返回的小对象。</summary>
    internal PlaylistNavigationSnapshot? CaptureAndReleaseNavigationSnapshot()
    {
        var watch = RestoreTimingTrace is null ? null : System.Diagnostics.Stopwatch.StartNew();
        void Mark(string stage) =>
            RestoreTimingTrace?.Invoke($"[歌单计时] {stage}: {watch!.ElapsedMilliseconds}ms");

        if (SelectedPlaylist is null)
        {
            ReleaseCurrentPageData();
            return null;
        }

        var kind = _isCloud
            ? PlaylistPageKind.Cloud
            : IsAggregate
                ? PlaylistPageKind.Aggregate
                : SelectedPlaylist.Playlist.Source == MusicSource.QQ
                    ? PlaylistPageKind.Qq
                    : PlaylistPageKind.NetEase;
        var wasBusy = IsBusy;
        CancelCurrentLoad();
        var cacheKey = Guid.NewGuid().ToString("N");
        var snapshot = new PlaylistNavigationSnapshot(
            cacheKey,
            kind,
            CopyCurrentHeader(SelectedPlaylist),
            _currentAggregate,
            PlaylistTitle,
            CreatorName,
            Filters.SelectedSortIndex,
            Filters.SearchText,
            Filters.IsExpanded,
            _pageScrollOffset,
            CreatorId: CreatorId);

        var queued = new HashSet<Song>(_queueSongs);
        var tracks = _allTrackRows.Select(row => new NavigationPageCacheTrack(
            row.Song,
            row.IsPlayable,
            queued.Contains(row.Song),
            row.Song.IsPlaybackUnavailable,
            row.Song.PreferCachedPlayback,
            row.SourcePlaylist,
            row.SourceLocalPlaylist)).ToList();
        Mark($"构建导航快照(rows={tracks.Count})");
        var aggregateState = _aggregateLoad is null
            ? null
            : new AggregatePageCacheState(
                _aggregateLoad.MemberIndex,
                _aggregateLoad.NetEaseTrackIds?.ToArray(),
                _aggregateLoad.NetEaseKnown.Values.ToList(),
                _aggregateLoad.NetEaseCursor,
                _aggregateLoad.QqBegin,
                _aggregateLoad.FailedCount,
                _aggregateLoad.CoverSet);
        var qqPagingState = _qqPaging is { HasMore: true } qq
            ? new QqPlaylistPageCacheState(qq.PlaylistId, qq.NextBegin, qq.TotalCount, qq.HasMore)
            : null;
        // 尚未拿到首批内容时不保存“空的加载中页面”，返回时让缺失快照自然触发网络回退。
        // 云盘没有独立续页游标，只有完整加载结束后才可安全快照。
        if ((tracks.Count > 0 || !wasBusy) && (kind != PlaylistPageKind.Cloud || !wasBusy))
            _ = _musicCache.CachePlaylistPageSnapshotAsync(
                cacheKey,
                new PlaylistPageCacheData(
                    tracks, _trackIds.ToArray(), _materialized, aggregateState, qqPagingState));

        Mark("驻留内存快照");
        ReleaseCurrentPageData();
        Mark("释放页面数据");
        return snapshot;
    }

    /// <summary>后退离开且不需要前进历史时直接释放，不驻留无消费者的快照。</summary>
    internal void ReleaseCurrentPageData()
    {
        CancelCurrentLoad();
        ClearTrackRows();
        SelectedTrack = null;
        _trackIds = [];
        _known.Clear();
        _queueSongs.Clear();
        _playbackQueue = null;
        _aggregatePlaybackQueue = null;
        _aggregateLoad = null;
        _materialized = 0;
        _loadAllForFilterTask = null;
        _currentAggregate = null;
        _isCloud = false;
        IsAggregate = false;
        IsLocalPlaylist = false;
        SelectedPlaylist = null;
        PlaylistTitle = "";
        CreatorName = "";
        CreatorId = 0;
        Message = null;
        Filters.Reset();
        _pageScrollOffset = 0;
    }

    /// <summary>先从一次性内存快照恢复精确页面状态；快照失效时回退原有缓存/网络打开流程。</summary>
    internal async Task RestoreNavigationSnapshotAsync(PlaylistNavigationSnapshot snapshot)
    {
        var watch = RestoreTimingTrace is null ? null : System.Diagnostics.Stopwatch.StartNew();
        void Mark(string stage) =>
            RestoreTimingTrace?.Invoke($"[歌单计时] {stage}: {watch!.ElapsedMilliseconds}ms");

        var (generation, ct) = BeginLoad();
        _isCloud = snapshot.Kind == PlaylistPageKind.Cloud;
        _currentAggregate = snapshot.Aggregate;
        IsAggregate = snapshot.Kind == PlaylistPageKind.Aggregate;
        _aggregateLoad = null;
        SelectedPlaylist = new PlaylistItemViewModel(snapshot.Header);
        ClearTrackRows();
        SelectedTrack = null;
        Filters.Reset();
        PlaylistTitle = snapshot.PlaylistTitle;
        CreatorName = snapshot.CreatorName;
        CreatorId = snapshot.CreatorId;
        _trackIds = [];
        _known.Clear();
        _queueSongs.Clear();
        _playbackQueue = null;
        _aggregatePlaybackQueue = null;
        _materialized = 0;
        IsBusy = true;
        Message = null;
        Mark("清场(同步段)");

        var cached = await _musicCache.TryTakePlaylistPageSnapshotAsync(snapshot.CacheKey);
        Mark("取回内存快照");
        if (!IsCurrentLoad(generation, ct)) return;
        if (cached is null)
        {
            Mark("快照缺失,回退常规打开流程");
            IsBusy = false;
            _isCloud = false;
            switch (snapshot.Kind)
            {
                case PlaylistPageKind.Cloud:
                    await OpenCloudAsync();
                    break;
                case PlaylistPageKind.Aggregate:
                    await OpenAggregateAsync(snapshot.Aggregate);
                    break;
                case PlaylistPageKind.Qq:
                    await OpenQqPlaylistAsync(new PlaylistItemViewModel(snapshot.Header));
                    break;
                default:
                    await OpenPlaylistAsync(new PlaylistItemViewModel(snapshot.Header));
                    break;
            }
            RestoreNavigationUiState(snapshot);
            return;
        }

        var pageSongs = cached.Tracks.Select(track => track.Song).ToList();
        _trackIds = cached.TrackIds.ToList();
        _materialized = Math.Max(0, cached.Materialized);
        _queueSongs.AddRange(cached.Tracks.Where(track => track.IsQueued).Select(track => track.Song));

        if (snapshot.Kind == PlaylistPageKind.NetEase && _trackIds.Count > 0)
            _playbackQueue = new IndexedSongQueue(_trackIds, pageSongs, _api.GetSongsByIdsAsync);
        else if (snapshot.Kind == PlaylistPageKind.Qq && cached.QqPaging is { HasMore: true } qqPaging)
            // 离页时 QQ 歌单还没拉完:恢复游标,返回后滚动到底继续续页
            _qqPaging = new QqPlaylistPaging
            {
                PlaylistId = qqPaging.PlaylistId,
                TotalCount = qqPaging.TotalCount,
                NextBegin = qqPaging.NextBegin,
                HasMore = qqPaging.HasMore,
            };
        else if (snapshot.Kind == PlaylistPageKind.Aggregate && snapshot.Aggregate is { } aggregate)
        {
            var members = OrderAggregateMembers(aggregate);
            _aggregatePlaybackQueue = CreateAggregatePlaybackQueue(members);
            _playbackQueue = _aggregatePlaybackQueue;
            var saved = cached.AggregateLoad;
            _aggregateLoad = new AggregateLoadState
            {
                Members = members,
                MemberIndex = Math.Clamp(saved?.MemberIndex ?? members.Count, 0, members.Count),
                NetEaseTrackIds = saved?.NetEaseTrackIds,
                NetEaseCursor = saved?.NetEaseCursor ?? 0,
                QqBegin = saved?.QqBegin ?? 0,
                FailedCount = saved?.FailedCount ?? 0,
                CoverSet = saved?.CoverSet ?? true,
            };
            if (saved is not null)
                foreach (var song in saved.NetEaseKnown)
                    if (song.Id != 0) _aggregateLoad.NetEaseKnown[song.Id] = song;
        }

        // ⚠ 只有聚合页需要 _aggregateNetworkRows(组合显示用);其他页面行只进 _allTrackRows,
        // 否则非聚合页离页后行对象被它强引用,GC 回收不掉(内存回归探针会红)。
        var isAggregatePage = snapshot.Kind == PlaylistPageKind.Aggregate;
        for (var index = 0; index < cached.Tracks.Count; index++)
        {
            var saved = cached.Tracks[index];
            saved.Song.IsPlaybackUnavailable = saved.IsPlaybackUnavailable;
            saved.Song.PreferCachedPlayback = saved.PreferCachedPlayback;
            var api = saved.Song.Source == MusicSource.NetEase ? _api : null;
            var row = CreateTrackRow(saved.Song, index, api);
            row.IsPlayable = saved.IsPlayable;
            // 成员歌单引用随快照往返:返回聚合页后右键"歌单:"仍可跳转
            row.SourcePlaylist = isAggregatePage ? saved.MemberPlaylist : null;
            row.SourceLocalPlaylist = isAggregatePage ? saved.MemberLocal : null;
            if (isAggregatePage) _aggregateNetworkRows.Add(row);
            _allTrackRows.Add(row);
        }
        Mark($"重建歌曲行(rows={_allTrackRows.Count})");
        IsBusy = false;
        RestoreNavigationUiState(snapshot);
        Mark($"恢复筛选与列表投影(Tracks={Tracks.Count})");
    }

    private void RestoreNavigationUiState(PlaylistNavigationSnapshot snapshot)
    {
        Filters.RestoreState(
            snapshot.SelectedSortIndex, snapshot.SearchText, snapshot.IsFilterExpanded);
        _pendingScrollRestoreOffset = Math.Max(0, snapshot.ScrollOffset);
        ScrollRestoreVersion++;
    }

    private static Playlist CopyCurrentHeader(PlaylistItemViewModel item) => new()
    {
        Id = item.Playlist.Id,
        DirId = item.Playlist.DirId,
        Source = item.Playlist.Source,
        Name = item.Name,
        Description = item.Description,
        TrackCount = item.TrackCount,
        CoverUrl = item.CoverUrl,
        CanAddTracks = item.Playlist.CanAddTracks,
    };

    internal int RetainedTrackRowCount => _allTrackRows.Count;
    internal int RetainedQueueSongCount => _queueSongs.Count;
    internal int RetainedTrackIdCount => _trackIds.Count;
    internal bool HasRetainedPageData => SelectedPlaylist is not null
                                         || _allTrackRows.Count > 0
                                         || _trackIds.Count > 0;

    internal void DiscardNavigationSnapshot(PlaylistNavigationSnapshot? snapshot)
    {
        if (snapshot is not null)
            _ = _musicCache.DiscardPlaylistPageSnapshotAsync(snapshot.CacheKey);
    }

    private bool IsCurrentLoad(int generation, CancellationToken token)
        => generation == _loadGeneration && !token.IsCancellationRequested;

    /// <summary>音乐云盘:复用歌单页展示。分页拉全量云盘曲目(500/页,跟随 hasMore),
    /// 行队列共享 → 播放全部/上一曲/下一曲都在云盘列表内。已在云盘页时跳过(保留现有内容)。</summary>
    [RelayCommand]
    private async Task OpenCloudAsync()
    {
        if (!IsLoggedIn || _isCloud) return;
        var (generation, ct) = BeginLoad();
        _isCloud = true;
        _currentAggregate = null;
        _aggregateLoad = null;
        IsAggregate = false;
        IsLocalPlaylist = false;
        SelectedPlaylist = new PlaylistItemViewModel(new Playlist { Name = "音乐云盘" });
        // 云盘 = 登录用户自己的空间,创建者芯片显示自己并可跳自己主页
        // (此前漏赋值,进场重置把 CreatorName 清空,hero 渲染成空芯片)
        CreatorName = UserName;
        CreatorId = _netEaseUserId;
        ClearTrackRows();
        Filters.Reset();
        PlaylistTitle = "音乐云盘";
        _trackIds = new List<long>();
        _known.Clear();
        _queueSongs.Clear();
        _playbackQueue = null;
        _aggregatePlaybackQueue = null;
        _materialized = 0;
        IsBusy = true;
        Message = null;
        try
        {
            var offset = 0;
            var hasMore = true;
            while (hasMore)
            {
                var (songs, totalCount, more) = await _api.GetCloudListAsync(500, offset, ct);
                if (!IsCurrentLoad(generation, ct)) return;
                if (offset == 0)
                {
                    // 首页拿到总数后重建头部(TrackCount/CoverUrl init-only);封面用第一首有封面的歌(仿歌单页)
                    var cover = songs.FirstOrDefault(s => !string.IsNullOrEmpty(s.CoverUrl))?.CoverUrl ?? "";
                    SelectedPlaylist = new PlaylistItemViewModel(new Playlist { Name = "音乐云盘", TrackCount = totalCount, CoverUrl = cover });
                }
                foreach (var s in songs)
                {
                    _allTrackRows.Add(new SongItemViewModel(
                        s, _player.PlayFromList, _allTrackRows.Count + 1, _queueSongs, _api, "音乐云盘"));
                    _queueSongs.Add(s);
                }
                RefreshVisibleTracks();
                offset += songs.Count;
                hasMore = more && songs.Count > 0 && offset < 3000; // 3000 首兜底,防接口异常时死循环
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (ApiException ex)
        {
            if (generation == _loadGeneration) Message = $"加载云盘失败:{ex.Message}";
        }
        finally
        {
            if (IsCurrentLoad(generation, ct)) IsBusy = false;
        }
    }

    /// <summary>点开歌单：只取 v6 一次 → 立即把前段曲目上屏；后续按滚动增量补齐。
    /// 首屏不清零、不阻塞；大歌单(如 1000+ 首“我喜欢的音乐”)不会因全量请求而假死。</summary>
    [RelayCommand]
    private async Task OpenPlaylistAsync(PlaylistItemViewModel? playlist)
    {
        if (playlist is null) return;
        var (generation, ct) = BeginLoad();
        _isCloud = false;
        _currentAggregate = null;
        _aggregateLoad = null;
        IsAggregate = false;
        IsLocalPlaylist = false;
        SelectedPlaylist = playlist;
        ClearTrackRows();
        Filters.Reset();
        PlaylistTitle = playlist.Name;
        CreatorName = UserName;
        _trackIds = new List<long>();
        _known.Clear();
        _queueSongs.Clear();
        _playbackQueue = null;
        _aggregatePlaybackQueue = null;
        _materialized = 0;
        IsBusy = true;
        var hasCachedTracks = false;
        try
        {
            hasCachedTracks = await RestoreCachedTracksAsync(playlist, generation, ct);
            if (!IsCurrentLoad(generation, ct))
            {
                return;
            }
            Message = hasCachedTracks ? "已显示缓存内容，正在刷新…" : null;
            var overview = await _api.GetPlaylistTrackOverviewAsync(playlist.Id, ct);
            if (!IsCurrentLoad(generation, ct))
            {
                return;
            }
            playlist.RefreshCover(overview.CoverUrl); // 封面随曲目变化(如"我喜欢的音乐"),URL 变了才重载
            // 创建者显示真实昵称(v6 响应自带);自己的歌单该值与 UserName 一致,离线缓存失败时保留 UserName 兜底
            // 创建者显示真实昵称(v6 响应自带);自己的歌单该值与 UserName 一致,为空时保留占位兜底
            if (overview.CreatorNickname.Length > 0)
                CreatorName = overview.CreatorNickname;
            CreatorId = overview.CreatorId;
            _trackIds = overview.TrackIds.ToList();
            foreach (var s in overview.PrefixTracks)
                if (s.Id != 0) _known[s.Id] = s;
            _playbackQueue = new IndexedSongQueue(
                _trackIds, overview.PrefixTracks, _api.GetSongsByIdsAsync);

            // 目标表 = trackIds 顺序里一直取到第一个未知 id 为止(与 AppendKnownTracks 同口径)
            var prefix = new List<Song>();
            for (var i = 0; i < _trackIds.Count; i++)
            {
                if (!_known.TryGetValue(_trackIds[i], out var song)) break;
                prefix.Add(song);
            }
            _queueSongs.Clear();
            foreach (var song in prefix) _queueSongs.Add(song);

            // 网络结果落地:缓存行能原地升级的就别重建 —— 重建会让已上屏的封面重新异步加载,
            // 用户看到"图片又加载了一遍"(见 SongItemViewModel.RebindPlayback)。
            ApplyFreshRows(prefix, (song, index) => CreateTrackRow(song, index, _api));
            IsBusy = false;

            // 后台静默补充到 ~200 首,让首屏滚动不断档(至多一次 song/detail 请求,不阻塞 UI)
            await LoadMoreAsync(fillTo: 200, generation: generation, ct, cacheInitialTracks: true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is ApiException || IsConnectivityFailure(ex))
        {
            if (generation == _loadGeneration)
                Message = hasCachedTracks
                    ? "当前网络不可用，正在使用离线缓存"
                    : $"加载歌单失败:{ex.Message}";
        }
        finally
        {
            if (IsCurrentLoad(generation, ct)) IsBusy = false;
        }
    }

    /// <summary>点开 QQ 歌单:先取首页(300 首)上屏,剩余页随后按 song_begin 续拉 ——
    /// QQ 没有全量 trackId 协议,1000+ 首的歌单若一次拉齐就要等好几轮请求才出第一屏
    /// (而且早先用"本页条数 == pageSize"判到底,大于 300 首的歌单会永远停在第一页)。
    /// 复用网易云歌单页 UI:hero/曲目列表/共享队列;滚动到底由 <see cref="LoadMoreAsync"/> 续页。
    /// 浏览页的官方榜单也走这里(<see cref="Models.Playlist.TopId"/> &gt; 0):榜单不是歌单,
    /// 曲目改由 ToplistInfoServer/GetDetail 分页取 id 再补详情。</summary>
    [RelayCommand]
    private async Task OpenQqPlaylistAsync(PlaylistItemViewModel? playlist)
    {
        if (playlist is null) return;
        var (generation, ct) = BeginLoad();
        _isCloud = false;
        _currentAggregate = null;
        _aggregateLoad = null;
        IsAggregate = false;
        IsLocalPlaylist = false;
        SelectedPlaylist = playlist;
        ClearTrackRows();
        Filters.Reset();
        PlaylistTitle = playlist.Name;
        // 创建者显示:搜索结果等他人歌单带真实创建者名(模型字段,非空);自己侧栏的歌单为空 → 登录昵称兜底
        CreatorName = playlist.Playlist.CreatorName.Length > 0 ? playlist.Playlist.CreatorName : QqUserName;
        CreatorId = 0; // QQ 他人歌单无跳转协议入口(QQ 用户页仅支持"自己"),创建者芯片按 DirId 判定可用性
        _trackIds = new List<long>();
        _known.Clear();
        _queueSongs.Clear();
        _playbackQueue = null;
        _aggregatePlaybackQueue = null;
        _materialized = 0;
        IsBusy = true;
        var hasCachedTracks = false;
        try
        {
            hasCachedTracks = await RestoreCachedTracksAsync(playlist, generation, ct);
            if (!IsCurrentLoad(generation, ct)) return;
            Message = hasCachedTracks ? "已显示缓存内容，正在刷新…" : null;
            if (playlist.Playlist.TopId > 0)
            {
                // 榜单不是歌单:TopId 才是曲目入口。GetDetail 没有"总数"以外的续页语义,
                // 所以榜单仍由 GetToplistSongsAsync 一次性取到 limit(默认 100)。
                var toplistSongs = await _qqApi.GetToplistSongsAsync(playlist.Playlist.TopId, ct: ct);
                if (!IsCurrentLoad(generation, ct)) return;
                ApplyQqSongs(playlist, toplistSongs);
                await _musicCache.CachePlaylistTracksAsync(playlist.Playlist, toplistSongs);
                return;
            }

            var firstPage = await _qqApi.GetPlaylistTrackPageAsync(playlist.Id, 0, QqPlaylistPageSize, ct);
            if (!IsCurrentLoad(generation, ct)) return;
            _qqPaging = new QqPlaylistPaging
            {
                PlaylistId = playlist.Id,
                TotalCount = firstPage.TotalCount,
                NextBegin = QqPlaylistPageSize,
                HasMore = firstPage.HasMore,
            };
            ApplyQqSongs(playlist, firstPage.Songs);
            // 首屏已上屏,先解除页面忙碌态(大歌单不再等全量);余下几页交给同一条补页路径。
            IsBusy = false;
            // ⚠ 只有整张歌单都在手时才写缓存:否则首页就把离线快照覆盖成残缺列表,
            // 下次断网打开会少一大截(补页失败/中途退出都由旧缓存兜底,不写残缺数据)。
            if (!_qqPaging.HasMore)
                await _musicCache.CachePlaylistTracksAsync(playlist.Playlist, firstPage.Songs);
            await EnsureQqPlaylistPagesLoadedAsync(generation, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is ApiException || IsConnectivityFailure(ex))
        {
            if (generation == _loadGeneration)
            {
                Message = hasCachedTracks
                    ? "当前网络不可用，正在使用离线缓存"
                    : $"加载歌单失败:{ex.Message}";
                if (!hasCachedTracks) EmptyTracksHint = ex.Message;
            }
        }
        finally
        {
            if (IsCurrentLoad(generation, ct)) IsBusy = false;
        }
    }

    /// <summary>QQ 歌单的一次落地:与网易云同理,缓存行能原地升级就别重建
    /// (重建会让已上屏的封面重新异步加载)。</summary>
    private void ApplyQqSongs(PlaylistItemViewModel playlist, IReadOnlyList<Song> songs)
    {
        _queueSongs.Clear();
        foreach (var song in songs) _queueSongs.Add(song);
        ApplyFreshRows(songs, (song, index) =>
        {
            var row = new SongItemViewModel(
                song, _player.PlayFromList, index + 1, _queueSongs, null, playlist.Name);
            AttachRemoveCommandIfNeeded(row);
            return row;
        });
        if (songs.Count == 0)
            // 自己创建的私密歌单也是 IsPrivate=true,别再说"被主人设为隐私"(那是给他人看的)
            EmptyTracksHint = playlist.Playlist.IsPrivate
                ? "这个隐私歌单还没有可显示的曲目"
                : "这个歌单还没有可显示的曲目";
    }

    /// <summary>把一页 QQ 曲目追加到行列表末尾。页内顺序即服务端顺序,页与页之间按 song_begin 单调推进,
    /// 所以直接追加即可(不能走 ApplyFreshRows:它会截断到本页长度)。</summary>
    private void AppendQqPage(IReadOnlyList<Song> songs)
    {
        var start = _allTrackRows.Count;
        foreach (var song in songs)
        {
            _allTrackRows.Add(CreateTrackRow(song, _allTrackRows.Count, null));
            _queueSongs.Add(song);
        }
        _materialized = _allTrackRows.Count;
        PublishAppendedTracks(start);
    }

    /// <summary>QQ 歌单续页(单飞):打开时的首屏之后、滚动到底、展开筛选都走这里。
    /// 失败时保留游标 —— 滚动到底会再次触发,不必重开页面。</summary>
    private Task EnsureQqPlaylistPagesLoadedAsync(int generation, CancellationToken ct)
    {
        if (_qqPaging is not { HasMore: true }) return Task.CompletedTask;
        return _qqPagingTask is { IsCompleted: false } running
            ? running
            : _qqPagingTask = LoadQqPlaylistPagesCoreAsync(generation, ct);
    }

    private async Task LoadQqPlaylistPagesCoreAsync(int generation, CancellationToken ct)
    {
        try
        {
            while (_qqPaging is { HasMore: true } paging && IsCurrentLoad(generation, ct))
            {
                IsLoadingMore = true;
                LoadingMoreText = "正在加载更多歌曲…";
                var page = await _qqApi.GetPlaylistTrackPageAsync(
                    paging.PlaylistId, paging.NextBegin, QqPlaylistPageSize, ct);
                if (!IsCurrentLoad(generation, ct)) return;
                paging.NextBegin += QqPlaylistPageSize;
                paging.HasMore = page.HasMore;
                if (page.Songs.Count == 0)
                {
                    // 整页条目全部失效(下架/无版权):继续按 song_begin 推进只会空转
                    paging.HasMore = false;
                    break;
                }
                AppendQqPage(page.Songs);
                // 每页 300 行入列后先让出一帧,避免连续几页把 UI 线程占满(与聚合页的批间隔同口径)
                await Task.Delay(80, ct);
            }
            if (IsCurrentLoad(generation, ct) && SelectedPlaylist is { } playlist && _queueSongs.Count > 0)
                await _musicCache.CachePlaylistTracksAsync(playlist.Playlist, _queueSongs);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is ApiException || IsConnectivityFailure(ex))
        {
            // 单页失败不拖垮已上屏的行;游标停在失败页,滚动到底重试
        }
        finally
        {
            if (generation == _loadGeneration) IsLoadingMore = false;
            _qqPagingTask = null;
        }
    }

    /// <summary>点开聚合歌单:按 SourceOrder 稳定排序成员并建立流式游标。
    /// 首批立即上屏；网易云按 100 个 trackId 补详情，QQ 按服务端 300 首分页；
    /// 当前成员耗尽后才推进下一成员，从而在动态加载时仍严格保持聚合顺序。</summary>
    [RelayCommand]
    private async Task OpenAggregateAsync(Models.AggregatePlaylist? aggregate)
    {
        if (aggregate is null) return;
        var (generation, ct) = BeginLoad();
        _isCloud = false;
        _currentAggregate = aggregate;
        IsAggregate = true;
        var members = OrderAggregateMembers(aggregate);
        _aggregateLoad = new AggregateLoadState { Members = members };
        // 头部总数预估 = 成员曲数加总(平台歌单元数据自带 trackCount;本地音乐歌单成员按导入数精确计);
        // 全部成员拉完后以实际行数为准(见 LoadMoreAggregateAsync 的 batch null 分支)。
        var estimatedTotal = EstimateAggregateTrackCount(members);
        _aggregateEstimatedTotal = estimatedTotal;
        IsBusy = true;
        Message = null;

        try
        {
            // 成员离线缓存预填:行先上屏,网络到达后按成员整段替换(直接打开平台歌单同款体验)。
            var prefill = await BuildAggregateCachePrefillAsync(members);
            if (!IsCurrentLoad(generation, ct)) return;

            // 封面即时来源:自定义封面 > 成员歌单在资料库中的封面 > 成员缓存快照里第一张有封面的歌;
            // 都没有才等网络首曲回填(旧行为,封面比平台歌单慢一拍的原因)。
            var headerCover = PlaylistCoverStore.ResolvePath(aggregate.CustomCover)
                ?? members.Select(FindAggregateMemberPlaylist)
                    .Select(playlist => playlist?.CoverUrl ?? "")
                    .FirstOrDefault(cover => cover.Length > 0)
                ?? prefill.SelectMany(p => p.Rows).Select(row => row.Song.CoverUrl)
                    .FirstOrDefault(cover => !string.IsNullOrEmpty(cover))
                ?? "";

            SelectedPlaylist = new PlaylistItemViewModel(new Playlist
            {
                Name = aggregate.Name,
                Description = string.Join(" · ", members.Select(m => m.PlaylistName)),
                TrackCount = estimatedTotal,
                CoverUrl = headerCover,
            });
            // 头部已有封面(自定义/成员/缓存快照)就直接定死,网络首曲不再顶掉 —— 否则封面必闪一次
            // (网络封面是"第一首歌"的封面,与成员歌单封面本就不同图)。
            _aggregateLoad.CoverSet = headerCover.Length > 0;
            ClearTrackRows();
            Filters.Reset();
            PlaylistTitle = aggregate.Name;
            CreatorName = $"聚合歌单 · {aggregate.Members.Count} 个歌单";
            CreatorId = 0; // 聚合歌单无单一创建者
            _trackIds = new List<long>();
            _known.Clear();
            _queueSongs.Clear();
            _aggregatePlaybackQueue = CreateAggregatePlaybackQueue(members);
            _playbackQueue = _aggregatePlaybackQueue;
            _materialized = 0;

            if (prefill.Count > 0)
            {
                _aggregateCachePrefill = prefill;
                _allTrackRows.AddRange(prefill.SelectMany(p => p.Rows));
                RefreshVisibleTracks();
                IsBusy = false;
                Message = "已显示缓存内容，正在刷新…";
            }

            // 第一批优先完成并解除页面忙碌态；随后静默补到约 200 首，避免首屏刚出现就断档。
            await LoadMoreAggregateAsync(generation, ct);
            if (!IsCurrentLoad(generation, ct)) return;
            IsBusy = false;
            while (_allTrackRows.Count < 200 && _aggregateLoad is { HasMore: true })
            {
                var before = _allTrackRows.Count;
                await LoadMoreAggregateAsync(generation, ct);
                if (!IsCurrentLoad(generation, ct) || _allTrackRows.Count == before) break;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            if (IsCurrentLoad(generation, ct)) IsBusy = false;
        }
    }

    private async Task LoadMoreAggregateAsync(int generation, CancellationToken ct)
    {
        if (IsLoadingMore || _aggregateLoad is not { HasMore: true } state) return;
        IsLoadingMore = true;
        try
        {
            var batch = await ReadNextAggregateBatchAsync(state, ct);
            if (!IsCurrentLoad(generation, ct)) return;
            if (batch is null)
            {
                // 全部成员拉完:预估总数与缓存预填整段退位,显示实际网络行
                // (成员曲数漂移/失败成员都会造成差异,以真实数据为准)。
                _aggregateEstimatedTotal = 0;
                if (_aggregateCachePrefill is not null)
                {
                    _aggregateCachePrefill = null;
                    _allTrackRows.Clear();
                    _allTrackRows.AddRange(_aggregateNetworkRows);
                    RefreshVisibleTracks();
                }
                SelectedPlaylist?.UpdateTrackCount(_allTrackRows.Count);
                if (state.FailedCount > 0)
                    Message = $"{state.FailedCount} 个歌单拉取失败,已展示其余成员";
                return;
            }
            await AppendAggregateBatchAsync(batch, state, generation, ct);

            if (!state.HasMore && state.FailedCount > 0)
                Message = $"{state.FailedCount} 个歌单拉取失败,已展示其余成员";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            if (generation == _loadGeneration) IsLoadingMore = false;
        }
    }

    /// <summary>读取当前成员的下一网络批次；空歌单/失败成员会在同一次请求中跳过，直到拿到数据或全部结束。</summary>
    private async Task<AggregateSongBatch?> ReadNextAggregateBatchAsync(AggregateLoadState state, CancellationToken ct)
    {
        while (state.HasMore)
        {
            ct.ThrowIfCancellationRequested();
            var member = state.Members[state.MemberIndex];
            try
            {
                var memberIndex = state.MemberIndex;
                if (member.Source == MusicSource.Local)
                {
                    // 本地音乐歌单成员:曲目与元数据即时可得(文件名派生),一次性全部返回;
                    // 文件缺失的行仍展示(删除线、不可播),由播放器对缺失文件统一提示。
                    var localSongs = (FindLocalPlaylist(member)?.Tracks ?? new List<string>())
                        .Select(LocalAudioFiles.CreateSong)
                        .ToList();
                    state.AdvanceMember();
                    if (localSongs.Count > 0)
                        return new AggregateSongBatch(MusicSource.Local, memberIndex, localSongs);
                    continue;
                }
                if (member.Source == MusicSource.QQ)
                {
                    var begin = state.QqBegin;
                    var page = await _qqApi.GetPlaylistTrackPageAsync(
                        member.PlaylistId, begin, AggregateQqPageSize, ct);
                    _aggregatePlaybackQueue?.ConfigureQqMember(memberIndex, page.TotalCount);
                    state.QqBegin += AggregateQqPageSize;
                    if (!page.HasMore) state.AdvanceMember();
                    if (page.Songs.Count > 0)
                        return new AggregateSongBatch(MusicSource.QQ, memberIndex, page.Songs);
                    continue;
                }

                if (state.NetEaseTrackIds is null)
                {
                    var overview = await _api.GetPlaylistTrackOverviewAsync(member.PlaylistId, ct);
                    state.NetEaseTrackIds = overview.TrackIds;
                    _aggregatePlaybackQueue?.ConfigureNetEaseMember(memberIndex, overview);
                    foreach (var song in overview.PrefixTracks)
                        if (song.Id != 0) state.NetEaseKnown[song.Id] = song;
                }

                if (state.NetEaseCursor >= state.NetEaseTrackIds.Count)
                {
                    state.AdvanceMember();
                    continue;
                }

                var memberOffset = state.NetEaseCursor;
                var ids = state.NetEaseTrackIds
                    .Skip(memberOffset)
                    .Take(AggregateNetEaseBatchSize)
                    .ToList();
                var missing = ids.Where(id => !state.NetEaseKnown.ContainsKey(id)).ToList();
                if (missing.Count > 0)
                {
                    var details = await _api.GetSongsByIdsAsync(missing, ct);
                    foreach (var song in details)
                        if (song.Id != 0) state.NetEaseKnown[song.Id] = song;
                }

                var songs = ids
                    .Where(state.NetEaseKnown.ContainsKey)
                    .Select(id => state.NetEaseKnown[id])
                    .ToList();
                // 已物化歌曲由 Tracks/_queueSongs 持有；游标字典只保留后续批次，避免再重复保活整份成员歌单。
                foreach (var id in ids)
                    state.NetEaseKnown.Remove(id);
                state.NetEaseCursor += ids.Count;
                if (state.NetEaseCursor >= state.NetEaseTrackIds.Count)
                    state.AdvanceMember();
                if (songs.Count > 0)
                    return new AggregateSongBatch(MusicSource.NetEase, memberIndex, songs);
            }
            catch (Exception ex) when (ex is ApiException or HttpRequestException)
            {
                // ⚠ 必须连 HttpRequestException 一起兜:网络级失败(超时/WAF/断网)若漏出去,
                // 整个聚合打开流程中断,已垫的本地歌曲行也一起消失。
                _aggregatePlaybackQueue?.MarkMemberUnavailable(state.MemberIndex);
                state.FailedCount++;
                Message = $"歌单[{member.PlaylistName}]拉取失败:{ex.Message}";
                state.AdvanceMember();
            }
        }

        return null;
    }

    /// <summary>网络批次按最多 50 行一次的集合通知应用到 UI，给输入/渲染队列留下调度机会。</summary>
    private async Task AppendAggregateBatchAsync(
        AggregateSongBatch batch, AggregateLoadState state, int generation, CancellationToken ct)
    {
        for (var offset = 0; offset < batch.Songs.Count; offset += AggregateUiBatchSize)
        {
            ct.ThrowIfCancellationRequested();
            var songs = batch.Songs.Skip(offset).Take(AggregateUiBatchSize).ToList();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
            if (!IsCurrentLoad(generation, ct)) return;

            // 网络行序号按"本次打开已拉到的网络行"计(懒队列 Remember 的键 = 成员顺序位置);
            // 无缓存预填时两者相等,保持原有口径。缓存预填激活时,显示列表 = 网络行 + 未完成成员的预填行,
            // 当前成员的网络数据开始落地即整段退位该成员的预填行。
            // 网络行序号(懒队列 Remember 键)按"本次打开已拉到的网络行"计:
            // 聚合流式按成员顺序落地,网络行下标与聚合队列下标一致;本地歌曲行恒在末尾,不占网络下标。
            var rowStart = _aggregateNetworkRows.Count;
            _queueSongs.AddRange(songs);
            var rows = songs.Select((song, index) =>
                CreateTrackRow(song, rowStart + index,
                    batch.Source == MusicSource.QQ ? null : _api)).ToList();
            AttachAggregateMemberRef(rows, batch.MemberIndex);
            _aggregateNetworkRows.AddRange(rows);

            // 显示列表 = 网络行 + 未被网络覆盖的成员缓存预填。
            // 存在预填时批量重排;纯网络流式保持原有 AddRange 通道。
            if (_aggregateCachePrefill is not null)
            {
                // 当前成员的网络数据开始落地 ⇒ 该成员及之前的缓存预填整段退位。
                _aggregateCachePrefill.RemoveAll(entry => entry.MemberIndex <= batch.MemberIndex);
                if (_aggregateCachePrefill.Count == 0) _aggregateCachePrefill = null;
                _allTrackRows.Clear();
                _allTrackRows.AddRange(_aggregateNetworkRows);
                if (_aggregateCachePrefill is not null)
                    foreach (var entry in _aggregateCachePrefill)
                        _allTrackRows.AddRange(entry.Rows);
            }
            else
            {
                _allTrackRows.AddRange(rows);
            }
            RefreshVisibleTracks();
                // 有预估时显示"预估与实际行数的较大者":预估先稳住总数,实际拉取超过预估(成员曲数漂移/新导入)则跟随实际。
                UpdateAggregateHeaderCount();

                if (!state.CoverSet)
                {
                    // 仅在头部完全没有封面时才用网络首曲回填(打开时已按需置 CoverSet)
                    var cover = songs.FirstOrDefault(song => !string.IsNullOrEmpty(song.CoverUrl))?.CoverUrl ?? "";
                    if (cover.Length > 0)
                    {
                        state.CoverSet = true;
                        SelectedPlaylist?.RefreshCover(cover);
                    }
                }
            }, DispatcherPriority.Background);
        }
    }

    /// <summary>在资料库中定位聚合歌单成员对应的歌单(平台歌单元数据:封面/曲数都从这里取)。</summary>
    private Playlist? FindAggregateMemberPlaylist(AggregatePlaylistMember member) =>
        member.Source == MusicSource.QQ
            ? QqPlaylists.FirstOrDefault(candidate => candidate.Id == member.PlaylistId)?.Playlist
            : Playlists.Concat(NetEaseCollectedPlaylists)
                .FirstOrDefault(candidate => candidate.Id == member.PlaylistId)?.Playlist;

    /// <summary>聚合歌单预估总曲数 = 各成员在资料库中的曲数加总(平台歌单元数据自带 trackCount)。
    /// 成员可能已被删除或曲数漂移,只是打开瞬间的估计值;全部成员拉完后以实际行数为准。</summary>
    internal int EstimateAggregateTrackCount(IReadOnlyList<AggregatePlaylistMember> members)
    {
        var total = 0;
        foreach (var member in members)
        {
            if (member.Source == MusicSource.Local)
            {
                total += FindLocalPlaylist(member)?.Tracks.Count ?? 0;
                continue;
            }
            var playlist = FindAggregateMemberPlaylist(member);
            if (playlist?.TrackCount > 0) total += playlist.TrackCount;
        }
        return total;
    }

    /// <summary>聚合歌单的成员离线缓存预填:按成员顺序读各成员的离线曲目快照并预建行,
    /// 让首屏不用等网络(直接打开平台歌单同款体验)。行挂在独立的缓存队列上自洽播放;
    /// 网络批次到达后按成员整段替换,所以不参与懒队列/移除命令(与快渲行同口径)。</summary>
    /// <summary>给聚合行注入成员歌单引用(右键菜单"歌单:"可点击跳转)。
    /// 本地音乐歌单成员没有可跳转的平台页 ⇒ 不注入(菜单回落纯文本)。</summary>
    private void AttachAggregateMemberRef(List<SongItemViewModel> rows, int memberIndex)
    {
        var member = _aggregateLoad?.Members is { } list && (uint)memberIndex < (uint)list.Count
            ? list[memberIndex]
            : null;
        if (member is null) return;
        if (member.Source == MusicSource.Local)
        {
            // 本地成员:跳转目标是本地音乐歌单(无平台页可去)
            var local = ServiceLocator.Get<MainViewModel>().AppState.LocalPlaylists
                .FirstOrDefault(candidate => candidate.Id == member.LocalPlaylistId);
            if (local is null) return;
            foreach (var row in rows)
                row.SourceLocalPlaylist = local;
            return;
        }
        var memberPlaylist = new Playlist
        {
            Id = member.PlaylistId,
            Source = member.Source,
            Name = member.PlaylistName,
        };
        foreach (var row in rows)
            row.SourcePlaylist = memberPlaylist;
    }

    private async Task<List<(int MemberIndex, List<SongItemViewModel> Rows)>> BuildAggregateCachePrefillAsync(
        IReadOnlyList<AggregatePlaylistMember> members)
    {
        var prefill = new List<(int MemberIndex, List<SongItemViewModel> Rows)>();
        var cachedQueue = new List<Song>();
        for (var index = 0; index < members.Count; index++)
        {
            var member = members[index];
            // 缓存键只由 (来源, 歌单 id) 构成,成员引用即可定位,无需完整 Playlist 元数据。
            var songs = await _musicCache.TryGetPlaylistTracksAsync(new Playlist
            {
                Id = member.PlaylistId,
                Source = member.Source,
                Name = member.PlaylistName,
            });
            if (songs.Count == 0) continue;
            var rows = new List<SongItemViewModel>(songs.Count);
            foreach (var song in songs)
            {
                cachedQueue.Add(song);
                rows.Add(new SongItemViewModel(
                    song,
                    _player.PlayFromList,
                    cachedQueue.Count,
                    cachedQueue,
                    song.Source == MusicSource.NetEase ? _api : null,
                    PlaylistTitle));
            }
            AttachAggregateMemberRef(rows, index);
            prefill.Add((index, rows));
        }
        return prefill;
    }

    /// <summary>聚合歌单导入本地歌曲:路径写入聚合模型并持久化,行追加到显示列表末尾。
    /// 重复路径忽略;行元数据由文件名派生,播放直接走本地文件(播放器对缺失文件自行提示)。</summary>
    /// <summary>打开本地音乐歌单:曲目与元数据全部即时可得(文件名派生),无网络参与。
    /// 非懒队列:播放列表就是歌单全量(本地歌单规模可控);文件缺失行仍展示(删除线、不可播)。</summary>
    [RelayCommand]
    private async Task OpenLocalPlaylistAsync(Models.LocalPlaylist? local)
    {
        if (local is null) return;
        var (generation, ct) = BeginLoad();
        _isCloud = false;
        _currentAggregate = null;
        _aggregateLoad = null;
        IsAggregate = false;
        IsLocalPlaylist = false;
        _currentLocalPlaylist = local;
        IsLocalPlaylist = true;
        SelectedPlaylist = new PlaylistItemViewModel(new Playlist
        {
            Name = local.Name,
            TrackCount = local.Tracks.Count,
            CoverUrl = ResolveLocalPlaylistCover(local) ?? "",
        });
        ClearTrackRows();
        Filters.Reset();
        PlaylistTitle = local.Name;
        CreatorName = "本地音乐";
        CreatorId = 0;
        _trackIds = new List<long>();
        _known.Clear();
        _queueSongs.Clear();
        _playbackQueue = null; // 非懒队列:播放列表 = 歌单全量
        _aggregatePlaybackQueue = null;
        _materialized = 0;
        IsBusy = true;
        Message = null;

        try
        {
            var songs = local.Tracks.Select(LocalAudioFiles.CreateSong).ToList();
            if (!IsCurrentLoad(generation, ct)) return;
            _queueSongs.AddRange(songs);
            var rows = songs.Select((song, index) =>
                CreateTrackRow(song, index, api: null)).ToList();
            _allTrackRows.AddRange(rows);
            RefreshVisibleTracks();
            IsBusy = false;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            if (IsCurrentLoad(generation, ct)) IsBusy = false;
        }
        await Task.CompletedTask;
    }

    /// <summary>创建本地音乐歌单(侧栏"本地音乐"分组头"+"):命名后入 AppState 持久化,
    /// 侧栏重建由宿主回调负责。返回创建的实体(调用方随后打开该歌单页)。</summary>
    public Models.LocalPlaylist CreateLocalPlaylist(string name)
    {
        var local = new Models.LocalPlaylist
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = string.IsNullOrWhiteSpace(name) ? "本地音乐歌单" : name.Trim(),
        };
        var appState = ServiceLocator.Get<MainViewModel>().AppState;
        appState.LocalPlaylists.Add(local);
        appState.Save();
        return local;
    }

    /// <summary>在资料库中定位聚合歌单成员引用的本地音乐歌单(Source=Local 成员用)。</summary>
    private Models.LocalPlaylist? FindLocalPlaylist(AggregatePlaylistMember member) =>
        member.Source == MusicSource.Local && !string.IsNullOrEmpty(member.LocalPlaylistId)
            ? ServiceLocator.Get<MainViewModel>().AppState.LocalPlaylists
                .FirstOrDefault(candidate => candidate.Id == member.LocalPlaylistId)
            : null;

    /// <summary>本地音乐歌单导入:路径展开(支持文件夹递归枚举音频)→ 去重 → 持久化 → 追加显示行。
    /// 行按追加位置自然编号(追加式,无需重排);若歌单还没有封面,尝试从歌曲内嵌封面补一张。</summary>
    public void AddLocalTracks(IReadOnlyList<string> paths)
    {
        if (!IsLocalPlaylist || _currentLocalPlaylist is null || paths.Count == 0) return;
        var local = _currentLocalPlaylist;
        var addedSongs = new List<Song>();
        foreach (var path in LocalAudioFiles.ExpandLocalInputs(paths))
        {
            if (local.Tracks.Contains(path, StringComparer.OrdinalIgnoreCase)) continue;
            local.Tracks.Add(path);
            addedSongs.Add(LocalAudioFiles.CreateSong(path));
        }
        if (addedSongs.Count == 0) return;

        var addedRows = addedSongs.Select((song, i) =>
            new SongItemViewModel(song, _player.PlayFromList,
                _allTrackRows.Count + i + 1, _queueSongs, api: null, PlaylistTitle)).ToList();
        _queueSongs.AddRange(addedSongs);
        _allTrackRows.AddRange(addedRows);
        RefreshVisibleTracks();
        SelectedPlaylist?.UpdateTrackCount(_allTrackRows.Count);
        ServiceLocator.Get<MainViewModel>().AppState.Save();

        // 歌单封面兜底:还没有封面(自定义与内嵌都没有)时,新导入可能带来第一张内嵌封面
        if (string.IsNullOrEmpty(SelectedPlaylist?.Playlist.CoverUrl)
            && PlaylistCoverStore.ResolvePath(local.CustomCover) is null)
        {
            var cover = ResolveLocalPlaylistCover(local);
            if (!string.IsNullOrEmpty(cover)) SelectedPlaylist?.RefreshCover(cover);
        }
    }

    /// <summary>应用默认专辑封面资源(本地歌单无自定义/无内嵌封面时的兜底,与播放页同款)。</summary>
    public const string DefaultCoverUri = "avares://ALyricEase/Assets/Placeholders/AlbumCoverPlaceholder.png";

    /// <summary>本地音乐歌单封面解析:自定义封面 > 第一首带内嵌封面的歌(ExtractCoverFile
    /// 内部按路径+修改时间缓存) > 应用默认封面。无网络参与。</summary>
    private string? ResolveLocalPlaylistCover(Models.LocalPlaylist local)
    {
        var custom = PlaylistCoverStore.ResolvePath(local.CustomCover);
        if (custom is not null) return custom;
        foreach (var path in local.Tracks)
        {
            var cover = LocalAudioFiles.ExtractCoverFile(path);
            if (!string.IsNullOrEmpty(cover)) return cover;
        }
        return DefaultCoverUri;
    }

    /// <summary>本地歌单页右上角齿轮:打开本地歌单设置弹窗(封面自定义,布局仿聚合歌单设置)。</summary>
    [RelayCommand]
    private void OpenLocalPlaylistSettings()
    {
        if (_currentLocalPlaylist is null) return;
        ServiceLocator.Get<MainViewModel>().OpenLocalPlaylistSettingsCommand.Execute(_currentLocalPlaylist);
    }

    /// <summary>聚合歌单头部曲数刷新:有预估时显示"预估与实际行数的较大者"
    /// <summary>聚合歌单头部曲数刷新:有预估时显示"预估与实际行数的较大者"
    /// (预估先稳住总数,实际拉取超过预估——成员曲数漂移/新导入——则跟随实际)。</summary>
    private void UpdateAggregateHeaderCount()
    {
        if (SelectedPlaylist is null) return;
        SelectedPlaylist.UpdateTrackCount(_aggregateEstimatedTotal > 0
            ? Math.Max(_aggregateEstimatedTotal, _allTrackRows.Count)
            : _allTrackRows.Count);
    }

    /// <summary>按来源分组稳定排序，同源成员保持用户配置的原始顺序。</summary>
    internal static List<AggregatePlaylistMember> OrderAggregateMembers(AggregatePlaylist aggregate)
        => aggregate.SourceOrder == AggregateSourceOrder.QqFirst
            ? aggregate.Members.OrderBy(member => member.Source == MusicSource.QQ ? 0 : 1).ToList()
            : aggregate.Members.OrderBy(member => member.Source == MusicSource.NetEase ? 0 : 1).ToList();

    private AggregateSongQueue CreateAggregatePlaybackQueue(IReadOnlyList<AggregatePlaylistMember> members)
    {
        var appState = ServiceLocator.Get<MainViewModel>().AppState;
        var descriptors = members.Select(member =>
        {
            if (member.Source == MusicSource.Local)
            {
                // 本地音乐歌单成员:计数与曲目即时可得,作为固定成员进逻辑队列(播放直接走文件)。
                var local = appState.LocalPlaylists.FirstOrDefault(c => c.Id == member.LocalPlaylistId)
                    ?? new Models.LocalPlaylist { Id = member.LocalPlaylistId ?? "", Name = member.PlaylistName };
                var localMember = new AggregatePlaylistMember
                {
                    Source = MusicSource.Local,
                    PlaylistName = local.Name,
                };
                return new AggregateSongQueue.Member(localMember, local.Tracks.Count, local.Tracks);
            }
            var item = member.Source == MusicSource.QQ
                ? QqPlaylists.FirstOrDefault(candidate => candidate.Id == member.PlaylistId)
                : Playlists.FirstOrDefault(candidate => candidate.Id == member.PlaylistId);
            // 0 既可能是真空歌单，也可能是列表接口未给计数；交给播放源做一次轻量元数据确认。
            int? knownCount = item?.Playlist.TrackCount is > 0 ? item.Playlist.TrackCount : null;
            return new AggregateSongQueue.Member(member, knownCount);
        }).ToList();
        return new AggregateSongQueue(_api, _qqApi, descriptors);
    }

    /// <summary>滚动接近底部时调用：补齐下一批(≤100)曲目元数据并物化。
    /// QQ 歌单走自己的分页游标(每次续一页 300 首),网易云按 trackId 增量补详情。</summary>
    public Task LoadMoreAsync()
    {
        var cancellation = _loadCancellation;
        if (cancellation is null || cancellation.IsCancellationRequested) return Task.CompletedTask;
        if (_qqPaging is not null)
            return EnsureQqPlaylistPagesLoadedAsync(_loadGeneration, cancellation.Token);
        return IsAggregate
            ? LoadMoreAggregateAsync(_loadGeneration, cancellation.Token)
            : LoadMoreAsync(fillTo: null, generation: _loadGeneration, cancellation.Token);
    }

    private void OnTrackFiltersChanged()
    {
        RefreshVisibleTracks();
        if (Filters.IsActive)
            _ = EnsureAllTracksLoadedForFilterAsync();
    }

    private void ClearTrackRows()
    {
        _allTrackRows.Clear();
        Tracks.Clear();
        EmptyTracksHint = null;
        // 分页游标属于"当前页":换歌单/离页时必须连同单飞任务一起作废
        _qqPaging = null;
        _qqPagingTask = null;
    }

    private void RefreshVisibleTracks()
    {
        var projection = Filters.ApplyToTracks(_allTrackRows);
        // 新投影只是向末尾增长时保持 Add 通知，避免 Reset 让虚拟列表丢失当前滚动位置。
        if (Tracks.Count <= projection.Count
            && Tracks.SequenceEqual(projection.Take(Tracks.Count)))
        {
            Tracks.AddRange(projection.Skip(Tracks.Count).ToList());
            return;
        }

        Tracks.ReplaceAll(projection);
    }

    /// <summary>展开后的排序和筛选覆盖完整歌单；大歌单仍按原有小批次节奏补齐，避免阻塞界面。</summary>
    private Task EnsureAllTracksLoadedForFilterAsync() =>
        _loadAllForFilterTask ??= LoadAllTracksForFilterCoreAsync();

    private async Task LoadAllTracksForFilterCoreAsync()
    {
        await Task.Yield();
        try
        {
            var cancellation = _loadCancellation;
            if (cancellation is null || cancellation.IsCancellationRequested) return;
            var generation = _loadGeneration;
            var ct = cancellation.Token;

            while (Filters.IsActive && IsCurrentLoad(generation, ct))
            {
                while (IsLoadingMore && Filters.IsActive && IsCurrentLoad(generation, ct))
                    await Task.Delay(50, ct);

                if (!Filters.IsActive || !IsCurrentLoad(generation, ct)) break;
                // 进度看两个游标:网易云失效 id 那一批行数不涨但 _materialized 在前进;
                // 聚合/QQ 只涨行数、不动 _materialized。任一前进都说明这批还有用。
                var beforeCursor = _materialized;
                var beforeRows = _allTrackRows.Count;

                if (IsAggregate)
                {
                    if (_aggregateLoad is not { HasMore: true }) break;
                    await LoadMoreAggregateAsync(generation, ct);
                }
                else if (_qqPaging is not null)
                {
                    // QQ 没有全量 id:排序/筛选要覆盖整张歌单就得先按页拉完
                    if (_qqPaging is not { HasMore: true }) break;
                    await EnsureQqPlaylistPagesLoadedAsync(generation, ct);
                }
                else
                {
                    if (_materialized >= _trackIds.Count) break;
                    var target = Math.Min(_trackIds.Count, _materialized + TrackDetailBatchSize);
                    await LoadMoreAsync(target, generation, ct);
                }

                if (_materialized == beforeCursor && _allTrackRows.Count == beforeRows) break;
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _loadAllForFilterTask = null;
        }
    }

    private async Task LoadMoreAsync(int? fillTo, int generation, CancellationToken ct, bool cacheInitialTracks = false)
    {
        if (IsLoadingMore) return;
        var start = _materialized;
        var target = Math.Min(_trackIds.Count, fillTo ?? start + TrackDetailBatchSize);
        if (start >= target)
        {
            if (cacheInitialTracks && SelectedPlaylist is { } initial && _queueSongs.Count > 0)
                await _musicCache.CachePlaylistTracksAsync(initial.Playlist, _queueSongs);
            return;
        }
        IsLoadingMore = true;
        LoadingMoreText = "正在加载更多歌曲…";
        var retriedEmptyBatch = false;
        try
        {
            while (_materialized < target && _materialized < _trackIds.Count)
            {
                ct.ThrowIfCancellationRequested();
                // 从当前未解析位置取下一段(≤100 个缺失 id)
                var slice = new List<long>();
                for (var i = _materialized; i < _trackIds.Count && slice.Count < TrackDetailBatchSize; i++)
                    if (!_known.ContainsKey(_trackIds[i])) slice.Add(_trackIds[i]);
                if (slice.Count > 0)
                {
                    List<Song> songs;
                    var fetched = false;
                    try
                    {
                        songs = await _api.GetSongsByIdsAsync(slice, ct);
                        fetched = true;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // 批量详情被限速(405"操作频繁")或网络失败:按空批走退避重试,不放弃整个补页
                        songs = [];
                        LoadingMoreText = ex is ApiException { Code: NetEaseApiClient.ThrottledCode }
                            ? "网易云限速中，稍后自动重试…"
                            : "加载受阻，稍后自动重试…";
                    }
                    if (!IsCurrentLoad(generation, ct)) return;
                    foreach (var s in songs)
                        if (s.Id != 0) _known[s.Id] = s;
                    // ⚠ 只有"请求成功但少回了条目"才说明这些 id 在服务端已经没有了(删除/彻底下架)。
                    // 不把游标挪过它们,AppendKnownTracks 会永久停在第一个空洞上:后面 100 首其实都
                    // 已经拿回来了却一行都不上屏,而且每次滚动/筛选都在重拉同一批 id(实测 1119 首的
                    // "我喜欢的音乐"卡在 148 首,反复请求 3 个失效 id)。网络/限速失败不会走到这里。
                    if (fetched)
                        DropUnresolvedTrackIds(_trackIds, _materialized, slice, songs);
                }

                var before = _materialized;
                AppendKnownTracks();
                if (!IsCurrentLoad(generation, ct)) return;
                if (_materialized == before)
                {
                    // 本批无推进(限速/缺失 id 全部失效):退避 2s 重试一次,仍无推进则停止,滚动时再续
                    if (retriedEmptyBatch) break;
                    retriedEmptyBatch = true;
                    await Task.Delay(2000, ct);
                    continue;
                }
                retriedEmptyBatch = false;
                LoadingMoreText = "正在加载更多歌曲…";
                // 批间小退避(带抖动):贴近真实客户端节奏,降低再次触发账号限速的概率
                if (_materialized < target && _materialized < _trackIds.Count)
                    await Task.Delay(250 + Random.Shared.Next(150), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (ApiException)
        {
            // 单批失败不拖垮歌单;滚动时重试
        }
        finally
        {
            if (generation == _loadGeneration)
            {
                IsLoadingMore = false;
                if ((cacheInitialTracks || _materialized > start) && SelectedPlaylist is { } playlist && _queueSongs.Count > 0)
                    await _musicCache.CachePlaylistTracksAsync(playlist.Playlist, _queueSongs);
            }
        }
    }

    /// <summary>把最近一次成功打开的曲目先恢复到详情页；网络刷新成功后会被新数据替换。</summary>
    private async Task<bool> RestoreCachedTracksAsync(
        PlaylistItemViewModel playlist, int generation, CancellationToken ct)
    {
        var songs = await _musicCache.TryGetPlaylistTracksAsync(playlist.Playlist);
        if (!IsCurrentLoad(generation, ct)) return false;
        if (songs.Count == 0) return false;

        var cachedAudio = await Task.Run(() => _musicCache.GetAudioCacheAvailability(songs), ct);
        if (!IsCurrentLoad(generation, ct)) return false;
        // 离线队列也只保留有音频文件的歌曲，防止上一首/下一首或自动连播绕过行禁用状态。
        _queueSongs.AddRange(songs.Where((_, index) => cachedAudio[index]));
        for (var index = 0; index < songs.Count; index++)
        {
            var song = songs[index];
            song.PreferCachedPlayback = cachedAudio[index];
            var row = new SongItemViewModel(
                song,
                _player.PlayFromList,
                _allTrackRows.Count + 1,
                _queueSongs,
                song.Source == MusicSource.NetEase ? _api : null,
                playlist.Name);
            // 离线快照包含上次已解析的完整曲目元数据，但只有确实存在音频文件的歌曲才能点击。
            row.IsPlayable = cachedAudio[index];
            // 快渲行不走 CreateTrackRow,移除命令需在此注入(这些行会被 ApplyFreshRows 原地复用,
            // 网络刷新也不会重建 —— 漏注入的话"我喜欢的音乐"这类必然命中缓存的歌单永远没有移除项)。
            AttachRemoveCommandIfNeeded(row);
            _allTrackRows.Add(row);
        }
        RefreshVisibleTracks();
        _materialized = songs.Count;
        return true;
    }

    /// <summary>把服务端成功响应里没返回的 id 从 trackIds 的游标段摘掉。
    /// <para>⚠ 只在"请求成功但条目变少"时调用:网络/限速失败不代表歌没了,那批 id 要留着下次重试。
    /// 只动 <paramref name="fromIndex"/> 及其之后 —— 之前已物化的行与它们绑定的队列下标都不会移位。</para></summary>
    /// <returns>摘掉的 id 数。</returns>
    internal static int DropUnresolvedTrackIds(
        List<long> trackIds, int fromIndex, IReadOnlyList<long> requested, IReadOnlyList<Song> returned)
    {
        var requestedSet = new HashSet<long>(requested);
        var returnedSet = new HashSet<long>(returned.Select(song => song.Id).Where(id => id != 0));
        var removed = 0;
        for (var i = trackIds.Count - 1; i >= fromIndex; i--)
        {
            var id = trackIds[i];
            if (!requestedSet.Contains(id) || returnedSet.Contains(id)) continue;
            trackIds.RemoveAt(i);
            removed++;
        }
        return removed;
    }

    /// <summary>把 trackIds 里连续已解析的曲目物化成列表项。
    /// UI 行与 _queueSongs 仍同步增长，但播放使用 _playbackQueue 的完整逻辑范围。</summary>
    private void AppendKnownTracks()
    {
        var start = _allTrackRows.Count;
        while (_materialized < _trackIds.Count)
        {
            var id = _trackIds[_materialized];
            if (!_known.TryGetValue(id, out var song)) break;
            _allTrackRows.Add(CreateTrackRow(song, _materialized, _api));
            _queueSongs.Add(song);
            _materialized++;
        }
        PublishAppendedTracks(start);
    }

    private void PublishAppendedTracks(int start)
    {
        if (_allTrackRows.Count == start) return;
        if (Filters.IsActive)
            RefreshVisibleTracks();
        else
            Tracks.AddRange(_allTrackRows.GetRange(start, _allTrackRows.Count - start));
    }

    /// <summary>已上屏的行与 <paramref name="songs"/> 逐首同 id 的最大前缀长度。
    /// 只有这一段敢"原地升级":再往后可能是新增、换序,或只是缓存里多出来的尾巴,内容不可信。</summary>
    private int CommonRowPrefix(IReadOnlyList<Song> songs)
    {
        var limit = Math.Min(_allTrackRows.Count, songs.Count);
        var adopt = 0;
        while (adopt < limit)
        {
            var cached = _allTrackRows[adopt].Song;
            var fresh = songs[adopt];
            if (cached.Id != fresh.Id || cached.Name != fresh.Name || cached.Artist != fresh.Artist ||
                cached.Album != fresh.Album || cached.CoverUrl != fresh.CoverUrl) break;
            adopt++;
        }
        return adopt;
    }

    /// <summary>网络结果落地:共同前缀的行**原地换绑播放委托**(既不换行对象、也不动集合
    /// ⇒ 行控件与已解码的封面都不重建),之后那段整段按新数据重做,可见列表同步跟上。
    ///
    /// 为什么不能整表重建:打开歌单是**两遍装载**(先渲染磁盘缓存,网络回来后换在线数据),
    /// 重建会让每个行容器离树回收;容器复用/重建时 DataContext 先被清成 null,
    /// 行模板里的封面附加属性收到 null 就把已解码的图丢掉,再走一遍**异步** SetSource ——
    /// 中间那几帧露出 ArtFallback 占位色,用户看到的就是"图片又加载了一遍"。
    /// 实测(2026-09-20,--pl-cover-flash):清空重建与"逐位替换集合元素"都会整批换容器,
    /// 只有"集合元素与行对象都不动"才保得住那些图。详见 <see cref="SongItemViewModel.RebindPlayback"/>。
    ///
    /// 歌单封面本来就不受影响:它走 <c>RefreshCover</c>,只在 URL 变了才重载。
    ///
    /// <c>internal</c> 是为了让 <c>--pl-cover-flash</c> 探针能直接驱动生产代码的这一条路径
    /// (与 <see cref="RestoreNavigationSnapshotAsync"/> 同理);生产调用方只有下面两处打开歌单。</summary>
    internal void ApplyFreshRows(IReadOnlyList<Song> songs, Func<Song, int, SongItemViewModel> createRow)
    {
        var lazyQueue = _playbackQueue;
        var adopt = CommonRowPrefix(songs);

        for (var i = 0; i < adopt; i++)
        {
            var index = i;
            // 在线行与缓存行的差别只有"播放队列怎么算":懒歌单走完整逻辑队列,
            // 非懒歌单(QQ 歌单/云盘)仍然是"已物化列表 + 来源名"。
            // (委托类型显式写出来:三元里方法组与 lambda 无法统一推导)
            Func<Song, IReadOnlyList<Song>?, string?, Task<bool>> binding;
            IReadOnlyList<Song>? bindingQueue;
            string? bindingSource;
            if (lazyQueue is null)
            {
                binding = _player.PlayFromList;
                bindingQueue = _queueSongs;
                bindingSource = PlaylistTitle;
            }
            else
            {
                binding = (candidate, _, _) =>
                    _player.PlayFromLazyList(candidate, lazyQueue, index, _queueSongs, PlaylistTitle);
                bindingQueue = null;
                bindingSource = null;
            }
            _allTrackRows[index].RebindPlayback(binding, bindingQueue, bindingSource, songs[index]);
        }

        // 共同前缀之后:内容不可信(新增/换序/缓存尾巴),整段按网络结果重做 —— 本来就要加载。
        while (_allTrackRows.Count > adopt) _allTrackRows.RemoveAt(_allTrackRows.Count - 1);
        for (var i = adopt; i < songs.Count; i++) _allTrackRows.Add(createRow(songs[i], i));
        _materialized = songs.Count;

        if (Filters.IsActive)
        {
            // 筛选激活时可见列表不是 _allTrackRows 的同序投影,顺序/条数都对不上,只能整批重算。
            RefreshVisibleTracks();
            return;
        }

        // 可见列表是 _allTrackRows 的同序投影:前 adopt 项**原样保留**(行对象不动 ⇒ 容器不动
        // ⇒ 封面不重新加载),只在尾部增删。
        if (adopt == 0)
        {
            // 一行都对不上(首次打开、换了歌单、顺序全变):整批换。
            // 交给既有投影(内部不匹配前缀时会走一次 Reset),不再手写一条等价路径。
            RefreshVisibleTracks();
            return;
        }
        if (Tracks.Count > adopt) Tracks.RemoveRange(adopt, Tracks.Count - adopt);
        if (Tracks.Count < _allTrackRows.Count) Tracks.AddRange(_allTrackRows.Skip(Tracks.Count).ToList());
    }

    /// <summary>当前打开的页面是否允许从来源移除歌曲(自己的歌单;云盘/聚合/他人歌单不算)。
    /// 行菜单"从歌单中移除"据此注入。</summary>
    /// <summary>本地歌单页:移除 = 纯本地操作(摘路径+持久化),无需平台 CanAddTracks。</summary>
    private bool CanRemoveTracksNow => !_isCloud && !IsAggregate
        && (IsLocalPlaylist || SelectedPlaylist?.Playlist.CanAddTracks == true);

    /// <summary>给自己的歌单注入"从歌单中移除"入口;不可移除的页面显式置 null(行 VM 可能来自复用的快照)。</summary>
    private void AttachRemoveCommandIfNeeded(SongItemViewModel row)
        => row.RemoveFromSourceCommand = CanRemoveTracksNow ? RemoveSongFromPlaylistCommand : null;

    private SongItemViewModel CreateTrackRow(Song song, int zeroBasedIndex, NetEaseApiClient? api)
    {
        var lazyQueue = _playbackQueue;
        if (lazyQueue is null)
        {
            var row = new SongItemViewModel(
                song, _player.PlayFromList, zeroBasedIndex + 1, _queueSongs, api, PlaylistTitle);
            AttachRemoveCommandIfNeeded(row);
            return row;
        }

        lazyQueue.Remember(zeroBasedIndex, song);
        var source = PlaylistTitle;
        var lazyRow = new SongItemViewModel(song,
            candidate => _player.PlayFromLazyList(
                candidate, lazyQueue, zeroBasedIndex, _queueSongs, source),
            zeroBasedIndex + 1, api);
        AttachRemoveCommandIfNeeded(lazyRow);
        return lazyRow;
    }

    /// <summary>头部「播放全部」:从首个可播行开始；懒歌单只物化首屏，播放器按需解析完整逻辑队列。</summary>
    [RelayCommand]
    private async Task PlayAllAsync()
    {
        if (Tracks.Count == 0) return;
        var cancellation = _loadCancellation;
        if (cancellation is { IsCancellationRequested: false })
        {
            if (_qqPaging is { HasMore: true })
                // QQ 队列就是"已物化行":还没续完的页必须先补,否则只播到首屏那 300 首
                await EnsureQqPlaylistPagesLoadedAsync(_loadGeneration, cancellation.Token);
            else if (_playbackQueue is null)
                // 非懒队列保留原行为；懒队列无需为了播放器提前创建更多 Song/UI 行。
                _ = LoadMoreAsync(fillTo: Math.Min(_trackIds.Count, _materialized + 300),
                    generation: _loadGeneration, cancellation.Token);
        }
        var firstPlayable = Tracks.FirstOrDefault(track => track.IsPlayable);
        if (firstPlayable is not null)
            await firstPlayable.PlayCommand.ExecuteAsync(null);
    }

    /// <summary>创建歌单(侧栏分组头"+"按钮):按音源路由到对应客户端。
    /// 成功返回新歌单;失败抛 ApiException(对话框内呈现)。</summary>
    public Task<Playlist> CreatePlaylistAsync(MusicSource source, string name, bool isPrivate)
        => source == MusicSource.QQ
            ? _qqApi.CreatePlaylistAsync(name, isPrivate)
            : _api.CreatePlaylistAsync(name, isPrivate);

    /// <summary>重命名歌单(侧栏右键):按歌单音源路由到对应客户端。
    /// 成功后由宿主刷新侧栏分组(RefreshAfterRenameAsync);失败抛 ApiException(对话框内呈现)。</summary>
    public Task RenamePlaylistAsync(PlaylistItemViewModel item, string newName)
        => item.Playlist.Source == MusicSource.QQ
            ? _qqApi.RenamePlaylistAsync(item.Playlist, newName)
            : _api.RenamePlaylistAsync(item.Playlist, newName);

    /// <summary>删除自己创建的歌单(侧栏右键,确认弹窗后调用):按歌单音源路由到对应客户端。
    /// 成功后由宿主刷新侧栏分组(RefreshAfterDeleteAsync);失败抛 ApiException(对话框内呈现)。</summary>
    public Task DeletePlaylistAsync(PlaylistItemViewModel item)
        => item.Playlist.Source == MusicSource.QQ
            ? _qqApi.DeletePlaylistAsync(item.Playlist)
            : _api.DeletePlaylistAsync(item.Playlist);

    /// <summary>该歌单是否为红心集合("我喜欢"):红心集合不允许重命名/删除,右键菜单据此隐藏。
    /// QQ 按资产目录 id(201)识别,网易云按拉列表时定位到的喜欢集合歌单 id。</summary>
    public bool IsLikedPlaylist(Playlist playlist)
        => playlist.Source == MusicSource.QQ
            ? playlist.DirId == QQMusicApiClient.LikedDirId || playlist.Name == "我喜欢"
            : playlist.Id != 0 && playlist.Id == _api.LikedPlaylistId;

    /// <summary>重命名成功后刷新对应侧栏分组(换新实例,侧栏名随列表更新);
    /// 若该歌单正作为详情页打开,把详情页切到新实例并同步标题(曲目不动)。</summary>
    public async Task RefreshAfterRenameAsync(PlaylistItemViewModel renamed)
    {
        var source = renamed.Playlist.Source;
        if (source == MusicSource.QQ)
            await ReloadQqPlaylistsAsync();
        else
            await ReloadNetEasePlaylistsAsync();

        var fresh = source == MusicSource.QQ
            ? QqPlaylists.FirstOrDefault(p => p.Id == renamed.Id)
            : Playlists.FirstOrDefault(p => p.Id == renamed.Id);
        if (fresh is null) return;
        if (ReferenceEquals(SelectedPlaylist, renamed))
        {
            SelectedPlaylist = fresh;
            PlaylistTitle = fresh.Name;
        }

        // 用户页"参与创作"卡片换新实例(不在用户页时无操作;无 DI 宿主静默跳过)
        try { ServiceLocator.Get<UserProfileViewModel>().SyncCreatedPlaylist(renamed.Playlist, fresh); }
        catch { /* 无头/自检宿主 */ }
    }

    /// <summary>删除成功后刷新对应侧栏分组;若被删歌单正作为详情页打开,清空详情回到
    /// "请选择歌单"占位态(自增加载代次使在途曲目加载作废)。</summary>
    public async Task RefreshAfterDeleteAsync(PlaylistItemViewModel deleted)
    {
        var wasOpen = ReferenceEquals(SelectedPlaylist, deleted);
        if (deleted.Playlist.Source == MusicSource.QQ)
            await ReloadQqPlaylistsAsync();
        else
            await ReloadNetEasePlaylistsAsync();

        if (wasOpen)
            ResetDetailPage();

        // 用户页"参与创作"卡片同步移除(不在用户页时无操作;无 DI 宿主静默跳过)
        try { ServiceLocator.Get<UserProfileViewModel>().SyncCreatedPlaylist(deleted.Playlist, null); }
        catch { /* 无头/自检宿主 */ }
    }

    /// <summary>聚合歌单在侧栏被重命名(集合中已换新实例)后,若打开中的详情页正是它,
    /// 换引用保持后续聚合设置弹窗的比较一致,并同步合成歌单名与标题(曲目不动)。</summary>
    public void ApplyAggregateRename(Models.AggregatePlaylist old, Models.AggregatePlaylist fresh)
    {
        if (!ReferenceEquals(_currentAggregate, old)) return;
        _currentAggregate = fresh;
        SelectedPlaylist = new PlaylistItemViewModel(new Playlist { Name = fresh.Name });
        PlaylistTitle = fresh.Name;
    }

    /// <summary>聚合歌单被删除后清空详情页回占位态(自增加载代次使在途合并拉取作废)。</summary>
    public void CloseAggregateDetail()
    {
        if (_currentAggregate is null && !IsAggregate) return;
        ResetDetailPage();
    }

    /// <summary>本地音乐歌单在侧栏被重命名(资料库中已换新实例)后:换掉详情页持有的引用,
    /// 让后续的"导入歌曲/设置封面"都作用于新实例,并同步卡片名与标题(曲目不动)。
    /// ⚠ 不换引用会写回旧实例,下次保存时新名字/封面都会被旧对象覆盖。</summary>
    public void ApplyLocalPlaylistRename(Models.LocalPlaylist old, Models.LocalPlaylist fresh)
    {
        if (!ReferenceEquals(_currentLocalPlaylist, old)) return;
        _currentLocalPlaylist = fresh;
        SelectedPlaylist = new PlaylistItemViewModel(new Playlist
        {
            Name = fresh.Name,
            TrackCount = fresh.Tracks.Count,
            CoverUrl = ResolveLocalPlaylistCover(fresh) ?? "",
        });
        PlaylistTitle = fresh.Name;
    }

    /// <summary>本地音乐歌单被删除后清空详情页回占位态(自增加载代次使在途加载作废)。</summary>
    public void CloseLocalPlaylistDetail()
    {
        if (_currentLocalPlaylist is null && !IsLocalPlaylist) return;
        ResetDetailPage();
    }

    /// <summary>详情页整体复位:清曲目与增量加载状态、解除打开的聚合/本地歌单引用,回到"请选择歌单"占位态。</summary>
    private void ResetDetailPage()
    {
        _loadGeneration++;
        _loadCancellation?.Cancel();
        _loadCancellation?.Dispose();
        _loadCancellation = null;
        _isCloud = false;
        _currentAggregate = null;
        _currentLocalPlaylist = null;
        _aggregateLoad = null;
        IsAggregate = false;
        IsLocalPlaylist = false;
        SelectedPlaylist = null;
        PlaylistTitle = "";
        CreatorName = "";
        CreatorId = 0;
        ClearTrackRows();
        Filters.Reset();
        _trackIds = new List<long>();
        _known.Clear();
        _queueSongs.Clear();
        _playbackQueue = null;
        _aggregatePlaybackQueue = null;
        _materialized = 0;
        IsBusy = false;
        IsLoadingMore = false;
        Message = null;
    }

    /// <summary>重新拉取网易云用户歌单(创建/删除歌单后刷新侧栏;静默失败,保底不清空现列表)。</summary>
    public async Task ReloadNetEasePlaylistsAsync()
    {
        if (!IsLoggedIn) return;
        NetEaseLibraryError = null;
        try
        {
            var profile = await _api.GetUserProfileAsync();
            UserName = profile.Nickname;
            var items = await _api.GetUserPlaylistItemsAsync(profile.UserId);
            SplitNetEasePlaylists(items);
            _netEaseRestoredFromCache = false;
            await _musicCache.CachePlaylistListAsync(MusicSource.NetEase, UserName,
                items.Select(i => new Playlist
                {
                    Id = i.Id, Name = i.Name, CoverUrl = i.CoverUrl, TrackCount = i.TrackCount,
                    PlayCount = i.PlayCount, Source = MusicSource.NetEase, CanAddTracks = !i.Subscribed,
                }).ToList());
        }
        catch (Exception ex) when (ex is ApiException || IsConnectivityFailure(ex))
        {
            // 刷新失败保持现列表(侧栏旧数据仍可用)
            NetEaseLibraryError = "网易云音乐歌单同步失败，已保留现有歌单。请稍后刷新。";
        }
    }

    /// <summary>重新拉取 QQ 用户歌单(创建/删除歌单后刷新侧栏;失败静默保持现列表)。</summary>
    public async Task ReloadQqPlaylistsAsync()
    {
        if (!IsQqLoggedIn) return;
        await LoadQqPlaylistsAsync();
    }

    private async Task LoadProfileAndPlaylistsAsync()
    {
        NetEaseLibraryError = null;
        IsBusy = true;
        Message = null;
        try
        {
            var profile = await _api.GetUserProfileAsync();
            IsLoggedIn = true;
            _netEaseRestoredFromCache = false;
            UserName = profile.Nickname;
            _netEaseUserId = profile.UserId;
            // 有正在展示/加载中的具体歌单(如刚点了个性推荐的卡片)时不得覆盖创建者,
            // 也不得自动打开"我喜欢的音乐" —— 否则会与该歌单的加载代次竞争,
            // 把用户点开的歌单顶掉、创建者显示成自己(实测)。
            if (SelectedPlaylist is null)
            {
                CreatorName = profile.Nickname;
                CreatorId = profile.UserId;
            }
            AvatarUrl = profile.AvatarUrl;

            var items = await _api.GetUserPlaylistItemsAsync(profile.UserId);
            SplitNetEasePlaylists(items);
            // 此刻"我喜欢的音乐"歌单 id 已按新账号刷新,播放条可以重新判红心
            NotifyAccountChanged();
            await _musicCache.CachePlaylistListAsync(MusicSource.NetEase, UserName,
                items.Select(i => new Playlist
                {
                    Id = i.Id, Name = i.Name, CoverUrl = i.CoverUrl, TrackCount = i.TrackCount,
                    PlayCount = i.PlayCount, Source = MusicSource.NetEase, CanAddTracks = !i.Subscribed,
                }).ToList());

            // 网易云通常把“我喜欢的音乐”放在首位；自动打开它，使该入口直接呈现可用的歌单详情。
            // 仅在当前没有展示任何具体歌单、且用户正停在收藏页等待时才自动打开
            // (守卫由 MainViewModel 注入)—— 启动页是用户页,登录恢复不得把用户顶离。
            if (Playlists.Count > 0 && SelectedPlaylist is null && AutoOpenFavoritesGuard?.Invoke() != false)
                await OpenPlaylistAsync(Playlists[0]);
        }
        catch (Exception ex) when (ex is ApiException || IsConnectivityFailure(ex))
        {
            _logger.LogWarning(ex, "NetEase login restoration or library synchronization failed");
            Message = _netEaseRestoredFromCache
                ? "当前网络不可用，已恢复离线歌单"
                : $"登录失败:{ex.Message}";
            NetEaseLibraryError = "网易云音乐暂时无法同步，请检查网络或重新登录。";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static bool IsConnectivityFailure(Exception ex) =>
        ex is HttpRequestException or TaskCanceledException;

    /// <summary>构造时同步恢复轻量索引，使主导航第一次构建就能看到离线歌单。</summary>
    private void RestoreCachedLibraries()
    {
        if (_musicCache.TryGetPlaylistLibrary(MusicSource.NetEase) is { } netEase)
        {
            UserName = netEase.UserName;
            CreatorName = netEase.UserName;
            foreach (var playlist in netEase.Playlists)
                (playlist.CanAddTracks ? Playlists : NetEaseCollectedPlaylists).Add(new PlaylistItemViewModel(playlist));
            // 离线资料的可见性不依赖 Cookie；有本地凭证时才恢复账号登录外观并尝试联网验证。
            if (_cookie.MusicU is { Length: > 0 })
            {
                IsLoggedIn = true;
                _netEaseRestoredFromCache = true;
            }
        }

        if (_musicCache.TryGetPlaylistLibrary(MusicSource.QQ) is { } qq)
        {
            QqUserName = qq.UserName;
            foreach (var playlist in qq.Playlists)
                QqPlaylists.Add(new PlaylistItemViewModel(playlist));
            if (_cookie.QQCookieRaw is { Length: > 0 })
            {
                IsQqLoggedIn = true;
                _qqRestoredFromCache = true;
            }
        }
    }
}
