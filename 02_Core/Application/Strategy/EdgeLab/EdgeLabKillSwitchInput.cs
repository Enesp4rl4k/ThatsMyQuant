using ThatsMyQuant.Contracts.Enums;

namespace ThatsMyQuant.Application.Strategy.EdgeLab;

/// <summary>
/// Builds the per-strategy "cycle" return series the kill switch reads from <c>db.Trades</c>.
///
/// One cycle = one POSITION RECORD. Venue-mirrored rows (ExecutionMode LIVE_OKX) of the same
/// position record — same instrument and open time — are collapsed to a single cycle: the row
/// with the latest exit time wins, and the strategy tag is the known (non-"OkxLive") one.
/// Since the 2026-12 mirror fix a record has exactly one row; the collapse additionally keeps the
/// sample honest while old duplicate rows (written before the fix, until the owner runs the
/// cleanup tool) are still in the table. Without it one position counted as 20-29 "cycles".
/// </summary>
public static class EdgeLabKillSwitchInput
{
    public sealed record TradeRow(
        Guid Id,
        string StrategyTag,
        string Symbol,
        TradeSide Side,
        decimal EntryPrice,
        decimal ExitPrice,
        decimal Quantity,
        decimal TotalFeesPaid,
        decimal NetFunding,
        DateTime EntryTime,
        DateTime? ExitTime,
        string ExecutionMode);

    /// <summary>Rows after collapsing duplicates of the same venue position record.</summary>
    public static IReadOnlyList<TradeRow> CollapseToPositions(IEnumerable<TradeRow> rows)
    {
        var result = new List<TradeRow>();
        var okxGroups = new Dictionary<(string Symbol, long EntryTicks), List<TradeRow>>();
        foreach (var r in rows)
        {
            if (string.Equals(r.ExecutionMode, ClosedPositionTradeMapper.LiveExecutionMarker, StringComparison.OrdinalIgnoreCase))
            {
                var key = (r.Symbol, r.EntryTime.Ticks);
                if (!okxGroups.TryGetValue(key, out var list)) okxGroups[key] = list = new List<TradeRow>();
                list.Add(r);
            }
            else
            {
                result.Add(r);
            }
        }

        foreach (var group in okxGroups.Values)
        {
            var keeper = group
                .OrderByDescending(r => r.ExitTime ?? DateTime.MinValue)
                .ThenByDescending(r => IsKnownTag(r.StrategyTag))
                .First();
            if (!IsKnownTag(keeper.StrategyTag))
            {
                var known = group.FirstOrDefault(r => IsKnownTag(r.StrategyTag));
                if (known is not null) keeper = keeper with { StrategyTag = known.StrategyTag };
            }
            result.Add(keeper);
        }

        return result.OrderBy(r => r.EntryTime).ToList();
    }

    /// <summary>Per-strategy fractional per-cycle returns (net of fees, plus funding, over entry notional).</summary>
    public static Dictionary<string, List<decimal>> ReturnsByStrategy(IEnumerable<TradeRow> rows)
    {
        return CollapseToPositions(rows)
            .GroupBy(r => r.StrategyTag)
            .ToDictionary(g => g.Key, g => g.Select(r =>
            {
                var sideMul = r.Side == TradeSide.Buy ? 1m : -1m;
                var gross = sideMul * (r.ExitPrice - r.EntryPrice) * r.Quantity;
                var net = gross - r.TotalFeesPaid + r.NetFunding;
                var notional = r.EntryPrice * r.Quantity;
                return notional > 0m ? net / notional : 0m;
            }).ToList());
    }

    private static bool IsKnownTag(string tag) =>
        !string.IsNullOrWhiteSpace(tag)
        && !string.Equals(tag, ClosedPositionTradeMapper.UnattributedOkxTag, StringComparison.OrdinalIgnoreCase);
}
