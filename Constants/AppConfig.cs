namespace GenshinBrowser.Constants;

/// <summary>
/// 应用程序配置常量
/// </summary>
public static class AppConfig
{
    /// <summary>
    /// 浏览器相关配置
    /// </summary>
    public static class Browser
    {
        public const string DefaultUrl = "https://search.bilibili.com/all?keyword=%E5%8E%9F%E7%A5%9E%20%E6%94%BB%E7%95%A5";
        public const string SearchUrlTemplate = "https://search.bilibili.com/all?keyword={0}";
    }

    /// <summary>
    /// 数据存储限制
    /// </summary>
    public static class Data
    {
        /// <summary>
        /// 最大历史记录条数。超过此数量的旧记录将被删除，以防止 JSON 文件过大影响启动时间。
        /// </summary>
        public const int MaxHistoryEntries = 200;

        /// <summary>
        /// 最大收藏条数。满了不再收新网址（提示用户先删），不挤掉最旧的：收藏是用户自己挑的。
        /// </summary>
        public const int MaxFavoriteEntries = 1000;

        /// <summary>
        /// 下载列表最大条数。超过此数量时自动移除最旧的已完成项，
        /// 避免长期累积占用内存（进行中的任务不会被自动移除）。
        /// </summary>
        public const int MaxDownloadItems = 50;

        public const int MaxSettingsFileSizeBytes = 256 * 1024;

        /// <summary>
        /// 收藏 / 浏览记录文件上限按每条最坏约 60KB 留：网址最长 8192 字符，全是 &amp;、+ 这类字符时 JSON 转义成 6 倍；
        /// 实际每条几百字节。上限只防坏文件，不能低于条数上限写得出的最大文件，否则满额的正常文件会被当成坏文件改名。
        /// </summary>
        public const int MaxEntryFileBytesPerEntry = 60 * 1024;

        public const int MaxHistoryFileSizeBytes = 12 * 1024 * 1024;

        public const int MaxFavoritesFileSizeBytes = MaxFavoriteEntries * MaxEntryFileBytesPerEntry;

        public const int MaxDownloadsFileSizeBytes = 16 * 1024 * 1024;

        /// <summary>
        /// 分组数量、每个分组的条目数上限。一个分组多半是一个文件夹里的视频。
        /// </summary>
        public const int MaxGroups = 100;

        public const int MaxGroupEntries = 1000;

        public const int MaxGroupNameLength = 60;

        /// <summary>
        /// 分组文件上限：正常的几百 KB，每条几百字节。上限只防坏文件，按 10 万条、每条 2 KB（长中文路径编码后）留。
        /// </summary>
        public const int MaxGroupsFileSizeBytes = 200 * 1024 * 1024;

        public const int GroupsSaveDebounceMs = 500;

        /// <summary>
        /// 导入配置文件的大小上限：设置、浏览记录、收藏、分组四份上限之和（约 271 MB）再留余量；
        /// 超过的不可能是本程序导出的，读入前直接拒绝。
        /// </summary>
        public const int MaxConfigFileSizeBytes = 280 * 1024 * 1024;

        /// <summary>
        /// 日志保留天数。启动时清理超过此天数的旧日志文件。
        /// </summary>
        public const int LogRetentionDays = 14;

        /// <summary>
        /// WebView2 可回收缓存大小阈值。首屏加载后检查，超过此值则静默自动清理
        /// （磁盘缓存 / CacheStorage / Service Worker；不动 LocalStorage 等站点本地数据，
        /// 保留 Cookie、浏览历史、下载记录、自动填充和已保存密码）。
        /// </summary>
        public const long WebView2CacheThresholdBytes = 500L * 1024 * 1024;

        /// <summary>
        /// 历史/收藏标题最大长度。超长标题入库前截断，防止超长字符串占用内存与磁盘。
        /// </summary>
        public const int MaxEntryTitleLength = 200;

        /// <summary>
        /// 历史、收藏和恢复地址允许持久化的最大 URL 长度。
        /// 超限 URL 不入库，避免页面构造超长地址造成内存与配置文件膨胀。
        /// </summary>
        public const int MaxEntryUrlLength = 8192;

        /// <summary>
        /// 历史记录落盘防抖（毫秒）。SPA 连续切页时合并写盘，降低 IO。
        /// </summary>
        public const int HistorySaveDebounceMs = 500;

        /// <summary>
        /// 收藏落盘防抖（毫秒）。连续收藏/取消收藏时合并写盘，避免每次全量重写 JSON。
        /// </summary>
        public const int FavoritesSaveDebounceMs = 500;

        public const int DownloadSaveDebounceMs = 300;
    }

    /// <summary>
    /// 视频下载
    /// </summary>
    public static class Video
    {
        /// <summary>同时下几个；多的排队。</summary>
        public const int MaxParallelDownloads = 2;

        /// <summary>文件名（不含扩展名）最长多少字：路径总长有限，中文标题也够用。</summary>
        public const int MaxFileNameLength = 120;

        /// <summary>每个任务最多留多少字的日志，再多丢掉最早的。</summary>
        public const int MaxLogLength = 200_000;

        /// <summary>自动检查 yt-dlp 更新的间隔。</summary>
        public static readonly TimeSpan UpdateCheckInterval = TimeSpan.FromDays(1);
    }

    /// <summary>
    /// UI 相关配置
    /// </summary>
    public static class Ui
    {
        /// <summary>
        /// 平滑滚动动画时长（毫秒）
        /// </summary>
        public const int SmoothScrollDurationMs = 200;

        /// <summary>
        /// 平滑滚动系数（鼠标滚轮灵敏度）
        /// </summary>
        public const double SmoothScrollFactor = 1.0;

        /// <summary>
        /// 配置保存防抖延迟（毫秒）
        /// </summary>
        public const int SettingsSaveDebounceMs = 500;

        /// <summary>
        /// 主窗移动/缩放后，控制窗尺寸显示与跟随位置的 UI 防抖（毫秒）
        /// </summary>
        public const int WindowBoundsUiDebounceMs = 120;

        /// <summary>
        /// 搜索框过滤防抖（毫秒）。输入停止该时长后才执行列表过滤，避免每敲一键做 O(n) 全量 diff。
        /// </summary>
        public const int SearchDebounceMs = 150;
    }
}
