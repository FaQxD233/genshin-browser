# 计划：审查修复第二批（标题栏播放图标、收藏上限、控制台关闭、关机保存）

> 状态：已实施，本机单测与端到端通过（2026-12-07，见第 4 节），提交 b8b52a5，随 v0.3.15 发布。控制台最小化后的任务栏按钮、真关机 / 重启后的数据待你在真机确认
> 日期：2026-12-07
> 来源：2026-12-07 代码审查，用户选修 1、2、3（关控制台改为最小化到任务栏）、5；4（贴底角空 30px）、6（非 http 新窗口）、钩子线程、功能建议本轮不做
> 流程：确认方案后实施；用户说了再提交、推送并发 v0.3.15（GitHub Actions「CI and Release」，发布说明四条）

---

## 0. 需求边界

| 编号 | 项 | 一句话 |
|------|----|--------|
| 1 | 标题栏播放 / 暂停图标跟实际状态走 | 现在只在本程序切换播放后才变，自动播放、网页里暂停、播完、换视频都不变 |
| 2 | 收藏不再悄悄丢 | 上限 100 → 1000；满了拒绝新收藏并提示，不再挤掉最旧的 |
| 3 | 关控制台 = 最小化到任务栏 | 现在点 ✕ 是藏起来，只能切两次模式找回 |
| 5 | 关机 / 重启 / 注销前保存 | 现在关机时退出前的那次保存不执行，最多丢约 10 秒视频进度和 0.5 秒内的改动 |

不做：浏览记录仍是 200 条、满了丢最旧的（记录本来就是滚动的）；导入配置选「合并」时超过 1000 条仍保留较新的 1000 条（与现在一致，1000 条实际碰不到）。

---

## 1. 方案

### 1.1 标题栏播放图标（1）

- 页面注入脚本（`PageBootstrapScript`）加一段，只在顶层页面跑：在 `document` 上用捕获阶段监听 `play` / `playing` / `pause` / `ended` / `emptied` / `loadstart`，每次按热键脚本同一规则取目标视频（第一个有尺寸的 video，没有就第一个），状态变了才 `chrome.webview.postMessage('gb-playback:playing' 或 'gb-playback:paused')`；新文档一创建就发一次（没视频算暂停），换页后图标回到「播放」。
- 主窗订阅 `CoreWebView2.WebMessageReceived`（随其它浏览器事件一起挂 / 摘）：只认这两个字符串，其它消息忽略（任何网页都能发消息，这里只改一个图标，不做别的）。播放中显示暂停图标，其它显示播放图标。
- SPA 换页（B 站点相关推荐，`SourceChanged` 但不是新文档）时视频元素可能被直接移除、不发事件：在 `SourceChanged` 里经 CDP 不带用户手势读一次当前状态补上（和取样进度同一种方式，不给页面用户激活）。
- 热键 / 按钮切换后照旧当场改图标，事件消息随后确认。

### 1.2 收藏上限（2）

- `MaxFavoriteEntries` 100 → 1000。
- 收藏满了：新网址不收、返回「已满」，主窗状态提示「收藏已满（1000 条），先删掉一些再收藏」（中英文各一条）；已收藏的网址再收藏照旧移到最前。浏览记录走原来的「挤掉最旧」。
  - `UrlEntryStore.UpsertAsync` 加一个参数决定满了是挤掉最旧还是拒绝；`FavoritesService.AddOrUpdateAsync` 返回是否收进去了。
- 文件大小上限跟着放大：现有上限按每条最坏约 60KB 留（8192 字符网址全是 `&` 时 JSON 转义成 6 倍），收藏 6MB → 60MB；导入配置文件上限按「设置 + 浏览记录 + 收藏」之和 24MB → 80MB。实际每条约几百字节，1000 条约 0.3MB，上限只防坏文件。

### 1.3 控制台关闭（3）

- `ControlWindow.OnClosing`（非真退出）：取消录制、记位置，然后最小化，不再 `Hide()`。控制台有主窗作 Owner，但 WPF 在 `ShowInTaskbar=true`（默认）时给它加了 `WS_EX_APPWINDOW`，有自己的任务栏按钮，最小化后点任务栏即可恢复（已查 dotnet/wpf 源码；端到端会核对样式位）。
- 从浮窗切回浏览模式时，控制台若是最小化的就还原（切回浏览就是要用控制台）；F7 恢复、任务栏恢复主窗时不动它。
- 核对最小化 / 还原不会把「用户拖过控制台」标记误置位（否则之后控制台不再跟随主窗）；会的话在最小化 / 还原过程中跳过。

### 1.4 关机前保存（5）

- 关机 / 注销时 WPF 在 `Application.SessionEnding` 之后立刻 `Shutdown()`，窗口的 `Closing` 照样触发但不等异步保存（已查 dotnet/wpf 源码）。主窗订阅 `Application.Current.SessionEnding`（和前台状态跟踪一起挂 / 摘），在里面**同步**保存：
  - 停设置防抖计时器；把窗口位置大小、控制台位置、当前网址、缩放写进内存设置。
  - 设置、收藏、浏览记录、下载记录各写一次，总共最多等 3 秒，再等日志最多 1 秒。
  - 不能在 UI 线程上阻塞等现有的 `FlushAsync`（它要回 UI 线程取下一轮快照，会死锁）：`DebouncedJsonSaver` 加一个当场在调用方线程取快照、写盘不回调用方线程的方法；设置的保存放到线程池里跑。
- 视频进度不再临时读一次（要等浏览器异步返回，关机消息里不能这么等），用最近一次取样（最多旧 10 秒）。
- 之后 WPF 关窗口时 `CleanupAndSaveAsync` 照旧开始，同步部分照常执行。

---

## 2. 测试

- 单测：收藏满了拒绝 / 已有网址仍可更新 / 浏览记录照旧挤掉最旧；新写盘方法在同步等待下能写完；播放状态消息解析；文件上限与条数上限的关系（每条 60KB 预算）；资源键中英一致（现有测试自动覆盖新文案）。
- 端到端（新模式，全新数据目录 `D:\mklink_download\local-genshinbrowser\GenshinBrowser-test-1207`，settings.json 只写 LastUrl，假页面放 `obj/e2e-test/site-titlebar/playback.html`，视频的 play / pause 会发事件）：
  - 图标：打开后自动播放 → 暂停图标；页面自己暂停 → 播放图标；热键切换；SPA 换到没视频的地址 → 播放图标；网页发别的消息不影响。
  - 收藏：填满 1000 条后收藏当前页被拒、提示文案对、最旧的一条还在、条数不变。
  - 控制台：`Close()` 后是最小化、仍可见、带 `WS_EX_APPWINDOW`；还原后位置不变、仍跟随主窗；切浮窗再切回浏览自动还原；录制中关闭会取消录制。
  - 关机保存：改窗口位置、收藏一条后在同一轮里经反射触发 `SessionEnding`，立刻读盘，settings.json 和 favorites.json 已是新值，耗时在 3 秒内。
- Release + `TreatWarningsAsErrors` 编译、`dotnet format --verify-no-changes`。
- 真机要你确认的：控制台最小化后任务栏按钮的样子；真关机 / 重启后上次的页面、窗口位置、视频进度都在。

## 3. 改动文件（预计）

`MainWindow.xaml.cs`、`Windows/ControlWindow.xaml.cs`、`Services/UrlEntryStore.cs`、`Services/FavoritesService.cs`、`Services/HistoryService.cs`、`Services/DownloadsService.cs`、`Services/DebouncedJsonSaver.cs`、`Constants/AppConfig.cs`、`Resources/i18n/Strings.zh-CN.xaml`、`Resources/i18n/Strings.en-US.xaml`、`README.md`、单测若干；端到端在 `obj/e2e-test`（不进 git）。

---

## 4. 实施记录

### 4.1 改动

- 新增 `Models/EntryAddResult.cs`（已加入 / 网址不合法 / 已满）。`UrlEntryStore.UpsertAsync` 加 `rejectWhenFull` 参数并返回结果；`FavoritesService.AddOrUpdateAsync` 返回 `Task<EntryAddResult>`，`HistoryService.AddEntryAsync` 签名不变。
- `AppConfig`：`MaxFavoriteEntries` 1000；新增 `MaxEntryFileBytesPerEntry`（60KB），收藏文件上限 = 1000 × 60KB（约 58.6MB）；浏览记录文件上限保持 12MB（200 条 × 60KB 本来就够）；导入配置上限 80MB。
- `DebouncedJsonSaver.FlushDetachedAsync`、`UrlEntryStore` / `DownloadsService.FlushForSessionEndAsync`、`SettingsService.SaveDetachedAsync`：当场取快照，写盘在线程池里、不回调用方线程。
- `MainWindow`：注入脚本报播放状态、`WebMessageReceived` 只认两条消息、同一文档换地址后 1 秒补读；收藏结果分三种提示；`Application.SessionEnding` 同步保存；切回浏览时还原最小化的控制台。
- `ControlWindow`：关闭改为最小化；从最小化还原后按主窗位置跟随一次（`StateChanged`）；最小化期间不挪位置。
- 文案：中英各加 2 条（收藏已满、页面不能收藏）。README 补收藏上限、控制台关闭、关机保存。

### 4.2 偏差

- 计划外（用户实施后指出）：控制台工具栏的播放键原来固定显示播放图标（2026-10-17 修「播放状态」时定的：那时拿不到视频状态，固定显示暂停会误导）。现在改为和标题栏同一份状态：`IControlBrowser.IsVideoPlaying`，变化时发新加的 `BrowserStateChangeKind.Playback`，控制台 VM 的 `PlaybackGlyph` 跟着刷新；`MainWindow.SetTitleBarPlaybackIcon` 改名 `SetVideoPlaying`。离屏截图工具的 `FakeBrowser` 同步补了这个属性。
- 计划外：收藏网址不合法（`about:blank` 等）时原来也提示「已收藏」，顺带改为提示「这个页面不能收藏」（`EntryAddResult` 本来就要区分）。
- 「用户拖过控制台」的判断改为只看位置：端到端发现最小化期间 WPF 把控制台的 `Width` / `Height` 报成最小化标题条的尺寸（约 159×27），还原时先在原位置报一次移动、宽高还没恢复，按位置 + 大小比会误判为拖动，之后控制台不再跟随主窗。只改大小（从右 / 下边拖）也就不再算「拖过」，大小照常记下。
- `ShowNearBrowserWindow` 在最小化时跳过（宽高不对，给最小化窗口设位置还可能把标题条挪到屏幕上），改由 `StateChanged` 还原后补跟随一次，任务栏还原也适用。

### 4.3 测试

- 单测 181/181（新增 13：收藏满了拒收 / 已有网址照旧更新 / 删一条后能收、不合法网址、浏览记录照旧挤掉最旧、满额最坏文件不超上限、「卡住的 UI 线程」上同步等三种写盘不死锁且不往回投递、播放状态消息 7 种输入）；Release + `TreatWarningsAsErrors` 编译、`dotnet format --verify-no-changes`（主项目与测试项目）通过。
- 端到端 `E2eTest.exe <数据目录> review-1207 obj\e2e-test\site-titlebar` 24/24（全新数据目录，`site-titlebar/playback.html` 为新加的假页面）：图标 9 项（标题栏与控制台工具栏的播放键都核对界面上实际显示的字）、收藏 3 项、控制台 5 项、关机保存 4 项（同一轮里改窗口位置、收藏后触发 `SessionEnding`，4 毫秒写完）。第一次跑控制台还原一项失败，即 4.2「用户拖过」那条，修后通过。
- 回归：resume 15/15、mouse-activation 7/7。titlebar（含经点击层点播放后的图标检查）、keymouse 会移动真光标，app-command 要求真程序没在运行，这次没跑；默认模式（坏收藏文件）也没跑。
- 未覆盖：真关机 / 重启（只能经反射触发 `SessionEnding`，WPF 收到 `WM_QUERYENDSESSION` 后的调用链没走到）；控制台最小化后任务栏按钮的外观（只核对了 `WS_EX_APPWINDOW`）。
