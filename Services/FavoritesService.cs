using GenshinBrowser.Constants;
using GenshinBrowser.Models;

namespace GenshinBrowser.Services;

/// <summary>收藏（favorites.json）：最近收藏在前，最多 <see cref="AppConfig.Data.MaxFavoriteEntries"/> 条。</summary>
public sealed class FavoritesService : UrlEntryStore<FavoriteEntry>
{
    public FavoritesService(string favoritesPath)
        : base(
            favoritesPath,
            AppConfig.Data.MaxFavoriteEntries,
            AppConfig.Data.MaxFavoritesFileSizeBytes,
            AppConfig.Data.FavoritesSaveDebounceMs,
            "favorites")
    {
    }

    /// <summary>
    /// 添加 / 更新收藏（同一网址移到最前）。内存立即生效，写盘防抖合并。
    /// 收藏满了、网址又是新的时不收，返回 <see cref="EntryAddResult.Full"/>：收藏是用户自己挑的，不挤掉最旧的。
    /// </summary>
    public Task<EntryAddResult> AddOrUpdateAsync(string url, string title) => UpsertAsync(url, title, rejectWhenFull: true);

    internal static List<FavoriteEntry> SanitizeEntries(IEnumerable<FavoriteEntry?> loaded) =>
        Sanitize(loaded, AppConfig.Data.MaxFavoriteEntries);
}
