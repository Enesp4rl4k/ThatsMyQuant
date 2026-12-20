using Microsoft.EntityFrameworkCore;
using ThatsMyQuant.Application.Strategy.EdgeLab;
using ThatsMyQuant.Contracts.Models;
using ThatsMyQuant.Infrastructure.Persistence;

namespace ThatsMyQuant.Infrastructure.Services;

/// <summary>
/// Writes closed positions into <c>db.Trades</c> with ONE row per position record.
/// A position record seen again (OKX updated it: later exit time, more closed size, fees,
/// funding, strategy tag now known) UPDATES its row in place; it never inserts a second row.
///
/// Old-format rows (written before 2026-12 with a content-addressed id that changed on every
/// update) are tolerated, never deleted here: when no row with the new id exists, the newest
/// legacy row of the same venue record (same symbol + open time, ExecutionMode LIVE_OKX) is
/// adopted and updated in place, so the table does not grow further. The remaining old
/// duplicates stay until the owner runs the explicit cleanup tool.
/// </summary>
public static class ClosedTradeMirrorUpserter
{
    public readonly record struct Result(int Inserted, int Updated);

    public static async Task<Result> UpsertAsync(
        QuantDbContext db, IEnumerable<PaperPosition> closed, CancellationToken ct = default)
    {
        // One candidate per position record: the snapshot with the latest exit time wins
        // (prefer a snapshot carrying a real strategy tag on ties). Input objects are not mutated.
        var candidates = closed
            .GroupBy(ClosedPositionTradeMapper.MirrorId)
            .Select(g => (Id: g.Key, Pos: g
                .OrderByDescending(p => p.ExitTime ?? DateTime.MinValue)
                .ThenByDescending(p => IsRealTag(p.StrategyTag))
                .First()))
            .ToList();
        if (candidates.Count == 0) return default;

        var ids = candidates.Select(c => c.Id).ToList();
        var existingById = (await db.Trades.Where(t => ids.Contains(t.Id)).ToListAsync(ct).ConfigureAwait(false))
            .ToDictionary(t => t.Id);

        // Legacy adoption: venue rows whose old id differs from the new one.
        var missing = candidates
            .Where(c => !existingById.ContainsKey(c.Id) && ClosedPositionTradeMapper.IsOkxMirror(c.Pos))
            .ToList();
        var legacyByRecord = new Dictionary<(string, long), Trade>();
        if (missing.Count > 0)
        {
            var symbols = missing.Select(m => m.Pos.Symbol).Distinct().ToList();
            var minEntry = missing.Min(m => m.Pos.EntryTime).AddMinutes(-1);
            var maxEntry = missing.Max(m => m.Pos.EntryTime).AddMinutes(1);
            var legacyRows = await db.Trades
                .Where(t => t.ExecutionMode == ClosedPositionTradeMapper.LiveExecutionMarker
                            && symbols.Contains(t.Symbol)
                            && t.EntryTime >= minEntry && t.EntryTime <= maxEntry)
                .ToListAsync(ct).ConfigureAwait(false);
            foreach (var grp in legacyRows.GroupBy(t => (t.Symbol, t.EntryTime.Ticks)))
                legacyByRecord[grp.Key] = grp.OrderByDescending(t => t.ExitTime ?? DateTime.MinValue).First();
        }

        int inserted = 0, updated = 0;
        foreach (var (id, pos) in candidates)
        {
            if (existingById.TryGetValue(id, out var row))
            {
                ClosedPositionTradeMapper.ApplyUpdate(row, pos);
                updated++;
            }
            else if (ClosedPositionTradeMapper.IsOkxMirror(pos)
                     && legacyByRecord.TryGetValue((pos.Symbol, pos.EntryTime.Ticks), out var legacy))
            {
                ClosedPositionTradeMapper.ApplyUpdate(legacy, pos);
                updated++;
            }
            else
            {
                db.Trades.Add(ClosedPositionTradeMapper.MapToTrade(id, pos));
                inserted++;
            }
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return new Result(inserted, updated);
    }

    private static bool IsRealTag(string? tag) =>
        !string.IsNullOrWhiteSpace(tag)
        && !string.Equals(tag, ClosedPositionTradeMapper.UnattributedOkxTag, StringComparison.OrdinalIgnoreCase);
}
