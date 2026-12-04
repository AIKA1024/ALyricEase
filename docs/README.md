# 文档索引

本目录放**实测结论与踩坑记录**,是这些结论的权威出处;
仓库根的 `.workbuddy/memory/MEMORY.md`(**本地工作笔记,未入仓**)受注入长度限制,只留摘要与指向这里的入口,加内容前先问"能不能压进 docs";
每日过程记录写 `.workbuddy/memory/YYYY-MM-DD.md`(同上,本地)。

**约定**:新内容**追加到对应文档末尾**;推翻旧结论时**就地改并标注日期 + "已结案 / 已回退"**,不要留着两套说法;
新增/重命名文档时必须同步本索引(改了链接记得点一遍)。

---

## 一、按"我要解决的问题"找

| 你遇到的情况 | 去哪看 |
|---|---|
| 控件位置不对 / 样式不生效 / 改了一条样式波及别处 | [avalonia-tips.md](avalonia-tips.md)「布局与外观一律走 XAML」 |
| 小屏适配、断点切换"改一半" | [avalonia-tips.md](avalonia-tips.md)「容器查询」小节 |
| ComboBox 弹出层没边距 / 位置贴控件下沿 / 没有展开动画 | [avalonia-tips.md](avalonia-tips.md)「ComboBox 下拉层」(探针 `--combobox`) |
| 菜单**第一次**打开像"蹦"出来、动画看不全(参数却对) | [avalonia-tips.md](avalonia-tips.md)「菜单 / Flyout 第一次打开」(`--menu-frames`;AOT 也不解决) |
| 页面往返内存一直涨 / 返回后空白一下 | [memory-audit.md](memory-audit.md);[avalonia-tips.md](avalonia-tips.md)「页面往返的内存/生命周期回归」「详情页返回卡顿」 |
| 播放详情页里点"表演者/专辑"没反应(详情页不收起) | [avalonia-tips.md](avalonia-tips.md)「正在播放覆盖层收不起来:同页导航不会触发 ActivePage 变化」(`--detail-lifetime`) |
| 个人主页"内存高 / 封面请求尺寸" | [memory-audit.md](memory-audit.md) §六(taste/窄屏小图解码、创建/收藏分页实化、QQ 取档规则;**租约"全部在租时允许超预算"是非虚拟化页面的放大器**) |
| 打开另一个歌单时行封面"闪一下" | [avalonia-tips.md](avalonia-tips.md)「改集合就会回收行容器」 |
| 侧栏某一类歌单右键不弹菜单 / 本地音乐歌单要改名·删除·改封面 | [avalonia-tips.md](avalonia-tips.md) 文末「侧栏歌单右键菜单的三类身份」(`--local-pl-menu`;三类身份漏一类即静默无菜单) |
| 创建歌单弹窗切到本地后还挂着"设为隐私歌单" | [avalonia-tips.md](avalonia-tips.md) 同节「同一个弹窗单例的另一种状态污染」(计算属性依赖的模式字段必须可通知;只验 getter 挡不住绑定不重算) |
| QQ 音乐能不能在创建时设隐私歌单 | [user-page.md](user-page.md) §5.1(**能**:`AddPlaylist` 带 `dirShow:2`;参考仓库只传 `dirName` 是封装没暴露,不是接口不支持) |
| 某处 GPU 占用偏高("6% 能降吗") | [perf-notes.md](perf-notes.md)(先读「详情页 GPU 的大头是"在动"」) |
| 用户说"某页滚动时 GPU 能到 X%" / "滚动歌单页只有 5-6%,主页却 20%" | [perf-notes.md](perf-notes.md) §十(**先对齐窗口尺寸**;每帧开销 ∝ 窗口面积,与内容量无关;任务管理器那列读到的是**峰值**,真窗口实测均值 ≈11% / 峰 20%;**跨页差值是帧数不是画法** §10.7) |
| 歌词面板太贵 / 逐行模糊该不该留 | [perf-notes.md](perf-notes.md)(先读「把歌词模糊收进『性能与体验』档位」;再读它上面那条已回退的「摘掉远景行的模糊」——**为什么试过又撤**) |
| 桌面/Android 悬浮歌词:设置弹窗结构、字体·颜色·描边·阴影·逐字高亮怎么做的 | [desktop-lyrics.md](desktop-lyrics.md)(描边改几何 `BuildGeometry`+`Pen`;正文 `KaraokeText`;`--desktop-lyrics`) |
| 某个动画/循环最小化后还在烧 CPU | [avalonia-tips.md](avalonia-tips.md)「自续订的 RequestAnimationFrame 循环」「先分清三类"一直在动"」 |
| 进度条/动画"卡卡的,鼠标一动就顺" | [avalonia-tips.md](avalonia-tips.md) 文末「UI 线程静息时长睡 ~79ms」 |
| 弹层/过渡"定住一秒后瞬间消失、没动画"(UI 线程没死) | [perf-notes.md](perf-notes.md) §九「UI 线程动画必须自己持帧泵」 |
| 弹窗动效要和 WinUI 3 一致(卡片缩放 + 淡入淡出) | [avalonia-tips.md](avalonia-tips.md)「模态弹层的动效」(Animation/Transitions 两条路都不通;`--modalanim`) |
| 详情页点全屏后鼠标整窗失灵(键盘还好、窗口不卡) | [avalonia-tips.md](avalonia-tips.md)「Win32 `WM_NCHITTEST` hook:全屏后整窗鼠标失灵」(`work/fullscreen_probe.py`) |
| Release 包冷启动就崩 / 构建期 IL2072 | [avalonia-tips.md](avalonia-tips.md)「Release 包的裁剪会删掉…」;[android-notes.md](android-notes.md) §6 |
| Android 返回键 / 清单改了不生效 / 图片内存预算 | [android-notes.md](android-notes.md) |
| 要改曲目行的样式 | [original-track-row-styles.md](original-track-row-styles.md)(改完对照 [TrackRow.axaml](../src/ALyricEase/Views/TrackRow.axaml)) |
| 用户页 / 关注·粉丝名单(点行看对方用户页) | [user-page.md](user-page.md)(QQ 侧没有名单协议;`--user-relations`) |
| 要改浏览页(双平台混排 / 平台筛选 / 点 QQ 榜单进歌单页) | [avalonia-tips.md](avalonia-tips.md)「浏览页:两个音源装进同一页」(`--browse`) |
| 浏览页「关注新歌」没内容 / 想知道两家怎么拼出来的 | [followed-new-songs.md](followed-new-songs.md)(无聚合接口,关注列表+每位歌手按时间取最新;`--followed-new-songs` / `--browse-followed`) |
| 搜索页某个分类只有几十条 / 滚到底不加载 / 想改每页条数 | [search-paging.md](search-paging.md)(`SearchAllAsync` 带 offset;QQ 只有 page_num;虚拟化 + 跨页去重;`--search-paging-ui`) |
| 歌手页/专辑页的专辑卡没有 ▶ / ••• / 右键菜单 | [album-card.md](album-card.md)(共用 `Controls/AlbumCard`;曲目按需拉;探针 `--album-card`) |
| QQ 歌手页专辑不是最新 / 最新专辑要滚很久才出现 / 横向区只有 30 张 / **专辑内曲目乱序** | [qq-artist-albums.md](qq-artist-albums.md)(`GetAlbumList` 的 `order=0` 才是时间倒序,1 会把最新十几张甩到末尾;专辑曲目要按 `songInfo.index_album` 排,`songList` 原序是乱的;`--qq-albums` / `--album-card`) |
| QQ 音乐有没有私人FM / 私人FM 怎么在两源间轮换 | [qq-personal-fm.md](qq-personal-fm.md)(猜你喜欢电台 id 99;私人FM 逐首交替网易云↔QQ,补货阈值 ≤1 首;`--qq-fm` / `--fm-mix`) |
| QQ 歌单只显示开头几百首 / **滑到底不加载剩下的歌** | [qq-playlist-paging.md](qq-playlist-paging.md)(`song_begin` 是**原始下标**,服务端剔失效条目会让首页只回 295/300 条 —— 旧判据"本页条数==pageSize"就此判成到底;`--qq-pl-paging` / `--qqpage`) |
| 网易云歌单只出前一百多首 / 筛选后滚到底**反复请求同一批歌** | [qq-playlist-paging.md](qq-playlist-paging.md) 文末「网易云同款坑:trackIds 里的失效 id 会卡死物化游标」(`--nefill`;服务端合法不回某些 id ⇒ 游标必须挪过去) |
| 歌单筛选框一输入就显示"未将对象引用设置到对象的实例" | [avalonia-tips.md](avalonia-tips.md)「筛选框一输入就显示…」(曲目名可能为 null,`Contains` 必须判空;`--collection-filter`) |
| 要加或改图标码位 | [icon-fonts.md](icon-fonts.md) |
| 登录相关(代理登录 / MUSIC_U / eapi 两种格式) | [netease-login.md](netease-login.md) |
| 应用走不走代理 / 改了代理要重启吗 / 新加网络请求忘了挂代理 | [network-proxy.md](network-proxy.md)(handler 拿恒定 `IWebProxy`,改设置即时生效;`--proxy` / `--proxydialog`) |
| 菜单点"分享"没反应(Windows;JIT 正常、装了包就不行) | [windows-share.md](windows-share.md)(两个静默失败:AOT 无内置 COM、owner 非前台;判据 `--sharetest`) |
| 要发新版本 / 自更新不工作 / delta 没生成 | [updates.md](updates.md)(vpk pack 流程、tag=版本号约定、验证清单) |
| 开机后冒出两个窗口 / 双击图标又开一个 / 更新完起不来 | [updates.md](updates.md) §五(单实例闸;根因是缺 Mutex,不是更新;更新前必须先让锁) |
| 点播放要等将近一秒才出声 / 设了 Hi-Res 却在放 320k | [playback-quality.md](playback-quality.md)(降级链串行 + 档位上限记忆;`--quality-ceiling`) |
| 要加网易云端点 / 排查 400 空响应 / 防封号 | [netease-api/](netease-api/)(先读它的 README,再过 [03-antiban.md](netease-api/03-antiban.md) 的检查清单) |
| 想做逐字歌词 / 歌词能不能一句里前半亮后半暗 | [netease-api/05-lyric-yrc.md](netease-api/05-lyric-yrc.md)(yrc 只在 `lyric/v1` + 加密通道;行头两字段;`Trim()` 会吃掉承载长音的空格字;覆盖不全必须回落) |
| 逐字歌词为什么这么画 / 想改未唱颜色 | [karaoke-lyrics.md](karaoke-lyrics.md)(两个 `TextLayout` + `PushClip`,不走离屏层;只当前行启动帧循环;`--karaoke`) |
| 逐字亮区**卡住/倒退/每句顿一下** | [karaoke-lyrics.md](karaoke-lyrics.md) §2(采样只作目标、渲染位置永不后退;帧链看门狗 `Kick`;`--karaoke-smooth` 能复现旧行为的 -391ms 回退) |
| 某首歌没有逐字 / 播了但整行一个颜色 | [karaoke-lyrics.md](karaoke-lyrics.md) §7(先 `--yrc <id> --after-search`;缓存首字节必须是 3;明文回落不写缓存) + [netease-api/05-lyric-yrc.md](netease-api/05-lyric-yrc.md) §8(`_wafBlocked` 别跟、`Proxy=null` 不是直连、空 body 按请求抽) |
| 自问"原版 UWP 为什么占用更低" | [original-uwp-notes.md](original-uwp-notes.md)(账记在 `dwm.exe` 里,别承诺做到同读数) |
| 要写或改性能探针 | [perf-notes.md](perf-notes.md) §四「写性能探针的坑」+ §七探针清单 |

---

## 二、框架与 UI

[**`avalonia-tips.md`**](avalonia-tips.md) —— 本目录最大的一份,按主题累积:

- 事件语义(`Tapped`/`Click` vs 手拼 pressed+released、ListBox 行选中时机、Tunnel|Bubble 抢占)
- 样式优先级与"局部值"陷阱、容器查询做响应式、`Button` 内容对齐、`Flyout` 开启动画
- 列表虚拟化(横向 `VirtualizingStackPanel` 不能换)、行容器回收与封面重解
- 页面生命周期与内存回归的测法(别用任务管理器肉眼看)
- GPU 归因口径、"会每帧在变"的控件不能挂 `Effect`
- 自续订 RAF 循环的门控(三类"一直在动"的成本模型不同)
- 帧供给断供:UI 线程静息长睡 + `UiFramePacer`
- 踩坑:改完先看构建产物时间戳再谈读数

## 三、性能

[**`perf-notes.md`**](perf-notes.md) —— 怎么量 GPU(PDH `\GPU Engine(*)\Utilization Percentage` 口径与"被遮挡时恒 0"的陷阱)、
详情页 GPU 的大头归因、**已落地**的改动(歌词模糊收进设置里的「性能与体验」档位:
最佳性能整档不挂 `Effect`,省 **0.95% GPU**,视觉代价平均通道差 0.26 级)、
**试过但判负**的画法(定时器驱动、预渲染纹理、`BitmapCache`、按距离摘掉远景行的模糊)、
消融夹具的三条铁律(停/起只走 `MotionEnabled`;变体不许与轮内位置绑定,用拉丁方;
逐行消融写的是本地值,会污染后面所有档)、探针清单、
**模态弹层淡入淡出"卡一秒后消失"**(UI 线程动画必须自己持 `UiFramePacer`,§九)、
**个人主页滚动 GPU 归因**(§十:代价 = 出帧次数 × 每帧固定开销,每帧开销 ∝ 窗口像素面积,
与卡片数/封面位图无关,**与"哪一页"也无关**;刷新条单独值 ~2.8% GPU + 16% CPU 单核;
**真窗口终局对照** §10.6:同一个 1460×1012 上静止 **0.00%** / 滚动均值 **10.88%** / 峰 **20.09%**
—— 用户报的 20% 是**峰值**,不是这页画得贵;
**跨页对照** §10.7:主页每帧 0.65ms vs 歌单页 0.5~0.6ms ⇒ "滚动歌单页只有 5-6%"是**帧数**少,
不是那页省 —— **跨页比 GPU 绝对值无意义,要比"每帧开销"或"滚动−静止"差值**)。

量**真实运行进程**(而不是探针夹具)用 [`scripts/gpuwatch.ps1`](../scripts/gpuwatch.ps1)(GPU,口径同探针)
+ [`scripts/wininfo.py`](../scripts/wininfo.py)(窗口尺寸 / DPI / 前台归属 —— **被遮挡时 GPU 计数器恒 0**,
必须靠它留证据,否则"量不到"会长得跟"很省"一样)。

## 四、内存

[**`memory-audit.md`**](memory-audit.md) —— 五层内存结构(图片解码 / 页面数据 / 列表视图 / 播放队列 / 磁盘缓存)、
预算总账、P1~P3 问题清单**与处置状态**(已实施项标 ✅ 并就地更新为当前实现)、真机自检入口。

## 五、Android

[**`android-notes.md`**](android-notes.md) —— 生效的清单只有哪一份、返回键定稿做法(别退回旧写法)、`#if ANDROID` 在核心库是死分支、
图片解码预算、真机自检入口、只有 Release 才暴露的两个问题、沙箱里做 Release 全量构建。

## 六、第三方 API 逆向

- [**`playback-quality.md`**](playback-quality.md) —— **起播那一秒**的归因:设置档高于歌曲实际档 ⇒
  逐档串行取址(网易对无权益档位回 `code=200` + `url=null`),问完还因为"不如已有缓存"改播本地文件。
  修法是**档位上限记忆**(`q-{songKey}.probe`,`level|expires`,7 天 TTL,换号清);
  记了"为什么不能从缓存文件名反推上限""为什么裁剪只能按 TTL 清"。探针 `--quality-ceiling`。
- [**`netease-login.md`**](netease-login.md) —— 项目侧登录链路:扫码 / 手机验证码 / MUSIC_U 粘贴 / 代理登录(**仅 Windows**,走 NuGet `ProjectCirrus.Copycat`)、
  为什么能 MITM 与"登录成功后必须提醒关客户端代理"、eapi 私有变体 ≠ 标准客户端格式。
- [**`netease-api/`**](netease-api/) —— 网易云 Web API 全集(**子目录自带 [README](netease-api/README.md) 索引**):
  [01-crypto.md](netease-api/01-crypto.md) 加密逐字节拆解 · [02-endpoints.md](netease-api/02-endpoints.md) 端点目录 ·
  [03-antiban.md](netease-api/03-antiban.md) 反封号与降级链 · [04-verify-selftest.md](netease-api/04-verify-selftest.md) 端到端验证清单(`--selftest`)。
  一切以 `Services/NetEase/` 下的代码为准。

## 七、原版 LyricEase(UWP) 参考

来源是 `C:\Users\AIKA\Downloads\DUMP\` 里的解包 + 反编译产物。

- [**`original-uwp-notes.md`**](original-uwp-notes.md) —— 为什么原版读数更低(活儿跑在 `dwm.exe`,不是画得更省)、
  哪些能抄哪些抄不到、照抄前要先确认依赖的是不是系统合成器。
- [**`original-track-row-styles.md`**](original-track-row-styles.md) —— 曲目行(`TrackListItem`)样式原值、UWP SystemBase 色值、
  与当前实现(`TrackRow.axaml`)的对照。

## 八、资源与发布

[**`updates.md`**](updates.md) —— 应用自更新(Velopack + GitHub Releases):代码落点、
vpk pack/publish 命令、tag=版本号与 full+delta 资产约定、发布期验证清单。

[**`windows-share.md`**](windows-share.md) —— Windows 系统分享面板:`MenuFlyout` → `ShareUriAsync` 链路、
两个静默失败条件(owner 必须前台;NativeAOT 没有内置 COM,`As<T>()` 必抛)、`--sharetest` 探针用法与判据。

[**`icon-fonts.md`**](icon-fonts.md) —— 三套图标字体的来源/分工/码位映射、`Icons.axaml` 之外的码位字面量(改码位必须同步)、
维护规则(踩坑记录)、发布期子集化(TODO)、验证方法。

仓库根的 [**`THIRD-PARTY-NOTICES.md`**](../THIRD-PARTY-NOTICES.md) —— 第三方许可声明(`AsyncImageLoader.Avalonia`;
QQ 音乐 native 扫码登录协议改编自 `yakult-green-tea/qq-music-api`(MIT);
QQ 音乐 API 客户端(`QQMusicApiClient`)上游协议参考 `L-1124/QQMusicApi`(GPL-3.0))。
新增/替换第三方依赖或改编外部实现时**同步这里**。

---

## 九、探针

性能与内存类的结论几乎都有对应的 Headless 探针,统一注册在
[`src/ALyricEase.Headless/Program.cs`](../src/ALyricEase.Headless/Program.cs);
清单、用途与**回归判据**见 [perf-notes.md](perf-notes.md) §七那张表(`--sgbottom`、`--pl-cover-flash`、`--accountlike` 等)。
**加档改那里**,不要另起入口 —— 结论要能被复现,不能只留数字。
