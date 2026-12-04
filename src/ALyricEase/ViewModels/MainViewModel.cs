using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using ALyricEase.Infrastructure;
using ALyricEase.Services;
using ALyricEase.Services.Hotkeys;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ALyricEase.ViewModels;

/// <summary>正在播放页右侧面板:无 / 歌词 / 播放列表(原版 PlaybackDetailView 的两个切换按钮互斥)。</summary>
public enum NowPlayingPanel
{
    None,
    Lyrics,
    Queue,
}

/// <summary>聚合 VM:主窗口 DataContext。左导航(规格 5 项 + 底部账号/设置)、
/// 内容页(TransitioningContentControl)、正在播放全屏覆盖层、底部播放条。播放自动打开正在播放页。</summary>
public sealed partial class MainViewModel : ViewModelBase
{
    private readonly PlaylistViewModel _playlist;

    public MainViewModel(SearchViewModel search, PlayerViewModel player, LyricViewModel lyric, PlaylistViewModel playlist, RecommendViewModel recommend, BrowseViewModel browse, ArtistViewModel artist, AlbumViewModel album, ArtistSongsPageViewModel artistSongsPage, ArtistAlbumsPageViewModel artistAlbumsPage, UserProfileViewModel userProfile, UserRelationsPageViewModel userRelations, CollectedPlaylistsViewModel collected, RecentPlaybackViewModel recentPlayback, SettingsViewModel settings, AccountViewModel account, PersonalHomeViewModel personalHome, Services.AppStateStore appState, GlobalHotkeyHost? globalHotkeys = null)
    {
        Search = search;
        Player = player;
        Lyric = lyric;
        Playlist = playlist;
        Recommend = recommend;
        Browse = browse;
        Artist = artist;
        Album = album;
        ArtistSongsPage = artistSongsPage;
        ArtistAlbumsPage = artistAlbumsPage;
        UserProfile = userProfile;
        UserProfile.QqLoadFailed += OnQqUserLoadFailed;
        UserRelations = userRelations;
        Collected = collected;
        RecentPlayback = recentPlayback;
        Settings = settings;
        Hotkeys = new HotkeyDialogViewModel(appState, globalHotkeys);
        Account = account;
        PersonalHome = personalHome;
        _playlist = playlist;
        AppState = appState;
        AddAggregateDialog = new AddAggregateDialogViewModel(playlist, appState, OnAggregateConfirmed,
            OnAggregateEditConfirmed);
        AggregateSettingsDialog = new AggregateSettingsDialogViewModel(OnAggregateSettingsSaved);
        LocalPlaylistSettingsDialog = new LocalPlaylistSettingsDialogViewModel(OnLocalPlaylistSettingsSaved);
        CreatePlaylistDialog = new CreatePlaylistDialogViewModel(playlist, OnCreatePlaylistConfirmed,
            OnLocalPlaylistCreated);
        AddSongToPlaylistDialog = new AddSongToPlaylistDialogViewModel(playlist, OnSongAddedToPlaylist);
        LikeSourceDialog = new LikeSourceDialogViewModel(() => IsLikeSourceDialogOpen = false);
        RenamePlaylistDialog = new RenamePlaylistDialogViewModel(playlist, OnRenamePlaylistConfirmed,
            RenameAggregateAsync, OnAggregateRenamed, RenameLocalPlaylistAsync, OnLocalPlaylistRenamed);
        DeletePlaylistDialog = new DeletePlaylistDialogViewModel(playlist, OnDeletePlaylistConfirmed,
            DeleteAggregateAsync, OnAggregateDeleted, DeleteLocalPlaylistAsync, OnLocalPlaylistDeleted);
        // 折叠状态必须先于首次 RebuildShellNavigation 恢复(静态分组头实例随即被导航渲染消费)
        NetEasePlaylistsHeader.IsExpanded = appState.IsNetEaseGroupExpanded;
        QqPlaylistsHeader.IsExpanded = appState.IsQqGroupExpanded;
        RebuildShellNavigation();
        Playlist.Playlists.CollectionChanged += OnPlaylistsChanged;
        Playlist.QqPlaylists.CollectionChanged += OnPlaylistsChanged;
        Playlist.PropertyChanged += OnPlaylistLoginChanged;
        // 歌单页标题跟着"当前打开的歌单"走(顶部横幅),不走导航项文案
        Playlist.PropertyChanged += OnPlaylistTitleChanged;
        // 关注/粉丝名单页的标题在 LoadAsync 里才定,横幅要跟着变
        UserRelations.PropertyChanged += OnUserRelationsTitleChanged;
        // 设置里的渲染开关改了要立刻反映到正在显示的详情页背景上(见 NowPlayingMotionEnabled)
        appState.VisualEffectsChanged += () =>
        {
            OnPropertyChanged(nameof(NowPlayingMotionEnabled));
            OnPropertyChanged(nameof(LyricBlurEnabled));
        };
        // 自己的主页同时容纳两个平台；他人的用户资料仍是独立详情页。
        _activePage = Playlist.HasStoredCredentials ? "PersonalHome" : "Account";
        _selectedNav = ShellNavItems.FirstOrDefault(item => item.Key == _activePage);
        // 登录恢复完成后"自动打开我喜欢的音乐"会切走 ActivePage —— 仅当用户真的停在收藏页
        // 等待时才兜底打开,否则启动即被顶离用户页(实测)。
        Playlist.AutoOpenFavoritesGuard = () => ActivePage == "Favorites";
        if (_activePage == "PersonalHome") _ = PersonalHome.EnsureLoadedAsync();
        if (_activePage != "PersonalHome") _ = Playlist.EnsureQqLoadedAsync(); // 启动恢复 QQ 登录态并拉侧边栏"QQ音乐"分组(失败静默)
    }

    public SearchViewModel Search { get; }
    public PlayerViewModel Player { get; }
    public LyricViewModel Lyric { get; }
    public PlaylistViewModel Playlist { get; }
    public RecommendViewModel Recommend { get; }

    /// <summary>浏览页:两个音源的官方榜单/推荐歌单/新歌混排。</summary>
    public BrowseViewModel Browse { get; }
    public ArtistViewModel Artist { get; }
    public AlbumViewModel Album { get; }
    public ArtistSongsPageViewModel ArtistSongsPage { get; }
    public ArtistAlbumsPageViewModel ArtistAlbumsPage { get; }
    public UserProfileViewModel UserProfile { get; }

    /// <summary>用户页"关注/粉丝"点进来的名单页(两个入口共用这个 VM,Kind 决定拉哪一份)。</summary>
    public UserRelationsPageViewModel UserRelations { get; }
    public CollectedPlaylistsViewModel Collected { get; }
    public RecentPlaybackViewModel RecentPlayback { get; }
    public SettingsViewModel Settings { get; }
    public AccountViewModel Account { get; }
    public PersonalHomeViewModel PersonalHome { get; }

    /// <summary>键盘快捷键设置弹窗 VM(宿主绑定 HotkeyDialogView;打开前 Reload)。</summary>
    public HotkeyDialogViewModel Hotkeys { get; }

    /// <summary>界面状态存储(折叠状态;主窗口大小/位置由 MainWindow 读写同一实例)。</summary>
    public Services.AppStateStore AppState { get; }

    /// <summary>添加聚合歌单对话框 VM(宿主绑定 AddAggregateDialogView;打开前 Refresh)。</summary>
    public AddAggregateDialogViewModel AddAggregateDialog { get; }

    /// <summary>聚合歌单设置对话框 VM(宿主绑定 AggregateSettingsDialogView;打开前 Refresh)。</summary>
    public AggregateSettingsDialogViewModel AggregateSettingsDialog { get; }

    /// <summary>创建歌单对话框 VM(宿主绑定 CreatePlaylistDialogView;打开前按音源 Refresh)。</summary>
    public CreatePlaylistDialogViewModel CreatePlaylistDialog { get; }

    /// <summary>添加当前歌曲到歌单的选择对话框 VM。</summary>
    public AddSongToPlaylistDialogViewModel AddSongToPlaylistDialog { get; }

    /// <summary>综合搜索合并歌曲的“我喜欢”平台选择对话框。</summary>
    public LikeSourceDialogViewModel LikeSourceDialog { get; }

    [ObservableProperty] private DownloadSongDialogViewModel? _downloadSongDialog;
    [ObservableProperty] private bool _isDownloadSongDialogOpen;

    [RelayCommand]
    private void OpenDownloadSongDialog(Models.Song? song)
    {
        if (song is null || song.Source == MusicSource.Local || IsDownloadSongDialogOpen) return;
        DownloadSongDialog ??= new DownloadSongDialogViewModel(
            ServiceLocator.Get<SongDownloadService>(), () => IsDownloadSongDialogOpen = false);
        DownloadSongDialog.Refresh(song, AppState.AudioQuality);
        IsDownloadSongDialogOpen = true;
    }

    /// <summary>重命名歌单对话框 VM(宿主绑定 RenamePlaylistDialogView;打开前按目标歌单 Refresh)。</summary>
    public RenamePlaylistDialogViewModel RenamePlaylistDialog { get; }

    /// <summary>删除歌单确认对话框 VM(宿主绑定 DeletePlaylistDialogView;打开前按目标歌单 Refresh)。</summary>
    public DeletePlaylistDialogViewModel DeletePlaylistDialog { get; }

    public PlaceholderViewModel Placeholder { get; } = new();

    /// <summary>Debug 页 VM(仅 DEBUG 构建有左下角入口可看,Release 无入口不可达)。</summary>
    public DebugViewModel Debug { get; } = new();

    /// <summary>是否 Debug 构建(DEBUG 条件编译):控制侧边栏底部 Debug 入口显隐。</summary>
#if DEBUG
    public bool IsDebug => true;
#else
    public bool IsDebug => false;
#endif

    /// <summary>原版导航结构；首阶段未实现的页面仍进入明确占位页。</summary>
    public IReadOnlyList<NavItemViewModel> NavItems { get; } =
    [
        new("DiscoverHeader", "发现", isHeader: true),
        new("Search", "搜索", ""),
        new("Recommend", "个性推荐", ""),
        new("Browse", "浏览", ""),
        new("PersonalStation", "私人FM", ""),
        new("MyMusicHeader", "我的音乐", isHeader: true),
        new("PersonalHome", "个人主页", ""),
        new("Library", "我的收藏", ""),
        new("CloudDrive", "音乐云盘", ""),
        new("Recents", "最近播放", ""),
    ];

    /// <summary>网易云/QQ 歌单分组标题:在线登录或存在离线快照时显示，由 RebuildShellNavigation 插入。
    /// 头部是静态共享实例,展开/收起状态随实例保留,跨导航重建与登录变化不丢。
    /// 聚合歌单在两者之上:任一音源登录即出现(占位,展开空;"+"后续接入选择两源歌单加入聚合)。</summary>
    private static readonly NavItemViewModel NetEasePlaylistsHeader = new("PlaylistsHeader", "网易云音乐", isHeader: true, isToggleGroup: true, hasAddButton: true, addToolTip: "创建新歌单");
    private static readonly NavItemViewModel QqPlaylistsHeader = new("QqPlaylistsHeader", "QQ音乐", isHeader: true, isToggleGroup: true, hasAddButton: true, addToolTip: "创建新歌单");
    private static readonly NavItemViewModel AggregatePlaylistsHeader = new("AggregatePlaylistsHeader", "聚合歌单", isHeader: true, isToggleGroup: true, hasAddButton: true, addToolTip: "添加歌单到聚合");

    private static readonly NavItemViewModel LocalPlaylistsHeader = new("LocalPlaylistsHeader", "本地音乐", isHeader: true, isToggleGroup: true, hasAddButton: true, addToolTip: "创建本地音乐歌单");

    public ObservableCollection<NavItemViewModel> ShellNavItems { get; } = new();

    /// <summary>收起侧边栏(图标栏)显示的项:只留静态主导航(搜索/个性推荐/浏览/私人FM/我的收藏/音乐云盘/最近播放)。
    /// 歌单子项(含聚合歌单)与分组头都不进图标栏 —— 子项没有图标字形,进了只会渲染成一排"看不见却能点"的空行。</summary>
    public IReadOnlyList<NavItemViewModel> CompactNavItems =>
        ShellNavItems.Where(item => item.IsItem && !item.IsPlaylistChild).ToArray();

    /// <summary>当前导航页键(Home/Recommend/Library/Recents/Favorites/Search/Account/Settings)。
    /// 启动页 = 自己的用户页(uid=0,构造尾部加载);用户页无侧栏选中态(SelectedNav 为 null)。</summary>
    [ObservableProperty] private string _activePage = "User";

    /// <summary>Android 顶部横幅显示当前页名称:优先用导航项文本,歌单子项显示歌单名。</summary>
    public string CurrentPageTitle
    {
        get
        {
            // 歌单详情页(网易云/QQ/聚合/本地/云盘)的标题以**页面自己正在展示的歌单名**为准。
            // 侧栏点歌单子项时 SelectedNav 就是那个子项,下面第二条也能得出同样的名字;
            // 但非侧栏入口(个性推荐卡片、搜索结果、用户主页、歌手页…)打开歌单时,
            // OnActivePageChanged 会把 SelectedNav 自动切到"我喜欢的音乐"导航项
            // (ActivePage 对这些详情页统一是 "Favorites"),拿它的 Label 当标题就会
            // 在歌单页上显示成"我喜欢的音乐"。
            if (ActivePage is "Favorites" or "CloudDrive" && Playlist.PlaylistTitle is { Length: > 0 } playlistTitle)
                return playlistTitle;

            if (SelectedNav is { IsItem: true } nav)
                return nav.Label;

            return ActivePage switch
            {
                "Search" => "搜索",
                "Recommend" => "个性推荐",
                "Browse" => "浏览",
                "PersonalStation" => "私人FM",
                "Library" => "我的收藏",
                "CloudDrive" => "音乐云盘",
                "Recents" => "最近播放",
                "Favorites" => "我喜欢的音乐",
                "Account" => "账号",
                "Settings" => "设置",
                "User" => "个人主页",
                "UserRelations" => UserRelations.Title is { Length: > 0 } relationTitle ? relationTitle : "关注与粉丝",
                "PersonalHome" => "我的音乐",
                "Artist" => "歌手",
                "Album" => "专辑",
                "Debug" => "Debug",
                _ => "ALyricEase",
            };
        }
    }

    /// <summary>正在播放全屏覆盖层。</summary>
    [ObservableProperty] private bool _showNowPlaying;

    /// <summary>
    /// 播放详情页的色团背景是否该漂移 —— 设置里的"启用播放详情界面的动态背景效果" × 详情页是否打开。
    ///
    /// <para>
    /// 必须两条件同时成立。覆盖层在窗口里是**常驻**的（只靠 RenderTransform 移出窗外），
    /// 所以这个背景控件从应用启动起就在视觉树上；不判"详情页是否打开"的话，
    /// 整幅窗口会以屏幕刷新率永远重画下去 ——
    /// 实测首页（详情页关闭）：强制让漂移继续跑 8.16% / CPU 22.5%，加上这道门后 0.95% / 1.81%。
    /// 代价与"看不看得见"无关，钱花在"一直动"上，不在"画出来"上（图层本身只值 2.20%）。
    /// </para>
    ///
    /// 这里同时订阅设置变更（见构造函数）：覆盖层虽然盖住整窗、用户改设置时它必然没打开，
    /// 但"改了就得马上对"这条不该依赖用户的操作顺序 —— 订阅是一行的事。
    /// </summary>
    public bool NowPlayingMotionEnabled => ShowNowPlaying && AppState.DynamicBackground;

    /// <summary>
    /// 歌词行要不要模糊 —— 由设置「性能与体验」决定(最佳质量 = 开,最佳性能 = 关)。
    /// 走 <see cref="AppStateStore.LyricBlurEnabled"/>,不在这里重复解析档位字符串。
    /// 关掉时整块歌词面板不挂 <c>Effect</c>:实测整档省 ≈0.95% GPU(1200×720,4 条带模糊行),
    /// 代价只是文字边缘少了软化,位置/字号/透明度全不变。
    /// </summary>
    public bool LyricBlurEnabled => AppState.LyricBlurEnabled;

    partial void OnShowNowPlayingChanged(bool value) => OnPropertyChanged(nameof(NowPlayingMotionEnabled));

    /// <summary>正在播放页右侧面板(歌词/播放列表互斥,再点一次收起)。</summary>
    [ObservableProperty] private NowPlayingPanel _nowPlayingPanel;

    public bool ShowLyricsPanel => NowPlayingPanel == NowPlayingPanel.Lyrics;

    public bool ShowQueuePanel => NowPlayingPanel == NowPlayingPanel.Queue;

    partial void OnNowPlayingPanelChanged(NowPlayingPanel value)
    {
        OnPropertyChanged(nameof(ShowLyricsPanel));
        OnPropertyChanged(nameof(ShowQueuePanel));
    }

    /// <summary>切换歌词面板(开着播放列表时先收起到歌词,互斥)。</summary>
    [RelayCommand]
    private void ToggleLyricsPanel()
        => NowPlayingPanel = NowPlayingPanel == NowPlayingPanel.Lyrics ? NowPlayingPanel.None : NowPlayingPanel.Lyrics;

    /// <summary>切换播放列表面板(与歌词面板互斥)。</summary>
    [RelayCommand]
    private void ToggleQueuePanel()
        => NowPlayingPanel = NowPlayingPanel == NowPlayingPanel.Queue ? NowPlayingPanel.None : NowPlayingPanel.Queue;

    /// <summary>桌面/中屏侧栏是否完整展开；汉堡按钮在完整栏和图标栏之间切换。</summary>
    [ObservableProperty] private bool _isNavigationExpanded = true;

    public bool IsNavigationCompact => !IsNavigationExpanded;

    partial void OnIsNavigationExpandedChanged(bool value) => OnPropertyChanged(nameof(IsNavigationCompact));

    /// <summary>预留给后续 Android/触控抽屉的状态；当前小尺寸仍遵循原版图标栏。</summary>
    [ObservableProperty] private bool _isNavigationDrawerOpen;

    /// <summary>导航历史不能只记 ActivePage：所有歌单详情都复用 Favorites，
    /// 在歌单之间切换时页面键不会变化。这里只保存轻量领域对象,不让历史栈持有带封面的页面 VM。</summary>
    private sealed record NavigationEntry(
        string Page,
        string? SelectedNavKey,
        PlaylistNavigationSnapshot? PlaylistSnapshot,
        DetailNavigationSnapshot? DetailSnapshot);

    private const int MaxNavigationHistory = 50;
    private readonly List<NavigationEntry> _navigationHistory = new();
    private bool _isGoingBack;
    private bool _selectionNavigationInProgress;
    private bool _suppressSelectedNavNavigation;
    private bool _restoringPlaylistNavigation;

    /// <summary>页面切换动画方向:返回(true)时反向滑动(新页从左进),前进(false)从右进。
    /// 绑定 TransitioningContentControl.IsTransitionReversed。</summary>
    [ObservableProperty] private bool _isTransitionReversed;


    /// <summary>内容区当前页(TransitioningContentControl 按 VM 类型选模板)。
    /// 音乐云盘复用歌单页(PlaylistViewModel 云盘模式,见 OpenCloudAsync);
    /// 私人FM 复用播放器 VM(播放器内 FM 无限流,页面绑定 PlayerViewModel)。</summary>
    public object? CurrentContent => ActivePage switch
    {
        "Recommend" => Recommend,
        "Browse" => Browse,
        "Search" => Search,
        "Favorites" => Playlist,
        "CloudDrive" => Playlist,
        "PersonalStation" => Player,
        "Artist" => Artist,
        "Album" => Album,
        "ArtistSongs" => ArtistSongsPage,
        "ArtistAlbums" => ArtistAlbumsPage,
        "User" => UserProfile,
        "UserRelations" => UserRelations,
        "PersonalHome" => PersonalHome,
        "Library" => Collected,
        "Recents" => RecentPlayback,
        "Settings" => Settings,
        "Account" => Account,
        "Debug" => Debug,
        _ => Placeholder,
    };

    partial void OnActivePageChanging(string? oldValue, string newValue)
    {
        // 导航到其他页面时自动收起正在播放覆盖层(所有导航路径都汇于 ActivePage 变化:
        // 侧栏点击/返回键/程序化开页/防御兜底)。此时详情页的退出滑动动画与页面切换并行。
        ShowNowPlaying = false;

        if (!_isGoingBack && !_selectionNavigationInProgress
            && !string.Equals(oldValue, newValue, StringComparison.Ordinal))
            PushCurrentNavigation();

        // 前进导航已在 PushCurrentNavigation 中留好内存快照并释放；后退没有前进栈，直接丢弃当前页重数据。
        if (oldValue is "Favorites" or "CloudDrive" && newValue != oldValue)
            _playlist.ReleaseCurrentPageData();
        if (newValue != oldValue)
            ReleaseDetailPageData(oldValue);
    }

    partial void OnActivePageChanged(string value)
    {
        // 返回时反向滑动(GoBack 期间 _isGoingBack=true),前进正向
        IsTransitionReversed = _isGoingBack;
        OnPropertyChanged(nameof(CanGoBack));
        // 解码图交给带租约的有界 LRU 管理。切页不整库清空，返回时可直接复用；
        // 超过容量且没有可见 Image 租用的条目会由缓存自动淘汰并释放。
        OnPropertyChanged(nameof(CurrentContent));

        if (value == "Recommend")
            _ = Recommend.EnsureLoadedAsync();

        // 浏览页:榜单/新歌不依赖登录态,首载后不再重复请求(要更新用页面里的"刷新")。
        // 视图每次返回都会新建,滚动位置得先交回给 VM 再重建(否则每次都从顶部开始)。
        if (value == "Browse")
        {
            Browse.RestoreScrollPosition();
            _ = Browse.EnsureLoadedAsync();
        }

        if (value == "Library")
            _ = Playlist.EnsureLibraryOverviewAsync();

        if (value == "PersonalHome")
        {
            PersonalHome.RestoreScrollPosition();
            _ = PersonalHome.EnsureLoadedAsync();
        }

        if (value == "Account")
            _ = Account.RefreshAsync();

        // 经导航菜单/搜索图标重新进入搜索页时回到登录页(单例 VM 的结果状态不跨导航保留,
        // 对齐原版 Frame:菜单导航到 Search 落的是 SearchView 登录页);
        // 页面栈返回(_isGoingBack,如 结果页下钻歌手后 ←)则保留结果上下文
        if (value == "Search" && !_isGoingBack)
            Search.ResetToLanding();

        if (value == "Favorites" && !_restoringPlaylistNavigation)
            _ = _playlist.EnsureLoadedAsync(); // 已存 MUSIC_U 则恢复并打开“我喜欢的音乐”

        if (value == "CloudDrive" && !_restoringPlaylistNavigation)
            _ = _playlist.OpenCloudCommand.ExecuteAsync(null); // 云盘复用歌单页(未登录时由其内部跳过)

        // 从搜索/占位页切回导航项时同步选中;非导航页(搜索/账号/设置)清除选中。
        // 打开具体歌单时 ActivePage 也是 "Favorites",但 SelectedNav 当前是歌单子项,
        // 不能把它重置成“我的收藏”,否则歌单项选中样式会消失。
        if (value == "Favorites" && SelectedNav is { Playlist: not null } or { Aggregate: not null })
            return;

        SetSelectedNavWithoutNavigation(
            IsNavItem(value) ? ShellNavItems.FirstOrDefault(n => n.Key == value) : null);
        OnPropertyChanged(nameof(CurrentPageTitle));
    }

    private static bool IsNavItem(string page) => page is "PersonalHome" or "Search" or "Recommend" or "Browse" or "PersonalStation" or "Library" or "CloudDrive" or "Recents" or "Favorites";

    private bool _shellNavigationRebuildPending;

    private void OnPlaylistsChanged(object? sender, NotifyCollectionChangedEventArgs e) => QueueShellNavigationRebuild();

    private void QueueShellNavigationRebuild()
    {
        if (_shellNavigationRebuildPending) return;
        _shellNavigationRebuildPending = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _shellNavigationRebuildPending = false;
            RebuildShellNavigation();
        }, Avalonia.Threading.DispatcherPriority.Background);
    }

    /// <summary>歌单名变化(打开/切换/退出歌单)同步顶部横幅。加载是异步的:
    /// ActivePage 先切到 "Favorites",歌单名晚一拍才就位,所以不能只在导航变化时算标题。</summary>
    private void OnPlaylistTitleChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PlaylistViewModel.PlaylistTitle))
            OnPropertyChanged(nameof(CurrentPageTitle));
    }

    /// <summary>名单页标题在 LoadAsync 里才定 → 顶部横幅跟着刷新。</summary>
    private void OnUserRelationsTitleChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(UserRelationsPageViewModel.Title))
            OnPropertyChanged(nameof(CurrentPageTitle));
    }

    /// <summary>网易云/QQ 登录态变化 → 重建导航；认证失败时已有离线快照仍保持可见。</summary>
    private void OnPlaylistLoginChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PlaylistViewModel.LibraryOverviewVersion)) QueueShellNavigationRebuild();
        if (e.PropertyName is nameof(PlaylistViewModel.IsLoggedIn) or nameof(PlaylistViewModel.IsQqLoggedIn))
        {
            // 权益按账号算:登录态一变就丢掉上一账号探到的音质上限,否则 SVIP 的 hires 记忆
            // 会被免费账号继承(反过来也一样,免费账号的低上限会让换回来的会员永远提不上去)。
            try { ServiceLocator.Get<MusicCacheService>().ClearServedQualityCeilings(); }
            catch { /* 无宿主环境(Headless/SelfTest)没有注册缓存服务 */ }

            // 登录态变化后刷新各页歌曲行；明确的 VIP/购买权益提前判定，未知状态仍由播放地址兜底。
            Search.RefreshPlayability();
            Playlist.RefreshPlayability();
            Recommend.RefreshPlayability();
            RecentPlayback.RefreshPlayability();
            // 扫码/验证码登录可能先建立登录态、再异步取得会员状态；状态确认后再刷新一次，
            // 让已确认非会员的 VIP 行及时置灰，也让会员账号恢复可点。
            _ = RefreshPlayabilityAfterVipLoadedAsync(
                e.PropertyName == nameof(PlaylistViewModel.IsQqLoggedIn)
                    ? MusicSource.QQ
                    : MusicSource.NetEase);
            Account.SyncLoginState();
            if ((ActivePage == "Account" || ActivePage == "PersonalHome" && !PersonalHome.IsRefreshing) &&
                ((e.PropertyName == nameof(PlaylistViewModel.IsLoggedIn) && Playlist.IsLoggedIn) ||
                 (e.PropertyName == nameof(PlaylistViewModel.IsQqLoggedIn) && Playlist.IsQqLoggedIn)))
                _ = Account.RefreshAsync();
            QueueShellNavigationRebuild();
        }
    }

    private async Task RefreshPlayabilityAfterVipLoadedAsync(MusicSource source)
    {
        try
        {
            await ServiceLocator.Get<MusicApiProvider>().Resolve(source).EnsureVipStatusAsync();
        }
        catch
        {
            // 账号接口瞬时失败时保持“会员未知”可点，由实际播放地址继续兜底。
        }

        Search.RefreshPlayability();
        Playlist.RefreshPlayability();
        Recommend.RefreshPlayability();
        RecentPlayback.RefreshPlayability();
    }

    /// <summary>静态导航 + 在线账号或离线快照的歌单分组(QQ 键加前缀防与网易云 id 撞键)。
    /// 聚合歌单(任一音源登录即显示)置于两个分组之上。歌单子项经 OwnerKey 挂到所属分组头,
    /// 并继承其当前开合态。</summary>
    private void RebuildShellNavigation()
    {
        var desired = new List<NavItemViewModel>();
        foreach (var item in NavItems)
            desired.Add(item);

        var hasNetEaseLibrary = Playlist.IsLoggedIn || Playlist.Playlists.Count > 0;
        var hasQqLibrary = Playlist.IsQqLoggedIn || Playlist.QqPlaylists.Count > 0;

        // 聚合歌单:在线账号或任一来源的离线快照可用时出现。
        if (hasNetEaseLibrary || hasQqLibrary)
        {
            desired.Add(AggregatePlaylistsHeader);
            foreach (var agg in AppState.AggregatePlaylists)
                desired.Add(new NavItemViewModel($"Aggregate:{agg.Id}", agg.Name, "", aggregate: agg)
                {
                    OwnerKey = AggregatePlaylistsHeader.Key,
                    ShowAsChild = AggregatePlaylistsHeader.IsExpanded,
                });
        }

        if (hasNetEaseLibrary)
        {
            desired.Add(NetEasePlaylistsHeader);
            foreach (var playlist in Playlist.Playlists)
                desired.Add(new NavItemViewModel($"Playlist:{playlist.Id}", playlist.Name, "", playlist: playlist)
                {
                    OwnerKey = NetEasePlaylistsHeader.Key,
                    ShowAsChild = NetEasePlaylistsHeader.IsExpanded,
                });
        }

        if (hasQqLibrary)
        {
            desired.Add(QqPlaylistsHeader);
            foreach (var playlist in Playlist.QqPlaylists)
                desired.Add(new NavItemViewModel($"QQPlaylist:{playlist.Id}", playlist.Name, "", playlist: playlist)
                {
                    OwnerKey = QqPlaylistsHeader.Key,
                    ShowAsChild = QqPlaylistsHeader.IsExpanded,
                });
        }

        // 本地音乐分组:不依赖登录,**始终显示分组头**("+"创建入口;没有歌单时也要能创建第一张),
        // 排在 QQ 音乐之后;有歌单时列出子项。
        desired.Add(LocalPlaylistsHeader);
        foreach (var local in AppState.LocalPlaylists)
            desired.Add(new NavItemViewModel($"LocalPlaylist:{local.Id}", local.Name, "", localPlaylist: local)
            {
                OwnerKey = LocalPlaylistsHeader.Key,
                ShowAsChild = LocalPlaylistsHeader.IsExpanded,
            });

        var existing = ShellNavItems.ToDictionary(item => item.Key);
        for (var i = 0; i < desired.Count; i++)
        {
            var next = desired[i];
            if (existing.TryGetValue(next.Key, out var old) && old.Label == next.Label
                && ReferenceEquals(old.Playlist, next.Playlist)
                && ReferenceEquals(old.Aggregate, next.Aggregate)
                && ReferenceEquals(old.LocalPlaylist, next.LocalPlaylist))
                desired[i] = old;
        }
        if (ShellNavItems.SequenceEqual(desired)) return;

        // 集合调整导致 ListBox 重新选中时不得触发导航/重新打开歌单。
        var selectedKey = SelectedNav?.Key;
        var wasSuppressed = _suppressSelectedNavNavigation;
        _suppressSelectedNavNavigation = true;
        try
        {
            CollectionSync.Apply(ShellNavItems, desired);
            if (selectedKey is not null) SelectedNav = ShellNavItems.FirstOrDefault(item => item.Key == selectedKey);
        }
        finally { _suppressSelectedNavNavigation = wasSuppressed; }
        OnPropertyChanged(nameof(CompactNavItems));
    }

    /// <summary>展开/收起一个可折叠分组(聚合歌单/网易云音乐/QQ 音乐)。子项只隐藏不清除:
    /// 已打开的歌单详情页与选中态保持不变;分组头是静态实例,状态跨导航重建保留。</summary>
    [RelayCommand]
    private void ToggleNavGroup(string? key)
    {
        var header = ShellNavItems.FirstOrDefault(i => i.IsHeader && i.Key == key);
        if (header is null) return;
        header.IsExpanded = !header.IsExpanded;
        foreach (var child in ShellNavItems.Where(i => i.OwnerKey == header.Key))
            child.ShowAsChild = header.IsExpanded;

        // 记住折叠状态(state.json 原子小文件,同步写无感)
        switch (header.Key)
        {
            case "PlaylistsHeader": AppState.IsNetEaseGroupExpanded = header.IsExpanded; break;
            case "QqPlaylistsHeader": AppState.IsQqGroupExpanded = header.IsExpanded; break;
        }
        AppState.Save();
    }

    /// <summary>当前选中导航项(ListBox 双向)。</summary>
    [ObservableProperty] private NavItemViewModel? _selectedNav;

    /// <summary>选中导航项即导航。原版 UWP NavigationView 在点击(抬起)时选中;Avalonia ListBox 默认
    /// 按下选中,侧栏由 NavListTapBehavior 延迟到点击(Tapped)再驱动选中(此前试过
    /// InputElement.IsHoldWithMouseEnabled,因"特定导航顺序下歌单子项选中样式不刷新"被关闭),
    /// 触发时机对齐原版:按下不导航、拖走松开不选中、点击在项上才导航。</summary>
    partial void OnSelectedNavChanging(NavItemViewModel? oldValue, NavItemViewModel? newValue)
    {
        if (_isGoingBack || _suppressSelectedNavNavigation
            || newValue is null || newValue.IsHeader || ReferenceEquals(oldValue, newValue))
            return;

        // 必须在属性真正换成新项之前截图，才能保留旧歌单详情。
        _selectionNavigationInProgress = true;
        PushCurrentNavigation();
    }

    partial void OnSelectedNavChanged(NavItemViewModel? value)
    {
        if (_suppressSelectedNavNavigation || value is null || value.IsHeader) return;
        try
        {
            OnPropertyChanged(nameof(CurrentPageTitle));
            // 中/小屏抽屉内点击导航项后自动收起(原版 NavigationView Compact/Minimal 语义:选中即收起抽屉)
            IsNavigationDrawerOpen = false;
            if (value.LocalPlaylist is { } localPlaylist)
            {
                // 本地音乐歌单:曲目即时可得,无网络参与
                ActivePage = "Favorites";
                Playlist.OpenLocalPlaylistCommand.Execute(localPlaylist);
                return;
            }
            if (value.Aggregate is { } aggregate)
            {
                // 聚合歌单:合并各成员歌单曲目展示(复用歌单详情页)
                ActivePage = "Favorites";
                Playlist.OpenAggregateCommand.Execute(aggregate);
                return;
            }
            if (value.Playlist is { } playlist)
            {
                // 按 Playlist.Source 路由:QQ 歌单走一次拉全量,网易云维持 trackIds 增量加载
                if (playlist.Playlist.Source == MusicSource.QQ)
                    OpenShellQqPlaylistCommand.Execute(playlist);
                else
                    OpenShellPlaylistCommand.Execute(playlist);
                return;
            }

            ActivePage = value.Key;
        }
        finally
        {
            _selectionNavigationInProgress = false;
        }
    }

    public bool CanGoBack => _navigationHistory.Count > 0;

    [RelayCommand]
    private void GoBack()
    {
        // 搜索页内层级返回:结果页 ← 先回登录页(标题栏 ←),登录页 ← 才弹页面栈
        if (ActivePage == "Search" && Search.HasSearched)
        {
            Search.BackToLandingCommand.Execute(null);
            return;
        }
        if (_navigationHistory.Count == 0) return;
        IsNavigationDrawerOpen = false;
        _isGoingBack = true;
        try
        {
            var last = _navigationHistory.Count - 1;
            var entry = _navigationHistory[last];
            _navigationHistory.RemoveAt(last);
            OnPropertyChanged(nameof(CanGoBack));
            if (ActivePage is "Favorites" or "CloudDrive")
                Playlist.ReleaseCurrentPageData();
            ReleaseDetailPageData(ActivePage);
            RestoreNavigation(entry);
        }
        finally
        {
            _isGoingBack = false;
            OnPropertyChanged(nameof(CanGoBack));
        }
    }

    /// <summary>系统返回的统一入口(Android 返回手势/三大金刚键返回键;桌面端 Esc、鼠标返回键也可复用)。
    /// 一次调用只消费层级最上的一项,顺序与宿主 XAML 的声明顺序相反(声明靠后者盖在上层):
    /// 对话框 → [正在播放页右侧子面板] → 正在播放覆盖层 → 导航抽屉 → 页面栈。
    /// </summary>
    /// <param name="includeNowPlayingPanels">
    /// 详情页的歌词/播放列表面板要不要先吃一次返回。桌面鼠标侧键传 false:这两个面板是**页面内的开关**,
    /// 不是独立一层页面,侧键在用户心里就是"退一层页面";先去关面板会让侧键看起来"按了没反应"
    /// (整个详情页还盖在上面),与同一台机器上的 Esc 也不一致(Esc 直接收起详情页,见 NowPlayingView 的 HotKey)。
    /// Android 返回手势保持 true:那里面板是抽拉层,手势先收层才符合移动端习惯。
    /// </param>
    /// <returns>true 表示本次返回已被应用消费,宿主应阻止系统默认行为(结束 Activity / 关闭窗口)。</returns>
    public bool TryHandleBack(bool includeNowPlayingPanels = true)
    {
        if (IsErrorDialogOpen)
        {
            CloseErrorDialogCommand.Execute(null);
            return true;
        }

        // 优先关闭最上层的设置弹窗。
        if (IsHotkeyDialogOpen)
        {
            // 录音中由 HotkeyDialogView 自己吞掉 Esc(取消改键),走到这里说明只是在看列表
            CloseHotkeyDialogCommand.Execute(null);
            return true;
        }

        if (IsDownloadSongDialogOpen)
        {
            DownloadSongDialog?.CloseCommand.Execute(null);
            return true;
        }

        if (IsLikeSourceDialogOpen)
        {
            CloseLikeSourceDialogCommand.Execute(null);
            return true;
        }

        // 更新弹窗声明在所有弹层最后(盖在最上) ⇒ 返回链最先消费
        if (IsUpdateDialogOpen)
        {
            CloseUpdateDialogCommand.Execute(null);
            return true;
        }

        // 清除缓存弹层声明在所有弹层最后(盖在最上) ⇒ 返回链最先消费
        if (IsClearCacheDialogOpen)
        {
            CloseClearCacheDialogCommand.Execute(null);
            return true;
        }

        // 设备选择弹层声明在所有弹层最后(盖在最上) ⇒ 返回链最先消费
        if (IsDesktopLyricDialogOpen)
        {
            CloseDesktopLyricDialogCommand.Execute(null);
            return true;
        }

        if (IsAudioDeviceDialogOpen)
        {
            CloseAudioDeviceDialogCommand.Execute(null);
            return true;
        }

        // 代理设置弹层与设备弹层同层(声明在其后),返回链紧跟其后消费
        if (IsProxySettingsDialogOpen)
        {
            CloseProxySettingsDialogCommand.Execute(null);
            return true;
        }

        if (IsAddSongToPlaylistDialogOpen)
        {
            CloseAddSongToPlaylistDialogCommand.Execute(null);
            return true;
        }

        if (IsAggregateSettingsDialogOpen)
        {
            CloseAggregateSettingsDialogCommand.Execute(null);
            return true;
        }

        if (IsAggregateDialogOpen)
        {
            CloseAggregateDialogCommand.Execute(null);
            return true;
        }

        if (IsLoginDialogOpen)
        {
            CloseLoginDialogCommand.Execute(null);
            return true;
        }

        if (IsCreatePlaylistDialogOpen)
        {
            CloseCreatePlaylistDialogCommand.Execute(null);
            return true;
        }

        if (IsRenamePlaylistDialogOpen)
        {
            CloseRenamePlaylistDialogCommand.Execute(null);
            return true;
        }

        if (IsDeletePlaylistDialogOpen)
        {
            CloseDeletePlaylistDialogCommand.Execute(null);
            return true;
        }

        // 正在播放页的歌词/播放列表面板先于覆盖层本身收起(Android 抽拉层的习惯)。
        // ⚠ 必须同时判 ShowNowPlaying:面板状态**跟着详情页保留**(覆盖层收起只是移出窗外,面板不清空,
        // 下次进来还是上次的样子)⇒ 少了这一条,残留的 Lyrics/Queue 会在别的页面把第一次返回吃掉。
        if (includeNowPlayingPanels && ShowNowPlaying && NowPlayingPanel != NowPlayingPanel.None)
        {
            NowPlayingPanel = NowPlayingPanel.None;
            return true;
        }

        if (ShowNowPlaying)
        {
            CloseNowPlayingCommand.Execute(null);
            return true;
        }

        if (IsNavigationDrawerOpen)
        {
            CloseNavigationDrawerCommand.Execute(null);
            return true;
        }

        // 搜索页内层级返回:结果页先回登录页,登录页才真正弹页面栈(原版 Frame 中两页同属搜索)
        if (ActivePage == "Search" && Search.HasSearched)
        {
            Search.BackToLandingCommand.Execute(null);
            return true;
        }

        if (CanGoBack)
        {
            GoBackCommand.Execute(null);
            return true;
        }

        // 防御性兜底：只要视觉上不在首页(启动页 = 用户页),就绝不能因历史缺失直接退出界面。
        // 正常导航都会命中上面的历史；该分支覆盖恢复状态或后续新增页面漏记历史的情况。
        if (!string.Equals(ActivePage, "PersonalHome", StringComparison.Ordinal))
        {
            _isGoingBack = true;
            try
            {
                ActivePage = "PersonalHome";
                SetSelectedNavWithoutNavigation(ShellNavItems.FirstOrDefault(n => n.Key == "PersonalHome"));
            }
            finally
            {
                _isGoingBack = false;
            }
            return true;
        }

        return false;
    }

    private void PushCurrentNavigation()
    {
        if (_navigationHistory.Count == MaxNavigationHistory)
        {
            Playlist.DiscardNavigationSnapshot(_navigationHistory[0].PlaylistSnapshot);
            DiscardDetailNavigationSnapshot(_navigationHistory[0].DetailSnapshot);
            _navigationHistory.RemoveAt(0);
        }

        var playlistSnapshot = ActivePage is "Favorites" or "CloudDrive"
            ? Playlist.CaptureAndReleaseNavigationSnapshot()
            : null;
        var detailSnapshot = CaptureDetailNavigationSnapshot(ActivePage);
        _navigationHistory.Add(new NavigationEntry(
            ActivePage,
            SelectedNav?.Key,
            playlistSnapshot,
            detailSnapshot));
        OnPropertyChanged(nameof(CanGoBack));
    }

    private void RestoreNavigation(NavigationEntry entry)
    {
        _restoringPlaylistNavigation = entry.PlaylistSnapshot is not null;
        try
        {
            ActivePage = entry.Page;
            SetSelectedNavWithoutNavigation(
                entry.SelectedNavKey is null
                    ? null
                    : ShellNavItems.FirstOrDefault(n => n.Key == entry.SelectedNavKey));
        }
        finally
        {
            _restoringPlaylistNavigation = false;
        }

        if (entry.PlaylistSnapshot is { } snapshot)
            _ = Playlist.RestoreNavigationSnapshotAsync(snapshot);
        if (entry.DetailSnapshot is { } detailSnapshot)
            RestoreDetailNavigationSnapshot(detailSnapshot);
    }

    private DetailNavigationSnapshot? CaptureDetailNavigationSnapshot(string page) => page switch
    {
        "Artist" => Artist.CaptureAndReleaseNavigationSnapshot(),
        "Album" => Album.CaptureAndReleaseNavigationSnapshot(),
        "ArtistSongs" => ArtistSongsPage.CaptureAndReleaseNavigationSnapshot(),
        "ArtistAlbums" => ArtistAlbumsPage.CaptureAndReleaseNavigationSnapshot(),
        "User" => UserProfile.CaptureAndReleaseNavigationSnapshot(),
        "UserRelations" => UserRelations.CaptureAndReleaseNavigationSnapshot(),
        _ => null,
    };

    private void ReleaseDetailPageData(string? page)
    {
        switch (page)
        {
            case "Artist": Artist.ReleaseCurrentPageData(); break;
            case "Album": Album.ReleaseCurrentPageData(); break;
            case "ArtistSongs": ArtistSongsPage.ReleaseCurrentPageData(); break;
            case "ArtistAlbums": ArtistAlbumsPage.ReleaseCurrentPageData(); break;
            case "User": UserProfile.ReleaseCurrentPageData(); break;
            case "UserRelations": UserRelations.ReleaseCurrentPageData(); break;
        }
    }

    private void RestoreDetailNavigationSnapshot(DetailNavigationSnapshot snapshot)
    {
        _ = snapshot.Kind switch
        {
            DetailPageKind.Artist => Artist.RestoreNavigationSnapshotAsync(snapshot),
            DetailPageKind.Album => Album.RestoreNavigationSnapshotAsync(snapshot),
            DetailPageKind.ArtistSongs => ArtistSongsPage.RestoreNavigationSnapshotAsync(snapshot),
            DetailPageKind.ArtistAlbums => ArtistAlbumsPage.RestoreNavigationSnapshotAsync(snapshot),
            DetailPageKind.User => UserProfile.RestoreNavigationSnapshotAsync(snapshot),
            DetailPageKind.UserFollowing or DetailPageKind.UserFollowers
                => UserRelations.RestoreNavigationSnapshotAsync(snapshot),
            _ => Task.CompletedTask,
        };
    }

    private void DiscardDetailNavigationSnapshot(DetailNavigationSnapshot? snapshot)
    {
        if (snapshot is null) return;
        switch (snapshot.Kind)
        {
            case DetailPageKind.Artist: Artist.DiscardNavigationSnapshot(snapshot); break;
            case DetailPageKind.Album: Album.DiscardNavigationSnapshot(snapshot); break;
            case DetailPageKind.ArtistSongs: ArtistSongsPage.DiscardNavigationSnapshot(snapshot); break;
            case DetailPageKind.ArtistAlbums: ArtistAlbumsPage.DiscardNavigationSnapshot(snapshot); break;
            case DetailPageKind.User: UserProfile.DiscardNavigationSnapshot(snapshot); break;
            case DetailPageKind.UserFollowing or DetailPageKind.UserFollowers:
                UserRelations.DiscardNavigationSnapshot(snapshot); break;
        }
    }

    private void SetSelectedNavWithoutNavigation(NavItemViewModel? value)
    {
        _suppressSelectedNavNavigation = true;
        try
        {
            SelectedNav = value;
            OnPropertyChanged(nameof(CurrentPageTitle));
        }
        finally
        {
            _suppressSelectedNavNavigation = false;
        }
    }

    /// <summary>内容区右上搜索图标。</summary>
    [RelayCommand] private void GoSearch() => ActivePage = "Search";

    [RelayCommand]
    private void OpenShellPlaylist(PlaylistItemViewModel? playlist)
    {
        if (playlist is null) return;
        PreserveOpenPlaylistBeforeReplacement();
        ActivePage = "Favorites";
        Playlist.OpenPlaylistCommand.Execute(playlist);
    }

    /// <summary>侧边栏打开 QQ 歌单:同样复用歌单详情页(Favorites),由 QQ 客户端一次拉全量曲目。</summary>
    [RelayCommand]
    private void OpenShellQqPlaylist(PlaylistItemViewModel? playlist)
    {
        if (playlist is null) return;
        PreserveOpenPlaylistBeforeReplacement();
        ActivePage = "Favorites";
        Playlist.OpenQqPlaylistCommand.Execute(playlist);
    }

    /// <summary>非侧栏入口(用户页/收藏页/推荐页等)的统一打开口:按歌单音源自动路由。
    /// ⚠ 必须经这里,不能写死 OpenShellPlaylistCommand —— QQ 歌单 tid 丢给网易云的
    /// GetPlaylistTrackOverviewAsync 必然失败(2026-10-03 实测:用户页点"听歌吧"空白,侧栏正常)。</summary>
    public void OpenShellPlaylistAuto(PlaylistItemViewModel? playlist)
    {
        if (playlist is null) return;
        if (playlist.Playlist.Source == MusicSource.QQ)
            OpenShellQqPlaylistCommand.Execute(playlist);
        else
            OpenShellPlaylistCommand.Execute(playlist);
    }

    private void PreserveOpenPlaylistBeforeReplacement()
    {
        if ((ActivePage is "Favorites" or "CloudDrive") && Playlist.HasRetainedPageData)
            PushCurrentNavigation();
    }

    /// <summary>歌单行/专辑行点击歌手 → 歌手页。</summary>
    [RelayCommand]
    private async Task OpenArtistAsync(long? artistId)
    {
        if (artistId is null or 0) return;
        // ⚠ 覆盖层只在 ActivePage 变化时自动收起(见 OnActivePageChanging)。同页导航 —— 例如在
        // 歌手页打开播放详情页、从"表演者"里再点同一位 —— 页面键不变,收起只能放在命令入口,
        // 否则整个动作看起来"点了没反应"。
        ShowNowPlaying = false;
        // 已经停在这位歌手的页面上:只收覆盖层,不重拉(见 ArtistViewModel.IsShowing)。
        if (Artist.IsShowing(artistId.Value)) return;
        PreserveDetailBeforeReplacement("Artist", Artist.HasRetainedPageData);
        ActivePage = "Artist";
        try { await Artist.LoadAsync(artistId.Value); }
        catch { /* 网络失败:停留在歌手页空内容 */ }
    }

    /// <summary>uid=0 打开自己的跨平台主页；具体 uid 打开网易云用户详情。</summary>
    [RelayCommand]
    private async Task OpenUserAsync(long? uid)
    {
        if (uid is null or 0)
        {
            ActivePage = "PersonalHome";
            await PersonalHome.EnsureLoadedAsync();
            return;
        }
        PreserveDetailBeforeReplacement("User", UserProfile.HasRetainedPageData);
        ActivePage = "User";
        try { await UserProfile.LoadAsync(uid ?? 0); }
        catch { /* 网络失败:停留在用户页空内容 */ }
    }

    /// <summary>打开 QQ 用户页:euin 为空/缺省 = 自己(侧栏/歌单创建者);
    /// 传入搜索结果里的 encrypt_uin = 他人主页(网页 /n/ryqq_v2/profile 同源)。</summary>
    [RelayCommand]
    private async Task OpenQqUserAsync(string? euin)
    {
        PreserveDetailBeforeReplacement("User", UserProfile.HasRetainedPageData);
        ActivePage = "User";
        if (string.IsNullOrEmpty(euin))
            await UserProfile.LoadQqAsync();
        else
            await UserProfile.LoadQqUserAsync(euin);
    }

    /// <summary>用户页"关注 · 粉丝" → 名单页(页内 Tabs 切换两份名单)。网易云按 uid 拉,
    /// QQ 按 encrypt_uin(空 = 自己),QQ 的关系名单接口需登录。
    /// 快照由 OnActivePageChanging 统一保留(页面键会从 User 换走)。</summary>
    public void OpenUserRelations(MusicSource source, long userId, string encryptUin,
        UserRelationKind kind, string ownerName, int followingTotal, int followersTotal)
    {
        if (source == MusicSource.NetEase && userId == 0) return;
        ActivePage = "UserRelations";
        _ = UserRelations.LoadAsync(
            source, userId, encryptUin, kind, ownerName, followingTotal, followersTotal);
    }

    /// <summary>QQ 音乐曲目点击歌手 → 歌手页(按 singer mid)。</summary>
    [RelayCommand]
    private async Task OpenQqArtistAsync(string? singerMid)
    {
        if (string.IsNullOrEmpty(singerMid)) return;
        // 同 OpenArtistAsync:同页导航不会触发 ActivePage 变化,覆盖层得在这里收。
        ShowNowPlaying = false;
        if (Artist.IsShowingQq(singerMid)) return;
        PreserveDetailBeforeReplacement("Artist", Artist.HasRetainedPageData);
        ActivePage = "Artist";
        try { await Artist.LoadQqAsync(singerMid); }
        catch { /* 网络失败:停留在歌手页空内容 */ }
    }

    /// <summary>歌单行/歌手页点击专辑 → 专辑页。</summary>
    [RelayCommand]
    private async Task OpenAlbumAsync(long? albumId)
    {
        if (albumId is null or 0) return;
        // 同 OpenArtistAsync:从正在播放页点"专辑"可能点的就是当前这张。
        ShowNowPlaying = false;
        if (Album.IsShowing(albumId.Value)) return;
        PreserveDetailBeforeReplacement("Album", Album.HasRetainedPageData);
        ActivePage = "Album";
        try { await Album.LoadAsync(albumId.Value); }
        catch { /* 网络失败:停留在专辑页空内容 */ }
    }

    /// <summary>QQ 音乐曲目点击专辑 → 专辑页(按 album mid)。</summary>
    [RelayCommand]
    private async Task OpenQqAlbumAsync(string? albumMid)
    {
        if (string.IsNullOrEmpty(albumMid)) return;
        ShowNowPlaying = false;
        if (Album.IsShowingQq(albumMid)) return;
        PreserveDetailBeforeReplacement("Album", Album.HasRetainedPageData);
        ActivePage = "Album";
        try { await Album.LoadQqAsync(albumMid); }
        catch { /* 网络失败:停留在专辑页空内容 */ }
    }

    /// <summary>按音源自动路由的专辑跳转(浏览页「关注新专」卡与歌曲菜单共用):
    /// 网易云按数字 id、QQ 按 album mid。缺目标时静默返回,停在当前页。</summary>
    public async Task OpenAlbumAutoAsync(Models.Song song)
    {
        if (song.Source == MusicSource.QQ)
        {
            if (song.AlbumMid.Length > 0) await OpenQqAlbumCommand.ExecuteAsync(song.AlbumMid);
        }
        else if (song.AlbumId != 0)
        {
            await OpenAlbumCommand.ExecuteAsync(song.AlbumId);
        }
    }

    /// <summary>歌手页"热门歌曲·查看更多" → 全部歌曲页(流式分页)。</summary>
    [RelayCommand]
    private async Task OpenArtistSongsPageAsync(ArtistPageRef? artistRef)
    {
        if (artistRef is null) return;
        PreserveDetailBeforeReplacement("ArtistSongs", ArtistSongsPage.HasRetainedPageData);
        ActivePage = "ArtistSongs";
        try { await ArtistSongsPage.LoadAsync(artistRef); }
        catch { /* 网络失败:停留在页面空内容 */ }
    }

    /// <summary>歌手页"专辑·查看更多" → 全部专辑页(流式分页)。</summary>
    [RelayCommand]
    private async Task OpenArtistAlbumsPageAsync(ArtistPageRef? artistRef)
    {
        if (artistRef is null) return;
        PreserveDetailBeforeReplacement("ArtistAlbums", ArtistAlbumsPage.HasRetainedPageData);
        ActivePage = "ArtistAlbums";
        try { await ArtistAlbumsPage.LoadAsync(artistRef); }
        catch { /* 网络失败:停留在页面空内容 */ }
    }

    private void PreserveDetailBeforeReplacement(string page, bool hasRetainedPageData)
    {
        if (ActivePage == page && hasRetainedPageData)
            PushCurrentNavigation();
    }

    [RelayCommand] private void ToggleNavigationExpanded() => IsNavigationExpanded = !IsNavigationExpanded;

    [RelayCommand] private void ToggleNavigationDrawer() => IsNavigationDrawerOpen = !IsNavigationDrawerOpen;

    [RelayCommand] private void CloseNavigationDrawer() => IsNavigationDrawerOpen = false;

    [RelayCommand]
    private void NavigateCompact(NavItemViewModel? item)
    {
        if (item is { IsItem: true }) SelectedNav = item;
    }

    [RelayCommand] private void GoAccount()
    {
        IsNavigationDrawerOpen = false;
        ActivePage = "Account";
    }

    [RelayCommand] private void GoSettings()
    {
        IsNavigationDrawerOpen = false;
        ActivePage = "Settings";
    }

    /// <summary>登录对话框(WinUI3 ContentDialog 式窗口内弹层):true=显示。代替原独立 LoginWindow。</summary>
    [ObservableProperty] private bool _isLoginDialogOpen;

    /// <summary>打开登录对话框:清掉上一次失败信息,总是以干净态出现。</summary>
    [RelayCommand]
    private void OpenLoginDialog()
    {
        Playlist.CancelLoginActivities();
        Playlist.Message = null;
        IsLoginDialogOpen = true;
    }

    /// <summary>红心等账号操作发现未登录/凭证失效时打开登录弹层:定位到指定音源的标签
    /// (null=保持默认网易云标签);hint 非空(凭证失效)时在弹层底部显示提示 ——
    /// OpenLoginDialog 统一清空提示,此处随后补上。</summary>
    public void OpenLoginDialogFor(MusicSource? source, string? hint = null)
    {
        OpenLoginDialogCommand.Execute(null);
        if (source == MusicSource.QQ) Playlist.IsQQLoginTab = true;
        else if (source == MusicSource.NetEase) Playlist.IsQQLoginTab = false;
        if (hint is { Length: > 0 }) Playlist.Message = hint;
    }

    /// <summary>关闭登录对话框(取消/Esc;登录成功由 MainWindow 监听 IsLoggedIn 自动关闭)。</summary>
    [RelayCommand]
    private void CloseLoginDialog()
    {
        IsLoginDialogOpen = false;
        Playlist.CancelLoginActivities();
    }

    // ---- 添加聚合歌单对话框 ----

    /// <summary>添加聚合歌单对话框(WinUI3 ContentDialog 式窗口内弹层):true=显示。</summary>
    [ObservableProperty] private bool _isAggregateDialogOpen;

    /// <summary>本地音乐歌单设置弹窗 VM(封面自定义;弹窗宿主绑定)。</summary>
    public LocalPlaylistSettingsDialogViewModel LocalPlaylistSettingsDialog { get; }

    /// <summary>分组头"+"统一入口:聚合歌单=添加成员歌单;网易云/QQ 音乐=创建该源歌单(占位,API 待接入)。</summary>
    [RelayCommand]
    private void NavHeaderAdd(string? key)
    {
        if (key == AggregatePlaylistsHeader.Key)
            OpenAggregateDialog();
        else if (key == NetEasePlaylistsHeader.Key)
            OpenCreatePlaylistDialog(MusicSource.NetEase);
        else if (key == QqPlaylistsHeader.Key)
            OpenCreatePlaylistDialog(MusicSource.QQ);
        else if (key == LocalPlaylistsHeader.Key)
        {
            CreatePlaylistDialog.RefreshLocal();
            IsCreatePlaylistDialogOpen = true;
        }
    }

    /// <summary>创建歌单弹窗状态(WinUI3 ContentDialog 式窗口内弹层,宿主 MainWindow 绑定)。</summary>
    [ObservableProperty] private bool _isCreatePlaylistDialogOpen;

    /// <summary>打开创建歌单对话框:按音源重置输入;未登录该音源时改弹登录弹窗引导。</summary>
    [RelayCommand]
    private void OpenCreatePlaylistDialog(MusicSource source)
    {
        var loggedIn = source == MusicSource.QQ ? Playlist.IsQqLoggedIn : Playlist.IsLoggedIn;
        if (!loggedIn)
        {
            OpenLoginDialogCommand.Execute(null);
            return;
        }
        CreatePlaylistDialog.Refresh(source);
        IsCreatePlaylistDialogOpen = true;
    }

    [RelayCommand] private void CloseCreatePlaylistDialog() => IsCreatePlaylistDialogOpen = false;

    // ---- 添加歌曲到歌单对话框 ----

    /// <summary>播放条“添加到歌单”的窗口内模态层状态。</summary>
    [ObservableProperty] private bool _isAddSongToPlaylistDialogOpen;

    [RelayCommand]
    private void OpenAddSongToPlaylistDialog(Models.Song? song)
    {
        if (song is null) return;
        AddSongToPlaylistDialog.Refresh(song);
        IsAddSongToPlaylistDialogOpen = true;
    }

    [RelayCommand]
    private void CloseAddSongToPlaylistDialog() => IsAddSongToPlaylistDialogOpen = false;

    private void OnSongAddedToPlaylist() => IsAddSongToPlaylistDialogOpen = false;

    // ---- 综合搜索红心平台选择对话框 ----

    [ObservableProperty] private bool _isLikeSourceDialogOpen;

    public void OpenLikeSourceDialog(SongItemViewModel? song)
    {
        if (song is null || !song.HasMultipleLikeSources) return;
        LikeSourceDialog.Refresh(song);
        IsLikeSourceDialogOpen = true;
    }

    [RelayCommand]
    private void CloseLikeSourceDialog() => IsLikeSourceDialogOpen = false;

    // ---- 重命名歌单对话框 ----

    /// <summary>重命名歌单弹窗状态(WinUI3 ContentDialog 式窗口内弹层,宿主 MainWindow 绑定)。</summary>
    [ObservableProperty] private bool _isRenamePlaylistDialogOpen;

    /// <summary>打开重命名歌单对话框(侧栏歌单子项右键):预填当前名;
    /// 红心集合不可改名(菜单已隐藏,此处双保险),非本人歌单由服务端拒绝。</summary>
    [RelayCommand]
    private void OpenRenamePlaylistDialog(PlaylistItemViewModel? item)
    {
        if (item is null || _playlist.IsLikedPlaylist(item.Playlist)) return;
        RenamePlaylistDialog.Refresh(item);
        IsRenamePlaylistDialogOpen = true;
    }

    /// <summary>打开重命名对话框(聚合歌单子项右键;同一弹窗,目标为本地聚合实体)。</summary>
    [RelayCommand]
    private void OpenRenameAggregateDialog(Models.AggregatePlaylist? aggregate)
    {
        if (aggregate is null) return;
        RenamePlaylistDialog.Refresh(aggregate);
        IsRenamePlaylistDialogOpen = true;
    }

    [RelayCommand] private void CloseRenamePlaylistDialog() => IsRenamePlaylistDialogOpen = false;

    /// <summary>重命名成功回调:关弹窗,后台刷新对应侧栏分组;打开中的详情页随刷新换新实例。</summary>
    private void OnRenamePlaylistConfirmed(PlaylistItemViewModel item)
    {
        IsRenamePlaylistDialogOpen = false;
        _ = _playlist.RefreshAfterRenameAsync(item);
    }

    /// <summary>聚合重命名回调:换实例/持久化/侧栏重建已在 RenameAggregateAsync 完成,这里只关弹窗。</summary>
    private void OnAggregateRenamed(Models.AggregatePlaylist aggregate) => IsRenamePlaylistDialogOpen = false;

    /// <summary>聚合歌单重命名(本地实体):Name 为 init-only,原位换新实例持久化;
    /// 打开中的详情页同步换引用并更新标题,侧栏经重建刷新标签。</summary>
    private Task RenameAggregateAsync(Models.AggregatePlaylist aggregate, string newName)
    {
        var idx = AppState.AggregatePlaylists.IndexOf(aggregate);
        if (idx >= 0)
        {
            var fresh = new Models.AggregatePlaylist
            {
                Id = aggregate.Id,
                Name = newName,
                SourceOrder = aggregate.SourceOrder,
                Members = aggregate.Members,
            };
            AppState.AggregatePlaylists[idx] = fresh;
            AppState.Save();
            _playlist.ApplyAggregateRename(aggregate, fresh);
            RebuildShellNavigation();
        }
        return Task.CompletedTask;
    }

    // ---- 删除歌单对话框 ----

    /// <summary>删除歌单确认弹窗状态(WinUI3 ContentDialog 式窗口内弹层,宿主 MainWindow 绑定)。</summary>
    [ObservableProperty] private bool _isDeletePlaylistDialogOpen;

    /// <summary>打开删除歌单确认对话框(侧栏歌单子项右键):红心集合不可删
    /// (菜单已隐藏,此处双保险),收藏的非本人歌单由服务端拒绝。</summary>
    [RelayCommand]
    private void OpenDeletePlaylistDialog(PlaylistItemViewModel? item)
    {
        if (item is null || _playlist.IsLikedPlaylist(item.Playlist)) return;
        DeletePlaylistDialog.Refresh(item);
        IsDeletePlaylistDialogOpen = true;
    }

    /// <summary>打开删除确认对话框(聚合歌单子项右键;同一弹窗,目标为本地聚合实体)。</summary>
    [RelayCommand]
    private void OpenDeleteAggregateDialog(Models.AggregatePlaylist? aggregate)
    {
        if (aggregate is null) return;
        DeletePlaylistDialog.Refresh(aggregate);
        IsDeletePlaylistDialogOpen = true;
    }

    [RelayCommand] private void CloseDeletePlaylistDialog() => IsDeletePlaylistDialogOpen = false;

    /// <summary>删除成功回调:关弹窗,后台刷新对应侧栏分组;被删歌单若正打开,详情页回占位态。</summary>
    private void OnDeletePlaylistConfirmed(PlaylistItemViewModel item)
    {
        IsDeletePlaylistDialogOpen = false;
        _ = _playlist.RefreshAfterDeleteAsync(item);
    }

    /// <summary>聚合删除回调:移除/持久化/详情清理已在 DeleteAggregateAsync 完成,这里只关弹窗。</summary>
    private void OnAggregateDeleted(Models.AggregatePlaylist aggregate) => IsDeletePlaylistDialogOpen = false;

    /// <summary>聚合歌单删除(本地实体):仅移除聚合与成员引用(持久化于 state.json),
    /// 成员歌单本身不受影响;打开中的聚合详情页清空回占位态。</summary>
    private Task DeleteAggregateAsync(Models.AggregatePlaylist aggregate)
    {
        if (AppState.AggregatePlaylists.Remove(aggregate))
        {
            PlaylistCoverStore.Delete("agg-" + aggregate.Id);
            AppState.Save();
            if (ReferenceEquals(Playlist.CurrentAggregate, aggregate))
                _playlist.CloseAggregateDetail();
            RebuildShellNavigation();
        }
        return Task.CompletedTask;
    }

    /// <summary>打开"选择成员歌单"对话框(聚合歌单子项右键;添加弹窗的编辑模式,预勾现有成员)。</summary>
    [RelayCommand]
    private void OpenEditAggregateDialog(Models.AggregatePlaylist? aggregate)
    {
        if (aggregate is null) return;
        AddAggregateDialog.Refresh(aggregate);
        IsAggregateDialogOpen = true;
    }

    /// <summary>成员选择保存回调:按 Id 原位换新实例持久化;若该聚合正打开,重开刷新合并曲目
    /// (成员/顺序可能变化),否则仅重建侧栏标签。</summary>
    private void OnAggregateEditConfirmed(Models.AggregatePlaylist updated)
    {
        IsAggregateDialogOpen = false;
        var original = AppState.AggregatePlaylists.FirstOrDefault(a => a.Id == updated.Id);
        if (original is null) return;
        var idx = AppState.AggregatePlaylists.IndexOf(original);
        AppState.AggregatePlaylists[idx] = updated;
        AppState.Save();
        if (ReferenceEquals(Playlist.CurrentAggregate, original))
            Playlist.OpenAggregateCommand.Execute(updated); // 重开:成员变了,合并曲目需重拉
        RebuildShellNavigation();
    }

    /// <summary>创建成功回调:关弹窗,后台刷新侧栏歌单分组并打开新歌单(复用歌单详情页)。</summary>
    private void OnCreatePlaylistConfirmed(Models.Playlist created)
    {
        IsCreatePlaylistDialogOpen = false;
        _ = OpenCreatedPlaylistAsync(created);
    }

    private async Task OpenCreatedPlaylistAsync(Models.Playlist created)
    {
        try
        {
            if (created.Source == MusicSource.QQ)
            {
                await Playlist.ReloadQqPlaylistsAsync();
                var item = Playlist.QqPlaylists.FirstOrDefault(p => p.Playlist.Id == created.Id);
                if (item is not null) OpenShellQqPlaylistCommand.Execute(item);
            }
            else
            {
                await Playlist.ReloadNetEasePlaylistsAsync();
                var item = Playlist.Playlists.FirstOrDefault(p => p.Playlist.Id == created.Id);
                if (item is not null) OpenShellPlaylistCommand.Execute(item);
            }
        }
        catch
        {
            // 刷新/打开失败不打断(新歌单下次进侧栏仍可见)
        }
    }

    /// <summary>打开聚合歌单对话框:先按两源已加载的歌单重建候选,再显示。</summary>
    [RelayCommand]
    private void OpenAggregateDialog()
    {
        AddAggregateDialog.Refresh();
        IsAggregateDialogOpen = true;
    }

    /// <summary>关闭聚合歌单对话框(取消/Esc)。</summary>
    [RelayCommand] private void CloseAggregateDialog() => IsAggregateDialogOpen = false;

    /// <summary>对话框确认回调:聚合歌单入库(state.json 持久化)并重建侧栏聚合分组,然后关弹窗。</summary>
    private void OnAggregateConfirmed(Models.AggregatePlaylist aggregate)
    {
        AppState.AggregatePlaylists.Add(aggregate);
        AppState.Save();
        RebuildShellNavigation(); // 聚合分组下新增子项
        IsAggregateDialogOpen = false;
    }

    /// <summary>本地音乐歌单创建回调:持久化已在 CreateLocalPlaylist 完成,这里重建侧栏、
    /// 关弹窗并直接打开新歌单(创建后立即可导入歌曲)。</summary>
    private void OnLocalPlaylistCreated(Models.LocalPlaylist local)
    {
        IsCreatePlaylistDialogOpen = false;
        RebuildShellNavigation();
        Playlist.OpenLocalPlaylistCommand.Execute(local);
    }

    // ---- 本地音乐歌单重命名 / 删除(侧栏右键) ----

    /// <summary>侧栏本地音乐歌单右键:重命名(复用平台/聚合同一弹窗,目标是本地实体)。</summary>
    [RelayCommand]
    private void OpenRenameLocalPlaylistDialog(Models.LocalPlaylist? local)
    {
        if (local is null) return;
        RenamePlaylistDialog.Refresh(local);
        IsRenamePlaylistDialogOpen = true;
    }

    /// <summary>侧栏本地音乐歌单右键:删除确认(复用同一弹窗)。</summary>
    [RelayCommand]
    private void OpenDeleteLocalPlaylistDialog(Models.LocalPlaylist? local)
    {
        if (local is null) return;
        DeletePlaylistDialog.Refresh(local);
        IsDeletePlaylistDialogOpen = true;
    }

    /// <summary>本地音乐歌单重命名(本地实体):Name 为 init-only ⇒ 原位换新实例持久化;
    /// 聚合成员的展示名兜底同步更新,打开中的详情页换引用并改标题,侧栏经重建刷新标签。
    /// Id/CustomCover/Tracks 原样带走(Tracks 是同一个 List,已导入的曲目不会丢)。</summary>
    private Task RenameLocalPlaylistAsync(Models.LocalPlaylist local, string newName)
    {
        var idx = AppState.LocalPlaylists.FindIndex(l => ReferenceEquals(l, local) || l.Id == local.Id);
        if (idx >= 0)
        {
            var fresh = new Models.LocalPlaylist
            {
                Id = local.Id,
                Name = newName,
                CustomCover = local.CustomCover,
                Tracks = local.Tracks,
            };
            AppState.LocalPlaylists[idx] = fresh;
            SyncLocalPlaylistMemberName(local.Id, newName);
            AppState.Save();
            _playlist.ApplyLocalPlaylistRename(local, fresh);
            RebuildShellNavigation();
        }
        return Task.CompletedTask;
    }

    /// <summary>聚合成员按 Id 引用本地歌单,PlaylistName 只是源未登录时的展示兜底;
    /// 改名后同步兜底名(成员属性 init-only ⇒ 原位换新实例),否则聚合设置页仍显示旧名。</summary>
    private void SyncLocalPlaylistMemberName(string localId, string newName)
    {
        foreach (var aggregate in AppState.AggregatePlaylists)
        for (var i = 0; i < aggregate.Members.Count; i++)
        {
            var member = aggregate.Members[i];
            if (member.Source != MusicSource.Local || member.LocalPlaylistId != localId
                || member.PlaylistName == newName) continue;
            aggregate.Members[i] = new Models.AggregatePlaylistMember
            {
                Source = member.Source,
                PlaylistId = member.PlaylistId,
                LocalPlaylistId = member.LocalPlaylistId,
                PlaylistName = newName,
            };
        }
    }

    /// <summary>本地音乐歌单删除:只移除实体、自定义封面与聚合成员引用,磁盘音频文件不动。
    /// 成员被摘空的聚合一并移除 —— 持久化层本就不加载零成员聚合(AppStateStore 加载时丢弃),
    /// 与其让它下次启动凭空消失,不如当场保持一致。打开中的本地/聚合详情页同步复位或重开。</summary>
    private Task DeleteLocalPlaylistAsync(Models.LocalPlaylist local)
    {
        var target = AppState.LocalPlaylists.FirstOrDefault(
            l => ReferenceEquals(l, local) || l.Id == local.Id);
        if (target is null || !AppState.LocalPlaylists.Remove(target))
            return Task.CompletedTask;

        PlaylistCoverStore.Delete("local-" + target.Id);

        var changed = new List<Models.AggregatePlaylist>();
        var emptied = new List<Models.AggregatePlaylist>();
        foreach (var aggregate in AppState.AggregatePlaylists)
        {
            var removed = aggregate.Members.RemoveAll(m =>
                m.Source == MusicSource.Local && m.LocalPlaylistId == target.Id);
            if (removed == 0) continue;
            changed.Add(aggregate);
            if (aggregate.Members.Count == 0) emptied.Add(aggregate);
        }
        foreach (var aggregate in emptied)
        {
            AppState.AggregatePlaylists.Remove(aggregate);
            PlaylistCoverStore.Delete("agg-" + aggregate.Id);
        }
        AppState.Save();

        if (Playlist.CurrentAggregate is { } openedAggregate && changed.Contains(openedAggregate))
        {
            if (emptied.Contains(openedAggregate)) _playlist.CloseAggregateDetail();
            else _playlist.OpenAggregateCommand.Execute(openedAggregate); // 重开以剔掉已删成员的曲目
        }
        if (ReferenceEquals(Playlist.CurrentLocalPlaylist, target)) _playlist.CloseLocalPlaylistDetail();
        RebuildShellNavigation();
        return Task.CompletedTask;
    }

    /// <summary>本地音乐歌单重命名成功回调:关弹窗(换实例/持久化/侧栏重建已在委托里完成)。</summary>
    private void OnLocalPlaylistRenamed(Models.LocalPlaylist local) => IsRenamePlaylistDialogOpen = false;

    /// <summary>本地音乐歌单删除成功回调:关弹窗。</summary>
    private void OnLocalPlaylistDeleted(Models.LocalPlaylist local) => IsDeletePlaylistDialogOpen = false;

    // ---- 本地音乐歌单设置弹窗(封面自定义) ----

    /// <summary>本地音乐歌单设置弹窗状态(WinUI3 ContentDialog 式窗口内弹层)。</summary>
    [ObservableProperty] private bool _isLocalPlaylistSettingsDialogOpen;

    [RelayCommand]
    private void OpenLocalPlaylistSettings(Models.LocalPlaylist? local)
    {
        if (local is null) return;
        LocalPlaylistSettingsDialog.Refresh(local);
        IsLocalPlaylistSettingsDialogOpen = true;
    }

    [RelayCommand] private void CloseLocalPlaylistSettingsDialog() => IsLocalPlaylistSettingsDialogOpen = false;

    /// <summary>本地歌单设置保存回调:弹窗只把封面文件落位,模型里的 CustomCover 还得写进
    /// state.json(与聚合设置回调 OnAggregateSettingsSaved 同规,漏了 Save 会在重启后丢封面)。
    /// 随后重开当前页让新封面生效。</summary>
    private void OnLocalPlaylistSettingsSaved(Models.LocalPlaylist local)
    {
        AppState.Save();
        IsLocalPlaylistSettingsDialogOpen = false;
        if (ReferenceEquals(Playlist.CurrentLocalPlaylist, local))
            Playlist.OpenLocalPlaylistCommand.Execute(local);
    }

    // ---- 音频输出设备选择弹窗 ----

    /// <summary>音频输出设备选择弹窗(WinUI3 ContentDialog 式窗口内弹层):true=显示。
    /// 设备列表与选择逻辑都在 SettingsViewModel(弹层内层 DataContext 绑 Settings)。</summary>
    [ObservableProperty] private bool _isAudioDeviceDialogOpen;
    [ObservableProperty] private bool _isDesktopLyricDialogOpen;
    [RelayCommand] private void CloseDesktopLyricDialog() => IsDesktopLyricDialogOpen = false;
    partial void OnIsDesktopLyricDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyModalOpen));

    /// <summary>关闭输出设备选择弹窗(关闭按钮/Esc)。</summary>
    [RelayCommand] private void CloseAudioDeviceDialog() => IsAudioDeviceDialogOpen = false;

    // ---- 网络代理设置弹窗 ----

    /// <summary>应用网络代理弹窗(WinUI3 ContentDialog 式窗口内弹层):true=显示。
    /// 三种模式与手动端点的手稿都在 SettingsViewModel(弹层内层 DataContext 绑 Settings)。</summary>
    [ObservableProperty] private bool _isProxySettingsDialogOpen;

    /// <summary>关闭代理弹窗(取消/保存后/Esc):草稿丢弃,下次打开重新载入落盘配置。</summary>
    [RelayCommand] private void CloseProxySettingsDialog() => IsProxySettingsDialogOpen = false;
    partial void OnIsProxySettingsDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyModalOpen));

    // ---- 键盘快捷键设置弹窗 ----

    /// <summary>键盘快捷键设置弹窗(WinUI3 ContentDialog 式窗口内弹层):true=显示。</summary>
    [ObservableProperty] private bool _isHotkeyDialogOpen;

    /// <summary>打开快捷键弹窗:先按 state.json 重读一遍,列表显示的永远是当前真正生效的组合。</summary>
    public void OpenHotkeyDialog()
    {
        Hotkeys.Reload();
        IsHotkeyDialogOpen = true;
    }

    /// <summary>关闭快捷键弹窗(完成按钮/Esc);未录完的改键直接丢弃。</summary>
    [RelayCommand]
    private void CloseHotkeyDialog()
    {
        Hotkeys.CancelCapture();
        IsHotkeyDialogOpen = false;
    }

    // ---- 模态弹层状态汇总 ----

    /// <summary>
    /// 是否有任意模态弹层打开。快捷键分发靠它让位 —— 否则弹窗里按空格会顺手暂停后台播放。
    /// ⚠ 新增弹层时记得补进这里,并在其 <c>OnIsXxxDialogOpenChanged</c> 里刷新本属性。
    /// </summary>
    public bool IsAnyModalOpen =>
        IsLoginDialogOpen || IsAggregateDialogOpen || IsCreatePlaylistDialogOpen ||
        IsAddSongToPlaylistDialogOpen || IsLikeSourceDialogOpen || IsRenamePlaylistDialogOpen ||
        IsDeletePlaylistDialogOpen || IsLocalPlaylistSettingsDialogOpen || IsAudioDeviceDialogOpen || IsDesktopLyricDialogOpen ||
        IsProxySettingsDialogOpen ||
        IsClearCacheDialogOpen || IsUpdateDialogOpen || IsAggregateSettingsDialogOpen ||
        IsHotkeyDialogOpen || IsDownloadSongDialogOpen || IsErrorDialogOpen;

    partial void OnIsLoginDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyModalOpen));
    partial void OnIsAggregateDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyModalOpen));
    partial void OnIsCreatePlaylistDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyModalOpen));
    partial void OnIsAddSongToPlaylistDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyModalOpen));
    partial void OnIsLikeSourceDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyModalOpen));
    partial void OnIsRenamePlaylistDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyModalOpen));
    partial void OnIsDeletePlaylistDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyModalOpen));
    partial void OnIsLocalPlaylistSettingsDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyModalOpen));
    partial void OnIsAudioDeviceDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyModalOpen));
    partial void OnIsClearCacheDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyModalOpen));
    partial void OnIsUpdateDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyModalOpen));
    partial void OnIsAggregateSettingsDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyModalOpen));
    partial void OnIsHotkeyDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyModalOpen));
    partial void OnIsDownloadSongDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyModalOpen));
    partial void OnIsErrorDialogOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyModalOpen));

    // ---- 清除缓存确认弹窗 ----

    /// <summary>清除缓存确认弹窗(WinUI3 ContentDialog 式窗口内弹层):true=显示。
    /// 确认/清理状态都在 SettingsViewModel(弹层内层 DataContext 绑 Settings)。</summary>
    [ObservableProperty] private bool _isClearCacheDialogOpen;

    /// <summary>关闭清除缓存弹窗(取消按钮/Esc)。清理进行中不接受关闭 —— 等待动画阶段
    /// 弹窗必须留到清理结束(ConfirmClearCacheAsync 完成后自行关闭)。</summary>
    [RelayCommand]
    private void CloseClearCacheDialog()
    {
        if (Settings.IsClearingCache) return;
        IsClearCacheDialogOpen = false;
    }

    // ---- 应用更新弹窗 ----

    /// <summary>应用更新弹窗(WinUI3 ContentDialog 式窗口内弹层):true=显示。
    /// 版本/更新说明/下载状态都在 SettingsViewModel(弹层内层 DataContext 绑 Settings)。</summary>
    [ObservableProperty] private bool _isUpdateDialogOpen;

    /// <summary>关闭更新弹窗(取消/Esc/稍后)。下载进行中不接受关闭 —— 下载要么完成转
    /// "立即重启"态,要么失败由 ConfirmUpdateAsync 自行收尾关闭。</summary>
    [RelayCommand]
    private void CloseUpdateDialog()
    {
        if (Settings.IsDownloadingUpdate) return;
        IsUpdateDialogOpen = false;
    }

    // ---- 聚合歌单设置对话框 ----

    /// <summary>聚合歌单设置对话框(WinUI3 ContentDialog 式窗口内弹层):true=显示。</summary>
    [ObservableProperty] private bool _isAggregateSettingsDialogOpen;

    /// <summary>打开聚合歌单设置对话框(齿轮按钮;按当前聚合歌单初始化单选)。</summary>
    [RelayCommand]
    private void OpenAggregateSettings(Models.AggregatePlaylist? aggregate)
    {
        if (aggregate is null) return;
        AggregateSettingsDialog.Refresh(aggregate);
        IsAggregateSettingsDialogOpen = true;
    }

    /// <summary>关闭聚合歌单设置对话框(取消/Esc)。</summary>
    [RelayCommand] private void CloseAggregateSettingsDialog() => IsAggregateSettingsDialogOpen = false;

    /// <summary>设置保存回调:持久化;若当前页正展示该聚合歌单,按新顺序重新打开;然后关弹窗。</summary>
    private void OnAggregateSettingsSaved(Models.AggregatePlaylist aggregate)
    {
        AppState.Save();
        if (ReferenceEquals(Playlist.CurrentAggregate, aggregate))
            Playlist.OpenAggregateCommand.Execute(aggregate);
        IsAggregateSettingsDialogOpen = false;
    }

    /// <summary>左下角 Debug 入口(仅 DEBUG 构建可见)。</summary>
    [RelayCommand] private void GoDebug() => ActivePage = "Debug";

    /// <summary>打开正在播放覆盖层(点底部播放条时)。</summary>
    [RelayCommand] private void OpenNowPlaying() => ShowNowPlaying = true;

    /// <summary>收起正在播放覆盖层(返回键/Escape)。</summary>
    [RelayCommand] private void CloseNowPlaying() => ShowNowPlaying = false;
}
