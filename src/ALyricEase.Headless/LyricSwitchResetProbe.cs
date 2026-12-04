using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ALyricEase.Infrastructure;
using ALyricEase.Models;
using ALyricEase.Services;
using ALyricEase.Services.Audio;
using ALyricEase.ViewModels;
using ALyricEase.Views;

namespace ALyricEase.Headless;

/// <summary>--lyricreset:切歌后详情页歌词必须自己回到开头(用户报告 2026-12-04)。
///
/// <para>
/// 症状:上一首播到末尾(歌词滚到底)→ 切下一首,歌词还停在末尾,
/// 要等新歌第一句开口才被拽回上面。
/// </para>
/// <para>
/// 两条成因,分别断言:
/// ① **没人负责滚动**:新歌时间轴在第一句之前时 `CurrentIndex` = -1,而居中滚动只由
///    SelectionChanged 驱动 ⇒ 换了 ItemsSource 后停在旧偏移上无人纠正。断言"换集合 ⇒ Offset≈0"。
/// ② **上一首的进度迟到**:平台后端 200ms 一拍轮询,最后一拍常在 `PlayUrl` 之后才投递,
///    值是上一首时长;新歌词文档已经灌入 ⇒ 二分落在**新文档最后一行**,高亮与居中一起跳末尾。
///    这条必须在真实起播链路上验:本地文件起播(PrepareSongPlayback 置位切歌窗口),
///    然后模拟后端先报上一首的 240s、再报新歌的 300ms。
/// </para>
/// </summary>
internal static class LyricSwitchResetProbe
{
    public static int Run()
    {
        var window = new Window { Width = 1200, Height = 720, Title = "lyric-switch-reset" };
        var root = new Grid { RowDefinitions = new Avalonia.Controls.RowDefinitions("48,*") };
        var shell = new AppShell { DataContext = ServiceLocator.Get<MainViewModel>() };
        Grid.SetRow(shell, 1);
        root.Children.Add(shell);
        var overlay = new Grid { Name = "NowPlayingOverlay", ZIndex = 100, ClipToBounds = true };
        overlay.DataContext = shell.DataContext;
        overlay.Children.Add(new NowPlayingView());
        Grid.SetRowSpan(overlay, 2);
        root.Children.Add(overlay);
        window.Content = root;
        window.Show();
        Drain(); RunFrames(8);

        var vm = (MainViewModel)shell.DataContext!;
        vm.OpenNowPlayingCommand.Execute(null);
        Drain(); RunFrames(8);
        vm.ToggleLyricsPanelCommand.Execute(null); // 打开歌词面板
        Drain(); RunFrames(8);

        var lyricView = window.GetVisualDescendants().OfType<LyricView>().First();
        var list = lyricView.FindControl<ListBox>("LyricList")!;
        var scroll = list.GetVisualDescendants().OfType<ScrollViewer>().First();

        var songA = new Song { Id = 11, Name = "A歌", Source = (MusicSource)99, DurationMs = 260_000 };
        var songB = new Song { Id = 22, Name = "B歌", Source = (MusicSource)99, DurationMs = 200_000 };

        // ── ① 上一首滚到末尾 → 切下一首(新歌第一句之前)────────────────────
        vm.Player.CurrentSong = songA;
        _ = vm.Lyric.LoadAsync(songA);
        WaitForLyrics(vm, 80);
        vm.Lyric.UpdatePosition(240_000); // A 歌 80 句、每句 3s ⇒ 最后一句
        RunFrames(40);
        var endIndex = list.SelectedIndex;
        var endOffset = scroll.Offset.Y;

        vm.Player.CurrentSong = songB;
        _ = vm.Lyric.LoadAsync(songB);
        WaitForLyrics(vm, 80);
        vm.Lyric.UpdatePosition(0);
        RunFrames(40);
        var afterIndex = list.SelectedIndex;
        var afterOffset = scroll.Offset.Y;
        Console.WriteLine($"[lyricreset] 切歌前: 选中={endIndex} Offset={endOffset:F0} " +
            $"→ 切歌后: 选中={afterIndex} Offset={afterOffset:F0} (期望 选中=-1、Offset≈0)");

        var passSwitch = endOffset > 100 && afterIndex == -1 && afterOffset <= 2;

        // ── ② 真实起播链路上,后端迟到回报上一首的进度 ────────────────────
        var dir = Path.Combine(Path.GetTempPath(), "aly-lyricreset");
        Directory.CreateDirectory(dir);
        var audio = Path.Combine(dir, "迟到采样.mp3");
        var lrcPath = Path.ChangeExtension(audio, ".lrc");
        // ID3v2 头 + 空帧:TagLib 认它是 MP3 即可,本探针不真解码
        File.WriteAllBytes(audio, [0x49, 0x44, 0x33, 0x04, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00]);
        File.WriteAllText(lrcPath, BuildLrc("新歌", 80));

        var localSong = LocalAudioFiles.CreateSong(audio);
        var playTask = vm.Player.PlayAsync(localSong);
        for (var i = 0; i < 200 && !playTask.IsCompleted; i++) { Thread.Sleep(10); Drain(); }
        WaitForLyrics(vm, 80);
        RunFrames(10);

        var stub = (HeadlessApp.StubAudioPlayer)ServiceLocator.Get<IAudioPlayer>();
        var beforeStale = list.SelectedIndex;
        stub.RaisePosition(240_000); // 上一首的最后一拍(迟到了)
        RunFrames(30);
        var afterStale = list.SelectedIndex;
        var staleOffset = scroll.Offset.Y;
        stub.RaisePosition(1_200); // 新歌真正的第一拍(第 1 句在 1s)
        RunFrames(30);
        var afterFresh = list.SelectedIndex;

        Console.WriteLine($"[lyricreset] 迟到采样: 之前选中={beforeStale} → 报 240s 后选中={afterStale} " +
            $"Offset={staleOffset:F0} → 报 1.2s 后选中={afterFresh} (期望 -1 / -1 / 0)");

        var passStale = beforeStale == -1 && afterStale == -1 && staleOffset <= 2 && afterFresh == 0;
        var pass = passSwitch && passStale;
        Console.WriteLine($"[lyricreset] {(pass ? "PASS" : "FAIL")}");
        window.Close();
        return pass ? 0 : 1;
    }

    private static string BuildLrc(string marker, int lines)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < lines; i++)
        {
            var t = TimeSpan.FromSeconds(i * 3 + 1);
            sb.Append('[').Append(t.ToString(@"mm\:ss\.ff")).Append(']')
                .Append(marker).Append("·第").Append(i + 1).Append("句\n");
        }
        return sb.ToString();
    }

    private static void WaitForLyrics(MainViewModel vm, int maxFrames)
    {
        for (var i = 0; i < maxFrames && vm.Lyric.Lines.Count == 0; i++)
        {
            Thread.Sleep(25);
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static void RunFrames(int frames)
    {
        for (var i = 0; i < frames; i++)
        {
            Thread.Sleep(25);
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static void Drain()
    {
        Dispatcher.UIThread.RunJobs();
        Dispatcher.UIThread.RunJobs();
    }
}
