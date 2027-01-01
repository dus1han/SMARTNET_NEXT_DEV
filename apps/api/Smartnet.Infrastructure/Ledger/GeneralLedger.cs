using Microsoft.EntityFrameworkCore;
using Smartnet.Domain.Ledger;
using Smartnet.Infrastructure.Persistence;

namespace Smartnet.Infrastructure.Ledger;

/// <inheritdoc cref="IGeneralLedger"/>
public sealed class GeneralLedger : IGeneralLedger
{
    private readonly SmartnetDbContext _db;

    public GeneralLedger(SmartnetDbContext db) => _db = db;

    public async Task<bool> PostAsync(GlPosting posting, CancellationToken cancellationToken = default)
    {
        // Idempotent — one event posts exactly once (the unique index on (source_type, source_id) backs this).
        var alreadyPosted = await _db.GlEntries
            .AnyAsync(e => e.SourceType == posting.SourceType && e.SourceId == posting.SourceId, cancellationToken)
            .ConfigureAwait(false);
        if (alreadyPosted)
        {
            return false;
        }

        // Drop empty lines (e.g. a zero VAT line), then require the entry to balance.
        var lines = posting.Lines.Where(l => l.Debit != 0m || l.Credit != 0m).ToList();
        if (lines.Count == 0)
        {
            return false;
        }

        var debits = lines.Sum(l => l.Debit);
        var credits = lines.Sum(l => l.Credit);
        if (debits != credits)
        {
            throw new InvalidOperationException(
                $"GL posting for {posting.SourceType} {posting.SourceId} does not balance: debits {debits:0.00} ≠ credits {credits:0.00}.");
        }

        var entry = new GlEntry
        {
            CompanyId = posting.CompanyId,
            Date = posting.Date,
            SourceType = posting.SourceType,
            SourceId = posting.SourceId,
            Description = posting.Description,
        };

        foreach (var line in lines)
        {
            var accountId = await ResolveAccountAsync(posting.CompanyId, line, cancellationToken).ConfigureAwait(false);
            entry.Lines.Add(new GlLine { AccountId = accountId, Debit = line.Debit, Credit = line.Credit });
        }

        _db.GlEntries.Add(entry);
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> PostDifferenceAsync(
        GlPosting target,
        IReadOnlyCollection<long> alreadyPosted,
        CancellationToken cancellationToken = default)
    {
        var held = await (
            from l in _db.GlLines
            join a in _db.GlAccounts on l.AccountId equals a.Id
            where l.GlEntryId != null && alreadyPosted.Contains(l.GlEntryId.Value)
            group new { l.Debit, l.Credit } by new { a.Code, a.Name, a.Type, a.IsCashOrBank } into g
            select new { g.Key.Code, g.Key.Name, g.Key.Type, g.Key.IsCashOrBank, Net = g.Sum(x => x.Debit - x.Credit) })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        // What is held, turned round, beside what is wanted; each account then nets to its difference.
        var lines = held
            .Select(h => new GlPostingLine(h.Code, h.Name, h.Type, h.IsCashOrBank, 0m, h.Net))
            .Concat(target.Lines)
            .GroupBy(l => l.AccountCode, StringComparer.Ordinal)
            .Select(g => (Line: g.First(), Net: g.Sum(l => l.Debit - l.Credit)))
            .Select(x => x.Line with { Debit = Math.Max(x.Net, 0m), Credit = Math.Max(-x.Net, 0m) })
            .ToList();

        return await PostAsync(target with { Lines = lines }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Resolves an account by (company, code), creating it from the line's name/type if it does not exist yet.</summary>
    private async Task<long> ResolveAccountAsync(long companyId, GlPostingLine line, CancellationToken cancellationToken)
    {
        var existing = await _db.GlAccounts
            .Where(a => a.CompanyId == companyId && a.Code == line.AccountCode)
            .Select(a => (long?)a.Id)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (existing is { } id)
        {
            return id;
        }

        var account = new GlAccount
        {
            CompanyId = companyId,
            Code = line.AccountCode,
            Name = line.AccountName,
            Type = line.Type,
            IsCashOrBank = line.IsCashOrBank,
        };
        _db.GlAccounts.Add(account);
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return account.Id;
    }
}
