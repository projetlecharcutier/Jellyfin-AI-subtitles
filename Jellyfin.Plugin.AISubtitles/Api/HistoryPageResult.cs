using System.Collections.Generic;

namespace Jellyfin.Plugin.AISubtitles.Api;

/// <summary>
/// One page of the AI subtitle history.
/// </summary>
public sealed class HistoryPageResult
{
    /// <summary>
    /// Gets or sets the total number of "-AI" subtitle files found.
    /// </summary>
    public int Total { get; set; }

    /// <summary>
    /// Gets or sets the 1-based page number.
    /// </summary>
    public int Page { get; set; }

    /// <summary>
    /// Gets or sets the page size.
    /// </summary>
    public int PageSize { get; set; }

    /// <summary>
    /// Gets or sets the items of the page.
    /// </summary>
    public IReadOnlyList<HistoryItem> Items { get; set; } = new List<HistoryItem>();
}
