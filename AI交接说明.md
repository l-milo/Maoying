# 猫影播放器（PlayerShell）项目交接说明

> **当前状态（2027-01-01 21:5x，r59 已发版）：本地源码与正式版 = r59（自检基线 136）；GitHub Release latest = r59（两资产已核验：MaoyingSetup.exe 207,582,850 字节 / MaoyingPatch.zip 834,410 字节，镜像下载补丁哈希一致）；GitHub 源码 = f5473ba（main：r54~r59 合并提交 + 远端审查修复以本地口径收束 + app.ico 进仓修复干净 clone 编译）；桌面纯净安装包已更新为 r59（E2E 全过：248 文件/LZX/0 pdb/四件套哈希一致/装后 selftest 136）。**
> 版本号已统一：`AppUpdater.BuildRevision = 55` 与 `index.html` 的 `APP_BUILD_REVISION = 55`（双处一起升是铁律，见第六节第 5 条）。
> **新会话 60 秒上手**：①读本节当前状态 → ②第一节产品方向（一切决策的依据）→ ③第六节铁律（动手前必读，尤其第 2 条「未说开工不动手」）→ ④第五节拿编译/自检/交付命令 → ⑤第七节看基线与待办 → ⑥第八节找最近一轮版本小节。改任何代码前：备份到 C:\dev\backups + 查猫影进程 + 核对版本号与哈希（防并行会话）。
> （历史头部存档：2026-12-31 r47 时点曾记「GitHub latest=r37、正式版/源码=r47 本地版」，已被上方状态取代，详细史见第八节各版本小节。）

## 一、产品方向与路线（先读这个；2027-01-01 用户拍板，长期有效，同步存于 W 全局规则第 10 条与 user-w 记忆库 maoying/product-direction.md）
- **一句话定位：猫影的核心不是播放视频，而是自动帮用户找到最值得播放的资源**——「输入片名 → 秒出结果 → 自动找到最高清最完整最流畅的可用线路 → 点击即播」，用户不需要懂片源/线路/辨真假 4K。
- 功能五层级：P0 聚合搜索（快/全/准）、P0 真实画质探测（**核心卖点**：不信虚标）、P0 智能线路排序（点开详情第一条就值得播）、P0 播放与加载（起播快/不卡/拖动快/断流恢复）、P1 观看体验（预览/字幕/弹幕/续播/连播）。
- 精力分配：探测 25~30%｜排序与选源 20~25%｜播放 20%｜搜索 15~20%｜内存/效率 10%｜UI 5%｜更新安全与维护 5%（并行推进不等最后）。
- **版本路线（主题为准，编号顺延实际版本）**：①核心正确性 ✅（=r51b/r51c/r54 批次一/r55 部分覆盖）→ ②**画质探测专项（下一轮）**：可播线路识别率 ≥95%、准确率、速度、失败分类；首帧无图 267 次×10~18s 为最大浪费源（原批次三的首帧治理并入此轮）→ ③核心效率专项：增量排序、优先队列、重复请求合并、固定窗口推送（原批次二/三剩余）→ ④播放性能专项：起播/快进/切集切线/智能缓冲/故障恢复/主播放绝对优先 → ⑤智能选源：播放反馈采集（起播耗时/缓冲/卡顿本地记账喂排序）→ **「智能优选」自动选线闭环**（新能力，动排序前单独预审；保留手动模式）→ ⑥长期稳定：内存治理/缓存回收/异常恢复/更新安全（原批次五）。
- 验收指标表（目标非现状）：启动至可操作≤1s｜缓存命中搜索≤100ms｜联网首批≤1s｜详情首批线路≤1s｜已缓存画质≤100ms｜**可播线路画质识别率≥95%**（不可播线路单独统计）｜首次起播≤2s｜预览缓存命中≤50ms｜同线重复并发探测=0｜实测被虚标反超=0｜错误回填=0；联网项固定片源同网络对比。
- **不做清单（长期有效）**：大规模重写、砍一半代码、换播放内核、换前端栈、堆设置开关、反复推翻界面、为跑分加并发、核心体验未成前堆辅助功能。
- 宣传口径：不信虚标，探测真实画质 / 全网搜片，自动筛选优质线路 / 多源比对，寻找更完整的剧集 / 少一点挑选，多一点观看。主语——**猫影，让好片源自己排到前面。**
- 已核实技术点（✅已修勿重做 / ⚠️真问题待做 / 🆕新能力）与批次剩余清单 → **第七节（活页，每次交付后只更新那里）**。
> **最新铁律（用户 r34 实测后明确）：以后不做真机验证——不启动测试猫影 GUI、不抓图、不自测播放器效果、不碰用户鼠标键盘，由用户自己真机验收；只做改前备份、编译 0 错、隔离纯逻辑 `--selftest` 和 HTML JS `vm.Script` 语法检查（安装器只做命令行落盘与文件校验 E2E）。**（2026-12-31 r39 用户本人解除限制：「开工，你可以自己用真机验收」；执行口径=允许真机验收、优先靠日志拿数字、不硬性接管用户鼠标键盘。r41 本轮只做编译+隔离 selftest+HTML 语法+JS 逻辑单测，未启动 GUI 真机。）

## 二、这是什么软件
「猫影」是 Windows 桌面视频播放器：C# WinForms（.NET 8）+ WebView2 做界面外壳，界面是本地 HTML/JS，播放内核是 mpv（libmpv-2.dll）。支持「猫源（Cat 类源，内置 Node 运行时跑）」、Emby 服务器源、JSON 接口源。支持 Win10 / Win11 64 位，不支持 Win7。

## 三、源码与工程（只改这两个工程）

### 1. 播放器本体源码：C:\dev\PlayerShell
- 工程文件：C:\dev\PlayerShell\PlayerShell.csproj（net8.0-windows、WinForms、输出程序名「猫影」，RootNamespace 仍为 `PlayerShell`；WebView2 依赖，发布后会自动剔除 WPF 多余 dll；libmpv-2.dll、vulkan-1.dll、ui/、runtime/ 会随发布拷贝）
- 界面主文件：C:\dev\PlayerShell\ui\index.html（单文件大前端：站点页、全局搜索、详情页、设置、深浅色主题、画质角标、源筛选平铺、详情「展开/收起」、自动更新入口、自动更新桥接 `APP_BUILD_REVISION` 等）
- 播放器窗口页：C:\dev\PlayerShell\ui\player.html（mpv 浮层 UI：控制栏、进度条预览图 `#seekTrack`、右键长按 2× 倍速/单击快进 5 秒、弹幕渲染与轨道分配 `rebuildDmAssignment`、字幕弹窗 `buildSubPopup`、中英双语胶囊、机翻按钮与 `#mtBar` 进度胶囊）
- AppServices.cs：核心业务逻辑（站点货架、全局搜索并发与超时、详情自动搜片与拉线路、源过滤、隐藏内置源处理、`SaveAutoUpdateSettings`）
- Bridge.cs：C# 与前端 JS 之间的消息桥（前端 `buildSiteDetail`、自动更新 `getAutoUpdateState`/`checkAppUpdate`/`downloadAppUpdate`/`applyAppUpdate`/`saveAutoUpdateSettings` 等都在这里对接）
- Storage.cs：配置与源列表读写（settings.json，写盘用临时文件原子替换并留 `.bak`）、纯净分发模式判断 IsPureDistMode()（靠 exe 同目录有没有 pure_dist.flag）、非纯净模式自动剔除纯分发内置源 SanitizeSourcesForMode()
- Models.cs：数据模型（含 `AppSettings.AutoCheckUpdate`，**默认 false**，`DmAreaPct` 等弹幕与播放设置项）
- AppRules.cs：纯函数规则库（片名解析、季号识别、防跨季模糊搜索 Fuse Bitap、拼音首字母、清晰度推断、免登/网盘判断、线路排序与实测撒网分配规则，以及内置 `--selftest` 纯逻辑自检套件）
- AppUpdater.cs：应用内增量补丁自动更新（仓库 `l-milo/Maoying`，补丁资产 `MaoyingPatch.zip`，GitHub Releases 网页跳转 + 固定资产地址避开匿名 API 403 限流；比较 `tag` 数字与 `BuildRevision`，**只有 tag 数字 > BuildRevision 才提示更新**）
- QualityProbe.cs：线路画质/网速实测（r18 起清晰度与网速分开交卷：mpv 解码出尺寸立即回报清晰度亮角标，网速后台独立测完只更新 Mbps）
- CatHost.cs / CatManager.cs / CatBundlePatcher.cs：猫源运行宿主与多猫源并行管理（node 运行时在 `runtime\node\node.exe`，独立端口/DB/Cookie/日志，并发启动上限 3）
- EmbyHost.cs / JsonCmsHost.cs：Emby 源和 JSON 源接入
- MpvPlayerForm.cs / MpvApi.cs：mpv 播放窗口与 mpv 接口封装（含卡顿看门狗与快速重连、历史续播修复、字幕双轨开关与关闭记忆 `ApplySubLayoutInternal`/`FindLangPair`、机翻调度 `StartMtTranslateAsync`/`CancelMtJob`、进度条预览悬停 `HandleHoverThumb` 超时 11s）
- SubtitleTranslator.cs（r27 新增，自动随 SDK globbing 编入 `猫影.dll`，无新增外部 DLL）：SRT/VTT/ASS 解析与 VTT 生成（`ParseCues`/`FormatVtt`）、UTF8/UTF16 BOM 与 GB18030 字幕文本编码回退（`DownloadTextAsync`）、HLS `#EXT-X-MEDIA:TYPE=SUBTITLES` VTT 提取（`TryExtractHlsCuesAsync`）、SHA256 内容哈希（`ComputeContentHash`）、必应免 Key 翻译（直连 `cn.bing.com`，见第五节铁律）
- MainForm.cs / Program.cs：主窗口（WebView2 承载 index.html）与程序入口（含单实例互斥锁 `Local\Maoying.SingleInstance.4B7D9E21`、纯逻辑 `--selftest` 入口、`Storage.Init()` 前处理自检）
- ThumbnailFetcher.cs：进度条悬停预览图抓取（r28 修复黑图：普通非分层离屏窗口 `(-3200,0)`、`cache=yes`、`frame-step` 强制出帧、纯黑帧丢弃、缩成宽 336px JPEG 质量 78、缓存分桶 `Math.Floor(sec/2+0.5)` 对齐前端 `Math.round(sec/2)`）
- DoubanService.cs：豆瓣首页数据；HttpUtil.cs：HTTP 工具；LocalImageServer.cs：封面缓存与本地图片服务（`?k=<Token>` 鉴权、拦截内网防 SSRF）；DpapiUtil.cs：本地凭据加密
- 项目笔记：C:\dev\PlayerShell\PROJECT_NOTES.md（含详细架构约定 + r4～r21 各轮历史 + r28 专节；**注意：中间跳过了 r22～r27 的详细条目**，r22～r28 的完整桥接见本文第六节，后续维护可把 r22～r27 补写进 `PROJECT_NOTES.md`）。

### 2. 安装器工程：C:\dev\MaoYingSetup
- 工程文件：C:\dev\MaoYingSetup\MaoYingSetup.csproj（自包含单文件压缩发布，内嵌资源 `..\maoying_pure_payload.zip`，逻辑名 payload.zip）
- 源码：C:\dev\MaoYingSetup\Program.cs（界面 + 安装逻辑）
- 当前功能（r20 起）：选任意父目录会自动在其下新建「猫影」子文件夹（已叫「猫影」则不套两层，盘根路径已防 `D:猫影` 相对路径坑）；装完自检 hostfxr.dll/coreclr.dll 等关键文件（缺失则抛中文大白话原因且**不创建桌面快捷方式、不假装成功**）；「防误删：加入安全中心白名单」按钮（runas 一次 UAC 执行 `Add-MpPreference -ExclusionPath`）；支持 `--install-to / --shortcut-dir / --report` 自动化 E2E。
- 发布参数必须带 `RestoreSources`（见第四节）。

## 四、编译产物 / 正式版 / 数据目录（别搞混！）
- **用户日常在用的正式版：D:\猫影\Windows正式版**
  - 注意：以前叫 D:\桌面\播放器\Windows正式版，用户已把整个文件夹移到 D:\猫影，旧路径已不存在。桌面快捷方式 `D:\桌面\猫影.lnk` 指向这里。
  - 正式版里**绝对不能放 pure_dist.flag**（放了就变成隐藏源的纯净模式），也不要留 `.pdb`，保留里面的 `.prev_*` 历史备份文件和 `_prev_backup`（当前目录含 `.prev_*` 共 249 个文件，其中 `publish_r28` 净发布产物为 246 个文件）。
  - 当前正式版四件套与 `publish_r55` 一致（2027-01-01 r55 同步（含远端断言采纳补丁），进程=0，robocopy 覆盖+LZX 压缩，0 `.pdb`、无 `pure_dist.flag`，`_prev_backup` / `.prev_*` / `使用说明.txt` 保留，桌面 `猫影.lnk` 目标未变；正式版隔离无头自检 128/128）：
    - `猫影.exe` SHA256 前 16 位 = `0BACB04A6D5B2529`（apphost 多轮未变）
    - `猫影.dll` SHA256 前 16 位 = `2F7D08F60C0FD253`（r55 含远端断言采纳）
    - `ui\index.html` 含 `APP_BUILD_REVISION = 55`，SHA256 前 16 位 = `7F860544FEF77295`（r55）
    - `ui\player.html` SHA256 前 16 位 = `9CD1E6FADC21F9BA`（r51 以来未变）
    - `hostfxr.dll` SHA256 前 16 位 = `EBEAB9F4BBD35A00`
- **发给朋友的纯净安装包：D:\桌面\猫影安装包.exe**
  - 当前为 **r52 版本打包**（2027-01-01 00:40 随 GitHub Release r52 发布，这是最新已发布版本；大小/哈希/E2E 记录见 r52 小节）。r53 起攒版本未重打安装包/补丁包；重打流程照第四节第 4 步与 r52 小节的打包注意事项（payload 条目正斜杠、PowerShell 5.1 逐条写入等）。
  - 制作流程：把本体 publish 产物去掉 `*.pdb`，加上 `pure_dist.flag` 和「给朋友看的使用说明.txt」压成 zip 存为 `C:\dev\maoying_pure_payload.zip` → 重新 publish 安装器 → 把 `C:\dev\MaoYingSetup\bin\publish\猫影安装包.exe` 复制覆盖到 `D:\桌面\猫影安装包.exe`（删掉同名 `.pdb`）。本机已有 r28 专用的 `build-patch.ps1`（如果源码根目录存在）用于生成 `MaoyingPatch.zip` 增量包，发 GitHub Release 前 tag 数字必须大于发布代码里的 `AppUpdater.BuildRevision`。
- **用户配置/收藏/观看历史目录：C:\Users\王文杰\AppData\Roaming\PlayerShell**
  - `settings.json`（当前用户 4 个源：1 猫源 + 3 Emby；`AutoCheckUpdate=false`；`DmAreaPct` 用户原值 20）、`favorites.json`、`history.json`、`skips.json`（仅用户手动标记过的片头片尾才记录，自动跳片头片尾只认这里的非零记录）、`logs\app_YYYYMMDD.log`、`cache\` 都在这里，**绝不能删**。
  - r27 机翻字幕缓存目录：`%APPDATA%\PlayerShell\cache\mtsub\zh_<SHA256前32位>.vtt`（纯字幕内容哈希命名，翻过一次下次直接命中缓存秒开）。
- 改代码前备份目录：`C:\dev\backups`（每次改动前先建带时间戳的快照子目录；近期清单见附录 B，历史全量保留）。
- .NET 8 SDK 位置：`C:\dev\dotnet8\dotnet.exe`（不要用系统默认 `dotnet`：`C:\Program Files\dotnet` 只有 .NET 7，直接双击/直接运行测试 apphost 会报 `-2147450730` 缺运行时；跑测试 dll 时先设 `$env:DOTNET_ROOT='C:\dev\dotnet8'` 再 `& 'C:\dev\dotnet8\dotnet.exe' <测试dll>`）。
- 效果图、演示页、给用户看的交付文件统一放 `D:\猫影\`（2026-12-30 用户指定「以后都放这里」；不散放 C:\dev）。
- 当前最新本体发布目录：`C:\dev\PlayerShell\bin\publish_r55`（`publish_r44`～`publish_r54` 及更早仅作历史参考，**不要**覆盖回正式版；其中 publish_r48 目录内容实为 r51 时期产物）。
- 语法检查用的独立 node：`C:\dev\node_tools\node.exe`（v22.23.2，可从 HTML 抽出 `<script>` 后用 `new vm.Script(...)` 做纯语法检查，不启动窗口）。

## 五、标准编译 / 自检 / 交付命令（已按 r35 铁律清理，覆盖旧的 r28 交付规则）
1. 本体自包含发布（升新版本时同时改 `AppUpdater.cs` 的 `BuildRevision` 和 `ui\index.html` 的 `APP_BUILD_REVISION`；发布目录用当前新版本号如 `publish_r55`）：
   `& "C:\dev\dotnet8\dotnet.exe" publish "C:\dev\PlayerShell\PlayerShell.csproj" -c Release -r win-x64 --self-contained true -o "C:\dev\PlayerShell\bin\publish_r35" -p:UseAppHost=true -p:RestoreSources="https://api.nuget.org/v3/index.json" -v:m`
   产物应为 246 个非 `.pdb` 文件，含 `hostfxr.dll`、无 `pure_dist.flag`。两份 HTML 内联 JS 用 `C:\dev\node_tools\node.exe` 抽 `<script>` 做 `new vm.Script(...)` 纯语法检查。
2. 纯逻辑隔离自检（无界面、在 `Storage.Init()` 前即退出；**严禁**不带隔离环境变量直接运行 `猫影.exe`）：
   用 `ProcessStartInfo` 启动（不要用 `Start-Process` 不带隐藏参数导致闪窗）：
   `$psi = New-Object System.Diagnostics.ProcessStartInfo`
   `$psi.FileName = "C:\dev\PlayerShell\bin\publish_r35\猫影.exe"`
   `$psi.Arguments = '--selftest "C:\dev\r35_selftest.json"'`
   `$psi.UseShellExecute = $false; $psi.CreateNoWindow = $true`
   `$psi.Environment['PLAYER_SHELL_TEST_DATA_DIR'] = "C:\dev\st_iso_xxx"`
   `$p = [System.Diagnostics.Process]::Start($psi); $p.WaitForExit(60000) | Out-Null`
   检查 JSON `ok=True`、`failed=0`、`passed` 等于当前预期基线（**当前 r35 基线为 88/88**，新增断言会加在 `AppRules.SelfTest()`）。跑完自检后临时隔离目录与结果文件可删除。
3. 同步正式版（**绝不主动关用户正在用的猫影**）：先查 `Get-Process -Name '猫影'` → 若有进程，说明用户可能正开着在看，**不要关它、不要硬覆盖锁定文件**，可以先完成安装包/补丁/GitHub，并告诉用户「关掉猫影后跟我说一声我 2 秒同步」；进程为 0 时再核对正式版当前哈希符合预期（防多会话并行覆盖）、备份四件套到 `C:\dev\backups`，复制新发布产物非 pdb 文件（不放 `pure_dist.flag`、删根目录 `.pdb`、保留 `_prev_backup`），跑：
   `compact.exe /c /s:"D:\猫影\Windows正式版" /exe:LZX /i /q`
   压缩后实占约 125MB，逐个核对正式目录四件套与 publish 的 SHA256 一致。桌面 `D:\桌面\猫影.lnk` 目标保持指向 `D:\猫影\Windows正式版\猫影.exe` 不动。
4. 纯净 payload 与重打安装器（必须带 `--self-contained true` 和 `RestoreSources`）：
   - 以最近一版纯净 payload zip（如 `C:\dev\maoying_pure_payload_r35.zip`）为模板，把程序文件替换为新 publish 的非 pdb 文件（保留 `pure_dist.flag` 和「给朋友看的使用说明.txt」，共 248 条目、0 pdb），另存 `maoying_pure_payload_r<新版本>.zip` 并复制覆盖 `C:\dev\maoying_pure_payload.zip`（安装器 csproj 内嵌这个文件）。
   - 安装器发布：`& "C:\dev\dotnet8\dotnet.exe" publish "C:\dev\MaoYingSetup\MaoYingSetup.csproj" -c Release -r win-x64 --self-contained true -p:RestoreSources="https://api.nuget.org/v3/index.json"`
   - 实际产物在 `C:\dev\MaoYingSetup\bin\Release\net8.0-windows\win-x64\publish\猫影安装包.exe`，复制到 `C:\dev\MaoyingSetup.exe`（GitHub 资产名）；先做纯文件 CLI E2E 全过后再覆盖 `D:\桌面\猫影安装包.exe`。
   - 纯文件 CLI E2E（**不启动装后的播放器 GUI**）：`Start-Process -FilePath 'C:\dev\MaoyingSetup.exe' -ArgumentList @('--install-to', $临时父目录, '--shortcut-dir', $临时快捷方式目录, '--report', $报告路径) -Wait -PassThru -WindowStyle Hidden`。核对 `ok=true`、自动建「猫影」子目录、248 文件、LZX 生效、有 `pure_dist.flag` 与 `hostfxr.dll`、0 pdb、四件套哈希一致、用第 2 步 `CreateNoWindow` 跑装后无头 selftest 全过、测试快捷方式指向正确且用户桌面快捷方式未变；清理临时目录。
5. 交付规则（**以本条为准，旧的「不要主动重打安装包或推 GitHub」规则已作废**）：本体改动交付时，只要用户已授权「开工」，默认一并完成 **① 本机正式版（用户猫影在跑则不硬同步并明确说明）② 桌面纯净安装包 `D:\桌面\猫影安装包.exe` ③ `MaoyingPatch.zip` ④ GitHub Release**（tag 如 `r35`，加 `--latest`，资产名 `MaoyingSetup.exe` 与 `MaoyingPatch.zip`，`patch.json` 为 UTF-8 无 BOM，字段 `builtAt/tag/files[{path,sha256大写}]/version`，`version` 与 `tag` 数字与 `BuildRevision` 一致且大于旧版以便软件内更新）。交付后必须核验 `gh api repos/l-milo/Maoying/releases/latest` 指向新 tag、两资产 size 与 digest 与本地一致、`gh-proxy.cc` 镜像下载补丁哈希一致。交付方式直接落盘同步正式目录。**2026-12-30 r37 起用户改节奏：平时改动不自动发 GitHub，攒多个版本等用户明说「出」才发；用户要求前端视觉按 Apple SwiftUI/HIG 规则做（SF 系字族、克制材质、系统语义色、分组列表/分段控件规范）**，不用 `present_files` 发 zip/安装包，也不用旧版实拍预览图冒充新版效果。

## 六、铁律（踩坑总结，务必遵守）
1. **不做真机验证 + 唯一允许运行的程序入口（2026-12-30 r35 用户明确铁律）**：用户原话「以后不要真机验证了，以后我自己验」。**严禁启动测试猫影 GUI、严禁做预览/字幕像素或速度实测、严禁抓图、严禁碰用户鼠标键盘，测试由用户本人真机验收。**唯一允许运行的 `猫影.exe` 调用是纯逻辑 `猫影.exe --selftest <结果.json>`（在 `Storage.Init()` 与 GUI 前即退出），且仍必须配 `PLAYER_SHELL_TEST_DATA_DIR` 临时隔离目录 + `CreateNoWindow=true`（双保险防污染用户真实 `settings.json`）。装后自检同样只跑无头 `--selftest`，绝不启动装后播放器界面。
2. **工作模式铁律（最高优先级）**：用户没说「开工」之前只讨论方案、不改代码/不做正式实施。先用人话复述目的确认，再出预审方案（目标梳理、可选路线、优缺点、工作量、风险点、待确认疑问）。**「给我修复/解决问题，不是让你给建议」只表示最终必须把问题修好落地，不等于跳过预审或直接获得开工授权**；只有用户明确说「开工」（或当轮明确写「直接改代码/不用方案直接开工」）才可实施。注意：`working-experience` 目录下若有「直接修好交付/不等二次确认」之类的经验文件，只代表「最终交付要修好」，**不能覆盖本条「未说开工不动手」铁律**。沟通用大白话、简洁直接、首行给结论，少用术语黑话（用户多次强调「说人话」）。字幕口径锁定勿改反：「上面中文，下面英文」＝中文顶部、英文底部一上一下分开；「中英都在下面」＝英上中下两条在底部挨着。
3. **截图与隐私底线（r34 的离屏 WGC 真机验收方案已作废）**：r34 时期用的「移屏外窗口 + 离屏 WGC + CDP 模拟鼠标」真机验收方案**从 r35 起不再使用**（用户嫌麻烦、明确禁止真机验证）。但隐私教训永久保留：**绝不全屏 BitBlt/PrintWindow 抓屏**（会拍到用户前台聊天软件和输入法候选框，r34 踩过坑）、不占用户鼠标键盘、不置顶、不强杀/强关用户的正式版。若用户之后反馈某问题，优先只读看 `%APPDATA%\PlayerShell\logs\` 下 `app_YYYYMMDD.log`（如 `Thumb` 行的 `stage=`）做诊断，不用开软件测。
4. **多会话并行风险（2026-12-29 20:39 刚发生过并安全化解）**：用户可能同时开两个会话改同一个 `C:\dev\PlayerShell`。每个会话动手改代码或同步正式目录前，**必须先查源码和正式版当前哈希/版本号**，不能拿自己几小时前的备份整体覆盖回去，否则会冲掉别的会话刚写的新功能（本次 r27 与 r28 靠共享源码先后编译避免了冲突，纯属时间顺序凑巧）。同步正式版前先备份正式版当前三件套并确认哈希。
5. **版本号双处同步与补丁包格式**：`AppUpdater.BuildRevision`（C# 常量，决定能否识别更新）与 `index.html` 的 `APP_BUILD_REVISION`（前端显示用）必须一起升（当前均为 **55**）。往 GitHub 发 Release 时，tag（如 `r35`）里的数字必须大于被升级用户当前的 `BuildRevision`（这样旧版软件内「检查更新」才能拉到补丁）；`patch.json` 里 `version` 与 `tag` 也同步为该数字（r35 为 `35` / `"r35"`）。`C:\dev` 根目录**没有** `build-patch.ps1`（旧脚本不存在），补丁包直接用 PowerShell `[IO.Compression.ZipFile]` 生成：5 个条目 `patch.json`（UTF-8 无 BOM，四件套 `sha256` 用大写 HEX，`files` 数组元素 `path` 用 `猫影.dll` / `ui/index.html` 这种正斜杠相对路径）+ `猫影.dll`、`猫影.exe`、`ui/index.html`、`ui/player.html`；绝不能混入 `.prev_*` 或个人配置。GitHub token 用 `git credential fill` 取并设 `$env:GH_TOKEN`，用完清环境变量，不要在聊天或文档打印 token。
6. **Clash/系统代理大坑（r27 实测）**：用户系统常驻代理 `127.0.0.1:7897`（`ProxyEnable=1`）。`.NET HttpClient` 默认 `UseProxy=true` 走该代理时，访问必应翻译 `POST https://cn.bing.com/ttranslatev3` 会返回 **HTTP 200 但 0 字节空 body**（而 `curl.exe` 默认不走 Windows 注册表代理所以直连能通，极具迷惑性）；谷歌 `translate.googleapis.com` 和 `api.mymemory.translated.net` 在该网络下均返回 **429**。因此 `SubtitleTranslator.cs` 里 `BingHttp` 和 `SubHttp` 都设了 **`UseProxy = false` 直连**；后续新增翻译或字幕下载网络请求时不要随手改回走系统代理。必应 POST 要直接打 `https://cn.bing.com/ttranslatev3`（打 `www.bing.com` 会 302 跳成 GET）。
7. **后台测试子进程踩坑**：在 PowerShell 里不要用 `add_OutputDataReceived({ ... })` 异步回调读子进程输出（子线程无 Runspace 会直接让整个 `pwsh` 崩溃，退出码 `0xE0434352`）；改用 `ReadToEndAsync()` + `WaitForExit(ms)` 超时 Kill。另外 C# 控制台测试若未捕获异常，可能只留空文件以 `0xE0434352` 退出且 stderr 为空，测试 `Main` 必须自己包 `try/catch` 并 `Console.WriteLine(ex.ToString())`。
8. 纯净安装包验收 E2E 标准（已按 r35 改为纯文件 E2E）：核对 payload zip 内含 `pure_dist.flag`、`hostfxr.dll`、0 个 `.pdb`、248 个条目；CLI 安装（`Start-Process -Wait -PassThru -WindowStyle Hidden` 带 `--install-to`/`--shortcut-dir`/`--report`）自动建「猫影」子目录且 `ok=true`，装后四件套哈希与 publish 一致、无头 `--selftest` 全过。**不再启动安装后的播放器 GUI 去查首启 `settings.json`**（纯净性由 `pure_dist.flag` 代码分支保证：只出 1 个隐藏源 `src_pure_builtin_mumao`（Kind=cat, On=true）且 0 个 Emby，首启由用户自验）。
9. 不要动用户的桌面快捷方式目标（`D:\桌面\猫影.lnk` 保持指向 `D:\猫影\Windows正式版\猫影.exe`）、不要删 `%APPDATA%\PlayerShell`、不要强杀或主动关闭用户正在看的正式版、不要在聊天/文档/Release notes 里泄露用户 Emby 地址/账号/token 或 mpv URL 里的 `api_key`。`storage.json` / `settings.json` 里的私人 Emby 配置也绝不能带进纯净安装包或外发包。
10. **长期记忆整理与维护规则**：长期记忆只保留 **2 条有效偏好**，不堆版本哈希和单次任务流水：① 全局工作模式铁律（当前 ID `p1_AQDooT1f4RQ`，对应 `mem://preference/p1_AQDooT1f4RQ`，**保持不动**，只有用户明确修改工作规矩时才改）；② 猫影工程与交付铁律（含路径、打包交付规矩、「不做真机验证」铁律、字幕口径和一句话当前版本状态）。注意：`memory revise` 每次会把旧 ID 停用并**生成新 memory_id**（例如本条已从 `p1_AQFBzgyC1Bg` 变成 `p1_AQE3iIe8FC4`），因此**下轮要改记忆前先调用 `memory list` 查当前有效 ID**，引用记忆时正文里填最新 ID 对应的 `mem://preference/<最新ID>`。四件套 SHA256、文件大小、安装包字节数一律不写进记忆正文，统一查本文档与 `C:\dev\PlayerShell\PROJECT_NOTES.md` 最新段。

## 七、当前基线与已知问题（活页节：每次交付后只更新这一节；路线编号见第一节）
- **性能基线（r54 前，读 20261231+20270101 两天日志只记数字）**：启动 156 次；真实搜索 3 次 4853/4919/10024ms、首批 67ms；缓存直出 1 次（15min 前完整快照）；探测成功 234（手动 31/自动 203，r53 后耗时中位 2.6s/p90 4.0s）；解析超时失败 107 次；**首帧无图失败 267 次、单次 10.3~17.8s（两天约 49 分钟纯白烧，最大浪费源，留给画质探测专项治理）**；预检秒判 2 次（403/404）；熔断跳过 5 次。r55 后新基线待画质探测专项开工前重测。
- ✅ 已修勿重做：ProbeHub 同线并发竞态（r51c 原子占位）、标称压过实测（r51b/r51c 口径+断言）、同线单任务、失败分类冷却（r50→r56 升级为四类矩阵：死链/无正片轨 60min、首帧超时 30min、异常 10min）、LineKey 截断与 URL 键丢参（r54）、内存画质缓存 24h 读校验（r54）、无正片轨快速判死+探测 UA 统一 Chrome（r56）、探测推送 450ms 固定窗口（r57，不再被连续结果推迟）、worker 领任务改脏标记缓存序（r57，不再每次全量排序）、探测回填增量重排（r57，只重排受影响站点，奇偶校验断言兜底）、预检并入快速通道（r57，一次请求替代两连击）、**起播复用探测解析（r58：同线同集 3min 内点播直接用探测已解析的地址，省一次 12~30s 猫源解析；有界 240 条+同集/过期双重防呆）**
- ✅ 播放性能现状盘点（r58，路线④大部分已有着落，勿重做）：主播放绝对优先=播放中后台探测全停（r8 PauseByPlayback，手动除外）；预览预生成节流=hover 任务优先+播放中 5s 单飞+脉冲唤醒（r39/r44）；卡顿看门狗自动重载本身就走新鲜解析（r26/r51，地址过期场景已覆盖）；缓冲参数已到位（cache-secs=120s + demuxer-max-bytes=512MiB，r34/r49 定版）
- ✅ 已修勿重做（r59 智能选源第一批）：播放反馈账本 PlayFeedback.cs（线路级 7 类样本、12 条窗口、7 天过期、落盘 play_feedback.json 与画质缓存同键口径）、信任分融入 SortCandLines 同画质档（画质铁律不动）、起播/卡顿/完播/退出/救援失败五类挂点进 MpvPlayerForm、智能优选按钮（详情页主按钮旁+播放页换线弹窗头部）
- ⚠️ 真问题待做：`_urlLocks`/`_speedOnlyTriedUtcTicks`/`_failedAt`（+`_failClass`）无清扫（路线⑥内存治理）；**`RecomputeAndPushCard` 卡片角标声明档可压过实测（核实为真：declSc > bestAnySc 时 Emby 声明 4K 盖过实测 1080P 角标——探测/排序专项时统一到 EffectiveQualityScore 口径）**；**`TtlMemCache` 超限只清过期项无硬上限（核实为真：Set 仅在超限时删过期项，TTL 5/15min 属低危，治理时加「超限强制裁最旧」）**；Emby/JSON 底层请求取消传导（r53 已通猫源，待核 Emby/JSON）；HLS 声明 RESOLUTION 采信口径（r45 拍板保持，仅日志留档，若要改「暂定+校验」需用户重新拍板）
- 🆕 新能力未开工：播放反馈采集；「智能优选」闭环；站点级搜索缓存细化（有效直用/过期重搜/失败补搜/冷却跳过四态）
- **GitHub main 已知问题（随下次 push 修复）**：①仓库缺 app.ico——干净 clone 编不过（worktree 实测 CS7064；libmpv/vulkan/runtime 亦未进仓，本地靠未跟踪文件）②main 上的远端合并带 pick 自检回归（本地 r55 已保留特例，推上去即修复）
- **画质识别率统计口径（r56 定版）**：识别率 = 「有正片轨且测出档位」÷「有正片轨的线路总数」；仅海报/图片轨与纯音频线路单独计数，不掺进分母；「首帧无图」细分为「无正片轨（快速判死，新日志 Probe fail nofilm）」与「有轨但超时（Probe fail pixel）」两类分别统计。探测专项收尾时按此口径读日志对比前后成功率。
- 交付纪律（每轮相同）：改前备份（源码先快照到 C:\dev\backups，本轮 r56 漏了这步已如实记入其小节）→ 编译 0 错 → 隔离 selftest（基线 130+新增）→ 双 HTML 语法 → 正式版同步（查进程 + **核对同步脚本内源目录再执行**，r56 的教训）→ 更新本节与版本小节；打包发 GitHub 等用户明说「出」。

## 八、版本历史（r21 → r59 按时间顺序；当前状态以顶部为准，待办以第七节为准）
当前基线：GitHub latest=**r52**；正式版与源码=**r55 本地版**（r54 效率批次一 + r55 精简轮，未打包未发）。下面各版本段落为历史演进记录（里面提到的当时基线如 r37/r38/r45 仅代表当轮历史状态），当前交接状态以文件顶部「当前状态」为准：

- **r22～r24（约 18:30～19:20）：弹幕黑边起排 + 卡顿看门狗/启动黑屏修复（对应备份目录 `20261229_182711-dm-lane-blackbar`、`20261229_184520-stall-thumb-blackfix`、`20261229_185859-startup-s1s2`、`20261229_191801-startup-shield-r24`）**
  - 用户曾反馈「弹幕移到最左边会串位」「弹幕放到播放器正下方（最顶部黑边）」「可以放画面里，不是有调显示区域的吗」。本轮改过弹幕起始位置（注意：r24/r27 期间弹幕起始规则又演进过一次，**最新有效规则见 r27**，不要恢复 18:30 的旧起排公式）。
  - 用户反馈「播着播着黑屏（或画面暂停但进度条还在动）」和「打开软件黑屏好几秒比之前慢」「浅色模式双击打开先黑后变浅」。对应加了 mpv 卡顿检测/看门狗与重连优化、启动加速与浅色启动防黑屏处理（主窗口 WebView2 浅色背景/启动遮蔽），并加入系统 Defender 白名单相关处理。用户中途反馈「关了快速启动开关之前的版本不慢」，后经 r24 调整确认可用（用户回复「可以了」）。
- **r25（19:30，备份 `20261229_193048-history-resume-nohang-r25`）：历史记录续播「未响应/一个都看不了」修复**
  - 用户双击开始菜单快捷方式正常，但从「历史」里点续播卡死弹出「猫影 未响应」。本轮修复了历史续播的阻塞/挂起路径。
- **r26（19:43～19:48，备份 `20261229_194323-stall-fastupdate-r26`）：缩短卡死/重连等待 + 设置里自动更新（A1 开关默认关）**
  - 用户反馈「从历史里播放等很久才显示『正在重新连接当前线路』」和「黑屏重连时间能否也减少」：压缩了卡顿检测确认与重连触发的前置等待时间（用户嫌 22 秒长，已按推荐调短）。
  - 设置里新增自动更新功能（`AppUpdater.cs` + `Bridge.cs` 的 `saveAutoUpdateSettings`/`getAutoUpdateState`/`checkAppUpdate`/`downloadAppUpdate`/`applyAppUpdate`；`Models.cs` 中 `AutoCheckUpdate` **默认 false**，手动点检查更新随时可用；走 GitHub Release 网页重定向 + `MaoyingPatch.zip` 补丁包下载校验 SHA256 后重启替换，支持镜像 `gh-proxy.cc` 与直连双通道）。注：`BuildRevision` 最初写在 `AppUpdater.cs`，当时为 26。
- **r27（20:07～20:21 完成单独构建并同步正式版，随后被 r28 合并构建包含，备份 `20261229_200724-dm-sub-mt-r27`）：弹幕区域/叠字修复 + 字幕开关/双语/副字幕常驻 + 英文在线免 Key 机翻**
  - 用户拍板：弹幕「甲」方案（顶栏永久禁飞，即使工具栏自动隐藏也不回到黑边）、弹幕「显示区域」压的是**纵向区域高度不是弹幕条数**（明确不要弹幕数量滑块）、机翻「在线免 key」（放弃本地离线模型方案——离线 `opus-mt-en-zh` 量化权重约 110～150MB、含运行库约 150～250MB，用户未选）。
  - **弹幕（`ui\player.html`）**：
    1. 顶栏 `#topbar` CSS 高度 92px，`dmTopY = 92` 固定从顶栏下沿起排，永久不随顶栏隐藏变化（旧代码 `vidTop>=70 ? 16 : vidTop+96` 及强制 `max(laneH*3, ...)` 至少 3 行托底已废弃）。
    2. 显示区域 `area` 下限放开为 **5%**（C# 与 JS 两侧同步改为 ≥5），按窗口总高 `DM.H` 计算：`bandH = Math.max(laneH, DM.H * area / 100)`，`laneCount = Math.max(1, Math.min(14, Math.floor(bandH / laneH)))`（1080p、laneH≈34 下：5%≈1行、10%≈3行、20%≈6行、上限 14 行）。
    3. 叠字修复：旧 mode 4（底部固定弹幕）分配存 0/1 但绘制用 `botFixedBaseY - af*laneH`，防碰撞行和实际画行不一致。现统一给 mode 4/5 分配**带内精确轨道号**（mode 5 顶部 `0..min(2,laneCount)-1` 行；mode 4 底部 `laneCount-1-k` 行），绘制统一 `dmTopY + af * laneH`，共享 `fixedLaneFree[lane]` 占用时间窗做防碰撞。抽函数离线 20 组随机压测（`laneCount=1/2/3/6/10` × 4 种子，每组 800 条混合弹幕）0 重叠。
  - **字幕开关与双语（`MpvPlayerForm.cs` + `ui\player.html`）**：
    1. `setSub` 传 `id="no"` 时 `sid` 与 `secondary-sid` 同时设 `"no"` 并置 `_userClosedSub=true`；`sub-add` 循环后若 `_userClosedSub` 再次强制 `sid="no"`、`secondary-sid="no"`，防止卡顿重连/切线挂字幕把用户手动关闭的字幕重新选上。
    2. 新增 `setSubMode`：`off`（全关+记忆）、`main`（仅主轨，可带 `mainId`）、`bi`（中英双语：参数给 `mainId`、`secId`，缺全时后端 `FindLangPair` 自动找英文+中文轨配对；主轨 `sub-pos="80"`、副轨 `secondary-sub-pos="89"`，上下错开；单轨时恢复原默认 `_defaultSubPos`/`_defaultSecSubPos`）。`setSecSub` 单独设副轨 `secondary-sid`。
    3. 每次字幕切换打 `LogSubStateNow` 写真实 `sid`/`secondary-sid` 到日志（`logs\app_YYYYMMDD.log` 搜 `SubState`），用于区分「软件没关掉字幕」与「片源烧进画面的硬字幕」。
    4. 修复副字幕看不见根因：`buildSubPopup` 原先写死 `if (S.subs && S.subs.length >= 2)` 才渲染副字幕区。现**始终渲染副字幕区**（0/1 条轨时也显示列表/提示文字），字幕弹窗顶部固定三个快捷胶囊：`关闭`｜`仅主字幕`｜`中英双语`（纯文字高亮选中态，无「单选/多选」开发字样）。
  - **英文机翻中文（新增 `SubtitleTranslator.cs` + `MpvPlayerForm.StartMtTranslateAsync`）**：
    1. 字幕弹窗底部「英文机翻成中文字幕」手动按钮触发（**默认不自动机翻**）。前端 `subLangKind`/`pickEngSub` 识别英文轨（`lang` 为 `en` 开头或 label 含英文/`[en]`/`英文` 等，排除「机翻中文」）；无英文轨时按钮置灰给文字提示（如只有中文字的国漫，不报错）。
    2. 取字幕文本顺序：mpv `track-list` 该轨 `external-filename`（下载 URL 或读本地路径）→ 外挂轨序号对齐 `pi.Subtitles` 的 `Url` → HLS 主 m3u8 的 `#EXT-X-MEDIA:TYPE=SUBTITLES` 拉 VTT 分片合并。**纯内嵌在视频流里、拿不到独立字幕文件的轨目前不支持**，会明确推送 error 提示「内嵌流字幕…暂时只支持外挂字幕轨的机翻」，不卡死。
    3. 必应免 Key 接口细节：GET `https://cn.bing.com/translator` 提 `params_AbusePreventionHelper = [<13位ms时间戳key>, "<32位token>", 3600000]`（正则组 1=key、组 2=token，注意新版页面里 `params_RichTranslateHelper` 已经没有 token 了）、`IG:"..."`、`data-iid="..."`；POST `https://cn.bing.com/ttranslatev3?isVertical=1&IG=...&IID=...` 表单 `fromLang=en&to=zh-Hans&text&key&token`；401/403 清缓存 token 重取重试。
    4. 行对齐保护：无 ASCII 字母行（纯符号/空白）直接保留原文；每批 ≤18 行且拼接后 ≤900 字符、2 个并发 worker + 批间 120ms 间隔；单批最多 5 次尝试（退避 `1200*attempt` ms），返回行数与提交行数不一致时二分递归拆批重翻，单句 5 次仍失败保留原文兜底（防必应 LLM 偶尔把两行合并成一句导致整集错位）。实测 40 句 3 个请求并发直连 4.56 秒完成、行号 40/40 全对齐、SRT/VTT/ASS 解析与 VTT 回读断言全过（估算一集 1000 句约 1～2 分钟）。
    5. 成功后 C# 执行 `sub-add <vttPath> "auto" "[机翻中文]"`，找到新轨 `newZhId` 后设 `sid=<原英文轨>`、`secondary-sid=<newZhId>`（自动开上英下中双语），推送 `{type:'mtProgress', status:'done'}` 与 HUD。进度中推 `status:'running', done, total`，前端 `#mtBar` 顶部胶囊（`top:100px`）实时显示「英文字幕机翻中 x/y（切集会取消）」，不重复弹 HUD；切集（`LoadEpisodeAsync` 与前端 `S.epKey` 变化）或关窗（`OnFormClosing`）调 `CancelMtJob()` 取消并推 `status:'cancelled'`。
  - 离线验证范围：JS 内联脚本 `new vm.Script` 语法检查通过（`player.html`、`index.html`），`rebuildDmAssignment` 20 组随机压测 0 重叠，C# SRT/VTT/ASS/VTT 回读/必应 40 句实测全过；未跑真机播放测试（按用户规矩由用户自测）。

- **r28（20:30～20:41，备份 `pre_preview_rmb_r28_20261229_203055`，发布目录 `publish_r28`）：进度条预览图全黑/不出图修复 + 右键长按 2× 倍速/单击快进 5 秒**
  - 与 r27 关系：r28 会话在 `C:\dev\PlayerShell` 共享源码上开发（其改前备份 `pre_preview_rmb_r28_20261229_203055` 若需核对可自行查看，但最终 `publish_r28` 已验证同时包含 r27 与 r28 全部代码特征），20:39 构建 `publish_r28`（978,432 字节 `猫影.dll`）并同步正式版，20:40 重打桌面纯净安装包 `D:\桌面\猫影安装包.exe`（201.04MB，SHA256 `C1E03992...B41C`）。
  - 进度条预览（`ThumbnailFetcher.cs`、`MpvPlayerForm.HandleHoverThumb`、`ui\player.html`）：去掉旧预览窗口 `WS_EX_LAYERED` + 透明度 1/255（全黑截图根因），改普通非分层屏幕外窗口 `(-3200,0)` 640×360；预览 mpv `cache=yes`（`cache-secs=15`）、UA 与主播放器一致、`http-proxy=""`、去掉 `vid=1` 硬绑定；`seek` absolute+exact 后用 `frame-step` 强制渲染一帧并保持暂停，`screenshot-to-file` 后拒绝纯黑图，用 System.Drawing 缩成宽 336px 的 JPEG（质量 78，约 6KB）回传并缓存，后端分桶 `Math.Floor(sec/2+0.5)` 对齐前端 `Math.round(sec/2)`；前后端超时均放宽到 11s，`#seekTrack::before` 上下各扩 9px 感应区。r28 会话报告：本地 MP4 / Range HTTP MP4 / m3u8 三类源实测出图正常（首图约 0.65s 含开流、复用流停住约 0.14s、缓存命中 0ms），自检 76/76 通过。
  - 右键快捷操作（`ui\player.html`）：视频画面 `#stageHit` 上**长按右键 ≥250ms** 临时 2× 倍速（HUD「2× 倍速中（松开恢复）」，切倍速前先 `S.pos=currentPlaybackSec()` 防时间插值跳变），松开恢复原倍速；**单击右键 <250ms** 快进 5 秒（`seekRel d=5` + HUD「快进 5 秒」）不闪倍速；`pointerup` 用 `setPointerCapture` 保证窗外松手也恢复；`pointercancel`、`window.blur` 自动恢复原倍速且松手不补跳；全窗口 `contextmenu` 拦截；窗口边缘拉伸限定左键。播放器内快捷键说明与主界面「设置 → 播放设置」鼠标规则文案已同步更新。r28 会话报告无头 Edge CDP 鼠标交互 12/12 通过。

### 已知待处理小尾巴（尚未改代码，改前需向用户确认或在下轮顺手修）
1. ~~**`AppUpdater.BuildRevision` 与 `APP_BUILD_REVISION` 不一致**~~ **已在 r29 修复**：两处统一为 29。
2. **`PROJECT_NOTES.md` 缺 r22～r27 详细节**：该文件末尾从 r21 直接跳到 r28（r29 已补在末尾）。本文第六节已补齐 r22～r28 完整脉络，后续有空可把这些整理追加进 `PROJECT_NOTES.md`。
3. **r27 两项功能尚未经用户真机验收**：字幕机翻目前只覆盖外挂字幕轨（内嵌流字幕轨暂不支持，已向用户说明）；若用户反馈内嵌英文字幕轨也想翻，需另评估内嵌文本提取（本机当前未装 `ffmpeg.exe`）。弹幕 5% 区域在极小高度下轨道少，部分新弹幕会被丢弃而非叠字（符合防叠字预期，用户如反馈「弹幕变少了」先往这里解释）。
4. **讨论过但用户尚未拍板开工的需求**：24 小时搜索结果真缓存秒回 + 联网更新按钮 + 按站拆缓存。用户没明确说做之前不要动这块。另外用户之前问过「在线机翻/画质改动后有没有隐患」，这类解释性问题如实说边界即可，不要擅自重构。
5. ~~r29 改动后桌面纯净安装包未重打~~ **已重打并发布**；~~r32 仅同步正式版、安装包与 GitHub 停 r31~~ **2026-12-30 11:06～11:09 已补齐**：桌面 `猫影安装包.exe`、`C:\dev\MaoyingSetup.exe` 与 GitHub Release **r32**（`MaoyingSetup.exe` + `MaoyingPatch.zip`，`/releases/latest` = r32）均含 r32 历史续播卡死修复（及 r30/r31 全部改动）。r33、r34、r35、**r36** 均已按各自版本号同步正式版、桌面安装包、`MaoyingPatch.zip` 与 GitHub Release（**当前 `/releases/latest` = `r36`**，镜像哈希一致，当前无待重打/待推项）。**当前待用户本人反馈的事项**：r35 预览提速（关键帧快跳 + 丢弃过时任务 + 60s 缓存与 ±8s 近邻秒回 + m3u8 低清档预览）与 r36 起播并行（B1）、预览预热（B3-1）均只做了纯离线验证，未做真机测试，实际快不快和「关键帧画面与指针差几秒」的观感是否接受，等用户真机验收反馈；若用户反馈某条源仍慢/无图，先只读 `logs\app_日期.log` 搜 `Thumb` 看 `stage` 卡点。

### r29（2026-12-29 21:25～21:45）：整体精简重构 + 版本号修正
- 只做代码整理，不新增功能、不改界面/交互：删 C# 零引用成员 5 个（DedupUnified/Noop/IsLoginNetdiskSite/Md5OfBytes/_lastAutoReloadUtc）、删前端 7 个无引用函数（speedSpanHTML/rebuildSearchKeySet/setEmbyLib/toggleSrcDrop/setSearchSort/saveSkipNums/getLineEps；4 个 IIFE 自执行函数保留）；AppServices 抽 TryResolveProbeLine 替换 6 处重复校验、抽 TtlMemCache 统一两套 TTL 缓存；QualityProbe 抽 TryGetProbedVal；Bridge.DispatchAsync 的 globalSearch/buildDetail 两个大 case 提成独立方法。
- BuildDetailAsync（535 行）因大量闭包捕获未拆；日志批处理/磁盘缓存延迟落盘已是优化态未动。
- 验证：build 0 错 0 警、selftest 76/76（隔离数据目录，与 r28 基线同测试集）、两 HTML node vm.Script 语法 0 错、接口面导出对比无差异（Bridge case / JS host action / DOM id 全同，JS 函数只少 7 个死函数）。
- 交付：publish_r29 同步 `D:\猫影\Windows正式版` 并 LZX 压缩（约 126MB）；备份 `C:\dev\backups\pre_opt_r29_20261229_212258`。
- 发布（21:50～21:53）：重打纯净安装包（r29 payload 248 条目，CLI E2E 通过）→ 覆盖 `D://桌面//猫影安装包.exe`；GitHub `l-milo/Maoying` Release **r29** 上传 `MaoyingSetup.exe`（206,681,730 B）+ `MaoyingPatch.zip`（762,264 B）；r28 payload 备份在 `C://dev//maoying_pure_payload_r28.zip`。
- 发布（21:50～21:53）：重打纯净安装包（r29 payload 248 条目，CLI E2E 通过）→ 覆盖 `D://桌面//猫影安装包.exe`；GitHub `l-milo/Maoying` Release **r29** 上传 `MaoyingSetup.exe`（206,681,730 B）+ `MaoyingPatch.zip`（762,264 B）；r28 payload 备份在 `C://dev//maoying_pure_payload_r28.zip`。

### r30（2026-12-29 22:24～22:40）：进度条预览对「一次性解析地址」线路不出图修复
- 根因：NS蓝光-1 等线路的播放地址是一次性解析入口（`panji`… 实为 `pan11.php/p/<token>.m3u8`），主播放器用过后服务器再请求同地址返回 `{"code":202,"msg":"解析失败了"}`；预览 mpv 复用 `_cur.Url` 拿到 JSON → 无图，且 LoadStreamFresh 干等 10 秒。
- 改法：`ThumbnailFetcher.LoadStreamFresh` 加 200ms 后 `idle-active`/`eof-reached` 快速失败；`MpvPlayerForm.HandleHoverThumb` 拆出 `RequestThumbAsync`/`PostThumbResult`，主地址失败时用 `_resolve` 重新解析当前集拿新地址重试（主播放不受影响），成功按 `lineUid|lineFlag|epIndex` 缓存 `_thumbFreshUrl`，该 lineUid 记入 `_thumbNeedFreshLines`；`_thumbReqSeq` 丢弃过期悬停，`_thumbResolveBusy` 限制并发解析；失败仍静默无图。
- 验证：build 0 错 0 警；selftest 76/76（publish_r30 与正式版各一次，隔离数据目录）；HTML vm.Script 0 错；libmpv 小实验确认失败时 idle-active 为真、加载中为假。真机预览需用户自测。
- 交付：版本号 29→30；publish_r30 同步 `D:\猫影\Windows正式版` 并 LZX（约 126MB）；三件套哈希 猫影.dll `73365E949C23A523` / index.html `D6174985895E4E6E` / player.html `3FC1ED09ACC151F9`；未重打安装包、未推 GitHub。备份 `C:\dev\backups\pre_thumb_fresh_r30_20261229_222639`。

### r31（2026-12-29 23:22～2026-12-30 10:15）：双语字幕上下排列切换 + 右方向键长按 2× 倍速
- 需求澄清：用户最终确认「现在英文和中文都在下面；做一个按钮，开启后英文仍在下面、中文挪到上面；快进键就是右方向键，左方向键不用做」。
- 字幕布局（`MpvPlayerForm.cs`）：新增 `_subZhTop`、`_bilingualLayoutOn`、`_subLayoutKey`、`_lastMainSubLines`、`_lastSecSubLines`，`IsTrackChineseId` / `CountSubLines` / `ApplySubLayoutInternal` / `UpdateBilingualSubPositions`；`TimerTick` 双语时调用、换集重置、机翻 HUD 文案随 `_subZhTop` 变化、`OnUiMessage` 新增 `case "setSubOrder"`。实测 640×360 libmpv 像素截图校准：`SubLineAdvancePct=6.1`、`SubGlyphHeightPct=2.6`、`SubGlyphBottomOffsetPct=5.0`、`SubBottomAnchorPct=89.0`、`SubTrackGapPct=3.0`、`SubTopMarginPx=96.0`。默认（enTop）`secPos=89`，`mainPos=89-(sl-1)*6.1-2.6-3.0` 并设最小上边界；zhTop 时中文轨 `pos=topBasePct+2+5.0+(lines-1)*6.1+2.6`，英文轨 89。
- 字幕弹窗（`ui/player.html`）：新增 `SUB_ORDER_KEY='ps_sub_order'`、getSubOrder/sendSubOrder、`[data-suborder]` 两个胶囊「上英下中」「下英上中」，点击写 localStorage 并发 `setSubOrder`，`ready` 时下发已保存偏好。
- 右方向键（`ui/player.html`）：短按松开 <250ms 快进 10 秒；按住 ≥250ms 临时 `applyLocalSpeed(2)` + HUD「2× 倍速中（松开恢复）」，`keyup`/`blur` 恢复原速；左方向键保持每按快退 10 秒。
- 验证：build 0 错 0 警；--selftest 76/76（publish_r31、正式版、安装包 E2E 各一次，隔离数据目录）；两 HTML vm.Script 0 错；正式版与 publish_r31 哈希一致并 LZX 约 126MB。备份 `C:\dev\backups\pre_subtop_r31_20261229_232231`。
- 交付与发布：BuildRevision/APP_BUILD_REVISION 30→31；猫影.dll `EC6297453C8E0BC4` / 猫影.exe `00B7E38300509D0E` / index.html `56CF460376069C34` / player.html `2F019DEE0CAD4EBB`。重打纯净 payload（248 条目，旧包备份 `C:\dev\maoying_pure_payload_r29.zip`）→ 重 publish 安装器 206,684,290 B（SHA256 `0B5E8E4CDB44042389330C3AB5D1EFA9EB412F8C44E4D070CF69FD661DC8075E`）覆盖 `D:\桌面\猫影安装包.exe`，CLI E2E 通过（248 文件、LZX 124.8MB、无 pdb、装后 selftest 76/76）；手工按 build-patch 同格式生成 `MaoyingPatch.zip`（767,337 B，version=31/tag=r31/四件套 SHA256）；GitHub `l-milo/Maoying` Release **r31** 上传 `MaoyingSetup.exe` + `MaoyingPatch.zip`，`/releases/latest` 指向 r31。

### r32（2026-12-30 10:39～10:50）：修复挂起网络字幕导致整个应用无响应
- 日志证据：`app_20261230.log` 10:35:38.979 `ResolveEpisode cand=予初（公益服） flag=emby_ms_2 ... 4K原画 · 19.38GB (MKV)` 后 35 秒无 `mpv loadfile rc=`、无报错、无历史写入；`mpv_main.log` 无 `Playing:`；10:36:13 用户强关重启。此前 10:30:12/13 SSL 失败、10:30:16 三条 `Emby bg auth: Emby 登录失效`。`history.json` 仅 5 条 3KB，排除历史数据问题。
- 根因（libmpv 黑洞 TCP 服务器受控实验确认）：`MpvApi.Cmd("loadfile", ...)` 仅 2ms 异步入队；`MpvApi.Cmd("sub-add", 挂起URL, ...)` 同步阻塞 **60004ms** 后返回 -12（`network-timeout=5` 对 sub-add 无效）。Emby 登录失效/网络挂起时外挂字幕 VTT 拉取卡住，同步 `sub-add` 阻塞 WinForms UI 线程 → 整个软件点不动。与 r31 改动无关。
- 修法：`MpvApi.cs` 抽 `BuildArgsBlock`/`FreeArgsBlock`，新增 `CmdAsync`（`mpv_command_async`）与 `DrainEvents`（`mpv_wait_event(ctx,0)` 非阻塞 drain，上限 64）；`MpvPlayerForm.LoadEpisodeAsync` 的 loadfile 与 `pi.Subtitles` 的 sub-add 改 `CmdAsync`；`TimerTick` 每 120ms 调 `MpvApi.DrainEvents(_mpv)` 消费命令回复防事件队列累积。机翻本地 VTT 的同步 sub-add 保留（需立刻读 track-list 取新轨 id）。
- 验证：交付版 MpvApi 实测 `CmdAsync sub-add` 2ms / `CmdAsync loadfile` 0ms / DrainEvents 消费 4 事件 / 随后 Set volume 0ms；build 0 错 0 警；selftest 76/76（publish_r32 与正式版隔离数据目录各一次）；两 HTML vm.Script 0 错；正式版与 publish_r32 四件套哈希一致，LZX 约 126MB。同步前优雅关闭正在运行的猫影.exe（PID 8280，CloseMainWindow 退出）。
- 交付：BuildRevision/APP_BUILD_REVISION 31→32；猫影.dll `CA8B507C611D7DE5` / 猫影.exe `00B7E38300509D0E` / index.html `94FE2C35223EDD7D` / player.html `2F019DEE0CAD4EBB`；publish_r32 同步 `D:\猫影\Windows正式版`（246 文件）。备份 `C:\dev\backups\pre_subadd_async_r32_20261230_104601`。
- 发布补齐（2026-12-30 11:03～11:09，用户明确要求修复交付）：复用 r31 旧 payload ZipInfo 逐条替换为 r32 四件套生成纯净 payload（248 条目，SHA256 `01A567424F983184CBA02EAC24147E43290ADA2F3574A271D115185736065488`，备份 `C:\dev\maoying_pure_payload_r31.zip` / `maoying_pure_payload_r32.zip`，旧安装包备份 `C:\dev\backups\MaoyingSetup_r31.exe`）→ 重 publish 安装器 206,684,802 B（SHA256 `D56B364BED486F88AC67D89D28FF3F61C4FB4A76E6ADC1491771C49B06168BB7`）覆盖 `C:\dev\MaoyingSetup.exe` 与 `D:\桌面\猫影安装包.exe`；CLI E2E 通过（248 文件、LZX 124.8MB、无 pdb、四件套哈希一致、装后 selftest 76/76、纯净隔离首启 1 隐藏沐猫源 0 Emby）；手工生成 `MaoyingPatch.zip`（772,740 B，version=32/tag=r32）；GitHub `l-milo/Maoying` Release **r32**（标题「猫影 r32 · 修复历史续播卡死未响应」）上传 `MaoyingSetup.exe` + `MaoyingPatch.zip`，`/releases/latest` 指向 r32，资产大小/digest 与本地一致，直链与 gh-proxy 镜像 HEAD 200。

### r33（2026-12-30）：精简字幕 + 进度条预览修复 + Emby 登录误判根治 + 源管理测试按钮
- 字幕：`SubLangRules.cs` 过滤只留简中与英文并排序；`MpvPlayerForm.cs` 推送 `subDtos`（label「简体中文」/「English」+ 序号）与 `subZhTop`；`player.html` `buildSubPopup` 只出双语两胶囊、「上面中文，下面英文」(zhTop：中顶96px/英底89%) 与「中英都在下面」(enTop：英上行/中文下行为底) 排布按钮与单轨列表；单轨点击发 `setSub` 带 `secId:'no'` 关副轨；`AppSettings.SubZhTop` 持久化。
- 进度条预览（`ThumbnailFetcher.cs`）：1) 换片 `END_FILE` 只认 `reason==4`(ERROR)，并按二级指针 `Marshal.ReadIntPtr(ep,16)` 读 `data` 防误判掐断新流；2) `hwdec=no` 软解 + `cache-secs=20` 解决 d3d11-egl 硬解离屏截图 -12 / 一直 seeking；3) `GetProxyForUrl` 远程地址跟随系统代理（读注册表 ProxyEnable/ProxyServer），localhost/127.0.0.1/回环绕过代理直连。开流超时 30s、前端 40s、后端 38s；队列顶替任务 TCS 立即完成；前端 `thumbSeq` 忽略迟到旧位置回图。实测真实 Emby MKV 首图 2390ms、跳 1073ms、回跳 569ms，生产预览测试 17/17 PASS。
- Emby 登录（`EmbyHost.cs`）：`TokenState` 三态区分 Valid/Unauthorized(401)/TemporaryError(超时、503、拒连)。TemporaryError 不清 token 不重登；仅 401 用本地 PwEnc 密码自动静默重登换 token。代码已无「登录失效」文案，用户无需每次手动登录。3 台现有 token 实测 HTTP 200。
- 源测试按钮：`AppServices.TestSourceAsync` + Bridge `testSource` + `index.html` `testSourceNow`（每源 `#srcTestBtn_` + `.src-test-res`，hiddenBuiltin 源不显示）。隔离 GUI CDP 实测点 OkEmby「✓ 服务器正常，登录有效（OkEmby · 2.0秒）」、沐猫源「✓ 猫源正常：79 个站点已加载…1.2 秒」，真实 settings.json 哈希未变。
- 验证与交付：build 0 错 0 警；自检 80/80（正式版、publish_r33、安装包 E2E 各一次）；player.html Node DOM 测试 10/10。四件套哈希见第三节顶部；`publish_r33` 同步正式版（LZX 125.4MB、无 pdb/pure_dist.flag、源 4 个未动）；纯净 payload 248 条目（SHA256 4165217143DF527DEFA260E494498AE31F6756CA5AD5887C67BE507FF3898644），安装器 210,816,130 B（SHA256 `3849805C7FF7635D70ED48A1060202968D04B08511E09F8132F21701298AB026`）覆盖桌面安装包，CLI E2E 通过（装后 LZX 124.8MB、selftest 80/80、1 隐藏沐猫源 `src_pure_builtin_mumao` + 0 Emby）；`MaoyingPatch.zip`（783,367 B，version=33/tag=r33）与 `MaoyingSetup.exe` 已发 GitHub Release **r33**（`/releases/latest`=r33，gh-proxy.cc 镜像下载补丁哈希一致）。改前备份 `C:\dev\backups\pre_r33_sub_thumb_emby_test_20261230_112947`；r32 备份 `C:\dev\backups\MaoyingSetup_r32.exe` 与 `formal_r32_pre_r33`。

### r34（2026-12-30）：进度条预览回传根治 + 字幕大小位置可调（顶中底英/底部英上中下）+ 切轨顺序修复
- 背景与授权：r33 交付后用户实测反馈：① 进度条一直显示「预览中」不出图；② 字幕（44 号字、底部 89%）偏大压画面挡视线，希望可调大小和位置；并要求整理记忆、查「工作模式偏好为什么没生效」。先出预审方案说明后用户明确说「行，开工」。「偏好没生效」根因：`<user-rules>` 每次都正常下发，是之前把「给我修复，不是给建议」误当成跳过预审直接改码的授权并写进记忆顶掉了「未说开工不改码」；已在长期记忆里明确「给我修复」只表示最终必须修好交付、不等于直接开工，且清理了过期版本状态记忆（长期记忆只保留工作模式铁律与猫影工程铁律两条）。
- 字幕口径（用户原话锁定，绝不可改反）：「上面中文，下面英文」（zhTop）＝中文在画面顶部、英文在画面底部（一上一下分开）；「中英都在下面」（enTop）＝英文上行、中文下行，两条都在底部挨着。字幕轨仍只留简中/English。
- 改动清单：
  1. 预览回传：PostToUi / PostRawJsonToUi 移到 UI 线程（BeginInvoke 回调内）后再访问 _uiWeb.CoreWebView2（原后台线程先判空访问 CoreWebView2 抛跨线程异常被吞，截图已生成却到不了网页）。普通线失败不乱 _resolve（仅疑似一次性解析地址早期 EOF 且 15s 冷却内最多一次），真失败推 thumbFail 给前端及时结束「预览中」，不再干等 40s；预览缓存减小减少抢主片带宽；拖动中 mouseleave 不收预览。
  2. 字幕模型与布局：Models.cs 加 SubFontSize=30、SubTopOffsetPct=4、SubBotAnchorPct=97（SubZhTop 沿用 r33）。SubLangRules.ComputeSubLayout 按 k=fontSize/44 算 sub-pos / secondary-sub-pos；前端固定 mainId=英文、secId=中文（英文是主轨 sid，中文是副轨 secondary-sid）。新增 case "setSubStyle"（input 预览不 save、change 松手 save:true 走防抖落盘、恢复默认回 30/4/97），case "setSub" 与 setSubMode 改为先清 secondary-sid 再设 sid，修掉「双语点当前副轨切单轨结果留下旧轨」的 mpv 主副轨同号拒绝 bug。
  3. player.html 弹窗：「上面中文，下面英文」/「中英都在下面」两个排布按钮 + 字幕大小滑条（18～48）+ zhTop 下「上面中文位置」(1～35) 与「下面英文位置」(55～99) 或 enTop/单轨下「字幕（整体）高低位置」(55～99) + 「恢复默认」；切换不自动关弹窗；#popSub .pop-list 高度上限调为 min(64vh, calc(100vh - 136px))，标题「大小和位置（实时预览）」不折行。
- 验收结果（全绿）：自检 84/84（publish_r34、正式版、安装包装后三处隔离各 84/84）；预览真实猫源「夸克免登 4K」线（3840×1440）悬停 3 点回图 27:05（2.6s 冷启动）/ 1:07:53（0.86s）/ 1:41:54（1.08s），crossThread=0、dragPass=true（r34_cat_preview_result.json，实拍 r34_cat_hover_1/2/3.png）；字幕离屏 WGC 像素+真实滑条拖动 16/16 PASS（r34_sub_suite_result.json，r34_wgc_zhTop_default.png 中文 cy≈6.73%/英文 cy≈90.45%，r34_wgc_enTop_default.png 英 cy≈86.79%/中 cy≈90.58%，中段无字，滑条拖动与恢复默认、切单轨、关字幕像素全符合，settings.json 防抖落盘实测写入）。两 HTML JS 语法检查 0 错。
- 交付数据（均已核验）：
  - publish_r34 → D:\猫影\Windows正式版（LZX 实占 125.4MB、无 pdb/pure_dist.flag、保留 _prev_backup、源 4 个未动、快捷方式目标未变）。四件套完整 SHA256：猫影.dll 06B9CBACD4DE4B6F470280EDD24D7DCB1875B80F094E6470F1B5849B4463021E、猫影.exe 00B7E38300509D0E3A1306EFC9A75E451BBF0408EC81C5B36CBC3717FCDBF531、ui/index.html 6541E8E1050E317DC189B7B3391B85975F47647E78F075C0F9BC51594DF4298C、ui/player.html 9F07309BBDFE4BB6CBAE0A74B83AF3A1051A01972C13B5726C087C8C3EB01281。
  - 纯净 payload 248 条目（SHA256 1FEDEEB4FD9CBA52B53B2C4A49F2F89295905CFB7BDAA25ED20A004E20EA94D3，备份 maoying_pure_payload_r34.zip）；安装包 210819714 B（SHA256 C1232D5897A9ED08595E14A5F75099F885BDDEE3848DC065A12C44DDCF9BE9D2）已覆盖 C:\dev\MaoyingSetup.exe 与 D:\桌面\猫影安装包.exe，CLI E2E 与纯净首启（1 隐藏 src_pure_builtin_mumao + 0 Emby）全过。
  - MaoyingPatch.zip 786772 B（SHA256 AD61295C1776A59EE0B08E45E0792ACB650FB7037A57C8FBAECE46B14C41BF72，version=34/tag=r34）与 MaoyingSetup.exe 已发 GitHub l-milo/Maoying Release r34（/releases/latest=r34，digest 与本地一致，gh-proxy.cc 镜像下载哈希一致）。朋友 r33 直接软件内「检查更新」即可升 r34。
  - 备份：源码 pre_r34_preview_subsliders_20261230_121626 与 pre_r34_setsub_order_fix；正式版 formal_r33_pre_r34 与 formal_r33_before_r34_sync；安装包 MaoyingSetup_r33.exe；补丁 MaoyingPatch_r33.zip（均在 C:\dev\backups 下）。当前无待重打/待推项。
### r35（2026-12-30）：进度条预览提速（关键帧快跳 + 丢弃过时任务 + 缓存加大近邻秒回 + 预览拉低清档）+ 确立「不做真机验证」铁律
- 授权与铁律：用户实测 r34 反馈预览「要么没图要么太慢」，明确要求「以后不要真机验证了，以后我自己验」。助手先只读出预审方案，用户拍板「按你推荐的，开工」（A+B+C）。**从本轮起永久执行：不启动测试猫影 GUI、不做播放器真机截图/像素/速度自测、不碰用户鼠标键盘；测试交给用户自己真机验收。允许做：改前备份、编译 0 错、纯逻辑 --selftest（PLAYER_SHELL_TEST_DATA_DIR 隔离 + CreateNoWindow=true，不建窗口不碰用户配置）、HTML 内联 JS vm.Script 语法检查；安装器命令行测只做文件级 E2E（Start-Process -Wait -PassThru -WindowStyle Hidden，落盘后查文件/哈希/LZX/无头 selftest，绝不启动装好的播放器界面）。**
- 字幕口径不变（未改字幕代码）：「上面中文，下面英文」＝中文顶部英文底部一上一下分开；「中英都在下面」＝英上中下两条在底部挨着；字幕只留简中/English；默认字号 30 可调大小位置。
- 预览改动文件：`ThumbnailFetcher.cs`（hr-seek=no、absolute+keyframes、SeekConverge 6s 不再卡 |tp-target|<1.2、去掉 Sleep(300) 改 60～160ms 自适应 settle、JobSeq 丢弃过时任务 + 正在加载/跳转中的过时任务被打断让位、cache-secs=60/demuxer-max-bytes=64MiB、_nearCache 300 张上限与 ±8s 近邻秒回）；`MpvPlayerForm.cs`（m3u8 预览拉低清档 480p 优先、Lazy 并发去重 4s 拉列表、低清 9s 超时失败记忆并回退原地址、非低清 14s 超时替代原 38s、seq 校验防过时任务乱触发 _resolve、沿用 15s _resolve 冷却）；`AppRules.cs`（ShouldServeNearThumb / PickPreviewVariantUrl + 4 条新自检 r35.thumb.*）；`ui/player.html`（防抖 50/110ms、前端超时 16s、超时与失败提示文案改为温和短句）。
- 已知取舍（重要）：预览跳最近关键帧（keyframes）而非逐帧精确定位，**预览画面可能比鼠标指的那一秒相差几秒**，这是为了大幅提速、减轻 4K 软解卡顿的正常取舍；需要更精准位置时用户自己多移一下鼠标即可。若个别慢线/特殊源仍不出图，看 `logs/app_日期.log` 的 `Thumb` 行中 `stage=`（loading / seek_timeout / screenshot / load_timeout 等）。
- 离线验证（无真机 GUI）：编译 0 错 0 警告（`publish_r35` 246 个非 pdb 文件，含 hostfxr.dll，无 pure_dist.flag）；两 HTML JS `vm.Script` 语法检查通过；publish_r35、正式版、安装包装后三处无头隔离 selftest 均 **88/88**（含 4 条 r35.thumb.*）；用户真实 `settings.json` 自检前后 SHA256 未变。同步正式版时猫影进程数为 0。
- 交付核验：
  - 正式版 `D:\猫影\Windows正式版` 已同步 r35（LZX 实占 125.4MB、无 pure_dist.flag/.pdb、保留 `_prev_backup`、快捷方式未变），四件套 SHA256 见上文第三节（dll `ED75D26E8C120E9E...`、index.html `B3C7915901528DA1...`、player.html `D056D5B6BFC541E7...`）。
  - 桌面纯净安装包 `D:\桌面\猫影安装包.exe` 与 `C:\dev\MaoyingSetup.exe` 已更新为 r35（210822786 B，SHA256 `580364F7ACC4B3C6E949C06076B0D670D17F57999DA0012B184437A0DD647D95`），纯文件 CLI E2E 通过（248 文件、LZX 124.8MB、装后无头 selftest 88/88，未启动 GUI），临时目录已删。
  - GitHub `l-milo/Maoying` Release **r35**（latest）已发布：`MaoyingPatch.zip`（790089 B，SHA256 `73809A91AF7BBEF1CD9F7408187948BDD863851101E260AFE37CE33C961FDC83`，version=35/tag=r35）与 `MaoyingSetup.exe` 两资产 digest 与本地一致，`gh-proxy.cc` 镜像下载补丁 SHA256 一致。备份：源码 `pre_r35_thumb_speed_20261230_134308`、正式版 r34 `formal_r34_before_r35_sync`、安装包 `MaoyingSetup_r34.exe`、补丁 `MaoyingPatch_r34.zip`、纯净 payload `maoying_pure_payload_r35.zip`。当前无待重打 / 待推 GitHub 项。
### r36（2026-12-30）：测速缓存修复与起播/预览提速 + 误截断事故源码抢救
- 授权与范围：用户报四个慢点（播放微卡/测画质慢/起播慢/预览图慢）后拍板方案 A「a就是A，开工」＝A1~A4 全修 + B1 起播并行 + B3-1 预览预热 + C1/C2/C4 清理；B3-2（预览硬解 auto-copy 实验）与 B4（播放微卡诊断）本轮不做，若做需重新征得同意。
- 改动：`QualityProbe.cs`（A1 两处 `_probedByUrl` struct 写回 + r36 注释；A4 超 8000 条 `TrimProbedOldest(2000)` 按最旧 ticks 淘汰并同步清 `_probedUtcTicks`，替代整表 Clear）；`MpvPlayerForm.cs`（A2 机翻行数越界兜底取原文；B1 `StartFirstResolveAsync` 首集解析与 WebView2 初始化并行、`LoadEpisodeAsync` 增 `preResolve` 参数优先消费、失败走原自动换线兜底；B3-1 `ScheduleThumbWarmup` 延时 9 秒后台预热，未关窗/未就绪/未 hover 才预热）；`AppUpdater.cs`（A3 检查更新总 CTS 40s 内分步预算：tag 20s / HEAD 12s；BuildRevision 36）；`ThumbnailFetcher.cs`（C2 黑帧检测 LockBits 一次读出 16×16 采样，负 stride 罕见情形保留 GetPixel 兜底）；`AppServices.cs`（C1/C4 两处自检 finally 清理合并为共享 `CleanupProbeSelfTest`）；`ui/index.html` APP_BUILD_REVISION 36。
- 事故与抢救（重要教训）：中途一次脚本误截断从备份整体恢复文件时，**A3、C2 两处已完成改动被回滚丢失**，且 AppServices.cs 被整体写成 BOM+全文件 CRLF。收尾做全量字节级核对（23 个 .cs + 两 HTML vs 改前备份 `pre_r36_refactor_20261230_141827`）才发现：A3/C2 重写、AppServices.cs 按备份原始风格重建（无 BOM、LF 为主、原 74 行 CRLF 区原样保留在偏移 +13 行处 3403~3476），重建后字节级 diff 确认全部差异仅为计划内改动。**教训：文件级恢复后必须按改动清单逐项 grep 复核 + 全文件 BOM/CR 扫描，不能只看 diff 行数。**
- 离线验证（无真机 GUI）：干净重建 `publish_r36`（246 个非 pdb 文件，`ui/index.html` 与源码逐字节一致）；publish、正式版、安装包装后三处隔离 selftest 均 **88/88** exit=0；两 HTML JS `vm.Script` 语法检查 0 异常；真实 `settings.json` 未被自检触碰（mtime 13:52 早于全部自检时刻）。备份目录名以 ls 实际输出为准：`pre_r36_refactor_20261230_141827`。
- 交付核验（四件套全落地，2026-12-30 14:2x～15:0x）：
  - 正式版 `D:\猫影\Windows正式版` 已同步 r36（LZX 实占约 125MB（130,873,083 字节）、231 个根文件、0 pdb、无 `pure_dist.flag`、保留 `_prev_backup`、快捷方式未变），四件套 SHA256 见上文第三节；同步时猫影进程数为 0；同步中误带入的 `猫影.pdb` 已即时删除并复查为 0。
  - 桌面纯净安装包 `D:\桌面\猫影安装包.exe` 与 `C:\dev\MaoyingSetup.exe` 已更新为 r36（206,702,722 B，SHA256 `FA498F8A6DC4634B99F2C0A9315B2F33ED87B7B41AA2766FF8025A74E28B66D7`），纯文件 CLI E2E 通过（ok=true、自动建「猫影」子目录、248 文件、LZX 124.8MB、0 pdb、flag/hostfxr 在、四件套与 `publish_r36` 一致、装后无头 selftest 88/88、测试快捷方式指向正确、用户桌面快捷方式未动），临时目录已删。
  - `MaoyingPatch.zip` 785,724 B（SHA256 `A42B36E5C123152354CB5218505EAA80BED7C0AEE440546A7DC976D0932CC20B`，version=36/tag=r36，5 条目：patch.json + 四件套）。
  - GitHub `l-milo/Maoying` Release **r36**（latest，标题「猫影 r36 - 测速缓存修复与起播预览提速」）两资产 size/digest 与本地一致（Setup `fa498f8a...`、Patch `a42b36e5...`），`gh-proxy.cc` 镜像下载补丁 SHA256 一致。r35 及更早版本软件内「检查更新」可直接拉到 r36 补丁。
  - 备份：源码 `pre_r36_refactor_20261230_141827`、正式版 r35 四件套 `formal_r35_before_r36_sync`、安装包 `MaoyingSetup_r35.exe`、补丁 `MaoyingPatch_r35.zip`、纯净 payload `maoying_pure_payload_r36.zip`（SHA256 `4F87462760CCE82370753E211BEF79F6B5E7B35039B514CDEFAC53CC84790EF0`）。当前无待重打 / 待推 GitHub 项。
- 遗留（用户未勾选，本轮不做）：B3-2 预览硬解 auto-copy 实验、B4 播放微卡诊断——症状未根除，等用户真机验收反馈；`PROJECT_NOTES.md` r22～r27 详细节仍缺（长期挂账）。

### r37（2026-12-30）：直链拉速大修 + 画质探测根因修复（已发 GitHub）
- 起因：朋友实测「同站同源别的壳快几倍、快进常卡」＋本机日志发现**像素探测自 r35 起 100% 失败（got=0x0，131 次零成功）**——自动测画质从未真正出过结果。
- 拉速套件（MpvPlayerForm）：`demuxer-readahead-secs` 1→120、`stream-buffer-size` 128KB→4MiB、`cache-secs` 30→120、`demuxer-max-bytes` 256→512MiB、`demuxer-max-back-bytes` 64→128MiB、`stream-lavf-o` reconnect 断流自愈。
- 画质探测（QualityProbe.MpvPixelProber）：`vo=null`→`vo=gpu`+隐藏宿主窗口（照抄角标已验证模式）、`hwdec=auto-safe`→`no` 纯软解、`ytdl=no`、msg-level 静音→warn+`probe_mpv.log` 探测日志、并发 6→3、句柄复用补洗 UA/Referer、Emby Static 直链首帧预算 12.5s→25s。
- 交付：BuildRevision/APP_BUILD_REVISION 37；正式版同步过（后被 r38 覆盖）；纯净 payload r37（248 条目，`73A16EB0...`）；安装器 206,703,234 B（`78D1815E...`）覆盖 C:\dev\MaoyingSetup.exe 与桌面；CLI E2E+深检全过；GitHub Release **r37** latest（digest 与镜像一致）。备份 MaoyingSetup_r36.exe / MaoyingPatch_r36.zip。
- 教训：**同步正式版前查进程那次查出了 1 却没拦住复制**——被占用文件因「文件正忙」全部复制失败未损坏，但 index.html 写入成功造成短暂混合态，已即时恢复 r36 并重做。规则补充：进程>0 时**连只读哈希核对都别做复制动作**，直接停下走「安装包/补丁/GitHub 先行」分支。

### r38（2026-12-30）：播放页 P0 功能批（本地版，未发 GitHub）
- 连播三件套：EOF 自动下一集（keep-open 停帧时触发，防重入）、片尾 90 秒内出「下一集提示卡」（10 秒倒计时可取消）、可选**预加载下一集**（设置开关默认关——临近片尾 5 分钟内提前解析下一集 URL，StepEpisode 时消费，解析结果与线路绑定防串）。
- 音轨切换：botbar 新增「音轨」按钮+弹层（后台线程读 track-list 缓存 _audioCache，绝不 UI 线程读），点击即 `set aid`；音频/字幕延迟微调（片头片尾面板内 ±50ms/±250ms 步进+归零，`audio-delay`/`sub-delay`）。
- 截图：botbar 左组新增相机按钮，`screenshot-to-file` 存「图片\猫影截图\猫影_时间戳.png」（含字幕），HUD 提示。
- 剩余时长常显：总时长右侧小字「-mm:ss」。
- 设置字段：AppSettings.AutoNext（默认 true）/PreloadNext（默认 false）；PushState 增加 autoNext/preloadNext/audios/audioDelay/subDelay。
- 视觉 v1（HIG 方向，同批）：SF 系字族栈、侧栏选中朱红 tint、搜索框扁平化、豆瓣标签选中反色、海报标题字距收紧。
- 验证：编译 0 错；publish_r38 246 非 pdb；隔离自检 88/88（publish+正式版各一）；双 HTML vm.Script 0 异常。**待用户真机验收 P0 全部体验。**

### r39（2026-12-31 晨）：预览条预生成+磁盘缓存+埋点（真机限制解除）
- 授权变更：用户原「不做真机验证」铁律由本人解除（「开工，你可以自己用真机验收」）。执行口径：允许真机验收，优先靠日志拿数字，不硬性接管用户鼠标键盘。
- 预览持久化（ThumbnailFetcher.cs）：新增字段块 _pvKey/_pvUrl/_pvDur/_pvPos/_pvPlaying/_pregenLoopStarted/_prePending/_pregenLastUtc；DiskDir/DiskPath＝`DataDir\cache\thumbs\v<HashCode(videoKey)x>\<2秒桶>.jpg`；TryGetCachedThumb 增加 videoKey+磁盘层（精确桶→±8s 最近桶，命中即注册回 _nearCache）；驱逐只删 _tmpDir 文件，持久 tile 永不删；GetThumbnailAsync videoKey 参数，tile 直接落持久目录；Job 增 VideoKey。埋点（MpvPlayerForm.cs）：RequestThumbAsync 计时日志「Thumb serve: ms=N sec=…」；TimerTick 喂 NotifyPlaybackContext（auto-next 块后）；首帧日志「Load timing: firstFrame=Nms」；resolve 计时「Load timing: resolve=Nms ep=N pre=bool」。
- 预生成：1s 一跳；播放中 5s/暂停 1.5s 出一张；10 秒粒度 tile，总量 cap=min(200,dur/10)，从播放位置环形外扩找缺失桶；_prePending 一次只排一个，用户 hover 任务绝对优先；WorkerLoop _pending 优先、_prePending FIFO 兜底；Dispose 清 _prePending。
- r39 内追加：探测改读容器声明分辨率（track-list demux-w/h，MKV/MP4 头解析完即有，无需首帧解码）+ 挂死源踢重试。
- 交付：BuildRevision/APP_BUILD_REVISION 39；publish_r39 232 非 pdb（清单与 r38 逐文件一致）；隔离+正式版无头 selftest 88/88；双 HTML vm.Script 通过；进程=0 同步正式版；四件套 MATCH；LZX 2.6:1。

### r40（2026-12-31 上午）：搜索展示按源分卡 + 逐级比较排序 + 5 秒定版 + 探测提速包
- 背景：用户对搜索排序（仙逆剧场版压过仙逆）、画质探测等待（标 4K 3 分钟不出标签，根因=对慢站首连挂 60s 烧光预算）、探测卡粒度（猫源 64 站合并出几十张重复卡）连续反馈；先出三级漏斗方案，按用户逐条修订定稿（「测啥就测我那几个源」「精搜第一，模糊靠后不管」「探测只对精搜卡」）。
- 搜索页（ui/index.html）：
  1. **按源分卡**：computeRawShelfCards 桶键 = base|s季|kind|sourceId（r40 首版误含 siteKey 把猫源拆成几十张卡，用户截图指出后已去）。猫源 1 张卡收全部站点线路；模糊区也按源分卡、放后面、不探测。
  2. **排序逐级比较**：searchCmp = relScore 档位（精确>前缀>其他，季匹配在档位内）→ seq。精搜卡自然第一，不再被「实测画质」压住；未测卡无画质数据不硬排。
  3. **角标只亮前排**：frontProbeGateOf（精确档存在→gate=1000，否则取最相近档）供探测调度与角标渲染共用；scheduleCardProbes 只测 front 档（≤8 张），模糊卡永不测、无角标槽。
  4. **新结果不重排**：doGlobalSearch 起 5s freezeTimer→searchLoading 中则 lockSearchOrderNow；此后只更新角标/站数；迟到结果 mergeIntoSearchPool 计数→底部「搜索又回来了 N 条新结果 · 点击刷新排序」→acceptLateSearchResults 解锁重排一次。
  5. 卡片源标签：shelfCardHTML 副标题前置 `<span class="src-tag">源名</span>`；**修二次转义 bug**（sub 整体 esc 把 span 印成文字，用户截图实锤 `<span class=` 裸露；改去 esc，sub 各成分皆自产、srcName 内部已 esc）。
- 详情页/探测（QualityProbe.cs、EmbyHost.cs、Models.cs）：
  1. **Emby 线路免拉流**：EmbyHost.PlayAsync 从 MediaStreams Video 流读 Width/Height + MediaSource.Bitrate → rp.RealWidth/RealHeight/RealBitrateMbps；RunOne 快路径直接出标签，角标秒出。
  2. **猫源单线预算 6s**：解析 8s→3s（PlaySiteAsync 8000→3000）；探测 timeoutMs 25000/12500→**6000**；踢重试 10s→**3.5s**。
  3. **探测顺带测速**：ProbePixelsAsync 返回 (w,h,mbps)，轮询采样 demuxer-cache-state 的 fw-bytes 增量取峰值；RunOne 用探测速率覆盖 keepMb，**独立 9s 测速删除**（SpeedOnly 任务路径保留）。
  4. **失败也缓存 24h**：FailCooldownTicks 60s→24h（会话内存级，重启清零）；探测并发 3→4。
- 事故记录（重要）：探测结果分支拼接事故——删「独立测速后台块」时把成功分支收尾 `}`、`else {`、Cancel 行一并删掉，导致**成功分支尾部紧跟失败日志+失败信号**（日志实锤 `Probe fail pixel ... got=1920x1080`），角标亮了就被抹、且误记 24h 失败冷却。定位后重建 if/else 结构+清多余括号修复。教训：**按行号 node 删块必须重读上下文验证括号配对与分支边界，删完立即编译并对照日志验证成功/失败两条路径。**
- 验证：编译 0 错；隔离 selftest 88/88（修复前后各一）；双 HTML vm.Script 通过；进程=0 同步正式版；四件套 MATCH；LZX 2.6:1。BuildRevision/APP_BUILD_REVISION 40。四件套前 16：dll 292CFF4EE2CB2F2F / exe 00B7E38300509D0E / index D423EF7C6FF7A73 / player B56BFCB996A32C4E。
- **待办**：真机验收数字（r41 搜索边搜边测/详情漏斗/HTTP 快通道实测提速与识别准确率、预览命中 ms/首帧三段/搜索定版观感）待用户反馈；GitHub 仍在 r37（r38~r41 攒版本未发，等用户说「出」）；快捷键面板仍挂起；首页片单点击→全局搜索+悬停「本站直接播放」已交付待验收。

### r41（2026-12-31 中午）：搜索提速+按源分卡精搜/最相近优先+边搜边测 + 详情页集数漏斗测画质（4K 不含原画）与大幅提速
- 背景与授权：用户要求搜索要快、卡片按源分且精搜/最相近优先一目了然、搜索时边搜边测；详情页按集数漏斗测画质（4K 不含原画）并大幅提速。逐条确认口径（4K 只认标称 4K，原画不算已标 4K 但作为最高档 fallback 排 4K 后 2K 前；精搜=片名完全一致含季；模糊按真实相似度排后面、无精搜时最相近一档提第一排并测；Emby 不看集数直接测；电影不按集数筛；非精搜卡点进去直接测该卡所属源）后用户说「开工」。
- 搜索后端（AppServices.cs、Models.cs）：UnifiedItem 加 FuzzyScore，GlobalSearchAsync 写入；搜索预算 12s+6s→**7s+3s**；近期失败站 10 分钟内超时 12s→**4s**（_searchSlowSiteTicks/SearchSiteTimeoutMs）。
- 搜索页（ui/index.html）：
  1. **排序一目了然**：searchCmp = relScore→fullTier→fullEp→seq（精搜优先，同档按完整度/集数）；新增 fuzzyCmp（fuzzyScore 升序=真实相似度→relScore→完整度→seq）；卡片 fuzzyScore 取同源各站最小；mergeIntoSearchPool 补拷 fuzzyScore。
  2. **最相近模糊档提第一排**：buildShelfCards 计算 `S.__frontProbeIds`（有主卡=精搜档；无主卡=最相近模糊档提为主区第一排，`fuzzyTopCards`/`fuzzyRestCards` 分区）；角标只贴前档。
  3. **边搜边测**：scheduleCardProbes 去掉 searchOrderLocked 限制、节流 600ms/650ms、只测前档卡（含提升的模糊档）、猫源多站卡并行测 2 个代表站；cardHasPendingProbe + refreshCardProbeBadges 卡片级「测中」；scheduleSearchRender 加载中节流 1000→**250ms**；freeze timer 5000→**3000ms** 且不再要求 searchLoading；lockSearchOrderNow 不再清空 `__pendingCardKeys`；文案更新（「按源分卡 · 角标仅贴实测分辨率」「精搜优先 · 同档按完整度/集数 · 模糊按相似度放后面」「边搜边测中」「已定版」）。
  4. **非精搜卡直达**：openShelfCard 传 `directProbe: !isFront`，openDetail args 第 8 项 → Bridge.HandleBuildDetailAsync → BuildDetailAsync(directProbe) 只测该卡所属源，不跑精搜漏斗。
- 详情页漏斗（QualityProbe.cs、AppServices.cs）：
  1. **4K 口径**：新增 IsNominal4K / ProbeTierScore（4K 5000 > 原画 4500 > 2K 2000 > 1080P 1080 > 720P 720 > 480P 480）——4K 只认标称 4K，原画不算已标 4K，但最高档 fallback 时排 4K 之后、2K 之前。
  2. **集数漏斗**：纯函数 SelectFunnelOrder（含 movieLike=最大集数≤2 与 ignoreEpFilter）+ SubmitFunnelLocked/EnsureFunnelWatch（16s 上限）。Phase1 = Emby 全部直测（prio 8500）+ 最大集数档最高标称档每站 1 条代表（P1 8000）；Phase2 = 同档其余（7000）；Phase3 = 每站 1 条未标、优先无标称 4K 的站、总上限 6（6000）；仅 Phase3 打开后才提交 SubmitSpeedOnlyFillJobsLocked。Emby 不看集数直接测；电影（类型电影或最大集数≤2）不按集数筛。删除旧 Stage1/2/3 与 WatchAndOpenStage3Async/SubmitStage3NormalUnlabeledLocked。
  3. **边收边测/防卡**：PublishLocked 内 NoteStreamProbe（150ms 首次、400ms 节流）；ResetLineProbingOnPause 接 ProbeHub.JobRequeued（暂停清「测中」）；TryMakeSessionProbeJob 对 24h 内失败线直接 return null；EnsureCardProbeInfra worker 6→12；FetchAndSubmitCardRepresentativeAsync 每卡只挑 1 条代表线（4K→原画→2K→1080P→720P→480P→最长未标）。
  4. **提速路线 B**：新增 HTTP 快速通道 ProbeRealQualityFastAsync/ProbeFastCoreAsync/ProbeFastHlsAsync + DirectVideoHttp（UseProxy=false 直连、3s 超时，失败返回 0 落回 mpv），RunOne 在 mpv 前先走 HTTP 快通道并加暂停重排保护；解析超时 3000→4000；MpvPixelProber _poolSem 4→8、轮询 250→120ms；ProbeHub workers 8→16、watchdog min(16)、新增 JobRequeued 回调。
- 测试与自检（AppRules.cs）：旧 `r13.freeflag.stage1_real_pipeline` 替换为 `r41.funnel.real_pipeline`，新增 6 条 r41 断言（4K 不含原画、最大集数档 4K 代表+其余第 2 批+未标第 3 批、无 4K 时原画/1080P 最高档、Emby 直测不看集数、电影与直测不看集数），selftest 88→**94**。
- 验证：编译 0 错 0 警；隔离无头 selftest **94/94**（publish_r41 与正式版各一次，结果 `C:\dev\r41_selftest.json` / `C:\dev\r41_formal_selftest.json`）；双 HTML vm.Script 0 异常；JS 逻辑单测 17/17（`C:\dev\work\jslogic_test.js` 从 index.html 抽真实函数验证按源分卡/精搜在前/完整度/模糊相似度/最相近提升/角标只贴前档）；进程=0 同步正式版；246 非 pdb 文件逐文件 SHA256 一致、无 `.pdb`/`pure_dist.flag`、`_prev_backup` 等保留；四件套 MATCH；LZX 2.6:1（338,803,268→130,885,371 B）。BuildRevision/APP_BUILD_REVISION 40→41。四件套前 16：dll `22CF4EE602506171` / exe `00B7E38300509D0E` / index `4DB42C9A88836EDA` / player `B56BFCB996A32C4E`。
- 备份：源码改前 `C:\dev\backups\pre_r41_search_probe_20261231_121717`；正式版同步前 `C:\dev\backups\pre_r41_formal_sync_20261231_122424`。
- 未做与风险：**未发 GitHub/安装包/补丁**（攒版本，等用户说「出」）；HTTP 快通道未对真实视频源真机实测，实际提速与识别准确率需用户真机验收/日志验证；r41 本轮未启动 GUI 真机测试。

### r42（2026-12-31 中午，r41 交付后即时小改）：搜索卡片源名改朱砂色 + 同名片按源合并成一张卡（不再按年份/电影剧集拆卡）
- 背景：用户 r41 真机截图反馈两件事：① 卡片下面那行源名（如「沐猫源」「略略略Emby」）改成跟 4K 角标一样的朱砂色（选了样式 1：只改字色加粗，不做底色块）；② 同名「以他人之名」被年份（2026/无年份）、电影/剧集 kind 和「已刮削」后缀拆成 4 张卡，要求不要按年份排，同名做成一个卡片、用源来分类。
- 改动（ui/index.html）：
  1. `.psub .src-tag { color: var(--accent) !important; opacity: 1; font-weight: 600 !important; }`（只影响搜索卡片副标题源名；详情/筛选栏源名不动）。
  2. computeRawShelfCards：桶键去掉 kindTag，改为 `归一化片名|s季|sourceId`；删除年份分段聚类（year runs），同桶全部合为一张卡（year 仅取最大年份作电影卡展示提示，不参与分组/排序）；卡片 kind 改为「全部是电影才算电影，否则按剧集」，混合卡保留剧集集数信息（全 N 集/更至 N 集）；卡片 id 去掉 `|y年份` 后缀（`fz:` 前缀保留）。
  3. `已刮削`/`刮削` 加入标题标签剥离：JS_RE_QTAG、cleanDisplayBaseFromRaw、C# AppRules.ReQualityTag；带「已刮削」的同名条目不再降级成前缀档/模糊档，直接并入同名精搜卡。
- 测试（AppRules.cs）：新增 `r42.title.scrape_tag_merged`（「以他人之名 已刮削」base=以他人之名 且精搜命中非模糊），selftest 94→**95**。JS 逻辑单测 17→**26**（新增同名跨年份/电影+剧集/已刮削合并成每源一张卡、混合卡保留集数、纯电影卡年份取最新、已刮削不再降级等 9 条断言，全部通过）。
- 验证：编译 0 错；隔离无头 selftest **95/95**（publish_r42 与正式版各一次，`C:\dev\r42_selftest.json` / `C:\dev\r42_formal_selftest.json`）；双 HTML vm.Script 通过；同步前检测到用户正在运行猫影 → 未硬关未覆盖，挂后台等待进程退出后自动同步（2026-12-31 12:31）；246 非 pdb 文件逐文件 SHA256 一致、无 `.pdb`/`pure_dist.flag`、`_prev_backup`/`.prev_*`/`使用说明.txt` 保留；LZX 2.6:1；桌面 `猫影.lnk` 目标未变。BuildRevision/APP_BUILD_REVISION 41→42。四件套前 16：dll `0B8E1CC2325286F7` / exe `00B7E38300509D0E` / index `DCAF1629FA86024B` / player `B56BFCB996A32C4E`。
- 备份：正式版同步前 `C:\dev\backups\pre_r42_formal_sync_20261231_123138`；源码改前 r41 备份 `pre_r41_search_probe_20261231_121717`（r42 仅改 index.html/AppRules.cs/AppUpdater.cs，可直接从该备份或 git 对比）。
- 未做与风险：**未发 GitHub/安装包/补丁**（攒版本，等用户说「出」）；r42 未启动 GUI 真机测试，待用户真机验收同名片合并与源名颜色效果。

### r43（2026-12-31 中午）：只标题包含关键词的「解说/盘点」降级到相近区（不占前排不探测）+ 同名多源卡按实测画质排序
- 背景：用户截图反馈搜「可能的爱」时《可能的爱》到底高级在哪…、《可能的爱》：全度妍×赵… 这类只是标题包含关键词的解说/盘点被当前缀主结果顶到前排还测了画质；另要求同名 4 个源测出画质后也按画质排序。
- 改动（ui/index.html，仅前端；C# 未改逻辑）：
  1. 新增 `isExactMainTierJs`（归一化片名完全一致 + 季规则）；`computeRawShelfCards` 分三档：0=精搜主卡、1=模糊卡、2=相关卡（非模糊、非精搜但 `isMainTierMatchJs` 前缀/包含/拼音首字母命中，id 前缀 `rel:`）。
  2. `buildShelfCards` 新增 `S.relatedShelfCards/relatedShelfMap/lockedRelatedIds`；相关卡永不进 `__frontProbeIds`、不占主区、不探测不贴角标；无精搜时仍只把最相近一档模糊卡提第一排并测，相关卡留在下面。
  3. `computeSearchParts` 把相关卡与模糊卡合并进下面「相近片名」区（相关在前按 relScore，模糊按相似度），文案「相关片名与模糊匹配 · 不占前排不测画质 · 单独排列，不影响上方精准结果」；计数/空态/加载态同步改用合并后的 secCards。
  4. 按画质排序：新增 `cardQualitySortScore`（取 `bestCardProbed` 最新实测画质，0=未测/失败）；`searchCmp` = relScore → 实测画质分（4K 4000 > 原画 3800 > 2K 2000 > 1080P 1080 > 720P 720 > 480P 480）→ fullTier → fullEp → seq；`fuzzyCmp` 同加画质分。
  5. 实测画质回来后重排：`applyCardProbeResults` 有实测结果时调 `resortSearchCardsByQuality()`（重算 `__interimOrderIds`/`lockedOrderIds`/`lockedFuzzyIds`，即使已定版也按新画质重排一次并增量渲染）；仅 pending 清理不重排。
- 验证：编译 0 错；publish_r43 隔离自检 95/95；JS 逻辑单测 36/36（新增相关档降级、无精搜相关卡不提升、相关+模糊、4K>2K>1080P>720P 排序、未测排后、锁定后按新画质重排等）；双 HTML 语法通过；同步正式版（W 关闭猫影后自动同步）246 文件一致、LZX 2.6:1、正式版自检 95/95。备份 `C:\dev\backups\pre_r43_formal_sync_20261231_124138`。四件套前 16：dll `18B3CFDF182A2483` / exe `00B7E38300509D0E` / index `8DD90BB02BC577B0` / player `B56BFCB996A32C4E`。

### r44（2026-12-31 中午，r43 同步后即时）：同名不同季（如「故土 第二十六季」）也降到相近区 + 详情加载两行旧文案更新
- 背景：用户截图反馈搜「故土」时一堆「故土温凉情/故土人心/故土风华/故土难归/故土烽光/故土寒烟」等（r43 已降级）以及「故土 第二十六季」还留在主区；另指出详情页加载时「正在并行搜免登片源并即时拉线路…」与「免登与在线站点同权混搜 · 按清晰度与集数自动排…」两行旧文案该改了。
- 改动：
  1. ui/index.html `isExactMainTierJs` 收紧季规则：查询带季必须季一致；查询不带季只认第 1 季（`pt.season === 1`），第 2 季及以上（如故土 第二十六季）归相关档降到下面相近区；搜索「故土 第二十六季」这种带季查询仍精确命中该季主卡。
  2. 详情加载文案：index.html 非直测提示改为「出线路后先测集数最多档和标称 4K 的清晰度 · 换站/换线秒切不重搜。」；AppServices.cs 进度首行改为「正在并行搜片源并即时拉线路（共 N 站，先出先播）…」，中段进度去掉旧「（免登+在线，…）」字样。
- 验证：编译 0 错；publish_r44 隔离自检 95/95；JS 逻辑单测 38/38（新增「故土」只留第 1 季主卡、第二十六季+故土寒烟进相关档、带季查询精确命中等）；双 HTML 语法通过；同步正式版（同步时进程=0）246 文件一致、LZX 2.6:1（猫影.dll 2.3:1 / libmpv 2.6:1）、正式版隔离自检 95/95、无 pdb/pure_dist.flag、`_prev_backup`/`.prev_*`/`使用说明.txt` 保留、桌面 lnk 未变。BuildRevision/APP_BUILD_REVISION 42→44（r43 未单独更新交接文档，一并记于此）。四件套前 16：dll `EDBC8B5760CCBF4B` / exe `00B7E38300509D0E` / index `19206CCC70FF469C` / player `B56BFCB996A32C4E`。
- 备份：`C:\dev\backups\pre_r43_formal_sync_20261231_124138`、`C:\dev\backups\pre_r44_formal_sync_20261231_124249`。
- 未做与风险：**未发 GitHub/安装包/补丁**（攒版本，等用户说「出」）；r43/r44 未启动 GUI 真机测试，待用户真机验收搜索排序、相关区降级与详情加载文案。

### r45（2026-12-31 下午）：详情页探测漏斗重做 + 原画按 2K + mpv 独立窗口/HTTP 快通道探测修复 + 站点线路显示排序
- 背景与授权：用户逐条拍板 r45 规则并说「开工」：先按集数筛、只测集数最多档；第 1 批 = 所有 Emby 线（不看集数必测）+ 该档里所有标称 4K 线（全部测，不是每站 1 条代表）；有最高档时后面低标/未标一律不测；无 4K 才测该档最高标称档（原画按 2K 同档）所有线；整档全未标才每站 1 条未标上限 6；详情页站点/线路显示排序改为集数最多优先，同集数按画质/网速；原画按 2K；修复点单条「测」5 秒没结果/测不出画质。
- 改动（QualityProbe.cs）：
  1. **原画=2K**：`QualityScoreOf("原画")=2000`、`TokenQuality` 原画 2000、`NominalTier` 原画=2K=2000、`ProbeTierScore` 4K 5000 / 原画=2K 2000 / 1080P 1080…；`EffectiveQualityScore` 去掉原画 39999 特判。
  2. **新漏斗 `SelectFunnelOrder`**：只留最多集数档非 Emby 线；phase1=全部 Emby + 该档所有标称最高档线（无每站代表）；有标称档就 return，不测低档/未标；无 4K 才测该档最高标称档（原画=2K 同档）所有线；整档全未标才 phase2 按站抽样上限 6；movieLike/directProbe 忽略集数筛。`PickBestLineIndex` 改为集数优先→全集→画质→速度。
  3. **mpv 独立窗口修复**：`MpvPixelProber` 改为每个 mpv 句柄独立隐藏 Form 窗口（`PooledMpv`、`CreateHostForm`/`DisposeHost`/`Rent`/`Return`，去掉共用 `_host`/`EnsureHostWindow`），`_poolSem` 8→4。实测 4 路并发均返回 1920x1080（约 1.97s），日志 0 次 `unable to create window` / GPU 上下文失败；AES-128 加密 HLS 样本 3.7s 测出 1920x1080。
  4. **HTTP 快通道修复**：m3u8 用 `FastHlsHasUri`/`FastHlsFirstUri` 只读到首个 URI（≤64KB）；媒体列表复用已下载文本不再二次拉取；变体带 RESOLUTION 直接返回不再拉切片；AES-128 加密列表直接返回 0 交 mpv；超时 3000→4000。**关键 bug 修复：`TryParseH264Sps` 原来把 NAL 头字节 0x67 当 profile（得 103）导致所有真实 TS SPS 解析失败 `got=0x0`，改为 `RbspFromNal(nal, 1, nal.Length - 1)`**。`RunOne` 手动任务解析超时 6000ms / 自动 4000ms。真实验证 fengbao 样本 HTTP 快通道实测 1920x1080 约 1.7s。
- 改动（AppServices.cs）：`SubmitSessionLinesForProbe` 速度补测改在 `FunnelPhase2Opened` 后触发；`SubmitFunnelLocked` 去掉 phase3，phase2=未标兜底，prio phase1=Emby 8500 / 4K 8000、phase2=7000；`EnsureFunnelWatch` 简化为等 P1 keys 完成开 P2（16s 兜底开 P2）；`SortCandLines` 与 `SortSessionCandidatesAndLines` 改为集数优先→有效画质→速度/总集数。
- 改动（ui/index.html、AppUpdater.cs）：`qualityScoreOfLabel('原画')=2000`；`lineEffectiveScore` 去掉原画 39999 特判；`lineSortCmp` 改为集数优先→有效画质→速度；`candSortCmp` 改为 maxEp 优先→maxQEff→totalEp；`APP_BUILD_REVISION` 与 `AppUpdater.BuildRevision` 44→45。
- 自检更新（AppRules.cs）：更新 r41 漏斗/原画相关断言为 r45 口径，新增 `r45.funnel.yuanhua_same_tier_as_2k`、`r45.funnel.all_unlabeled_fallback`、`r45.funnel.emby_always_with_4k`；排序断言改名 `r45.sort.ep_quality_speed`；selftest 95→**98**。
- 验证：编译 0 错 0 警；`publish_r45` 隔离无头 selftest **98/98**（`C:\dev\r45_selftest.json`）；正式版隔离无头 selftest **98/98**（`C:\dev\r45_formal_selftest.json`）；双 HTML vm.Script 0 异常（publish 与正式版各一次）；JS 逻辑单测 38/38；mpv 反射真机测试 4 路并发 1920x1080、0 窗口/GPU 报错；加密 HLS 样本 1920x1080（3719ms）。同步正式版时进程=0；246 非 pdb 文件逐文件 SHA256 一致；无 `.pdb`/`pure_dist.flag`；`_prev_backup`/`.prev_*`/`使用说明.txt` 保留；LZX 生效（猫影.dll 2.3:1、libmpv-2.dll 2.6:1）；桌面 `猫影.lnk` 目标未变。BuildRevision/APP_BUILD_REVISION 44→45。四件套前 16：dll `E53177537184BBFA` / exe `00B7E38300509D0E` / index `03AFADD8D9FC4511` / player `B56BFCB996A32C4E`。
- 备份：正式版同步前 `C:\dev\backups\pre_r45_formal_sync_20261231_135751`。
- 未做与风险：**未发 GitHub/安装包/补丁**（攒版本，等用户说「出」）；新漏斗/显示排序/原画=2K 未做真机 GUI 验收，待用户真机反馈；日志中仍有 49 次 resolve 超时，r45 仅手动单线解析放宽到 6s，自动探测仍 4s。


### r46（2026-12-31 下午）：搜索/测画质/排序/启动/预览图 性能优化 + 顺带检查重构
- 背景与授权：用户点名六个核心环节（全局搜索、出卡片、测画质、排序、启动、预览图）要求「效率优化 + 优化同时检查和重构」，选路线 C（热点优化+只重构改到的地方），拍板「开工」。
- 改动（AppServices.cs）：
  1. `SortCandLines`：排序键（集数/有效画质/网速）预计算一次（原在比较器里逐对重算），`List.Sort` 带键比较。
  2. `SortSessionCandidatesAndLines`：行序未变时跳过 `c.Lines` 重赋值与 `RawLinesMap` 重建（此函数在锁内每个探测事件都会被调）；候选排序键（maxEp/maxQ/totalEp）一次扫描算好再排，不再比较器内三次全扫；候选重排前后引用逐一比对，未变则保持原列表对象不换。RawLinesMap 全库只写不读（一致性镜像），跳过重建无行为影响。
- 改动（ThumbnailFetcher.cs）：`PregenLoop` 由固定 1 秒盲轮询改为 `Monitor.Wait` 脉冲唤醒（`NotifyPlaybackContext` 上下文更新即唤醒、1 秒心跳兜底），预生成对播放位置变化的响应从最多 1 秒延迟降到即时。
- 改动（前端 ui/index.html）：
  1. `shelfCardHTML` 卡片 HTML 备忘录（r46）：搜索进行中每次进度推送都会全量重建卡片 HTML，改按「卡 id+角标内容+海报/标题/年份/集数/站点」签名缓存，未变卡直接返回缓存串；签名含实测角标内容，探测结果变化时自动失效。
  2. `buildShelfCards` 末尾按在场卡片 id 清理 HTML 缓存，防跨搜索残留。
  3. `refreshCardProbeBadges` 角标扫描由「每节点全架 Array.find」改为一次构建 id→card 映射 O(1) 查找。
  4. 详情页 `sortDetailCollections` 排序键预计算（装饰-排序-清除），探测批次流式到达时不再每次全量重扫。
- 顺带检查（未改）：HttpClient 全部为单例/专用客户端无泄漏点；搜索推送 180ms 节流与快照路径干净；AppServices.cs:2405 `Thread.Sleep(30)` 仅 selftest 清理路径（最长 240ms）不动；启动链路日志显示首帧 723ms 已达标不硬改。
- 交付：编译 0 错 0 警；`publish_r46` 产物结构与非 pdb 计数与 `publish_r45` 逐项一致；四件套 SHA256 双侧一致（dll `E6C9C239F67CC7BB…`、exe 前 16 `00B7E38300509D0E`、index `9B476C77405642E7…` 含 `APP_BUILD_REVISION = 46`、player `B56BFCB996A32C4E…` 未变）；同步正式版时进程=0；robocopy 覆盖 5 文件/242 相同跳过/3 个正式版独有保留；LZX 生效；桌面 `猫影.lnk` 未动。
- 自检：无头隔离 selftest **98/98**（`C:\dev\r46_selftest.json`）；双 HTML 内联 JS `vm.Script` 语法 0 异常。
- 备份：源码改前 `C:\dev\backups\pre_r46_perf_20261231_141133`；正式版四件套改前 `C:\dev\backups\pre_r46_formal_sync_20261231_141440\formal_four`。
- 未做与风险：**未发 GitHub/安装包/补丁**（攒版本，等用户说「出」）；本轮为纯性能/重构，无行为变化，未做真机 GUI 验收，待用户真机回归。

### r47（2026-12-31 下午）：瘦身轮——死代码清扫 + 磁盘清理（用户拍板路线 A+C）
- 背景与授权：用户要求「不减少和破坏功能的前提下砍掉一半代码」。预审直说 50% 不可行（C# 223 个私有方法 + 251 个私有字段引用图扫描 0 孤儿，r29 精简后无死代码可捡；真砍一半=重写、拿稳定换体积），用户拍板路线 A+C 并「开工」。
- C 磁盘瘦身：删 `C:\dev\PlayerShell\bin\publish_r21`～`publish_r43` 共 23 份历史发布（约 7.3GB），保留 r44/r45 作回滚参考、r46 为上一版产物；bin 9.1GB → 1.8GB。
- A 死代码清扫（全部有引用证据，逐条核验无 C# 注入引用、无 player.html 引用、无动态类名拼装）：
  1. ui/index.html 死 CSS 52 行：角标旧系统（.badge-q/.badge-q.q4k/.badge-q.qdim/.badge-src/.q-tag-card(.unk)/.q4k/.qdim/.q-mini）、实测角标残留（.qb-dot/.qb-probing/.qb-orig）、.layer-num/.layer-t、.src-pill/.src-drop-panel/.search-stat/.parse-bar、内嵌旧播放器整组（.player/.pl-top/.pl-bot/.pl-top-r/.pl-btn/.pl-prog/.track/.pl-row/.pl-left/.pl-right）、.scope-bar/.scope-c(+hover/small)/.scope-grid/.scope-item(+small)、.sitem/.site-row/.site-line/.rcard/.rc-acts/.rc-site-chip/.num-in(+spin)/.black-btn/.chk-row/.chk-box/.opt-line/.radio-c/.step-n/.col-foot/.shell/.side-foot/.theme-tag×2/.he-dot/.ghost。
  2. ui/player.html 死 CSS 7 行：#upNext .un-txt/.un-sub/.un-go(+hover)/.un-cancel(+hover)、.rate-sec-title（upNext 旧样式）。
  3. index.html 孤儿函数 `candSortCmp`（r46 改排序键预计算后遗留）删除。
- 净变化：25,286 → 25,223 行（C# 17,413 不变；前端 7,873 → 7,810）。C# 端经审计无死方法/死字段/死 using，一行动。
- 版本：46→47 双处同步；`publish_r47` 产物 232 非 pdb 与 r46 结构一致；四件套 SHA256 双侧一致（dll `080FF02A5969D949…`、exe 前 16 `00B7E38300509D0E` 不变、index `FBB1975AD47D51FC…` 含 APP_BUILD_REVISION=47、player `4B4BE85182977C48…`）。
- 自检：编译 0 错 0 警；无头隔离 selftest **98/98**（`C:\dev\r47_selftest.json`）；双 HTML 内联 JS vm.Script 语法 0 异常；同步正式版时进程=0；LZX 生效。
- 备份：index.html 改前 `C:\dev\backups\pre_r46_formal_sync_20261231_141440\index.html.beforeA1`；player.html 改前同目录 `player.html.beforeA1`；正式版四件套改前 `C:\dev\backups\pre_r47_formal_sync_*`。
- 未做与风险：**未发 GitHub/安装包/补丁**（攒版本）；C# 零删减（审计证据见上）；删除 CSS 均为历史版本遗留（角标 v1、内嵌播放器、upNext 旧样式），无现行 UI 引用，待用户真机回归确认。


### r48/r48e/r48m/r49（2026-12-31，骨架补记——这两轮未及时入档，本节为 2027-01-01 整理时依代码标记与自检断言名重建，细节以代码注释与 PROJECT_NOTES 后续补写为准）
- **r48l（封面/海报轨防护 + 探测缓存 v2）**：mpv 解码选轨时跳过海报/封面轨（image 标志、图片类编码 mjpeg/png 等、竖版轨），横版正片取最大面积定档（`PickFilmTrack`/`IsImageLikeCodec`/`QualityFromLongSide`）；只有海报轨时不猜档位。probe_cache 版本升 v2 作废历史坏条目（如海报被当正片测成 1080P）。自检：r48l.cover.pick_landscape_film / skip_image_flag_pick_max_area / portrait_only_refused / image_codec_predicate；r48l.emby.width_tier（Emby 定档改宽高双向映射，3840x1600 归 4K 不再按高度塌成 1080P）。
- **r48m（搜索卡片声明档同分口径）**：卡片「声明档」与实测档同分值口径（r48m.card.declared_scale——当时声明 4K 可胜实测 1080P；该口径后被 r51b 推翻为实测永远压过标称）。
- **r48e（漏斗波次与队列 rank 成型）**：现役探测队列 rank 规则定型（r4.rank.newfunnel：手动 0 > 自称4K+Emby 全测 1 > 免登 2 > 其他标称 3 > 未标注抽样 4；Emby 全部走第 1 波；搜索卡代表线走第 1 波快车道）。
- **r49（打包留档）**：D:\猫影 存在 `MaoyingPatch_r49.zip` / `MaoyingSetup_r49.exe`，说明 r49 曾打包；文档未记其内容，如需考证从 zip 内 patch.json 的 files 清单反查。

### r50（2026-12-31 晚）：画质探测六刀（猫源测不出画质 + 假集数劫持排序）
- 起因：用户报「猫源老是没测出画质、点测画质没反应、电影被标 5 集的假线路抢第一」。日志实锤：猫源线路探测大量失败（解析超时 4s、非直链拒测、像素 0x0），失败缓存 24h 造成「永远不再测」。
- 改动（QualityProbe.cs）：
  1. 解析预算 4s/6s(manual)→12s/15s(manual)（P1-07 连接口径一致）
  2. ParseFlag 非直链不再拒测——播放本就不检查，探测照做；真网页在像素阶段自然落 timeout
  3. FailCooldown 24h→10min，冷却到期自动补测
  4. 漏斗 wave C 重写：每站保底抽样（无标称的站抽 1-2 条，显示排最前优先；有标称的站跳过），不再因其它站有 4K 而整站放弃；FunnelUnlabeledMaxTotal 6→24；冷却中的线跳过=自动换该站另一条
  5. 新增跨站集数投票 ConsensusEpCount/ClampEpToConsensus（中位数共识，虚高超过共识 1.5 倍+2 钳回），漏斗资格/抽样顺序用钳后值
- AppServices.cs：SortSessionCandidatesAndLines/SortCandLines 支持 movieSession（集数维度归零，纯画质→网速）与 epConsensus 钳制；线路 lite payload epCount 输出共识钳后值；BuildCandidateLiteView(c, epCons)
- CatHost.cs：IsExtraEpName（预告/花絮/特典/幕后/广告/菜单/PV/Trailer/SP 剔除）+ 同一 playId 播放组去重（防集数虚标）
- ui/index.html：detailIsMovie()——电影详情线路/站点排序跳过集数维度（改画质→网速）
- 自检：r50 漏斗断言更新（无标站抽测不受其它站 4K 影响 r41.funnel.maxep_4k_rep_rest_unlabeled、no4k_top_tier_nominal、all_unlabeled_fallback），103/0 通过；r17.force 回归通过（优先级契约未变）
- 未做：真机 GUI 验收（用户自测）；GitHub 发布仍等用户发话


#### r50 交付物与状态（2026-12-31 19:18 压缩快照，供后续会话直接续接）
- 已交付：r50 六刀（假集数剔除+playId 去重 / 集数中位数共识 / 电影跳过集数 / 解析 12s+非直链照测 / 失败冷却 10min / 未标每站抽样封顶24），正式版已同步（LZX、0 pdb/flag、dll 8d2bbcf7…）
- 发布：GitHub Release r50 已发（latest），资产 MaoyingSetup.exe（71d7e022…，206,726,786 B）+ MaoyingPatch.zip（77e704b5…，131,301,602 B，patch.json version=50 files=239）；本地同步件 D:\猫影\MaoyingSetup_r50.exe / MaoyingPatch_r50.zip、C:\dev\MaoyingSetup.exe / MaoyingPatch.zip、D:\桌面\猫影安装包.exe（已更新为 r50）
- 安装器 CLI E2E 首次全流程通过：--install-to 临时目录 report ok=true，247 条目、四件套哈希与 publish_r48 一致、装内含 pure_dist.flag+hostfxr.dll、0 pdb
- 备份：源码 C:\devackups\pre_r50_quality_190644；正式版 formal_pre_r48_sync
50_pre_猫影.dll
- 待用户：真机验证猫源画质第一波回传；失败徽章显示原因、批 A 4/5（站点熔断+超时分层、内存/缓存治理）仍未开工
- GitHub 直连仍超时，全部 gh 走 HTTP(S)_PROXY=127.0.0.1:7897

### r51（2026-12-31 深夜）：短剧过滤 + 短剧共识钳制 + 探测三连修 + UA 修复 + UI 可访问性
- 授权链：用户逐条拍板（r50b 每站一票 → 短剧「直接过滤」→ 探测成功率/重测没反应 → 播放不了 UA → 交接文档必须每次更新）。
- **r50b 每站一票**（先于本日 r51）：ConsensusEpCountBySite——跨站集数投票改每站取最大集数当一票再取中位数，修「75 集虚标站靠线路多劫持共识」；4 处调用点全换。
- **短剧整线过滤**：AppRules.IsShortDramaFlag（线路名含「短剧」）+ KeepPlayableLines(…, title)——剧名/搜索词含「短剧」时不过滤（防误杀真短剧场景）；AppServices 4 处调用点传 item.Title（ResolveDefault/搜索路径/点击站/卡片代表线）。
- **画质探测三连修**（QualityProbe.cs）：
  1. 首帧窗口 6s→10s；手动探测失败自动加试一次 15s
  2. HTTP 预检 PrecheckHttpAsync（Range 0-0，4s）：403/404/410 秒判死，不再烧满 mpv 窗口；异常不误杀
  3. 失败徽章带原因：ProbeHubResult.FailReason + EmitFail(reason)（「源拒发 HTTP 403」「首帧超时（源可能需要会员令牌）」「探测中断/异常」）；超时时打印 MpvPixel timeout 细分日志（t=轨数/vp=参数/eof/fw/mbps）
- **画质档位补齐**（QualityProbe.cs TokenQuality）：「高清」「HD」→720P 档（此前无标垫底）；「超高清/UHD」→4K；「蓝光/超清」原本就是 1080P 档（保持）。
- **播放 UA 修复**：MpvPlayerForm 3 处 Maoying/1.0 → 标准 Chrome UA——修「emby 反代按 UA 拦截导致探测测得出、播放 cache=0 干等 12s」（2026-12-31 23:13 日志实锤：同 URL 探测 4s 出画 mbps=4.2、主播放 stall）。
- **WebView2 边缘滑动禁用**：MainForm/MpvPlayerForm 两处 Settings.IsSwipeNavigationEnabled=false——修「添加源选字左滑触发前进手势导致界面退出」（20:10 日志干净退出无堆栈）。
- **UI 可访问性**（ui/index.html）：全局 :focus-visible outline（键盘焦点可见）；次级文字 token 加深（亮 --sub .68/--text-3 .60，暗 .72/.60，对比度 4.8/4.5+）；补 prefers-reduced-motion 应答（CSS 媒体查询关动画+流星背景 JS matchMedia 判断）。
- 版本：50→51（AppUpdater BuildRevision + ui APP_BUILD_REVISION 双处）。
- 自检：**106/106 通过**（新增 r51.shortdrama.filtered / title_escape 两条断言）；编译 0 错；ui 内联 JS vm.Script 0 异常。
- 正式版同步：多次（用户开着播放器锁文件 3 次——教训：**同步前必查进程且哈希核对**）；最终 dll/ui 哈希以正式版为准（r51 末次 9c2f4715…，ui 062e455a…）；LZX 生效、0 pdb/flag。
- 备份：git 未用；源码改前备份 C:\dev\backups\pre_r51_a11y_ui_*（ui）等。
- 未做/风险：真机 GUI 回归（滑动退出、emby 播放 UA、失败徽章文案）待用户验证；r50b 未重出安装器/补丁包/GitHub（r50 Release 资产仍是 r50a）；「网速显示不变」用户待确认是否真为同值。

### r52（2027-01-01 凌晨）：安全与数据第一批（桥接白名单 / 令牌加密 / 日志脱敏 / 图片代理 / 硬编码地址清零）
> r52 小节。**当前最新版本 = r53（见下一节）**。文档顶部「一句话状态」仍停在 r47，已过期，以各版本小节为准。
- 背景与授权：用户让审查一份外部「改造方案」，逐条对照源码后出预审；用户拍板四问（内置 Emby 是用户自己的 / 猫源包是第三方的 / 接受更新包签名 / mpv 日志要换 api_key 不落盘）后说「开工」。**本轮只做第一批**；第二批（更新包+猫源包签名、猫源同步脚本、源码建 git）等用户给私钥文件夹再单独预审。
- 改动清单：
  1. **AppRules.cs**：新增纯函数 `IsAllowedWebOrigin`（桥接/导航只认 player.app、player.local 的 https 默认端口）、`IsPrivateOrLocalAddress`（回环/内网/链路本地/CGNAT/组播/ULA/IPv4 映射）、`IsSafeRemoteImageUrl`（从 LocalImageServer 移入，补 userinfo/.local/.internal 等）、`RedactLogText`（URL 密钥参数、凭证头、host=/server=/addr=、非回环 URL 主机、非回环 IPv4）；自检 106→**120**（14 条 r52.*）。自检里的真实 Emby 主机换成合成域名。
  2. **MainForm.cs / MpvPlayerForm.cs**：`WebMessageReceived` 先校验 `e.Source`；加 `NavigationStarting` + `FrameNavigationStarting` 拦截；`AllowExternalDrop=false`。`OnFormClosing` 在 mpv 销毁后清洗 `mpv_main.log`。
  3. **Models.cs / Storage.cs**：`AccessToken` 改 `[JsonIgnore]` + `TokenEnc`（DPAPI），旧明文 `"AccessToken"` 启动即迁移（与 PwEnc 同一套逻辑与「解密失败不覆盖密文」规则）；`CoverCacheAutoLimit` 默认 true（已有 settings.json 不受影响）；`Storage.Log` 统一过 `RedactLogText`；新增 `MaintainLogs`（启动后台：删 30 天前的 `*.log`，清洗 mpv_main/probe_mpv/thumb_mpv.log）与 `ScrubLogFile`（原地改写，不改名）；**删除非纯净首启内置 Emby 默认源 `src_emby_ok`**，首启默认猫源地址改为引用 `Storage.PureMumaoUrl` 单一常量。
  4. **Program.cs**：补 `AppDomain.UnhandledException` + `TaskScheduler.UnobservedTaskException` 记日志；单实例激活最长等 5 秒再退出。
  5. **AppServices.cs**：`GetSourcesView`/`ToggleSourceOn`/`DeleteSource`/`TestAndSaveSourceAsync` 的源列表读写全部进 `Storage.ModelLock`（不跨 await 持锁；await 后复查源是否还在列表）；`InitBase` 后台跑 `MaintainLogs`；`ResolveEpisode` 日志去掉 `pid=`；添加源报错示例地址改占位符。
  6. **AppUpdater.cs**：`BuildRevision = 52`；更新脚本覆盖前先备份 `.prev_update`，失败全量还原后再退出。
  7. **CatHost.cs**：猫源地址回退改引用 `Storage.PureMumaoUrl`；node 日志入队前脱敏。
  8. **LocalImageServer.cs**：改 `SocketsHttpHandler`——禁自动重定向（手动最多 3 跳、逐跳复检）、域名解析后每个地址过内网规则并把已验证地址固定给 `ConnectCallback`（系统代理端点放行）、响应体上限 15MB（流式读取）。
  9. **ui/index.html**：`APP_BUILD_REVISION = 52`；「添加源」表单不再预填真实地址（Emby/猫源改中性占位）。player.html 未改。
- **重要发现（修正之前的判断）**：mpv 的 `log-file` **不受 `msg-level` 控制**——无头实测新旧两种级别日志内容完全一样（都含 debug/verbose 行和完整播放地址）。所以「把 cplayer 降级就能让 api_key 不落盘」不成立，该改动已撤回（msg-level 仍是 r51 原值）；真正起作用的是清洗：关窗清洗 + 每次启动清洗，实测清洗后搜不到密钥。**残留**：播放器开着期间 `mpv_main.log` 仍含 api_key（本机磁盘）；要彻底不落盘需改成程序用 `mpv_request_log_messages` 接管日志，未做（动播放事件循环，需真机验收）。
- **硬编码地址**：源码树里真实 Emby 地址已清零（新 dll 按 UTF-16 匹配 0 次）；猫源地址只剩 `Storage.PureMumaoUrl` 一处（纯净版「装上即用」依赖它，公开保留）。**已发布的收不回**：GitHub r37/r50 资产、正式版旧版都含该地址——用户需自己更换 Emby 地址/端口。本地旧构建产物 `C:\dev\PlayerShell\bin\Debug`、`bin\Release`、`bin\publish_r44~r47`、`publish_r48`（内容是 r51）仍含该地址，可按需删除。`D:\猫影\正式版网页预览\` 的冻结预览 HTML 含猫源地址（按规矩未动，勿外发）。
- 验证：编译 0 错 0 警；`bin\publish_r52` 246 非 pdb、文件清单与 r51 一致、两份 UI 与源码逐字节一致；隔离无头 selftest **120/120**（publish_r52 与正式版各一次）；双 HTML `vm.Script` 0 异常（中途它抓到一次我改坏的三元表达式，已修）；无头 libmpv 隔离实测 `C:\dev\work\mpvlogtest_r52`（用播放器真实日志配置加载带假 api_key 的本地不可达地址 → 日志含密钥 → `ScrubLogFile` 后不含）。**未做**：GUI 真机验收——桥接来源校验、图片代理新规则对真实图床、单实例重试、更新脚本回滚都没在真机跑过，待用户验证。
- 交付：正式版 `D:\猫影\Windows正式版` 已同步 r52（同步时进程=0；246 文件 SHA256 逐一一致；0 pdb；无 pure_dist.flag；LZX 实占 131,458,811 B / 逻辑 339,841,255 B，2.6:1）。四件套前 16：exe `00B7E38300509D0E` / dll `7A24E6F3E93DEFEA` / index.html `B0611AEF3E1A85D7` / player.html `9CD1E6FADC21F9BA`（未变）。桌面快捷方式目标未变。
- **发布（2027-01-01 00:35～00:40，用户说「出」后）**：
  - 纯净 payload：`C:\dev\maoying_pure_payload_r52.zip`（247 条目＝246 程序文件＋`pure_dist.flag`，SHA256 `3D305874DF6B2241…`，134,831,093 B）已覆盖工作副本 `C:\dev\maoying_pure_payload.zip`；上一版工作副本另存为 `maoying_pure_payload_r50.zip`。**打包注意**：条目名必须是正斜杠（与历史 payload 一致）；PowerShell 5.1 的 `ZipFile.CreateFromDirectory` 会写成反斜杠，要用 `ZipFile.Open` + `CreateEntryFromFile` 逐个写入。
  - 防泄密自查（发布前）：payload 内 dll/exe/index.html/离线猫源包里 Emby 地址 0 次命中；index.html 不再含猫源地址；dll 仅保留 `PureMumaoUrl` 常量；包内无 settings/history/favorites 等个人配置；发布说明无地址与内部路径。
  - 安装器：`C:\dev\MaoyingSetup.exe` ＝ `D:\桌面\猫影安装包.exe` ＝ `D:\猫影\MaoyingSetup_r52.exe`（206,737,538 B，SHA256 `F12A760ABA5251CFE96F7FFAF01A47308ACFD99878F612884F9FA39F75A61AB1`）。旧件备份 `C:\dev\backups\MaoyingSetup_r50.exe`。CLI 纯文件 E2E 通过：exit 0、report ok=true、fileCount=247、自动建「猫影」子目录、0 pdb、含 flag 与 hostfxr.dll、246 文件与 publish_r52 逐一哈希一致、LZX 实占 124.9MB、测试快捷方式指向装后 exe、装后无头 selftest 120/120、用户桌面快捷方式未变、临时目录已清。
  - 补丁包：`MaoyingPatch.zip` 四件套＋patch.json（version=52/tag=r52，UTF-8 无 BOM，大写 SHA256，path 正斜杠），821,850 B，SHA256 `E28392769C7723FB795FE89F69382611461C02522DA22D1416FBD813AE33A7C9`；本地 `C:\dev\MaoyingPatch.zip`（旧件备份 `C:\dev\backups\MaoyingPatch_r50.zip`）与 `D:\猫影\MaoyingPatch_r52.zip`。源码根目录的 `build-patch.ps1` 是 r28 旧脚本，会因「tag 不大于 BuildRevision」拒绝当前版本，本次按交接格式手工生成。
  - GitHub `l-milo/Maoying` Release **r52**（latest，标题「猫影 r52 - 安全加固第一批 + 探测修复」，说明 `C:\dev\work\r52_notes.md`，含 r51 变化）：`/releases/latest`=r52；两资产 size 与 digest 与本地一致；`gh-proxy.cc` 镜像下载补丁 SHA256 一致。r37 及以上可在软件内「检查更新」直接升到 r52。gh 已用钥匙串登录（l-milo），走 `HTTPS_PROXY=127.0.0.1:7897`，无需 `git credential fill`。
- 备份：源码改前 `C:\dev\backups\pre_r52_security_20261231_235009`（含 SHA256SUMS.txt 与交接文档改前副本）；正式版 r51 四件套在 `C:\dev\backups\pre_r52_formal_sync_20270101_001150`——**注意**：其中 exe/dll 是同步后从同一构建的 `publish_r48` 重建的（子目录 `formal_r51_reconstructed_from_prev_publish`），原因是我的 PowerShell 备份脚本两次出错而复制步骤没把备份成功当前提；html 两份是覆盖前真实备份，且与 publish_r48 逐字节一致，可确认正式版 r51 就是该构建。教训：**同步脚本必须先校验备份数量与哈希再允许复制**。
- 待办：第二批等用户给私钥文件夹（必须在 `C:\dev\PlayerShell` 与 `D:\猫影` 之外）；用户自己：换 Emby 地址、真机验收（添加/编辑/删除源、封面图加载、播放、日志里搜 api_key 应为 0）。

### r53（2027-01-01 凌晨）：效率四刀（搜索缓存直出 / 耗时日志 / 站点熔断 / 探测自适应）
> **当前最新版本 = r53（本节，本地版，未打包未发 GitHub）**。
- 背景与授权：用户要「代码效率提高 100 倍」，选了四块（搜索出结果、详情页出线路和画质、起播和进度条预览、界面流畅度）并定「读最近日志的耗时数字」。r51 两天日志（59 次启动，只看数字不打印原行）：搜索根本没有耗时日志；探测成功 194 / 失败 593（首帧无图 312、解析超时或空 194、非直链 28）；猫源搜索失败 348、站点初始化失败 161（一个站每次启动都失败、两个站每次开详情都解析失败）。已向用户讲清「整体 100 倍做不到」，定四项；用户拍板「搜索直接出缓存、坏站点静默跳过只报个数」后说「开工」。
- **重要发现（修正之前的判断）**：24h 搜索磁盘缓存（`search_cache_24h.json`）和「直接刷新重搜」按钮从 r41 起就有，旧记录「讨论过未拍板」是过时的；我据此说过「重复搜索没缓存」是错的。旧逻辑是命中缓存秒出后**仍然自动把全部站点重搜一遍**。所以第 1 项不是「做缓存」，而是「命中就不再自动重搜」。
- 改动清单：
  1. **SiteBreaker.cs（新文件）**：站点熔断 + 慢站规则。纯函数 `ShouldTrip` / `IsSkipping` / `IsStale` / `ResolveBudgetFor` / `IsSlowSite`；状态按「源|站点」记在内存并落 `DataDir\site_breaker.json`（只有站点键与计数，无地址无片名）。阈值：初始化连败 3 次→跳 30 分钟；搜索连败 3 次→跳 10 分钟；解析失败连败 3 次→慢站 30 分钟。上次失败超过 12 小时累计清零；冷却到期自动放行，成功一次即恢复。
  2. **CatHost.cs**：`EnsureSiteInitAsync(site, userInitiated=false)`——非用户发起（预热/搜索/探测）在熔断期内直接返回失败、不发请求；详情/播放/站点首页传 `userInitiated:true` 不受限；`PlaySiteAsync` 加 `forProbe` 参数（探测走熔断，用户播放走放行）。`DoInitSiteAsync` 成败计数；`SearchSiteStatusAsync` 的 HTTP 失败/内部超时/坏数据计搜索失败（调用方取消仍上抛、不计），成功清零。**`Cat search err` 日志不再写搜索词**。
  3. **AppServices.cs**：`GlobalSearchAsync` 不给熔断站点排任务，返回 `skippedSites`；结束记 `Search done in Nms firstBatch=… sites=ok/total failed=… skipped=… items=…`（不记片名）。缓存条目新增 `OkSites`；新增 `IsWeakSearchSnapshot`（站点≥4 且成功数不到一半）；命中记 `Search cache hit age=… sites=… items=… weak=…`，返回 `okSites` / `weak`。老版本缓存的条目没有 `OkSites` → 一律当残缺快照，会自动重搜一次后被新条目覆盖。
  4. **QualityProbe.cs**：`ProbeHubItem.SlowSite`（提交时按站点查）；`ResolveSiteKey`（与 CatHost 熔断键同构，只记猫源）；队列排序在同一优先级内把慢站排后；`RunOne` 解析预算改用 `SiteBreaker.ResolveBudgetFor`（自动 12s→慢站 5s，手动 15s 不变）；解析失败按站点计数（速测任务不计），解析成功清零；`Probe ok` / `Probe fail resolve` / `Probe fail pixel` 日志加 `ms=`。
  5. **AppUpdater.cs**：`BuildRevision = 53`。**AppRules.cs**：自检 120→**127**（7 条 r53.*）。**ui/index.html**：`APP_BUILD_REVISION = 53`；`doGlobalSearch` 在缓存命中且 `weak=false` 时直接收尾（loading 关、计数取缓存、角标探测照跑），不再调用 `globalSearch`；`weak=true`（残缺快照）保持旧行为「秒出＋后台重搜」；状态栏加「缓存结果（N分钟前）」与「已暂时跳过 N 个站点」。player.html 未改。
- 验证：编译 0 错 0 警；隔离无头 selftest **127/127**（publish_r53 与正式版各一次）；双 HTML `vm.Script` 0 异常；另写 JS 逻辑单测（把 `doGlobalSearch` 抽出来配桩 host，6 组 10 条断言全过：完整命中不调 globalSearch、残缺命中仍调、skipCache 只真搜、未命中真搜、缓存读取异常不影响真搜、空词不搜）。**未做**：GUI 真机验收——缓存直出的观感、熔断提示、慢站缩预算对真实站点的影响都没在真机跑过；「首帧无图」那一类探测失败（最大头）本轮没动。
- 交付：正式版已同步 r53（同步时进程=0；246 文件 SHA256 逐一一致；0 pdb）。四件套前 16：exe `00B7E38300509D0E`（apphost 未变）/ dll `543686A9B02A1C70` / index.html `1DDD6A0B6F5D324C` / player.html `9CD1E6FADC21F9BA`（未变）。**未打包、未发 GitHub**（等用户说「出」）。
- 备份：源码改前 `C:\dev\backups\pre_r53_perf_20270101_005031`；正式版 r52 四件套 `C:\dev\backups\pre_r53_formal_sync_20270101_010617`（核对 4 个文件与哈希后才同步）；交接文档改前 `C:\dev\backups\handoff_pre_r53_20270101_010733.md`。**又踩一次的坑**：`/tmp/myreview/formal.ps1` 里 `@($my + '.exe', $my + '.dll', …)` 被 PowerShell 5.1 拼成一个字符串，备份 0 个文件；因为复制步骤是单独一条命令、看到备份失败就没往下走，没有覆盖任何东西。已改成每项加括号。
- 怎么看效果（下轮读日志，只看数字）：`Search cache hit … weak=False` 之后不应再跟 `Search done`；`Search done in …` 的毫秒数与此前对比；`Site breaker: skip …` 出现次数应随时间下降；`Probe fail resolve … ms=` 应从约 12000 降到约 5000。已告知用户的预期：重复搜索 100 倍以上；探测少做无用功 1.5～3 倍；坏站点让搜索快 10～30%；首帧无图那类没有改善；启动耗时没动。
- 待办：用户说「出」再打包发布（payload / 安装器 / 补丁 / GitHub，流程同 r52）；第二批安全项仍等私钥文件夹；界面流畅度需要用户具体说哪里卡。

### r51b（2027-01-01 凌晨）：实测优先排序——标称不再压过实测（用户报《凡人修仙传》免登4K霸榜）
- 用户报：搜《凡人修仙传》详情页几乎都没测画质、卡片标 4K、免登站排前。日志核实：探测在跑且 8 条 ok（B超高清/咕噜4K/官方D/国语/英语/4K线路①号/emby×3），夸克免登/哔哩 MPD 为真无流（0x0）；悦悦 HTTP 404 被 r51 预检秒判 ✓。真问题是排序口径：EffectiveQualityScore 标称分支 ns*10-1 → 标称4K=39999 > 实测1080P=10800，未测线凭自报 4K 压过实测。
- 修复（C# QualityProbe.EffectiveQualityScore + 前端 lineEffectiveScore 镜像）：未实测标称映射 4K 4799 / 2K·原画 4599 / 1080P 2000?（实际 1080P 4399）/ 720P 3999 / 480P 3599——全部低于实测 480P=4800，档内差保留（200/400 间隔）。实测永远 > 标称。
- 断言：127/127 通过（nominal 改动未破任何现有断言）。
- 教训（第 4 次锁文件）：本轮 robocopy 又在用户开播放器时跑了（忘查进程），dll 被锁同步失败被哈希核对拦下——**流程铁律：同步第一步永远先查进程**。

### r51c（2027-01-01）：外部 AI 审查采纳修复（竞态/边界/取消/降权/抽样）
- 背景：用户把源码推上 GitHub（l-milo/Maoying，已公开），另一个 AI 出了审查报告；逐条核实后 3 真 1 半真 1 观察，全部或部分采纳并落地。
- 修复清单（QualityProbe.cs / AppServices.cs / EmbyHost.cs / MpvPlayerForm.cs）：
  1. **探测竞态**：worker 领取任务即原子占位 _inFlight（TryAdd），未占到放回 pending（保新 Seq）；占位后走丢弃/暂停分支先释放占位（防永久卡死）——修「取出后才标记」窗口内同线并发双测
  2. **实测标签边界**：EffectiveQualityScore 实测身份只在标准档标签成立，无效标签回退标称档；保持「实测→超时→标称」顺序（防曾实测线被超时清零）
  3. **空会话边界**：SortSessionCandidatesAndLines 先判空再取字段；新增 SortSessionCandidatesAndLinesSafeProbe 自检入口
  4. **解析超时残留**：resolveCts 单独预算（CancelAfter resMs），超时 Cancel；Emby PlayAsync 增加可选 ct 参数并传入内部 SendManagedAsync；Json PlayAsync 是同步直链无需取消
  5. **_probedByUrl 容量裁剪**：>8000 删前 2000（与 _probedByLine 同策略）
- 新功能：
  6. **播放失败反馈闭环**：MpvPlayerForm P2 两连失败 → AppServices.ReportPlaybackLineFailure（按 LineUid 定位）→ ProbeHub.ReportPlaybackFailure 记账（30min 降权 es=0 + _failedAt 10min 冷却）+ 徽章转 timeout(failReason=播放失败) + 重排；重测成功 ClearPlaybackFailure
  7. **wave D 标称偏低抽样**：SelectFunnelOrder 新增——全场目标档非 4K 时，各站最高标称 < targetTier 的抽 1 条（未实测、非冷却）进 phase 2，封顶 8 条；抓「把真高清标低档」的站
- 断言：新增 4 条（r51c.real_bad_label_falls_nominal / nominal_below_real_floor / playback_fail_zeroes / null_session_safe），**131/131 通过**；编译 0 错。
- 正式版同步：dll dc74fd87… 双侧一致（同步前查了进程=空），LZX 2.1:1。
- 备注：外部 AI 报告第 5 条（_urlLocks 回收）按其建议先观测不动；其 P0 方案多数已是现状（实测>标称口径/三态/耗时打点/补搜），真正新增=迟到结果防覆盖（由竞态修复的串行化保证）+播放失败闭环+wave D。

#### r51c 之后的状态补充（2027-01-01 20:33）
- **GitHub 源码已公开但落后于本地**：l-milo/Maoying（PUBLIC）main 分支的源码是 r51b 时点（竞态修复/播放失败闭环/wave D 这批 r51c 改动未推）。用户已明示要推源码到 GitHub——下次推：C:\dev\PlayerShell 已是 git 仓库（remote origin，身份 user.name/email= l-milo noreply 已写入仓库本地配置），流程=git add -A && commit && 走代理（HTTP(S)_PROXY=127.0.0.1:7897）push。
- **待用户真机回归**（r51b+r51c 合并验收）：①《凡人修仙传》排序（实测线路应翻身压过标称4K）②点「测试画质」无反应线 1-2s 出失败徽章（HTTP 预检）③emby 线路播放（浏览器 UA）④添加源选字滑动不再退出（swipe 禁用）⑤播放卡死的线 30min 内自动掉队（播放失败闭环）
- **外部 AI 协作约定**：另一 AI（手机端，读 GitHub）出审查报告→本会话逐条核实→真 bug 采纳+补漏→自检+同步。其 P0 方案与现状重复的条目已对齐过，勿重复实施。
- 桌面留存：maoying_src_r51b.zip / .tar.gz（旧版快照）、核心源码.txt / 其余源码1-2.txt（手机端转发用）；均为 r51b 时点，非当前最新。
- **r51c 已推 GitHub**（2027-01-01 20:35，commit 3b1deac）：.gitignore 新增（排除 docs/bin/obj/runtime/publish_r48 等），只含 25 .cs + csproj + ui×2 + app.manifest + AI交接说明.md。GitHub 与本地源码现同步。

### r54（2027-01-01 晚）：「100倍效率方案」批次一——排序真实组合口径 + 缓存身份修复 + 内存缓存 24h 校验
> **当前最新版本 = r54（本节，本地版+正式版已同步；未打包未发 GitHub，git 未提交，等用户明说）。**
- 背景与授权：用户把一份「猫影代码效率提高 100 倍」方案交给本会话实施（方案基于上一版写就）。逐条对照 r53 源码核对：方案 11 条事实问题里 4 条已被 r48~r53 修掉（同线原子领取/失败分类冷却/大部分容器有界/熔断与按站补搜），7 条仍成立。用户 2027-01-01 20:41 说「开工」，只做第一批（性能基线、排序正确性、缓存身份修复 + 方案第一节点名的内存缓存 24h 校验）；后续批次每批单独预审。
- **性能基线表已移至第七节（活页节统一维护）**。
- 改动清单：
  1. **排序真实组合（AppServices.SortSessionCandidatesAndLines + ui candSortKeyOf/candKeyCmp 镜像）**：候选站排序键从「maxEp 与 maxQ 各自取最大（可来自不同线路）」改为**代表线路组合**——代表线路=该站线路排序后的第一条（集数优先口径不变），排序键=（代表线路集数, 代表线路画质, 全站总集数, id）；电影口径不变（代表线=画质最高线）。修「A 站 100集720P + 5集4K 被拼成假 100集4K」压过 B 站真 100集1080P 的老问题。删除前端 candMaxEp/candMaxQEff 死函数（已无他用）。
  2. **缓存身份（QualityProbe.cs）**：LineKey 去掉 PlayId 前 160 字符截断（长尾视频不再共用键）；UrlCacheKey 深路径共享键补「稳定业务参数摘要」——签名/过期类参数（sign/token/t/st/exp/wsSecret 等 19 个，VolatileUrlQueryKeys 白名单外全部纳入）摘要进键，只轮换签名的同一视频仍共享键，不同 id 的两个视频绝不共用；浅短路径仍退回完整 URL。**ProbeCacheVersion 2→3，旧画质缓存全部作废，升级后首刷会重测一轮（预期行为）**。
  3. **内存画质缓存读取补 24h 校验（TryGetProbedVal）**：统一走 IsFreshStandardCacheEntry（24h 上限+未来时间戳防伪）；_probedUtcTicks 从「仅裁剪用」变成读路径强校验；无时间戳条目一律视为无效（fail-closed 重测）。写路径核对：磁盘载入/RememberProbed/SpeedOnly 更新三处时间戳齐全。
  4. 版本号：AppUpdater.BuildRevision 与 index.html APP_BUILD_REVISION 双处 53→**54**。
- 验证：编译 0 错 0 警；publish_r54 247 文件（含根 pdb，正式目录不含）；**隔离无头 selftest 136/136（publish 与正式版各跑一次；首轮 135/1 抓出测试夹具 bug——UnifiedItem.Kind 默认 movie 导致自检会话走了电影口径，补 Kind="series" 后全过）**；双 HTML vm.Script 0 异常（本轮曾误删 detailIsMovie 函数头，读回核对后当场修复，语法检查兜住）。
- 交付：正式版已同步 r54（同步时进程=0；robocopy /E /XF *.pdb 不删 _prev_backup；LZX 压缩；四件套哈希核对 formal==publish：exe `0BACB04A6D5B2529` / dll `0FD2C4C0750A1D59` / index.html `676F1EE42D801307` / player.html `9CD1E6FADC21F9BA` 未变；无 pure_dist.flag；桌面快捷方式目标未变）。
- 备份：源码改前 `C:\dev\backups\pre_r54_repcombo_cacheid_20270101_204129`（6 文件+SHA256SUMS.txt）；正式版 r53 四件套 `C:\dev\backups\pre_r54_formal_sync_20270101_204425`（备份先校验后复制，吸取 r52/r53 教训）。
- **行为变更（待用户真机验收）**：①详情页候选站排序结果会变（真实组合口径，站卡排名按各自代表线路说话）②升级后首刷画质角标全部重测（旧缓存键作废，一次性成本）。
- 未做/下一批：完整待办索引已归拢到第七节（活页节），本节不再重复维护；每批开工前单独预审。
- git/GitHub：源码改动未提交未推送（改动文件：QualityProbe.cs / AppServices.cs / AppRules.cs / AppUpdater.cs / ui/index.html / 本文档）；打包发 GitHub 按攒版本规矩等用户明说「出」。

### r55（2027-01-01 晚）：精简轮第一批——退役旧代探测策略（外部 AI 评估采纳，用户拍板「按他的来砍」）
> **当前最新版本 = r55（本节，本地版+正式版已同步；未打包未发 GitHub，git 未提交）。**
- 范围口径：只动「必要性高、风险低」的废弃残留；10~15% 合并档随批次二/三顺带做；不做 50% 级重写（原则见文末「精简与重构原则」小节）。
- **删除（全仓 grep 核实业务零调用，非凭名删）**：`SelectAutoProbeIndices` / `SelectStage2TopNominalIndices` / `SelectStage3NormalUnlabeledIndices`（QualityProbe.cs，-84 行）；随死的 9 条自检断言（r3.select.*×3、r5.stage3.*×3、r6.stage3.bluray×1、r7.stage2.*×2，AppRules -50 行）。现役 `SelectFunnelOrder` / `SelectSpreadUnlabeledIndices` 及其断言全保留；r5.queue.labeled_before_normal_unl（测现役 GetProbeQueueRank）保留；删函数处各留一行注释说明断言退役去向。
- 验证：编译 0 错 0 警；publish_r55 文件清单与 publish_r54 逐一比对一致；**隔离无头 selftest 127/127**（136 - 9 条死函数专属断言；publish 与正式版各跑一次，现役规则覆盖不丢）；双 HTML vm.Script 0 异常。
- **远端合并采纳（同日补记）**：FreeMilk 分支（基于 r51b 旧快照）已由用户并进 GitHub main（ff6b91b）。逐块核对后只采纳其新增断言一条——本地以 r55.score.invalid_real_falls_back_to_nominal 收入（空标签/608P 非标实测标签回退标称档；现行为本就满足，纯加固），selftest 基线 127→**128**。其余三块不采纳：maxQ 按最大集数门控（与本地 r54 代表线路组合同目标，本地版多播放失败降权+双侧断言）、QualityScore×10-1 特例删除（会使 pick.quality_first_speed_then 自检回归——fixture 全靠该特例，且该特例生产路径不可达属保守语义）、nl 写法简化（与 r51c 等价无收益）。**main 当前已知问题两件已列入第七节待办**（缺 app.ico 干净 clone 编不过、pick 自检回归；随下次 push 修复，发现过程详见本节上文记录）。
- 版本号 54→55 双处。正式版已同步（进程=0；robocopy+LZX；四件套：exe `0BACB04A6D5B2529` 未变 / dll `E28DE81C067FFC03` / index `7F860544FEF77295` / player `9CD1E6FADC21F9BA` 未变；0 pdb、无 flag、桌面快捷方式未动）。
- 备份：源码改前 `C:\dev\backups\pre_r55_slim_20270101_204811`；正式版 r54 四件套 `C:\dev\backups\pre_r55_formal_sync_20270101_204859`。
- 行数：QualityProbe 2607→2523、AppRules 1313→1263（合计 -134 行，全仓约 0.5%，属清理档；10~15% 合并档在批次二/三兑现）。
- git/GitHub：未提交未推送，攒版本等「出」。

### r56（2027-01-01 晚）：画质探测专项第一批——无正片轨快速判死 + 失败分类冷却矩阵 + 探测 UA 统一
> **当前最新版本 = r56（本节，本地版+正式版已同步；未打包未发 GitHub，git 未提交）。**
- 背景与授权：按第一节产品路线②「画质探测专项」执行第一批（用户 2027-01-01 21:05 说「开工」）；预审范围=四件，声明档（HLS RESOLUTION 采信口径，r45 拍板过的行为）本轮明确不动，只在日志留档。
- 改动清单（QualityProbe.cs）：
  1. **无正片轨快速判死**：mpv 等帧循环内新增两道一次性检查——4s 时轨已解析且全部视频轨都是海报/图片类（image/albumart 标志或图片编码）→ 立即判死；7s 时仍无任何视频轨（纯音频流）→ 判死。竖屏真视频（短剧）不受影响（按编码判定，不按方向）。ProbePixelsAsync 返回值加 noFilm 位；命中跳过手动 15s 重试（海报流重测无意义）。新日志行 `Probe fail nofilm`。
  2. **失败分类冷却矩阵**：线级冷却从一刀切 10 分钟改为按类——死链（源拒发 HTTP）/无正片轨=60min，首帧超时=30min，解析/中断/异常=10min（`_failClass` 类账 + `RecordFail` 统一记账 + `ClassifyFailReason`/`FailCooldownTicksFor` 纯函数）。手动点测始终放行（既有 force 通道不变）。站点级熔断（SiteBreaker）不受影响。
  3. **探测 UA 统一**：新增 `QualityProbe.ChromeUa` 常量；探测 mpv 池化实例原先用空 UA（池清理后未设回），UA 过滤站点会出现「Chrome UA 预检通过、mpv 解码被拒」的可播测不出；现在预检/快车道/mpv 三段与播放端默认同为 Chrome/126，线路自带 UA 头仍优先。
- 验证：编译 0 错 0 警；publish_r56 247 文件；**隔离无头 selftest 130/130**（128+2：r56.cooldown.matrix 分类矩阵断言、r56.cooldown.dict_path 记账路径钩子；publish 与正式版各跑一次）；双 HTML vm.Script 0 异常。
- 正式版同步：四件套 exe `0BACB04A6D5B2529`（未变）/ dll `5B7962745D0F6BBC` / index `384D238FE0C058AB`（APP_BUILD_REVISION=56）/ player `9CD1E6FADC21F9BA`（未变）；LZX、0 pdb、无 flag、快捷方式未动。
- ⚠️ **本轮事故与自纠（如实记）**：第一次同步复用脚本时替换路径笔误（对 r54 版脚本替换了不存在的 r55 关键字，实际源目录仍是 publish_r54），把 r54 产物误同步进正式版约 1 分钟；随后用正确脚本重新同步并复验（正式版自检 130/130 确认为 r56）。教训印证铁律 4：同步脚本必须先核对脚本内源目录再执行。`pre_r56_formal_sync_20270101_210701` 备份里是那次误同步的 r54 四件套。
- 备份：源码改前快照本轮缺失（直接在 r55 已交付态上修改；回滚路径=按本节清单逆向撤销。下轮起恢复「改前先备份」固定动作）。
- 待用户真机验收：刷几部片对比角标出速度与准确率；看日志里 `Probe fail nofilm` / `Probe fail pixel` 比例变化；专项收尾时按第七节口径统计识别率。
- git/GitHub：未提交未推送，攒版本等「出」。

### r57（2027-01-01 晚）：核心效率专项第一批——固定窗口推送 + 预检合并 + 领取缓存序 + 增量重排
> **当前最新版本 = r57（本节，本地版+正式版已同步；未打包未发 GitHub，git 未提交）。**
- 背景与授权：产品路线③「核心效率专项」第一批（用户 21:08 说「继续开工」）。四件全部围绕「同一件事不做第二遍」。
- 改动清单：
  1. **探测推送 450ms 固定窗口（QualityProbe.EnqueueResult）**：原先每来一条结果就 Change(450) 重置——结果连续回填时推送被无限推迟；改为只在「没有已排定的刷新」时排定 450ms 窗口，已排定的刷新准点触发并带走队列里全部结果。前端拿批的节奏从「跟着最慢结果走」变成「最多 450ms 一批」。
  2. **worker 领取不再每次全量排序（ProbeHub）**：排序比较器的全部输入（rank 输入/SlowSite/Priority/NomScore/Seq）都是提交时定死的 → 序只在「加入/重排」时变化。新增脏标记 + 排序快照缓存：Submit/RequeuePending 置脏，worker 从冻结快照按头序原子领取（r51c 的 _inFlight 原子占位与放回保序逻辑原样保留）；排序成本从「每次领取 O(n log n)」降到「每次入队 mutation 一次」。
  3. **预检并入快速通道（RunOne）**：ProbeRealQualityFastAsync/ProbeFastCoreAsync 返回值带首响应 HTTP 状态——非 2xx（>=400）当场按死链记账（失败分类 Death，60min 冷却），同一次请求既试解析又当预检，替代原 r51b 独立 Range 0-0 预检；传输异常仍不误杀（原规则不变）；日志行沿用 `Probe precheck HTTP` 前缀保证与历史日志口径可比。独立 PrecheckHttpAsync 与其 HttpClient 随之退役删除（全仓唯一调用点已并入）。
  4. **探测回填增量重排（AppServices）**：SortSessionCandidatesAndLines 拆出 ComputeCandidateKey/ApplyCandidateOrder 共享件；新增 ResortSessionAfterProbe(session, 受影响站点集)——只有本批碰到的站点重排自己线路并刷新键，其余站点直接用缓存键；探测不改集数 → 共识稳定。接入点：探测批量回填（收 touchedCands 集合，含 SpeedOnly 更新）、单线手测回填、强制重测目标站；全量路径保留在会话构建/漏斗/详情视图等场景并负责刷新全部键缓存。DetailCandidate 增加 R57KeyCache/R57KeyDirty。
- 验证：编译 0 错 0 警；publish_r57 247 文件；**隔离无头 selftest 131/130+1 全过**（新增 r57.incremental_parity：同数据下增量重排与全量重排的站序+站内线路序逐位一致；既有 r17.force 排序断言继续兜住领取序语义）；双 HTML vm.Script 0 异常。
- 正式版同步：执行前先打印核对脚本内源目录（r56 事故教训落实）；四件套 exe `0BACB04A6D5B2529`（未变）/ dll `4387CA48F20025D5` / index `50DE6F1F87453633`（=57）/ player 未变；LZX、0 pdb、无 flag；正式版自检 131/131。
- 备份：源码改前 `C:\dev\backups\pre_r57_eff_20270101_210850`（6 文件+SHA256SUMS）；正式版改前 `pre_r57_formal_sync_20270101_211059`。
- 待用户真机验收：①详情页探测结果陆续到达时界面不再「跳票」（推送节奏稳定 ≤450ms 一批）②探测死链 1-2s 出徽章（合并预检路径）③多站探测时排序变化与之前一致（增量路径有 parity 断言兜底，真机复核观感）④效率数字：下轮读日志对比 `Probe ok/fail` 的 ms 分布与搜索/详情打开耗时。
- git/GitHub：未提交未推送，攒版本等「出」。

### r58（2027-01-01 晚）：播放性能专项第一批——起播复用探测解析（同线同集 3 分钟）
- 背景与授权：产品路线④「播放性能专项」第一批（用户 21:22 说「继续」）。先盘点后动手：路线④的六个场景（首播/续播/拖动/切线/切集/长播）大部分已被 r25~r49 覆盖（盘点结论记入第七节✅段），本轮只动真正缺的一件。
- **改动：起播复用探测解析结果（QualityProbe.ProbeHub + AppServices.ResolveEpisodeAsync）**
  - 探测本来就先解析播放地址（猫源 PlaySiteAsync forProbe / Json / Emby，预算 12s/5s/15s）——用户点播放时这条线往往几秒前刚被探测解析过；新增 `PlayResolveCache`（按 LineKey 存 ResolvedPlay+PlayId+时间戳，有界 240 条裁最旧 60，TTL 180 秒）
  - ResolveEpisodeAsync 在原解析前查缓存：**同线同集（PlayId 完全一致）且未过期 → 直接复用，起播省掉一次完整猫源解析（12~30s）**；不同集/过期/无缓存 → 走原解析路径，行为不变
  - 探测每次成功解析都刷新缓存（探测越活跃、起播越快）；防一次性地址误伤：TTL 短+同集强校验，过期后自动走新鲜解析
  - 日志：命中打 `Play resolve cache hit key=…`（只记键不记片名）
- 现状盘点（✅已覆盖，见第七节）：主播放绝对优先、预览预生成节流、卡顿自动重载带新鲜解析、缓冲参数 120s/512MiB——均已有着落
- 验证：编译 0 错 0 警；publish_r58 247 文件；**隔离无头 selftest 132/132**（新增 r58.playresolve.reuse_guard：同集可复用/跨集拒绝/过期拒绝；publish 与正式版各一次）；双 HTML vm.Script 0 异常
- 正式版同步：脚本源目录先核对后执行；四件套 exe `0BACB04A6D5B2529`（未变）/ dll `0D00D00D64D7C424` / index `1EC6B8857AFFF18E`（=58）/ player 未变；正式版自检 132/132
- 备份：正式版改前 `pre_r58_formal_sync_20270101_212308`（源码改前快照沿用 r57 轮 pre_r57_eff_20270101_210850 之后的增量，本轮改动集中在 QualityProbe/AppRules/AppServices/两处版本号，可按本节清单逆向）
- 待用户真机验收：①详情页开着等角标出来后点播放——起播应明显变快（日志出现 cache hit）②换集播放走正常解析不受影响③长时间播放无异常
- git/GitHub：未提交未推送，攒版本等「出」。

### r59（2027-01-01 晚）：智能选源第一批——播放反馈账本+信任分排序+智能优选按钮
> **当前最新版本 = r59（本节，本地版+正式版已同步；未打包未发 GitHub，git 未提交）。**
- 背景与授权：路线⑤「智能选源」北极星功能第一批。预审三决策点用户拍板「推荐，开工」：中途退出三档口径（<5min 轻负 / 5min~九成 中性 / 完播正样本）、按钮一期就上、反馈键与画质缓存同口径（无片名无地址）。
- **改动 1：播放反馈账本（新文件 PlayFeedback.cs，~200 行）**
  - 线路级（ProbeKey=站点|线路|集摘要，与画质缓存同键）记录 7 类样本：完播+36 / 长看(≥5min)+16 / 短看(<5min)-12 / 卡顿重连-20 / 救援失败-40 / 起播≥20s-8 / 起播≤8s+8
  - 每线保留最近 12 条样本、7 天滑动窗口；信任分=50+样本均值（clamp 0~100），**样本<2 条一律中性 -1（排序按 50 处理）**——防冷启动噪声与单次误伤
  - 落盘 play_feedback.json（v1，脏标记+4s 延迟合并写，与 probe_cache 同模式），重启不丢账；键与值均为摘要数字，隐私红线内
- **改动 2：信任分融入线路排序（AppServices.SortCandLines）**
  - 排序键变为：集数 → 画质 → **信任分（新增）** → 速度 → 稳定序；画质档之间的先后完全不变（画质铁律），信任只在同画质档内决定谁更靠谱
  - r51c 播放失败 30min 硬降权保持原位不动；候选代表线取排序后第一线，repQ 同档不变 → r57 键缓存口径天然兼容（parity 断言继续护航）
- **改动 3：播放事件挂点（MpvPlayerForm，6 处）**
  - 首帧出画（_firstFrameLogged 处）→ 起播耗时样本（≤8s/≥20s 两端记账，中间档不记）
  - EOF（任意路径含跳片尾到尾）→ 完播正样本；换线/换集/关播放器 → 按已看时长收尾（短看/长看）
  - 看门狗触发 → 卡顿样本（记给卡住的线）；救援失败 → 重负样本；卡顿自动重载（fromAutoStall）不结段不重复记起播
- **改动 4：智能优选按钮（北极星显性入口）**
  - 详情页主播放按钮旁「⚡ 智能优选」：忽略历史站点偏好，直接播综合排序第一站第一线（带历史集数与续播秒数）；播放页换线弹窗头部「⚡ 优选」：一键切到当前站排序第一线（已在则提示）
  - 纯组合现有通道（openPlayer/playEp），Bridge 零改动；无反馈数据时按钮=探测最优线，开箱即有用，随播放积累越来越准
- 验证：编译 0 错 0 警；publish_r59；**隔离无头 selftest 136/136**（新增 r59.trust.sample/order/persist/coldstart 四条：样本统计与窗口过期、同档信任优先+跨档画质铁律、落盘往返一致、冷启动中性；publish 与正式版各一次）；双 HTML vm.Script 0 异常
- 正式版同步：查进程（未运行）→ 脚本源目录核对 → 备份 `pre_r59_formal_sync_20270101_213647`；四件套 exe `0BACB04A6D5B2529`（未变）/ dll `B8FE608C6688F737` / index `D4F18AD0BE4FA080`（=59）/ player `733122656C27398C`；正式版自检 136/136
- **发版（2027-01-01 21:54，用户说「出」）**：git 提交推送完成——本地 r54~r59 合并为一个提交（含 app.ico 进仓修复干净 clone 编译、build-patch.ps1 校验修正），远端两个审查修复 commit（cdff0f5/ff6b91b）merge 时以本地口径收束（远端 maxQ 修复意图已被本地 r54 代表线口径彻底覆盖、无效实测标签断言本地 r55 已有同条），合并收尾后推送树与已验证 r59 树逐字节一致（git diff 空）+ publish 自检 136 复确认；GitHub Release latest=r59（notes 涵盖 r53~r59 七轮），资产 MaoyingSetup.exe（207,582,850 字节）/ MaoyingPatch.zip（834,410 字节，version=59），latest 指向核验 ✓、两资产 size 与本地一致 ✓、gh-proxy.cc 镜像下载补丁 md5 一致 ✓；payload 重打（248 条目/0 pdb/flag+hostfxr 在/index 哈希一致）→ 安装器重建 → CLI E2E 全过（ok=true/248 文件/LZX 324→126MB/自动建子目录/四件套哈希一致/装后 selftest 136/临时快捷方式，用户桌面快捷方式未动）→ `D:\桌面\猫影安装包.exe` 已更新为 r59
- 待用户真机验收：①正常看几集后（完播/退出混合）重进详情页看线路顺序是否把靠谱的线排前②详情页点「⚡ 智能优选」应直接起播第一站第一线③播放页换线弹窗点「⚡ 优选」应切到第一线④数据目录出现 play_feedback.json 且播放后增长
- git/GitHub：未提交未推送，攒版本等「出」。

## 附录 A 精简与重构原则（2027-01-01 采纳外部 AI 评估，用户拍板记入；已同步写入 W 全局规则第 9 条）
- 结论：**不做单独的大规模砍代码行动，精简跟随优化批次走**——每优化一个模块，顺带清理该模块历史包袱、合并重复实现、统一业务规则、补回归断言（r54 已按此办理：顺带删了 candMaxEp/candMaxQEff 死函数）。
- 目标口径：合并重复实现 10%~15% 行数；纯清理残留 3%~5%；20%~30% 结构重构谨慎评估；**不做 50% 级重写**。自检/测试代码不砍；历史兼容与异常兜底非必要不动。
- 目标优先级：可测目标（少重复计算/请求/无效排序/无效刷新/缓存有界）优先于行数指标，用日志数字验收。
- **已核实热点（r54 时点实测，批次二/三动手处；数字为当时行号）**：
  - 线路排序三套规则并存：SortCandLines（详情行序，集数优先）与 PickBestLineIndex（默认播放线：第1集可用→集数→全集→画质→网速）口径不同，前端另有 lineSortCmp/lineKeyCmp 镜像——批次二动排序时统一；
  - 探测漏斗多代叠层：SelectAutoProbeIndices（QualityProbe.cs:539，**业务代码零调用、仅自检引用**）、SelectStage2TopNominalIndices（:594，同上）、SelectStage3NormalUnlabeledIndices（:666，同上）、SelectSpreadUnlabeledIndices（:633，仍被内部调用，存活）、SelectFunnelOrder（:433，现役漏斗，AppServices.cs:2314 调用）——**退役前先核对自检断言归属，不能凭名删**；
  - 候选排序 C#/JS 双份镜像（r54 已对齐口径）——改动必须双侧同步+双侧断言；
  - 超时/预算数字散布多处（预检4s/快车道4s/解析12s/慢站5s/手动15s/首帧10s/测速32s 总窗）——批次三集中成单一预算表。
- 数据勘误：外部 AI 引用行数 AppServices 3,881 / QualityProbe 2,503 为 r51b 时点快照；r54 时点实测 3,944 / 2,607。「r47 清扫只减 63 行」未逐字核实（交接文档只记 r47 为瘦身轮，属推测）。

## 附录 B 备份索引（近期；全量历史都在 C:\dev\backups）
- `pre_doc_restructure_20270101_210111`（文档重构前交接文档两份副本）
- `pre_r56_formal_sync_20270101_210701`（内含一次误同步的 r54 四件套，见 r56 小节事故记录）
- `pre_r55_slim_20270101_204811`（r55 砍码前源码）+ `pre_r55_formal_sync_20270101_204859` / `pre_r55_formal_sync_20270101_205555`（正式版 r54 四件套 / r55 首次同步前四件套）
- `pre_r54_repcombo_cacheid_20270101_204129`（r54 改前源码 6 文件）+ `pre_r54_formal_sync_20270101_204425`（正式版 r53 四件套）
- `pre_r53_perf_20270101_005031` / `pre_r53_formal_sync_20270101_010617` / `pre_r52_security_20261231_235009`（r53、r52 改前快照，详见各版本小节）
