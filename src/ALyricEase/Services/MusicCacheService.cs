using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ALyricEase.Models;
using ALyricEase.Models.Dtos;
using ALyricEase.Services.Network;

namespace ALyricEase.Services;

/// <summary>
/// 统一媒体磁盘缓存：音乐、封面、原文歌词和翻译共享容量上限与 LRU 淘汰。
/// 每首歌只长期保留最高已缓存音质；高音质缓存可以满足较低音质播放请求。
/// </summary>
public sealed class MusicCacheService
{
    public const int DefaultMaximumSizeMb = 1024;
    public const int MinimumAllowedSizeMb = 128;
    public const int MaximumAllowedSizeMb = 10240;

    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
        "(KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
    private const string OfflineIndexFileName = "offline-index.json";

    // 音频流同样走用户设置的代理:恒定实例,改设置后新连接即时切换。
    private static readonly HttpClient SharedHttp = new(new HttpClientHandler { Proxy = NetworkProxy.Instance })
    {
        Timeout = TimeSpan.FromMinutes(10),
    };

    private readonly string _cacheDirectory;
    private readonly HttpClient _http;
    // 只服务**变更**缓存的操作:写入/替换/删除/容量裁剪,以及申请播放租约(它要按钉表挑文件)。
    // ⚠️ 读操作一律不加这把锁:裁剪要 stat + 排序整个目录(真实用户上万文件,单次实测 ~200ms 起、
    // 有报告到 550ms),而每次封面落盘的 EnsureSpaceFor 也要扫同一遍 —— 读若排在这把锁上,
    // 就变成"卡不卡取决于当时有没有写撞上来",即用户说的偶发卡顿。
    // 代价是读要与并发删除竞争,统一按"当没缓存/当没读到"处理(缓存本来就允许 miss)。
    // 回归探针:`--cache-read-gate`(裁剪占锁期间量每个读路径的耗时)。
    private readonly SemaphoreSlim _mutationGate = new(1, 1);
    private readonly SemaphoreSlim _downloadGate = new(2, 2);
    private readonly object _pinGate = new();
    private readonly Dictionary<string, int> _pinCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _deleteWhenReleased = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, AudioCacheDownload> _downloads = new(StringComparer.Ordinal);
    // 一次性页面快照的内存副本(纯数据,不含视觉树/ViewModel)。快照 key 是每次捕获时新生成的 GUID,
    // 只存在进程内的导航历史里 —— 也就是说它天生只服务当前进程,落盘没有任何额外收益。
    // 所以这里只留内存:读取是同步的,返回时不等待任何 I/O(旧实现还会派发一次延迟落盘,已移除)。
    private readonly SnapshotMemoryCache<PlaylistPageCacheData> _playlistSnapshots = new(MaxInMemorySnapshots);
    private readonly SnapshotMemoryCache<DetailPageCacheData> _detailSnapshots = new(MaxInMemorySnapshots);
    // 容量要覆盖"返回栈的常见深度":返回是 LIFO 的,不够大时深层返回取不到快照、只能回退常规加载。
    // 导航历史上限 50,这里取 32 —— 单页 600 首的纯数据约 131KB,32 页合计约 4MB/类,
    // 换来的是淘汰几乎不发生(旧值 8 会让第 9 层往后的返回全部落空)。
    internal const int MaxInMemorySnapshots = 32;
    // 容量裁剪要 stat + 排序整个缓存目录(真实用户可达上万文件,实测一次空跑也要 550ms),
    // 所以同一条路径按时间窗口节流;需要立即生效的调用(改缓存上限)传 force。
    private const int TrimIntervalMs = 5000;
    private long _lastTrimAt;
    private int _maximumSizeMb;
    private int _clearGeneration;

    // 缓存目录当前字节数的**工作副本**(-1 = 尚未校准)。
    //
    // 为什么需要它:每次写入的 EnsureSpaceFor 都要先知道"目录现在有多大",而唯一的算法是
    // 枚举整个目录 + 给每个文件建 FileInfo + 按 LastWriteTimeUtc 排序。真实用户缓存有一万三千
    // 余个文件,实测**每写一张 40KB 封面要 550ms**(50 文件目录只要 4.4ms,放大约 125 倍),
    // 而这条路径全程持 _mutationGate ⇒ 并发的封面下载被串行化:歌单页快速滚到底时封面出得
    // 极慢、后台线程 CPU 恒定占用(用户报告"图片加载特别慢,CPU 一直 10% 左右")。
    // 见探针 --cache-write-cost。
    //
    // 因此写路径改成:只要"工作副本 + 本次写入"仍在上限内就**直接放行**,不再枚举目录。
    // 偏差是单向可容忍的 —— 工作副本偏小最多让缓存短暂略超上限(下一次真实扫描立刻纠正),
    // 偏大只会多跑一次扫描;两种偏差都由任何一次真实扫描(裁剪/清空/读取容量/改上限)重置。
    // ⚠️ 新增任何"直接写/删缓存目录文件"的代码都必须同步它,否则偏差会累积。
    private long _knownCacheBytes = -1;
    private long _evictionScanCount;
    private MusicCacheIndexFile _offlineIndex;

    // ---- 档位上限记忆 ----
    // 每首歌"服务端最多只肯给到哪一档"的探测结果,落成 q-{songKey}.probe(内容 `level|过期Unix秒`)。
    //
    // 为什么不能从音频文件名反推:缓存里的 -03 只说明"曾经下到过 320k",
    // 用户当时把设置放在 HQ,请求的就是 320k,缓存自然只有 320k —— 而服务端可能给无损。
    // 所以只有观察到"请求更高档、返回更低档"才算上限证据(见 NoteServedQualityCeiling)。
    //
    // 收益:设置 Hi-Res 而歌只有 320k 时,原本每次播放都要 hires→lossless→exhigh 串行问三遍
    // (本机实测 500-900ms),有记忆后直接按 320k 请求,通常一次命中本地缓存、零请求起播。
    private const string QualityCeilingFilePrefix = "q-";
    private const int QualityCeilingTtlDays = 7;
    private readonly ConcurrentDictionary<string, QualityCeiling> _qualityCeilings =
        new(StringComparer.Ordinal);

    /// <summary>已探测到的服务端档位上限。Level 为空串表示"查过但没有"(负缓存,避免反复读盘)。</summary>
    private readonly record struct QualityCeiling(string Level, int Rank, long ExpiresUnix);

    public MusicCacheService(AppStateStore state)
        : this(state.MusicCacheMaximumSizeMb, GetDefaultCacheDirectory(), SharedHttp)
    {
    }

    internal MusicCacheService(int maximumSizeMb, string cacheDirectory, HttpClient http)
    {
        _maximumSizeMb = NormalizeMaximumSizeMb(maximumSizeMb);
        _cacheDirectory = cacheDirectory;
        _http = http;
        Directory.CreateDirectory(_cacheDirectory);
        DeleteStaleTemporaryFiles();
        DeleteLegacyPageSnapshotFiles();
        _offlineIndex = LoadOfflineIndex();
        MigrateInlinePlaylistTracks();
        _ = TrimToLimitAsync();
    }

    public int MaximumSizeMb => Volatile.Read(ref _maximumSizeMb);

    internal long EvictionScanCount => Interlocked.Read(ref _evictionScanCount);

    public static int NormalizeMaximumSizeMb(int value) =>
        Math.Clamp(value, MinimumAllowedSizeMb, MaximumAllowedSizeMb);

    /// <summary>取得满足请求音质的本地音乐；更高音质也可直接满足较低音质请求。</summary>
    public MusicCacheLease? TryAcquire(Song song, string requestedQuality)
        => TryAcquire(song, GetQualityRank(song.Source, requestedQuality));

    /// <summary>下载必须匹配用户选择的档位，不能以更高档位替代。</summary>
    public MusicCacheLease? TryAcquireForDownload(Song song, string requestedQuality)
        => TryAcquire(song, GetQualityRank(song.Source, requestedQuality), exactRank: true);

    /// <summary>取得本地最高可用音质，不要求满足当前在线音质偏好；供断网回退使用。</summary>
    public MusicCacheLease? TryAcquireBestAvailable(Song song) => TryAcquire(song, minimumRank: 0);

    /// <summary>只检查歌曲是否存在任意完整音频缓存，不创建播放租约。</summary>
    public bool IsAudioCached(Song song) => GetAudioCacheAvailability([song])[0];

    // ---- 档位上限记忆(读) ----

    /// <summary>这首歌上次被服务端明确降到的档位;null = 没有记忆/已过期/从未被降级过。
    /// 只在服务端主动降档时才有值,所以可以直接当作本次请求的档位上限。</summary>
    public string? GetServedQualityCeiling(Song song)
    {
        var ceiling = ReadServedQualityCeiling(song);
        return ceiling.Level.Length == 0 ? null : ceiling.Level;
    }

    /// <summary>把请求档位夹到已知上限:没有记忆、或记忆档位不低于请求档位时原样返回。</summary>
    public string ClampToServedQualityCeiling(Song song, string requestedLevel)
    {
        var ceiling = ReadServedQualityCeiling(song);
        if (ceiling.Level.Length == 0) return requestedLevel;
        return GetQualityRank(song.Source, requestedLevel) <= ceiling.Rank
            ? requestedLevel
            : ceiling.Level;
    }

    /// <summary>读磁盘 + 负缓存。命中的结果进内存,同一首歌一个进程只读一次盘。
    /// 内存条目也带过期时间:进程跑过 7 天不重启时,过期的记忆同样要自然失效。</summary>
    private QualityCeiling ReadServedQualityCeiling(Song song)
    {
        var songKey = BuildSongKey(song);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (_qualityCeilings.TryGetValue(songKey, out var cached))
            return cached.ExpiresUnix > now ? cached : new QualityCeiling("", 0, 0);

        var ceiling = new QualityCeiling("", 0, 0);
        try
        {
            var path = Path.Combine(_cacheDirectory, QualityCeilingFilePrefix + songKey + ".probe");
            if (File.Exists(path)
                && TryParseQualityCeiling(File.ReadAllText(path), out var level, out var expires)
                && expires > now)
                ceiling = new QualityCeiling(level, GetQualityRank(song.Source, level), expires);
        }
        catch
        {
            // 记忆读失败按"没有"处理:只影响这次起播快慢,不影响能不能播。
        }

        _qualityCeilings[songKey] = ceiling;
        return ceiling;
    }

    /// <summary>解析 `level|expiresUnix`。容忍缺时间戳的旧值(按已过期处理,下次播放重新探测)。</summary>
    private static bool TryParseQualityCeiling(string text, out string level, out long expiresUnix)
    {
        level = "";
        expiresUnix = 0;
        text = text.Trim();
        if (text.Length == 0) return false;
        var separator = text.LastIndexOf('|');
        level = (separator > 0 ? text[..separator] : text).Trim();
        if (level.Length == 0) return false;
        return separator > 0
               && long.TryParse(text[(separator + 1)..], NumberStyles.Integer,
                   CultureInfo.InvariantCulture, out expiresUnix);
    }

    /// <summary>记账。**只有"请求更高档、服务端给了更低档"才写** —— 那是上限的唯一硬证据。
    /// 请求档 == 返回档时什么都证明不了(可能还有更高档),写下去会让用户调高设置也提不上去。
    /// 返回 true = 这次真的记下了新上限(调用方据此打一次可见日志,别让自动降档变成静默行为)。</summary>
    internal bool NoteServedQualityCeiling(Song song, string requestedLevel, string servedLevel)
    {
        if (string.IsNullOrWhiteSpace(servedLevel)) return false;
        var requestedRank = GetQualityRank(song.Source, requestedLevel);
        var servedRank = GetQualityRank(song.Source, servedLevel);
        if (servedRank <= 0 || requestedRank <= servedRank) return false;

        var songKey = BuildSongKey(song);
        var expires = DateTimeOffset.UtcNow.AddDays(QualityCeilingTtlDays).ToUnixTimeSeconds();
        if (_qualityCeilings.TryGetValue(songKey, out var known)
            && known.Rank == servedRank
            && known.ExpiresUnix > DateTimeOffset.UtcNow.ToUnixTimeSeconds() + QualityCeilingTtlDays * 86400L / 2)
            return false; // 同一档位、没过半程:不必重写盘,也不必重复打日志

        var ceiling = new QualityCeiling(servedLevel, servedRank, expires);
        _qualityCeilings[songKey] = ceiling;
        _ = WriteServedQualityCeilingAsync(songKey, ceiling);
        return true;
    }

    /// <summary>清掉全部档位记忆。登录态变化(换号/登出)必须调:权益按账号算,
    /// 把 SVIP 的档位带到免费账号上会让人以为降级卡死了。</summary>
    public void ClearServedQualityCeilings()
    {
        _qualityCeilings.Clear();
        try
        {
            foreach (var path in Directory.EnumerateFiles(
                         _cacheDirectory, QualityCeilingFilePrefix + "*.probe"))
                DeleteTracked(path);
        }
        catch
        {
            // 删不掉也不影响正确性:下次读会按 TTL/账号重新探测覆盖。
        }
    }

    private async Task WriteServedQualityCeilingAsync(string songKey, QualityCeiling ceiling)
    {
        var fileName = QualityCeilingFilePrefix + songKey + ".probe";
        var payload = Encoding.UTF8.GetBytes(string.Format(
            CultureInfo.InvariantCulture,
            "{0}|{1}",
            ceiling.Level,
            ceiling.ExpiresUnix));
        var generation = Volatile.Read(ref _clearGeneration);
        try
        {
            await _mutationGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (generation != Volatile.Read(ref _clearGeneration)) return;
                Directory.CreateDirectory(_cacheDirectory);
                var path = Path.Combine(_cacheDirectory, fileName);
                // ⚠ 不能走 StoreBytesAsync:它对已存在的文件只 touch mtime 不覆盖内容,
                // 档位变了会写成旧的(而且它会被 EnsureSpaceFor 当成新文件重复计字节)。
                var previous = TryGetLength(path);
                await File.WriteAllBytesAsync(path, payload).ConfigureAwait(false);
                AddKnownCacheBytes(payload.LongLength - previous);
            }
            finally
            {
                _mutationGate.Release();
            }
        }
        catch
        {
            // 记忆写不进去只影响下次起播快慢,不能影响本次播放
        }
    }

    /// <summary>借容量裁剪已经枚举好的目录列表,顺手删掉过期的记忆文件。
    /// 单独再扫一遍目录在上万文件的缓存上要几百毫秒,这里零额外 I/O。
    ///
    /// ⚠ 判据只能是 TTL,**不能**是"有没有对应的音频文件":记忆的价值场景之一正是
    /// "歌没缓存过、但已知上限",按音频存在与否删会让这种记忆写下就消失(探针实测过)。
    /// 数量上限由 TTL 兜住 —— 每条 72 字节,十万首也才 7MB。返回释放的字节数。</summary>
    private long PruneExpiredQualityCeilings(IReadOnlyList<FileInfo> files)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long released = 0;
        foreach (var file in files)
        {
            var name = file.Name;
            if (name.Length != QualityCeilingFilePrefix.Length + 64 + ".probe".Length
                || !name.StartsWith(QualityCeilingFilePrefix, StringComparison.Ordinal)
                || !name.EndsWith(".probe", StringComparison.Ordinal))
                continue;
            try
            {
                if (TryParseQualityCeiling(File.ReadAllText(file.FullName), out _, out var expires)
                    && expires > now)
                {
                    continue;
                }
            }
            catch
            {
                // 读不出来(被占用/权限)就留着,下次裁剪再试
                continue;
            }

            if (DeleteTracked(file.FullName)) released += file.Length;
        }
        return released;
    }

    /// <summary>一次目录扫描返回整批歌曲的缓存状态，避免离线大歌单逐行枚举目录。
    /// 只读,不占 <see cref="_mutationGate"/>:读了它做不了任何分配/淘汰决定(唯一用处是
    /// 标记"这行能不能离线播"),没必要排在写入与裁剪后面 —— 那样会偶发等上百毫秒。
    /// 与并发裁剪竞争时最坏是少报几首(少报 = 不标可离线播,下次刷新即恢复)。</summary>
    public IReadOnlyList<bool> GetAudioCacheAvailability(IReadOnlyList<Song> songs)
    {
        try
        {
            var cachedKeys = new HashSet<string>(StringComparer.Ordinal);
            if (Directory.Exists(_cacheDirectory))
            {
                foreach (var path in Directory.EnumerateFiles(_cacheDirectory, "a-*"))
                {
                    if (path.EndsWith(".part", StringComparison.OrdinalIgnoreCase)) continue;
                    var name = Path.GetFileName(path);
                    // a- + 64 位 SHA256 + - + 2 位音质等级 + 扩展名
                    if (name.Length >= 69 && name[66] == '-')
                        cachedKeys.Add(name.Substring(2, 64));
                }
            }
            return songs.Select(song => cachedKeys.Contains(BuildSongKey(song))).ToArray();
        }
        catch
        {
            return new bool[songs.Count];
        }
    }

    /// <summary>申请播放租约。**这是唯一保留 gate 的"读"**:它要挑候选文件、续期 mtime、
    /// 把文件钉进 <see cref="_pinCounts"/>,而裁剪正是按这份钉表决定"哪些能删" ——
    /// 拆开就会出现"挑中了 → 被裁掉 → 又钉了个已消失的路径"。真正的删/剪都在 gate 里,这段很短。</summary>
    private MusicCacheLease? TryAcquire(Song song, int minimumRank, bool exactRank = false)
    {
        var songKey = BuildSongKey(song);
        _mutationGate.Wait();
        try
        {
            var candidate = GetAudioFiles(songKey)
                .Where(file => exactRank ? file.Rank == minimumRank : file.Rank >= minimumRank)
                .OrderByDescending(file => file.Rank)
                .FirstOrDefault();
            if (candidate is null) return null;

            File.SetLastWriteTimeUtc(candidate.Path, DateTime.UtcNow);
            lock (_pinGate)
            {
                if (!File.Exists(candidate.Path)) return null;
                _pinCounts.TryGetValue(candidate.Path, out var count);
                _pinCounts[candidate.Path] = count + 1;
            }
            return new MusicCacheLease(candidate.Path, candidate.Rank, Release);
        }
        catch
        {
            return null;
        }
        finally
        {
            _mutationGate.Release();
        }
    }

    /// <summary>缓存完整音乐；比现有缓存低或相同的结果丢弃，更高音质写入后替换旧文件。</summary>
    public async Task CacheAsync(
        Song song, string actualQuality, string url, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(url) || cancellationToken.IsCancellationRequested) return;
        var songKey = BuildSongKey(song);
        var rank = GetQualityRank(song.Source, actualQuality);
        var downloadKey = $"audio:{songKey}:{rank}";
        var clearGeneration = Volatile.Read(ref _clearGeneration);
        while (!cancellationToken.IsCancellationRequested)
        {
            var download = _downloads.GetOrAdd(
                downloadKey,
                _ => new AudioCacheDownload(cancellationToken, current => DownloadAndStoreAudioAsync(
                    downloadKey, current, songKey, rank, song.Source, url, clearGeneration)));
            try
            {
                // 同曲切走又切回时，先等旧下载清理完 .part，再重试；不能复用已取消的任务。
                await download.Task.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                if (download.CancellationToken == cancellationToken)
                    await download.Task.Value.ConfigureAwait(false);
                return;
            }
            if (!download.CancellationToken.IsCancellationRequested) return;
        }
    }

    public Task<byte[]?> TryGetCoverAsync(string url) =>
        TryReadBytesAsync(BuildCoverFileName(url));

    public Task CacheCoverAsync(string url, byte[] bytes) =>
        StoreBytesAsync(BuildCoverFileName(url), bytes);

    public Task RemoveCoverAsync(string url) => RemoveFileAsync(BuildCoverFileName(url));

    /// <summary>读取保存在同一缓存项中的原文歌词和翻译。</summary>
    public async Task<LyricResult?> TryGetLyricAsync(Song song)
    {
        var fileName = BuildLyricFileName(song);
        var bytes = await TryReadBytesAsync(fileName).ConfigureAwait(false);
        var legacyQq = song.Source == MusicSource.QQ && bytes is null;
        if (legacyQq)
        {
            fileName = "l-" + BuildSongKey(song) + ".lyrics";
            bytes = await TryReadBytesAsync(fileName).ConfigureAwait(false);
        }
        if (bytes is null) return null;
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var reader = new BinaryReader(stream, Encoding.UTF8);
            // v3 起多存 yrc。旧版本缓存直接作废(删掉重取):否则老用户命中的缓存永远没有逐字,
            // 也就永远看不到 yrc —— 一次重取比留个"半新半旧"的缓存便宜。
            // (v2 是"字段在但值恒空"的那一版:写它的时候歌词还在走明文回落,见 NetEaseApiClient.GetLyricAsync。)
            if (reader.ReadByte() != 3) throw new InvalidDataException("未知歌词缓存版本");
            return new LyricResult
            {
                Original = reader.ReadString(),
                Translation = reader.ReadString(),
                Yrc = reader.ReadString(),
                Cacheable = !legacyQq,
            };
        }
        catch
        {
            await RemoveFileAsync(fileName).ConfigureAwait(false);
            return null;
        }
    }

    public Task CacheLyricAsync(Song song, LyricResult lyric)
    {
        if (!lyric.Cacheable || (string.IsNullOrEmpty(lyric.Original) && string.IsNullOrEmpty(lyric.Translation) && string.IsNullOrEmpty(lyric.Yrc)))
            return Task.CompletedTask;

        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write((byte)3);
            writer.Write(lyric.Original ?? string.Empty);
            writer.Write(lyric.Translation ?? string.Empty);
            writer.Write(lyric.Yrc ?? string.Empty);
        }
        return StoreBytesAsync(BuildLyricFileName(song), stream.ToArray());
    }

    /// <summary>保存账号歌单列表快照；已有详情曲目会在列表刷新时保留。</summary>
    public Task CachePlaylistListAsync(
        MusicSource source,
        string userName,
        IReadOnlyList<Playlist> playlists)
    {
        var snapshot = playlists.Select(ToCachedPlaylist).ToList();
        return CachePlaylistListCoreAsync(source, userName, snapshot);
    }

    /// <summary>保存已成功解析的歌单曲目，供断网时打开详情并播放本地音频。</summary>
    public Task CachePlaylistTracksAsync(Playlist playlist, IReadOnlyList<Song> songs)
    {
        var playlistSnapshot = ToCachedPlaylist(playlist);
        // 先复制引用窗口，避免后台序列化时与继续分页追加同一个 List 竞争。
        var songSnapshot = songs.ToArray();
        return CachePlaylistTracksCoreAsync(
            playlistSnapshot, songSnapshot, Volatile.Read(ref _clearGeneration));
    }

    /// <summary>驻留即将离页的页面重数据:只留一份内存纯数据副本,返回时同步取回。
    /// 调用方既不等待内存写入,也不等待任何磁盘 I/O。
    /// (签名保留 Task 形式以兼容既有调用方;内部同步完成,await 不会产生线程跳转。)</summary>
    internal Task CachePlaylistPageSnapshotAsync(string snapshotKey, PlaylistPageCacheData snapshot)
    {
        _playlistSnapshots.Set(snapshotKey, snapshot);
        return Task.CompletedTask;
    }

    /// <summary>取回页面快照并从缓存移除。返回 null 表示这一层已经不在内存里(LRU 淘汰,或从未捕获),
    /// 由调用方(PlaylistViewModel.RestoreNavigationSnapshotAsync)回退常规加载。</summary>
    internal Task<PlaylistPageCacheData?> TryTakePlaylistPageSnapshotAsync(string snapshotKey)
    {
        _playlistSnapshots.TryTake(snapshotKey, out var cached);
        return Task.FromResult(cached);
    }

    internal Task DiscardPlaylistPageSnapshotAsync(string snapshotKey)
    {
        _playlistSnapshots.Remove(snapshotKey);
        return Task.CompletedTask;
    }

    /// <summary>驻留歌手/专辑详情页的一次性重数据(纯内存,与歌单页同策略)。</summary>
    internal Task CacheDetailPageSnapshotAsync(string snapshotKey, DetailPageCacheData snapshot)
    {
        _detailSnapshots.Set(snapshotKey, snapshot);
        return Task.CompletedTask;
    }

    /// <summary>取回详情页快照并移除;返回 null 由调用方回退网络加载。</summary>
    internal Task<DetailPageCacheData?> TryTakeDetailPageSnapshotAsync(string snapshotKey)
    {
        _detailSnapshots.TryTake(snapshotKey, out var cached);
        return Task.FromResult(cached);
    }

    internal Task DiscardDetailPageSnapshotAsync(string snapshotKey)
    {
        _detailSnapshots.Remove(snapshotKey);
        return Task.CompletedTask;
    }


    /// <summary>读取账号歌单快照。返回 null 表示该音源从未成功同步过。
    /// 只读内存里的 <see cref="_offlineIndex"/>(不碰磁盘、不做分配),因此**不占 gate** ——
    /// 它在 `PlaylistViewModel` 构造函数里同步调用,占 gate 就等于把 UI 线程排在
    /// 一次全目录裁剪(实测百毫秒级)后面。写方只整体替换索引引用或往列表里追加,
    /// 引用读取是原子的;真撞上"边追加边枚举"就退化成 null,下次刷新即恢复。</summary>
    public CachedPlaylistLibrary? TryGetPlaylistLibrary(MusicSource source)
    {
        try
        {
            var index = Volatile.Read(ref _offlineIndex);
            var account = index.Accounts.FirstOrDefault(item => item.Source == (int)source);
            if (account is not { HasPlaylistList: true }) return null;
            return new CachedPlaylistLibrary(
                account.UserName,
                account.Playlists.Where(item => item.Listed).Select(ToPlaylist).ToList());
        }
        catch
        {
            return null;
        }
    }

    /// <summary>读取歌单最近一次成功解析的曲目快照。
    /// 只读,不占 gate(见 <see cref="GetAudioCacheAvailability"/> 的说明)。**这条是"深层返回偶发卡顿"的
    /// 正主**:歌单页内存快照被淘汰后回退常规加载,`RestoreCachedTracksAsync` 一进来就调它 ——
    /// 若这里排队在裁剪后面,用户看到的就是"返回后卡一下才出歌曲"。</summary>
    public async Task<IReadOnlyList<Song>> TryGetPlaylistTracksAsync(Playlist playlist)
    {
        try
        {
            var path = Path.Combine(_cacheDirectory, BuildPlaylistTracksFileName(playlist));
            if (File.Exists(path))
            {
                var bytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
                TouchQuietly(path);
                var file = JsonSerializer.Deserialize(
                    bytes,
                    MusicCacheJsonContext.Default.PlaylistTracksCacheFile);
                return file?.Tracks.Select(ToSong).ToList() ?? [];
            }

            // 兼容迁移失败或旧文件仍内嵌 Tracks 的极端情况。
            var index = Volatile.Read(ref _offlineIndex);
            var account = index.Accounts.FirstOrDefault(item => item.Source == (int)playlist.Source);
            return account?.Playlists.FirstOrDefault(item => item.Id == playlist.Id)
                       ?.Tracks.Select(ToSong).ToList()
                   ?? [];
        }
        catch
        {
            // 文件被并发裁剪删掉、或索引正在被追加 ⇒ 当"没缓存",由调用方回退常规加载。
            return [];
        }
    }

    public Task SetMaximumSizeMbAsync(int value)
    {
        Volatile.Write(ref _maximumSizeMb, NormalizeMaximumSizeMb(value));
        return TrimToLimitAsync(force: true);
    }

    /// <summary>清空全部媒体缓存；正在播放的音乐在租约释放后删除。</summary>
    public async Task ClearAsync()
    {
        Interlocked.Increment(ref _clearGeneration);
        _playlistSnapshots.Clear();
        _detailSnapshots.Clear();
        await _mutationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var path in EnumerateCacheFiles())
            {
                if (IsPinned(path))
                {
                    lock (_pinGate) _deleteWhenReleased.Add(path);
                    continue;
                }
                TryDelete(path);
            }
            _offlineIndex = new MusicCacheIndexFile();
            // 被钉住的文件仍留在磁盘上(等租约释放),所以这里不能记 0 —— 置回"未知",
            // 由下一次真实扫描重新校准。
            ResetKnownCacheBytes(-1);
        }
        finally
        {
            _mutationGate.Release();
        }
    }

    internal long GetCurrentSizeBytes()
    {
        var total = EnumerateCacheFiles().Select(TryGetLength).Sum();
        ResetKnownCacheBytes(total); // 已经付过一次全目录扫描,顺手校准工作副本
        return total;
    }

    internal int RetainedInlinePlaylistTrackCount => _offlineIndex.Accounts
        .SelectMany(account => account.Playlists)
        .Sum(playlist => playlist.Tracks.Count);

    internal static int GetQualityRank(MusicSource source, string quality)
    {
        quality = quality.Trim();
        if (source == MusicSource.QQ)
        {
            return quality.ToUpperInvariant() switch
            {
                "M500" or "STANDARD" => 1,
                "TL01" or "NAC" => 2,
                "M800" or "HIGHER" or "EXHIGH" => 3,
                "F000" or "LOSSLESS" or "FLAC" or "AUTO" => 4,
                "RS01" or "HIRES" => 5, // Hi-Res 无损(24bit FLAC)
                _ => 1,
            };
        }

        return quality.ToLowerInvariant() switch
        {
            "standard" => 1,
            "higher" => 2,
            "exhigh" => 3,
            "lossless" or "auto" => 4,
            "hires" or "jyeffect" => 5,
            "jymaster" or "dolby" or "sky" => 6,
            _ => 1,
        };
    }

    /// <summary>按实际码率反推音质等级(旧版明文端点只回 br 不回 level)。
    /// 999000 是网易对无损及以上各档(含空间音频)统一使用的码率值,这里按保守的无损(4)计;
    /// 缺失/未知返回 0 —— 只会低估、不会高估服务端档位,误判的代价是多走一次在线流而不是丢音质。</summary>
    internal static int GetQualityRankFromBr(int br) => br switch
    {
        >= 999000 => 4,
        >= 320000 => 3,
        >= 192000 => 2,
        > 0 => 1,
        _ => 0,
    };

    /// <summary>等级 → 该音源的规范档位名(GetQualityRank 的逆)。用于服务端只回 br 不回 level 时
    /// 给记忆补一个可再次请求的档位串。
    /// ⚠ 必须落在取址降级链认识的档位里:网易云的 QualityFallbacks 没有 "jymaster",
    /// 请求它会掉进 `_ =&gt; ["standard"]` 只问标准档,比不夹还糟。rank 6 一律回落 hires。</summary>
    internal static string GetQualityLevelForRank(MusicSource source, int rank)
    {
        if (source == MusicSource.QQ)
        {
            return rank switch
            {
                >= 5 => "RS01",
                4 => "F000",
                3 => "M800",
                2 => "TL01",
                _ => "M500",
            };
        }

        return rank switch
        {
            >= 5 => "hires",
            4 => "lossless",
            3 => "exhigh",
            2 => "higher",
            _ => "standard",
        };
    }

    private async Task DownloadAndStoreAudioAsync(
        string downloadKey,
        AudioCacheDownload download,
        string songKey,
        int rank,
        MusicSource source,
        string url,
        int clearGeneration)
    {
        var cancellationToken = download.CancellationToken;
        string? temporaryPath = null;
        var downloadGateEntered = false;
        try
        {
            await _downloadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            downloadGateEntered = true;
            if (clearGeneration != Volatile.Read(ref _clearGeneration)) return;
            if (GetAudioFiles(songKey).Any(file => file.Rank >= rank)) return;

            var requestUrl = url;
            // ⚠️ #if ANDROID 在本程序集里是死分支(核心库只面向 net11.0),这段升级到 https
            // 从未生效。目前无害:AndroidManifest 里 usesCleartextTraffic="true" 允许明文。
            // 若哪天关掉明文,这里必须换成 OperatingSystem.IsAndroid() 才能真的起作用。
#if ANDROID
            if (requestUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                requestUrl = "https://" + requestUrl["http://".Length..];
#endif
            using var request = new HttpRequestMessage(HttpMethod.Get, requestUrl);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            request.Headers.TryAddWithoutValidation(
                "Referer",
                source == MusicSource.QQ ? "https://y.qq.com/" : "https://music.163.com/");

            using var response = await _http.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var maximumBytes = GetMaximumBytes();
            if (response.Content.Headers.ContentLength is > 0 and var declaredLength
                && declaredLength > maximumBytes)
                return;

            Directory.CreateDirectory(_cacheDirectory);
            temporaryPath = Path.Combine(
                _cacheDirectory,
                $"a-{songKey}-{rank:D2}.{Guid.NewGuid():N}.part");
            await using (var sourceStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var targetStream = new FileStream(
                temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long written = 0;
                int read;
                while ((read = await sourceStream.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
                {
                    written += read;
                    if (written > GetMaximumBytes()) return;
                    await targetStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }
            }

            var fileLength = new FileInfo(temporaryPath).Length;
            var extension = GetAudioExtension(url, response.Content.Headers.ContentType?.MediaType);
            var finalPath = Path.Combine(_cacheDirectory, $"a-{songKey}-{rank:D2}{extension}");

            await _mutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (clearGeneration != Volatile.Read(ref _clearGeneration)) return;
                var existing = GetAudioFiles(songKey);
                if (existing.Any(file => file.Rank >= rank)) return;
                if (!EnsureSpaceFor(fileLength, existing, cancellationToken)) return;
                File.Move(temporaryPath, finalPath, overwrite: false);
                File.SetLastWriteTimeUtc(finalPath, DateTime.UtcNow);
                temporaryPath = null;
                AddKnownCacheBytes(fileLength);
            }
            finally
            {
                _mutationGate.Release();
            }
        }
        catch
        {
            // 缓存失败不影响当前在线流播放。
        }
        finally
        {
            if (temporaryPath is not null) TryDelete(temporaryPath);
            if (downloadGateEntered) _downloadGate.Release();
            // 精确移除本次任务，避免旧任务清理时误删同曲的新下载。
            _downloads.TryRemove(new KeyValuePair<string, AudioCacheDownload>(downloadKey, download));
        }
    }

    private async Task CachePlaylistListCoreAsync(
        MusicSource source,
        string userName,
        List<CachedPlaylistFile> playlists)
    {
        await _mutationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var account = GetOrCreateCachedAccount(source);
            account.UserName = userName ?? "";
            account.HasPlaylistList = true;
            foreach (var playlist in playlists)
                playlist.Listed = true;

            // 保留从推荐/搜索打开过的公共歌单详情，但它们不进入账号侧栏。
            playlists.AddRange(account.Playlists.Where(item => !item.Listed
                && playlists.All(candidate => candidate.Id != item.Id)));
            account.Playlists = playlists;
            SaveOfflineIndexLocked();
        }
        catch
        {
            // 离线索引写入失败不影响在线页面。
        }
        finally
        {
            _mutationGate.Release();
        }
    }

    private async Task CachePlaylistTracksCoreAsync(
        CachedPlaylistFile playlist,
        IReadOnlyList<Song> songs,
        int clearGeneration)
    {
        var prepared = await Task.Run(() =>
        {
            var tracks = songs.Select(ToCachedSong).ToList();
            var bytes = JsonSerializer.SerializeToUtf8Bytes(
                new PlaylistTracksCacheFile { Tracks = tracks },
                MusicCacheJsonContext.Default.PlaylistTracksCacheFile);
            return (Tracks: tracks, Bytes: bytes);
        }).ConfigureAwait(false);

        await _mutationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (clearGeneration != Volatile.Read(ref _clearGeneration)) return;
            var account = GetOrCreateCachedAccount((MusicSource)playlist.Source);
            var existingIndex = account.Playlists.FindIndex(item => item.Id == playlist.Id);
            if (existingIndex >= 0)
            {
                var existing = account.Playlists[existingIndex];
                playlist.Listed = existing.Listed;
            }
            playlist.TrackCount = Math.Max(playlist.TrackCount, prepared.Tracks.Count);
            playlist.Tracks = [];
            WriteJsonCacheFileLocked(
                BuildPlaylistTracksFileName((MusicSource)playlist.Source, playlist.Id),
                prepared.Bytes);
            // 必须原位替换：删除后 Add 会把每个打开过的歌单挪到末尾，离线重启后侧栏顺序随之改变。
            if (existingIndex >= 0)
                account.Playlists[existingIndex] = playlist;
            else
                account.Playlists.Add(playlist);
            SaveOfflineIndexLocked();
        }
        catch
        {
            // 离线索引写入失败不影响在线页面。
        }
        finally
        {
            _mutationGate.Release();
        }
        await TrimToLimitAsync().ConfigureAwait(false);
    }

    private CachedAccountFile GetOrCreateCachedAccount(MusicSource source)
    {
        var account = _offlineIndex.Accounts.FirstOrDefault(item => item.Source == (int)source);
        if (account is not null) return account;
        account = new CachedAccountFile { Source = (int)source };
        _offlineIndex.Accounts.Add(account);
        return account;
    }

    private MusicCacheIndexFile LoadOfflineIndex()
    {
        try
        {
            var path = Path.Combine(_cacheDirectory, OfflineIndexFileName);
            if (!File.Exists(path)) return new MusicCacheIndexFile();
            return JsonSerializer.Deserialize(
                       File.ReadAllText(path),
                       MusicCacheJsonContext.Default.MusicCacheIndexFile)
                   ?? new MusicCacheIndexFile();
        }
        catch
        {
            return new MusicCacheIndexFile();
        }
    }

    /// <summary>旧版把全部曲目常驻总索引；启动时一次性拆文件并清空内嵌列表。</summary>
    private void MigrateInlinePlaylistTracks()
    {
        var changed = false;
        foreach (var account in _offlineIndex.Accounts)
        foreach (var playlist in account.Playlists)
        {
            if (playlist.Tracks.Count == 0) continue;
            try
            {
                WriteJsonCacheFileLocked(
                    BuildPlaylistTracksFileName((MusicSource)playlist.Source, playlist.Id),
                    JsonSerializer.SerializeToUtf8Bytes(
                        new PlaylistTracksCacheFile { Tracks = playlist.Tracks },
                        MusicCacheJsonContext.Default.PlaylistTracksCacheFile));
                playlist.Tracks = [];
                changed = true;
            }
            catch
            {
                // 保留内嵌数据，下次启动继续迁移。
            }
        }
        if (changed) SaveOfflineIndexLocked();
    }

    private void WriteJsonCacheFileLocked(string fileName, byte[] bytes)
    {
        Directory.CreateDirectory(_cacheDirectory);
        var path = Path.Combine(_cacheDirectory, fileName);
        var temporaryPath = path + $".{Guid.NewGuid():N}.part";
        try
        {
            var previousLength = TryGetLength(path);
            File.WriteAllBytes(temporaryPath, bytes);
            File.Move(temporaryPath, path, overwrite: true);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            // 覆盖写:目录净变化是"新长度 - 旧长度",不能按 bytes.Length 计(列表文件会被反复重写)。
            AddKnownCacheBytes(bytes.LongLength - previousLength);
        }
        finally
        {
            TryDelete(temporaryPath);
        }
    }

    private void SaveOfflineIndexLocked()
    {
        Directory.CreateDirectory(_cacheDirectory);
        var path = Path.Combine(_cacheDirectory, OfflineIndexFileName);
        var temporaryPath = path + ".part";
        var previousLength = TryGetLength(path);
        File.WriteAllText(
            temporaryPath,
            JsonSerializer.Serialize(_offlineIndex, MusicCacheJsonContext.Default.MusicCacheIndexFile));
        File.Move(temporaryPath, path, overwrite: true);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        AddKnownCacheBytes(new FileInfo(path).Length - previousLength);
    }

    /// <summary>按文件名读回一个缓存项(封面/歌词字节)。只读,不占 gate ——
    /// 封面是首页与列表的高频读,排在裁剪后面会让整屏封面一起等。文件被并发裁掉时按 miss 处理
    /// (调用方重新下载或走网络),这是缓存本该有的语义。</summary>
    private async Task<byte[]?> TryReadBytesAsync(string fileName)
    {
        try
        {
            var path = Path.Combine(_cacheDirectory, fileName);
            if (!File.Exists(path)) return null;
            var bytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
            TouchQuietly(path);
            return bytes;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>LRU 的"访问续期"。读已经拿到数据,**续期失败(文件刚被并发裁剪删掉)不该改变结果** ——
    /// 旧写法把这一步放在同一个 try 里,一旦它抛异常就丢掉已经读到手的内容,变成假 miss。</summary>
    private static void TouchQuietly(string path)
    {
        try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); }
        catch { }
    }

    private async Task StoreBytesAsync(string fileName, byte[] bytes)
    {
        if (bytes.Length == 0 || bytes.LongLength > GetMaximumBytes()) return;
        var generation = Volatile.Read(ref _clearGeneration);
        string? temporaryPath = null;
        await _mutationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (generation != Volatile.Read(ref _clearGeneration)) return;
            Directory.CreateDirectory(_cacheDirectory);
            var finalPath = Path.Combine(_cacheDirectory, fileName);
            if (File.Exists(finalPath))
            {
                File.SetLastWriteTimeUtc(finalPath, DateTime.UtcNow);
                return;
            }
            if (!EnsureSpaceFor(bytes.LongLength)) return;

            temporaryPath = finalPath + $".{Guid.NewGuid():N}.part";
            await File.WriteAllBytesAsync(temporaryPath, bytes).ConfigureAwait(false);
            if (generation != Volatile.Read(ref _clearGeneration)) return;
            File.Move(temporaryPath, finalPath, overwrite: false);
            File.SetLastWriteTimeUtc(finalPath, DateTime.UtcNow);
            temporaryPath = null;
            AddKnownCacheBytes(bytes.LongLength);
        }
        catch
        {
        }
        finally
        {
            if (temporaryPath is not null) TryDelete(temporaryPath);
            _mutationGate.Release();
        }
    }

    private async Task RemoveFileAsync(string fileName)
    {
        await _mutationGate.WaitAsync().ConfigureAwait(false);
        try { DeleteTracked(Path.Combine(_cacheDirectory, fileName)); }
        finally { _mutationGate.Release(); }
    }

    /// <summary>把缓存裁到容量上限。默认按时间窗口节流:目录里通常上万文件,每次写入都全量
    /// stat + 排序会让"写几十 KB 的快照"也花约 550ms(实测 0 首与 600 首耗时几乎相同)。
    /// 需要立即按新上限生效的调用(改缓存上限)传 force。</summary>
    private async Task TrimToLimitAsync(bool force = false)
    {
        if (!force)
        {
            var now = Environment.TickCount64;
            var last = Interlocked.Read(ref _lastTrimAt);
            if (now - last < TrimIntervalMs) return;
            // 只有一个调用方拿到"执行权",窗口内的其他调用直接返回。
            if (Interlocked.CompareExchange(ref _lastTrimAt, now, last) != last) return;
        }

        await _mutationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var files = GetEvictionCandidates();
            var total = files.Sum(file => file.Length) - PruneExpiredQualityCeilings(files);
            var maximum = GetMaximumBytes();
            foreach (var file in files)
            {
                if (total <= maximum) break;
                if (IsPinned(file.FullName)) continue;
                if (TryDelete(file.FullName)) total -= file.Length;
            }
            ResetKnownCacheBytes(total);
        }
        catch
        {
        }
        finally
        {
            _mutationGate.Release();
        }
    }

    /// <summary>写之前确认放得下;放不下就按 LRU 删到放得下。调用方必须持 <c>_mutationGate</c>。
    ///
    /// 快路径:工作副本已知且"现状 + 本次写入"仍在上限内 ⇒ 直接放行,不枚举目录
    /// (这是封面/音频/歌词落盘的热路径,见 <c>_knownCacheBytes</c> 的说明)。
    /// 慢路径(接近上限或副本未知)才做完整扫描,并顺手把工作副本校准回真实值。</summary>
    private bool EnsureSpaceFor(
        long incomingLength,
        IReadOnlyList<AudioCacheFile>? replacedAudio = null,
        CancellationToken cancellationToken = default)
    {
        var maximum = GetMaximumBytes();
        if (incomingLength <= 0 || incomingLength > maximum) return false;

        var known = Interlocked.Read(ref _knownCacheBytes);
        if (known >= 0 && known + incomingLength <= maximum)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (replacedAudio is not null)
                foreach (var file in replacedAudio) DeleteOrDefer(file.Path);
            return true;
        }

        var files = GetEvictionCandidates();
        var total = files.Sum(file => file.Length);
        ResetKnownCacheBytes(total);
        cancellationToken.ThrowIfCancellationRequested();
        // 预检与淘汰复用同一次扫描。钉住的音频不能删，放不下时保留原缓存。
        if (files.Where(file => IsPinned(file.FullName)).Sum(file => file.Length) + incomingLength > maximum)
            return false;

        if (replacedAudio is not null)
        {
            foreach (var audio in replacedAudio)
            {
                if (IsPinned(audio.Path))
                {
                    DeleteOrDefer(audio.Path);
                    continue;
                }
                var index = files.FindIndex(file => string.Equals(
                    file.FullName, audio.Path, StringComparison.OrdinalIgnoreCase));
                if (index < 0 || !TryDelete(audio.Path)) continue;
                total -= files[index].Length;
                files.RemoveAt(index);
            }
        }
        foreach (var file in files)
        {
            if (total + incomingLength <= maximum) break;
            if (IsPinned(file.FullName)) continue;
            if (TryDelete(file.FullName)) total -= file.Length;
        }
        ResetKnownCacheBytes(total);
        return total + incomingLength <= maximum;
    }

    /// <summary>同步"缓存目录当前字节数"工作副本。<paramref name="delta"/> 是本次操作给目录带来的
    /// 净变化(写入为正、删除为负)。**只在该操作确实改变了目录时调用** —— 例如写入前发现文件
    /// 已存在而提前返回(去重)就不能调用,否则会重复计数。</summary>
    private void AddKnownCacheBytes(long delta)
    {
        if (delta == 0) return;
        while (true)
        {
            var current = Interlocked.Read(ref _knownCacheBytes);
            if (current < 0) return; // 尚未校准:等下一次真实扫描给出基线
            var next = Math.Max(0, current + delta);
            if (Interlocked.CompareExchange(ref _knownCacheBytes, next, current) == current) return;
        }
    }

    private void ResetKnownCacheBytes(long total) => Interlocked.Exchange(ref _knownCacheBytes, total);

    /// <summary>删除并同步工作副本(适用于"删除单个已知文件"的场景)。
    /// 批量淘汰(EnsureSpaceFor/TrimToLimitAsync)不要用它:那里在本地变量里累计 total,
    /// 一次校准即可,逐文件同步反而会多出一堆无谓的原子操作。</summary>
    private bool DeleteTracked(string path)
    {
        var length = TryGetLength(path);
        if (!TryDelete(path)) return false;
        AddKnownCacheBytes(-length);
        return true;
    }

    private List<FileInfo> GetEvictionCandidates()
    {
        Interlocked.Increment(ref _evictionScanCount);
        var result = new List<FileInfo>();
        foreach (var path in EnumerateCacheFiles())
        {
            if (string.Equals(Path.GetFileName(path), OfflineIndexFileName,
                    StringComparison.OrdinalIgnoreCase))
                continue;
            try { result.Add(new FileInfo(path)); }
            catch { }
        }
        result.Sort((left, right) => left.LastWriteTimeUtc.CompareTo(right.LastWriteTimeUtc));
        return result;
    }

    private sealed class AudioCacheDownload
    {
        public AudioCacheDownload(CancellationToken cancellationToken, Func<AudioCacheDownload, Task> start)
        {
            CancellationToken = cancellationToken;
            Task = new Lazy<Task>(() => start(this), LazyThreadSafetyMode.ExecutionAndPublication);
        }

        public CancellationToken CancellationToken { get; }
        public Lazy<Task> Task { get; }
    }

    private List<AudioCacheFile> GetAudioFiles(string songKey)
    {
        var result = new List<AudioCacheFile>();
        if (!Directory.Exists(_cacheDirectory)) return result;
        var prefix = $"a-{songKey}-";
        try
        {
            foreach (var path in Directory.EnumerateFiles(_cacheDirectory, prefix + "*"))
            {
                if (path.EndsWith(".part", StringComparison.OrdinalIgnoreCase)) continue;
                var stem = Path.GetFileNameWithoutExtension(path);
                if (stem.Length < prefix.Length + 2
                    || !int.TryParse(stem.AsSpan(prefix.Length, 2), out var rank))
                    continue;
                result.Add(new AudioCacheFile(path, rank));
            }
        }
        catch
        {
        }
        return result;
    }

    private IEnumerable<string> EnumerateCacheFiles()
    {
        if (!Directory.Exists(_cacheDirectory)) return [];
        try
        {
            return Directory.EnumerateFiles(_cacheDirectory)
                .Where(path => !path.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
                .ToArray();
        }
        catch
        {
            return [];
        }
    }

    private void DeleteOrDefer(string path)
    {
        if (IsPinned(path))
        {
            lock (_pinGate) _deleteWhenReleased.Add(path);
        }
        else
        {
            DeleteTracked(path);
        }
    }

    private void Release(string path)
    {
        var shouldDelete = false;
        lock (_pinGate)
        {
            if (_pinCounts.TryGetValue(path, out var count) && count > 1)
                _pinCounts[path] = count - 1;
            else
            {
                _pinCounts.Remove(path);
                shouldDelete = _deleteWhenReleased.Remove(path);
            }
        }
        if (shouldDelete) DeleteTracked(path);
        else _ = TrimToLimitAsync();
    }

    private bool IsPinned(string path)
    {
        lock (_pinGate) return _pinCounts.ContainsKey(path);
    }

    private long GetMaximumBytes() => (long)MaximumSizeMb * 1024 * 1024;

    private static string BuildSongKey(Song song) => Hash(song.Id != 0
        ? $"{(int)song.Source}:id:{song.Id}"
        : $"{(int)song.Source}:mid:{song.Mid}");

    private static string BuildCoverFileName(string url) => "c-" + Hash(url) + ".cover";

    private static string BuildLyricFileName(Song song) =>
        "l-" + BuildSongKey(song) + (song.Source == MusicSource.QQ ? ".qrc.lyrics" : ".lyrics");

    private static string BuildPlaylistTracksFileName(Playlist playlist)
        => BuildPlaylistTracksFileName(playlist.Source, playlist.Id);

    private static string BuildPlaylistTracksFileName(MusicSource source, long playlistId)
        => $"p-{(int)source}-{Hash(playlistId.ToString(CultureInfo.InvariantCulture))}.tracks";

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    internal static string GetAudioExtension(string url, string? mediaType)
    {
        var extension = mediaType?.ToLowerInvariant() switch
        {
            "audio/flac" or "audio/x-flac" => ".flac",
            "audio/mp4" or "audio/aac" or "audio/x-m4a" => ".m4a",
            "audio/ogg" => ".ogg",
            "audio/wav" or "audio/x-wav" => ".wav",
            "audio/mpeg" => ".mp3",
            _ => null,
        };
        if (extension is not null) return extension;
        try
        {
            extension = Path.GetExtension(new Uri(url).AbsolutePath).ToLowerInvariant();
            if (extension is ".mp3" or ".flac" or ".m4a" or ".aac" or ".ogg" or ".wav" or ".nac")
                return extension;
        }
        catch
        {
        }
        return ".audio";
    }

    private static CachedPlaylistFile ToCachedPlaylist(Playlist playlist) => new()
    {
        Id = playlist.Id,
        DirId = playlist.DirId,
        Source = (int)playlist.Source,
        Name = playlist.Name,
        Description = playlist.Description,
        TrackCount = playlist.TrackCount,
        CoverUrl = playlist.CoverUrl,
        CanAddTracks = playlist.CanAddTracks,
    };

    private static Playlist ToPlaylist(CachedPlaylistFile playlist) => new()
    {
        Id = playlist.Id,
        DirId = playlist.DirId,
        Source = (MusicSource)playlist.Source,
        Name = playlist.Name,
        Description = playlist.Description,
        TrackCount = playlist.TrackCount,
        CoverUrl = playlist.CoverUrl,
        CanAddTracks = playlist.CanAddTracks,
    };

    private static CachedSongFile ToCachedSong(Song song) => new()
    {
        Id = song.Id,
        Source = (int)song.Source,
        Mid = song.Mid,
        Name = song.Name,
        Artist = song.Artist,
        Album = song.Album,
        CoverUrl = song.CoverUrl,
        DurationMs = song.DurationMs,
        Fee = song.Fee,
        IsNoCopyright = song.IsNoCopyright,
        ArtistIds = song.ArtistIds.ToArray(),
        ArtistNames = song.ArtistNames.ToArray(),
        ArtistMids = song.ArtistMids.ToArray(),
        AlbumId = song.AlbumId,
        AlbumMid = song.AlbumMid,
    };

    private static Song ToSong(CachedSongFile song) => new()
    {
        Id = song.Id,
        Source = (MusicSource)song.Source,
        Mid = song.Mid,
        // 老缓存里可能存着 null(上游个别条目 name 就是 null,DTO 默认值挡不住 JSON null)
        Name = song.Name ?? "",
        Artist = song.Artist,
        Album = song.Album,
        CoverUrl = song.CoverUrl,
        DurationMs = song.DurationMs,
        Fee = song.Fee,
        IsNoCopyright = song.IsNoCopyright,
        ArtistIds = song.ArtistIds,
        ArtistNames = song.ArtistNames,
        ArtistMids = song.ArtistMids,
        AlbumId = song.AlbumId,
        AlbumMid = song.AlbumMid,
    };

    private static long TryGetLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch { return 0; }
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void DeleteStaleTemporaryFiles()
    {
        try
        {
            foreach (var path in Directory.EnumerateFiles(_cacheDirectory, "*.part")) TryDelete(path);
        }
        catch
        {
        }
    }

    /// <summary>清掉旧版实现遗留的一次性页面快照文件。
    /// 现在快照只驻内存,但曾经把它们写到 n-&lt;进程 GUID&gt;-&lt;hash&gt;.snapshot,升级后不会有人再读 ——
    /// 不清就会一直占着缓存配额(还会被容量裁剪当成普通缓存文件)。</summary>
    private void DeleteLegacyPageSnapshotFiles()
    {
        try
        {
            foreach (var path in Directory.EnumerateFiles(_cacheDirectory, "n-*.snapshot")) TryDelete(path);
        }
        catch
        {
        }
    }

    private static string GetDefaultCacheDirectory()
    {
        // Android 上 LocalApplicationData = <应用私有 files 目录>/.local/share;
        // Windows 的实际目录见 AppDataRoot(⚠ 不能落在 Velopack 安装根里,重装会连缓存一起清空)
        return Path.Combine(AppDataRoot.Path, "cache", "music");
    }

    /// <summary>一次性页面快照的内存 LRU:纯数据(不含视觉树、不含 ViewModel),按"页面数"限容。
    /// 读取同步完成 —— 这是"返回不再卡一下"的关键。淘汰即丢弃:调用方取不到就回退常规加载,
    /// 容量按 MaxInMemorySnapshots 配到"淘汰几乎不发生"的量级,所以这条回退是长尾而非常态。</summary>
    private sealed class SnapshotMemoryCache<T> where T : class
    {
        private readonly int _capacity;
        private readonly LinkedList<(string Key, T Data)> _order = new();
        private readonly Dictionary<string, LinkedListNode<(string Key, T Data)>> _index =
            new(StringComparer.Ordinal);

        public SnapshotMemoryCache(int capacity) => _capacity = Math.Max(1, capacity);

        /// <summary>写入;超容时直接丢弃最久未用的条目(没有磁盘副本可兜底)。</summary>
        public void Set(string key, T data)
        {
            lock (_order)
            {
                if (_index.TryGetValue(key, out var existing))
                {
                    _order.Remove(existing);
                    _index.Remove(key);
                }

                var node = _order.AddFirst((key, data));
                _index[key] = node;
                while (_order.Count > _capacity)
                {
                    var oldest = _order.Last!;
                    _order.RemoveLast();
                    _index.Remove(oldest.Value.Key);
                }
            }
        }

        public bool TryTake(string key, out T? data)
        {
            lock (_order)
            {
                if (_index.TryGetValue(key, out var node))
                {
                    data = node.Value.Data;
                    _order.Remove(node);
                    _index.Remove(key);
                    return true;
                }
            }

            data = null;
            return false;
        }

        public void Remove(string key)
        {
            lock (_order)
            {
                if (!_index.TryGetValue(key, out var node)) return;
                _order.Remove(node);
                _index.Remove(key);
            }
        }

        public void Clear()
        {
            lock (_order)
            {
                _order.Clear();
                _index.Clear();
            }
        }
    }

    private sealed record AudioCacheFile(string Path, int Rank);
}

/// <summary>某音源最近一次成功同步的侧栏歌单。</summary>
public sealed record CachedPlaylistLibrary(string UserName, IReadOnlyList<Playlist> Playlists);

/// <summary>固定正在播放的缓存音乐，防止清理时中断播放。</summary>
public sealed class MusicCacheLease : IDisposable
{
    private Action<string>? _release;

    internal MusicCacheLease(string filePath, int qualityRank, Action<string> release)
    {
        FilePath = filePath;
        QualityRank = qualityRank;
        _release = release;
    }

    public string FilePath { get; }

    public int QualityRank { get; }

    public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke(FilePath);
}
