using System;
using System.Linq;
using System.Threading.Tasks;
using ALyricEase.Services;
using ALyricEase.Services.Auth;
using ALyricEase.Services.NetEase;

namespace ALyricEase.Headless;

/// <summary>专辑可播性预判验证探针(--necopyright [albumId]):走生产路径 GetAlbumAsync,
/// 打印映射后每首 Song 的 IsNoCopyright/IsPlayable 预判。验证"无版权专辑(如周杰伦)进页即灰"。
/// 对照样本用 18893(依然范特西,全灰);不给 id 时默认它。</summary>
public static class NetEaseCopyrightProbe
{
    public static async Task<int> RunAsync(long albumId, long? playlistId = null)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        var api = new NetEaseApiClient(new ALyricEase.Services.Crypto.CryptoService(), new CnIpPool(), new CookieStore());
        var detail = await api.GetAlbumAsync(albumId);
        var songs = detail.Songs;
        Console.WriteLine($"[necopyright] 专辑 [{detail.Info.Name}] id={albumId}: {songs.Count} 首");
        var blocked = 0;
        foreach (var s in songs)
        {
            var gray = s.IsNoCopyright;
            if (gray) blocked++;
            Console.WriteLine($"  {s.Id,-12} IsNoCopyright={gray,-6} Fee={s.Fee,-3} {s.Name}");
        }
        Console.WriteLine($"[necopyright] 无版权(进页即灰): {blocked}/{songs.Count}" +
                          (albumId == 18893 ? $" (期望: {songs.Count}/{songs.Count})" : ""));
        if (albumId == 172712480)
        {
            const long songId = 2074411781;
            var batchIds = new[] { songId };
            if (playlistId is { } id)
            {
                var overview = await api.GetPlaylistTrackOverviewAsync(id);
                var index = overview.TrackIds.ToList().IndexOf(songId);
                if (index < 0) return 1;
                batchIds = overview.TrackIds.Skip(index / 100 * 100).Take(100).ToArray();
                var prefix = overview.PrefixTracks.FirstOrDefault(s => s.Id == songId);
                Console.WriteLine($"[necopyright] 歌单第 {index + 1} 首，概览已包含={prefix is not null}");
                if (prefix is { IsNoCopyright: false }) return 1;
            }
            var batch = await api.GetSongsByIdsAsync(batchIds);
            var search = await api.SearchAsync("Reinvent the Game", 100);
            var results = new[] { songs, batch, search };
            var labels = new[] { "专辑", "歌单批量详情", "搜索" };
            bool passed = true;
            for (var i = 0; i < results.Length; i++)
            {
                var match = results[i].FirstOrDefault(s => s.Id == songId);
                if (i == 2 && match is null)
                {
                    Console.WriteLine($"[necopyright] 搜索返回 {search.Count} 条，未收录该曲，跳过该行验证");
                    continue;
                }
                var row = match is null ? null : new ViewModels.SongItemViewModel(match, _ => Task.FromResult(true), api: api);
                Console.WriteLine($"[necopyright] {labels[i]}: {row?.DisplayTitle}, IsRowEnabled={row?.IsRowEnabled}");
                passed &= row is { IsRowEnabled: false, Song.IsNoCopyright: true };
            }
            return passed ? 0 : 1;
        }
        if (albumId == 18893)
            return blocked == songs.Count && songs.Count > 0 ? 0 : 1;
        return 0;
    }
}
