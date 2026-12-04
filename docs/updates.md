# 应用自更新(Velopack + GitHub Releases)

> 2026-10-01 接入。客户端库 `Velopack`(NuGet,当前 1.2.161),更新源 = GitHub Releases
> (`https://github.com/AIKA1024/ALyricEase`)。**全量 + 增量(delta)更新**都由 vpk/Velopack
> 原生支持:发布时同时产出 full 与 delta 包,客户端检查到新版本后优先下 delta 重建,
> 失败自动回退全量包(`DownloadUpdatesAsync` 内置该语义,代码不用管)。
>
> Android 不走 Velopack(它没有 Android 运行形态),自实现一条链路,见 §四。

## 一、代码侧(已接好的部分)

| 位置 | 职责 |
|---|---|
| `src/ALyricEase/Services/Update/IAppUpdateService.cs` | 能力抽象 + `AppUpdateInfo` + `NullAppUpdateService`(Android/无头占位) |
| `src/ALyricEase.Windows/Services/VelopackUpdateService.cs` | Velopack 实现:检查/下载(进度 0-100)/`ApplyUpdatesAndRestart`;另拉 GitHub API 的 release body 当更新说明(tag = 版本号) |
| `src/ALyricEase.Windows/Program.cs` | `Main` 最前面 `VelopackApp.Build().Run()`(**必须在一切逻辑之前**,处理 `--squirrel-*` 安装回调);DI 注册 |
| `src/ALyricEase/ViewModels/SettingsViewModel.cs` | 设置页状态机:`CheckForUpdatesCommand`(点按钮才联网查)→ 有更新填弹窗数据;`ConfirmUpdateCommand` 下载;`RestartToUpdateCommand` 重启 |
| `src/ALyricEase/Views/UpdateDialogView.axaml` | 模态弹窗三态:确认(版本+更新说明+取消/更新)→ 下载(确定进度条,不可关)→ 待重启(立即重启/稍后);挂在两个宿主壳层最末,ZIndex 200 |
| `src/ALyricEase/Views/SettingsView.axaml` | 底部「详细信息」Expander:应用名/版本+检查更新按钮/安装日期;`UpdateSupported=false`(开发目录直跑、Android)时按钮隐藏 |

行为要点:

- **只在用户点"检查更新"时联网**,启动不做自动检查。
- ⚠ **必须显式 `new GithubSource(repoUrl, null, false)`**(2026-10-01 实测 404 案):
  `UpdateManager(string)` 对 http(s) URL 一律构造 `SimpleWebSource`,**不会**识别 github.com
  仓库地址 —— 结果是去抓 `github.com/{repo}/releases.win.json`,GitHub 返回 404。
  `vpk download github` 走显式 GithubSource 所以验证时发现不了这个坑。
- ⚠ **同版本重打**:vpk pack 拒绝在本地 `Releases/` 已有同/更高版本时打包(FTL),
  先删本地 `Releases/` 再 pack,然后 `gh release upload --clobber` 原地替换资产。
- 无更新 → 设置页 `Status` 提示"当前已是最新版本";检查/下载失败也落 `Status`。
- 下载完成不自动重启(正在播放会被打断),弹窗切"立即重启"态,用户自己选时机。
- 重启前 `_state.Flush()` 落盘偏好(更新器会强杀进程,窗口关闭路径的 Flush 未必执行)。
- 版本号展示优先 Velopack 记录的安装版本;未打包回退程序集 `InformationalVersion`。
- 安装日期 = 当前版本目录 exe 的创建时间(vpk 安装/更新时整目录写入)。

## 二、发布流程(发布新版本时做)

0. 版本号共 **5 处**，必须一起 +1(漏一处就是"更新永远说已最新"或 APK 装不上):
   - `src/ALyricEase.Windows/ALyricEase.Windows.csproj` → `<Version>`
   - `src/ALyricEase.Android/ALyricEase.Android.csproj` → `<ApplicationVersion>`(即 versionCode)
     与 `<ApplicationDisplayVersion>`(即 versionName)
   - `src/ALyricEase.Android/AndroidManifest.xml` → `android:versionCode` 与 `android:versionName`
     (清单这份是**真正生效**的那份，构建后可用 `aapt2 dump badging` 核对)

1. 正常发布 Windows 版(publish 目录,含 AOT 配置):
   ```powershell
   dotnet publish src/ALyricEase.Windows/ALyricEase.Windows.csproj -c Release -r win-x64 `
       --self-contained true -p:PublishAot=true `
       -o artifacts/vpk-publish
   ```
2. 打 Velopack 包(**版本号 = release tag**,更新说明按 tag 匹配就是靠这个):
   ```powershell
   vpk pack -u ALyricEase -v 0.11.0 -p artifacts/vpk-publish `
       --packTitle ALyricEase --mainExe ALyricEase.Windows.exe `
       --icon src/ALyricEase/Assets/app.ico
   ```
   ⚠ **`--packTitle` 从 0.0.27 起是 `ALyricEase`**(2026-12-04 决定统一命名)。它会被写进
   `sq.version` 的 `title`/`description`,并决定开始菜单快捷方式名与安装根目录下的启动桩名
   (`<packTitle>.exe`)。0.0.26 及以前是 `LyricEase`(沿用原版 UWP 应用名),
   所以老安装根目录里是 `LyricEase.exe`;改名后 Velopack 会建 `ALyricEase.exe` + 新快捷方式,
   **旧快捷方式/旧桩可能残留**(不影响启动,手动删即可)。`-u`(packId)保持不变,更新链不断。
   ⚠ **`--mainExe` 不能省**:主程序 exe 名是 `ALyricEase.Windows.exe`，与 `-u ALyricEase` 不一致，
   不传就报 `FTL Could not find main application executable`(vpk 只按 packId 猜 exe 名)。
   产出在 `Releases/`:`*-full.nupkg` + `*-delta.nupkg`(有上一版时)+ `Setup.exe`。
   **delta 只有在本地 `Releases/` 目录里留着上一版的 full 包时才会生成** —— 换机器发布
   先把历史 `*-full.nupkg` 拉回来放同一目录,否则用户每次都得下全量。
3. 发布到 GitHub Releases(**tag 必须等于 `-v` 的版本号**,`VelopackUpdateService`
   按 `releases/tags/{version}` 拉更新说明,`vpk` 也按这个规则找资产):
   ```powershell
   vpk publish github --repoUrl https://github.com/AIKA1024/ALyricEase `
       --token <gh-token> --releaseName "ALyricEase {版本}" --tag {版本}
   ```
   或手动建 release:上传 `Releases/` 下的 `*.nupkg`(full + delta **都要传**,
   少了 delta 就退化成全量更新)与 `Setup.exe`,body 写更新说明。

   ⚠ **上传通道按 TUN 状态选(两次实测,别混用)**:

   - **TUN 开着**(`Get-NetIPConfiguration` 有 `Mihomo` 网卡 / DNS 解析到 `198.18.x`):
     走 HTTP 代理 `-x http://127.0.0.1:7890`(mihomo mixed-port,按域名 CONNECT)。
     2026-10-25 实测 204KB/s~1MB/s,8 个资产全部 201。
     **此时不要 `--resolve` 打真实 IP** —— TUN 会把它当普通 IP 直连,反而 TLS handshake 失败。
   - **TUN 关着**:DNS 可能还剩 fake-ip 残留(`getaddrinfo` 直接失败),先用 DoH 查真实 IP
     (TUN 下也能用):`curl "https://dns.alidns.com/resolve?name=uploads.github.com&type=A"`
     → api `20.205.243.168` / uploads `20.205.243.161` / github `20.205.243.166`,
     再 `--resolve` 直连。2026-10-21 实测 ~1.2MB/s。

   两种情况都**必须** `-H "Expect:"`(不禁用会被中间设备卡死在 100-continue)。
   `vpk upload` 与 `gh` 在本机都不可靠(vpk 只重试三次就 SSL 失败;gh 的 Go TLS 直接
   handshake timeout),失败后草稿可能已经建好 —— 用
   `GET /repos/AIKA1024/ALyricEase/releases?per_page=5` 找到 draft id 续传,别重复建。

   ⚠ **先分清是"连不上"还是"推不动"**(2026-12-04 实测)。DNS 被污染时 `github.com` 会解析成
   `57.155.223.240` / `205.251.194.8` 这类非 GitHub 地址,`git push` 直接
   `Failed to connect ... after 21009 ms`——和上面的"上行被掐"是两回事,不需要走 Git Data API。
   排查顺序:① `curl --noproxy '*' --resolve api.github.com:443:20.205.243.168 https://api.github.com/zen`
   看直连能不能通;② 代理要**按域名分别验证**:同一天 `3031` 对 `api.github.com` 是 200、
   对 `github.com` 是 `000`,而 `7890` 对两者都通——只测一个域名会把可用端口误判成坏端口。
   确认是 DNS 污染就 `git -c http.proxy=http://127.0.0.1:7890 ... push`(真实 IP 见上面的 DoH 段)。

   ⚠ **`git push` 与上面是两条独立通道**(2026-11-01 实测,一次完整的失败排查)。
   当晚 github.com 的 receive-pack **请求体 ≥1KB 就被重置**:空提交推得上去,
   加一个 1KB 文件必失败 —— `curl 52 Empty reply from server`(偶发 `curl 55 Send failure:
   Connection was reset`),git 侧表现为 `send-pack: unexpected disconnect while reading
   sideband packet`。与仓库、体积、`http.version`、`Expect` 头都无关:同一份历史推到另一个
   空仓库同样失败;同一个 POST 去掉请求体立刻正常(401);`baidu` 收 64KB 也正常
   ⇒ 是**到 github.com 的上行**被卡,不是代理端口选错,换端口白费。
   这时改走 **REST Git Data API 复刻这次提交**,`api.github.com` 经
   `http://127.0.0.1:10527` 能正常收上百 KB 的 POST:

   ```
   POST repos/:o/:r/git/blobs    {"content":base64,"encoding":"base64"}   # 逐个文件,返回 sha 与本地比对
   POST repos/:o/:r/git/trees    {"base_tree":<父树>,"tree":[{path,mode,type,sha}]}  # 返回树 sha 应等于本地
   POST repos/:o/:r/git/commits  {message,tree,parents,author,committer}  # 照抄元信息 ⇒ sha 与本地一致
   PATCH repos/:o/:r/git/refs/heads/master {"sha":...,"force":false}
   ```

   关键是**照抄 `author` / `committer` / `message`**(date 用 `2026-11-01T23:22:05+08:00` 形式):
   blob、tree、commit 的 SHA 全由内容决定,照抄后服务端算出的 SHA 与本地相同,master 不会分叉,
   推完 `git ls-remote` 与本地 `rev-parse` 一致,`git status` 也不显示 ahead。
   顺带:这类排障要先验「空提交能不能推」—— 能推说明凭据/权限都正常,问题在上行通道。

   **连续多个提交一起复刻**(2026-11-11 实测): 逐个提交按 父 → 子 顺序重放,每个提交都校验
   blob/tree/commit 三个 SHA 与本机一致(不一致立刻停),全部成功后再 PATCH 一次 ref。
   判定能否走这条路的量化门槛: 直连时 `GIT_CURL_VERBOSE=1` 看到的 `Content-Length` 就是
   receive-pack 请求体 —— 这次 **4170 字节**立刻 `curl 52`,而当天早些时候 1.2KB 的发布提交能推。
   一次性脚本落在 `D:/temp/git-replay-0018.py`(读取 `GH_TOK` 环境变量,`COMMITS` 列表换成要推的
   短 SHA 即可),重放完 `git status` 立刻恢复 `## master...origin/master`。

   ⚠ **TUN 开着时连 Git Data API 也会被卡**(2026-11-16 实测,和上面不是同一回事)。
   `Mihomo` 网卡 + `api.github.com → 198.18.1.101` 时,`git push` 照旧 `curl 52`,
   而 Git Data API 建 blob: **1KB 请求体 201,3KB / 4KB / 6KB / 8KB 全部 `HTTP 000`**
   (约 6~7 秒断)。直连、`7890`、`10183`、`--resolve` 两个真实 IP 全一样;
   SSH(22 与 `ssh.github.com:443`)也被 fake-ip 接管后直接 close ⇒ **必须先关 TUN**,没有绕法。
   量化判据(30 秒能跑完,别猜):

   ```bash
   # 分别为 1KB / 3KB 的 blob 请求体:前者 201 后者 000 ⇒ 上行被卡,去关 TUN
   curl --noproxy '*' -sS -m 40 -X POST -H "Authorization: Bearer $tok" \
     -H "Accept: application/vnd.github+json" -H "Content-Type: application/json" \
     --data-binary @probe-3k.json \
     https://api.github.com/repos/AIKA1024/ALyricEase/git/blobs -w "%{http_code}\n"
   ```

   关 TUN 后 3KB / 8KB 都恢复 201(同一个 payload 从 `000 t=6.4s` 变成 `201 t=0.9s`)。
   另:重放脚本的 HTTP 层**要用 curl,不要用 urllib** —— 本机环境导出了
   `HTTPS_PROXY=http://127.0.0.1:10183`,urllib 走它会把 POST 体改成坏请求,
   服务端回 `400 malformed request`(只在 POST 上出现,GET 正常)。

   ⚠ **同一个门槛在 release 资产上传上更隐蔽**(2026-11-20 实测): TUN 开着时
   3KB 的 blob 请求**照样 201**(不像上一条那样硬断),但 10MB 以上的资产传不动 ——
   10MB 的 delta 跑 4 分 42 秒、39MB 的 Setup 跑 12 分钟,最后在草稿上全是 `starter`
   (未完成),速率 19~139KB/s;同一条通道下 1.8KB 与 99KB 的文件秒过。
   ⇒ **判断能不能上传,要用「大文件能否走到 uploaded」而不是小请求状态码**:

   ```bash
   # 传完立刻查 state:必须全是 uploaded,出现 starter 就是被掐了
   curl --noproxy '*' -sS -H "Authorization: Bearer $tok" \
     "https://api.github.com/repos/AIKA1024/ALyricEase/releases/$id/assets?per_page=100" \
     | python -c "import sys,json;[print(a['name'],a['state']) for a in json.load(sys.stdin)]"
   ```

   留在草稿上的 `starter` 资产要先 DELETE 再重传(同名重传不会覆盖 starter)。
   关 TUN 后 6 个大文件 3 分 10 秒传完、稳定 1MB/s。

   ⚠ 批量脚本里判断成败**别只解析 `-w` 的输出**:curl 不加 `-s` 时进度条会混进 `-w`
   的结果字符串(变成 `   % Total ... 100 ... 201 1025258 39.3`),`${out%% *}` 取到的
   不是状态码,2026-11-26 就这样把 8 个成功的资产全打成 `!! upload failed`。
   要么加 `-s`,要么状态码单独落 `-o /dev/null -w "%{http_code}"`,再按资产 `state` 复核。

   ```bash
   # ---- TUN 开着:走 mixed-port 代理 ----
   curl -x http://127.0.0.1:7890 -H "Expect:" \
     -X POST -H "Authorization: Bearer $tok" -H "Content-Type: application/octet-stream" \
     --data-binary @"$file" \
     "https://uploads.github.com/repos/AIKA1024/ALyricEase/releases/$id/assets?name=$(basename "$file")"

   # ---- TUN 关着:--resolve 真实 IP ----
   curl --resolve uploads.github.com:443:20.205.243.161 -H "Expect:" \
     -X POST -H "Authorization: Bearer $tok" -H "Content-Type: application/octet-stream" \
     --data-binary @"$file" \
     "https://uploads.github.com/repos/AIKA1024/ALyricEase/releases/$id/assets?name=$(basename "$file")"

   # 建草稿 / 写 body 转正(两套通道同理,API 走 api.github.com)
   curl -x http://127.0.0.1:7890 \
     -H "Authorization: Bearer $tok" -H "Content-Type: application/json" \
     -d '{"tag_name":"0.0.13","name":"LyricEase 0.0.13","draft":true}' \
     https://api.github.com/repos/AIKA1024/ALyricEase/releases
   curl -x http://127.0.0.1:7890 -X PATCH \
     -H "Authorization: Bearer $tok" -H "Content-Type: application/json" \
     --data-binary @patch.json \
     https://api.github.com/repos/AIKA1024/ALyricEase/releases/$id
   ```

4. 首次接入注意:现有用户(绿色版/手动安装)不经 `vpk` 安装的话 `IsInstalled=false`,
   检查更新按钮不出现;**从 vpk 打的 Setup.exe 装出来的才有自更新能力**。

### 3.1 同版本重发(2026-12-04 第二次做,记一遍踩过的)

用户说"把这些修复带上重新发布 X"时,版本号不涨、直接原地替换。代价要先讲清楚:
**已经装了同一个版本的客户端不会收到更新提示**(Velopack 比版本号),只能手动下载。

1. 本地 `Releases/` 里**先把同版本的旧包移走**(不是删),否则 `vpk pack -v 同版本` 会拿它当基线,
   去生成 `0.0.26 -> 0.0.26` 的 delta。移走后仍按上一版(`0.0.25 -> 0.0.26`)生成。
2. tag 要改指到新提交:`PATCH /git/refs/tags/<版本>` body `{"sha":"<新提交>","force":true}`
   (只 `PATCH` release 不会动 tag,release 的 `target_commitish` 也只是分支名)。
3. release body 直接 `PATCH /releases/<id>` 覆盖。
4. **资产必须先 DELETE 再传**:上传接口对已存在的同名资产回 `422 already_exists`
   (POST 不覆盖,`?clobber` 是别的工具的参数)。8 个删完、确认 `remaining=0`,再逐个上传。
5. 坑:把 `python -c 'for ...: print(id)'` 的结果塞进 `for id in $ids` 时**必须 `tr -d '\r'`**——
   Windows 下 python 输出 CRLF,`\r` 会跟着进 URL,curl 回
   `(3) URL rejected: Malformed input to a URL function`,而循环里最后一个 id 恰好没有 `\r`
   ⇒ 表现成"只删掉一个",后面 7 个上传全撞 422。

## 三、验证清单(下次发布时过一遍)

- [ ] `python scripts/subset-icons.py --check` 通过(75/75);改过 `Icons.axaml` 或图标字面量时
      必须先跑不带参数的生成版,产物 `Assets/Fonts/*.ttf` 一起提交(见 docs/icon-fonts.md 第六节)。
- [ ] `vpk pack` 后安装 Setup.exe → 设置页出现「检查更新」按钮,版本/安装日期正确。
- [ ] 发一个更高版本 → 点检查 → 弹窗显示版本与说明 → 更新 → 下载进度 → 立即重启 → 版本变新。
- [ ] 确认 delta 生效:上一版在本地 `Releases/` 里时,新发布的资产里有 `*-delta.nupkg`,
      客户端下载明显小于全量。
- [ ] release body 为空时弹窗显示"暂无更新说明",不报错。
- [ ] 安卓:发布含 APK 资产的更高版本 → 检查 → 下载 → 立即安装 → 系统安装器拉起 →
      装完版本变新;未授权"安装未知应用"时先跳授权页,回来再点能装。

## 四、Android 自更新(2026-10-01 接入,不走 Velopack)

- **实现**:`src/ALyricEase.Android/Services/AndroidUpdateService.cs`,注册为 `IAppUpdateService`
  (替换了此前的 Null 占位)。GitHub 抓取/说明清洗与桌面共用核心库的
  `Services/Update/GitHubReleaseFetcher.cs`(JsonDocument 手工取字段,无反射,AOT 安全)。
- **链路**:`releases/latest` 对比 `PackageInfo.VersionName`(数值段比较,容忍 v 前缀)→
  挑 release 资产里 **设备 ABI 匹配的 .apk**(发布是 per-ABI 分包,`Build.SupportedAbis` 命中
  优先,兜底第一个 .apk;没有 .apk 资产 = 视作无更新)→ HttpClient 流式下载到
  `CacheDir/update/`(每次下载前清掉旧包)→ FileProvider content:// URI 调系统安装器。
- **装完即删(2026-10-01)**:系统安装器不回调应用,装成功那一刻感知不到 ⇒ 下载完成时在
  update 目录写 `downloaded-version.txt`(包版本),**应用启动时**(服务构造)发现当前版本
  已 ≥ 包版本就整目录清空;下载了但没装的包(当前 < 包版本)保留。装完当次会话内 APK 仍在,
  下次启动消失;`CacheDir` 本身系统空间紧张时可自动回收。
- **接口语义差异**:`ApplyUpdatesAndRestart` 在安卓 = 调起安装器,**不重启进程**,由用户在
  系统安装器里确认;Android 8.0+ 若未授"安装未知应用",先跳系统授权页,返回后再点一次
  「立即安装」(已下载的 APK 路径保留)。弹窗文案随平台走(SettingsViewModel 的
  `UpdateReadyDescription`/`UpdateApplyText`)。
- **清单要求**(已加,`aapt2 dump` 验过进包):`REQUEST_INSTALL_PACKAGES` 权限 +
  `androidx.core.content.FileProvider`(authority `com.aika1024.alyricease.fileprovider`,
  exported=false)+ `@xml/file_paths`(只暴露 `cache-path update/`)。
  ⚠ 改动清单后必须按 android-notes 的方法用 aapt2 验证真进了包 ——
  构建不报错 ≠ 生效(这次就先撞了"看错旧 APK"的坑:per-ABI 目录下躺着 9-26 的旧包,
  Debug 的真产物在 `bin/Debug/net11.0-android/` 根)。
- **发布要求**:GitHub release 资产里要有 APK(命名含 ABI,如 `*-arm64-v8a.apk`),
  tag 仍须是版本号(与桌面同一套约定);release body 为两端的更新说明来源。
- **首次接入注意**:现有安装的 `versionName=1.0`;发布新版本时记得同步
  `ApplicationDisplayVersion`/清单 `versionName`/`versionCode`,否则本地版本比对永远判"无更新"。

## 五、单实例(2026-10-21,与自启/更新重启共用一条闸)

**为什么加**:开机自启、手动双击图标、更新后 `Update.exe` 拉起新版本,三条路径可能同时到达。
此前全仓库没有任何 `Mutex`/IPC,来两次就起两个完整进程 —— 抢同一份 `state.json`、同一个
`app-.log`、同一个托盘图标;而关闭窗口默认只是"最小化到托盘"(`MinimizeToTrayOnClose`),
用户看不见窗口,会以为没启动,于是再点一次。**"开机后两个实例"的根因是缺这道闸,不是更新。**

| 位置 | 职责 |
|---|---|
| `src/ALyricEase/Infrastructure/SingleInstanceGuard.cs` | 命名互斥量 + 命名事件;`TryAcquire` / `AttachActivator` / `Release` |
| `src/ALyricEase.Windows/Program.cs` | `Main` → 探针分支之后、`StartWithClassicDesktopLifetime` 之前抢锁;失败直接 return;`finally` 里释放 |
| `src/ALyricEase.Windows/App.axaml.cs` | `mainWindow.Show()` 后 `AttachActivator(...)` → `DesktopLifecycleController.RestoreWindow()`(与托盘点击同一条路径) |
| `src/ALyricEase.Windows/Services/VelopackUpdateService.cs` | `ApplyUpdatesAndRestart` 前先 `Release()` |

三条硬约束:

1. **自更新重启前必须让锁**。`ApplyUpdatesAndRestart` → `Environment.Exit` → `Update.exe`
   立刻拉新进程;锁没让出去,新进程会把自己当"第二个实例",发个激活信号就退出,**更新完应用起不来**。
   代码里放在 `try/finally` 里的 `Apply` 之后那句 `TryAcquire` 只兜底"更新链没接管进程"的分支
   (`Environment.Exit` 不展开 `finally`)。
2. **所有 `--selftest-*` / `--sharetest` 必须在抢锁之前 return**。它们是独立诊断进程,
   要允许并行跑;挡在闸后面会让探针静默变成"激活首实例然后退出"。
3. **只在 Windows 启用**。`OperatingSystem.IsWindows()` 早退,Android 由系统保证单实例;
   `EventWaitHandle.TryOpenExisting` 有 `CA1416` 平台标注,`RequestActivation` 里也补了判断。

实现细节:

- 命名对象用 `Local\`(当前登录会话)而非 `Global\`;名字与 exe 路径无关,所以安装版
  (`current\`)、本地 AOT 输出(`artifacts\`)、更新前后新旧版本共用同一把锁。
- 首次持有用 `WaitOne(0)` + `catch (AbandonedMutexException)`:上一个实例被强杀时所有权直接转过来,
  否则会永远卡在"已有实例"。
- 激活等待走 `ThreadPool.RegisterWaitForSingleObject`(不额外养阻塞线程);回调在线程池,
  `App` 自己 post 回 UI 线程。
- 启动期间收到激活(窗口未建好)记 `_activationPending`,`AttachActivator` 时补发。
- 第二实例重试 20×50ms 等激活事件出现(首实例可能还在启动);等不到也静默退出,不多开。

**验证方式**(无需探针,直接起两次即可):

```bash
EXE=bin/Debug/net11.0-windows10.0.19041.0/ALyricEase.Windows.exe
"$EXE" & sleep 7; "$EXE" & sleep 5
tasklist //FI "IMAGENAME eq ALyricEase.Windows.exe" //FO CSV   # 只应有 1 个
```

2026-10-21 实测日志(两个 PID,后者 55ms 内退出):

```
[PID:36072] Single instance acquired. Mutex=Local\ALyricEase.SingleInstance
[PID:28292] Another instance is running; activation signal sent. Attempt=1
[PID:36072] Activation requested by another instance; restoring main window
[PID:28292] Another instance is active; exiting
```
