namespace SupermarketErp.Api.Shared;

/// <summary>
/// The page a list endpoint was asked for. A list is paged only when the query carries <c>page</c> or <c>size</c>;
/// without them the endpoint keeps returning the whole (filtered) array, which pickers and older clients rely on.
/// Mirrors <c>com.example.erp.shared.PageParams</c> in the Java backend.
/// </summary>
public sealed record PageParams(int Page, int Size)
{
    public const int DefaultSize = 25;
    public const int MaxSize = 100;

    /// <summary>Null when neither value was sent. Out-of-range values are a 400.</summary>
    public static PageParams? Of(int? page, int? size)
    {
        if (page is null && size is null) return null;
        var resolvedPage = page ?? 1;
        var resolvedSize = size ?? DefaultSize;
        if (resolvedPage < 1) throw new DomainValidationException("page must be 1 or more");
        if (resolvedSize is < 1 or > MaxSize) throw new DomainValidationException($"size must be between 1 and {MaxSize}");
        return new PageParams(resolvedPage, resolvedSize);
    }
}

/// <summary>
/// One page of a list, the same shape for every paged endpoint of both backends: <c>items</c>, <c>page</c> (clamped to
/// the last page), <c>size</c>, <c>totalItems</c>, <c>totalPages</c> (at least 1), and <c>counts</c> / <c>totals</c>,
/// endpoint-specific counters and money totals over the whole list, ignoring filters.
/// </summary>
public sealed record PagedResult<T>(
    IReadOnlyList<T> Items,
    int Page,
    int Size,
    long TotalItems,
    int TotalPages,
    IReadOnlyDictionary<string, long> Counts,
    IReadOnlyDictionary<string, string> Totals);

public static class Paging
{
    private static readonly IReadOnlyDictionary<string, long> NoCounts = new Dictionary<string, long>();
    private static readonly IReadOnlyDictionary<string, string> NoTotals = new Dictionary<string, string>();

    /// <summary>Cuts an already filtered and sorted list into the requested page.</summary>
    public static PagedResult<T> Slice<T>(
        IReadOnlyList<T> rows,
        PageParams paging,
        IReadOnlyDictionary<string, long>? counts = null,
        IReadOnlyDictionary<string, string>? totals = null)
    {
        var totalPages = Math.Max(1, (rows.Count + paging.Size - 1) / paging.Size);
        var page = Math.Min(paging.Page, totalPages);
        var from = Math.Min(rows.Count, (page - 1) * paging.Size);
        var items = rows.Skip(from).Take(paging.Size).ToArray();
        return new PagedResult<T>(items, page, paging.Size, rows.Count, totalPages, counts ?? NoCounts, totals ?? NoTotals);
    }

    /// <summary>The whole filtered list when no page was asked for, otherwise the requested page.</summary>
    public static object Respond<T>(
        IReadOnlyList<T> rows,
        PageParams? paging,
        Func<IReadOnlyDictionary<string, long>>? counts = null,
        Func<IReadOnlyDictionary<string, string>>? totals = null) =>
        paging is null ? rows : Slice(rows, paging, counts?.Invoke(), totals?.Invoke());
}

/// <summary>
/// Search and filter helpers shared by list endpoints, matching the Java <c>TextSearch</c>: trimmed,
/// case-insensitive "contains", accents compared as typed.
/// </summary>
public static class TextSearch
{
    public const int MaxQueryLength = 120;

    /// <summary>The lower-cased search text, or "" when there is none. Longer than 120 characters is a 400.</summary>
    public static string Needle(string? query)
    {
        if (query is null) return string.Empty;
        var trimmed = query.Trim();
        if (trimmed.Length > MaxQueryLength)
            throw new DomainValidationException($"q cannot exceed {MaxQueryLength} characters");
        return trimmed.ToLowerInvariant();
    }

    /// <summary>Whether one of the values contains the needle. An empty needle matches everything.</summary>
    public static bool Matches(string needle, params string?[] values) =>
        needle.Length == 0 || values.Any(value => value is not null && value.ToLowerInvariant().Contains(needle, StringComparison.Ordinal));

    /// <summary>Key for name sorting: lower-cased and compared ordinally, like the Java backend.</summary>
    public static string SortKey(string? value) => value?.ToLowerInvariant() ?? string.Empty;

    /// <summary>
    /// Reads an optional filter: null, blank or "ALL" means no filter, otherwise the upper-cased value, which must be
    /// one of <paramref name="allowed"/> (400 otherwise).
    /// </summary>
    public static string? Filter(string name, string? value, IReadOnlySet<string> allowed)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var normalized = value.Trim().ToUpperInvariant();
        if (normalized == "ALL") return null;
        if (!allowed.Contains(normalized)) throw new DomainValidationException($"Unknown {name}: {value.Trim()}");
        return normalized;
    }
}
