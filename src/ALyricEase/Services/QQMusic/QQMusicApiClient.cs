using System.Globalization;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ALyricEase.Models;
using ALyricEase.Models.Dtos;
using ALyricEase.Services.Lrc;
using ALyricEase.Services.NetEase;
using ALyricEase.Services.Network;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ALyricEase.Services.QQMusic;

/// <summary>QQ 音乐 API 客户端:u.y.qq.com musicu.fcg(JSON POST,一次一模块)+ c.y.qq.com fcg 明文 GET。
/// 上游协议参考开源 L-1124/QQMusicApi(GPL-3.0,Python)。支持 Cookie 登录(网页版 QQ 音乐的 uin + qqmusic_key,
/// SetCookie 粘贴整段 cookie 即可):登录后 VIP/320k 可播;匿名仅免费歌 128k。失败抛 ApiException。</summary>
public sealed class QQMusicApiClient : IMusicApi, IUserMusicApi
{
    private const string MusicuUrl = "https://u.y.qq.com/cgi-bin/musicu.fcg";
    private const string CBase = "https://c.y.qq.com";
    /// <summary>歌单广场分类列表(匿名可用):categoryId=10000000 = 全部,排序用 sortId。</summary>
    private const string PlaylistSquareUrl = CBase + "/splcloud/fcgi-bin/fcg_get_diss_by_tag.fcg";
    /// <summary>推荐流卡片类型里的"歌单"(300 是视频/单曲)。</summary>
    private const int FeedPlaylistCardType = 500;
    /// <summary>推荐流里"为你推荐歌单"货架的 id(201 为你打造 / 202 最近常听 / 204 更多入口)。</summary>
    private const int FeedPlaylistShelfId = 203;
    /// <summary>推荐流里"每日30首"入口卡的固定名(它的 id 每日轮换,不是编辑精选歌单)。</summary>
    private const string DailyRecommendEntryTitle = "每日30首";
    private const string PlayerReferer = "https://y.qq.com/portal/player.html";
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/125.0.0.0 Safari/537.36";
    private const int MaxCookieHeaderLength = 32 * 1024;
    /// <summary>原生凭据续签间隔，对齐 PC 客户端登录成功后起的定时器
    /// （QQMusic 22.52X：<c>SetTimer(hwnd, 1, 14400000, NULL)</c>，即 4 小时）。
    /// 实测 musickey 名义寿命 72 小时，但服务端约 55 小时就拒收，"到期前 6 小时"的窗口
    /// 永远赶不上；客户端不看剩余寿命，无脑每 4 小时在同一会话内滚一次 key。</summary>
    private static readonly TimeSpan NativeCredentialRefreshInterval = TimeSpan.FromHours(4);

    /// <summary>QQRefreshKey 不可用时退回 <c>Login</c> 续签的间隔。每次 Login 都新建登录会话，
    /// 不能按 4 小时跑，但也不能像之前那样压到 24 小时：2026-10-28 那把 key 只活了约 15 小时
    /// （00:16 拿到、15:11 已被 1000 拒收），24 小时的续签点永远等不到。
    /// 6 小时让 key 年龄多数时间停在个位数小时；代价是一天最多 4 次 Login 会话。</summary>
    private static readonly TimeSpan NativeCredentialRefreshIntervalLogin = TimeSpan.FromHours(6);
    /// <summary>续签失败后的重试间隔（同时用于已失效凭据的冷却）。业务拒绝按这个节奏退避。</summary>
    private static readonly TimeSpan NativeCredentialRefreshRetry = TimeSpan.FromMinutes(30);

    /// <summary>网络类失败（开机没网、校园网认证没完成、切网络）的快速重试间隔。
    /// 这两类失败的恢复时间完全不同：网络几秒到几分钟就回来，业务拒绝则要等半小时。</summary>
    private static readonly TimeSpan NativeCredentialRefreshRetryNetwork = TimeSpan.FromMinutes(5);

    /// <summary>后台续签心跳的检查间隔：只是一次时间比较，不发请求、不占 UI 线程。</summary>
    private static readonly TimeSpan RefreshTickInterval = TimeSpan.FromMinutes(1);

    /// <summary>QQRefreshKey 的"通道级拒绝"码：换相对/绝对 <c>expired_in</c>、换新 key 都回它，
    /// 与凭据是否新鲜无关（2026-10-28 用刚签发的手机号凭据实测得到）。
    /// 见到它就把"该通道对本账号不可用"记进 Cookie，别再拿 Login 兜底按 4 小时节奏烧登录链。</summary>
    internal const int RefreshKeyChannelRejectedCode = 40000;

    /// <summary>Cookie 元数据键：QQRefreshKey 通道已被判定不可用（换新登录时清除）。</summary>
    private const string RefreshKeyUnsupportedCookieKey = "alyric_qq_refreshkey_unsupported";

    /// <summary>专辑封面模板(albummid 填充;尺寸段 R300x300 由 CoverLoader 按需改写)。</summary>
    private const string CoverTemplate = "https://y.gtimg.cn/music/photo_new/T002R300x300M000{0}.jpg";

    private readonly HttpClient _http;
    private readonly Auth.CookieStore _cookie;
    private readonly QQMusicQrLoginService _qrLogin;
    private readonly ILogger<QQMusicApiClient> _logger;

    /// <summary>vkey 请求 guid(会话内随机数即可,与播放器侧保持一致)。</summary>
    private readonly string _guid =
        ((Random.Shared.NextInt64(int.MaxValue) * Environment.TickCount64) % 1_000_000_000).ToString();

    /// <summary>登录用户数字 uin("0" = 匿名;cookie 里形如 o123456,去前缀 o)。</summary>
    private string _uin = "0";

    /// <summary>登录密钥 qqmusic_key 的值(vkey 请求 authst 参数 + Cookie 头)。</summary>
    private string _authst = "";

    /// <summary>Android 写通道(WriteAndroidClientComm)的合成设备标识(会话内随机,服务端不校验)。</summary>
    private readonly string _androidUdid = Guid.NewGuid().ToString("N");

    /// <summary>登录态下随请求发送的完整 Cookie 头原文。</summary>
    private string _cookieHeader = "";

    /// <summary>数字 id → songmid 解析缓存(搜索/详情响应顺带填充;播放/歌词按 mid 取地址)。
    /// Song.Mid 是主路径,这里只给缺 mid 的旧入口兜底,限制容量避免长会话遍历大量歌曲后持续增长。</summary>
    private const int MaxMidCacheEntries = 4096;
    private readonly object _midCacheGate = new();
    private readonly Dictionary<long, (string Mid, LinkedListNode<long> Node)> _midById = new();
    private readonly LinkedList<long> _midLru = new();

    /// <summary>数字 id → 曲目真实存在的四档音质(详情接口查回来的结果)。播放取地址前要先知道
    /// 某一档的文件在不在(否则会把幽灵 purl 交给播放器),而详情请求比 vkey 贵,所以按曲目缓存;
    /// 满额直接清空,丢掉只是多查一次,不影响正确性。</summary>
    private const int MaxQualityLevelCacheEntries = 1024;
    private readonly object _qualityGate = new();
    private readonly Dictionary<long, IReadOnlyList<string>> _qualityLevels = new();

    /// <summary>QQ 登录凭证验证/刷新单飞锁。刷新会占用登录设备名额，同一份 Cookie
    /// 网页凭据在一个进程生命周期内最多执行一次；原生凭据按有效期提前刷新并合并并发请求。</summary>
    private readonly SemaphoreSlim _credentialGate = new(1, 1);
    private bool _credentialValidated;

    /// <summary>失败后的冷却截止时间：冷却期内不再重试，冷却过后允许再试一次
    /// （<c>1000</c> 这类通用失败码不该把整条登录链永久判死）。</summary>
    private DateTimeOffset? _credentialRefreshRetryAt;
    private DateTimeOffset _nativeCredentialRefreshAt = DateTimeOffset.MaxValue;

    /// <summary>被 QQRefreshKey 通道拒收过的 musickey。同一把 key 只试一次该通道；
    /// Login 兜底换出新 key 后自动重新尝试（通道本身可能恢复，也可能是这把 key 的问题）。</summary>
    private string _nativeRefreshKeyRejectedFor = "";

    /// <summary>QQRefreshKey 返回 1000 后的重试间隔（通用失败码先隔一次再试）。</summary>
    private TimeSpan _nativeRefreshKeyRetryDelay = TimeSpan.FromSeconds(2);

    /// <summary>该账号已确认不接受 QQRefreshKey（持久化在 Cookie 里，重启后不再白试）。</summary>
    private bool _nativeRefreshKeyUnsupported;

    public QQMusicApiClient(Auth.CookieStore cookie, ILogger<QQMusicApiClient>? logger = null)
        : this(cookie, logger, null) { }

    internal QQMusicApiClient(Auth.CookieStore cookie, ILogger<QQMusicApiClient>? logger,
        HttpMessageHandler? handler)
    {
        _logger = logger ?? NullLogger<QQMusicApiClient>.Instance;
        _cookie = cookie;
        _qrLogin = new QQMusicQrLoginService(cookie, _logger);
        _http = new HttpClient(handler ?? new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = false, // 手动管理 Cookie 头(跨域域不匹配,自动容器不可靠)
            Proxy = NetworkProxy.Instance, // 恒定实例,内部每次请求读当前设置
        });
        _http.Timeout = TimeSpan.FromSeconds(20);
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
        _http.DefaultRequestHeaders.Referrer = new Uri(PlayerReferer);
        RestoreCookie();
    }

    public MusicSource Source => MusicSource.QQ;

    public string DisplayName => "QQ音乐";

    /// <summary>是否已设置有效 QQ 音乐登录 Cookie(uin + qqmusic_key 齐全)。</summary>
    public bool IsLoggedIn => _uin != "0" && _authst.Length > 0;

    /// <summary>用手机 QQ 音乐扫码取得原生 musicid/musickey，并转换为现有请求链路可复用的 Cookie 形态。</summary>
    public async Task<QQMusicQrCredential> LoginWithQrAsync(
        IProgress<QQMusicQrLoginUpdate> progress,
        CancellationToken ct = default)
    {
        var credential = await _qrLogin.LoginAsync(progress, ct).ConfigureAwait(false);
        ApplyNativeCredential(credential);
        return credential;
    }

    /// <summary>通过 QQ 音乐 Android 原生协议发送手机号验证码。</summary>
    public Task<QQMusicPhoneCodeResult> SendPhoneCodeAsync(
        string phone, string countryCode, CancellationToken ct = default)
        => _qrLogin.SendPhoneCodeAsync(phone, countryCode, ct);

    /// <summary>通过手机号验证码取得并持久化原生 QQ 音乐凭证。</summary>
    public async Task<QQMusicQrCredential> LoginWithPhoneCodeAsync(
        string phone, string countryCode, string authCode, CancellationToken ct = default)
    {
        var credential = await _qrLogin.LoginWithPhoneCodeAsync(phone, countryCode, authCode, ct)
            .ConfigureAwait(false);
        ApplyNativeCredential(credential, isPhoneLogin: true);
        return credential;
    }

    /// <summary>两种原生登录共用同一保存路径，保留服务端提供的刷新信息与有效期。</summary>
    internal void ApplyNativeCredential(QQMusicQrCredential credential, bool isPhoneLogin = false)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["uin"] = credential.MusicId,
            ["qqmusic_uin"] = credential.MusicId,
            ["qm_keyst"] = credential.MusicKey,
            ["qqmusic_key"] = credential.MusicKey,
            ["tmeLoginType"] = credential.LoginType.ToString(CultureInfo.InvariantCulture),
        };
        AddCredentialUpdate(values, "psrf_qqopenid", credential.OpenId);
        AddCredentialUpdate(values, "psrf_qqaccess_token", credential.AccessToken);
        AddCredentialUpdate(values, "psrf_qqrefresh_token", credential.RefreshToken);
        AddCredentialUpdate(values, "psrf_qqrefresh_key", credential.RefreshKey);
        AddCredentialUpdate(values, "psrf_qqunionid", credential.UnionId);
        AddCredentialUpdate(values, "euin", credential.EncryptUin);
        AddCredentialUpdate(values, "psrf_access_token_expiresAt", credential.ExpiredAt.ToString(CultureInfo.InvariantCulture));
        AddCredentialUpdate(values, "psrf_musickey_createtime", credential.MusicKeyCreateTime.ToString(CultureInfo.InvariantCulture));
        AddCredentialUpdate(values, "alyric_qq_key_expires_in", credential.KeyExpiresIn.ToString(CultureInfo.InvariantCulture));
        values["alyric_native_login"] = isPhoneLogin ? "phone" : "qr";
        SetCookie(UpdateCookieHeader("", values));
        // 登录服务刚验证过同一把 key，无需立刻用 Web comm 再验一次。
        _credentialValidated = true;
        _credentialRefreshRetryAt = null;
        _nativeRefreshKeyRejectedFor = "";
        _logger.LogInformation(
            "QQ native credentials applied. LoginMethod={LoginMethod} LoginType={LoginType} HasRefreshKey={HasRefreshKey} HasRefreshToken={HasRefreshToken} HasAccessToken={HasAccessToken} HasOpenId={HasOpenId} KeyCreatedAt={KeyCreatedAt} KeyExpiresInSeconds={KeyExpiresInSeconds}",
            isPhoneLogin ? "phone" : "qr", credential.LoginType, credential.RefreshKey.Length > 0,
            credential.RefreshToken.Length > 0, credential.AccessToken.Length > 0, credential.OpenId.Length > 0,
            credential.MusicKeyCreateTime, credential.KeyExpiresIn);
    }

    /// <summary>设置 QQ 音乐登录凭证:解析 uin 与 qqmusic_key(容忍网页整段 Cookie 或扫码生成的原生 Cookie),
    /// 校验齐全后把原文持久化。网页 Cookie 会保留全部附加字段；扫码凭证携带原生 tmeLoginType。
    /// 格式不对抛 ApiException。</summary>
    public void SetCookie(string rawCookie)
    {
        rawCookie = rawCookie.Trim();
        if (rawCookie.Length == 0) throw new ApiException("QQ Cookie 为空", -1);
        if (!IsSafeCookieHeader(rawCookie))
            throw new ApiException("QQ Cookie 格式无效或内容过长", -1);

        var uin = ExtractCookieValue(rawCookie, "uin");
        if (uin is null || !uin.TrimStart('o').All(char.IsDigit) || uin.TrimStart('o').Length == 0)
            throw new ApiException("Cookie 中未找到有效的 uin", -1);
        var key = ExtractCookieValue(rawCookie, "qqmusic_key") ?? ExtractCookieValue(rawCookie, "qm_keyst");
        if (string.IsNullOrEmpty(key))
            throw new ApiException("Cookie 中未找到 qqmusic_key(或 qm_keyst)", -1);

        _uin = uin.TrimStart('o');
        _authst = key;
        _cookieHeader = rawCookie; // 保留原文:账号接口依赖 p_skey/euin 等附加字段
        // 换号后已喜欢集合/tid/会员状态缓存全部失效
        _accountGeneration++; // 连带作废在途的懒加载结果
        _likedDissTid = 0;
        _likedIds = null;
        _likedLoading = false;
        _likedLoadTask = null;
        _vipLoaded = false;
        _vipLoading = false;
        IsVip = false;
        ResetVipDetails();
        _credentialValidated = false;
        _credentialRefreshRetryAt = null;
        _nativeRefreshKeyUnsupported = false;
        _nativeRefreshKeyRejectedFor = "";
        ScheduleNativeCredentialRefresh();
        _cookie.QQCookieRaw = rawCookie;
        _cookie.Save();
        // 这条路径以前一句话都不记，凭据存档被谁、什么时候换掉完全查不出来
        // （2026-12-02：cookie.json 在 15:15 被改写、key 创建时间=15:15:03，却没有 Login/续签日志、
        // 也没写 qq-device.json ⇒ 只可能是这里）。以后至少能看到时间点与凭据形态。
        _logger.LogInformation(
            "QQ raw cookie stored. Uin={Uin} KeyCreatedAt={KeyCreatedAt} HasRefreshKey={HasRefreshKey} " +
            "NativeMarker={NativeMarker} LoginType={LoginType}",
            Auth.CookieStore.Mask(_uin), ExtractCookieValue(rawCookie, "psrf_musickey_createtime") ?? "(缺)",
            ExtractCookieValue(rawCookie, "psrf_qqrefresh_key") is { Length: > 0 },
            ExtractCookieValue(rawCookie, "alyric_native_login") ?? "(缺)",
            ExtractCookieValue(rawCookie, "tmeLoginType") ?? "(缺)");
    }

    /// <summary>退出登录:清除本地持久化的 QQ Cookie。</summary>
    public void ClearCookie()
    {
        _uin = "0";
        _authst = "";
        _cookieHeader = "";
        // 登出后已喜欢集合/tid/会员状态缓存失效
        _accountGeneration++; // 连带作废在途的懒加载结果
        _likedDissTid = 0;
        _likedIds = null;
        _likedLoading = false;
        _likedLoadTask = null;
        _vipLoaded = false;
        _vipLoading = false;
        IsVip = false;
        ResetVipDetails();
        _credentialValidated = false;
        _credentialRefreshRetryAt = null;
        _nativeCredentialRefreshAt = DateTimeOffset.MaxValue;
        if (_cookie.QQCookieRaw is not null)
        {
            _cookie.QQCookieRaw = null;
            _cookie.Save();
        }
    }

    private void RestoreCookie()
    {
        try
        {
            if (_cookie.QQCookieRaw is not { Length: > 0 } raw) return;
            if (!IsSafeCookieHeader(raw))
            {
                ClearCookie();
                return;
            }
            var uin = ExtractCookieValue(raw, "uin");
            var key = ExtractCookieValue(raw, "qqmusic_key") ?? ExtractCookieValue(raw, "qm_keyst");
            var normalizedUin = uin?.TrimStart('o') ?? "";
            if (normalizedUin.Length == 0 || !normalizedUin.All(char.IsDigit) || string.IsNullOrEmpty(key))
            {
                ClearCookie();
                return;
            }
            _uin = normalizedUin;
            _authst = key!;
            _cookieHeader = raw;
            _credentialValidated = false;
            _credentialRefreshRetryAt = null;
            _nativeRefreshKeyUnsupported =
                string.Equals(ExtractCookieValue(raw, RefreshKeyUnsupportedCookieKey), "1", StringComparison.Ordinal);
            ScheduleNativeCredentialRefresh();
        }
        catch
        {
            // 存档损坏按匿名处理，并尽力清掉坏值，避免每次启动重复解析。
            ClearCookie();
        }
    }

    private static bool IsSafeCookieHeader(string raw)
        => raw.Length is > 0 and <= MaxCookieHeaderLength
           && raw.IndexOfAny(['\r', '\n', '\0']) < 0;

    /// <summary>从 cookie 串取指定键的值(大小写敏感键名,容忍空格与分号分隔)。</summary>
    private static string? ExtractCookieValue(string raw, string name)
    {
        foreach (var part in raw.Split(';'))
        {
            var kv = part.Split('=', 2);
            if (kv.Length != 2) continue;
            if (!kv[0].Trim().Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            var v = kv[1].Trim();
            if (v.Length > 0) return v;
        }
        return null;
    }

    /// <summary>登录/恢复登录时由服务端确认 musickey 是否仍有效；失效时用 Cookie 中的
    /// 刷新信息续签并持久化；原生凭据接近到期时提前刷新。不能用 VIP 接口的全 0 结果判断过期。</summary>
    public async Task EnsureCredentialValidAsync(CancellationToken ct = default)
    {
        if (!IsLoggedIn)
            throw new ApiException("QQ 音乐尚未登录", 104401);
        if (_credentialValidated && DateTimeOffset.UtcNow < _nativeCredentialRefreshAt) return;

        await _credentialGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_credentialValidated && DateTimeOffset.UtcNow < _nativeCredentialRefreshAt) return;
            var checkCode = await CheckCredentialExpiredCoreAsync(ct).ConfigureAwait(false);
            if (checkCode == 0)
            {
                _credentialValidated = true;
                await RefreshNativeCredentialIfDueAsync(ct).ConfigureAwait(false);
                return;
            }

            if (_credentialRefreshRetryAt is { } retryAt && DateTimeOffset.UtcNow < retryAt)
            {
                _logger.LogWarning(
                    "QQ credential refresh skipped after previous failed attempt. RetryAt={RetryAt} Code={Code}",
                    retryAt, checkCode);
                // 冷却期内不重试，但要把服务端的真实码带回：这里若伪造成 104401，调用方会当
                // "凭据作废"把存档删掉（2026-10-28 就是这样把还能救的 refresh_key 清了的）。
                throw new ApiException("QQ 音乐登录凭证已失效，请重新登录", checkCode);
            }

            // 在发请求前就置位：网络中断时无法确认服务端是否已占用设备名额，不能盲目重发；
            // 但只冷却到 NativeCredentialRefreshRetry，通用失败码过后还有自愈机会。
            _credentialRefreshRetryAt = DateTimeOffset.UtcNow + NativeCredentialRefreshRetry;
            await RefreshCredentialCoreAsync(ct, "expired").ConfigureAwait(false);

            checkCode = await CheckCredentialExpiredCoreAsync(ct).ConfigureAwait(false);
            if (checkCode != 0)
                throw new ApiException("QQ 音乐凭证刷新后仍无效，请重新登录", checkCode);
            _credentialValidated = true;
            _credentialRefreshRetryAt = null;
            _logger.LogInformation("QQ credential refresh confirmed. Reason={Reason}", "expired");
        }
        finally
        {
            _credentialGate.Release();
        }
    }

    /// <summary>把"该账号不接受 QQRefreshKey"写进 Cookie 元数据并落盘，重启后不再重复尝试。</summary>
    private void SetNativeRefreshKeyUnsupported(bool unsupported)
    {
        _nativeRefreshKeyUnsupported = unsupported;
        if (_cookieHeader.Length == 0) return;
        _cookieHeader = UpdateCookieHeader(_cookieHeader,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [RefreshKeyUnsupportedCookieKey] = unsupported ? "1" : "0",
            });
        _cookie.QQCookieRaw = _cookieHeader;
        _cookie.Save();
    }

    private void ScheduleNativeCredentialRefresh()
    {
        _nativeCredentialRefreshAt = DateTimeOffset.MaxValue;
        var credential = ReadCredentialSnapshot();
        var maxSeconds = DateTimeOffset.MaxValue.ToUnixTimeSeconds();
        if (!credential.IsNativeLogin) return;
        if (credential.RefreshKey.Length == 0 ||
            credential.MusicKeyCreateTime <= 0 || credential.KeyExpiresIn <= 0 ||
            credential.KeyExpiresIn > maxSeconds ||
            credential.MusicKeyCreateTime > maxSeconds - credential.KeyExpiresIn)
        {
            _logger.LogInformation(
                "QQ native credential refresh schedule unavailable. HasRefreshKey={HasRefreshKey} KeyCreatedAt={KeyCreatedAt} KeyExpiresInSeconds={KeyExpiresInSeconds}",
                credential.RefreshKey.Length > 0, credential.MusicKeyCreateTime, credential.KeyExpiresIn);
            return;
        }
        // 与 PC 客户端一致：不看剩余寿命，从 key 创建时间起按固定间隔滚一次 key。
        // QQRefreshKey 可用时 4 小时（对齐客户端定时器）；该通道对本账号不可用时退回 Login，
        // 间隔放宽到 6 小时——Login 每次都新建会话，不能按 4 小时跑，但也追得上最短的实测寿命（约 15 小时）。
        // 寿命比间隔还短的凭据取半程，避免一开始就落在"已过点"。
        var interval = TimeSpan.FromSeconds(Math.Min(
            (_nativeRefreshKeyUnsupported ? NativeCredentialRefreshIntervalLogin : NativeCredentialRefreshInterval)
            .TotalSeconds, credential.KeyExpiresIn / 2d));
        var refreshAt = DateTimeOffset.FromUnixTimeSeconds(credential.MusicKeyCreateTime) + interval;
        // 已经过了时点（应用关了几天/上次续签失败）：下次请求立刻续签，别再等。
        if (refreshAt < DateTimeOffset.UtcNow) refreshAt = DateTimeOffset.UtcNow;
        _nativeCredentialRefreshAt = refreshAt;
        _logger.LogInformation(
            "QQ native credential refresh scheduled. RefreshAt={RefreshAt} ExpiresAt={ExpiresAt} LoginType={LoginType}",
            _nativeCredentialRefreshAt, DateTimeOffset.FromUnixTimeSeconds(
                credential.MusicKeyCreateTime + credential.KeyExpiresIn), credential.LoginType);
    }

    private async Task RefreshNativeCredentialIfDueAsync(CancellationToken ct)
    {
        if (DateTimeOffset.UtcNow < _nativeCredentialRefreshAt) return;
        var previousKey = _authst;
        _nativeCredentialRefreshAt = DateTimeOffset.UtcNow + NativeCredentialRefreshRetry;
        try
        {
            // 例行续签只有在"已知 QQRefreshKey 不可用"时才允许用 Login 兜底（那时节奏是 24 小时）；
            // 通道还有效时按 4 小时跑，绝不能每 4 小时消耗一次登录链。
            await RefreshCredentialCoreAsync(ct, "approaching-expiry",
                allowLoginFallback: _nativeRefreshKeyUnsupported).ConfigureAwait(false);
            var checkCode = await CheckCredentialExpiredCoreAsync(ct).ConfigureAwait(false);
            if (checkCode != 0)
                throw new ApiException("QQ 音乐凭证刷新后仍无效，请重新登录", checkCode);
            _credentialValidated = true;
            _logger.LogInformation("QQ credential refresh confirmed. Reason={Reason}", "approaching-expiry");
            // 服务端有时返回相同 key/有效期，避免立刻对同一份凭据再次发起刷新。
            if (_nativeCredentialRefreshAt <= DateTimeOffset.UtcNow)
                _nativeCredentialRefreshAt = DateTimeOffset.UtcNow + NativeCredentialRefreshRetry;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && _authst == previousKey &&
                                   ex is ApiException or HttpRequestException or OperationCanceledException)
        {
            // 网络类失败（开机没网、校园网认证尚未完成、切网络）几分钟内就会自愈，
            // 5 分钟后再试；业务拒绝（40000/1000…）维持半小时，别把服务端当靶子。
            // 2026-12-02：12:04 续签卡在取设备指纹的 5 秒超时上，之后三小时没有 QQ 请求，
            // 30 分钟的重试点一次都没触发，key 就这么老死了。
            if (ex is HttpRequestException or OperationCanceledException)
                _nativeCredentialRefreshAt = DateTimeOffset.UtcNow + NativeCredentialRefreshRetryNetwork;
            // 刚通过服务端校验的旧 key 继续使用；刷新抖动不登出，也不逐请求重试。
            _logger.LogWarning(
                "QQ early credential refresh deferred; using validated credentials. RetryAt={RetryAt} ErrorType={ErrorType} Code={Code}",
                _nativeCredentialRefreshAt, ex.GetType().Name, (ex as ApiException)?.Code);
        }
    }

    /// <summary>后台续签心跳：每分钟看一次，只在"真该续签且凭据还活着"时才发请求。
    /// 续签本身是按需触发的（只挂在 QQ 业务请求上），QQ 长时间不用时没有任何触发点：
    /// 2026-12-02 12:04 续签因开机没网失败，之后三小时只放网易云，重试机会为零 ⇒ key 老死。
    /// 空闲时这里只有一次 <see cref="DateTimeOffset"/> 比较，不占 UI 线程、不发请求。</summary>
    public async Task RunRefreshLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(RefreshTickInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                await TickRefreshAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 应用退出：静默结束。
        }
    }

    /// <summary>心跳的单次执行体（internal 供 <c>--qq-native-refresh</c> 回归直接驱动）。</summary>
    internal async Task TickRefreshAsync(CancellationToken ct)
    {
        if (!IsLoggedIn) return;
        var now = DateTimeOffset.UtcNow;
        if (now < _nativeCredentialRefreshAt) return;
        // 已失效且刚失败过：冷却期内连校验请求也别发（冷却门反正会直接拒）。
        if (_credentialRefreshRetryAt is { } retryAt && now < retryAt) return;
        try
        {
            await EnsureCredentialValidAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 失败本身已在 EnsureCredentialValidAsync / RefreshNativeCredentialIfDueAsync 里记过，
            // 这里只留一行心跳级记录，避免日志噪音。
            _logger.LogInformation("QQ background refresh tick failed. ErrorType={ErrorType} Code={Code}",
                ex.GetType().Name, (ex as ApiException)?.Code);
        }
    }

    /// <summary>这些错误无法靠重试恢复；启动恢复登录时可清除旧凭证并引导重新登录。</summary>
    public static bool RequiresFreshLogin(int code)
        => code is 1000 or 104400 or 104401 or 20279;

    /// <summary>是否该丢弃本地凭据。<c>1000</c> 是通用失败码（频率限制、网络抖动、参数不匹配都返它），
    /// 凭据里唯一能自愈的是 refresh_key，清掉就再没有续签机会 ⇒ 只保留提示，不删存档。</summary>
    public static bool ShouldDiscardCredential(int code)
        => code is 104400 or 104401 or 20279;

    /// <summary>红心等 asset 写操作失败时是否应引导重登:除常规失效码外,写通道(ag-1)把
    /// "凭证不被写接口接受"一律归并为 80105 —— 2026-09 实测:校验/读接口全部通过、key 为
    /// 刷新补发的新 key 时写仍被拒,此时重登换全新网页凭证是唯一自愈手段。</summary>
    public static bool ShouldPromptRelogin(int code)
        => RequiresFreshLogin(code) || code == 80105;

    /// <summary>红心/账号写操作触发重登引导时,登录弹层底部显示的提示文案(两处 UI 保持一致)。</summary>
    public const string ReloginHintText = "QQ 音乐登录凭证需要更新，请重新登录";

    /// <summary>校验 musickey 是否仍被服务端接受。<c>0</c> = 有效；非 0 是服务端给的失效码。
    /// 不能只回 bool：<c>1000</c>（限频/风控/通用失败）与 <c>104401</c>（凭据作废）后面的处理完全不同。</summary>
    private async Task<int> CheckCredentialExpiredCoreAsync(CancellationToken ct)
    {
        var credential = ReadCredentialSnapshot();
        _logger.LogInformation("QQ credential validation started. IsNative={IsNative} LoginType={LoginType}",
            credential.IsNativeLogin, credential.LoginType);
        try
        {
            var code = await CheckCredentialExpiredAsync(credential, ct).ConfigureAwait(false);
            _logger.Log(code == 0 ? LogLevel.Information : LogLevel.Warning,
                "QQ credential validation completed. Code={Code} KeyAgeHours={KeyAgeHours} IsNative={IsNative} LoginType={LoginType}",
                code, KeyAgeHours(credential), credential.IsNativeLogin, credential.LoginType);
            return code;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.LogInformation("QQ credential validation cancelled");
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("QQ credential validation failed. ErrorType={ErrorType} Code={Code}",
                ex.GetType().Name, (ex as ApiException)?.Code);
            throw;
        }
    }

    /// <summary>musickey 已活了多久（小时）。提前续签窗口靠它定，因此每次校验都记下来：
    /// key 的实际寿命在不同账号/不同时段差别很大（实测 15h 与 55h 都出现过），
    /// 没有这条读数就只能靠猜。0 表示凭据里没有创建时间。</summary>
    private static string KeyAgeHours(CredentialSnapshot credential)
        => credential.MusicKeyCreateTime > 0
            ? ((DateTimeOffset.UtcNow.ToUnixTimeSeconds() - credential.MusicKeyCreateTime) / 3600d)
            .ToString("0.0", CultureInfo.InvariantCulture)
            : "unknown";

    private async Task<int> CheckCredentialExpiredAsync(CredentialSnapshot credential, CancellationToken ct)
    {
        if (credential.IsNativeLogin)
            return await _qrLogin.CheckStoredCredentialAsync(
                credential.StrMusicId, credential.MusicKey, credential.LoginType, ct).ConfigureAwait(false);

        using var doc = await PostCredentialRequestAsync(
            "music.UserInfo.userInfoServer", "GetLoginUserInfo", _ => { }, credential.LoginType, ct)
            .ConfigureAwait(false);
        var code = PickCredentialCode(doc.RootElement);
        if (code < 0)
            throw new ApiException("QQ 音乐凭证验证响应异常", -2);
        return code;
    }

    /// <summary>用 Cookie 中的刷新信息强制续期一次凭证并落盘(internal:诊断探针需要
    /// 绕过"校验通过才续期"的门槛,验证续期后的 key 是否恢复写权限)。失败抛 ApiException。
    /// <paramref name="expiredInOverride"/> 供 <c>--qqrefreshkey</c> 对照 <c>expired_in</c> 的单位。</summary>
    internal Task RefreshCredentialForProbeAsync(CancellationToken ct, long expiredInOverride = 0)
        => RefreshCredentialCoreAsync(ct, "manual", expiredInOverride);

    private async Task RefreshCredentialCoreAsync(CancellationToken ct, string reason = "manual",
        long expiredInOverride = 0, bool allowLoginFallback = true)
    {
        var credential = ReadCredentialSnapshot();
        var generation = _accountGeneration;
        var watch = Stopwatch.StartNew();
        _logger.LogInformation(
            "QQ credential refresh started. Reason={Reason} IsNative={IsNative} LoginType={LoginType} HasRefreshKey={HasRefreshKey} HasRefreshToken={HasRefreshToken}",
            reason, credential.IsNativeLogin, credential.LoginType, credential.RefreshKey.Length > 0,
            credential.RefreshToken.Length > 0);
        _logger.LogInformation(
            "QQ credential refresh authorization snapshot. AccessExpiresAt={AccessExpiresAt} AccessExpired={AccessExpired} MusicKeyCreatedAt={MusicKeyCreatedAt} KeyExpiresInSeconds={KeyExpiresInSeconds}",
            credential.ExpiredAt, credential.ExpiredAt > 0 && credential.ExpiredAt <= DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            credential.MusicKeyCreateTime, credential.KeyExpiresIn);
        try
        {
            await RefreshCredentialRequestCoreAsync(credential, generation, ct, expiredInOverride, allowLoginFallback)
                .ConfigureAwait(false);
            _logger.LogInformation("QQ credential refresh response applied. Reason={Reason} ElapsedMs={ElapsedMs}",
                reason, watch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.LogInformation("QQ credential refresh cancelled. Reason={Reason} ElapsedMs={ElapsedMs}",
                reason, watch.ElapsedMilliseconds);
            throw;
        }
        catch (Exception ex)
        {
            // 不传异常文本：网络异常可能包含带凭据的请求 URL。
            _logger.LogWarning(
                "QQ credential refresh failed. Reason={Reason} IsNative={IsNative} ErrorType={ErrorType} Code={Code} ElapsedMs={ElapsedMs}",
                reason, credential.IsNativeLogin, ex.GetType().Name, (ex as ApiException)?.Code, watch.ElapsedMilliseconds);
            throw;
        }
    }

    private async Task RefreshCredentialRequestCoreAsync(CredentialSnapshot credential, int generation,
        CancellationToken ct, long expiredInOverride = 0, bool allowLoginFallback = true)
    {
        if (credential.IsNativeLogin)
        {
            var nativeCredential = new QQMusicQrCredential(credential.StrMusicId, credential.MusicKey,
                credential.LoginType, "", "")
            {
                OpenId = credential.OpenId,
                AccessToken = credential.AccessToken,
                RefreshToken = credential.RefreshToken,
                RefreshKey = credential.RefreshKey,
                UnionId = credential.UnionId,
                ExpiredAt = credential.ExpiredAt,
            };
            // 先走 QQRefreshKey（同一登录会话内换 key，不动登录链）；它被拒或不可用才用
            // Login 重建会话。登录链走满后 Login 一律回 1000，是 2026-10 那次"第 4 次就断"的成因。
            if (credential.RefreshKey.Length > 0 && _nativeRefreshKeyRejectedFor != credential.MusicKey)
            {
                var attempt = await TryRefreshWithRefreshKeyAsync(nativeCredential, ct, expiredInOverride)
                    .ConfigureAwait(false);
                if (attempt.Data is { } refreshedData)
                {
                    ApplyRefreshedCredentialIfCurrent(refreshedData, credential, generation);
                    if (_nativeRefreshKeyUnsupported) SetNativeRefreshKeyUnsupported(false);
                    return;
                }
                // 40000 = 通道级拒绝：换相对/绝对 expired_in、换 appid/comm.ct、甚至换个不存在的
                // method 都回同一个码（2026-10-28 真机对照），说明服务端没给这套客户端身份路由这个方法。
                // 记住它并持久化，例行续签改走 Login + 6 小时节奏。
                // 其他码（1000/104604/104401…）当次失败但下次照试，不打标记。
                if (attempt.Code == RefreshKeyChannelRejectedCode)
                {
                    _nativeRefreshKeyRejectedFor = credential.MusicKey;
                    if (!_nativeRefreshKeyUnsupported)
                    {
                        _logger.LogWarning("QQ native refresh key channel unsupported for this account. Code={Code}",
                            attempt.Code);
                        SetNativeRefreshKeyUnsupported(true);
                        ScheduleNativeCredentialRefresh();
                    }
                }
            }
            if (!allowLoginFallback)
            {
                // 例行续签（key 还活着）不消耗登录链：Login 兜底只留给"已经失效"的路径。
                throw new ApiException("QQRefreshKey 通道不可用，跳过本次例行续签", RefreshKeyChannelRejectedCode);
            }
            var nativeData = await _qrLogin.RefreshStoredCredentialAsync(nativeCredential, ct).ConfigureAwait(false);
            ApplyRefreshedCredentialIfCurrent(nativeData, credential, generation);
            return;
        }
        if (credential.OpenId.Length == 0 || credential.RefreshToken.Length == 0 ||
            (credential.LoginType == 2 && credential.AccessToken.Length == 0))
        {
            throw new ApiException("QQ 音乐凭证已过期，Cookie 缺少刷新字段，请在网页版重新登录后粘贴新 Cookie", 104401);
        }

        using var doc = await PostCredentialRequestAsync(
            "music.login.LoginServer", "Login", p =>
            {
                p.WriteString("openid", credential.OpenId);
                if (credential.LoginType != 1)
                    p.WriteString("access_token", credential.AccessToken);
                p.WriteString("refresh_token", credential.RefreshToken);
                if (credential.LoginType == 2)
                {
                    p.WriteNumber("expired_in", credential.ExpiredAt);
                    p.WriteNumber("musicid", credential.MusicId);
                }
                else
                {
                    p.WriteString("str_musicid", credential.StrMusicId);
                    if (credential.LoginType != 1)
                        p.WriteNumber("musicid", credential.MusicId);
                    p.WriteString("unionid", credential.UnionId);
                }
                p.WriteString("musickey", credential.MusicKey);
                p.WriteString("refresh_key", credential.RefreshKey);
                p.WriteNumber("loginMode", 2);
            }, credential.LoginType, ct).ConfigureAwait(false);

        var code = PickCredentialCode(doc.RootElement);
        if (code != 0)
        {
            var message = TryPickCredentialMessage(doc.RootElement);
            if (code == 20279)
                throw new ApiException("QQ 音乐登录设备数已达上限，请在 QQ 设置中移除设备或重新登录", code);
            if (code is 1000 or 104400 or 104401)
                throw new ApiException("QQ 音乐刷新凭证失败，请在网页版重新登录后粘贴新 Cookie", code);
            throw new ApiException(message is { Length: > 0 }
                ? $"QQ 音乐刷新凭证失败：{message}"
                : $"QQ 音乐刷新凭证失败(code={code})", code);
        }

        var data = TryGetPath(doc.RootElement, "req_0", "data");
        if (data is not { ValueKind: JsonValueKind.Object })
            throw new ApiException("QQ 音乐刷新凭证响应缺少数据", -2);
        ApplyRefreshedCredentialIfCurrent(data.Value, credential, generation);
    }

    /// <summary>QQRefreshKey 通道：成功返回响应数据；通道本身不可用时返回 null，由调用方回落到
    /// <c>Login</c>。<c>1000</c> 是通用失败码（频率限制/参数不匹配/会话抖动都会返它），先隔一次再试，
    /// 因为这条通道不像 Login 那样每次都消耗登录链，重试成本只是一次请求。</summary>
    private async Task<(JsonElement? Data, int Code)> TryRefreshWithRefreshKeyAsync(
        QQMusicQrCredential credential, CancellationToken ct, long expiredInOverride = 0)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var data = await _qrLogin.RefreshStoredCredentialWithRefreshKeyAsync(credential, ct, expiredInOverride)
                    .ConfigureAwait(false);
                _logger.LogInformation("QQ native refresh key channel accepted. Attempt={Attempt}", attempt);
                return (data, 0);
            }
            catch (ApiException ex) when (ex.Code == 1000 && attempt == 1)
            {
                _logger.LogWarning(
                    "QQ native refresh key channel returned 1000; retrying once. DelayMs={DelayMs}",
                    (int)_nativeRefreshKeyRetryDelay.TotalMilliseconds);
                await Task.Delay(_nativeRefreshKeyRetryDelay, ct).ConfigureAwait(false);
            }
            catch (ApiException ex)
            {
                // 这里不决定是否回落 Login：4 小时的例行续签不允许消耗登录链，由调用方决定。
                _logger.LogWarning("QQ native refresh key channel unavailable. Code={Code}", ex.Code);
                return (null, ex.Code);
            }
        }
    }

    /// <summary>诊断探针用：把 QQRefreshKey 的响应按生产路径（字段合并 + 落盘 + 重排期）写回，
    /// 避免探针换出新 key 后应用还拿着旧 refresh_key。</summary>
    internal void ApplyRefreshedCredentialForProbe(JsonElement data)
        => ApplyRefreshedCredentialIfCurrent(data, ReadCredentialSnapshot(), _accountGeneration);

    private void ApplyRefreshedCredentialIfCurrent(JsonElement data, CredentialSnapshot previous, int generation)
    {
        if (_accountGeneration != generation)
        {
            _logger.LogInformation("QQ credential refresh response discarded because account changed");
            throw new ApiException("QQ 音乐账号已切换，请重试", -2);
        }
        ApplyRefreshedCredential(data, previous);
    }

    private CredentialSnapshot ReadCredentialSnapshot()
    {
        var musicIdText = ExtractCookieValue(_cookieHeader, "uin")?.TrimStart('o') ?? _uin;
        _ = long.TryParse(musicIdText, out var musicId);
        var musicKey = ExtractCookieValue(_cookieHeader, "qm_keyst")
                       ?? ExtractCookieValue(_cookieHeader, "qqmusic_key")
                       ?? _authst;
        var loginType = ParseCookieLong("tmeLoginType");
        if (loginType == 0) loginType = musicKey.StartsWith("W_X", StringComparison.Ordinal) ? 1 : 2;
        return new CredentialSnapshot
        {
            MusicId = musicId,
            StrMusicId = musicIdText,
            MusicKey = musicKey,
            EncryptUin = ExtractCookieValue(_cookieHeader, "euin") ?? "",
            LoginType = (int)loginType,
            OpenId = ExtractCookieValue(_cookieHeader, "psrf_qqopenid") ?? "",
            AccessToken = ExtractCookieValue(_cookieHeader, "psrf_qqaccess_token") ?? "",
            RefreshToken = ExtractCookieValue(_cookieHeader, "psrf_qqrefresh_token") ?? "",
            RefreshKey = ExtractCookieValue(_cookieHeader, "psrf_qqrefresh_key") ?? "",
            UnionId = ExtractCookieValue(_cookieHeader, "psrf_qqunionid") ?? "",
            ExpiredAt = ParseCookieLong("psrf_access_token_expiresAt"),
            MusicKeyCreateTime = ParseCookieLong("psrf_musickey_createtime"),
            KeyExpiresIn = ParseCookieLong("alyric_qq_key_expires_in"),
            IsNativePhoneLogin = string.Equals(
                ExtractCookieValue(_cookieHeader, "alyric_native_login"), "phone", StringComparison.Ordinal),
            IsNativeLogin = loginType == 6 ||
                ExtractCookieValue(_cookieHeader, "alyric_native_login") is "phone" or "qr",
        };
    }

    private long ParseCookieLong(string name)
        => long.TryParse(ExtractCookieValue(_cookieHeader, name), out var value) ? value : 0;

    private void ApplyRefreshedCredential(JsonElement data, CredentialSnapshot previous)
    {
        var musicKey = PickString(data, "musickey");
        var musicId = PickLongFlexible(data, "musicid");
        var strMusicId = PickString(data, "str_musicid");
        if (musicId == 0 && long.TryParse(strMusicId, out var parsedId)) musicId = parsedId;
        if (musicId == 0) musicId = previous.MusicId;
        if (strMusicId.Length == 0) strMusicId = musicId.ToString();
        if (musicKey.Length == 0 || musicId == 0)
            throw new ApiException("QQ 音乐刷新响应未返回有效 musickey", -2);

        var updates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["uin"] = strMusicId,
            ["qqmusic_uin"] = strMusicId,
            ["qm_keyst"] = musicKey,
            ["qqmusic_key"] = musicKey,
        };
        AddCredentialUpdate(updates, "euin", PickString(data, "encryptUin"));
        AddCredentialUpdate(updates, "psrf_qqopenid", PickString(data, "openid"));
        AddCredentialUpdate(updates, "psrf_qqaccess_token", PickString(data, "access_token"));
        AddCredentialUpdate(updates, "psrf_qqrefresh_token", PickString(data, "refresh_token"));
        AddCredentialUpdate(updates, "psrf_qqrefresh_key", PickString(data, "refresh_key"));
        AddCredentialUpdate(updates, "psrf_qqunionid", PickString(data, "unionid"));
        AddCredentialUpdate(updates, "psrf_access_token_expiresAt", PickLongFlexible(data, "expired_at").ToString());
        AddCredentialUpdate(updates, "psrf_musickey_createtime", PickLongFlexible(data, "musickeyCreateTime").ToString());
        AddCredentialUpdate(updates, "alyric_qq_key_expires_in", PickLongFlexible(data, "keyExpiresIn").ToString());
        if (musicKey != previous.MusicKey && PickLongFlexible(data, "musickeyCreateTime") <= 0)
            updates["psrf_musickey_createtime"] = "0"; // 新 key 没有创建时间时不能沿用旧时间推算寿命。
        if (musicKey != previous.MusicKey && PickLongFlexible(data, "keyExpiresIn") <= 0)
            updates["alyric_qq_key_expires_in"] = "0";
        var loginType = PickLongFlexible(data, "loginType");
        updates["tmeLoginType"] = (loginType > 0 ? loginType : previous.LoginType).ToString();

        _uin = strMusicId.TrimStart('o');
        _authst = musicKey;
        _cookieHeader = UpdateCookieHeader(_cookieHeader, updates);
        LogCredentialRefreshChanges(data, previous, ReadCredentialSnapshot());
        _cookie.QQCookieRaw = _cookieHeader;
        _cookie.Save(); // 刷新成功后必须先落盘，后续请求才可继续。
        _credentialValidated = false;
        ScheduleNativeCredentialRefresh();

        _accountGeneration++; // 凭证已换,作废在途的懒加载结果
        _likedDissTid = 0;
        _likedIds = null;
        _likedLoading = false;
        _likedLoadTask = null;
        _vipLoaded = false;
        _vipLoading = false;
        IsVip = false;
    }

    private void LogCredentialRefreshChanges(JsonElement data, CredentialSnapshot previous, CredentialSnapshot current)
    {
        _logger.LogInformation(
            "QQ credential refresh field changes. MusicKeyState={MusicKeyState} AccessTokenState={AccessTokenState} RefreshTokenState={RefreshTokenState} RefreshKeyState={RefreshKeyState} OpenIdState={OpenIdState} UnionIdState={UnionIdState}",
            RefreshFieldState(data, "musickey", previous.MusicKey),
            RefreshFieldState(data, "access_token", previous.AccessToken),
            RefreshFieldState(data, "refresh_token", previous.RefreshToken),
            RefreshFieldState(data, "refresh_key", previous.RefreshKey),
            RefreshFieldState(data, "openid", previous.OpenId),
            RefreshFieldState(data, "unionid", previous.UnionId));
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        _logger.LogInformation(
            "QQ credential refresh expiry changes. PreviousAccessExpiresAt={PreviousAccessExpiresAt} ReturnedAccessExpiresAt={ReturnedAccessExpiresAt} EffectiveAccessExpiresAt={EffectiveAccessExpiresAt} AccessExpiryChanged={AccessExpiryChanged} AccessExpiredBefore={AccessExpiredBefore} AccessExpiredAfter={AccessExpiredAfter} PreviousKeyCreatedAt={PreviousKeyCreatedAt} EffectiveKeyCreatedAt={EffectiveKeyCreatedAt} PreviousKeyExpiresInSeconds={PreviousKeyExpiresInSeconds} EffectiveKeyExpiresInSeconds={EffectiveKeyExpiresInSeconds}",
            previous.ExpiredAt, data.TryGetProperty("expired_at", out _) ? PickLongFlexible(data, "expired_at") : (long?)null,
            current.ExpiredAt, current.ExpiredAt != previous.ExpiredAt,
            previous.ExpiredAt > 0 && previous.ExpiredAt <= now, current.ExpiredAt > 0 && current.ExpiredAt <= now,
            previous.MusicKeyCreateTime, current.MusicKeyCreateTime, previous.KeyExpiresIn, current.KeyExpiresIn);
    }

    private static string RefreshFieldState(JsonElement data, string name, string previous)
    {
        if (!data.TryGetProperty(name, out _)) return "missing";
        var value = PickString(data, name);
        if (value.Length == 0 || value == "0") return "empty";
        return string.Equals(value, previous, StringComparison.Ordinal) ? "unchanged" : "changed";
    }

    private static void AddCredentialUpdate(IDictionary<string, string> updates, string name, string value)
    {
        if (value.Length > 0 && value != "0") updates[name] = value;
    }

    private static string UpdateCookieHeader(string raw, IReadOnlyDictionary<string, string> updates)
    {
        var remaining = new Dictionary<string, string>(updates, StringComparer.OrdinalIgnoreCase);
        var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parts = new List<string>();
        foreach (var segment in raw.Split(';'))
        {
            var trimmed = segment.Trim();
            if (trimmed.Length == 0) continue;
            var separator = trimmed.IndexOf('=');
            if (separator <= 0)
            {
                parts.Add(trimmed);
                continue;
            }
            var name = trimmed[..separator].Trim();
            if (updates.TryGetValue(name, out var replacement))
            {
                remaining.Remove(name);
                if (emitted.Add(name)) parts.Add($"{name}={replacement}");
            }
            else
                parts.Add(trimmed);
        }
        parts.AddRange(remaining.Select(pair => $"{pair.Key}={pair.Value}"));
        return string.Join("; ", parts);
    }

    private sealed record CredentialSnapshot
    {
        public long MusicId { get; init; }
        public string StrMusicId { get; init; } = "";
        public string MusicKey { get; init; } = "";
        public string EncryptUin { get; init; } = "";
        public int LoginType { get; init; }
        public string OpenId { get; init; } = "";
        public string AccessToken { get; init; } = "";
        public string RefreshToken { get; init; } = "";
        public string RefreshKey { get; init; } = "";
        public string UnionId { get; init; } = "";
        public long ExpiredAt { get; init; }
        public long MusicKeyCreateTime { get; init; }
        public long KeyExpiresIn { get; init; }
        public bool IsNativePhoneLogin { get; init; }
        public bool IsNativeLogin { get; init; }
    }

    // ---------- 端点方法 ----------

    /// <summary>歌曲搜索:musicu.fcg SearchCgiService/DoSearchForQQMusicDesktop(search_type=0)。
    /// 旧 client_search_cp(c.y.qq.com 明文 GET)已被服务端下线 —— 一律 HTTP 500(2026-09-30 实测)。
    /// 响应条目 songid/songmid 平铺形态,复用 MapTrack。</summary>
    public async Task<List<Song>> SearchAsync(string keyword, int limit = 30, int offset = 0, CancellationToken ct = default)
    {
        var page = PageOf(offset, limit);
        var body = await SearchBodyAsync(keyword, 0, limit, page, "搜索失败", ct).ConfigureAwait(false);
        var list = body.Song?.List;
        if (list is null)
            throw new ApiException("搜索失败(响应缺少歌曲列表)", -1);
        return list.Select(t => MapTrack(t, hasFullQualityMetadata: true)).ToList();
    }

    /// <summary>上游只认 page_num(1 起),按 offset/limit 换算;调用方保证 offset 是 limit 的整数倍。</summary>
    private static int PageOf(int offset, int limit) => offset / Math.Max(limit, 1) + 1;

    /// <summary>多类型搜索:SearchCgiService 的 search_type 0 歌曲 / 1 歌手 / 2 专辑 / 3 歌单 / 8 用户。
    /// 登录态下五路均可返回(2026-10-19 实测,含专辑/歌手/用户);匿名仅用户通道放行,
    /// 其余回 2001 强制登录。全部页五路并行,单类型只发一路。
    /// 分页:上游只有 page_num(没有 offset),按 <paramref name="offset"/> / limit 换算。</summary>
    public async Task<SearchAllResult?> SearchAllAsync(string keyword, SearchKind kind, int limit, int offset = 0, CancellationToken ct = default)
    {
        if (kind == SearchKind.All)
        {
            var songs = SearchAsync(keyword, limit, 0, ct);
            var playlists = SafeSearchAsync(SearchPlaylistsAsync(keyword, limit, 0, ct));
            var artists = SafeSearchAsync(SearchArtistsAsync(keyword, limit, 0, ct));
            var albums = SafeSearchAsync(SearchAlbumsAsync(keyword, limit, 0, ct));
            var users = SafeSearchAsync(SearchUsersAsync(keyword, limit, 0, ct));

            var all = new SearchAllResult();
            try
            {
                // 歌曲沿用整体失败语义(全空时调用方显示错误而非"没有结果");
                // 其余分区失败只留空,切到对应 Tab 时再显式报错。
                all.Songs.AddRange(await songs.ConfigureAwait(false));
            }
            finally
            {
                await Task.WhenAll(playlists, artists, albums, users).ConfigureAwait(false);
            }
            all.Playlists.AddRange(await playlists.ConfigureAwait(false));
            all.Artists.AddRange(await artists.ConfigureAwait(false));
            all.Albums.AddRange(await albums.ConfigureAwait(false));
            all.Users.AddRange(await users.ConfigureAwait(false));
            return all;
        }

        var result = new SearchAllResult();
        switch (kind)
        {
            case SearchKind.Track:
                result.Songs.AddRange(await SearchAsync(keyword, limit, offset, ct).ConfigureAwait(false));
                break;
            case SearchKind.Album:
                result.Albums.AddRange(await SearchAlbumsAsync(keyword, limit, offset, ct).ConfigureAwait(false));
                break;
            case SearchKind.Artist:
                result.Artists.AddRange(await SearchArtistsAsync(keyword, limit, offset, ct).ConfigureAwait(false));
                break;
            case SearchKind.Playlist:
                result.Playlists.AddRange(await SearchPlaylistsAsync(keyword, limit, offset, ct).ConfigureAwait(false));
                break;
            case SearchKind.User:
                result.Users.AddRange(await SearchUsersAsync(keyword, limit, offset, ct).ConfigureAwait(false));
                break;
        }
        return result;
    }

    /// <summary>全部页分区容错:单路失败只空该分区。</summary>
    private static async Task<List<T>> SafeSearchAsync<T>(Task<List<T>> task)
    {
        try
        {
            return await task.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ApiException or HttpRequestException or TaskCanceledException)
        {
            return [];
        }
    }

    /// <summary>搜索歌单(search_type=3)。登录态带 Cookie 与 comm uin;
    /// 匿名请求只有头 1~2 次配额,之后一律回 2001(响应内附登录页 feedbackURL)。</summary>
    private async Task<List<SearchPlaylistItem>> SearchPlaylistsAsync(string keyword, int limit, int offset, CancellationToken ct)
    {
        var body = await SearchBodyAsync(keyword, 3, limit, PageOf(offset, limit), "搜索歌单失败", ct).ConfigureAwait(false);
        var items = new List<SearchPlaylistItem>();
        foreach (var p in body.Songlist?.List ?? [])
        {
            if (!long.TryParse(p.DissId, out var tid)) continue; // dissid 上游为字符串
            items.Add(new SearchPlaylistItem
            {
                Id = tid,
                Name = p.DissName ?? "",
                CoverUrl = p.ImgUrl ?? "",
                Creator = p.Creator?.Name ?? "",
                TrackCount = p.SongCount,
                Source = MusicSource.QQ,
            });
        }
        return items;
    }

    /// <summary>搜索歌手(search_type=1):singerMID 走歌手页,singerPic 作头像。</summary>
    private async Task<List<SearchArtistItem>> SearchArtistsAsync(string keyword, int limit, int offset, CancellationToken ct)
    {
        var body = await SearchBodyAsync(keyword, 1, limit, PageOf(offset, limit), "搜索歌手失败", ct).ConfigureAwait(false);
        return (body.Singer?.List ?? []).Select(a => new SearchArtistItem
        {
            Id = a.SingerID,
            Mid = a.SingerMid ?? "",
            Name = a.SingerName ?? "",
            AvatarUrl = a.SingerPic ?? "",
            Source = MusicSource.QQ,
        }).ToList();
    }

    /// <summary>搜索专辑(search_type=2):albumMID 走专辑页;publicTime 上游形如 2026-03-25。</summary>
    private async Task<List<SearchAlbumItem>> SearchAlbumsAsync(string keyword, int limit, int offset, CancellationToken ct)
    {
        var body = await SearchBodyAsync(keyword, 2, limit, PageOf(offset, limit), "搜索专辑失败", ct).ConfigureAwait(false);
        return (body.Album?.List ?? []).Select(a => new SearchAlbumItem
        {
            Id = a.AlbumID,
            Mid = a.AlbumMid ?? "",
            Name = a.AlbumName ?? "",
            CoverUrl = a.AlbumPic ?? "",
            ArtistName = a.SingerName ?? "",
            PublishDateText = a.PublicTime ?? "",
            SongCount = a.SongCount,
            Source = MusicSource.QQ,
        }).ToList();
    }

    /// <summary>搜索用户(search_type=8):QQ 无个人签名,副标题用身份标签,缺失时退粉丝数。
    /// 该通道上游会超发(limit=10 回 14、limit=30 回 54),此处按请求条数截断。</summary>
    private async Task<List<SearchUserItem>> SearchUsersAsync(string keyword, int limit, int offset, CancellationToken ct)
    {
        var body = await SearchBodyAsync(keyword, 8, limit, PageOf(offset, limit), "搜索用户失败", ct).ConfigureAwait(false);
        // 该通道上游会超发(limit=10 回 14、limit=30 回 54):limit<=0 表示不传 num_per_page 也不截断,
        // 只用于实测服务端一页到底给多少条;正常搜索仍按调用方条数截断(All 页只要 5 条)。
        var list = body.User?.List ?? [];
        return list.Select(u => new SearchUserItem
        {
            Name = u.Title ?? "",
            AvatarUrl = u.Pic ?? "",
            Signature = FirstNonEmpty(u.IdentifyTitle ?? "", u.FansTitle ?? ""),
            Source = MusicSource.QQ,
            EncryptUin = u.EncryptUin ?? "",
        }).ToList();
    }

    /// <summary>musicu SearchCgiService 通用搜索请求(一次一模块,req_0)。
    /// comm 必须 ct=19/cv=1859(与网页端一致):复用 PostMusicuAsync 的 ct=24/cv=4747474 会
    /// code=0 但全空列表(歌曲/歌单实测同一坑)。</summary>
    private async Task<QQMusicuSearchBody> SearchBodyAsync(
        string keyword, int searchType, int limit, int page, string errorMessage, CancellationToken ct)
    {
        string json;
        using (var ms = new MemoryStream())
        {
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteStartObject("comm");
                w.WriteNumber("ct", 19);
                w.WriteNumber("cv", 1859);
                w.WriteString("uin", IsLoggedIn ? _uin : "");
                w.WriteEndObject();
                w.WriteStartObject("req_0");
                w.WriteString("module", "music.search.SearchCgiService");
                w.WriteString("method", "DoSearchForQQMusicDesktop");
                w.WriteStartObject("param");
                w.WriteNumber("search_type", searchType);
                w.WriteString("query", keyword);
                w.WriteNumber("page_num", page);
                if (limit > 0) w.WriteNumber("num_per_page", limit);
                w.WriteEndObject();
                w.WriteEndObject();
                w.WriteEndObject();
            }
            json = Encoding.UTF8.GetString(ms.ToArray());
        }
        using var httpReq = new HttpRequestMessage(HttpMethod.Post, MusicuUrl)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        httpReq.Headers.TryAddWithoutValidation("Referer", "https://y.qq.com/n/ryqq/search");
        if (IsLoggedIn) httpReq.Headers.TryAddWithoutValidation("Cookie", _cookieHeader);
        using var respMsg = await _http.SendAsync(httpReq, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(respMsg, ct).ConfigureAwait(false);
        var respBody = await respMsg.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = ParseJson(respBody);
        var resp = doc.RootElement.Deserialize(QQMusicJsonContext.Default.QQMusicuSearchResponse);
        if (resp is null || resp.Code != 0 || resp.Req0 is not { Code: 0 })
            throw new ApiException(errorMessage, resp?.Req0?.Code ?? resp?.Code ?? -1);
        return resp.Req0.Data?.Body
               ?? throw new ApiException($"{errorMessage}(响应缺少 body)", -1);
    }

    /// <summary>播放地址:vkey.GetVkeyServer/CgiGetVkey。按档位取文件名前缀
    /// (M500=128k MP3、M800=320k MP3、F000=FLAC、RS01=Hi-Res FLAC)，目标档不可用时自动降级。
    /// ⚠ purl 非空 ≠ 可播:曲目没有该档文件时 QQ 仍然返回一个签好名的地址,CDN 上却没有这个文件,
    /// MediaPlayer 起播约 0.5s 后抛 MediaFailed,用户只看到"播放出错"。所以必须先用歌曲元数据
    /// (<see cref="Song.AvailableQualityLevels"/>)排除不存在的档位,不能靠 purl 判可用。</summary>
    public async Task<PlayUrlItem?> GetPlayUrlAsync(Song song, string level = "higher", CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (song.AvailableQualityLevels is { Count: 0 }) return null;
        var mid = await EnsureMidAsync(song, ct).ConfigureAwait(false);
        if (mid.Length == 0) return null;

        var chain = Qualities(level);
        var available = await ResolveAvailableLevelsAsync(song, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        // 空列表是明确无可用档位，不能恢复整条链。未知时保留普通档位降级，
        // Hi-Res 必须有元数据确认，避免 RS01 的非空幽灵 purl 阻断降级。
        var candidates = available is null
            ? chain.Where(q => q.Level != "hires")
            : chain.Where(q => available.Contains(q.Level));

        var requestedLevel = chain[0].Level;
        foreach (var (levelName, prefix, ext, br) in candidates)
        {
            var url = await TryVkeyAsync(mid, prefix, ext, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(url)) continue;
            // 实际给的档位低于请求档位:正常降级(该档无版权/无文件/未开会员),但要留下痕迹,
            // 否则线上只能看到"在放歌",分不清用户要的 Hi-Res 到底有没有拿到。
            if (!string.Equals(levelName, requestedLevel, StringComparison.Ordinal))
            {
                _logger.LogInformation(
                    "QQ quality downgraded. SongMid={SongMid} Requested={Requested} Served={Served} Prefix={Prefix}",
                    mid, requestedLevel, levelName, prefix);
            }
            return new PlayUrlItem { Id = song.Id, Url = url, Br = br, Level = prefix };
        }
        return null; // 全部档位不可播(VIP/版权/曲目无该档文件),由调用方提示
    }

    /// <summary>优先请求带逐字时间的歌词；旧网页接口和普通 LRC 接口补齐缺失的原文或翻译。</summary>
    public async Task<LyricResult?> GetLyricAsync(Song song, CancellationToken ct = default)
    {
        var mid = await EnsureMidAsync(song, ct).ConfigureAwait(false);
        if (mid.Length == 0)
            throw new ApiException("缺少歌曲 mid,无法获取歌词", -1);

        var timed = await TryLyricByMusicuAsync(song, mid, wordTiming: true, ct).ConfigureAwait(false);
        var original = timed?.Original ?? "";
        var translation = timed?.Translation ?? "";
        if (original.Length > 0 && translation.Length > 0) return timed;
        try
        {
            var query = new Dictionary<string, string?>
            {
                ["songmid"] = mid,
                ["songid"] = song.Id.ToString(),
                // 缺省返回 MusicJsonCallback(...) JSONP 包裹,纯 JSON 解析会失败
                ["format"] = "json",
                ["outCharset"] = "utf-8",
                ["pcachetime"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(),
            };
            using var doc = await GetCAsync("/lyric/fcgi-bin/fcg_query_lyric_new.fcg", query, ct).ConfigureAwait(false);
            var resp = doc.RootElement.Deserialize(QQMusicJsonContext.Default.QQLyricFcgResponse);
            if (resp is not null && !HasNegativeBizCode(resp.Retcode, resp.Code, resp.Subcode))
            {
                if (original.Length == 0) original = DecodeBase64(resp.Lyric);
                if (translation.Length == 0) translation = DecodeBase64(resp.Trans);
            }
        }
        catch (Exception ex) when (IsLyricRequestFailure(ex, ct))
        {
            // 网页接口不可用时保留已取得的 QRC。
        }

        // 逐字请求失败时，普通 LRC 请求仍可补齐网页接口缺失的原文或翻译。
        if (timed is not { Original.Length: > 0 } && (original.Length == 0 || translation.Length == 0))
        {
            var fallback = await TryLyricByMusicuAsync(song, mid, wordTiming: false, ct).ConfigureAwait(false);
            if (fallback is not null)
            {
                if (original.Length == 0) original = fallback.Original;
                if (translation.Length == 0) translation = fallback.Translation;
            }
        }
        return new LyricResult
        {
            Original = original, Translation = translation,
            Cacheable = timed is { Original.Length: > 0 },
        };
    }

    /// <summary>按数字 id 取歌曲详情:music.pf_song_detail_svr/get_song_detail_yqq(顺带填 mid 缓存)。</summary>
    public Task<Song?> GetSongDetailAsync(long id, CancellationToken ct = default)
        => GetSongDetailCoreAsync(id, "", ct);

    public async Task<IReadOnlyList<string>?> GetAvailableQualitiesAsync(Song song, CancellationToken ct = default)
        => song.AvailableQualityLevels
            ?? await QueryAvailableLevelsAsync(song.Id, song.Mid, ct).ConfigureAwait(false);

    /// <summary>播放路径专用:拿曲目真实存在的档位,拿不到就返回 null(= 未知)。
    /// 播放不能因为"元数据查询失败"整首不播,所以这里吞掉 ApiException;
    /// 下载窗口仍然走 <see cref="GetAvailableQualitiesAsync"/> 保留异常语义。</summary>
    private async Task<IReadOnlyList<string>?> ResolveAvailableLevelsAsync(Song song, CancellationToken ct)
    {
        if (song.AvailableQualityLevels is { } known) return known;
        try
        {
            return await QueryAvailableLevelsAsync(song.Id, song.Mid, ct).ConfigureAwait(false);
        }
        catch (ApiException)
        {
            return null; // 当作未知:跳过未经确认的 Hi-Res，保留普通档位降级。
        }
    }

    /// <summary>详情接口查曲目音质并按曲目缓存(缓存命中不产生请求)。失败抛 ApiException。</summary>
    private async Task<IReadOnlyList<string>?> QueryAvailableLevelsAsync(long songId, string mid, CancellationToken ct)
    {
        lock (_qualityGate)
        {
            if (_qualityLevels.TryGetValue(songId, out var cached)) return cached;
        }

        var detail = await GetSongDetailCoreAsync(songId, mid, ct).ConfigureAwait(false);
        var levels = detail?.AvailableQualityLevels;
        if (levels is not null) RememberQualityLevels(songId, levels);
        return levels;
    }

    private void RememberQualityLevels(long songId, IReadOnlyList<string> levels)
    {
        lock (_qualityGate)
        {
            if (_qualityLevels.Count >= MaxQualityLevelCacheEntries) _qualityLevels.Clear();
            _qualityLevels[songId] = levels;
        }
    }

    private async Task<Song?> GetSongDetailCoreAsync(long id, string mid, CancellationToken ct)
    {
        using var doc = await PostMusicuAsync(w =>
        {
            WriteModuleReq(w, "music.pf_song_detail_svr", "get_song_detail_yqq", p =>
            {
                p.WriteNumber("song_type", 0);
                p.WriteString("song_mid", mid);
                p.WriteNumber("song_id", id);
            });
        }, ct, desktopMetadata: true).ConfigureAwait(false);
        var resp = doc.RootElement.Deserialize(QQMusicJsonContext.Default.QQDetailResponse);
        if (resp is null || resp.Code != 0 || resp.Req0?.Data?.TrackInfo is null)
            throw new ApiException("获取歌曲详情失败", resp?.Code ?? -1);
        return MapTrack(resp.Req0.Data.TrackInfo, hasFullQualityMetadata: true);
    }

    // ---------- 红心/喜欢(音乐资产目录 dirId=201,即"我喜欢") ----------

    /// <summary>QQ 音乐"我喜欢"资产目录 id:网页版红心的固定写入目标(musicasset 写接口的 dirId)。
    /// 用户歌单列表(GetPlaylistByUin)中"我喜欢"一项的 dirId 也是它;普通歌单的 dirId 与其 tid 一致。</summary>
    public const int LikedDirId = 201;

    /// <summary>"我喜欢"歌单 tid(用于经歌单详情拉取已喜欢曲目集合;0 = 未识别到)。</summary>
    private long _likedDissTid;

    /// <summary>已喜欢曲目 songid 集合(null = 未加载)。</summary>
    private HashSet<long>? _likedIds;

    private bool _likedLoading;
    private Task? _likedLoadTask;

    /// <summary>登录身份代次:SetCookie/ClearCookie/凭证刷新时自增。
    /// 用于作废"跨账号切换期间仍在途"的懒加载结果 —— 否则旧账号的响应会在新账号下写回
    /// _likedIds/_likedDissTid,表现为换号后红心状态串味。</summary>
    private int _accountGeneration;

    public bool CanToggleLike => IsLoggedIn;

    /// <summary>登录身份代次(见 IUserMusicApi.AccountGeneration)。</summary>
    public int AccountGeneration => _accountGeneration;

    // ---------- 会员状态(VipLogin.VipLoginInter/vip_login_base)----------

    private bool _vipLoaded;
    private bool _vipLoading;
    private Task? _vipLoadTask;
    private int _vipLevel;
    private int _musicLevel;
    private string _membershipName = "普通用户";
    private DateTimeOffset? _membershipExpiresAt;

    /// <summary>当前登录用户是否为 QQ 音乐会员(绿钻 identity.vip/huge_vip;未登录/未加载为 false)。
    /// 播放 VIP 歌曲失败消息用;经 EnsureVipStatusAsync 惰性加载。</summary>
    public bool IsVip { get; private set; }

    /// <summary>会员状态是否已确认(vip_login_base 已返回或未登录)。</summary>
    public bool IsVipLoaded => _vipLoaded || !IsLoggedIn;

    /// <summary>确保会员状态已加载(幂等,单飞):首次发 vip_login_base,失败按非会员处理不抛。</summary>
    public Task EnsureVipStatusAsync(CancellationToken ct = default)
    {
        if (_vipLoaded || !IsLoggedIn) return Task.CompletedTask;
        if (_vipLoading) return _vipLoadTask ?? Task.CompletedTask;
        _vipLoading = true;
        return _vipLoadTask = LoadVipStatusAsync(ct);
    }

    private async Task LoadVipStatusAsync(CancellationToken ct)
    {
        try
        {
            using var doc = await PostMusicuAsync(w =>
                WriteModuleReq(w, "VipLogin.VipLoginInter", "vip_login_base", _ => { }), ct).ConfigureAwait(false);
            var resp = doc.RootElement.Deserialize(QQMusicJsonContext.Default.QQVipLoginResponse);
            var data = resp?.Req0?.Data;
            var identity = data?.Identity;
            IsVip = resp is { Code: 0 } && resp.Req0 is { Code: 0 } &&
                    ((identity?.Vip ?? 0) != 0 || (identity?.HugeVip ?? 0) != 0);
            _vipLevel = identity?.Level ?? 0;
            _musicLevel = data?.Userinfo?.MusicLevel ?? 0;
            _membershipName = (identity?.HugeVip ?? 0) != 0
                ? "豪华绿钻"
                : (identity?.Vip ?? 0) != 0 ? "绿钻会员" : "普通用户";
            _membershipExpiresAt = ToDateTimeOffset(data?.Userinfo?.Expire ?? 0);
        }
        catch
        {
            IsVip = false; // 网络失败按非会员(播放消息兜底;下次登录重载)
            ResetVipDetails();
        }
        finally
        {
            _vipLoaded = true;
            _vipLoading = false;
        }
    }

    /// <summary>懒加载已喜欢集合(幂等,单飞):在用户歌单中定位"我喜欢"(优先按资产目录
    /// dirId=201 判定,其次名称匹配——个别账号可改名)拿 tid,再走歌单详情按页收集 songid。</summary>
    public Task EnsureLikedIdsAsync(CancellationToken ct = default)
    {
        if (_likedIds is not null || !IsLoggedIn) return Task.CompletedTask;
        if (_likedLoading) return _likedLoadTask ?? Task.CompletedTask;
        _likedLoading = true;
        return _likedLoadTask = LoadLikedIdsAsync(ct);
    }

    /// <summary>探针专用(--qqadd 终态校验):丢弃已喜欢集合缓存并重载,返回最新集合
    /// (null = 未登录/未加载)。internal 仅供 Headless 诊断探针,生产路径勿用。</summary>
    internal async Task<IReadOnlyCollection<long>?> ReloadLikedIdsForProbeAsync()
    {
        if (!IsLoggedIn) return null;
        _likedIds = null;
        _likedLoading = false;
        await EnsureLikedIdsAsync().ConfigureAwait(false);
        return _likedIds;
    }

    private async Task LoadLikedIdsAsync(CancellationToken ct)
    {
        var generation = _accountGeneration;
        try
        {
            var playlists = await GetUserPlaylistsAsync(ct).ConfigureAwait(false);
            // 权威标识是资产目录 dirId=201;找不到(改名/字段漂移)再按名称匹配。
            // 绝不能回退到"任取第一个歌单":那是普通用户歌单,拿它当喜欢集合会显示错误红心,
            // 还会把集合污染进后续 toggle 的目标判定。
            var liked = playlists.FirstOrDefault(p => p.DirId == LikedDirId)
                        ?? playlists.FirstOrDefault(p => p.Name == "我喜欢");
            if (generation != _accountGeneration) return; // 期间换号,结果作废
            if (liked is null)
            {
                _likedIds ??= new HashSet<long>(); // 空账号/未识别:视为空集(合法状态,不再重试)
                return;
            }
            _likedDissTid = liked.Id;
            var tracks = await GetPlaylistTracksAsync(liked.Id, ct).ConfigureAwait(false);
            if (generation != _accountGeneration) return;
            _likedIds = new HashSet<long>(tracks.Where(t => t.Id != 0).Select(t => t.Id));
        }
        catch
        {
            if (generation != _accountGeneration) return;
            // 拉取失败降级空集:初始态一律未喜欢,toggle 以"添加"为先(fail-safe 不会误删用户的收藏)
            _likedIds ??= new HashSet<long>();
        }
        finally
        {
            // 只有同代次的任务才能清标志:换号时已由 SetCookie/ClearCookie 清过,
            // 且新代次可能已经起了自己的加载任务,这里不能把它的标志按回去。
            if (generation == _accountGeneration) _likedLoading = false;
        }
    }

    /// <summary>已喜欢集合是否含该曲目(集合未加载时返回 false)。</summary>
    public bool IsLiked(long id) => _likedIds?.Contains(id) ?? false;

    /// <summary>切换红心:返回切换后的状态;失败抛 ApiException(调用方回滚 UI)。
    /// 协议参考开源 multiPlatformMusicApi 的 qqmusic like 模块:music.musicasset.PlaylistDetailWrite
    /// 的 AddSonglist/DelSonglist,param 为 { dirId:201("我喜欢"), v_songInfo:[{songType:0,songId}] }。
    /// 传输均为 ag-1 加密通道;Add 需 Android 客户端身份 comm(见 WriteAndroidClientComm),
    /// Del 用 web comm 即可。注意 QQ 的红心不是"加入某个用户歌单",而是音乐资产的固定喜欢目录操作:
    /// 写目标恒为 dirId=201,"我喜欢"歌单 tid 只用于读取已喜欢集合,绝不能当写目标
    /// (AddSonglist 按资产目录定位,传 tid 会指向不存在的目录或误写其他歌单)。</summary>
    public async Task<bool> LikeToggleAsync(long id, CancellationToken ct = default)
    {
        if (!IsLoggedIn)
            throw new ApiException("QQ音乐未登录,无法切换红心", -1);
        if (id == 0)
            throw new ApiException("无效曲目 id", -1);

        await EnsureLikedIdsAsync(ct).ConfigureAwait(false); // 尽力加载;失败按空集处理 → 目标为添加
        var target = !IsLiked(id);
        var mid = TryGetCachedMid(id, out var m) ? m : "";

        await SecureAssetWriteAsync("music.musicasset.PlaylistDetailWrite",
            target ? "AddSonglist" : "DelSonglist", p =>
        {
            p.WriteNumber("dirId", LikedDirId);
            p.WriteNumber("tid", 0);
            p.WriteBoolean("bFmtUtf8", true);
            p.WriteStartArray("v_songInfo");
            p.WriteStartObject();
            p.WriteNumber("songType", 0);
            p.WriteNumber("songId", id);
            if (mid.Length > 0) p.WriteString("songMid", mid);
            p.WriteEndObject();
            p.WriteEndArray();
        }, target ? "红心收藏" : "红心取消", ct,
            // 2026-09-30 实测:收藏(AddSonglist)必须 Android 客户端身份 comm,web comm(uin+g_tk)
            // 一律被拒(80105/500026)且被 UI 误判为登录过期;取消(DelSonglist)宽松,维持 web comm。
            writeComm: target ? WriteAndroidClientComm : null).ConfigureAwait(false);

        _likedIds ??= new HashSet<long>();
        if (target) _likedIds.Add(id); else _likedIds.Remove(id);
        return target;
    }

    // ---------- 创建/删除歌单(musicasset 写类,同样走 ag-1 加密通道) ----------

    /// <summary>创建歌单(需登录):music.musicasset.PlaylistBaseWrite/AddPlaylist(param {dirName[,dirShow]})。
    /// 隐私歌单 = param.dirShow=2 —— 与读取端 dirinfo.dir_show=2("被主人设为隐私")是同一语义。
    /// ⚠ 早期注释写"该模块无隐私参数"是错的:参考实现 L-1124/QQMusicApi 的 songlist.create
    /// 只传 {dirName},那只是封装没暴露这个选项;官网创建私密歌单的形状是
    /// {dirName,dirDesc:'',dirPicUrl:'',taglist:'',dirShow:2}
    /// (simple-music docs/qq-music-api.md §2.6,2026-10-16 实号验收)。
    /// 成功返回新歌单(Id=tid,DirId=资产目录 id —— 删除歌单/写曲目接口用它);失败抛 ApiException。</summary>
    public async Task<Playlist> CreatePlaylistAsync(string name, bool isPrivate = false, CancellationToken ct = default)
    {
        name = name.Trim();
        if (!IsLoggedIn)
            throw new ApiException("QQ音乐未登录,无法创建歌单", -1);
        if (name.Length == 0)
            throw new ApiException("歌单名不能为空", -1);

        using var doc = await SecureAssetWriteAsync("music.musicasset.PlaylistBaseWrite", "AddPlaylist",
            p => WriteCreatePlaylistParam(p, name, isPrivate), "创建歌单", ct).ConfigureAwait(false);

        // 创建结果在 req_0.data.result(id/dirId);层级漂移时回退 req_0.data
        var result = TryGetPath(doc.RootElement, "req_0", "data", "result")
                     ?? TryGetPath(doc.RootElement, "req_0", "data");
        var id = PickLong(result, "id", "tid");
        if (id == 0)
            throw new ApiException("创建歌单失败(响应缺少歌单 id)", -2);
        return new Playlist
        {
            Id = id,
            DirId = PickLong(result, "dirId"),
            Source = MusicSource.QQ,
            Name = name,
            CanAddTracks = true,
        };
    }

    /// <summary>AddPlaylist 的 param:公开歌单只传 dirName(已验证可用);隐私歌单按官网形状
    /// 补齐四个字段,避免服务端因缺字段忽略 dirShow 而静默建成公开歌单。
    /// 抽成 internal static 供无头探针离线验参数(不联网、不写真实账号)。</summary>
    internal static void WriteCreatePlaylistParam(Utf8JsonWriter p, string name, bool isPrivate)
    {
        p.WriteString("dirName", name);
        if (!isPrivate) return;
        p.WriteString("dirDesc", "");
        p.WriteString("dirPicUrl", "");
        p.WriteString("taglist", "");
        p.WriteNumber("dirShow", 2);
    }

    /// <summary>向当前账号拥有的 QQ 音乐资产歌单追加单曲。写目标使用资产目录 dirId，
    /// 与红心 AddSonglist 相同走 ag-1 加密通道；收藏的他人歌单没有 dirId，不提供入口。</summary>
    public Task AddSongToPlaylistAsync(Playlist playlist, Song song, CancellationToken ct = default)
    {
        if (!IsLoggedIn)
            throw new ApiException("QQ音乐未登录,无法添加歌曲", -1);
        if (playlist.Source != MusicSource.QQ || song.Source != MusicSource.QQ || song.Id == 0)
            throw new ApiException("歌曲与歌单音源不匹配", -1);
        if (!playlist.CanAddTracks || playlist.DirId == 0)
            throw new ApiException("不能向收藏的他人歌单添加歌曲", -1);

        return SecureAssetWriteAsync("music.musicasset.PlaylistDetailWrite", "AddSonglist", p =>
        {
            p.WriteNumber("dirId", playlist.DirId);
            p.WriteNumber("tid", 0);
            p.WriteBoolean("bFmtUtf8", true);
            p.WriteStartArray("v_songInfo");
            p.WriteStartObject();
            p.WriteNumber("songType", 0);
            p.WriteNumber("songId", song.Id);
            if (song.Mid.Length > 0) p.WriteString("songMid", song.Mid);
            p.WriteEndObject();
            p.WriteEndArray();
        }, "添加到歌单", ct, writeComm: WriteAndroidClientComm);
    }

    /// <summary>从当前账号拥有的 QQ 音乐资产歌单移除单曲。与 AddSonglist 同通道同参数形状,
    /// 写动作名 DelSonglist(参考实现 PlayNext/DelSonglist 用法;失败抛 ApiException)。</summary>
    public Task RemoveSongFromPlaylistAsync(Playlist playlist, Song song, CancellationToken ct = default)
    {
        if (!IsLoggedIn)
            throw new ApiException("QQ音乐未登录,无法移除歌曲", -1);
        if (playlist.Source != MusicSource.QQ || song.Source != MusicSource.QQ || song.Id == 0)
            throw new ApiException("歌曲与歌单音源不匹配", -1);
        if (!playlist.CanAddTracks || playlist.DirId == 0)
            throw new ApiException("不能从收藏的他人歌单移除歌曲", -1);

        return SecureAssetWriteAsync("music.musicasset.PlaylistDetailWrite", "DelSonglist", p =>
        {
            p.WriteNumber("dirId", playlist.DirId);
            p.WriteNumber("tid", 0);
            p.WriteBoolean("bFmtUtf8", true);
            p.WriteStartArray("v_songInfo");
            p.WriteStartObject();
            p.WriteNumber("songType", 0);
            p.WriteNumber("songId", song.Id);
            if (song.Mid.Length > 0) p.WriteString("songMid", song.Mid);
            p.WriteEndObject();
            p.WriteEndArray();
        }, "从歌单移除", ct);
    }

    /// <summary>删除歌单(IUserMusicApi):QQ 用资产目录 dirId(列表侧值,新建歌单为小序号;
    /// 收藏歌单无 dirId 时以 tid 兜底,服务端会拒绝非本人歌单)。</summary>
    public Task DeletePlaylistAsync(Playlist playlist, CancellationToken ct = default)
        => DeletePlaylistAsync(playlist.DirId != 0 ? playlist.DirId : playlist.Id, ct);

    /// <summary>删除自己创建的歌单:PlaylistBaseWrite/DelPlaylist(param {dirId}),ag-1 加密通道。
    /// 参数必须是资产目录 dirId(创建响应/用户歌单列表返回的那个;新建歌单是小序号,未必与
    /// tid 一致)。传 tid 不保证命中。失败抛 ApiException。</summary>
    public Task DeletePlaylistAsync(long dirId, CancellationToken ct = default)
    {
        if (!IsLoggedIn)
            throw new ApiException("QQ音乐未登录,无法删除歌单", -1);
        return SecureAssetWriteAsync("music.musicasset.PlaylistBaseWrite", "DelPlaylist",
            p => p.WriteNumber("dirId", dirId), "删除歌单", ct);
    }

    /// <summary>重命名自己创建的歌单:PlaylistBaseWrite/EditPlaylist(mask=1 仅改名字),ag-1 加密通道。
    /// 2026-08 实测配方:param {dirId=资产目录id, mask:1, dirNewName} —— 字段名是 dirNewName,
    /// 盲试 dirName/tid 恒 1101;mask 位语义 1=名字、15=全量(简介字段服务端不落库,参考实现作者同注),
    /// mask=1 不携带简介/封面/标签字段,零清空风险(配方由 Headless/QqRenameProbe.cs 锁定)。
    /// dirId 取用户歌单列表返回的资产目录 id(新建歌单为小序号,未必与 tid 一致);失败抛 ApiException。</summary>
    public Task RenamePlaylistAsync(Playlist playlist, string newName, CancellationToken ct = default)
    {
        if (!IsLoggedIn)
            throw new ApiException("QQ音乐未登录,无法重命名歌单", -1);
        newName = newName.Trim();
        if (newName.Length == 0)
            throw new ApiException("歌单名不能为空", -1);
        var dirId = playlist.DirId != 0 ? playlist.DirId : playlist.Id;
        return SecureAssetWriteAsync("music.musicasset.PlaylistBaseWrite", "EditPlaylist", p =>
        {
            p.WriteNumber("dirId", dirId);
            p.WriteNumber("mask", 1);
            p.WriteString("dirNewName", newName);
        }, "重命名歌单", ct);
    }

    // ---------- asset 写操作的加密签名通道(musics.fcg / ag-1) ----------
    // 网页版对写类 asset 接口走加密通道:明文 musicu.fcg 网关对 PlaylistDetailWrite/AddSonglist 等
    // asset 写模块返回 80105(明文写被拒)。此处端口移植开源 multiPlatformMusicApi 的 qqmusic 请求封装:
    //   comm + req_0(module/method/param) 整体 AES-128-GCM 加密 →
    //   zzcSign 派生签名 → POST u6.y.qq.com/cgi-bin/musics.fcg?encoding=ag-1&sign=...;
    //   响应体按固定 21B 密钥循环 XOR 解出明文 JSON。红心(PlaylistDetailWrite)与
    //   创建/删除歌单(PlaylistBaseWrite)共用此通道(见 SecureAssetWriteAsync)。
    private const string MusicsUrl = "https://u6.y.qq.com/cgi-bin/musics.fcg";
    private const string GAlertRequestKeyHex = "bd305f10d0ff74b6ef54dab835b5e1cf"; // 16B AES-128-GCM 密钥
    private const string Ag1ResponseKeyHex = "7a3f8c1d5e9b2f0a6c4d7e8b1f3a5c9d0e2b6f4a81"; // 21B XOR 响应密钥

    /// <summary>ag-1 加密写通道(红心/创建歌单/删除歌单共用)。明文 musicu.fcg 网关对 asset 写类
    /// 模块回 80105(明文写被拒),必须走此通道:comm + req_0(module/method/param)整体
    /// AES-128-GCM 加密 → zzcSign 派生签名 → POST u6.y.qq.com/cgi-bin/musics.fcg?encoding=ag-1&sign=...;
    /// 响应体按固定 21B 密钥循环 XOR 解出明文 JSON。业务码非 0 抛 ApiException(带 actionText 与
    /// 服务端文案);成功返回解密后的响应文档(调用方负责释放)。
    /// internal 而非 private:逆向探针(如 --qqrename)需要以任意 module/method 打这条通道。
    /// sendCookie=false 供诊断:上游 L-1124/QQMusicApi 的 CGI 一律不带 Cookie,仅靠 comm
    /// uin+g_tk 鉴权 —— 用于区分"Cookie 里的 key 被写接口拒"还是"凭证整体无写权限"。</summary>
    internal async Task<JsonDocument> SecureAssetWriteAsync(string module, string method,
        Action<Utf8JsonWriter> writeParam, string actionText, CancellationToken ct,
        bool sendCookie = true, Action<Utf8JsonWriter>? writeComm = null)
    {
        // 1) 明文 JSON:comm 全量字段(参考实现) + req_0(module/method/param)
        var dataStr = BuildAg1Json(module, method, writeParam, writeComm).Replace("\r", "").Replace("\n", "");
        var sign = BuildZzcSign(dataStr);

        // 2) AES-128-GCM 加密 → base64(IV||CT||TAG)
        var body = AesGcmEncrypt(dataStr);

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{MusicsUrl}?_={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}&encoding=ag-1&sign={sign}");
        req.Headers.TryAddWithoutValidation("Accept", "application/octet-stream");
        req.Headers.TryAddWithoutValidation("Content-Type", "text/plain");
        req.Headers.TryAddWithoutValidation("Referer", "https://y.qq.com/");
        if (sendCookie && IsLoggedIn) req.Headers.TryAddWithoutValidation("Cookie", _cookieHeader);
        req.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new ApiException($"{actionText}失败:HTTP {(int)resp.StatusCode}", (int)resp.StatusCode);
        var raw = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        var json = Ag1XorDecrypt(raw);

        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { throw new ApiException($"{actionText}响应无法解析", -1); }

        var code = PickReqCode(doc.RootElement);
        if (code != 0)
        {
            var detail = DescribeFailure(doc.RootElement);
            throw new ApiException(
                TryPickMessage(doc.RootElement) is { } msg
                    ? $"{actionText}失败:{msg}"
                    : $"{actionText}失败(code={code}){detail}",
                code);
        }
        return doc;
    }

    /// <summary>明文签名写通道(参考 L-1124/QQMusicApi 的实现):与 ag-1 同 body(comm + req_0)、
    /// 同 zzcSign,但**不加密**,POST u.y.qq.com/cgi-bin/musics.fcg?_=&amp;sign=...,响应为普通 JSON。
    /// 2026-09 引入:ag-1 加密通道对刷新补发的 key 一律回 80105(校验/读接口全通过),此通道用于
    /// 对照验证"是加密传输层被拒还是凭证本身被拒"。仅供诊断探针调用。
    /// sign=false 时改为 POST musicu.fcg 且不带 sign(上游 add_songs 的实际形状);
    /// sendCookie=false 复刻上游"CGI 不带 Cookie、仅 comm uin+g_tk 鉴权"的形状。</summary>
    internal async Task<JsonDocument> ProbeSignedPlaintextWriteAsync(string module, string method,
        Action<Utf8JsonWriter> writeParam, CancellationToken ct, bool sign = true, bool sendCookie = true)
    {
        var dataStr = BuildAg1Json(module, method, writeParam).Replace("\r", "").Replace("\n", "");

        var url = sign
            ? $"https://u.y.qq.com/cgi-bin/musics.fcg?_={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}&sign={BuildZzcSign(dataStr)}"
            : $"https://u.y.qq.com/cgi-bin/musicu.fcg?_={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.TryAddWithoutValidation("Content-Type", "application/json");
        req.Headers.TryAddWithoutValidation("Referer", "https://y.qq.com/");
        req.Headers.TryAddWithoutValidation("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
        if (sendCookie && IsLoggedIn) req.Headers.TryAddWithoutValidation("Cookie", _cookieHeader);
        req.Content = new StringContent(dataStr, Encoding.UTF8, "application/json");

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new ApiException($"明文签名通道 HTTP {(int)resp.StatusCode}", (int)resp.StatusCode);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return JsonDocument.Parse(body);
    }

    /// <summary>探针用重载:param 以键值对给出,按值的运行时类型写成对应 JSON 类型
    /// (string/number/bool/null),便于逆向时快速试各种参数组合。仅供诊断探针调用。</summary>
    internal Task<JsonDocument> ProbeAssetWriteAsync(string module, string method,
        IReadOnlyDictionary<string, object?> param, string actionText, CancellationToken ct = default)
        => SecureAssetWriteAsync(module, method, w =>        {
            foreach (var (k, v) in param)
            {
                switch (v)
                {
                    case string s: w.WriteString(k, s); break;
                    case long l: w.WriteNumber(k, l); break;
                    case int i: w.WriteNumber(k, i); break;
                    case bool b: w.WriteBoolean(k, b); break;
                    case null: w.WriteNull(k); break;
                    default: w.WriteString(k, v.ToString() ?? ""); break;
                }
            }
        }, actionText, ct);

    /// <summary>构造 ag-1 请求 JSON(comm 全量 + 单个 req_0),与参考实现逐字段对齐。
    /// module/method/param 由调用方给定(红心=PlaylistDetailWrite AddSonglist/DelSonglist,
    /// 歌单=PlaylistBaseWrite AddPlaylist/DelPlaylist)。param 的具体字段约定见各调用点:
    /// 红心为 dirId + tid(恒 0)+ bFmtUtf8:true(必须保留布尔原形,服务端按真布尔校验,
    /// 缺失/整型会回 80105/500026)+ v_songInfo;songMid 尽量带上:服务端对部分资产目录
    /// 要求 mid,否则回 500026。</summary>
    /// <summary>Android 客户端身份 comm(ag-1 写请求用):PlaylistDetailWrite/AddSonglist 实测必须
    /// (2026-09-30 探针 --qqadd)—— web comm(uin+g_tk)打 Add 一律被拒(80105/500026),
    /// Android comm(ct=11/cv=14090008 + authst=musickey + tmeLoginType/qq)code=0;
    /// DelSonglist 对两种 comm 都放行,AddPlaylist 亦不受限。形状对齐上游 L-1124/QQMusicApi
    /// VersionPolicy.build_comm(ANDROID);设备类字段合成(服务端不校验),uid/sid/QIMEI 省略。</summary>
    private void WriteAndroidClientComm(Utf8JsonWriter w)
    {
        w.WriteNumber("ct", 11);
        w.WriteNumber("cv", 14090008);
        w.WriteNumber("v", 14090008);
        w.WriteString("chid", "10003505");
        w.WriteString("qq", _uin);
        w.WriteString("authst", _authst);
        w.WriteString("tmeAppID", "qqmusic");
        var loginType = ParseCookieLong("tmeLoginType");
        if (loginType > 0) w.WriteNumber("tmeLoginType", loginType);
        w.WriteString("QIMEI36", "");
        w.WriteString("OpenUDID", _androidUdid);
        w.WriteString("udid", _androidUdid);
    }

    private string BuildAg1Json(string module, string method, Action<Utf8JsonWriter> writeParam,
        Action<Utf8JsonWriter>? writeComm = null)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteStartObject("comm");
            if (writeComm is not null)
            {
                writeComm(w); // 诊断:整体替换 comm(如 Android 客户端身份形状)
            }
            else
            {
                w.WriteNumber("cv", 4747474);
                w.WriteNumber("ct", 24);
                w.WriteString("format", "json");
                w.WriteString("inCharset", "utf-8");
                w.WriteString("outCharset", "utf-8");
                w.WriteNumber("notice", 0);
                w.WriteString("platform", "yqq.json");
                w.WriteNumber("needNewCode", 1);
                w.WriteString("uin", _uin);
                w.WriteNumber("g_tk_new_20200303", ComputeGtk());
                w.WriteNumber("g_tk", ComputeGtk());
            }
            w.WriteEndObject();
            w.WriteStartObject("req_0");
            w.WriteString("module", module);
            w.WriteString("method", method);
            w.WriteStartObject("param");
            writeParam(w);
            w.WriteEndObject(); // param
            w.WriteEndObject(); // req_0
            w.WriteEndObject(); // root
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>zzcSign:对请求明文做 SHA1,按固定索引/混淆表派生,输出以 zzc 开头、小写。</summary>
    private static string BuildZzcSign(string payload)
    {
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(payload)));

        // JS 对索引 <40 才取字符(40 越界跳过);逐字拼接以复刻该剪裁
        var part1 = "";
        int[] part1Idx = { 23, 14, 6, 36, 16, 40, 7, 19 };
        foreach (var i in part1Idx) if (i < hash.Length) part1 += hash[i];

        var part2 = "";
        int[] part2Idx = { 16, 1, 32, 12, 19, 27, 8, 5 };
        foreach (var i in part2Idx) part2 += hash[i];

        int[] scramble = { 89, 39, 179, 150, 218, 82, 58, 252, 177, 52, 186, 123, 120, 64, 242, 133, 143, 161, 121, 179 };
        var part3 = new byte[scramble.Length];
        for (var i = 0; i < scramble.Length; i++)
        {
            var hashByte = Convert.ToByte(hash.Substring(i * 2, 2), 16);
            part3[i] = (byte)(scramble[i] ^ hashByte);
        }
        var b64 = Convert.ToBase64String(part3).Replace("/", "").Replace("+", "").Replace("=", "");

        return $"zzc{new string(part1)}{b64}{new string(part2)}".ToLowerInvariant();
    }

    /// <summary>AES-128-GCM 加密请求体 → base64(IV||CT||TAG)。</summary>
    private static string AesGcmEncrypt(string plaintext)
    {
        using var aes = new AesGcm(Convert.FromHexString(GAlertRequestKeyHex), 16);
        var iv = RandomNumberGenerator.GetBytes(12);
        var pt = Encoding.UTF8.GetBytes(plaintext);
        var ct = new byte[pt.Length];
        var tag = new byte[16];
        aes.Encrypt(iv, pt, ct, tag);
        var outb = new byte[iv.Length + ct.Length + tag.Length];
        Buffer.BlockCopy(iv, 0, outb, 0, iv.Length);
        Buffer.BlockCopy(ct, 0, outb, iv.Length, ct.Length);
        Buffer.BlockCopy(tag, 0, outb, iv.Length + ct.Length, tag.Length);
        return Convert.ToBase64String(outb);
    }

    /// <summary>响应体按固定 21B 密钥循环 XOR 解出 UTF-8 明文(16 进制串解码为 21 字节)。</summary>
    private static string Ag1XorDecrypt(byte[] data)
    {
        var key = Convert.FromHexString(Ag1ResponseKeyHex); // hex 解码 → 21B
        var outb = new byte[data.Length];
        for (var i = 0; i < data.Length; i++)
            outb[i] = (byte)(data[i] ^ key[i % key.Length]);
        return Encoding.UTF8.GetString(outb);
    }

    /// <summary>musicu.fcg 单模块业务码:req_0.code,缺失时回退 req_0.data.code(不同 asset 模块层级不一)。</summary>
    private static int PickReqCode(JsonElement root)
    {
        if (root.TryGetProperty("req_0", out var r0) && r0.ValueKind == JsonValueKind.Object)
        {
            if (r0.TryGetProperty("code", out var c) && c.TryGetInt32(out var v)) return v;
            if (r0.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object &&
                d.TryGetProperty("code", out var dc) && dc.TryGetInt32(out var dv)) return dv;
        }
        return -1;
    }

    private static bool IsCredentialExpiredResponse(JsonElement root)
    {
        static bool Expired(int code) => code is 1000 or 104400 or 104401;
        if (root.TryGetProperty("code", out var outer) && outer.TryGetInt32(out var outerCode) &&
            Expired(outerCode))
            return true;
        foreach (var property in root.EnumerateObject())
        {
            if (!property.Name.StartsWith("req_", StringComparison.Ordinal) ||
                property.Value.ValueKind != JsonValueKind.Object) continue;
            if (property.Value.TryGetProperty("code", out var code) && code.TryGetInt32(out var value) &&
                Expired(value))
                return true;
            if (property.Value.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
                data.TryGetProperty("code", out code) && code.TryGetInt32(out value) && Expired(value))
                return true;
        }
        return false;
    }

    private static int PickCredentialCode(JsonElement root)
    {
        if (!root.TryGetProperty("req_0", out var req) || req.ValueKind != JsonValueKind.Object)
            return -1;
        var requestCode = req.TryGetProperty("code", out var code) && code.TryGetInt32(out var parsed)
            ? parsed
            : -1;
        if (requestCode != 0) return requestCode;
        if (req.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty("code", out var businessCode) && businessCode.TryGetInt32(out parsed))
            return parsed;
        return requestCode;
    }

    /// <summary>从写请求响应里捞人读错误信息(data.code_msg / data.msg),缺省 null。</summary>
    private static string? TryPickMessage(JsonElement root)
    {
        if (root.TryGetProperty("req_0", out var r0) &&
            r0.ValueKind == JsonValueKind.Object &&
            r0.TryGetProperty("data", out var d) &&
            d.ValueKind == JsonValueKind.Object)
        {
            foreach (var name in new[] { "code_msg", "msg", "message" })
                if (d.TryGetProperty(name, out var m) && m.ValueKind == JsonValueKind.String &&
                    m.GetString() is { Length: > 0 } s)
                    return s;
        }
        return null;
    }

    private static string? TryPickCredentialMessage(JsonElement root)
    {
        var data = TryGetPath(root, "req_0", "data");
        if (data is not { ValueKind: JsonValueKind.Object }) return null;
        foreach (var name in new[] { "errMsg", "errtip", "errTip2", "message", "msg" })
        {
            if (data.Value.TryGetProperty(name, out var value) &&
                value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text)
                return text;
        }
        return null;
    }

    /// <summary>诊断:拼出响应紧凑摘要(优先 req_0 原文,缺省整棵根),便于定位网关拒绝原因。</summary>
    private static string DescribeFailure(JsonElement root)
    {
        try
        {
            JsonElement target = root;
            if (root.TryGetProperty("req_0", out var r0) && r0.ValueKind == JsonValueKind.Object)
                target = r0;
            var text = target.GetRawText();
            return text.Length > 200 ? $" |resp:{text[..200]}" : $" |resp:{text}";
        }
        catch { /* 忽略 */ }
        return "";
    }

    /// <summary>按层级取嵌套对象(任一层缺失/非对象返回 null)。</summary>
    private static JsonElement? TryGetPath(JsonElement root, params string[] path)
    {
        var node = root;
        foreach (var key in path)
        {
            if (node.ValueKind != JsonValueKind.Object ||
                !node.TryGetProperty(key, out var next) || next.ValueKind == JsonValueKind.Null)
                return null;
            node = next;
        }
        return node;
    }

    /// <summary>从对象里按候选名取第一个可解析的 long(全缺省 0)。</summary>
    private static long PickLong(JsonElement? node, params string[] names)
    {
        if (node is not { } n || n.ValueKind != JsonValueKind.Object) return 0;
        foreach (var name in names)
            if (n.TryGetProperty(name, out var v) && v.TryGetInt64(out var value))
                return value;
        return 0;
    }

    private static long PickLongFlexible(JsonElement node, params string[] names)
    {
        foreach (var name in names)
        {
            if (!node.TryGetProperty(name, out var value)) continue;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)) return number;
            if (value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), out number))
                return number;
        }
        return 0;
    }

    private static string PickString(JsonElement node, params string[] names)
    {
        foreach (var name in names)
        {
            if (!node.TryGetProperty(name, out var value)) continue;
            if (value.ValueKind == JsonValueKind.String) return value.GetString() ?? "";
            if (value.ValueKind == JsonValueKind.Number) return value.GetRawText();
        }
        return "";
    }

    // ---------- IUserMusicApi 账号能力(需有效登录 Cookie) ----------

    /// <summary>c6.y.qq.com 用户主页:一次返回 creator 资料 + mydiss.list 歌单列表。</summary>
    private const string HomepageBase = "https://c6.y.qq.com";

    /// <summary>用户主页(资料 + 歌单),code=1000 表示登录失效/凭据不完整。</summary>
    private Task<QQHomepageResponse> GetHomepageAsync(CancellationToken ct) => GetHomepageAsync(_uin, _uin, ct);

    /// <summary>按 userid 拉主页。网页同款:userid 可以是数字 uin,也可以是 encrypt_uin
    /// (搜索/主页路由只给后者);loginUin 始终是当前登录账号。</summary>
    private async Task<QQHomepageResponse> GetHomepageAsync(string userId, string refererUin, CancellationToken ct)
    {
        var query = new Dictionary<string, string?>
        {
            ["_"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(),
            ["cv"] = "4747474",
            ["ct"] = "24",
            ["inCharset"] = "utf-8",
            ["uin"] = _uin,
            ["userid"] = userId,
            ["reqfrom"] = "1",
            ["reqtype"] = "0",
            ["loginUin"] = _uin,
            ["cid"] = "205360838",
        };
        using var doc = await GetCAsync("/rsc/fcgi-bin/fcg_get_profile_homepage.fcg", query, ct,
            HomepageBase, $"https://y.qq.com/n/ryqq_v2/profile?uin={refererUin}").ConfigureAwait(false);
        var resp = doc.RootElement.Deserialize(QQMusicJsonContext.Default.QQHomepageResponse);
        if (resp is null || resp.Code != 0 || resp.Data is null)
            throw new ApiException(resp?.Code switch
            {
                1000 => "登录已失效或 Cookie 不完整,请重新粘贴完整浏览器 Cookie",
                4000 => "该用户设置了隐私权限",
                _ => "获取用户信息失败",
            }, resp?.Code ?? -1);
        return resp;
    }

    public async Task<UserProfile> GetUserProfileAsync(CancellationToken ct = default)
    {
        await EnsureCredentialValidAsync(ct).ConfigureAwait(false);
        // 官方 asset 通道:userInfo.BaseUserInfoServer/get_user_baseinfo_v2,按 uin 键回 map_userinfo。
        try
        {
            using var doc = await PostMusicuAsync(w =>
            {
                WriteModuleReq(w, "userInfo.BaseUserInfoServer", "get_user_baseinfo_v2", p =>
                {
                    p.WriteStartArray("vec_uin");
                    p.WriteStringValue(_uin);
                    p.WriteEndArray();
                });
            }, ct).ConfigureAwait(false);
            var resp = doc.RootElement.Deserialize(QQMusicJsonContext.Default.QQUserInfoResponse);
            if (resp?.Req0?.Code == 0 &&
                resp.Req0.Data?.MapUserinfo is { } map && map.TryGetValue(_uin, out var me))
            {
                var assetNick = FirstNonEmpty(me.Nick);
                if (assetNick.Length > 0)
                {
                    // 资料返回时同步确认会员状态，用于账号展示及 VIP 曲目提前预判；
                    // 试听、区域等不确定权益仍由播放地址确认。
                    await EnsureVipStatusAsync(ct).ConfigureAwait(false);
                    return new UserProfile
                    {
                        UserId = long.TryParse(_uin, out var assetUin) ? assetUin : 0,
                        Nickname = assetNick,
                        AvatarUrl = FirstNonEmpty(me.HeadUrl, me.IfPicUrl),
                    };
                }
            }
        }
        catch (ApiException)
        {
            // asset 通道失败(凭据形态漂移等)→ 回落用户主页 fcg
        }

        var home = await GetHomepageAsync(ct).ConfigureAwait(false);
        var c = home.Data?.Creator;
        var nick = FirstNonEmpty(c?.Nick, c?.Nickname);
        await EnsureVipStatusAsync(ct).ConfigureAwait(false); // 同上:会员状态随资料确认
        return new UserProfile
        {
            UserId = long.TryParse(_uin, out var u) ? u : 0,
            Nickname = nick.Length > 0 ? nick : $"QQ {_uin}",
            AvatarUrl = FirstNonEmpty(c?.Avatar, c?.FaceUrl, c?.Headpic),
        };
    }

    /// <summary>他人主页(网页 /n/ryqq_v2/profile?uin=euin 同源):
    /// 主页 fcg 的 userid 直接收 encrypt_uin,返回 creator 资料 + mydiss.list(自建歌单) + mymusic(喜欢);
    /// 收藏歌单再走 fcg_get_profile_order_asset(userid 同样收 euin,隐私账号回 4000 → 空分区)。
    /// 两步都要求登录 Cookie。</summary>
    public async Task<QQUserHomepage> GetUserHomepageAsync(string euin, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(euin))
            throw new ApiException("缺少用户标识", -1);
        await EnsureCredentialValidAsync(ct).ConfigureAwait(false);

        var homeTask = GetHomepageAsync(euin, euin, ct);
        var favTask = GetUserFavPlaylistsSafeAsync(euin, ct);
        await Task.WhenAll(homeTask, favTask).ConfigureAwait(false);

        var home = await homeTask.ConfigureAwait(false);
        var collected = await favTask.ConfigureAwait(false);
        var data = home.Data!;
        var creator = data.Creator;
        var likedTile = data.MyMusic?.FirstOrDefault(m => m.Type == 1 && long.TryParse(m.Id, out var id) && id != 0);
        var liked = likedTile is null
            ? null
            : new Playlist
            {
                Id = long.Parse(likedTile.Id!),
                DirId = 201,
                Source = MusicSource.QQ,
                Name = FirstNonEmpty(likedTile.Title ?? "", "喜欢"),
                CoverUrl = likedTile.PicUrl ?? "",
                TrackCount = likedTile.Num0,
                CanAddTracks = false,
            };

        return new QQUserHomepage
        {
            Nickname = FirstNonEmpty(creator?.Nick ?? "", creator?.Nickname ?? ""),
            AvatarUrl = FirstNonEmpty(creator?.Avatar ?? "", creator?.FaceUrl ?? "", creator?.Headpic ?? ""),
            Follows = creator?.Nums?.FollowNum ?? 0,
            Followeds = creator?.Nums?.FansNum ?? 0,
            Liked = liked,
            Created = (data.Mydiss?.List ?? []).Select(MapHomepageDiss)
                .Where(p => p.Id != 0 && p.DirId != LikedDirId).ToList(),
            Collected = collected,
        };
    }

    /// <summary>关系名单一页(关注用户 / 关注歌手 / 粉丝)。Total = 这份名单的总人数,
    /// HasMore 驱动翻页。</summary>
    public sealed record QQRelationPage(IReadOnlyList<UserRelationUser> Users, bool HasMore, int Total);

    /// <summary>他关注的人(music.concern.RelationList / GetFollowUserList,网页 profile 关注 Tab 的"用户")。</summary>
    public Task<QQRelationPage> GetFollowUsersAsync(string euin, int from, int size, CancellationToken ct = default)
        => GetRelationPageAsync("GetFollowUserList", euin, from, size, ct);

    /// <summary>他关注的歌手(同模块 / GetFollowSingerList)。QQ 的"关注"总数 = 用户 + 歌手
    /// (主页 nums.follownum = followusernum + followsingernum),所以关注名单要把两份拼起来。</summary>
    public Task<QQRelationPage> GetFollowSingersAsync(string euin, int from, int size, CancellationToken ct = default)
        => GetRelationPageAsync("GetFollowSingerList", euin, from, size, ct);

    /// <summary>他的粉丝(同模块 / GetFansList)。</summary>
    public Task<QQRelationPage> GetFansAsync(string euin, int from, int size, CancellationToken ct = default)
        => GetRelationPageAsync("GetFansList", euin, from, size, ct);

    /// <summary>当前账号是否已关注该歌手:在 GetFollowSingerList 里按 singerMid 翻页查找。
    /// 未登录 / 查询失败返回 false(与网易云同)。HostUin 留空即查自己。</summary>
    public async Task<bool> IsSingerFollowedAsync(string singerMid, CancellationToken ct = default)
    {
        if (!IsLoggedIn || string.IsNullOrEmpty(singerMid)) return false;
        const int size = 200;
        for (var from = 0; from < 2000; from += size)
        {
            var page = await GetFollowSingersAsync("", from, size, ct).ConfigureAwait(false);
            foreach (var user in page.Users)
                if (string.Equals(user.SingerMid, singerMid, StringComparison.OrdinalIgnoreCase)) return true;
            if (!page.HasMore || page.Users.Count < size || (page.Total > 0 && from + size >= page.Total)) break;
        }
        return false;
    }

    /// <summary>关注/取消关注歌手。协议 = ConcernSystem / cgi_concern_user_v2:
    /// opertype 0 关注 / 1 取消;userinfo.usertype=1 表示歌手,userid 传 singerMid。
    /// 参考 multiPlatformMusicApi 与 wow-origin 的 platforms/qqmusic/module/artist_sub.js,
    /// 并用本机 QQMusic_Protocol.dll 里的 cgi_concern_user、usertype/userid/userinfo/opertype
    /// 字段串做过交叉验证。
    /// <para>2026-11-11 真机定论(<c>--qqconcern</c>)：这是**写**接口，web comm(uin+g_tk) 一律回
    /// <c>10018</c>——明文 musicu 与 ag-1 加密都一样，与模块新旧无关；只有 Android 客户端身份
    /// comm(ct=11/authst/tmeLoginType) 才放行（同一变体立刻 code=0）。与红心 AddSonglist 同病，
    /// 所以同样走 <see cref="SecureAssetWriteAsync"/> + <see cref="WriteAndroidClientComm"/>。
    /// 老模块只作为新模块业务失败时的回退；关注/取关幂等，重复同一操作无害。</para></summary>
    public async Task SetSingerFollowedAsync(string singerMid, bool follow, CancellationToken ct = default)
    {
        // 未登录用 104401 而不是 -1：-1 是通用失败码，UI 若拿它当"该登录了"，
        // 任何写失败都会弹登录窗（2026-11-11 用户实测踩到）。
        if (!IsLoggedIn) throw new ApiException("QQ 音乐尚未登录,无法关注歌手", 104401);
        if (string.IsNullOrWhiteSpace(singerMid)) throw new ApiException("歌手 mid 无效", -1);
        // ag-1 通道不经过 PostMusicuAsync，凭证校验要自己做：长会话里 key 失效时先续签再写。
        await EnsureCredentialValidAsync(ct).ConfigureAwait(false);

        try
        {
            using var doc = await SecureAssetWriteAsync("music.concern.ConcernSystem", "cgi_concern_user_v2",
                    p => WriteSingerConcernParam(p, modernModule: true, singerMid, follow),
                    follow ? "关注歌手" : "取消关注歌手", ct,
                    writeComm: WriteAndroidClientComm).ConfigureAwait(false);
            return;
        }
        catch (ApiException ex) when (ex.Code is not (1000 or 104400 or 104401))
        {
            _logger.LogWarning("QQ concern modern module failed; falling back to legacy. Code={Code}", ex.Code);
        }
        using var legacy = await SecureAssetWriteAsync("Concern.ConcernSystemServer", "cgi_concern_user_v2",
            p => WriteSingerConcernParam(p, modernModule: false, singerMid, follow),
            follow ? "关注歌手" : "取消关注歌手", ct,
            writeComm: WriteAndroidClientComm).ConfigureAwait(false);
    }

    private static void WriteSingerConcernReq(
        Utf8JsonWriter w, bool modernModule, string singerMid, bool follow, int? operTypeOverride = null)
        => WriteModuleReq(w,
            modernModule ? "music.concern.ConcernSystem" : "Concern.ConcernSystemServer",
            "cgi_concern_user_v2", p => WriteSingerConcernParam(p, modernModule, singerMid, follow, operTypeOverride));

    private static void WriteSingerConcernParam(
        Utf8JsonWriter p, bool modernModule, string singerMid, bool follow, int? operTypeOverride = null)
    {
        if (modernModule)
        {
            p.WriteString("bussinesstype", "");
            p.WriteNumber("source", 137);
            p.WriteString("bussinessid", "");
        }
        else
        {
            p.WriteNumber("source", 0);
        }
        p.WriteNumber("opertype", operTypeOverride ?? (follow ? 0 : 1));
        p.WriteStartObject("userinfo");
        p.WriteNumber("usertype", 1);
        p.WriteString("userid", singerMid);
        p.WriteEndObject();
        if (!modernModule) p.WriteNumber("encrypt_singerid", 1);
    }

    /// <summary>诊断用(<c>--qqconcern</c>)：把关注/取关请求原样发出去并返回响应，不做成功判定。
    /// 对"已经关注"的歌手再发一次关注是幂等的，可用来探测通道/参数而不改动关注状态。</summary>
    internal Task<JsonDocument> ProbeSingerConcernAsync(string singerMid, bool follow, bool modernModule,
        bool secureChannel, bool androidComm, int? operTypeOverride, CancellationToken ct)
    {
        var module = modernModule ? "music.concern.ConcernSystem" : "Concern.ConcernSystemServer";
        // ag-1 加密写通道：与红心/歌单写同一个传输层（明文 musicu 对这些模块可能直接回 80105）。
        if (secureChannel)
            return SecureAssetWriteAsync(module, "cgi_concern_user_v2",
                p => WriteSingerConcernParam(p, modernModule, singerMid, follow, operTypeOverride),
                "关注歌手", ct, writeComm: androidComm ? WriteAndroidClientComm : null);
        return PostMusicuAsync(w => WriteSingerConcernReq(w, modernModule, singerMid, follow, operTypeOverride), ct);
    }

    /// <summary>关系名单通用查询。<c>HostUin</c> 留空 = 自己;非空 = 对方的 encrypt_uin。
    /// ⚠ 三个 method 都需登录(匿名 code=1000 未登录),锁定名单回 LockFlag≠0 + 空 List。</summary>
    private async Task<QQRelationPage> GetRelationPageAsync(
        string method, string euin, int from, int size, CancellationToken ct)
    {
        if (IsLoggedIn)
            await EnsureCredentialValidAsync(ct).ConfigureAwait(false);
        using var doc = await PostMusicuAsync(w => WriteModuleReq(
            w, "music.concern.RelationList", method, p =>
            {
                p.WriteNumber("From", from);
                p.WriteNumber("Size", size);
                // 字段名是 HostUin 但值是 encrypt_uin(网页版同款),不是数字 uin
                p.WriteString("HostUin", euin);
            }), ct).ConfigureAwait(false);
        var resp = doc.RootElement.Deserialize(QQMusicJsonContext.Default.QQRelationListResponse);
        var node = resp?.Req0;
        if (node is null || node.Code != 0 || node.Data is null)
            throw new ApiException(node?.Msg is { Length: > 0 } msg ? msg : "获取关注/粉丝列表失败",
                node?.Code ?? resp?.Code ?? -1);

        var raw = node.Data.List ?? [];
        var users = new List<UserRelationUser>(raw.Count);
        foreach (var item in raw)
        {
            // 歌手条目没有 EncUin(用 MID),用户条目反之;两者都空的异常条目跳过
            var singerMid = item.Mid ?? "";
            var encUin = item.EncryptUin ?? "";
            if (singerMid.Length == 0 && encUin.Length == 0) continue;
            users.Add(new UserRelationUser(
                0,
                FirstNonEmpty(item.Name ?? ""),
                item.AvatarUrl ?? "",
                item.Desc ?? "",
                0,
                item.FanNum,
                MusicSource.QQ,
                encUin,
                singerMid));
        }
        return new QQRelationPage(users, node.Data.HasMore, node.Data.Total);
    }

    /// <summary>他人收藏歌单(网页主页"收藏"Tab 同源)。隐私/失败只空分区,不影响主页头。</summary>
    private async Task<List<Playlist>> GetUserFavPlaylistsSafeAsync(string euin, CancellationToken ct)
    {
        var query = new Dictionary<string, string?>
        {
            ["ct"] = "20",
            ["cid"] = "205360956",
            ["userid"] = euin,
            ["reqtype"] = "3",
            ["sin"] = "0",
            ["ein"] = "200",
            ["format"] = "json",
        };
        try
        {
            using var doc = await GetCAsync("/fav/fcgi-bin/fcg_get_profile_order_asset.fcg", query, ct,
                CBase, $"https://y.qq.com/n/ryqq_v2/profile?uin={euin}").ConfigureAwait(false);
            var resp = doc.RootElement.Deserialize(QQMusicJsonContext.Default.QQProfileOrderAssetResponse);
            if (resp is null || resp.Code != 0)
                return [];
            return (resp.Data?.CdList ?? [])
                .Where(p => p.DissId != 0)
                .Select(p => new Playlist
                {
                    Id = p.DissId,
                    DirId = p.DirId,
                    Source = MusicSource.QQ,
                    Name = p.DissName ?? "",
                    CoverUrl = p.Logo ?? "",
                    TrackCount = p.SongNum,
                    PlayCount = p.ListenNum,
                    CreatorName = p.Nickname ?? "",
                    CanAddTracks = false,
                })
                .ToList();
        }
        catch (Exception ex) when (ex is ApiException or HttpRequestException or TaskCanceledException)
        {
            return [];
        }
    }

    private static Playlist MapHomepageDiss(QQDissItem item)
    {
        var name = FirstNonEmpty(item.Title ?? "", item.DissName ?? "", item.Dirname ?? "");
        var count = item.SongCount != 0 ? item.SongCount : item.SongcountAlt;
        if (count == 0) count = ParseLeadingInt(item.Subtitle);
        return new Playlist
        {
            Id = item.DissId != 0 ? item.DissId : item.DissTid,
            DirId = item.DirId,
            Source = MusicSource.QQ,
            Name = name,
            CoverUrl = FirstNonEmpty(item.Picurl ?? "", item.Logo ?? ""),
            TrackCount = count,
            CanAddTracks = false,
            IsPrivate = item.DirShow == 2,
        };
    }

    private static int ParseLeadingInt(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var length = 0;
        while (length < text.Length && char.IsDigit(text[length])) length++;
        return length > 0 && int.TryParse(text[..length], out var value) ? value : 0;
    }

    public async Task<MusicAccountSummary> GetAccountSummaryAsync(CancellationToken ct = default)
    {
        var profile = await GetUserProfileAsync(ct).ConfigureAwait(false);
        await EnsureVipStatusAsync(ct).ConfigureAwait(false);
        var (follows, followeds) = await GetSelfRelationCountsSafeAsync(ct).ConfigureAwait(false);
        return new MusicAccountSummary
        {
            UserId = profile.UserId,
            Nickname = profile.Nickname,
            AvatarUrl = profile.AvatarUrl,
            IsVip = IsVip,
            MembershipName = _membershipName,
            MembershipLevel = _vipLevel,
            AccountLevel = _musicLevel,
            MembershipExpiresAt = _membershipExpiresAt,
            Follows = follows,
            Followeds = followeds,
        };
    }

    /// <summary>自己的关注/粉丝数：主页 fcg 的 creator.nums（follownum / fansnum，
    /// 其中 follownum = followusernum + followsingernum，与名单页两段之和一致）。
    /// 计数属增强信息：拿不到就回 0，不让它把整张账号卡降级。</summary>
    private async Task<(int Follows, int Followeds)> GetSelfRelationCountsSafeAsync(CancellationToken ct)
    {
        try
        {
            var home = await GetHomepageAsync(ct).ConfigureAwait(false);
            var nums = home.Data?.Creator?.Nums;
            return (nums?.FollowNum ?? 0, nums?.FansNum ?? 0);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (ApiException)
        {
            return (0, 0);
        }
        catch (HttpRequestException)
        {
            return (0, 0);
        }
        catch (System.Text.Json.JsonException)
        {
            return (0, 0);
        }
    }

    private void ResetVipDetails()
    {
        _vipLevel = 0;
        _musicLevel = 0;
        _membershipName = "普通用户";
        _membershipExpiresAt = null;
    }

    private static DateTimeOffset? ToDateTimeOffset(long value)
    {
        if (value <= 0) return null;
        try
        {
            return value > 10_000_000_000
                ? DateTimeOffset.FromUnixTimeMilliseconds(value)
                : DateTimeOffset.FromUnixTimeSeconds(value);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>用户歌单:官方 asset 双模块一次复合拉取 —— PlaylistBaseRead/GetPlaylistByUin(自建,
    /// tid/dirName/picUrl/songNum)+ PlaylistFavRead/GetPlaylistFavInfo(收藏,tid/name/logo/songnum),
    /// 参考开源 multiPlatformMusicApi。老 homepage mydiss 通道对部分账号不再下发歌单名(界面呈现空名),
    /// 仅作为 asset 整体失败时的回落。</summary>
    public async Task<List<Playlist>> GetUserPlaylistsAsync(CancellationToken ct = default)
    {
        await EnsureCredentialValidAsync(ct).ConfigureAwait(false);
        try
        {
            using var doc = await PostMusicuMultiAsync(
            [
                w => WriteModuleReq(w, "req_0", "music.musicasset.PlaylistBaseRead", "GetPlaylistByUin",
                    p => p.WriteString("uin", _uin)),
                w => WriteModuleReq(w, "req_1", "music.musicasset.PlaylistFavRead", "GetPlaylistFavInfo",
                    p => p.WriteString("uin", _uin)),
            ], ct).ConfigureAwait(false);

            var root = doc.RootElement;
            var created = root.TryGetProperty("req_0", out var c)
                ? c.Deserialize(QQMusicJsonContext.Default.QQCreatedPlaylistsResponse) : null;
            var fav = root.TryGetProperty("req_1", out var f)
                ? f.Deserialize(QQMusicJsonContext.Default.QQFavPlaylistsResponse) : null;

            // 任一模块回负/非零业务码(80030/80050=凭据残缺或失效)→ 抛出走 homepage 回落;
            // 双码皆 0 才认作成功(新账号无歌单返回空列表是合法状态)。
            if (created is null || fav is null || created.Code != 0 || fav.Code != 0)
                throw new ApiException(
                    $"获取用户歌单失败(created={created?.Code ?? -1},fav={fav?.Code ?? -1})",
                    PickErrorCode(created?.Code, fav?.Code));

            var list = new List<Playlist>();
            foreach (var d in created.Data?.VPlaylist ?? [])
            {
                if (d.Tid == 0) continue;
                list.Add(new Playlist
                {
                    Id = d.Tid,
                    DirId = d.DirId,
                    Source = MusicSource.QQ,
                    Name = OrUnnamed(FirstNonEmpty(d.DirName)),
                    TrackCount = d.SongNum,
                    CoverUrl = FirstNonEmpty(d.PicUrl),
                    Description = d.Desc ?? "",
                    CanAddTracks = d.DirId != 0,
                });
            }
            foreach (var d in fav.Data?.VList ?? [])
            {
                if (d.Tid == 0) continue;
                list.Add(new Playlist
                {
                    Id = d.Tid,
                    Source = MusicSource.QQ,
                    Name = OrUnnamed(FirstNonEmpty(d.Name)),
                    TrackCount = d.SongNum,
                    CoverUrl = FirstNonEmpty(d.Logo),
                    Description = d.Desc ?? "",
                });
            }
            return list;
        }
        catch (ApiException)
        {
            return await GetUserPlaylistsViaHomepageAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>探针专用(--qqdumppl):dump 用户歌单两通道的原始首条目 JSON,确认服务端
    /// 字段名(如播放量)后再补 DTO 映射。</summary>
    internal async Task<string> DumpUserPlaylistsRawAsync(CancellationToken ct = default)
    {
        using var doc = await PostMusicuMultiAsync(
        [
            w => WriteModuleReq(w, "req_0", "music.musicasset.PlaylistBaseRead", "GetPlaylistByUin",
                p => p.WriteString("uin", _uin)),
            w => WriteModuleReq(w, "req_1", "music.musicasset.PlaylistFavRead", "GetPlaylistFavInfo",
                p => p.WriteString("uin", _uin)),
        ], ct).ConfigureAwait(false);
        var root = doc.RootElement.Clone();
        return root.GetRawText();
    }

    /// <summary>探针专用(--qqdumppl):dump uniform_get_Dissinfo 歌单详情原始响应(data 段),
    /// 确认详情通道是否携带播放量。</summary>
    internal async Task<string> DumpSonglistDetailRawAsync(long tid, CancellationToken ct = default)
    {
        using var doc = await PostMusicuAsync(w =>
        {
            WriteModuleReq(w, "music.srfDissInfo.aiDissInfo", "uniform_get_Dissinfo", p =>
            {
                p.WriteNumber("disstid", tid);
                p.WriteNumber("userinfo", 1);
                p.WriteNumber("tag", 1);
                p.WriteNumber("orderlist", 1);
                p.WriteNumber("song_begin", 0);
                p.WriteNumber("song_num", 1);
                p.WriteNumber("onlysonglist", 0);
                p.WriteString("enc_host_uin", "");
            });
        }, ct).ConfigureAwait(false);
        return doc.RootElement.Clone().GetRawText();
    }

    /// <summary>探针专用:任意 module/method 的只读探针入口 —— 走完整 comm/凭证链路,
    /// 用来确认某个上游模块是否还活着、回包结构如何(如私人FM各候选通道)。
    /// 写请求请走 <see cref="SecureAssetWriteAsync"/>,生产路径勿用。</summary>
    internal Task<JsonDocument> ProbeModuleAsync(string module, string method,
        Action<Utf8JsonWriter> writeParam, CancellationToken ct = default)
        => PostMusicuAsync(w => WriteModuleReq(w, module, method, writeParam), ct);

    /// <summary>探针专用(--qq-user-pl):dump 他人主页原始响应,确认 mydiss.list 条目是否带隐私标记。</summary>
    internal async Task<string> DumpUserHomepageRawAsync(string euin, CancellationToken ct = default)
    {
        var query = new Dictionary<string, string?>
        {
            ["_"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(),
            ["cv"] = "4747474",
            ["ct"] = "24",
            ["inCharset"] = "utf-8",
            ["uin"] = _uin,
            ["userid"] = euin,
            ["reqfrom"] = "1",
            ["reqtype"] = "0",
            ["loginUin"] = _uin,
            ["cid"] = "205360838",
        };
        using var doc = await GetCAsync("/rsc/fcgi-bin/fcg_get_profile_homepage.fcg", query, ct,
            HomepageBase, $"https://y.qq.com/n/ryqq_v2/profile?uin={euin}").ConfigureAwait(false);
        return doc.RootElement.GetRawText();
    }

    /// <summary>回落:老主页通道 mydiss.list(字段随版本漂移取兜底;可能缺名,置占位文案)。</summary>
    private async Task<List<Playlist>> GetUserPlaylistsViaHomepageAsync(CancellationToken ct)
    {
        var home = await GetHomepageAsync(ct).ConfigureAwait(false);
        return (home.Data?.Mydiss?.List ?? new List<QQDissItem>())
            .Select(d => new Playlist
            {
                Id = d.DissId != 0 ? d.DissId : d.DissTid,
                Source = MusicSource.QQ,
                Name = OrUnnamed(FirstNonEmpty(d.DissName, d.Dirname)),
                TrackCount = d.SongCount != 0 ? d.SongCount : d.SongcountAlt,
                CoverUrl = FirstNonEmpty(d.Picurl, d.Logo),
                Description = d.Intro ?? "",
            })
            .Where(p => p.Id != 0)
            .ToList();
    }

    /// <summary>QQ 歌单原生分页结果。HasMore 依据页长与服务端总数共同判断；
    /// TotalCount 供逻辑全量播放队列定位未物化歌曲。</summary>
    internal sealed record PlaylistTrackPage(IReadOnlyList<Song> Songs, bool HasMore, int TotalCount);

    /// <summary>首页曲目为空时的错误文案:null = 正常(本人私密歌单能读到歌 / 新建的空私密歌单 /
    /// 真正的空歌单)。⚠ 只在"标称有歌却一首都读不到"时报错,不能只看 dir_show==2 ——
    /// 自己创建的私密歌单读回同样带 2(见 user-page.md §5.1)。
    /// 抽成 internal static 供无头探针离线验,不联网、不写账号。</summary>
    internal static string? ResolveEmptyPageError(int dirShow, int songCount, long totalSongNum, int begin)
    {
        if (songCount > 0 || begin != 0 || totalSongNum <= 0) return null;
        return dirShow == 2
            ? "该歌单被主人设为隐私，仅本人可见"
            : $"歌单中的 {totalSongNum} 首暂不可见，可能已被设为隐私或全部下架";
    }

    /// <summary>读取 QQ 歌单的一页曲目。聚合歌单用它逐页上屏，普通 QQ 歌单仍可在外层拉齐全量。
    /// ⚠ 他人的隐私歌单服务端照旧回 code=0 + total_song_num,但 songlist 为空、
    /// dirinfo 换成"歌单被主人设为隐私"(dir_show=2)——不识别就会呈现成"空歌单"。</summary>
    internal async Task<PlaylistTrackPage> GetPlaylistTrackPageAsync(
        long id, int begin, int pageSize = 300, CancellationToken ct = default)
    {
        using var doc = await PostMusicuAsync(w =>
        {
            WriteModuleReq(w, "music.srfDissInfo.aiDissInfo", "uniform_get_Dissinfo", p =>
            {
                p.WriteNumber("disstid", id);
                p.WriteNumber("userinfo", 1);
                p.WriteNumber("tag", 1);
                p.WriteNumber("orderlist", 1);
                p.WriteNumber("song_begin", begin);
                p.WriteNumber("song_num", pageSize);
                p.WriteNumber("onlysonglist", 0);
                p.WriteString("enc_host_uin", "");
            });
        }, ct).ConfigureAwait(false);

        var resp = doc.RootElement.Deserialize(QQMusicJsonContext.Default.QQUniformDissResponse);
        var req = resp?.Req0;
        if (resp is null || req is null || req.Code != 0 || req.Data is null || req.Data.Code != 0)
            throw new ApiException(req?.Code == 1000 || req is { Code: 0, Data.Code: 1000 }
                ? "登录已失效或 Cookie 不完整,请重新登录"
                : $"获取歌单曲目失败(code={req?.Code ?? -1}/{req?.Data?.Code ?? -1},可能是无效或不可见的歌单)",
                PickErrorCode(req?.Code, req?.Data?.Code));

        var pageSonglist = req.Data.Songlist ?? [];
        // 他人的隐私歌单:code 仍是 0、total_song_num 仍是列表接口给的标称数(如 204),
        // 但 dirinfo 被服务端整份替换成"歌单被主人设为隐私"(dir_show=2)、songlist 恒空。
        // ⚠ 判据必须是"标称有歌却一首都读不到",不能只看 dir_show==2:
        // 自己创建的私密歌单读回同样带 dir_show=2,但本人能正常读到 songlist(见 user-page.md §5.1,
        // simple-music 实号跑通过加删歌曲);刚建的空私密歌单 total=0,也不该报"被主人设为隐私"。
        // 早期一律抛会让"创建私密歌单"这个功能自己把自己锁在门外。
        var emptyError = ResolveEmptyPageError(req.Data.DirInfo?.DirShow ?? 0,
            pageSonglist.Count, req.Data.TotalSongNum, begin);
        if (emptyError is not null)
            throw new ApiException(emptyError, -1);

        var songs = new List<Song>(pageSonglist.Count);
        foreach (var t in pageSonglist)
        {
            var song = MapTrack(t);
            if (song.Id != 0 || song.Mid.Length > 0) songs.Add(song);
        }

        var total = req.Data.TotalSongNum;
        // ⚠ song_begin 是**原始歌单下标**,不是"已返回条数":服务端会把失效/下架条目剔出 songlist
        // (实测《听歌吧》标称 1082 首,song_num=300 首页只回 295 条;按返回条数推进会重复 5 首,
        // 按 pageSize 推进则两组结果 id 集合完全一致)。所以"song_begin 是否还在标称总数内"
        // 才是到底判据 —— 用"本页条数 == pageSize"会把 300 首以上的歌单永远截在第一页。
        var hasMore = pageSonglist.Count > 0
            && (total > 0 ? begin + pageSize < total : pageSonglist.Count >= pageSize);
        // 空页不能把总数抬到 begin(越界请求会回 0 条,begin 却已越过标称总数)
        var knownCount = pageSonglist.Count > 0 ? begin + pageSonglist.Count : total;
        var totalCount = total is > int.MaxValue ? int.MaxValue : (int)Math.Max(total, knownCount);
        return new PlaylistTrackPage(songs, hasMore, totalCount);
    }

    /// <summary>批量取歌单播放量(dirinfo.listennum)。asset 列表通道(GetPlaylistByUin)的 play_cnt
    /// 恒回 0 不下发真实值,uniform_get_Dissinfo 详情通道才携带(2026-10-04 实测:听歌吧 listennum=37983,
    /// 列表通道 21 条 play_cnt 全 0)。多模块 musicu 按 10 个/块合并 POST;单 req 失败静默跳过 ——
    /// 播放量缺失只是展示不完整,不值得报错。</summary>
    internal async Task<Dictionary<long, double>> GetPlaylistPlayCountsAsync(
        IEnumerable<long> tids, CancellationToken ct = default)
    {
        var result = new Dictionary<long, double>();
        var list = tids.Distinct().ToArray();
        const int chunk = 10;
        for (var offset = 0; offset < list.Length; offset += chunk)
        {
            var batch = list.Skip(offset).Take(chunk).ToArray();
            try
            {
                using var doc = await PostMusicuMultiAsync(
                    batch.Select((tid, i) => (Action<Utf8JsonWriter>)(w => WriteModuleReq(
                        w, $"req_{i}", "music.srfDissInfo.aiDissInfo", "uniform_get_Dissinfo", p =>
                        {
                            p.WriteNumber("disstid", tid);
                            p.WriteNumber("userinfo", 1);
                            p.WriteNumber("tag", 1);
                            p.WriteNumber("orderlist", 1);
                            p.WriteNumber("song_begin", 0);
                            p.WriteNumber("song_num", 1); // 只为 dirinfo,songlist 带一首压响应体
                            p.WriteNumber("onlysonglist", 0);
                            p.WriteString("enc_host_uin", "");
                        }))).ToArray(), ct).ConfigureAwait(false);

                var root = doc.RootElement;
                for (var i = 0; i < batch.Length; i++)
                {
                    if (!root.TryGetProperty($"req_{i}", out var req)
                        || req.ValueKind != JsonValueKind.Object) continue;
                    if (req.TryGetProperty("code", out var codeEl)
                        && codeEl.ValueKind == JsonValueKind.Number && codeEl.GetInt64() != 0) continue;
                    if (!req.TryGetProperty("data", out var data)
                        || data.ValueKind != JsonValueKind.Object) continue;
                    if (data.TryGetProperty("code", out var dataCode)
                        && dataCode.ValueKind == JsonValueKind.Number && dataCode.GetInt64() != 0) continue;
                    if (!data.TryGetProperty("dirinfo", out var dir)
                        || dir.ValueKind != JsonValueKind.Object) continue;
                    if (dir.TryGetProperty("listennum", out var listen)
                        && listen.ValueKind == JsonValueKind.Number)
                        result[batch[i]] = listen.GetDouble();
                }
            }
            catch (Exception ex) when (ex is ApiException or JsonException or HttpRequestException)
            {
                // 该块失败跳过,继续下一块
            }
        }
        return result;
    }

    /// <summary>歌单全量曲目:music.srfDissInfo.aiDissInfo/uniform_get_Dissinfo(与网页端同源,
    /// 条目为 track_info 同构复用 MapTrack)。旧 DissInfo/CgiGetDiss 与 qzone fcg_ucc 均已失效 ——
    /// CgiGetDiss 现网对缺 userinfo/tag/orderlist 的请求只回 code=0 但 songlist 空(详情页白屏);
    /// 按 song_begin/song_num 分页拉齐 total_song_num(返回条目会被服务端剔失效条目,故按请求页长推进)。</summary>
    public async Task<List<Song>> GetPlaylistTracksAsync(long id, CancellationToken ct = default)    {
        const int pageSize = 300;
        var songs = new List<Song>();
        for (var begin = 0; ; begin += pageSize)
        {
            var page = await GetPlaylistTrackPageAsync(id, begin, pageSize, ct).ConfigureAwait(false);
            songs.AddRange(page.Songs);
            // 空白页兜底:整页条目全部失效时别原地打转(hasMore 已按总数判过,这里只防服务端异常)
            if (!page.HasMore || page.Songs.Count == 0) break;
        }
        return songs;
    }

    /// <summary>"猜你喜欢"电台 id(QQ 私人FM 的取歌入口)。实测见 <c>--qq-fm</c>:
    /// 老电台模块 <c>pf.radiosvr/GetRadiosonglist</c> 仍可用,新版
    /// <c>music.radio.RadioServer/get_radio_track</c> 一律回 500003。</summary>
    private const int GuessYouLikeRadioId = 99;

    /// <summary>私人FM:猜你喜欢电台一批(实测 10 首)。<c>firstplay=1</c> 让服务端按账号口味
    /// 重新随机 —— 连打两次两批不重复(9/10 首、重叠 0),可直接当无限流用。
    /// 未登录或账号无推荐内容时回空列表,由调用方与其它音源互为兜底。</summary>
    public async Task<List<Song>> GetPersonalFmAsync(CancellationToken ct = default)
    {
        using var doc = await PostMusicuAsync(w =>
        {
            WriteModuleReq(w, "pf.radiosvr", "GetRadiosonglist", p =>
            {
                p.WriteNumber("id", GuessYouLikeRadioId);
                p.WriteNumber("firstplay", 1);
                p.WriteNumber("num", 10);
            });
        }, ct).ConfigureAwait(false);

        var resp = doc.RootElement.Deserialize(QQMusicJsonContext.Default.QQRadioFmResponse);
        var req = resp?.Req0;
        if (req is null || req.Code != 0)
            throw new ApiException($"获取私人FM失败(code={req?.Code ?? -1})", req?.Code ?? -1);

        return (req.Data?.TrackList ?? [])
            .Select(track => MapTrack(track, hasFullQualityMetadata: true))
            .Where(song => song.Id != 0)
            .ToList();
    }

    /// <summary>每日推荐歌曲:官方"每日30首"歌单(与 PC 客户端同源)——RecommendFeed 首页货架取
    /// "每日30首"卡片的当日动态 disstid,再走 CgiGetDiss 拉全曲目。接口异常/卡片缺失回落
    /// 雷达流 GetRadarSong;两条路径都失败才抛 ApiException。</summary>
    public async Task<List<Song>> GetDailyRecommendSongsAsync(CancellationToken ct = default)
    {
        try
        {
            return await GetDaily30FromFeedAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ApiException or JsonException)
        {
            // 响应字段漂移(JsonException)与业务码失败同样走雷达流回落
            return await GetDailyFromRadarAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>官方每日30首:feed 货架 → "每日30首"卡片 → 当日 disstid → CgiGetDiss。
    /// disstid 每日轮换;当日个别曲目下架时歌单可少于 30 首,空歌单按异常处理走回落。</summary>
    private async Task<List<Song>> GetDaily30FromFeedAsync(CancellationToken ct)
    {
        long dissTid;
        using (var doc = await PostMusicuAsync(w =>
        {
            WriteModuleReq(w, "music.recommend.RecommendFeed", "get_recommend_feed", p =>
            {
                p.WriteNumber("direction", 0);
                p.WriteNumber("page", 1);
                p.WriteStartArray("v_cache");
                p.WriteEndArray();
                p.WriteStartArray("v_uniq");
                p.WriteEndArray();
                p.WriteNumber("s_num", 0);
            });
        }, ct).ConfigureAwait(false))
        {
            var resp = doc.RootElement.Deserialize(QQMusicJsonContext.Default.QQRecommendFeedResponse);
            var req = resp?.Req0;
            if (req is null || req.Code != 0)
                throw new ApiException($"获取每日推荐入口失败(code={req?.Code ?? -1})", req?.Code ?? -1);
            dissTid = (req.Data?.VShelf ?? [])
                .SelectMany(s => s.VNiche ?? [])
                .SelectMany(n => n.VCard ?? [])
                .FirstOrDefault(c => c.Title == DailyRecommendEntryTitle && c.Id != 0)?.Id ?? 0;
        }
        if (dissTid == 0)
            throw new ApiException("feed 中未找到\"每日30首\"入口卡片", -1);

        var songs = await GetPlaylistTracksAsync(dissTid, ct).ConfigureAwait(false);
        if (songs.Count == 0)
            throw new ApiException("每日30首歌单返回为空", -1);
        return songs;
    }

    /// <summary>雷达流日推(官方路径回落):GetRadarSong ReqType=2 串行翻页收集 RecommendSongIds
    /// (每页约 5 首,时间窗内随机洗牌、跨页基本不重叠),攒够超额样本后经 pf_song_detail_svr
    /// 批量解析前 30 首。业务码非 0 抛 ApiException;零数据同样抛 —— 现网对未登录/新账号
    /// 返回的是"空成功"而非错误码。</summary>
    private async Task<List<Song>> GetDailyFromRadarAsync(CancellationToken ct)
    {
        const int TargetCount = 30, Oversample = 40, MaxPages = 12;
        var ids = new List<long>();
        var seen = new HashSet<long>();
        for (var page = 1; page <= MaxPages && ids.Count < Oversample; page++)
        {
            using var doc = await PostMusicuAsync(w =>
            {
                WriteModuleReq(w, "music.recommend.TrackRelationServer", "GetRadarSong", p =>
                {
                    p.WriteNumber("Page", page);
                    p.WriteNumber("ReqType", 2);
                    p.WriteStartArray("FavSongs");
                    p.WriteEndArray();
                    p.WriteStartArray("EntranceSongs");
                    p.WriteEndArray();
                });
            }, ct).ConfigureAwait(false);

            var resp = doc.RootElement.Deserialize(QQMusicJsonContext.Default.QQRadarResponse);
            var req = resp?.Req0;
            if (req is null || req.Code != 0)
                throw new ApiException(req?.Code == 500003
                    ? "未登录或登录已失效,每日推荐需要有效的 QQ 音乐 Cookie"
                    : $"获取每日推荐失败(code={req?.Code ?? -1})", req?.Code ?? -1);

            foreach (var id in req.Data?.RecommendSongIds ?? new List<long>())
                if (id != 0 && seen.Add(id)) ids.Add(id);
            if (req.Data?.HasMore != true) break;
        }
        if (ids.Count == 0)
            throw new ApiException("QQ 音乐未返回每日推荐数据(未登录或账号暂无推荐内容)", -1);
        return await ResolveSongsByIdsAsync(ids.Take(TargetCount), ct).ConfigureAwait(false);
    }

    /// <summary>按数字 id 批量取完整曲目:pf_song_detail_svr/get_song_detail_yqq 一条一个子请求,
    /// 单 POST 合并 ≤15 条省 RTT;单个子请求失败静默跳过。顺带填充 mid 缓存(MapTrack)。</summary>
    private async Task<List<Song>> ResolveSongsByIdsAsync(IEnumerable<long> ids, CancellationToken ct)
    {
        var songs = new List<Song>();
        foreach (var chunk in ChunkList(ids.ToList(), 15))
        {
            using var doc = await PostMusicuMultiAsync(chunk.Select((id, i) =>
                (Action<Utf8JsonWriter>)(w => WriteModuleReq(w, $"req_{i}",
                    "music.pf_song_detail_svr", "get_song_detail_yqq", p =>
                    {
                        p.WriteNumber("song_type", 0);
                        p.WriteString("song_mid", "");
                        p.WriteNumber("song_id", id);
                    }))).ToList(), ct).ConfigureAwait(false);

            foreach (var t in ExtractTracksByKeyPrefix(doc.RootElement, "req_"))
            {
                if (t is null) continue;
                var s = MapTrack(t);
                if (s.Id != 0 || s.Mid.Length > 0) songs.Add(s);
            }
        }
        return songs;
    }

    private static List<List<T>> ChunkList<T>(List<T> source, int size)
    {
        var chunks = new List<List<T>>();
        for (var i = 0; i < source.Count; i += size)
            chunks.Add(source.GetRange(i, Math.Min(size, source.Count - i)));
        return chunks;
    }

    /// <summary>从 musicu 复合响应里提取所有 req_* 子节点的 track_info(容错:缺字段/非 0 码的子请求跳过)。</summary>
    private static List<QQTrackDto?> ExtractTracksByKeyPrefix(JsonElement root, string keyPrefix)
    {
        var tracks = new List<QQTrackDto?>();
        foreach (var sub in root.EnumerateObject())
        {
            if (!sub.Name.StartsWith(keyPrefix, StringComparison.Ordinal) || sub.Value.ValueKind != JsonValueKind.Object)
                continue;
            var node = sub.Value;
            try
            {
                if (!node.TryGetProperty("code", out var codeEl) || codeEl.GetInt32() != 0) continue;
                if (!node.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) continue;
                if (!data.TryGetProperty("track_info", out var tr) || tr.ValueKind == JsonValueKind.Null) continue;
                tracks.Add(tr.Deserialize(QQMusicJsonContext.Default.QQTrackDto));
            }
            catch
            {
                // 形状漂移的子请求跳过,不影响其余曲目
            }
        }
        return tracks;
    }

    // ---------- 歌手/专辑(mid 维度,QQ 专属导航页)----------

    /// <summary>歌手歌曲:musichall.song_list_server/GetSingerSongList(条目为 songInfo 包裹的标准曲目)。
    /// <paramref name="order"/> 是服务端的排序档:1=热度(歌手页默认),2=按发行时间倒序
    /// (实测见 <c>--qq-singer-songs</c>)。做"关注歌手新歌"必须用 2。</summary>
    public async Task<List<Song>> GetArtistSongsAsync(string singerMid, int limit = 30,
        CancellationToken ct = default, int order = 1)
    {
        using var doc = await PostMusicuAsync(w =>
        {
            WriteModuleReq(w, "musichall.song_list_server", "GetSingerSongList", p =>
            {
                p.WriteString("singerMid", singerMid);
                p.WriteNumber("order", order);
                p.WriteNumber("number", limit);
                p.WriteNumber("begin", 0);
            });
        }, ct).ConfigureAwait(false);
        var resp = doc.RootElement.Deserialize(QQMusicJsonContext.Default.QQSongEntriesResponse);
        return MapSongEntries(resp?.Req0?.Code, resp?.Req0?.Data?.SongList);
    }

    /// <summary>歌手歌曲分页(GetSingerSongList begin/number):歌手页"查看更多"歌曲页流式加载用。
    /// TotalNum 为歌手歌曲总数(服务端不给/为 0 时由调用方按页长判断是否还有下一页)。</summary>
    public async Task<(IReadOnlyList<Song> Songs, int Total)> GetArtistSongPageAsync(
        string singerMid, int begin, int pageSize, CancellationToken ct = default)
    {
        using var doc = await PostMusicuAsync(w =>
        {
            WriteModuleReq(w, "musichall.song_list_server", "GetSingerSongList", p =>
            {
                p.WriteString("singerMid", singerMid);
                p.WriteNumber("order", 1);
                p.WriteNumber("number", pageSize);
                p.WriteNumber("begin", begin);
            });
        }, ct).ConfigureAwait(false);
        var resp = doc.RootElement.Deserialize(QQMusicJsonContext.Default.QQSongEntriesResponse);
        var songs = MapSongEntries(resp?.Req0?.Code, resp?.Req0?.Data?.SongList);
        return (songs, resp?.Req0?.Data?.TotalNum ?? 0);
    }

    /// <summary>歌手专辑分页(GetAlbumList begin/number):"查看更多"专辑页流式加载用。
    /// ⚠ <paramref name="order"/> 与歌曲那套**不是**同一套语义(实测见 <c>--qq-albums</c>):
    /// 0=按发行时间倒序(网页版默认,最新在前);1=另一套顺序,会把最近发布的十几张**甩到列表末尾**
    /// (鸣潮先约电台 order=1 首屏从 2026-07-29《待春归》开始,11-13 的《放课后时光》排到第 60 条之后);
    /// 2/3 与 0 实测一致,但只有 0 有明确来源,别用。总数服务端不下发,
    /// 由调用方按页长判断是否还有下一页。</summary>
    public async Task<IReadOnlyList<ArtistAlbumItem>> GetArtistAlbumPageAsync(
        string singerMid, int begin, int pageSize, CancellationToken ct = default, int order = 0)
    {
        using var doc = await PostMusicuAsync(w =>
        {
            WriteModuleReq(w, "music.musichallAlbum.AlbumListServer", "GetAlbumList", p =>
            {
                p.WriteString("singerMid", singerMid);
                p.WriteNumber("order", order);
                p.WriteNumber("number", pageSize);
                p.WriteNumber("begin", begin);
            });
        }, ct).ConfigureAwait(false);
        var resp = doc.RootElement.Deserialize(QQMusicJsonContext.Default.QQAlbumListResponse);
        var req = resp?.Req0;
        if (req is null || req.Code != 0 || req.Data?.AlbumList is null)
            throw new ApiException($"获取歌手专辑失败(code={req?.Code ?? -1})", req?.Code ?? -1);
        return req.Data.AlbumList
            .Where(a => !string.IsNullOrEmpty(a.AlbumMid))
            .Select(a => new ArtistAlbumItem
            {
                Id = a.AlbumId,
                Mid = a.AlbumMid!,
                Name = a.AlbumName ?? "",
                PicUrl = string.Format(CoverTemplate, a.AlbumMid!),
                Size = a.TotalNum,
                // publishDate 形如 "yyyy-MM-dd",统一成毫秒时间戳(与网易云 publishTime 同口径)
                PublishTime = DateTimeOffset.TryParse(a.PublishDate, CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var pd) ? pd.ToUnixTimeMilliseconds() : 0,
                Type = a.AlbumType ?? "",
            })
            .ToList();
    }

    /// <summary>歌手专辑列表:music.musichallAlbum.AlbumListServer/GetAlbumList(封面按 albummid 拼模板)。
    /// 走 order=0(最新在前),歌手页横向区只取前 <paramref name="limit"/> 张也有最新专辑。
    /// 总数服务端不下发,满页才继续翻。</summary>
    public async Task<List<ArtistAlbumItem>> GetArtistAlbumsAsync(string singerMid, int limit = 50, CancellationToken ct = default)
    {
        // 服务端单页上限 30(number 传 50 也只回 30),按 30 取才不会被"30 < 50"骗成没有下一页
        const int maxPageSize = 30;
        var all = new List<ArtistAlbumItem>();
        var offset = 0;
        while (all.Count < limit)
        {
            var take = Math.Min(maxPageSize, limit - all.Count);
            var page = await GetArtistAlbumPageAsync(singerMid, offset, take, ct).ConfigureAwait(false);
            all.AddRange(page);
            if (page.Count < take) break;
            offset += page.Count;
        }
        return all;
    }

    /// <summary>批量查专辑曲数:一次 musicu 请求带 N 个 GetAlbumSongList 子模块(num=1 只为读 data.totalNum)。
    /// 歌手专辑列表接口(GetAlbumList)的 totalNum 恒为 0,曲数只能这样补;实测 30 个子模块单次 0.23s 全成功。
    /// 失败/缺失的 mid 不进结果字典,调用方按"锦上添花"处理。</summary>
    public async Task<Dictionary<string, int>> GetAlbumSongCountsAsync(
        IReadOnlyList<string> albumMids, CancellationToken ct = default)
    {
        var counts = new Dictionary<string, int>();
        var mids = albumMids.Where(m => !string.IsNullOrEmpty(m)).Distinct().ToList();
        // 分块 30:单请求子模块数留有余量,超过一块的串行补
        foreach (var chunk in mids.Chunk(30))
        {
            var reqs = new List<Action<Utf8JsonWriter>>(chunk.Length);
            for (var i = 0; i < chunk.Length; i++)
            {
                var albumMid = chunk[i];
                var idx = i; // 键必须逐个带序号:四参重载把键写死成 req_0,N 个全叠一个键只回一个
                reqs.Add(w => WriteModuleReq(w, $"req_{idx}", "music.musichallAlbum.AlbumSongList",
                    "GetAlbumSongList", p =>
                {
                    p.WriteString("albumMid", albumMid);
                    p.WriteNumber("num", 1);
                    p.WriteNumber("begin", 0);
                }));
            }

            using var doc = await PostMusicuMultiAsync(reqs, ct).ConfigureAwait(false);
            for (var i = 0; i < chunk.Length; i++)
            {
                if (!doc.RootElement.TryGetProperty($"req_{i}", out var req)
                    || req.ValueKind != JsonValueKind.Object)
                    continue;
                if (req.TryGetProperty("code", out var code)
                    && code.ValueKind == JsonValueKind.Number && code.GetInt32() != 0)
                    continue;
                if (req.TryGetProperty("data", out var data)
                    && data.ValueKind == JsonValueKind.Object
                    && data.TryGetProperty("totalNum", out var totalNum)
                    && totalNum.ValueKind == JsonValueKind.Number
                    && totalNum.GetInt32() > 0)
                    counts[chunk[i]] = totalNum.GetInt32();
            }
        }

        return counts;
    }

    /// <summary>专辑全量曲目:music.musichallAlbum.AlbumSongList/GetAlbumSongList(单专辑一次拉全,通常 ≤ 100 首)。</summary>
    public async Task<List<Song>> GetAlbumSongsByMidAsync(string albumMid, int limit = 200, CancellationToken ct = default)
    {
        using var doc = await PostMusicuAsync(w =>
        {
            WriteModuleReq(w, "music.musichallAlbum.AlbumSongList", "GetAlbumSongList", p =>
            {
                p.WriteString("albumMid", albumMid);
                p.WriteNumber("num", limit);
                p.WriteNumber("begin", 0);
            });
        }, ct).ConfigureAwait(false);
        var resp = doc.RootElement.Deserialize(QQMusicJsonContext.Default.QQSongEntriesResponse);
        // songList 不是曲序:实测 15 张专辑 12 张乱(33 首那张开头 33,13,31,1,…;9 首那张 1,4,3,8,2,9,6,5,7),
        // 真实曲序只在 songInfo.index_album(跨碟全局连续 1..N,实测无缺失)。缺字段按最大排,OrderBy 稳定 ⇒ 保留原顺序。
        var ordered = resp?.Req0?.Data?.SongList?
            .OrderBy(e => e.SongInfo is { IndexAlbum: > 0 } s ? s.IndexAlbum : int.MaxValue)
            .ToList();
        return MapSongEntries(resp?.Req0?.Code, ordered);
    }

    /// <summary>专辑基础信息(名字/发行日期/简介):music.musichallAlbum.AlbumInfoServer/GetAlbumDetail。</summary>
    public async Task<QQAlbumInfo> GetAlbumInfoByMidAsync(string albumMid, CancellationToken ct = default)
    {
        using var doc = await PostMusicuAsync(w =>
        {
            WriteModuleReq(w, "music.musichallAlbum.AlbumInfoServer", "GetAlbumDetail",
                p => p.WriteString("albumMid", albumMid));
        }, ct).ConfigureAwait(false);
        var resp = doc.RootElement.Deserialize(QQMusicJsonContext.Default.QQAlbumDetailResponse);
        var b = resp?.Req0?.Data?.BasicInfo;
        if (resp?.Req0 is null || resp.Req0.Code != 0 || b is null)
            throw new ApiException($"获取专辑信息失败(code={resp?.Req0?.Code ?? -1})", resp?.Req0?.Code ?? -1);
        return new QQAlbumInfo(b.AlbumName ?? "", b.PublishDate ?? "", b.Desc ?? "");
    }

    /// <summary>songInfo 包裹层列表统一映射;业务码非 0 抛 ApiException。</summary>
    private List<Song> MapSongEntries(int? code, List<QQSongEntryDto>? list)
    {
        if (code is not 0)
            throw new ApiException(code == 500003
                ? "未登录或登录已失效,请重新登录"
                : $"获取数据失败(code={code ?? -1})", code ?? -1);
        var songs = new List<Song>();
        foreach (var e in list ?? new List<QQSongEntryDto>())
        {
            if (e.SongInfo is null) continue;
            var s = MapTrack(e.SongInfo);
            if (s.Id != 0 || s.Mid.Length > 0) songs.Add(s);
        }
        return songs;
    }

    // ---------- 官方榜单(musicToplist.ToplistInfoServer)----------

    /// <summary>榜单元数据(GetAll):四个分组共 30 个榜,匿名可用。MV 榜没有可播曲目,直接滤掉;
    /// 返回顺序按接口分组顺序(巅峰榜在最前),组内的榜已经是"飙升/热歌/新歌…"。
    /// ⚠ topId 不是 disstid,取曲目必须走 <see cref="GetToplistSongsAsync"/>。</summary>
    public async Task<List<ToplistItem>> GetToplistsAsync(int limit = 6, CancellationToken ct = default)
    {
        using var doc = await PostMusicuAsync(
            w => WriteModuleReq(w, "musicToplist.ToplistInfoServer", "GetAll", _ => { }), ct).ConfigureAwait(false);
        var resp = doc.RootElement.Deserialize(QQMusicJsonContext.Default.QQToplistAllResponse);
        var req = resp?.Req0;
        if (req is null || req.Code != 0 || req.Data?.Group is null)
            throw new ApiException($"获取榜单失败(code={req?.Code ?? -1})", req?.Code ?? -1);

        var items = new List<ToplistItem>(limit);
        foreach (var one in req.Data.Group.SelectMany(g => g.Toplist ?? []))
        {
            if (items.Count >= limit) break;
            var name = one.Title ?? "";
            if (name.Length == 0 || name.Contains("MV", StringComparison.Ordinal)) continue;
            var cover = FirstNonEmpty(one.FrontPicUrl, one.MbFrontPicUrl, one.HeadPicUrl);
            // updateTime 是榜首更新日(「2026-11-01」),不是时间戳;拿月和日当更新节奏就够了
            var updateText = (one.UpdateTime ?? "") is { Length: >= 10 } d ? d[5..] + " 更新" : "";
            items.Add(new ToplistItem(one.TopId, name, cover, updateText,
                one.TotalNum, one.ListenNum, MusicSource.QQ) { Description = one.Intro ?? "" });
        }
        return items;
    }

    /// <summary>榜单曲目:GetDetail 分页只给 id/标题/歌手(没有 songmid),播放所需的完整曲目
    /// 再经 pf_song_detail_svr 按 id 解析(15 首/请求)。limit 取榜单上限(热歌 300 首),
    /// 打开榜单页时通常只取前 100 首。</summary>
    public async Task<List<Song>> GetToplistSongsAsync(int topId, int limit = 100, CancellationToken ct = default)
    {
        const int pageSize = 100;
        var ids = new List<long>();
        for (var offset = 0; offset < limit; offset += pageSize)
        {
            var num = Math.Min(pageSize, limit - offset);
            using var doc = await PostMusicuAsync(w =>
                WriteModuleReq(w, "musicToplist.ToplistInfoServer", "GetDetail", p =>
                {
                    p.WriteNumber("topId", topId);
                    p.WriteNumber("offset", offset);
                    p.WriteNumber("num", num);
                    p.WriteString("period", "");
                }), ct).ConfigureAwait(false);
            var resp = doc.RootElement.Deserialize(QQMusicJsonContext.Default.QQToplistDetailResponse);
            var req = resp?.Req0;
            if (req is null || req.Code != 0 || req.Data?.Data is null)
                throw new ApiException($"获取榜单曲目失败(code={req?.Code ?? -1})", req?.Code ?? -1);

            var page = req.Data.Data.Song ?? [];
            ids.AddRange(page.Select(s => s.SongId).Where(id => id != 0));
            if (page.Count < num) break;
        }
        if (ids.Count == 0) return new();
        return await ResolveSongsByIdsAsync(ids.Take(limit), ct).ConfigureAwait(false);
    }

    /// <summary>推荐歌单(客户端里叫「你的私荐歌单」)。两条通道:
    /// ① 推荐流 <c>get_recommend_feed</c> 里 <b>shelf id=203</b>(「为你推荐」)货架上的歌单卡
    ///    —— 登录后按口味,每页 6 张且逐页不同,匿名只有 3 张(三页重复);
    /// ② 不够时用歌单广场 <c>fcg_get_diss_by_tag</c>(sortId=5 按播放量)补位。
    /// 两条都空才抛,单条失败不影响另一条。</summary>
    public async Task<List<RecommendItem>> GetRecommendedPlaylistsAsync(int limit = 8, CancellationToken ct = default)
    {
        const int maxPages = 4;
        var items = new List<RecommendItem>(limit);
        var seen = new HashSet<long>();

        try
        {
            for (var page = 1; page <= maxPages && items.Count < limit; page++)
            {
                var before = items.Count;
                using var doc = await PostMusicuAsync(w =>
                    WriteModuleReq(w, "music.recommend.RecommendFeed", "get_recommend_feed", p =>
                    {
                        p.WriteNumber("direction", 0);
                        p.WriteNumber("page", page);
                        p.WriteStartArray("v_cache");
                        p.WriteEndArray();
                        p.WriteStartArray("v_uniq");
                        p.WriteEndArray();
                        p.WriteNumber("s_num", 0);
                    }), ct).ConfigureAwait(false);
                var resp = doc.RootElement.Deserialize(QQMusicJsonContext.Default.QQRecommendFeedResponse);
                if (resp?.Req0 is not { Code: 0 } req) break;

                // ⚠ 只认 id=203 的"为你推荐"货架:201 里是每日30首/听歌排行,202 是「最近常听」
                // —— 那里面是**用户自己**听过的歌单(实测把"测试""BGM"当推荐推了出来)。
                var cards = (req.Data?.VShelf ?? [])
                    .Where(shelf => shelf.Id == FeedPlaylistShelfId)
                    .SelectMany(shelf => shelf.VNiche ?? [])
                    .SelectMany(niche => niche.VCard ?? [])
                    .Where(card => card.Type == FeedPlaylistCardType && card.Id > 0 && card.Title is { Length: > 0 });

                foreach (var card in cards)
                {
                    if (items.Count >= limit) break;
                    if (!seen.Add(card.Id)) continue;
                    items.Add(new RecommendItem(card.Id, card.Title!, RecommendationReason(card), card.Cover ?? "",
                        card.Cnt, 0, MusicSource.QQ));
                }
                // 这一页没拿到新歌单:匿名(三页重复)或已经到底,提前收手
                if (items.Count == before) break;
            }
        }
        catch (Exception ex) when (ex is ApiException or JsonException)
        {
            // 推荐流不可用时照常走广场补位(匿名/风控都可能让这条失败)
        }

        if (items.Count < limit)
            await FillFromPlaylistSquareAsync(items, seen, limit, ct).ConfigureAwait(false);

        return items.Count > 0 ? items : throw new ApiException("获取 QQmusic 推荐歌单失败", -1);
    }

    /// <summary>推荐流歌单卡的副标题:优先用上游给的推荐理由(「达人精选 · 暗恋心事集」/
    /// 「4人收藏」这类社交背书,QQ 客户端也是这么显示的)。「0人收藏」等于劝人别看,退回通用文案。</summary>
    private static string RecommendationReason(QQFeedCardDto card)
    {
        var reason = FirstNonEmpty(card.Miscellany?.RcmdTemplate, card.Subtitle);
        return reason.Length > 0 && !reason.StartsWith("0人", StringComparison.Ordinal)
            ? reason
            : "QQ音乐歌单";
    }

    /// <summary>歌单广场按播放量补位。<b>必须带 outCharset=utf-8</b> —— 不带时整份响应是 GB2312,
    /// 中文全是乱码(项目没注册 CodePages 编码提供程序)。广场条目没有曲目数,副标题用创建者名。</summary>
    private async Task FillFromPlaylistSquareAsync(List<RecommendItem> items, HashSet<long> seen,
        int limit, CancellationToken ct)
    {
        var url = PlaylistSquareUrl + "?categoryId=10000000&sortId=5&sin=0&ein=" + Math.Max(limit * 2, 20)
                  + "&format=json&outCharset=utf-8&inCharset=utf-8";
        try
        {
            using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
            await EnsureSuccessAsync(resp, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var payload = JsonSerializer.Deserialize(body, QQMusicJsonContext.Default.QQPlaylistSquareResponse);
            foreach (var one in payload?.Data?.List ?? [])
            {
                if (items.Count >= limit) break;
                if (!long.TryParse(one.DissId, out var id) || id <= 0) continue;
                if (!seen.Add(id) || string.IsNullOrWhiteSpace(one.DissName)) continue;
                items.Add(new RecommendItem(id, one.DissName, FirstNonEmpty(one.Creator?.Name, "QQ音乐歌单"),
                    one.ImgUrl ?? "", one.ListenNum, 0, MusicSource.QQ));
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            // 广场只是补位:拉不到就保持推荐流那几张
        }
    }

    // ---------- 内部 ----------

    /// <summary>level → 文件名前缀链:目标档在前,不可播逐级降级,末档恒为 M500(128k MP3)。
    /// 元组里的 Level 是协议档位名(与 <see cref="SongQualityMetadata.QQ"/> 的取值同一套),
    /// 用来跟歌曲元数据比对"这一档的文件在不在";Prefix 才是 vkey 要的文件名前缀。
    /// RS01 是 QQ 的 Hi-Res 无损(24bit FLAC)。⚠ 已知坑:曲目没有 Hi-Res 文件时,RS01 仍返回
    /// 非空 purl 但流地址实际不可播(CDN 上无此文件),vkey 阶段分辨不出来 ⇒ 靠元数据筛档位。</summary>
    private static List<(string Level, string Prefix, string Ext, int Br)> Qualities(string level) =>
        level.ToLowerInvariant() switch
        {
            "hires" =>
            [
                ("hires", "RS01", ".flac", 999000), ("lossless", "F000", ".flac", 999000),
                ("higher", "M800", ".mp3", 320000), ("standard", "M500", ".mp3", 128000)
            ],
            "lossless" =>
            [
                ("lossless", "F000", ".flac", 999000),
                ("higher", "M800", ".mp3", 320000), ("standard", "M500", ".mp3", 128000)
            ],
            "nac" => [("nac", "TL01", ".nac", 0), ("standard", "M500", ".mp3", 128000)],
            "higher" => [("higher", "M800", ".mp3", 320000), ("standard", "M500", ".mp3", 128000)],
            _ => [("standard", "M500", ".mp3", 128000)],
        };

    private async Task<string> TryVkeyAsync(string mid, string prefix, string ext, CancellationToken ct)
    {
        using var doc = await PostMusicuAsync(w =>
        {
            WriteModuleReq(w, "vkey.GetVkeyServer", "CgiGetVkey", p =>
            {
                p.WriteStartArray("filename");
                p.WriteStringValue(prefix + mid + mid + ext);
                p.WriteEndArray();
                p.WriteString("guid", _guid);
                p.WriteStartArray("songmid");
                p.WriteStringValue(mid);
                p.WriteEndArray();
                p.WriteStartArray("songtype");
                p.WriteNumberValue(0);
                p.WriteEndArray();
                p.WriteString("uin", _uin);
                p.WriteNumber("loginflag", 1);
                p.WriteString("platform", "20");
                if (IsLoggedIn) p.WriteString("authst", _authst); // 登录态密钥(VIP/高码率解锁)
            });
        }, ct).ConfigureAwait(false);

        var resp = doc.RootElement.Deserialize(QQMusicJsonContext.Default.QQVkeyResponse);
        var data = resp?.Req0?.Data;
        var info = data?.MidUrlInfo?.FirstOrDefault(i => i.SongMid == mid) ?? data?.MidUrlInfo?.FirstOrDefault();
        var purl = info?.Purl;
        if (string.IsNullOrEmpty(purl))
        {
            LogVkeyMiss(mid, prefix, info);
            return "";
        }

        if (data?.Sip is null || data.Sip.Count == 0)
        {
            _logger.LogWarning("QQ vkey response has no CDN domain. SongMid={SongMid} Tier={Tier} Purl={Purl}",
                mid, prefix, purl);
            return "";
        }

        var domain = data.Sip.FirstOrDefault(s => s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                     ?? data.Sip.FirstOrDefault(s => !string.IsNullOrEmpty(s) && !s.StartsWith("http://ws"))
                     ?? "";
        if (domain.Length == 0)
        {
            _logger.LogWarning("QQ vkey response has no usable CDN domain. SongMid={SongMid} Tier={Tier} Sip={Sip}",
                mid, prefix, string.Join(",", data.Sip));
            return "";
        }
        return domain.TrimEnd('/') + "/" + purl.TrimStart('/');
    }

    /// <summary>purl 为空时记下"这一档为什么拿不到地址"。<c>result</c> 是唯一能区分原因的信号,
    /// 而它只讲权益不讲存在性:104003 = 无权限(未登录 / 账号非会员 / 该档无版权)、
    /// 104004 = VKey 获取失败(档位或参数不被接受)、104013 = 播放设备受限。
    /// 前者是正常的逐档降级,后者说明请求本身被拒 —— 后者必须当异常看,所以分级别记:
    /// 线上日志级别是 Information(Debug 会被丢弃),因此正常降级记 INF、其余记 WRN。</summary>
    private void LogVkeyMiss(string mid, string prefix, QQMidUrlInfo? info)
    {
        var result = info?.Result ?? 0;
        var reason = result switch
        {
            0 => "purl-empty-with-success-code",
            104003 => !IsLoggedIn ? "not-logged-in" : !IsVip ? "account-not-vip" : "no-copyright-for-tier",
            104004 => "vkey-request-rejected",
            104013 => "device-restricted",
            _ => "unknown-result",
        };

        if (result == 104003)
        {
            _logger.LogInformation(
                "QQ vkey unavailable. SongMid={SongMid} Tier={Tier} Result={Result} Reason={Reason} LoggedIn={LoggedIn} Vip={Vip}",
                mid, prefix, result, reason, IsLoggedIn, IsVip);
        }
        else
        {
            _logger.LogWarning(
                "QQ vkey unavailable. SongMid={SongMid} Tier={Tier} Result={Result} Reason={Reason} LoggedIn={LoggedIn} Vip={Vip} ErrType={ErrType} Tips={Tips}",
                mid, prefix, result, reason, IsLoggedIn, IsVip, info?.ErrType, info?.Tips);
        }
    }

    private static bool IsLyricRequestFailure(Exception ex, CancellationToken ct) =>
        !ct.IsCancellationRequested && ex is ApiException or HttpRequestException or OperationCanceledException or JsonException;

    private async Task<LyricResult?> TryLyricByMusicuAsync(Song song, string mid, bool wordTiming, CancellationToken ct)
    {
        try
        {
            using var doc = await PostMusicuAsync(w =>
            {
                WriteModuleReq(w, "music.musichallSong.PlayLyricInfo", "GetPlayLyricInfo", p =>
                {
                    // 当前接口只有在附带歌曲元数据并显式 trans=1 时才返回翻译。
                    p.WriteString("albumName", EncodeBase64(song.Album));
                    p.WriteNumber("crypt", 0);
                    p.WriteNumber("ct", 19);
                    p.WriteNumber("cv", 2111);
                    p.WriteNumber("interval", Math.Max(0, song.DurationMs / 1000));
                    p.WriteNumber("lrc_t", 0);
                    p.WriteNumber("qrc", wordTiming ? 1 : 0);
                    p.WriteNumber("qrc_t", 0);
                    p.WriteNumber("roma", 0);
                    p.WriteNumber("roma_t", 0);
                    p.WriteString("singerName", EncodeBase64(song.Artist));
                    p.WriteString("songMID", mid);
                    p.WriteNumber("songID", song.Id);
                    p.WriteString("songName", EncodeBase64(song.Name));
                    p.WriteNumber("trans", 1);
                    p.WriteNumber("trans_t", 0);
                    p.WriteNumber("type", 0);
                });
            }, ct).ConfigureAwait(false);
            var resp = doc.RootElement.Deserialize(QQMusicJsonContext.Default.QQMusicuLyricResponse);
            if (resp is not { Code: 0, Req0: { Code: 0, Data: { } data } }) return null;
            var original = QqLyricDecoder.Decode(data.Lyric);
            var translation = QqLyricDecoder.Decode(data.Trans);
            if (original.Length > 0 && LrcParser.Parse(original).IsEmpty) original = "";
            if (original.Length == 0 && translation.Length == 0) return null;
            return new LyricResult { Original = original, Translation = translation };
        }
        catch (Exception ex) when (IsLyricRequestFailure(ex, ct))
        {
            return null; // 回落失败不抛,LrcParser 对空文本显示空态
        }
    }

    /// <summary>补全 songmid:Song.Mid 优先,其次 id→mid 缓存,最后详情接口反查。</summary>
    private async Task<string> EnsureMidAsync(Song song, CancellationToken ct)
    {
        if (song.Mid.Length > 0) return song.Mid;
        if (TryGetCachedMid(song.Id, out var cached) && cached.Length > 0) return cached;
        try
        {
            var detail = await GetSongDetailAsync(song.Id, ct).ConfigureAwait(false);
            return detail?.Mid ?? "";
        }
        catch (ApiException)
        {
            return "";
        }
    }

    // ---------- 请求构造 ----------

    /// <summary>fcg 明文 GET:公共参数(g_tk 按 p_skey 计算)+ 业务参数;登录态带 Cookie。
    /// baseUrl/referer 可覆盖(用户主页在 c6.y.qq.com 且 Referer 必须是 profile 页)。</summary>
    private async Task<JsonDocument> GetCAsync(string path, Dictionary<string, string?> query, CancellationToken ct,
        string? baseUrl = null, string? referer = null)
    {
        var url = (baseUrl ?? CBase) + path + "?" + BuildQuery(query);
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (IsLoggedIn) req.Headers.TryAddWithoutValidation("Cookie", _cookieHeader);
        if (referer is not null) req.Headers.TryAddWithoutValidation("Referer", referer);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(resp, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return ParseJson(body);
    }

    /// <summary>musicu.fcg JSON POST(单模块):{ 手写请求体(NativeAOT 安全),"loginUin","comm" };登录态带 Cookie。</summary>
    private Task<JsonDocument> PostMusicuAsync(Action<Utf8JsonWriter> writeReqs, CancellationToken ct,
        bool desktopMetadata = false)
        => PostMusicuMultiAsync(new List<Action<Utf8JsonWriter>> { writeReqs }, ct, desktopMetadata);

    /// <summary>musicu.fcg JSON POST(多模块复合):reqs[i] 各自写入一个 "req_{i}" 子对象;
    /// 服务端在同一响应里按相同键回包。</summary>
    private async Task<JsonDocument> PostMusicuMultiAsync(IReadOnlyList<Action<Utf8JsonWriter>> reqs, CancellationToken ct,
        bool desktopMetadata = false)
    {
        if (IsLoggedIn)
            await EnsureCredentialValidAsync(ct).ConfigureAwait(false);

        var doc = await SendMusicuMultiAsync(reqs, ct, desktopMetadata).ConfigureAwait(false);
        if (!IsLoggedIn || !IsCredentialExpiredResponse(doc.RootElement)) return doc;

        // 长会话中 key 失效：丢弃这次响应，服务端复检后至多刷新一次并只重发一次业务请求。
        doc.Dispose();
        _logger.LogWarning("QQ business request reported rejected credentials; revalidating");
        _credentialValidated = false;
        await EnsureCredentialValidAsync(ct).ConfigureAwait(false);
        return await SendMusicuMultiAsync(reqs, ct, desktopMetadata).ConfigureAwait(false);
    }

    private async Task<JsonDocument> SendMusicuMultiAsync(
        IReadOnlyList<Action<Utf8JsonWriter>> reqs, CancellationToken ct, bool desktopMetadata = false)
    {
        string json;
        using (var ms = new MemoryStream())
        {
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                for (var i = 0; i < reqs.Count; i++)
                    reqs[i](w);
                w.WriteString("loginUin", _uin);
                w.WriteStartObject("comm");
                w.WriteString("uin", _uin);
                w.WriteString("format", "json");
                // get_song_detail_yqq 在 ct=24 下会把 Hi-Res 三个字段清零；
                // 与桌面搜索相同的 ct=19/cv=1859 才返回完整曲库音质。
                w.WriteNumber("ct", desktopMetadata ? 19 : 24);
                w.WriteNumber("cv", desktopMetadata ? 1859 : 4747474);
                w.WriteNumber("g_tk", ComputeGtk());
                w.WriteNumber("g_tk_new_20200303", ComputeGtk());
                if (IsLoggedIn)
                {
                    w.WriteString("qq", _uin);
                    w.WriteString("authst", _authst);
                    var loginType = ParseCookieLong("tmeLoginType");
                    if (loginType > 0) w.WriteNumber("tmeLoginType", loginType);
                }
                w.WriteEndObject();
                w.WriteEndObject();
            }
            json = Encoding.UTF8.GetString(ms.ToArray());
        }

        // 登录态双通道鉴权:Cookie 头之外同时在 URL 附 uin/qm_keyst/g_tk —— asset 类模块(用户歌单/
        // 资料等)服务端可能从查询串取凭据(参考 multiPlatformMusicApi 的 query 认证方式),缺了会回 8xxxx。
        var url = MusicuUrl;
        if (IsLoggedIn)
            url += "?uin=" + Uri.EscapeDataString(_uin)
                   + "&qm_keyst=" + Uri.EscapeDataString(_authst)
                   + "&g_tk=" + ComputeGtk();

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        if (IsLoggedIn) req.Headers.TryAddWithoutValidation("Cookie", _cookieHeader);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(resp, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return ParseJson(body);
    }

    /// <summary>凭证验证/刷新专用请求。与网页登录 Cookie 一致使用 Web comm；不经过自动验证包装，
    /// 避免 EnsureCredentialValidAsync 递归。QQ 登录类型通过 tmeLoginType 显式传递。</summary>
    private async Task<JsonDocument> PostCredentialRequestAsync(
        string module,
        string method,
        Action<Utf8JsonWriter> writeParam,
        int loginType,
        CancellationToken ct)
    {
        string json;
        using (var ms = new MemoryStream())
        {
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                WriteModuleReq(w, module, method, writeParam);
                w.WriteStartObject("comm");
                w.WriteNumber("ct", 24);
                w.WriteNumber("cv", 4747474);
                w.WriteString("platform", "yqq.json");
                w.WriteString("chid", "0");
                w.WriteString("uin", _uin);
                w.WriteString("qq", _uin);
                w.WriteString("authst", _authst);
                w.WriteNumber("g_tk", ComputeGtk());
                w.WriteNumber("g_tk_new_20200303", ComputeGtk());
                w.WriteString("format", "json");
                w.WriteString("inCharset", "utf-8");
                w.WriteString("outCharset", "utf-8");
                w.WriteNumber("notice", 0);
                w.WriteNumber("needNewCode", 1);
                if (loginType > 0) w.WriteNumber("tmeLoginType", loginType);
                w.WriteEndObject();
                w.WriteEndObject();
            }
            json = Encoding.UTF8.GetString(ms.ToArray());
        }

        var url = MusicuUrl + "?uin=" + Uri.EscapeDataString(_uin)
                  + "&qm_keyst=" + Uri.EscapeDataString(_authst)
                  + "&g_tk=" + ComputeGtk();
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        req.Headers.TryAddWithoutValidation("Cookie", _cookieHeader);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(resp, ct).ConfigureAwait(false);
        return ParseJson(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
    }

    /// <summary>写一个默认键(req_0)的模块子请求:"req_0":{ module, method, param:{...} }。</summary>
    private static void WriteModuleReq(Utf8JsonWriter w, string module, string method, Action<Utf8JsonWriter> writeParam)
        => WriteModuleReq(w, "req_0", module, method, writeParam);

    /// <summary>写一个自定义键的模块子请求(多模块复合 POST 用)。</summary>
    private static void WriteModuleReq(Utf8JsonWriter w, string key, string module, string method, Action<Utf8JsonWriter> writeParam)
    {
        w.WriteStartObject(key);
        w.WriteString("module", module);
        w.WriteString("method", method);
        w.WriteStartObject("param");
        writeParam(w);
        w.WriteEndObject();
        w.WriteEndObject();
    }

    private string BuildQuery(Dictionary<string, string?> extras)
    {
        var all = new Dictionary<string, string?>
        {
            ["g_tk"] = ComputeGtk().ToString(),
            ["loginUin"] = _uin,
            ["hostUin"] = "0",
            ["inCharset"] = "utf8",
            ["outCharset"] = "utf-8",
            ["notice"] = "0",
            ["platform"] = "yqq.json",
            ["needNewCode"] = "0",
            ["format"] = "json",
        };
        foreach (var kv in extras) all[kv.Key] = kv.Value;
        return string.Join("&", all
            .Where(kv => !string.IsNullOrEmpty(kv.Value))
            .Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value!)}"));
    }

    private static JsonDocument ParseJson(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            throw new ApiException("QQ 音乐响应为空", -3);
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw new ApiException("QQ 音乐响应不是有效 JSON", -2);
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        if (resp.IsSuccessStatusCode) return;
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        throw new ApiException($"请求失败 HTTP {(int)resp.StatusCode}: {body}", (int)resp.StatusCode);
    }

    private static bool HasNegativeBizCode(params int[] codes) => codes.Any(c => c < 0);

    /// <summary>g_tk(bkn):按登录模型取哈希输入 —— 旧模型(p_skey 在 cookie 里)用 p_skey;
    /// 新模型(无 p_skey,凭据是 qm_keyst/musickey,本机现网形态)用 qm_keyst,
    /// 与现网客户端(L-1124/QQMusicApi)一致。两者皆无(匿名)退回参考实现的固定值。
    /// 写类 asset 接口(红心 ag-1 通道)会严格校验 g_tk,给错回 500026。</summary>
    private int ComputeGtk()
    {
        var input = ExtractCookieValue(_cookieHeader, "p_skey");
        if (string.IsNullOrEmpty(input))
        {
            input = ExtractCookieValue(_cookieHeader, "qm_keyst")
                    ?? ExtractCookieValue(_cookieHeader, "qqmusic_key")
                    ?? _authst;
        }
        if (string.IsNullOrEmpty(input)) return 1124214810;
        unchecked
        {
            var hash = 5381;
            foreach (var ch in input) hash += (hash << 5) + ch;
            return hash & 0x7fffffff;
        }
    }

    /// <summary>歌词字段为 base64;解码失败原样返回(个别端点直接回明文)。</summary>
    private static string DecodeBase64(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(value));
        }
        catch (FormatException)
        {
            return value;
        }
    }

    private static string EncodeBase64(string value)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

    /// <summary>统一映射到领域 Song。兼容两种形态:搜索(songname/songmid + 平铺 albumid/albummid/albumname)
    /// 与 track_info(name/mid + 嵌套 album:{id,mid,name})。歌手/专辑 id 不填充:与网易云 id 空间
    /// 不互通,填了会导致歌手/专辑页误跳网易云条目。</summary>
    private Song MapTrack(QQTrackDto t, bool hasFullQualityMetadata = false)
    {
        var id = t.SongId != 0 ? t.SongId : t.Id;
        var mid = FirstNonEmpty(t.SongMid, t.Mid);
        var name = FirstNonEmpty(t.SongName, t.Name, t.Title);
        // 专辑:平铺字段(搜索)优先,嵌套对象(详情)兜底
        var albumId = t.AlbumIdFlat != 0 ? t.AlbumIdFlat : t.Album?.AlbumId ?? t.Album?.Id ?? 0;
        var albumMid = FirstNonEmpty(t.AlbumMidFlat, t.Album?.AlbumMid, t.Album?.Mid);
        var albumName = FirstNonEmpty(t.AlbumNameFlat, t.Album?.AlbumName, t.Album?.Name);

        if (id != 0 && mid.Length > 0) RememberMid(id, mid);

        return new Song
        {
            AvailableQualityLevels = SongQualityMetadata.QQ(t.File, hasFullQualityMetadata),
            Id = id,
            Mid = mid,
            Name = name,
            Artist = t.Singer is { Count: > 0 } ? string.Join("/", t.Singer.Select(s => s.Name ?? "")) : "",
            Album = albumName,
            Subtitle = t.Subtitle ?? "",
            PublishDate = t.TimePublic ?? "",
            OriginalVersion = t.OriginalVersion,
            CoverUrl = albumMid.Length > 0 ? string.Format(CoverTemplate, albumMid) : "",
            DurationMs = t.Interval > 0 ? t.Interval * 1000 : 0,
            Fee = t.Pay is { EffectivePayPlay: 0 } ? 0 : 1,
            ArtistNames = t.Singer?.Select(s => s.Name ?? "").Where(n => n.Length > 0).ToList() ?? new List<string>(),
            ArtistMids = t.Singer?.Select(s => s.Mid ?? "").Where(m => m.Length > 0).ToList() ?? new List<string>(),
            AlbumId = albumId,
            AlbumMid = albumMid,
            Source = MusicSource.QQ,
        };
    }

    private static string FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(v => !string.IsNullOrEmpty(v)) ?? "";

    private bool TryGetCachedMid(long id, out string mid)
    {
        lock (_midCacheGate)
        {
            if (!_midById.TryGetValue(id, out var entry))
            {
                mid = "";
                return false;
            }

            _midLru.Remove(entry.Node);
            _midLru.AddLast(entry.Node);
            mid = entry.Mid;
            return true;
        }
    }

    private void RememberMid(long id, string mid)
    {
        lock (_midCacheGate)
        {
            if (_midById.TryGetValue(id, out var existing))
            {
                _midLru.Remove(existing.Node);
                _midLru.AddLast(existing.Node);
                _midById[id] = (mid, existing.Node);
                return;
            }

            if (_midById.Count == MaxMidCacheEntries && _midLru.First is { } oldest)
            {
                _midById.Remove(oldest.Value);
                _midLru.RemoveFirst();
            }

            var node = _midLru.AddLast(id);
            _midById.Add(id, (mid, node));
        }
    }

    /// <summary>从多个模块业务码中挑一个代表性异常码:优先负数(协议错),其次任意非零,全零则 -1。</summary>
    private static int PickErrorCode(params int?[] codes)
        => codes.FirstOrDefault(c => c < 0) ?? codes.FirstOrDefault(c => c != 0) ?? -1;

    /// <summary>歌单名缺省占位:老通道偶发不下发名字,避免 UI 出现空白行。</summary>
    private static string OrUnnamed(string name) => name.Length > 0 ? name : "(未命名歌单)";
}
