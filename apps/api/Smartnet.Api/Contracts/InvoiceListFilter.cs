using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace Smartnet.Api.Contracts;

/// <summary>
/// The column filters on the invoice list. Every filter that is set applies together (AND); the values
/// inside one filter are alternatives (OR) — two customers means either customer.
/// </summary>
/// <remarks>
/// Bound from the query string beside <see cref="PageRequest"/>, so a filtered page is still a plain GET.
/// A repeated parameter is a list: <c>?customer=C001&amp;customer=C014</c>.
/// </remarks>
public sealed record InvoiceListFilter
{
    /// <summary>Raised on or after this date.</summary>
    public DateOnly? DateFrom { get; init; }

    /// <summary>Raised on or before this date.</summary>
    public DateOnly? DateTo { get; init; }

    /// <summary>Customer codes — the code the invoice carries.</summary>
    public string[]? Customer { get; init; }

    /// <summary>Invoice types, as stored (see the types endpoint for the values in use).</summary>
    public string[]? Type { get; init; }

    /// <summary>
    /// Payment status: <c>paid</c>, <c>unpaid</c>, <c>overdue30</c>, <c>overdue60</c>, <c>overdue90</c>
    /// (unpaid and older than that many days), <c>suspended</c>. Unknown values are ignored.
    /// </summary>
    public string[]? Status { get; init; }

    /// <summary>Invoice total at least this.</summary>
    public decimal? MinTotal { get; init; }

    /// <summary>Invoice total at most this.</summary>
    public decimal? MaxTotal { get; init; }

    /// <summary><c>new</c> (raised in this app) or <c>legacy</c> (adopted from the old system).</summary>
    public string? Origin { get; init; }

    /// <summary>Statuses that are recognised, lower-cased; empty when none apply.</summary>
    [BindNever]
    public HashSet<string> Statuses => (Status ?? [])
        .Select(s => s.Trim().ToLowerInvariant())
        .Where(Known.Contains)
        .ToHashSet(StringComparer.Ordinal);

    /// <summary>True when a filter needs each invoice's figures worked out, which SQL alone cannot do.</summary>
    [BindNever]
    public bool NeedsFigures => Statuses.Count > 0 || MinTotal is not null || MaxTotal is not null;

    private static readonly HashSet<string> Known =
        ["paid", "unpaid", "overdue30", "overdue60", "overdue90", "suspended"];
}
