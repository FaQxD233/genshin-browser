using System.Windows.Input;

namespace GenshinBrowser.Models;

public sealed class AppSettings
{
    /// <summary>
    /// 1 = WPF <see cref="Key"/> 枚举整型；2 = Win32 虚拟键码（WinUI 侧）。
    /// 与 WinUI 共用 %LocalAppData%\GenshinBrowser\settings.json，读写必须按版本解释热键字段。
    /// </summary>
    public int SchemaVersion { get; set; } = 1;

    public string LastUrl { get; set; } = string.Empty;

    /// <summary>
    /// 上次记下进度的视频页（归一后的网址，见 <see cref="Utils.PlaybackResume"/>），与 <see cref="LastPlaybackSeconds"/> 成对；空表示没有。
    /// 再打开的正是这一页时（启动、浏览器崩溃恢复、页面卡死重新加载）带上 t= 接着放。
    /// </summary>
    public string LastPlaybackUrl { get; set; } = string.Empty;

    /// <summary><see cref="LastPlaybackUrl"/> 上次的播放进度（整秒）。</summary>
    public double LastPlaybackSeconds { get; set; }

    /// <summary>正在从哪个分组里连续播放（分组编号，空 = 没有）：放完接着放分组里的下一个，重启后接着放时也一样。</summary>
    public string PlayingGroupId { get; set; } = string.Empty;

    public WindowMode WindowMode { get; set; } = WindowMode.Free;

    public double WindowLeft { get; set; } = 100;

    public double WindowTop { get; set; } = 100;

    public double WindowWidth { get; set; } = 658;

    public double WindowHeight { get; set; } = 370;

    public double ControlWindowLeft { get; set; } = -1;

    public double ControlWindowTop { get; set; } = -1;

    public bool HasControlWindowPosition { get; set; }

    public double ControlWindowWidth { get; set; } = 640;

    public double ControlWindowHeight { get; set; } = 853;

    public double WindowOpacity { get; set; } = 1.0;

    /// <summary>
    /// WebView2 页面缩放系数，1.0 = 100%。
    /// </summary>
    public double ZoomFactor { get; set; } = 1.0;

    public Key ToggleModeKey { get; set; } = Key.F8;

    public ModifierKeys ToggleModeModifiers { get; set; } = ModifierKeys.None;

    public Key TogglePlaybackKey { get; set; } = Key.K;

    public ModifierKeys TogglePlaybackModifiers { get; set; } = ModifierKeys.None;

    /// <summary>浮窗模式临时隐藏/恢复显示浮窗热键。默认 F7（与 F8 相邻，避开游戏快速读档常占的 F9）。</summary>
    public Key ToggleHideKey { get; set; } = Key.F7;

    public ModifierKeys ToggleHideModifiers { get; set; } = ModifierKeys.None;

    /// <summary>视频倒退 5 秒热键。默认 ;（US 布局 VK_OEM_1；曾用 [，与 B 站切换上下集冲突而更换）。</summary>
    public Key SeekBackwardKey { get; set; } = Key.OemSemicolon;

    public ModifierKeys SeekBackwardModifiers { get; set; } = ModifierKeys.None;

    /// <summary>视频快进 5 秒热键。默认 '（US 布局 VK_OEM_7；曾用 ]，与 B 站切换上下集冲突而更换）。</summary>
    public Key SeekForwardKey { get; set; } = Key.OemQuotes;

    public ModifierKeys SeekForwardModifiers { get; set; } = ModifierKeys.None;

    /// <summary>
    /// 主题：Dark / Light / System。默认 Dark。System 跟随 Windows 应用浅/深色。
    /// </summary>
    public string ThemeMode { get; set; } = "Dark";

    /// <summary>
    /// 界面语言：zh-CN / en-US。默认 zh-CN。
    /// </summary>
    public string Language { get; set; } = "zh-CN";

    /// <summary>
    /// 全局热键生效范围：黑名单外 / 全部应用 / 关闭。默认黑名单外。
    /// </summary>
    public HotkeyScope HotkeyScope { get; set; } = HotkeyScope.Blacklist;

    /// <summary>
    /// 注入的按键（远程控制软件、按键映射工具经 SendInput 等发出的键）是否也触发全局热键。
    /// 默认关：只认键盘上实际按下的键，免得密码管理器自动输入、输入法合成的同名键误触发。
    /// </summary>
    public bool HotkeysAcceptInjectedInput { get; set; }

    /// <summary>
    /// 浮窗模式鼠标穿透：开启后浮窗不接收鼠标，点击落到下层窗口（如游戏）；浏览模式不受影响。默认关闭。
    /// </summary>
    public bool FloatingClickThrough { get; set; }

    /// <summary>
    /// 触屏模式：开启后浮窗固定为鼠标穿透、标题栏常驻并把标题换成倒退 / 播放暂停 / 快进三个按钮（整条标题栏可点，
    /// 视频区穿透）。不改键鼠用的「鼠标穿透」「控制按钮」「隐藏标题栏」，关掉即回到它们。属于本机运行状态，不随配置导出。默认关闭。
    /// </summary>
    public bool TouchMode { get; set; }

    /// <summary>
    /// 浮窗模式自动隐藏标题栏（鼠标移到窗口顶部时出现）。默认开启；关闭后浮窗标题栏常驻。
    /// </summary>
    public bool FloatingAutoHideTitleBar { get; set; } = true;

    /// <summary>
    /// 浮窗标题栏的控制按钮：标题换成倒退 / 播放暂停 / 快进三个按钮。和「鼠标穿透」「隐藏标题栏」各自独立：
    /// 不穿透时直接点；穿透且标题栏常驻时经点击层可点（视频区照旧穿透）；穿透又隐藏标题栏时标题栏唤不出来（按设计）。默认关闭。
    /// </summary>
    public bool FloatingTitleBarControls { get; set; }

    /// <summary>
    /// 是否已展示过「首次进入浮窗」引导 toast。
    /// </summary>
    public bool HasSeenFloatingModeHint { get; set; }

    /// <summary>
    /// 上次执行 WebView2 缓存大小检查的 UTC 时间。用于限制检查频率（每 24 小时一次），
    /// 避免每次启动都递归枚举 WebViewProfile 目录。
    /// 默认 DateTime.MinValue 表示从未检查过，下次启动会执行。
    /// </summary>
    public DateTime LastWebView2CacheCheckUtc { get; set; } = DateTime.MinValue;

    /// <summary>
    /// 是否已尝试过「VK 被当成 Key 枚举 round-trip」的损坏修复（一次性迁移标志）。
    /// 默认 false：旧配置首次加载时尝试一次 RepairKnownHotkeyCorruption 并置 true；
    /// 之后即使用户把热键改成与损坏特征相同的组合（RightCtrl + NumPad1）也不会再被重置。
    /// </summary>
    public bool HotkeyCorruptionRepairAttempted { get; set; }

    /// <summary>视频下载：组件在哪、存到哪、上次选的清晰度等。本机的选择，不随配置导出。</summary>
    public VideoDownloadSettings VideoDownload { get; set; } = new();

    /// <summary>按槽位读热键。落盘仍是上面各自的 Key / Modifiers 字段（WinUI 分支按字段名读写）。</summary>
    public HotkeyBinding GetHotkey(HotkeySlot slot) => slot switch
    {
        HotkeySlot.ToggleMode => new(ToggleModeKey, ToggleModeModifiers),
        HotkeySlot.Playback => new(TogglePlaybackKey, TogglePlaybackModifiers),
        HotkeySlot.Hide => new(ToggleHideKey, ToggleHideModifiers),
        HotkeySlot.SeekBackward => new(SeekBackwardKey, SeekBackwardModifiers),
        HotkeySlot.SeekForward => new(SeekForwardKey, SeekForwardModifiers),
        _ => throw new ArgumentOutOfRangeException(nameof(slot)),
    };

    public void SetHotkey(HotkeySlot slot, HotkeyBinding binding)
    {
        switch (slot)
        {
            case HotkeySlot.ToggleMode:
                (ToggleModeKey, ToggleModeModifiers) = binding;
                break;
            case HotkeySlot.Playback:
                (TogglePlaybackKey, TogglePlaybackModifiers) = binding;
                break;
            case HotkeySlot.Hide:
                (ToggleHideKey, ToggleHideModifiers) = binding;
                break;
            case HotkeySlot.SeekBackward:
                (SeekBackwardKey, SeekBackwardModifiers) = binding;
                break;
            case HotkeySlot.SeekForward:
                (SeekForwardKey, SeekForwardModifiers) = binding;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(slot));
        }
    }
}
