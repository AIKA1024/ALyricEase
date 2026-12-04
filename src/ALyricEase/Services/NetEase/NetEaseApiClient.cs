using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using ALyricEase.Models;
using ALyricEase.Models.Dtos;
using ALyricEase.Services.Auth;
using ALyricEase.Services.Crypto;
using ALyricEase.Services.Network;

namespace ALyricEase.Services.NetEase;

/// <summary>网易云 API 客户端:weapi/eapi 加密请求、匿名 cookie 管理、CN IP 风控头、各端点方法。
/// 所有端点集中在类内,接口字段变动只改这一处。实现 IMusicApi 抽象(搜索/播放地址/歌词/详情),
/// 由 MusicApiProvider 注册路由;账号类功能(歌单/红心/FM/云盘)为网易云特有,留在具体类上。</summary>
public sealed partial class NetEaseApiClient : IMusicApi, IUserMusicApi
{
    private const string BaseUrl = "https://music.163.com";

    /// <summary>eapi 专用网关(参考 Cirrus 的 Audio/Search/Batch 接口)。
    /// 实测 music.163.com 的 eapi 在同网络下被风控拦成空响应,interface 域名不拦。</summary>
    private const string InterfaceBaseUrl = "https://interface.music.163.com";

    /// <summary>eapi 请求声称的客户端身份:Android 客户端才有无损/臻音档的播放权益,
    /// 缺省(web 形状)会被服务端封顶 exhigh/320k。与 Cookie 里的 os/appver/versioncode 配套。</summary>
    private const string EapiAppVer = "8.10.05";
    private const string EapiVersionCode = "140";

    /// <summary>网易云批量详情接口的限速响应码(405"操作频繁",账号级);调用方可据此退避重试。</summary>
    public const int ThrottledCode = 405;

    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/125.0.0.0 Safari/537.36";

    /// <summary>匿名注册/扫码这类"设备级"请求用客户端 UA(NCM 的 chooseUserAgent('api','android') 同形),
    /// 与 deviceId/os/appver 保持同一套身份;桌面 Chrome UA 是网页身份,混用会多一层风控特征。</summary>
    private const string AnonymousUserAgent =
        "NeteaseMusic/9.1.65.240927161425(9001065);Dalvik/2.1.0 (Linux; U; Android 16; iPhone 16)";

    private readonly HttpClient _http;
    private readonly CookieContainer _cookieContainer;
    private readonly CryptoService _crypto;
    private readonly CnIpPool _ipPool;
    private readonly CookieStore _cookie;

    /// <summary>加密 POST 被风控拦截(HTTP 200 空 body)时的内部错误码,触发明文接口回落。</summary>
    private const int BlockedCode = -3;

    /// <summary>已确认 weapi/eapi 被风控拦截后置 true,后续请求直接走明文接口,省掉重复空请求。</summary>
    private bool _wafBlocked;

    /// <summary>CSRF 令牌(__csrf cookie)。写接口(创建/删除歌单)的服务端强校验项:
    /// 缺它时明文写恒返回 403 illegal request(实测与 UA/Referer/Origin/csrf_token 参数都无关),
    /// 补上后同一请求直接 200。由带 MUSIC_U 的站内请求通过 Set-Cookie 下发,与登录态绑定。</summary>
    private string? _csrf;

    // 红心/喜欢状态:"我喜欢的音乐"歌单 id + 已喜欢曲目集合(懒加载缓存)。
    private long _likedPlaylistId;
    private HashSet<long>? _likedIds;
    private bool _likedLoading;
    private Task? _likedLoadTask;

    /// <summary>登录身份代次:SetMusicUCookie/ClearCookie 时自增。
    /// 用于作废"跨账号切换期间仍在途"的懒加载结果 —— 否则旧账号的响应会在新账号下写回
    /// _likedIds/_likedPlaylistId,表现为换号后红心状态串味。</summary>
    private int _accountGeneration;

    /// <summary>当前登录用户 uid(GetUserProfileAsync 填充,红心接口 userid 参数用)。</summary>
    private long _currentUserId;

    /// <summary>会员状态是否已从资料接口加载(未登录/未加载时 false)。</summary>
    private bool _vipLoaded;

    /// <summary>当前登录用户是否开通会员(vipType≠0;播放 VIP 歌曲失败消息用)。</summary>
    public bool IsVip { get; private set; }

    /// <summary>会员状态是否已确认(资料接口返回过 vipType;未登录亦视为已确认)。</summary>
    public bool IsVipLoaded => _vipLoaded || !IsLoggedIn;

    public NetEaseApiClient(CryptoService crypto, CnIpPool ipPool, CookieStore cookie)
        : this(crypto, ipPool, cookie, null) { }

    internal NetEaseApiClient(CryptoService crypto, CnIpPool ipPool, CookieStore cookie,
        HttpMessageHandler? handler)
    {
        _crypto = crypto;
        _ipPool = ipPool;
        _cookie = cookie;

        _cookieContainer = new CookieContainer();
        _http = new HttpClient(handler ?? new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            CookieContainer = _cookieContainer,
            UseCookies = true,
            Proxy = NetworkProxy.Instance, // 恒定实例,内部每次请求读当前设置(改代理无需重建 client)
        });
        _http.Timeout = TimeSpan.FromSeconds(20);

        RestoreCookies();

        // eapi 的客户端身份 cookie(os=android 档位权益的判定依据之一),对所有请求无副作用。
        // __remember_me 是官方客户端恒带的 cookie。
        foreach (var (name, value) in new[]
                 {
                     ("os", "android"),
                     ("appver", EapiAppVer),
                     ("versioncode", EapiVersionCode),
                     ("__remember_me", "true"),
                     ("channel", "netease"),
                     ("osver", "16"),
                 })
        {
            if (_cookieContainer.GetCookies(new Uri(BaseUrl))[name] is null)
                _cookieContainer.Add(new Uri(BaseUrl), new Cookie(name, value) { Path = "/" });
        }

        // deviceId 同时以 cookie 形式出现(NCM 的 processedCookie 就带):风控验证页按它归属设备,
        // 只写在 payload header 里时网页侧看不到,滑完滑块主客户端仍可能是 -462。
        _cookieContainer.Add(new Uri(BaseUrl), new Cookie("deviceId", _deviceId)
        {
            Path = "/",
            Domain = ".music.163.com",
        });
    }

    /// <summary>eapi 内嵌 header:放进 payload 的 "header" 键,与服务端识别客户端档位权益相关。
    /// 52 位大写十六进制与 NCM 的 generateDeviceId 同形。匿名注册会换新值(见
    /// <see cref="RegisterAnonymousOnceAsync"/>)—— 服务端会把 400 粘在某个 deviceId 上,
    /// 重试必须换身份,否则三次全 400。</summary>
    private string _deviceId = GenerateDeviceId();

    private static string GenerateDeviceId()
    {
        const string hex = "0123456789ABCDEF";
        var chars = new char[52];
        for (var i = 0; i < chars.Length; i++)
            chars[i] = hex[Random.Shared.Next(hex.Length)];
        return new string(chars);
    }

    public bool IsLoggedIn => _cookie.MusicU is { Length: > 0 };

    // ---------- IMusicApi 抽象实现 ----------

    public MusicSource Source => MusicSource.NetEase;

    public string DisplayName => "网易云";

    /// <summary>接口入口(按 Song 路由)；目标档不可用时逐档降级。</summary>
    public async Task<PlayUrlItem?> GetPlayUrlAsync(Song song, string level = "higher", CancellationToken ct = default)
        => await GetPlayUrlCoreAsync(song.Id, level, ct).ConfigureAwait(false);

    public Task<LyricResult?> GetLyricAsync(Song song, CancellationToken ct = default)
        => GetLyricAsync(song.Id, ct);

    // ---------- IUserMusicApi 账号能力(委托给既有实现) ----------

    /// <summary>接口入口:先取资料拿到 uid,再拉歌单列表。</summary>
    async Task<List<Playlist>> IUserMusicApi.GetUserPlaylistsAsync(CancellationToken ct)
    {
        var profile = await GetUserProfileAsync(ct).ConfigureAwait(false);
        return await GetUserPlaylistsAsync(profile.UserId, 50, ct).ConfigureAwait(false);
    }

    /// <summary>接口入口:全量曲目(count 上限)。</summary>
    Task<List<Song>> IUserMusicApi.GetPlaylistTracksAsync(long id, CancellationToken ct)
        => GetPlaylistTracksAsync(id, int.MaxValue, ct);

    /// <summary>设置登录用户的 MUSIC_U 并持久化。</summary>
    public void SetMusicUCookie(string musicU)
    {
        musicU = musicU.Trim();
        if (musicU.Length == 0) throw new ApiException("MUSIC_U 为空", -1);

        // 容忍用户贴整段 cookie,只取 MUSIC_U= 之后到 ; 的部分
        var idx = musicU.IndexOf("MUSIC_U=", StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            musicU = musicU[(idx + "MUSIC_U=".Length)..];
            var semi = musicU.IndexOf(';');
            if (semi >= 0) musicU = musicU[..semi];
        }
        else if (LooksLikeCookieHeader(musicU))
        {
            // 不能把“没有 MUSIC_U 的整段 Cookie”当成 MUSIC_U 本身保存。
            // 最常见情况是在网易云页签误贴 QQ 音乐 Cookie；旧行为会导致下次启动
            // CookieContainer 在解析分号时抛 CookieException，整应用无法启动。
            throw new ApiException("粘贴的整段 Cookie 中没有 MUSIC_U，请确认当前选择的是网易云登录页签", -1);
        }

        if (!IsValidStoredCookieValue(musicU))
            throw new ApiException("MUSIC_U 格式无效，请只粘贴 MUSIC_U 的值或包含 MUSIC_U 的网易云 Cookie", -1);

        _cookie.MusicU = musicU;
        _cookie.Csrf = null; // 换号后旧令牌作废,下次写操作重新暖场获取
        _csrf = null;
        _cookie.Save();
        AddCookie("MUSIC_U", musicU);
        // 换号:红心/喜欢相关状态全部作废。
        // ⚠️ 这里必须与 ClearCookie 一样清 _currentUserId/_likedPlaylistId/_likedIds ——
        // 只重置 VIP 状态是不够的:GetUserPlaylistsAsync 会把 _likedPlaylistId 刷成新账号的,
        // 而 EnsureLikedIdsAsync 见到 _likedIds 非 null 直接返回,于是"新账号的歌单 id +
        // 旧账号的红心集合"组合会让 IsLiked 给出错误结果(也会用错 userid 发点赞请求)。
        ResetLikeState();
        _vipLoaded = false;
        IsVip = false; // 换号后会员状态作废,待资料接口重载
    }

    /// <summary>清空红心/喜欢相关的登录态缓存(换号与登出共用)。
    /// 同时自增身份代次,让在途的懒加载结果落地时被丢弃。</summary>
    private void ResetLikeState()
    {
        _accountGeneration++;
        _currentUserId = 0;
        _likedPlaylistId = 0;
        _likedIds = null;
        _likedLoading = false;
        _likedLoadTask = null;
    }

    /// <summary>仅退出网易云账号，不影响匿名凭证或其他音源。</summary>
    public void ClearCookie()
    {
        _cookie.MusicU = null;
        _cookie.Csrf = null;
        _cookie.Save();
        _csrf = null;
        ResetLikeState();
        _vipLoaded = false;
        IsVip = false;
        foreach (var name in new[] { "MUSIC_U", "__csrf" })
        {
            try
            {
                _cookieContainer.Add(new Uri(BaseUrl), new Cookie(name, "deleted")
                {
                    Path = "/",
                    Expires = DateTime.UtcNow.AddDays(-1),
                    Expired = true,
                });
            }
            catch (CookieException)
            {
                // 持久化登录态已经清除；容器删除失败不阻断退出。
            }
        }
    }

    /// <summary>确保拿到 __csrf(写操作前置条件):内存缓存 → 持久化 → 带登录态暖场获取。
    /// ⚠️ 只有页面类 URL 会下发 __csrf —— 实测 /api/... 接口(含账号接口)只回 NMTID,不发 __csrf,
    /// 这是早期实现拿不到令牌的原因。用 HEAD /my/ 最省:零响应体即可拿到 Set-Cookie
    /// (同 URL 的 GET 会拉回 ~170KB 首页 HTML)。取到后写入 CookieContainer,后续请求自动携带。</summary>
    private async Task<string> EnsureCsrfAsync(CancellationToken ct)
    {
        if (_csrf is { Length: > 0 }) return _csrf;
        if (_cookie.Csrf is { Length: > 0 }) return _csrf = AddCsrfCookie(_cookie.Csrf);

        using var req = new HttpRequestMessage(HttpMethod.Head, $"{BaseUrl}/my/");
        ApplyCommonHeaders(req, includeRealIp: false);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        CaptureCsrf();
        if (_csrf is { Length: > 0 }) return _csrf;
        throw new ApiException("未能获取 CSRF 令牌(登录态可能已失效,请重新填写 MUSIC_U)", -1);
    }

    /// <summary>把 __csrf 写进 CookieContainer 并持久化(同一登录态取值稳定,无需每次重新获取)。</summary>
    private string AddCsrfCookie(string csrf)
    {
        AddCookie("__csrf", csrf);
        _cookie.Csrf = csrf;
        _cookie.Save();
        return csrf;
    }

    /// <summary>若响应里已下发 __csrf 则顺手缓存(账号接口/首页等站内请求都会带)。无则忽略。</summary>
    private void CaptureCsrf()
    {
        if (_csrf is { Length: > 0 }) return;
        var csrf = _cookieContainer.GetCookies(new Uri(BaseUrl))["__csrf"]?.Value;
        if (!string.IsNullOrEmpty(csrf)) _csrf = AddCsrfCookie(csrf);
    }

    /// <summary>匿名注册的尝试次数。/api/register/anonimous 有相当概率回 {"code":400},
    /// 且失败会粘在当前 deviceId 上 —— 每次重试都要换身份,见 RegisterAnonymousOnceAsync。</summary>
    private const int AnonymousRegisterAttempts = 3;

    /// <summary>匿名注册全部失败后的冷却截止时间:搜索/取址都会顺带调它,
    /// 不冷却的话每次都白等三轮(≈0.75s)。</summary>
    private DateTime _anonymousRetryAfterUtc = DateTime.MinValue;

    /// <summary>确保有未过期的匿名 cookie;无则调明文 /api/register/anonimous 注册。</summary>
    public async Task EnsureAnonymousAsync(CancellationToken ct = default)
    {
        if (_cookie.AnonymousMusicA is { Length: > 0 } && _cookie.AnonymousExpiresUtc > DateTime.UtcNow)
            return;
        // 已登录(MUSIC_U)时服务端认账号身份,不需要匿名会话(NCM 也只给未登录请求补 MUSIC_A)。
        if (IsLoggedIn) return;
        if (DateTime.UtcNow < _anonymousRetryAfterUtc)
            throw new ApiException("匿名注册冷却中,暂不重试", -2);

        string? lastFailure = null;
        for (var attempt = 1; attempt <= AnonymousRegisterAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                lastFailure = await RegisterAnonymousOnceAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested
                && ex is HttpRequestException or TaskCanceledException)
            {
                lastFailure = $"网络异常: {ex.Message}";
            }
            if (lastFailure is null) return;
            if (attempt < AnonymousRegisterAttempts)
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), ct).ConfigureAwait(false);
        }
        _anonymousRetryAfterUtc = DateTime.UtcNow.AddMinutes(3);
        throw new ApiException(
            $"匿名注册未返回 MUSIC_A cookie, body={Truncate(lastFailure ?? "", 200)}", -2);
    }

    /// <summary>风控验证页(WebView)要复用的设备身份。验证结果按 deviceId/MUSIC_A 归属,
    /// WebView 里必须带同一份 cookie,否则滑完滑块主客户端仍然是 -462。</summary>
    public IReadOnlyDictionary<string, string> GetCaptchaCookies()
    {
        var cookies = new Dictionary<string, string>
        {
            ["deviceId"] = _deviceId,
            ["os"] = "android",
            ["appver"] = "9.1.65",
            ["osver"] = "16",
            ["channel"] = "netease",
        };
        if (_cookie.AnonymousMusicA is { Length: > 0 } musicA) cookies["MUSIC_A"] = musicA;
        return cookies;
    }

    /// <summary>尽力拿匿名令牌:MUSIC_A 只是扫码/取址的辅助会话,拿不到也要让主流程继续。</summary>
    public async Task<bool> TryEnsureAnonymousAsync(CancellationToken ct = default)
    {
        try
        {
            await EnsureAnonymousAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested
            && ex is ApiException or HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    /// <summary>发一次匿名注册。成功(已写入 MUSIC_A)返回 null,失败返回用于诊断的响应内容。</summary>
    private async Task<string?> RegisterAnonymousOnceAsync(CancellationToken ct)
    {
        // 明文 /api/register/anonimous(NCM 的 register_anonimous 同款 username):
        // weapi 版本在本机网络会被 WAF 拦成空响应,明文端点稳定返回 MUSIC_A。
        // 用全新 Cookie 容器:请求里不能混入主客户端的 os/appver/已登录 cookie,
        // 否则服务端会以 username 与已有设备身份不一致回 400。
        // NCM 每次注册都新生成 deviceId;这里的 400 会粘在同一个 deviceId 上(实测连试三次
        // 同一个全 400),所以每次尝试都换身份,成功那次的值留给后续 eapi header 用。
        _deviceId = GenerateDeviceId();
        // cookie 版的 deviceId 也要跟着换,否则请求头与 cookie 指向两台"设备"。
        _cookieContainer.Add(new Uri(BaseUrl), new Cookie("deviceId", _deviceId)
        {
            Path = "/",
            Domain = ".music.163.com",
        });
        var username = EncodeAnonymousUsername(_deviceId);
        var anonCookies = new CookieContainer();
        var origin = new Uri(BaseUrl);
        // NCM 会把 deviceId/os/appver 一起写进 Cookie;服务端按 deviceId 认这份设备身份。
        foreach (var (name, value) in new[]
                 {
                     ("deviceId", _deviceId), ("os", "android"), ("appver", "9.1.65"),
                     ("osver", "16"), ("channel", "netease"), ("__remember_me", "true"),
                 })
        {
            anonCookies.Add(origin, new Cookie(name, value) { Path = "/", Domain = ".music.163.com" });
        }

        using var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            CookieContainer = anonCookies,
            UseCookies = true,
            Proxy = NetworkProxy.Instance,
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        using var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/api/register/anonimous")
        {
            Content = new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("username", username),
            ]),
        };
        req.Headers.TryAddWithoutValidation("User-Agent", AnonymousUserAgent);
        req.Headers.Referrer = origin;
        using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
        var bodyText = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return $"HTTP {(int)resp.StatusCode}: {Truncate(bodyText, 160)}";
        if (string.IsNullOrWhiteSpace(bodyText))
            return "empty(加密通道被风控拦截)";

        var musicA = anonCookies.GetCookies(origin)["MUSIC_A"]?.Value;
        if (string.IsNullOrEmpty(musicA)) return bodyText;

        AdoptAnonymousMusicA(musicA);
        return null;
    }

    /// <summary>把 MUSIC_A 写进主 Cookie 容器并落盘(后续 eapi header 与扫码轮询都用这一份)。</summary>
    private void AdoptAnonymousMusicA(string musicA)
    {
        _cookieContainer.Add(new Uri(BaseUrl), new Cookie("MUSIC_A", musicA) { Path = "/" });
        _cookie.AnonymousMusicA = musicA;
        _cookie.AnonymousExpiresUtc = DateTime.UtcNow.AddDays(30);
        _cookie.Save();
    }

    /// <summary>登录通道的 Set-Cookie 也会下发 MUSIC_A(网页/接口两条路都可能有),
    /// 有就顺便存档,下次不必再走匿名注册。</summary>
    private void AdoptAnonymousMusicAFromContainer()
    {
        if (_cookie.AnonymousMusicA is { Length: > 0 } && _cookie.AnonymousExpiresUtc > DateTime.UtcNow)
            return;
        var value = _cookieContainer.GetCookies(new Uri(BaseUrl))["MUSIC_A"]?.Value;
        if (!string.IsNullOrEmpty(value)) AdoptAnonymousMusicA(value);
    }

    /// <summary>NCM register_anonimous 的 username:deviceId 与固定 key 逐字符 XOR →
    /// MD5(base64) → base64("deviceId digest")。二维码 key/check 依赖这份匿名会话。</summary>
    private static string EncodeAnonymousUsername(string deviceId)
    {
        const string key = "3go8&$8*3*3h0k(2)2";
        var xored = new byte[deviceId.Length];
        for (var i = 0; i < deviceId.Length; i++)
            xored[i] = (byte)(deviceId[i] ^ key[i % key.Length]);
        var digest = Convert.ToBase64String(MD5.HashData(xored));
        return Convert.ToBase64String(Encoding.UTF8.GetBytes($"{deviceId} {digest}"));
    }

    // ---------- 端点方法 ----------

    public async Task<List<Song>> SearchAsync(string keyword, int limit = 30, int offset = 0, CancellationToken ct = default)
    {
        if (!_wafBlocked)
        {
            try
            {
                return await SearchWeapiAsync(keyword, limit, offset, ct).ConfigureAwait(false);
            }
            catch (ApiException ex) when (ex.Code == BlockedCode)
            {
                _wafBlocked = true; // 本网络加密通道被拦,后续直接走明文
            }
        }
        return await SearchLegacyAsync(keyword, limit, offset, ct).ConfigureAwait(false);
    }

    /// <summary>按纯 id 获取播放地址；目标档不可用时逐档降级。</summary>
    public async Task<PlayUrlItem?> GetPlayUrlAsync(long id, string level = "higher", CancellationToken ct = default)
        => await GetPlayUrlCoreAsync(id, level, ct).ConfigureAwait(false);

    /// <summary>按目标档位的降级链获取播放地址。</summary>
    private async Task<PlayUrlItem?> GetPlayUrlCoreAsync(
        long id, string level, CancellationToken ct)
    {
        var candidates = QualityFallbacks(level);
        if (!_wafBlocked)
        {
            try
            {
                // 匿名会话只影响部分档位权益,拿不到也照常试 eapi —— 注册接口会随机 400,
                // 不能让它把整首歌的取址打断。
                await TryEnsureAnonymousAsync(ct).ConfigureAwait(false);
                foreach (var candidate in candidates)
                {
                    var item = await TryPlayUrlEapiAsync(id, candidate, ct).ConfigureAwait(false);
                    if (item is { Url.Length: > 0 }) return item;
                }
            }
            catch (ApiException ex) when (ex.Code == BlockedCode)
            {
                _wafBlocked = true;
            }
        }

        // 明文端点只认识 br；空间音频档会回落为同等级无损码率，再逐级降低。
        var triedBitrates = new HashSet<int>();
        foreach (var candidate in candidates)
        {
            if (!triedBitrates.Add(LevelToBr(candidate))) continue;
            var legacy = await TryPlayUrlLegacyAsync(id, candidate, ct).ConfigureAwait(false);
            if (legacy is { Url.Length: > 0 }) return legacy;
        }
        return null;
    }

    public async Task<LyricResult?> GetLyricAsync(long id, CancellationToken ct = default)
    {
        // 注意:这里**不能**看 _wafBlocked。那个标记是"本进程有任意一个 weapi 被代理出口拦过",
        // 搜索/取址都会置位;而逐字(yrc)只有加密通道给,明文永远没有。跟着它跳过 weapi
        // 的后果就是:正常启动 → 先搜歌(置位)→ 再播歌 → 每首歌词都没逐字。
        // 实测 2026-11-18:先 SearchAsync 再取《孤勇者》,yrc=0;跳过全局标记后同条件有 yrc。
        //
        // 歌词只认自己的两态:代理不通 → 本进程内改直连;直连也不通 → 这一首走明文。
        //
        // 三个细节都是踩出来的(2026-11-18):
        // 1) 不能记"彻底不行了"。代理出口是间歇性返回空 body 的,记死会把后面正常的歌也拖进明文。
        // 2) 空 body 是**按请求**抽中的,同一首连跑三次大约有一次空 ⇒ 同一通道重试比换通道更有效,
        //    所以这里给两次重试,而不是一次失败就投降。
        // 3) 明文回落的结果不写缓存(见 LyricResult.Cacheable):明文永远没有 yrc,落盘即永久丢逐字。
        var retries = 0;
        while (true)
        {
            var client = _lyricViaDirect ? DirectHttp : retries == 0 ? null : DirectHttp;
            try
            {
                var result = await LyricWeapiAsync(id, ct, client).ConfigureAwait(false);
                if (client is not null) _lyricViaDirect = true;
                return result;
            }
            catch (ApiException ex) when (ex.Code == BlockedCode)
            {
                if (++retries > 3) break;
                await Task.Delay(200 * retries, ct).ConfigureAwait(false);
            }
        }

        var legacy = await LyricLegacyAsync(id, ct).ConfigureAwait(false);
        return legacy is null
            ? null
            : new LyricResult
            {
                Original = legacy.Original,
                Translation = legacy.Translation,
                Yrc = legacy.Yrc,
                Cacheable = false,
            };
    }

    /// <summary>歌词是否已确认只有直连能过(当前代理出口被风控)。</summary>
    private bool _lyricViaDirect;

    private HttpClient? _directHttp;

    /// <summary>直连 client(不走 NetworkProxy)。只给歌词的 weapi 兜底:代理出口被 WAF 拦时,
    /// 同一请求直连可通过。共享 CookieContainer,所以匿名/登录 cookie 都照常带上。
    /// <para>
    /// 必须显式 <c>UseProxy = false</c>:只把 <c>Proxy</c> 设成 null 是"改用系统代理",
    /// .NET 会继续读 HTTP_PROXY/HTTPS_PROXY 环境变量 —— 本机那套环境变量指着的还是同一个
    /// 被风控的出口,等于没直连。实测 2026-11-18:同一个歌词请求,Proxy=null 时 yrc=0,
    /// 改成 UseProxy=false 立刻回 9869 字符的 yrc。
    /// </para></summary>
    private HttpClient DirectHttp => _directHttp ??= new HttpClient(new HttpClientHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        CookieContainer = _cookieContainer,
        UseCookies = true,
        Proxy = null,
        UseProxy = false,
    })
    {
        Timeout = TimeSpan.FromSeconds(20),
    };

    /// <summary>歌曲详情(v3/song/detail)。</summary>
    public async Task<Song?> GetSongDetailAsync(long id, CancellationToken ct = default)
    {
        await TryEnsureAnonymousAsync(ct).ConfigureAwait(false);
        var songs = await GetSongsByIdsAsync([id], ct).ConfigureAwait(false);
        return songs.FirstOrDefault(s => s.Id == id);
    }

    // ---------- 内部 ----------

    private async Task<PlayUrlItem?> TryPlayUrlEapiAsync(long id, string level, CancellationToken ct)
    {
        // 与参考实现(Cirrus)对齐:encodeType 固定 flac,空间音频档附 immerseType=c51;
        // 客户端身份(header + cookie)决定档位权益,缺省会掉到 web 档(封顶 320k)。
        var payload = new Dictionary<string, object?>
        {
            ["ids"] = $"[{id}]",
            ["level"] = level,
            ["encodeType"] = "flac",
            ["header"] = BuildEapiIdentityHeader(),
        };
        if (string.Equals(level, "sky", StringComparison.OrdinalIgnoreCase))
            payload["immerseType"] = "c51";
        // 播放地址走 eapi(interface 网关),带随机 CN IP 防海外风控
        using var req = CreateEapiRequest(
            "/api/song/enhance/player/url/v1", payload, includeRealIp: true, useInterfaceHost: true);
        using var doc = await PostJsonAsync(req, ct).ConfigureAwait(false);
        PlayUrlResponse? resp;
        try
        {
            resp = doc.RootElement.Deserialize(NetEaseJsonContext.Default.PlayUrlResponse);
        }
        catch (JsonException)
        {
            // data 不是数组(风控对象,如 -462 的 verifyUrl)时按"本档不可用"处理,
            // 交给明文端点回落 —— 否则取址会直接抛异常、整首歌播不出来。
            return null;
        }
        if (resp is null || resp.Code != 200 || resp.Data is null)
            return null;
        return resp.Data.FirstOrDefault(i => i.Id == id) ?? resp.Data.FirstOrDefault();
    }

    /// <summary>构建 eapi payload 的内嵌 header(Android 客户端身份)。MUSIC_U/MUSIC_A 取自当前
    /// cookie 容器,登录态变化随请求刷新;__remember_me 是官方客户端恒带项。</summary>
    private Dictionary<string, object?> BuildEapiIdentityHeader()
    {
        var cookies = _cookieContainer.GetCookies(new Uri(BaseUrl));
        string? PickCookie(string name) => cookies[name]?.Value;
        var header = new Dictionary<string, object?>
        {
            ["osver"] = PickCookie("osver") ?? string.Empty,
            ["deviceId"] = _deviceId,
            ["appver"] = PickCookie("appver") ?? EapiAppVer,
            ["versioncode"] = PickCookie("versioncode") ?? EapiVersionCode,
            ["mobilename"] = PickCookie("mobilename") ?? string.Empty,
            ["buildver"] = DateTimeOffset.Now.ToUnixTimeSeconds().ToString(),
            ["resolution"] = "1920x1080",
            ["__csrf"] = PickCookie("__csrf") ?? string.Empty,
            ["os"] = PickCookie("os") ?? "android",
            ["channel"] = PickCookie("channel") ?? string.Empty,
            ["requestId"] =
                $"{DateTimeOffset.Now.ToUnixTimeMilliseconds()}_{Random.Shared.Next(1000):D4}",
        };
        if (PickCookie("MUSIC_U") is { Length: > 0 } musicU)
            header["MUSIC_U"] = musicU;
        if (PickCookie("MUSIC_A") is { Length: > 0 } musicA)
            header["MUSIC_A"] = musicA;
        if (PickCookie("NMTID") is { Length: > 0 } nmtid)
            header["NMTID"] = nmtid;
        return header;
    }

    // ---------- weapi 主路径 ----------

    private async Task<List<Song>> SearchWeapiAsync(string keyword, int limit, int offset, CancellationToken ct)
    {
        await TryEnsureAnonymousAsync(ct).ConfigureAwait(false);
        var payload = new Dictionary<string, object?>
        {
            ["s"] = keyword,
            ["type"] = 1,
            ["limit"] = limit,
            ["offset"] = offset,
            ["csrf_token"] = "",
        };
        using var req = CreateWeapiRequest("weapi/cloudsearch/get/web", payload, includeRealIp: false);
        using var doc = await PostJsonAsync(req, ct).ConfigureAwait(false);
        var resp = doc.RootElement.Deserialize(NetEaseJsonContext.Default.SearchResponse);
        if (resp is null || resp.Code != 200 || resp.Result?.Songs is null)
            throw new ApiException("搜索失败", resp?.Code ?? -1);
        return await MapListSongsAsync(resp.Result.Songs, null, ct).ConfigureAwait(false);
    }

    /// <summary>歌词(加密通道)。必须走 <c>weapi/song/lyric/v1</c> 且显式带 yv/ytv/yrv=-1 才返回逐字 yrc;
    /// 老的 <c>weapi/song/lyric</c> 实测 6 首全为 0(见 docs/netease-api/05-lyric-yrc.md)。
    /// WAF 拦截时抛 BlockedCode 回落明文,明文通道不返回 yrc,由调用方按空处理。</summary>
    private async Task<LyricResult?> LyricWeapiAsync(long id, CancellationToken ct, HttpClient? http = null)
    {
        await TryEnsureAnonymousAsync(ct).ConfigureAwait(false);
        var payload = new Dictionary<string, object?>
        {
            ["id"] = id,
            ["cp"] = false,
            ["os"] = "pc",
            ["lv"] = -1,
            ["kv"] = -1,
            ["tv"] = -1,
            ["rv"] = -1,
            ["yv"] = -1,
            ["ytv"] = -1,
            ["yrv"] = -1,
            ["csrf_token"] = "",
        };
        using var req = CreateWeapiRequest("weapi/song/lyric/v1", payload, includeRealIp: false);
        using var doc = await PostJsonAsync(req, ct, http).ConfigureAwait(false);
        var resp = doc.RootElement.Deserialize(NetEaseJsonContext.Default.LyricResponse);
        if (resp is null || resp.Code != 200)
            throw new ApiException("获取歌词失败", resp?.Code ?? -1);
        return new LyricResult
        {
            Original = resp.Lrc?.Lyric ?? "",
            Translation = resp.TLyric?.Lyric ?? "",
            Yrc = resp.Yrc?.Lyric ?? "",
        };
    }

    // ---------- 明文 GET 回落路径(weapi/eapi 被风控拦截时) ----------

    private async Task<List<Song>> SearchLegacyAsync(string keyword, int limit, int offset, CancellationToken ct)
    {
        // 明文回落用 /api/cloudsearch/pc 而非 /api/search/get/web:
        // 后者响应已不返回 album.picUrl(只剩 picId),搜索页封面全空(实测 2026);
        // cloudsearch/pc 的 al.picUrl 齐全,且字段与 weapi 一致(ar/al/dt + result.songCount),
        // 直接复用 weapi 的 SearchResponse/MapSearchSong,不再走 LegacySearchSong。
        var url = $"{BaseUrl}/api/cloudsearch/pc?s={Uri.EscapeDataString(keyword)}&type=1&limit={limit}&offset={offset}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyCommonHeaders(req, includeRealIp: false);
        using var doc = await PostJsonAsync(req, ct).ConfigureAwait(false);
        var resp = doc.RootElement.Deserialize(NetEaseJsonContext.Default.SearchResponse);
        if (resp is null || resp.Code != 200 || resp.Result?.Songs is null)
            throw new ApiException("搜索失败", resp?.Code ?? -1);
        return await MapListSongsAsync(resp.Result.Songs, null, ct).ConfigureAwait(false);
    }

    /// <summary>多类型搜索(结果页分区/类型 Tab,对应原版 SearchResultView 的多类型模块)。
    /// kind=All 并发拉五类(单曲/专辑/歌手/歌单/用户),单类失败只空该分区;其余 kind 只拉对应类型。
    /// weapi cloudsearch 换 type 参数(1/10/100/1000/1002),被风控时回落明文 /api/cloudsearch/pc(结构一致)。</summary>
    public async Task<SearchAllResult?> SearchAllAsync(string keyword, SearchKind kind, int limit, int offset = 0, CancellationToken ct = default)
    {
        var result = new SearchAllResult();
        if (kind == SearchKind.Track)
        {
            result.Songs.AddRange(await SearchAsync(keyword, limit, offset, ct).ConfigureAwait(false));
            return result;
        }

        // All:并发拉五类,单路失败只空该分区;单类型 kind:只发对应请求,失败整体抛给调用方提示
        var isAll = kind == SearchKind.All;
        var songTask = WrapAsync(isAll, SearchAsync(keyword, limit, offset, ct));
        var albumTask = KindTask(SearchKind.Album, 10);
        var artistTask = KindTask(SearchKind.Artist, 100);
        var playlistTask = KindTask(SearchKind.Playlist, 1000);
        var userTask = KindTask(SearchKind.User, 1002);
        await Task.WhenAll(songTask, albumTask, artistTask, playlistTask, userTask).ConfigureAwait(false);

        if (await songTask.ConfigureAwait(false) is { } songs)
            result.Songs.AddRange(songs);
        if (albumTask.Result?.Result?.Albums is { } albums)
            result.Albums.AddRange(albums.Select(MapAlbumItem));
        if (artistTask.Result?.Result?.Artists is { } artists)
            result.Artists.AddRange(artists.Select(MapArtistItem));
        if (playlistTask.Result?.Result?.Playlists is { } playlists)
            result.Playlists.AddRange(playlists.Select(MapPlaylistItem));
        if (userTask.Result?.Result?.Userprofiles is { } users)
            result.Users.AddRange(users.Select(MapUserItem));
        return result;

        // 不需要的类型直接以已完成任务短路;All 的分区失败按 null 处理(某类空了不影响整体)
        Task<SearchResponse?> KindTask(SearchKind k, int type)
        {
            if (kind != SearchKind.All && kind != k)
                return Task.FromResult<SearchResponse?>(null); // 非本类型,不发请求
            return WrapNullableAsync(isAll, TypedSearchAsync(keyword, type, limit, offset, ct));
        }

        static async Task<T?> WrapAsync<T>(bool swallow, Task<T> task) where T : class
        {
            if (!swallow) return await task.ConfigureAwait(false);
            try { return await task.ConfigureAwait(false); }
            catch (ApiException) { return null; }
        }

        static async Task<T?> WrapNullableAsync<T>(bool swallow, Task<T?> task) where T : class
        {
            if (!swallow) return await task.ConfigureAwait(false);
            try { return await task.ConfigureAwait(false); }
            catch (ApiException) { return null; }
        }
    }

    /// <summary>单类型搜索(weapi cloudsearch,风控回落明文 /api/cloudsearch/pc;失败抛 ApiException)。</summary>
    private async Task<SearchResponse?> TypedSearchAsync(string keyword, int type, int limit, int offset, CancellationToken ct)
    {
        if (!_wafBlocked)
        {
            try
            {
                await TryEnsureAnonymousAsync(ct).ConfigureAwait(false);
                var payload = new Dictionary<string, object?>
                {
                    ["s"] = keyword,
                    ["type"] = type,
                    ["limit"] = limit,
                    ["offset"] = offset,
                    ["csrf_token"] = "",
                };
                using var req = CreateWeapiRequest("weapi/cloudsearch/get/web", payload, includeRealIp: false);
                using var doc = await PostJsonAsync(req, ct).ConfigureAwait(false);
                return doc.RootElement.Deserialize(NetEaseJsonContext.Default.SearchResponse);
            }
            catch (ApiException ex) when (ex.Code == BlockedCode)
            {
                _wafBlocked = true; // 本网络加密通道被拦,后续直接走明文
            }
        }
        var url = $"{BaseUrl}/api/cloudsearch/pc?s={Uri.EscapeDataString(keyword)}&type={type}&limit={limit}&offset={offset}";
        using var plain = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyCommonHeaders(plain, includeRealIp: false);
        using var plainDoc = await PostJsonAsync(plain, ct).ConfigureAwait(false);
        return plainDoc.RootElement.Deserialize(NetEaseJsonContext.Default.SearchResponse);
    }

    private static SearchAlbumItem MapAlbumItem(SearchAlbumItemDto a) => new()
    {
        Id = a.Id,
        Name = a.Name,
        CoverUrl = a.PicUrl,
        PublishDateText = a.PublishTimeMs > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(a.PublishTimeMs).LocalDateTime.ToString("yyyy-M-d")
            : "",
        SongCount = a.SongCount,
        ArtistName = a.Artist?.Name ?? "",
        Source = MusicSource.NetEase,
    };

    private static SearchArtistItem MapArtistItem(SearchArtistItemDto a) => new()
    {
        Id = a.Id,
        Name = a.Alias is { Count: > 0 } ? $"{a.Name}({string.Join("/", a.Alias)})" : a.Name,
        AvatarUrl = a.Img1v1Url.Length > 0 ? a.Img1v1Url : a.PicUrl,
        Source = MusicSource.NetEase,
    };

    private static SearchPlaylistItem MapPlaylistItem(SearchPlaylistItemDto p) => new()
    {
        Id = p.Id,
        Name = p.Name,
        CoverUrl = p.CoverImgUrl ?? p.PicUrl ?? "",
        Creator = p.Creator?.Nickname ?? "",
        TrackCount = p.TrackCount,
        Source = MusicSource.NetEase,
    };

    private static SearchUserItem MapUserItem(SearchUserItemDto u) => new()
    {
        Id = u.UserId,
        Name = u.Nickname,
        AvatarUrl = u.AvatarUrl,
        Signature = u.Signature,
    };

    private async Task<LyricResult?> LyricLegacyAsync(long id, CancellationToken ct)
    {
        var url = $"{BaseUrl}/api/song/lyric?id={id}&lv=-1&kv=-1&tv=-1";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyCommonHeaders(req, includeRealIp: false);
        using var doc = await PostJsonAsync(req, ct).ConfigureAwait(false);
        var resp = doc.RootElement.Deserialize(NetEaseJsonContext.Default.LyricResponse);
        if (resp is null || resp.Code != 200)
            throw new ApiException("获取歌词失败", resp?.Code ?? -1);
        return new LyricResult
        {
            Original = resp.Lrc?.Lyric ?? "",
            Translation = resp.TLyric?.Lyric ?? "",
        };
    }

    /// <summary>明文播放地址。免费歌可用;VIP 返回 code -110 / url null(由调用方降级)。</summary>
    private async Task<PlayUrlItem?> TryPlayUrlLegacyAsync(long id, string level, CancellationToken ct)
    {
        var br = LevelToBr(level);
        var url = $"{BaseUrl}/api/song/enhance/player/url?ids=[{id}]&br={br}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyCommonHeaders(req, includeRealIp: true); // 带随机 CN IP 防海外风控
        using var doc = await PostJsonAsync(req, ct).ConfigureAwait(false);
        var resp = doc.RootElement.Deserialize(NetEaseJsonContext.Default.PlayUrlResponse);
        if (resp is null || resp.Code != 200 || resp.Data is null)
            return null;
        return resp.Data.FirstOrDefault(i => i.Id == id) ?? resp.Data.FirstOrDefault();
    }

    /// <summary>网易云目标档位的降级顺序。高阶空间音频不可用时先尝试无损/HQ，最后回到标准。</summary>
    private static IEnumerable<string> QualityFallbacks(string level) => level.ToLowerInvariant() switch
    {
        "sky" => ["sky", "jyeffect", "lossless", "exhigh", "higher", "standard"],
        "jyeffect" => ["jyeffect", "lossless", "exhigh", "higher", "standard"],
        "hires" => ["hires", "lossless", "exhigh", "higher", "standard"],
        "lossless" => ["lossless", "exhigh", "higher", "standard"],
        "exhigh" => ["exhigh", "higher", "standard"],
        "higher" => ["higher", "standard"],
        _ => ["standard"],
    };

    /// <summary>明文端点 level → br；空间音频无独立 br 参数，按无损码率请求。</summary>
    private static int LevelToBr(string level) => level.ToLowerInvariant() switch
    {
        "jymaster" or "dolby" or "sky" or "jyeffect" or "hires" or "lossless" => 999000,
        "exhigh" => 320000,
        "higher" => 192000,
        _ => 128000,
    };

    // ---------- 登录用户 / 歌单(明文 GET,需 MUSIC_U cookie) ----------

    /// <summary>当前登录用户资料(MUSIC_U 缺失会抛"未登录")。</summary>
    public async Task<UserProfile> GetUserProfileAsync(CancellationToken ct = default)
    {
        var generation = _accountGeneration;
        var url = $"{BaseUrl}/api/nuser/account/get";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyCommonHeaders(req, includeRealIp: false);
        using var doc = await PostJsonAsync(req, ct).ConfigureAwait(false);
        CaptureCsrf(); // 顺手:若该接口哪天也开始下发 __csrf,可省掉一次暖场请求
        var resp = doc.RootElement.Deserialize(NetEaseJsonContext.Default.LegacyAccountResponse);
        if (resp is null || resp.Code != 200 || resp.Profile is null)
            throw new ApiException("获取用户信息失败(未登录或 cookie 失效)", resp?.Code ?? -1);
        // 请求期间换过号 ⇒ 这份资料属于旧账号,只回给调用方,不污染共享字段
        if (generation == _accountGeneration)
        {
            _currentUserId = resp.Profile.UserId;
            _vipLoaded = true;
            IsVip = resp.Profile.VipType != 0; // 10/11 音乐包,111 黑胶VIP
        }
        return new UserProfile
        {
            UserId = resp.Profile.UserId,
            Nickname = resp.Profile.Nickname,
            AvatarUrl = resp.Profile.AvatarUrl,
        };
    }

    public async Task<MusicAccountSummary> GetAccountSummaryAsync(CancellationToken ct = default)
    {
        var profile = await GetUserProfileAsync(ct).ConfigureAwait(false);
        LegacyUserDetailResponse? detail = null;
        try
        {
            detail = await GetJsonAsync(
                $"{BaseUrl}/api/v1/user/detail/{profile.UserId}",
                NetEaseJsonContext.Default.LegacyUserDetailResponse, ct).ConfigureAwait(false);
        }
        catch (ApiException)
        {
            // 基础资料仍可展示；等级接口失败不把整张账号卡降为空。
        }

        NetEaseVipInfoResponse? vipInfo = null;
        try
        {
            using var req = CreateWeapiRequest("weapi/music-vip-membership/front/vip/info",
                new Dictionary<string, object?> { ["userId"] = profile.UserId.ToString() }, includeRealIp: false);
            using var doc = await PostJsonAsync(req, ct).ConfigureAwait(false);
            vipInfo = doc.RootElement.Deserialize(NetEaseJsonContext.Default.NetEaseVipInfoResponse);
        }
        catch (ApiException)
        {
            // VIP 详细等级属于增强信息，保留 vipType 的可靠结果。
        }

        var rawProfile = detail?.Profile;
        var vipType = rawProfile?.VipType ?? (IsVip ? 1 : 0);
        var vipData = vipInfo?.Code == 200 ? vipInfo.Data : null;
        var membershipLevel = new[]
        {
            vipData?.RedVipLevel ?? 0,
            vipData?.Associator?.VipLevel ?? 0,
            vipData?.MusicPackage?.VipLevel ?? 0,
            vipData?.Redplus?.VipLevel ?? 0,
        }.Max();
        var expire = new[]
        {
            vipData?.Associator?.ExpireTime ?? 0,
            vipData?.MusicPackage?.ExpireTime ?? 0,
            vipData?.Redplus?.ExpireTime ?? 0,
        }.Max();
        var isVip = vipType != 0 || membershipLevel > 0;
        IsVip = isVip;
        _vipLoaded = true;

        return new MusicAccountSummary
        {
            UserId = profile.UserId,
            Nickname = FirstNonEmpty(rawProfile?.Nickname, profile.Nickname),
            AvatarUrl = FirstNonEmpty(rawProfile?.AvatarUrl, profile.AvatarUrl),
            IsVip = isVip,
            MembershipName = ResolveNetEaseMembershipName(vipType, vipData),
            MembershipLevel = membershipLevel,
            AccountLevel = detail?.Code == 200 ? detail.Level : 0,
            Follows = rawProfile?.Follows ?? 0,
            Followeds = rawProfile?.Followeds ?? 0,
            MembershipExpiresAt = ToTimestamp(expire),
        };
    }

    private static string ResolveNetEaseMembershipName(int vipType, NetEaseVipInfoData? data)
    {
        if ((data?.Redplus?.VipCode ?? 0) != 0 || vipType == 111) return "黑胶 VIP";
        if ((data?.Associator?.VipCode ?? 0) != 0) return "黑胶 VIP";
        if ((data?.MusicPackage?.VipCode ?? 0) != 0 || vipType is 10 or 11) return "音乐包";
        return vipType != 0 ? "网易云会员" : "普通用户";
    }

    private static DateTimeOffset? ToTimestamp(long value)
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

    private static string FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "";

    /// <summary>确保会员状态已加载:网易云会员随资料接口返回,未加载时补一次资料请求(幂等)。</summary>
    public async Task EnsureVipStatusAsync(CancellationToken ct = default)
    {
        if (_vipLoaded || !IsLoggedIn) return;
        _vipLoaded = true;
        try { await GetUserProfileAsync(ct).ConfigureAwait(false); }
        catch { IsVip = false; } // 失败按非会员(播放消息兜底)
    }

    /// <summary>用户创建/收藏的歌单列表。</summary>
    public async Task<List<Playlist>> GetUserPlaylistsAsync(long uid, int limit = 50, CancellationToken ct = default)
    {
        var items = await GetUserPlaylistItemsAsync(uid, limit, ct).ConfigureAwait(false);
        return items.Select(item => new Playlist
        {
            Id = item.Id,
            Name = item.Name,
            CoverUrl = item.CoverUrl,
            TrackCount = item.TrackCount,
            Source = MusicSource.NetEase,
            CanAddTracks = !item.Subscribed,
            PlayCount = item.PlayCount,
        }).ToList();
    }

    /// <summary>用户创建/收藏的歌单原始条目(含 specialType/创建者,用户页分组分类用)。
    /// specialType:5 = 喜欢的音乐,20 = 年度歌单;creator.userId 用于 参与创作/收藏 分组。
    /// 顺带识别"我喜欢的音乐"(红心集合):specialType=5,兜底按名字。
    /// 请求期间换过号 ⇒ 识别结果属于旧账号,不能写回(否则新账号会用旧歌单 id 判红心)。</summary>
    public async Task<List<LegacyPlaylistItem>> GetUserPlaylistItemsAsync(long uid, int limit = 1000, CancellationToken ct = default)
    {
        var generation = _accountGeneration;
        var url = $"{BaseUrl}/api/user/playlist?uid={uid}&limit={limit}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyCommonHeaders(req, includeRealIp: false);
        using var doc = await PostJsonAsync(req, ct).ConfigureAwait(false);
        var resp = doc.RootElement.Deserialize(NetEaseJsonContext.Default.LegacyUserPlaylistResponse);
        if (resp is null || resp.Code != 200 || resp.Playlist is null)
            throw new ApiException("获取歌单失败", resp?.Code ?? -1);

        if (generation == _accountGeneration)
        {
            _likedPlaylistId = resp.Playlist.FirstOrDefault(p => p.SpecialType == 5)?.Id
                ?? resp.Playlist.FirstOrDefault(p => p.Name == "我喜欢的音乐")?.Id
                ?? 0;
        }

        return resp.Playlist;
    }

    /// <summary>云盘歌曲分页(明文 POST /api/v1/cloud/get,需 MUSIC_U 登录态)。
    /// 注:weapi/eapi 的云盘端点会被风控拦截(HTTP 200 空 body,实测 2026),明文通道可用,
    /// 与 user/playlist 等账号接口一致直接走明文。返回本页曲目(simpleSong 映射,异常条目跳过)、
    /// 云盘总数与是否还有下一页。</summary>
    public async Task<(List<Song> Songs, int TotalCount, bool HasMore)> GetCloudListAsync(int limit, int offset, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/api/v1/cloud/get");
        ApplyCommonHeaders(req, includeRealIp: false);
        req.Content = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("limit", limit.ToString()),
            new KeyValuePair<string, string>("offset", offset.ToString()),
        ]);
        using var doc = await PostJsonAsync(req, ct).ConfigureAwait(false);
        var resp = doc.RootElement.Deserialize(NetEaseJsonContext.Default.CloudListResponse);
        if (resp is null || resp.Code != 200)
            throw new ApiException("获取云盘失败", resp?.Code ?? -1);
        var songs = (resp.Data ?? new List<CloudSongItemDto>())
            .Where(i => i.SimpleSong is not null)
            .Select(i => MapSearchSong(i.SimpleSong!))
            .ToList();
        return (songs, resp.TotalCount, resp.HasMore);
    }

    /// <summary>歌单轨道概览：v6 单次请求即可拿到全量 trackIds(权威顺序) + 前段曲目(登录态约 150 首)。
    /// 不做任何 song/detail 补齐,供歌单页增量加载使用。CoverUrl = 当前封面(随曲目变化)。</summary>
    public sealed record PlaylistTrackOverview(IReadOnlyList<long> TrackIds, IReadOnlyList<Song> PrefixTracks, string CoverUrl, string CreatorNickname, long CreatorId);

    /// <summary>私人 FM 拉一批曲目(约 3 首;明文 GET /api/v1/radio/get,需 MUSIC_U 登录态。
    /// weapi 同端点被风控拦截,与云盘一致走明文;每次调用返回一批新的推荐)。</summary>
    public async Task<List<Song>> GetPersonalFmAsync(CancellationToken ct = default)
    {
        var url = $"{BaseUrl}/api/v1/radio/get";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyCommonHeaders(req, includeRealIp: false);
        using var doc = await PostJsonAsync(req, ct).ConfigureAwait(false);
        var resp = doc.RootElement.Deserialize(NetEaseJsonContext.Default.RadioResponse);
        if (resp is null || resp.Code != 200)
            throw new ApiException("获取私人FM失败", resp?.Code ?? -1);
        return (resp.Data ?? new List<LegacySearchSong>())
            .Where(s => s.Id != 0)
            .Select(MapLegacySong)
            .ToList();
    }

    /// <summary>取歌单轨道概览并核对前段曲目权益。</summary>
    public async Task<PlaylistTrackOverview> GetPlaylistTrackOverviewAsync(long id, CancellationToken ct = default)
    {
        var url = $"{BaseUrl}/api/v6/playlist/detail?id={id}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyCommonHeaders(req, includeRealIp: false);
        using var doc = await PostJsonAsync(req, ct).ConfigureAwait(false);
        var resp = doc.RootElement.Deserialize(NetEaseJsonContext.Default.PlaylistDetailResponse);
        var playlist = resp?.Playlist;
        if (resp is null || resp.Code != 200 || playlist is null)
            throw new ApiException("获取歌单详情失败", resp?.Code ?? -1);

        var trackIds = (playlist.TrackIds ?? Enumerable.Empty<TrackIdItem>()).Select(t => t.Id).ToList();
        var prefix = await MapListSongsAsync(
            (playlist.Tracks ?? []).Where(t => t.Id != 0), resp.Privileges, ct).ConfigureAwait(false);
        return new PlaylistTrackOverview(trackIds, prefix, playlist.CoverImgUrl ?? "", playlist.Creator?.Nickname ?? "", playlist.Creator?.UserId ?? 0);
    }

    /// <summary>用户详情(昵称/头像/签名/等级/关注粉丝;匿名可用,用户页数据源)。</summary>
    public async Task<LegacyUserDetailResponse> GetUserDetailAsync(long uid, CancellationToken ct = default)
    {
        var url = $"{BaseUrl}/api/v1/user/detail/{uid}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyCommonHeaders(req, includeRealIp: false);
        using var doc = await PostJsonAsync(req, ct).ConfigureAwait(false);
        var resp = doc.RootElement.Deserialize(NetEaseJsonContext.Default.LegacyUserDetailResponse);
        if (resp is null || resp.Code != 200 || resp.Profile is null)
            throw new ApiException("获取用户信息失败", resp?.Code ?? -1);
        return resp;
    }

    /// <summary>关注/粉丝名单(明文 GET,匿名可用;关注 /api/user/getfollows/{uid}、
    /// 粉丝 /api/user/getfolloweds?userId=,两个端点只有数组字段名不同)。
    /// 服务端按 offset/limit 分页(实测 limit=100 仍整页返回),more = 还有下一页;
    /// 隐私账号 / 无此用户一律回空表,不当失败。</summary>
    public async Task<(List<UserRelationUser> Users, bool HasMore)> GetUserRelationsAsync(
        long uid, bool followers, int offset, int limit = 30, CancellationToken ct = default)
    {
        var url = followers
            ? $"{BaseUrl}/api/user/getfolloweds?userId={uid}&offset={offset}&limit={limit}"
            : $"{BaseUrl}/api/user/getfollows/{uid}?offset={offset}&limit={limit}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyCommonHeaders(req, includeRealIp: false);
        using var doc = await PostJsonAsync(req, ct).ConfigureAwait(false);
        var resp = doc.RootElement.Deserialize(NetEaseJsonContext.Default.LegacyUserRelationsResponse);
        if (resp is null || resp.Code != 200)
            throw new ApiException("获取关注/粉丝列表失败", resp?.Code ?? -1);

        var raw = (followers ? resp.Followeds : resp.Follow) ?? [];
        var users = new List<UserRelationUser>(raw.Count);
        foreach (var u in raw)
        {
            if (u.UserId == 0) continue; // 注销/异常条目跳过
            users.Add(new UserRelationUser(u.UserId, u.Nickname, u.AvatarUrl,
                u.Signature ?? "", u.Follows, u.Followeds));
        }
        return (users, resp.More);
    }

    /// <summary>按账号批量取曲目元数据与权益，单批 ≤100 首。供歌单增量加载补齐缺失段。</summary>
    public async Task<List<Song>> GetSongsByIdsAsync(IReadOnlyList<long> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0) return new List<Song>();
        return await GetSongDetailsAsync(ids.Take(100).ToList(), ct).ConfigureAwait(false);
    }

    // ---------- 红心/喜欢 ----------

    /// <summary>登录后"我喜欢的音乐"歌单 id(0 = 未识别到/未登录)。</summary>
    public long LikedPlaylistId => _likedPlaylistId;

    /// <summary>当前登录态能否执行红心操作(未登录时没有"我喜欢的音乐"歌单,UI 应引导登录)。</summary>
    public bool CanToggleLike => _likedPlaylistId != 0;

    /// <summary>登录身份代次(见 IUserMusicApi.AccountGeneration)。</summary>
    public int AccountGeneration => _accountGeneration;

    /// <summary>懒加载已喜欢曲目 id 集合(单飞,幂等)。未登录或未识别到喜欢歌单时为空集。</summary>
    public Task EnsureLikedIdsAsync(CancellationToken ct = default)
    {
        if (_likedPlaylistId == 0 || _likedIds is not null) return Task.CompletedTask;
        if (_likedLoading) return _likedLoadTask ?? Task.CompletedTask;
        _likedLoading = true;
        return _likedLoadTask = LoadLikedIdsAsync(ct);
    }

    private async Task LoadLikedIdsAsync(CancellationToken ct)
    {
        var generation = _accountGeneration;
        var playlistId = _likedPlaylistId;
        try
        {
            var overview = await GetPlaylistTrackOverviewAsync(playlistId, ct).ConfigureAwait(false);
            // 加载期间换过号 ⇒ 结果是旧账号的红心集合,丢弃(否则新账号红心状态全错)
            if (generation != _accountGeneration) return;
            _likedIds = new HashSet<long>(overview.TrackIds);
        }
        catch
        {
            if (generation != _accountGeneration) return;
            // 失败降级为空集合,避免反复请求
            _likedIds ??= new HashSet<long>();
        }
        finally
        {
            // 只有同代次的任务才能清标志:换号时 ResetLikeState 已经清过,
            // 且新代次可能已经起了自己的加载任务,这里不能把它的标志按回去。
            if (generation == _accountGeneration) _likedLoading = false;
        }
    }

    /// <summary>已喜欢集合是否含该曲目(集合未加载时返回 false)。</summary>
    public bool IsLiked(long id) => _likedIds?.Contains(id) ?? false;

    /// <summary>切换红心:返回切换后状态(成功);失败抛 ApiException(调用方回滚 UI)。
    /// 乐观更新在调用方,这里只负责请求 + 更新内部集合。</summary>
    public async Task<bool> LikeToggleAsync(long id, CancellationToken ct = default)
    {
        if (_likedPlaylistId == 0)
            throw new ApiException("未识别到'我喜欢的音乐'歌单(请先登录)", -1);
        await EnsureLikedIdsAsync(ct).ConfigureAwait(false);
        var target = !IsLiked(id);
        await LikeRequestAsync(id, target, ct).ConfigureAwait(false);
        _likedIds ??= new HashSet<long>();
        if (target) _likedIds.Add(id); else _likedIds.Remove(id);
        return target;
    }

    /// <summary>明文 POST /api/song/like 设置红心状态(不走 weapi,规避本机风控)。
    /// 参数名必须是 trackId/userid/like —— 用 id 会返回 code:400 参数错误(已实测)。</summary>
    private async Task LikeRequestAsync(long id, bool like, CancellationToken ct)
    {
        if (_currentUserId == 0)
            throw new ApiException("未登录(缺少用户 id)", -1);
        var url = $"{BaseUrl}/api/song/like?csrf_token=";
        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        ApplyCommonHeaders(req, includeRealIp: false);
        req.Content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("trackId", id.ToString()),
            new KeyValuePair<string, string>("userid", _currentUserId.ToString()),
            new KeyValuePair<string, string>("like", like ? "true" : "false"),
        });
        using var doc = await PostJsonAsync(req, ct).ConfigureAwait(false);
        var code = doc.RootElement.TryGetProperty("code", out var c) ? c.GetInt32() : -1;
        if (code != 200) throw new ApiException($"红心操作失败(code={code})", code);
    }

    // ---------- 创建/删除歌单(登录写操作) ----------

    // 注:曾有一条 eapi 回落路径(PC 客户端形态,带 x-anticheattoken + deviceId),
    // 实测 2026-08 对本机同样返回 HTTP 200 空 body(主域名与 interface/interface3 三个入口皆然),
    // 故移除;明文 form POST 才是本机唯一可用的写通道。

    /// <summary>明文 form POST 写接口(带 __csrf):本机加密通道被 WAF 静默丢弃时的可用路径。
    /// 网易写接口按 cookie 里的 __csrf 做校验,表单与 URL 都要带 csrf_token(实测缺任一即 403/405)。
    /// apiPath 传 /api/... 全路径;表单值由调用方给出,csrf_token 在这里统一补。</summary>
    private async Task<JsonDocument> PostPlainWriteAsync(string apiPath,
        Dictionary<string, string> form, CancellationToken ct)
    {
        var csrf = await EnsureCsrfAsync(ct).ConfigureAwait(false);
        form["csrf_token"] = csrf;
        using var req = new HttpRequestMessage(HttpMethod.Post,
            $"{BaseUrl}{apiPath}?csrf_token={Uri.EscapeDataString(csrf)}");
        ApplyCommonHeaders(req, includeRealIp: false);
        req.Headers.TryAddWithoutValidation("Origin", BaseUrl);
        req.Content = new FormUrlEncodedContent(form);
        return await PostJsonAsync(req, ct).ConfigureAwait(false);
    }

    /// <summary>创建歌单(需登录):先走 weapi 加密通道(境内网络通常可用),
    /// 被风控拦截(HTTP 200 空 body)则回落明文 form POST(本机实测唯一可用通道)。
    /// 两条路都要求 cookie 带 __csrf —— 缺失时明文恒返回 403 illegal request,
    /// 这也是此前"无法创建歌单"的根因(2026-08 实测定位)。
    /// 成功返回新歌单(Id 为服务端分配的歌单 id);业务码非 200 抛 ApiException。</summary>
    public async Task<Playlist> CreatePlaylistAsync(string name, bool isPrivate = false, CancellationToken ct = default)
    {
        name = name.Trim();
        if (!IsLoggedIn)
            throw new ApiException("未登录,无法创建歌单", -1);
        if (name.Length == 0)
            throw new ApiException("歌单名不能为空", -1);

        // 明文表单:privacy 0 普通 / 10 隐私;type NORMAL/VIDEO/SHARED,UI 仅提供普通歌单
        var form = new Dictionary<string, string>
        {
            ["name"] = name,
            ["privacy"] = isPrivate ? "10" : "0",
            ["type"] = "NORMAL",
        };

        JsonDocument doc;
        if (_wafBlocked)
        {
            doc = await PostPlainWriteAsync("/api/playlist/create", form, ct).ConfigureAwait(false);
        }
        else
        {
            try
            {
                // 加密通道同样要带 __csrf:payload 里填真实令牌而非空串,避免服务端 CSRF 校验失败
                var csrf = await EnsureCsrfAsync(ct).ConfigureAwait(false);
                var weapiPayload = new Dictionary<string, object?>
                {
                    ["name"] = name,
                    ["privacy"] = isPrivate ? "10" : "0",
                    ["type"] = "NORMAL",
                    ["description"] = "",
                    ["work"] = "",
                    ["csrf_token"] = csrf,
                };
                using var req = CreateWeapiRequest("weapi/playlist/create", weapiPayload, includeRealIp: true);
                doc = await PostJsonAsync(req, ct).ConfigureAwait(false);
            }
            catch (ApiException ex) when (ex.Code == BlockedCode)
            {
                _wafBlocked = true; // 本机加密写被静默丢弃,后续直接走明文
                doc = await PostPlainWriteAsync("/api/playlist/create", form, ct).ConfigureAwait(false);
            }
        }

        using (doc)
        {
            var code = doc.RootElement.TryGetProperty("code", out var c) ? c.GetInt32() : -1;
            if (code == 405)
                throw new ApiException("创建歌单失败:操作过于频繁,请稍后再试", code);
            if (code != 200)
                throw new ApiException(
                    TryMessage(doc.RootElement) is { } msg ? $"创建歌单失败:{msg}" : $"创建歌单失败(code={code})", code);
            // 明文响应 id 在顶层,加密响应里也可能嵌在 playlist 对象内
            var id = 0L;
            if (doc.RootElement.TryGetProperty("id", out var idEl) && idEl.TryGetInt64(out var v))
                id = v;
            else if (doc.RootElement.TryGetProperty("playlist", out var pl) &&
                     pl.TryGetProperty("id", out var plId) && plId.TryGetInt64(out var pv))
                id = pv;
            if (id == 0)
                throw new ApiException("创建歌单失败(响应缺少歌单 id)", -2);
            return new Playlist
            {
                Id = id,
                Name = name,
                Source = MusicSource.NetEase,
                CanAddTracks = true,
            };
        }
    }

    /// <summary>收藏/取消收藏歌单(需登录):t=1 收藏,t=2 取消。与创建歌单同走
    /// weapi→明文回落双通道(写操作明文通道同样要求 cookie 带 __csrf)。</summary>
    public async Task SubscribePlaylistAsync(long playlistId, bool subscribe = true, CancellationToken ct = default)
    {
        if (!IsLoggedIn)
            throw new ApiException("未登录,无法收藏歌单", -1);
        if (playlistId == 0)
            throw new ApiException("歌单 id 无效", -1);

        var t = subscribe ? "1" : "2";
        var form = new Dictionary<string, string> { ["t"] = t, ["id"] = playlistId.ToString() };

        JsonDocument doc;
        if (_wafBlocked)
        {
            doc = await PostPlainWriteAsync("/api/playlist/subscribe", form, ct).ConfigureAwait(false);
        }
        else
        {
            try
            {
                var csrf = await EnsureCsrfAsync(ct).ConfigureAwait(false);
                var weapiPayload = new Dictionary<string, object?>
                {
                    ["t"] = t,
                    ["id"] = playlistId.ToString(),
                    ["csrf_token"] = csrf,
                };
                using var req = CreateWeapiRequest("weapi/playlist/subscribe", weapiPayload, includeRealIp: true);
                doc = await PostJsonAsync(req, ct).ConfigureAwait(false);
            }
            catch (ApiException ex) when (ex.Code == BlockedCode)
            {
                doc = await PostPlainWriteAsync("/api/playlist/subscribe", form, ct).ConfigureAwait(false);
            }
        }

        using (doc)
        {
            var code = doc.RootElement.TryGetProperty("code", out var c) ? c.GetInt32() : -1;
            // 200 成功;501/502 = 已收藏/未收藏等幂等场景也按成功处理
            if (code != 200)
                throw new ApiException(
                    TryMessage(doc.RootElement) is { } msg ? $"收藏歌单失败:{msg}" : $"收藏歌单失败(code={code})", code);
        }
    }

    /// <summary>向当前账号拥有的网易云歌单追加单曲。参数同时带 tracks 与 trackIds，
    /// 与网易云 Web 客户端的 manipulate/tracks 契约兼容；加密通道被本机 WAF 丢弃时回落明文。</summary>
    public async Task AddSongToPlaylistAsync(Playlist playlist, Song song, CancellationToken ct = default)
    {
        if (!IsLoggedIn)
            throw new ApiException("网易云未登录,无法添加歌曲", -1);
        if (playlist.Source != MusicSource.NetEase || song.Source != MusicSource.NetEase ||
            playlist.Id == 0 || song.Id == 0)
            throw new ApiException("歌曲与歌单音源不匹配", -1);
        if (!playlist.CanAddTracks)
            throw new ApiException("不能向收藏的他人歌单添加歌曲", -1);

        var trackIds = $"[{song.Id}]";
        JsonDocument doc;
        if (_wafBlocked)
        {
            doc = await PostPlainWriteAsync("/api/playlist/manipulate/tracks",
                new Dictionary<string, string>
                {
                    ["op"] = "add",
                    ["pid"] = playlist.Id.ToString(),
                    ["id"] = song.Id.ToString(),
                    ["tracks"] = song.Id.ToString(),
                    ["trackIds"] = trackIds,
                    ["imme"] = "true",
                }, ct).ConfigureAwait(false);
        }
        else
        {
            try
            {
                var csrf = await EnsureCsrfAsync(ct).ConfigureAwait(false);
                var payload = new Dictionary<string, object?>
                {
                    ["op"] = "add",
                    ["pid"] = playlist.Id,
                    ["id"] = song.Id,
                    ["tracks"] = song.Id.ToString(),
                    ["trackIds"] = trackIds,
                    ["imme"] = "true",
                    ["csrf_token"] = csrf,
                };
                using var req = CreateWeapiRequest("weapi/playlist/manipulate/tracks", payload, includeRealIp: true);
                doc = await PostJsonAsync(req, ct).ConfigureAwait(false);
            }
            catch (ApiException ex) when (ex.Code == BlockedCode)
            {
                _wafBlocked = true;
                doc = await PostPlainWriteAsync("/api/playlist/manipulate/tracks",
                    new Dictionary<string, string>
                    {
                        ["op"] = "add",
                        ["pid"] = playlist.Id.ToString(),
                        ["id"] = song.Id.ToString(),
                        ["tracks"] = song.Id.ToString(),
                        ["trackIds"] = trackIds,
                        ["imme"] = "true",
                    }, ct).ConfigureAwait(false);
            }
        }

        using (doc)
        {
            var code = doc.RootElement.TryGetProperty("code", out var c) ? c.GetInt32() : -1;
            if (code == 502)
                throw new ApiException("歌曲已在该歌单中", code);
            if (code != 200)
                throw new ApiException(
                    TryMessage(doc.RootElement) is { } msg ? $"添加到歌单失败:{msg}" : $"添加到歌单失败(code={code})", code);
        }
    }

    /// <summary>从当前账号拥有的网易云歌单移除单曲(op=del),通道策略同加歌
    /// (weapi 优先,被本机 WAF 拦截回落明文)。服务端幂等:重复移除已不在列表的曲目仍返回 200。</summary>
    public async Task RemoveSongFromPlaylistAsync(Playlist playlist, Song song, CancellationToken ct = default)
    {
        if (!IsLoggedIn)
            throw new ApiException("网易云未登录,无法移除歌曲", -1);
        if (playlist.Source != MusicSource.NetEase || song.Source != MusicSource.NetEase ||
            playlist.Id == 0 || song.Id == 0)
            throw new ApiException("歌曲与歌单音源不匹配", -1);
        if (!playlist.CanAddTracks)
            throw new ApiException("不能从收藏的他人歌单移除歌曲", -1);

        var trackIds = $"[{song.Id}]";
        JsonDocument doc;
        if (_wafBlocked)
        {
            doc = await PostPlainWriteAsync("/api/playlist/manipulate/tracks",
                new Dictionary<string, string>
                {
                    ["op"] = "del",
                    ["pid"] = playlist.Id.ToString(),
                    ["trackIds"] = trackIds,
                    ["imme"] = "true",
                }, ct).ConfigureAwait(false);
        }
        else
        {
            try
            {
                var csrf = await EnsureCsrfAsync(ct).ConfigureAwait(false);
                var payload = new Dictionary<string, object?>
                {
                    ["op"] = "del",
                    ["pid"] = playlist.Id,
                    ["trackIds"] = trackIds,
                    ["imme"] = "true",
                    ["csrf_token"] = csrf,
                };
                using var req = CreateWeapiRequest("weapi/playlist/manipulate/tracks", payload, includeRealIp: true);
                doc = await PostJsonAsync(req, ct).ConfigureAwait(false);
            }
            catch (ApiException ex) when (ex.Code == BlockedCode)
            {
                _wafBlocked = true;
                doc = await PostPlainWriteAsync("/api/playlist/manipulate/tracks",
                    new Dictionary<string, string>
                    {
                        ["op"] = "del",
                        ["pid"] = playlist.Id.ToString(),
                        ["trackIds"] = trackIds,
                        ["imme"] = "true",
                    }, ct).ConfigureAwait(false);
            }
        }

        using (doc)
        {
            var code = doc.RootElement.TryGetProperty("code", out var c) ? c.GetInt32() : -1;
            if (code != 200)
                throw new ApiException(
                    TryMessage(doc.RootElement) is { } msg ? $"从歌单移除失败:{msg}" : $"从歌单移除失败(code={code})", code);
        }
    }

    /// <summary>删除歌单(IUserMusicApi):网易云用歌单 id。</summary>
    public Task DeletePlaylistAsync(Playlist playlist, CancellationToken ct = default)
        => DeletePlaylistAsync(playlist.Id, ct);

    /// <summary>删除自己创建的歌单(需登录):通道策略同创建(weapi 优先,被拦回落明文)。
    /// ⚠️ 参数名两边不同,是历史上删除一直失败的原因之一:
    /// 明文 /api/playlist/delete 只认 <c>pid</c>,传 <c>id</c> 恒返回 400「请求参数错误」(2026-08 实测);
    /// 加密 weapi 通道沿用社区通用的 <c>id</c>。两条路都要带 __csrf。</summary>
    public async Task DeletePlaylistAsync(long playlistId, CancellationToken ct = default)
    {
        if (!IsLoggedIn)
            throw new ApiException("未登录,无法删除歌单", -1);

        JsonDocument doc;
        if (_wafBlocked)
        {
            doc = await PostPlainWriteAsync("/api/playlist/delete",
                new Dictionary<string, string> { ["pid"] = playlistId.ToString() }, ct).ConfigureAwait(false);
        }
        else
        {
            try
            {
                var csrf = await EnsureCsrfAsync(ct).ConfigureAwait(false);
                var payload = new Dictionary<string, object?>
                {
                    ["id"] = playlistId,
                    ["csrf_token"] = csrf,
                };
                using var req = CreateWeapiRequest("weapi/playlist/delete", payload, includeRealIp: true);
                doc = await PostJsonAsync(req, ct).ConfigureAwait(false);
            }
            catch (ApiException ex) when (ex.Code == BlockedCode)
            {
                _wafBlocked = true;
                doc = await PostPlainWriteAsync("/api/playlist/delete",
                    new Dictionary<string, string> { ["pid"] = playlistId.ToString() }, ct).ConfigureAwait(false);
            }
        }

        using (doc)
        {
            var code = doc.RootElement.TryGetProperty("code", out var c) ? c.GetInt32() : -1;
            if (code != 200)
                throw new ApiException(
                    TryMessage(doc.RootElement) is { } msg ? $"删除歌单失败:{msg}" : $"删除歌单失败(code={code})", code);
        }
    }

    /// <summary>重命名自己创建的歌单(需登录):通道策略同创建/删除(weapi 优先,被拦回落明文)。
    /// ⚠️ 参数名两边都是 <c>id</c>(明文 /api/playlist/update/name 认 id,与删除接口的 pid 不同,
    /// 2026-08 实测,见 tmpandroid/ne_rename_probe.py);加密 weapi 通道同社区通用签名 {id, name}。
    /// 两条路都要带 __csrf。code 405=操作频繁。失败抛 ApiException。</summary>
    public async Task RenamePlaylistAsync(Playlist playlist, string newName, CancellationToken ct = default)
    {
        if (!IsLoggedIn)
            throw new ApiException("未登录,无法重命名歌单", -1);
        newName = newName.Trim();
        if (newName.Length == 0)
            throw new ApiException("歌单名不能为空", -1);

        JsonDocument doc;
        if (_wafBlocked)
        {
            doc = await PostPlainWriteAsync("/api/playlist/update/name",
                new Dictionary<string, string> { ["id"] = playlist.Id.ToString(), ["name"] = newName }, ct)
                .ConfigureAwait(false);
        }
        else
        {
            try
            {
                var csrf = await EnsureCsrfAsync(ct).ConfigureAwait(false);
                var payload = new Dictionary<string, object?>
                {
                    ["id"] = playlist.Id,
                    ["name"] = newName,
                    ["csrf_token"] = csrf,
                };
                using var req = CreateWeapiRequest("weapi/playlist/update/name", payload, includeRealIp: true);
                doc = await PostJsonAsync(req, ct).ConfigureAwait(false);
            }
            catch (ApiException ex) when (ex.Code == BlockedCode)
            {
                _wafBlocked = true;
                doc = await PostPlainWriteAsync("/api/playlist/update/name",
                    new Dictionary<string, string> { ["id"] = playlist.Id.ToString(), ["name"] = newName }, ct)
                    .ConfigureAwait(false);
            }
        }

        using (doc)
        {
            var code = doc.RootElement.TryGetProperty("code", out var c) ? c.GetInt32() : -1;
            if (code == 405)
                throw new ApiException("重命名歌单失败:操作过于频繁,请稍后再试", code);
            if (code != 200)
                throw new ApiException(
                    TryMessage(doc.RootElement) is { } msg ? $"重命名歌单失败:{msg}" : $"重命名歌单失败(code={code})", code);
        }
    }

    /// <summary>从错误响应里捞人读文案(message/msg),缺省 null。</summary>
    private static string? TryMessage(JsonElement root)
    {
        foreach (var name in new[] { "message", "msg" })
            if (root.TryGetProperty(name, out var m) && m.ValueKind == JsonValueKind.String &&
                m.GetString() is { Length: > 0 } s)
                return s;
        return null;
    }

    // ---------- 歌手 / 专辑详情(明文 GET) ----------

    /// <summary>歌手详情(姓名/头像)。明文 GET /api/artist/head/info/get。</summary>
    public async Task<ArtistDetailInfo> GetArtistAsync(long id, CancellationToken ct = default)
    {
        var resp = await GetJsonAsync($"{BaseUrl}/api/artist/head/info/get?id={id}", NetEaseJsonContext.Default.ArtistDetailResponse, ct).ConfigureAwait(false);
        var a = resp?.Data?.Artist;
        if (resp is null || resp.Code != 200 || a is null) throw new ApiException("获取歌手信息失败", resp?.Code ?? -1);
        return a;
    }

    /// <summary>歌手热门歌曲。</summary>
    public async Task<List<Song>> GetArtistSongsAsync(long id, int count = 30, CancellationToken ct = default)
    {
        var resp = await GetJsonAsync($"{BaseUrl}/api/artist/top/song?id={id}&limit={count}", NetEaseJsonContext.Default.ArtistTopSongsResponse, ct).ConfigureAwait(false);
        if (resp is null || resp.Code != 200 || resp.Songs is null) return new();
        return resp.Songs.Select(MapSearchSong).ToList();
    }

    /// <summary>歌手全量歌曲分页(/api/v1/artist/songs,limit/offset)。"查看更多"歌曲页流式加载用;
    /// 该接口回 legacy 结构(artists/album/duration),用 MapLegacySong 映射。more=false 或空页即无下一页。
    /// <paramref name="order"/> 非空时透传(关注歌手新歌用 <c>time</c>,按发行时间倒序)。</summary>
    public async Task<(IReadOnlyList<Song> Songs, int Total, bool More)> GetArtistSongPageAsync(
        long id, int limit, int offset, CancellationToken ct = default, string order = "")
    {
        var orderQuery = string.IsNullOrEmpty(order) ? "" : $"&order={Uri.EscapeDataString(order)}";
        var resp = await GetJsonAsync(
            $"{BaseUrl}/api/v1/artist/songs?id={id}&limit={limit}&offset={offset}{orderQuery}",
            NetEaseJsonContext.Default.ArtistSongsPageResponse, ct).ConfigureAwait(false);
        if (resp is null || resp.Code != 200 || resp.Songs is null)
            return (Array.Empty<Song>(), 0, false);
        var songs = resp.Songs.Select(MapLegacySong).ToList();
        return (songs, resp.Total, resp.More && songs.Count > 0);
    }

    /// <summary>收藏(关注)的歌手列表。/api/artist/sublist。
    /// ⚠ 必须带 <c>total=true</c>:漏掉这个参数时即使登录态有效也回 301(未登录),
    /// 曾被误判成"cookie 失效"。</summary>
    public async Task<List<ArtistSublistItem>> GetArtistSublistAsync(
        int limit = 200, int offset = 0, CancellationToken ct = default)
    {
        var resp = await GetJsonAsync(
            $"{BaseUrl}/api/artist/sublist?limit={limit}&offset={offset}&total=true",
            NetEaseJsonContext.Default.ArtistSublistResponse, ct).ConfigureAwait(false);
        if (resp is null || resp.Code != 200 || resp.Data is null) return new();
        return resp.Data;
    }

    /// <summary>当前账号是否已关注(收藏)该歌手:按 200 一页翻 sublist,命中即返回。
    /// 未登录 / 查询失败返回 false —— 按钮仍可点,真实结果由写接口给出,不假装关注成功。</summary>
    public async Task<bool> IsArtistFollowedAsync(long artistId, CancellationToken ct = default)
    {
        if (!IsLoggedIn || artistId == 0) return false;
        const int limit = 200;
        for (var offset = 0; offset < 2000; offset += limit)
        {
            var page = await GetArtistSublistAsync(limit, offset, ct).ConfigureAwait(false);
            foreach (var artist in page)
                if (artist.Id == artistId) return true;
            if (page.Count < limit) break;
        }
        return false;
    }

    /// <summary>关注/取消关注歌手。协议见 multiPlatformMusicApi/platforms/netease/module/artist_sub.js:
    /// 两个独立路径 /api/artist/sub 与 /api/artist/unsub,表单 artistId + artistIds='[id]'(不是 t=1/2)。
    /// 本机 WAF 会静默丢弃 weapi 加密写请求,与创建/收藏歌单一致直接走明文 form 写通道。</summary>
    public async Task SetArtistFollowedAsync(long artistId, bool follow, CancellationToken ct = default)
    {
        if (!IsLoggedIn) throw new ApiException("未登录,无法关注歌手", -1);
        if (artistId == 0) throw new ApiException("歌手 id 无效", -1);

        var form = new Dictionary<string, string>
        {
            ["artistId"] = artistId.ToString(),
            ["artistIds"] = $"[{artistId}]",
        };
        using var doc = await PostPlainWriteAsync(
            follow ? "/api/artist/sub" : "/api/artist/unsub", form, ct).ConfigureAwait(false);
        var code = doc.RootElement.TryGetProperty("code", out var c) ? c.GetInt32() : -1;
        if (code != 200)
            throw new ApiException(
                TryMessage(doc.RootElement) is { } msg ? $"关注歌手失败:{msg}" : $"关注歌手失败(code={code})", code);
    }

    /// <summary>歌手专辑单页(/api/artist/albums/{id},offset/limit)。more=true 时可继续翻页。</summary>
    public async Task<(IReadOnlyList<ArtistAlbumItem> Albums, bool More)> GetArtistAlbumPageAsync(
        long id, int limit, int offset, CancellationToken ct = default)
    {
        var resp = await GetJsonAsync(
            $"{BaseUrl}/api/artist/albums/{id}?offset={offset}&limit={limit}",
            NetEaseJsonContext.Default.ArtistAlbumsResponse, ct).ConfigureAwait(false);
        if (resp is null || resp.Code != 200 || resp.HotAlbums is null)
            return (Array.Empty<ArtistAlbumItem>(), false);
        return (resp.HotAlbums, resp.More && resp.HotAlbums.Count > 0);
    }

    /// <summary>歌手专辑列表(专辑/单曲/EP,按 Type 字符串区分)。明文 GET /api/artist/albums/{id},
    /// 单页约 30 条,响应 more=true 时按 offset 翻页拉全。老路径 /api/artist/album?id= 已废弃(恒返回 400)。</summary>
    public async Task<List<ArtistAlbumItem>> GetArtistAlbumsAsync(long id, int limit = 50, CancellationToken ct = default)
    {
        var all = new List<ArtistAlbumItem>();
        const int pageSize = 30;
        var offset = 0;
        while (all.Count < limit)
        {
            var take = Math.Min(pageSize, limit - all.Count);
            var (page, more) = await GetArtistAlbumPageAsync(id, take, offset, ct).ConfigureAwait(false);
            all.AddRange(page);
            if (!more || page.Count == 0) break; // 无更多或返回空,停止翻页
            offset += page.Count;
        }
        return all;
    }

    /// <summary>专辑详情:信息 + 全量曲目。</summary>
    public sealed record AlbumDetailResult(AlbumDetailInfo Info, IReadOnlyList<Song> Songs);

    public async Task<AlbumDetailResult> GetAlbumAsync(long id, CancellationToken ct = default)
    {
        var resp = await GetJsonAsync($"{BaseUrl}/api/v1/album/{id}", NetEaseJsonContext.Default.AlbumDetailResponse, ct).ConfigureAwait(false);
        if (resp is null || resp.Code != 200 || resp.Album is null) throw new ApiException("获取专辑信息失败", resp?.Code ?? -1);
        return new AlbumDetailResult(resp.Album, (resp.Songs ?? Enumerable.Empty<SearchSong>()).Select(MapSearchSong).ToList());
    }

    /// <summary>歌单详情 → 全量曲目。v6 接口返回全量 trackIds + 前段曲目,
    /// 缺的部分用明文 /api/song/detail 分批补齐。此前用 v1 playlist/detail 只回前 ~150 首,
    /// 导致大歌单(如“我喜欢的音乐”)曲目不全。</summary>
    public async Task<List<Song>> GetPlaylistDetailAsync(long id, CancellationToken ct = default)
    {
        var overview = await GetPlaylistTrackOverviewAsync(id, ct).ConfigureAwait(false);
        var byId = new Dictionary<long, Song>();
        foreach (var s in overview.PrefixTracks) byId[s.Id] = s;

        // 补齐 trackIds 里尚缺的完整曲目(分批明文 song/detail)
        const int batchSize = 100;
        var missing = overview.TrackIds.Where(id => !byId.ContainsKey(id)).ToList();
        for (var i = 0; i < missing.Count; i += batchSize)
        {
            var slice = missing.Skip(i).Take(batchSize).ToList();
            foreach (var s in await GetSongsByIdsAsync(slice, ct).ConfigureAwait(false))
                byId[s.Id] = s;
        }

        return overview.TrackIds.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
    }

    /// <summary>取歌单前 N 首曲目(推荐页预览用,避免拉全量 200+ 首)。
    /// v6 的 tracks 已含前段(匿名约 10 首),不足时从 trackIds 前 N 补齐 song/detail。</summary>
    public async Task<List<Song>> GetPlaylistTracksAsync(long id, int count, CancellationToken ct = default)
    {
        var url = $"{BaseUrl}/api/v6/playlist/detail?id={id}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyCommonHeaders(req, includeRealIp: false);
        using var doc = await PostJsonAsync(req, ct).ConfigureAwait(false);
        var resp = doc.RootElement.Deserialize<PlaylistDetailResponse>(NetEaseJsonContext.Default.PlaylistDetailResponse);
        var playlist = resp?.Playlist;
        if (resp is null || resp.Code != 200 || playlist is null)
            throw new ApiException("获取歌单详情失败", resp?.Code ?? -1);

        var songs = await MapListSongsAsync((playlist.Tracks ?? []).Take(count), resp.Privileges, ct).ConfigureAwait(false);
        if (songs.Count >= count) return songs;

        // 前段不足,从 trackIds 前 count 补齐
        var have = new HashSet<long>(songs.Select(s => s.Id));
        var missing = (playlist.TrackIds ?? Enumerable.Empty<TrackIdItem>())
            .Select(t => t.Id).Take(count).Where(id => !have.Contains(id)).ToList();
        if (missing.Count > 0)
            songs.AddRange(await GetSongDetailsAsync(missing, ct).ConfigureAwait(false));
        return songs.Take(count).ToList();
    }

    private async Task<List<Song>> GetSongDetailsAsync(List<long> ids, CancellationToken ct)
    {
        var songs = new List<Song>(ids.Count);
        foreach (var batch in ids.Chunk(100))
        {
            var response = await FetchSongDetailsAsync(batch, ct).ConfigureAwait(false);
            songs.AddRange(MapDetailSongs(response));
        }
        return songs;
    }

    private async Task<SongDetailResponse> FetchSongDetailsAsync(long[] ids, CancellationToken ct)
    {
        var c = $"[{string.Join(",", ids.Select(id => $"{{\"id\":{id}}}"))}]";
        var payload = new Dictionary<string, object?> { ["c"] = c, ["header"] = BuildEapiIdentityHeader() };
        try
        {
            using var request = CreateEapiRequest("/api/v3/song/detail", payload, includeRealIp: false, useInterfaceHost: true);
            return await ReadDetailsAsync(request).ConfigureAwait(false);
        }
        catch (ApiException ex) when (ex.Code != ThrottledCode) { }
        catch (HttpRequestException) when (!ct.IsCancellationRequested) { }

        // v3 的明文响应也携带独立的 privileges 数组。
        using var fallback = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/api/v3/song/detail?c={Uri.EscapeDataString(c)}");
        ApplyCommonHeaders(fallback, includeRealIp: false);
        return await ReadDetailsAsync(fallback).ConfigureAwait(false);

        async Task<SongDetailResponse> ReadDetailsAsync(HttpRequestMessage request)
        {
            using var doc = await PostJsonAsync(request, ct).ConfigureAwait(false);
            var response = doc.RootElement.Deserialize(NetEaseJsonContext.Default.SongDetailResponse);
            if (response is not { Code: 200, Songs: not null })
                throw new ApiException("获取歌曲详情失败", response?.Code ?? -1);
            return response;
        }
    }

    private static Dictionary<long, SongPrivilegeDto> IndexPrivileges(List<SongPrivilegeDto>? privileges)
    {
        var result = new Dictionary<long, SongPrivilegeDto>(privileges?.Count ?? 0);
        if (privileges is not null)
            foreach (var privilege in privileges)
                result[privilege.Id] = privilege;
        return result;
    }

    internal static List<Song> MapDetailSongs(SongDetailResponse response)
    {
        var rights = IndexPrivileges(response.Privileges);
        return (response.Songs ?? []).Select(s => MapDetailSong(s, rights.GetValueOrDefault(s.Id) ?? s.Privilege)).ToList();
    }

    private async Task<List<Song>> MapListSongsAsync(IEnumerable<SearchSong> tracks,
        List<SongPrivilegeDto>? privileges, CancellationToken ct)
    {
        var items = tracks.ToList();
        var rights = IndexPrivileges(privileges);
        // 网页接口可能省略权益，也可能给账号有权播放的付费歌曲返回负状态。
        // 只补这部分曲目的详情，保留搜索结果的别名、顺序等展示信息。
        var pending = new HashSet<long>();
        foreach (var song in items)
        {
            var privilege = rights.GetValueOrDefault(song.Id) ?? song.Privilege;
            if (privilege is null || privilege.St == -1 || (privilege.St == 0 && privilege.Pl == 0 && !privilege.IsCloudSong))
                pending.Add(song.Id);
            else if (song.Fee != 0 && IsCopyrightUnavailable(privilege))
            {
                rights[song.Id] = privilege with { St = -1 };
                pending.Add(song.Id);
            }
        }
        foreach (var batch in pending.Chunk(100))
        {
            try
            {
                var detail = await FetchSongDetailsAsync(batch, ct).ConfigureAwait(false);
                var confirmed = IndexPrivileges(detail.Privileges);
                foreach (var s in detail.Songs ?? [])
                    if ((confirmed.GetValueOrDefault(s.Id) ?? s.Privilege) is { } privilege)
                        rights[s.Id] = privilege;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested &&
                ex is ApiException or HttpRequestException or TaskCanceledException or JsonException)
            {
                break;
            }
        }
        return items.Select(s => MapSearchSong(s, rights.GetValueOrDefault(s.Id) ?? s.Privilege)).ToList();
    }

    // ---------- 首页推荐(明文 GET,匿名可用) ----------

    /// <summary>推荐歌单(personalized/playlist)。</summary>
    public async Task<List<RecommendItem>> GetPersonalizedPlaylistsAsync(int limit = 6, CancellationToken ct = default)
    {
        var resp = await GetJsonAsync($"{BaseUrl}/api/personalized/playlist?limit={limit}", NetEaseJsonContext.Default.RecommendListResponse, ct).ConfigureAwait(false);
        if (resp is null || resp.Code != 200 || resp.Result is null)
            throw new ApiException("获取推荐歌单失败", resp?.Code ?? -1);
        return resp.Result.Select(MapPlaylistCard).ToList();
    }

    /// <summary>猜你喜欢 / 新歌推荐(personalized/newsong)。</summary>
    public async Task<List<RecommendItem>> GetNewSongsAsync(int limit = 6, CancellationToken ct = default)
    {
        var resp = await GetJsonAsync($"{BaseUrl}/api/personalized/newsong?limit={limit}", NetEaseJsonContext.Default.RecommendListResponse, ct).ConfigureAwait(false);
        if (resp is null || resp.Code != 200 || resp.Result is null)
            throw new ApiException("获取新歌推荐失败", resp?.Code ?? -1);
        return resp.Result.Select(MapSongCard).ToList();
    }

    /// <summary>常用官方榜的前置顺序(飙升/新歌/热歌/原创/说唱/电音/ACG)。接口按自家顺序下发 65 个榜,
    /// 直接取前 N 会夹带车友榜/联名榜;这里先按偏好取,不足再用接口顺序补齐。</summary>
    private static readonly long[] PreferredToplistIds =
        [19723756, 3779629, 3778678, 2884035, 991319590, 1978921795, 71385702];

    /// <summary>官方榜单(明文 GET /api/toplist/detail,匿名可用)。榜单本质是官方歌单,
    /// Id 可直接交给歌单页打开;返回顺序:偏好榜在前,其余按接口顺序。</summary>
    public async Task<List<ToplistItem>> GetToplistsAsync(int limit = 6, CancellationToken ct = default)
    {
        var resp = await GetJsonAsync($"{BaseUrl}/api/toplist/detail", NetEaseJsonContext.Default.ToplistDetailResponse, ct).ConfigureAwait(false);
        if (resp is null || resp.Code != 200 || resp.List is null)
            throw new ApiException("获取榜单失败", resp?.Code ?? -1);

        var byId = resp.List.GroupBy(t => t.Id).ToDictionary(g => g.Key, g => g.First());
        var picked = new List<ToplistDto>(limit);
        foreach (var id in PreferredToplistIds)
            if (picked.Count < limit && byId.TryGetValue(id, out var preferred))
                picked.Add(preferred);
        foreach (var item in resp.List)
        {
            if (picked.Count >= limit) break;
            if (!picked.Contains(item)) picked.Add(item);
        }
        return picked
            .Select(t => new ToplistItem(t.Id, t.Name, t.CoverImgUrl, t.UpdateFrequency,
                t.TrackCount, t.PlayCount, MusicSource.NetEase) { Description = t.Description })
            .ToList();
    }

    /// <summary>每日推荐(需登录;未登录接口返回 code 301 → 空列表,由调用方隐藏该区块)。</summary>
    public async Task<List<RecommendItem>> GetDailyRecommendAsync(CancellationToken ct = default)
    {
        var resp = await GetJsonAsync($"{BaseUrl}/api/v1/discovery/recommend/resource", NetEaseJsonContext.Default.RecommendResourceResponse, ct).ConfigureAwait(false);
        if (resp?.Code == 301) return new();
        if (resp is null || resp.Code != 200 || resp.Recommend is null)
            throw new ApiException("获取每日推荐歌单失败", resp?.Code ?? -1);
        return resp.Recommend.Select(MapPlaylistCard).ToList();
    }

    /// <summary>每日歌曲推荐(需登录;匿名或被风控时返回空,由调用方隐藏该区块)。
    /// 明文 GET 试拉,失败/空由调用方兜底为每日推荐歌单卡片。</summary>
    public async Task<List<Song>> GetDailyRecommendSongsAsync(CancellationToken ct = default)
    {
        var url = $"{BaseUrl}/api/v3/discovery/recommend/songs?csrf_token=";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyCommonHeaders(req, includeRealIp: false);
        using var doc = await PostJsonAsync(req, ct).ConfigureAwait(false);
        var resp = doc.RootElement.Deserialize(NetEaseJsonContext.Default.DailySongsResponse);
        return resp?.Data?.DailySongs?.Select(MapSearchSong).ToList() ?? new List<Song>();
    }

    private static RecommendItem MapPlaylistCard(RecommendItemDto d)
    {
        var subtitle = string.IsNullOrEmpty(d.Copywriter) ? FormatPlayCount(d.PlayCount) : d.Copywriter;
        return new RecommendItem(d.Id, d.Name, subtitle, d.PicUrl, (long)d.PlayCount, d.TrackCount,
            Services.MusicSource.NetEase, d.Creator?.Nickname ?? "", d.Creator?.UserId ?? 0);
    }

    private static RecommendItem MapSongCard(RecommendItemDto d)
    {
        var name = d.Song?.Name is { Length: > 0 } n ? n : d.Name;
        var artists = d.Song?.Artists is { Count: > 0 } ? string.Join("/", d.Song.Artists.Select(a => a.Name)) : "";
        return new RecommendItem(d.Id, name, artists, d.PicUrl);
    }

    /// <summary>播放量格式化(1.2亿播放 / 23.4万播放 / 999播放)。卡片角标与副标题共用。</summary>
    public static string FormatPlayCount(double count)
    {
        if (count >= 1e8) return $"{count / 1e8:0.#}亿播放";
        if (count >= 1e4) return $"{count / 1e4:0.#}万播放";
        return $"{count:0}播放";
    }

    private async Task<T?> GetJsonAsync<T>(string url, JsonTypeInfo<T> typeInfo, CancellationToken ct) where T : class
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyCommonHeaders(req, includeRealIp: false);
        using var doc = await PostJsonAsync(req, ct).ConfigureAwait(false);
        return doc.RootElement.Deserialize(typeInfo);
    }


    private HttpRequestMessage CreateWeapiRequest(string apiPath, IReadOnlyDictionary<string, object?> payload, bool includeRealIp)
    {
        var (params_, encSecKey) = _crypto.EncryptWeapi(payload);
        var req = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/{apiPath}?csrf_token=");
        ApplyCommonHeaders(req, includeRealIp);
        req.Content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("params", params_),
            new KeyValuePair<string, string>("encSecKey", encSecKey),
        });
        return req;
    }

    private HttpRequestMessage CreateEapiRequest(string apiUrlPath, IReadOnlyDictionary<string, object?> payload,
        bool includeRealIp, bool useInterfaceHost = false)
    {
        var params_ = _crypto.EncryptEapi(apiUrlPath, payload);
        // 明文里的 url 保留 /api/...;实际 HTTP 请求打到 /eapi/...
        var httpPath = apiUrlPath.StartsWith("/api/", StringComparison.Ordinal)
            ? "/eapi/" + apiUrlPath["/api/".Length..]
            : apiUrlPath;
        var baseUrl = useInterfaceHost ? InterfaceBaseUrl : BaseUrl;
        var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + httpPath);
        ApplyCommonHeaders(req, includeRealIp);
        req.Content = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("params", params_),
        ]);
        return req;
    }

    private void ApplyCommonHeaders(HttpRequestMessage req, bool includeRealIp)
    {
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        req.Headers.Referrer = new Uri("https://music.163.com");
        if (includeRealIp)
            req.Headers.TryAddWithoutValidation("X-Real-IP", _ipPool.Next());
    }

    private async Task<JsonDocument> PostJsonAsync(HttpRequestMessage req, CancellationToken ct, HttpClient? http = null)
    {
        using var resp = await (http ?? _http).SendAsync(req, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(resp, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(body))
            throw new ApiException("响应为空(加密通道被风控拦截)", BlockedCode);
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw new ApiException("响应不是有效 JSON", -2);
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        if (resp.IsSuccessStatusCode) return;
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        throw new ApiException($"请求失败 HTTP {(int)resp.StatusCode}: {body}", (int)resp.StatusCode);
    }

    private void RestoreCookies()
    {
        var storeChanged = false;
        if (_cookie.MusicU is { Length: > 0 } u)
        {
            if (!TryAddCookie("MUSIC_U", u))
            {
                // 历史版本可能把整段 QQ Cookie 串进 MusicU。损坏值不能阻止应用启动；
                // 只清网易云槽及其绑定的 CSRF，QQCookieRaw 保持不变。
                _cookie.MusicU = null;
                _cookie.Csrf = null;
                storeChanged = true;
            }
        }
        if (_cookie.AnonymousMusicA is { Length: > 0 } a && _cookie.AnonymousExpiresUtc > DateTime.UtcNow)
        {
            if (!TryAddCookie("MUSIC_A", a))
            {
                _cookie.AnonymousMusicA = null;
                _cookie.AnonymousExpiresUtc = DateTime.MinValue;
                storeChanged = true;
            }
        }
        if (_cookie.Csrf is { Length: > 0 } c)
        {
            if (!TryAddCookie("__csrf", c))
            {
                _cookie.Csrf = null;
                storeChanged = true;
            }
        }
        if (storeChanged) _cookie.Save();
    }

    private void AddCookie(string name, string value)
    {
        if (!TryAddCookie(name, value))
            throw new ApiException($"{name} Cookie 格式无效", -1);
    }

    private bool TryAddCookie(string name, string value)
    {
        if (!IsValidStoredCookieValue(value)) return false;
        try
        {
            _cookieContainer.Add(new Uri(BaseUrl), new Cookie(name, value) { Path = "/" });
            return true;
        }
        catch (CookieException)
        {
            return false;
        }
    }

    private static bool LooksLikeCookieHeader(string value)
        => value.Contains(';')
           || value.Contains("qqmusic_key=", StringComparison.OrdinalIgnoreCase)
           || value.Contains("qm_keyst=", StringComparison.OrdinalIgnoreCase);

    private static bool IsValidStoredCookieValue(string value)
        => !string.IsNullOrWhiteSpace(value)
           && value.IndexOfAny([';', '\r', '\n', '\0']) < 0;

    private static string Truncate(string s, int max)
        => s.Length <= max ? s : s[..max] + "...";

    private static Song MapLegacySong(LegacySearchSong s) => new()
    {
        Id = s.Id,
        Name = s.Name ?? "",
        Artist = s.Artists is { Count: > 0 } ? string.Join("/", s.Artists.Select(a => a.Name)) : "",
        Album = s.Album?.Name ?? "",
        // 发行日期在 album.publishTime(毫秒)。关注歌手新歌按它筛时间窗口,
        // 缺了就只能靠服务端顺序,不可靠 —— 该字段原本漏映射(歌手页用不到)。
        PublishDate = s.Album?.PublishTimeMs > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(s.Album.PublishTimeMs).UtcDateTime.ToString("yyyy-MM-dd")
            : "",
        CoverUrl = s.Album?.PicUrl ?? "",
        DurationMs = s.Duration,
        Fee = s.Fee,
        IsPurchased = GetPurchasedStatus(s.Privilege),
        IsNoCopyright = IsCopyrightUnavailable(s.Privilege),
        ArtistIds = s.Artists is { Count: > 0 } ? s.Artists.Select(a => a.Id).ToList() : new List<long>(),
        ArtistNames = s.Artists is { Count: > 0 } ? s.Artists.Select(a => a.Name).ToList() : new List<string>(),
        AlbumId = s.Album?.Id ?? 0,
    };

    private static Song MapSearchSong(SearchSong s) => MapSearchSong(s, s.Privilege);

    private static Song MapSearchSong(SearchSong s, SongPrivilegeDto? privilege) => new()
    {
        AvailableQualityLevels = SongQualityMetadata.NetEase(s.StandardQuality, s.HighQuality, s.LosslessQuality, s.HiResQuality),
        Id = s.Id,
        Name = s.Name ?? "",
        Artist = s.Artists is { Count: > 0 } ? string.Join("/", s.Artists.Select(a => a.Name)) : "",
        Album = s.Album?.Name ?? "",
        Subtitle = s.Aliases is { Count: > 0 } ? string.Join(" / ", s.Aliases) : "",
        PublishDate = s.PublishTimeMs > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(s.PublishTimeMs).UtcDateTime.ToString("yyyy-MM-dd")
            : "",
        CoverUrl = s.Album?.PicUrl ?? "",
        DurationMs = s.DurationMs,
        Fee = s.Fee,
        IsPurchased = GetPurchasedStatus(privilege),
        IsNoCopyright = IsCopyrightUnavailable(privilege),
        ArtistIds = s.Artists is { Count: > 0 } ? s.Artists.Select(a => a.Id).ToList() : new List<long>(),
        ArtistNames = s.Artists is { Count: > 0 } ? s.Artists.Select(a => a.Name).ToList() : new List<string>(),
        AlbumId = s.Album?.Id ?? 0,
    };

    private static Song MapDetailSong(SongDetailItem s, SongPrivilegeDto? privilege)
    {
        var artists = s.ShortArtists ?? s.Artists;
        var album = s.ShortAlbum ?? s.Album;
        return new Song
        {
            AvailableQualityLevels = SongQualityMetadata.NetEase(s.StandardQuality, s.HighQuality, s.LosslessQuality, s.HiResQuality),
            Id = s.Id,
            Name = s.Name ?? "",
            Artist = artists is null ? "" : string.Join("/", artists.Select(a => a.Name)),
            Album = album?.Name ?? "",
            CoverUrl = album?.PicUrl ?? "",
            DurationMs = s.DurationMs,
            Fee = s.Fee,
            IsPurchased = GetPurchasedStatus(privilege),
            IsNoCopyright = IsCopyrightUnavailable(privilege),
            ArtistIds = artists?.Select(a => a.Id).ToList() ?? [],
            ArtistNames = artists?.Select(a => a.Name).ToList() ?? [],
            AlbumId = album?.Id ?? 0,
        };
    }

    /// <summary>网易云只有 st=-200 表示明确无版权；-1 等状态在搜索接口中可能与
    /// 歌曲详情矛盾，不能据此阻止用户请求实际播放地址。</summary>
    internal static bool IsCopyrightUnavailable(SongPrivilegeDto? privilege)
        => privilege is { St: -200, IsCloudSong: false };

    /// <summary>payed=3/5 表示已购；privilege 缺失时保留未知，避免把旧缓存或精简接口误判为未购。</summary>
    internal static bool? GetPurchasedStatus(SongPrivilegeDto? privilege)
        => privilege is null ? null : privilege.PurchaseStatus is 3 or 5;
}
