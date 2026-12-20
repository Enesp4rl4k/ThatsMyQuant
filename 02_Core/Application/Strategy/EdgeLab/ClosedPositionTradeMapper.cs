using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ThatsMyQuant.Contracts.Enums;
using ThatsMyQuant.Contracts.Models;

namespace ThatsMyQuant.Application.Strategy.EdgeLab;

/// <summary>
/// Pure mapping from a closed <see cref="PaperPosition"/> to a persisted <see cref="Trade"/>
/// row, used by the worker's closed-position → db.Trades bridge (2026-06-12 ledger-drift fix).
///
/// Kept side-effect-free and in the Application layer (mirrors the
/// <see cref="EdgeLabAltShortCapEvaluator"/> convention) so the invariants can be unit-tested
/// without a DbContext or hosted-service host:
///   1. <see cref="MirrorId"/> identifies the POSITION RECORD (for OKX mirrors: instrument +
///      exchange posId + open time), not its current values → the same record arriving again
///      updates one row in place instead of inserting another (2026-12-21 duplicate-rows fix).
///   2. <see cref="MapToTrade"/> chooses fields so the consumers' price-based PnL
///      (sideMul·(exit−entry)·qty − fees + funding) reproduces the position's realized net.
/// </summary>
public static class ClosedPositionTradeMapper
{
    /// <summary>ExecutionMode sentinel that <c>DbToPortfolioSyncHostedService.OkxMirrorMarker</c>
    /// stamps on positions hydrated from OKX. Mirrored here (Application can't reference the
    /// worker exe) — must stay in sync with that constant.</summary>
    public const string LiveExecutionMarker = "LIVE_OKX";

    /// <summary>ExecutionSource stamped on Trade rows mirrored from paper-only closes.</summary>
    public const string PaperMirrorSource = "PAPER_MIRROR";

    /// <summary>Strategy tag given to OKX closes whose originating strategy is not (yet) known.
    /// The tag may later be refined in place once attribution is found.</summary>
    public const string UnattributedOkxTag = "OkxLive";

    /// <summary>True for positions mirrored from the venue (OKX positions-history).</summary>
    public static bool IsOkxMirror(PaperPosition p) =>
        string.Equals(p.ExecutionMode, LiveExecutionMarker, StringComparison.OrdinalIgnoreCase);

    /// <summary>Deterministic id of the position RECORD behind a close.
    /// <para>OKX mirrors: key = instrument + posId + open time (cTime). These are the fields of
    /// an OKX positions-history record that do not change when OKX updates the record (exit
    /// time/price, closed size, fees, PnL do). Strategy tag is deliberately NOT part of the key
    /// (attribution is resolved after the first sighting). Without a posId the key degrades to
    /// instrument + open time.</para>
    /// <para>Paper/other closes are immutable once closed, so they keep the original
    /// content-addressed key.</para></summary>
    public static Guid MirrorId(PaperPosition p)
    {
        string key;
        if (IsOkxMirror(p))
        {
            key = string.Join("|",
                "okx",
                p.Symbol,
                p.ExchangePositionId ?? string.Empty,
                p.EntryTime.Ticks.ToString(CultureInfo.InvariantCulture));
        }
        else
        {
            key = string.Join("|",
                p.StrategyTag,
                p.Symbol,
                p.EntryTime.Ticks.ToString(CultureInfo.InvariantCulture),
                (p.ExitTime?.Ticks ?? 0L).ToString(CultureInfo.InvariantCulture),
                p.Quantity.ToString(CultureInfo.InvariantCulture));
        }
        var hash = MD5.HashData(Encoding.UTF8.GetBytes(key));
        return new Guid(hash);
    }

    /// <summary>Overwrite the mutable values of an existing mirrored row with the latest
    /// snapshot of the same position record. Id and SignalId are kept. A real strategy tag is
    /// never replaced by the "unattributed" tag; an unattributed row takes a real tag once known.</summary>
    public static void ApplyUpdate(Trade existing, PaperPosition p)
    {
        var fresh = MapToTrade(existing.Id, p);
        existing.EntryPrice = fresh.EntryPrice;
        existing.ExitPrice = fresh.ExitPrice;
        existing.AverageExitPrice = fresh.AverageExitPrice;
        existing.Quantity = fresh.Quantity;
        existing.RequestedQuantity = fresh.RequestedQuantity;
        existing.FilledQuantity = fresh.FilledQuantity;
        existing.ClosedQuantity = fresh.ClosedQuantity;
        existing.TotalFeesPaid = fresh.TotalFeesPaid;
        existing.NetFunding = fresh.NetFunding;
        existing.ExitTime = fresh.ExitTime;
        existing.LastUpdatedTime = fresh.LastUpdatedTime;
        existing.ExitReason = fresh.ExitReason;
        existing.Side = fresh.Side;
        var newTagIsReal = !string.IsNullOrWhiteSpace(p.StrategyTag)
                           && !string.Equals(p.StrategyTag, UnattributedOkxTag, StringComparison.OrdinalIgnoreCase);
        var oldTagIsReal = !string.IsNullOrWhiteSpace(existing.StrategyTag)
                           && !string.Equals(existing.StrategyTag, UnattributedOkxTag, StringComparison.OrdinalIgnoreCase);
        if (newTagIsReal && !oldTagIsReal) existing.StrategyTag = p.StrategyTag;
    }

    /// <summary>Map a closed <see cref="PaperPosition"/> onto a <see cref="Trade"/> row.</summary>
    public static Trade MapToTrade(Guid id, PaperPosition p)
    {
        var isLive = string.Equals(p.ExecutionMode, LiveExecutionMarker, StringComparison.OrdinalIgnoreCase);
        var exitPrice = p.CurrentPrice;
        var fee = p.RealFeePaid ?? 0m;
        // Prefer the venue's own realizedPnl (= pnl + fee + fundingFee on OKX) when the mirror
        // carries one: back-solve the effective exit price so the consumers' price-based net
        // (sideMul·(exit−entry)·qty − fees + funding) reproduces it exactly. The difference to
        // the raw average close price is rounding / fee-basis noise.
        if (isLive && p.ExchangePositionId is not null && p.RealizedPnL != 0m
            && p.Quantity > 0m && p.EntryPrice > 0m)
        {
            var sideMul = p.Side == TradeSide.Buy ? 1m : -1m;
            var gross = p.RealizedPnL + fee - p.NetFunding;
            var implied = p.EntryPrice + sideMul * gross / p.Quantity;
            if (implied > 0m) exitPrice = implied;
        }
        return new Trade
        {
            Id = id,
            // db.Trades has a UNIQUE constraint on SignalId. Paper-only closes carry no
            // originating signal (p.SignalId == null) — mapping them all to Guid.Empty made
            // the 2nd such mirror insert throw "UNIQUE constraint failed: Trades.SignalId",
            // failing the whole tick (observed every 5 min, 2026-06). Fall back to the
            // content-addressed MirrorId, which is unique per close and deterministic, so the
            // UNIQUE invariant holds and re-mirroring stays idempotent. A real, non-empty
            // SignalId is preserved (keeps Trade→Signal linkage for the live-path closes).
            SignalId = p.SignalId is { } sid && sid != Guid.Empty ? sid : id,
            Symbol = p.Symbol,
            Side = p.Side,
            EntryPrice = p.EntryPrice,
            ExitPrice = exitPrice,
            AverageExitPrice = exitPrice,
            Quantity = p.Quantity,
            RequestedQuantity = p.Quantity,
            FilledQuantity = p.Quantity,
            ClosedQuantity = p.Quantity,
            Status = TradeStatus.Executed,
            LifecycleStatus = TradeLifecycleStatus.Closed,
            StrategyTag = p.StrategyTag,
            RegimeTag = p.RegimeTag,
            ExitPolicyTag = p.ExitPolicyTag,
            ExecutionMode = p.ExecutionMode,
            PromotionStage = p.PromotionStage,
            TotalFeesPaid = fee,
            NetFunding = p.NetFunding,
            Leverage = p.Leverage,
            MarginMode = p.MarginMode,
            ExitReason = p.ExitReason,
            BarsHeld = p.BarsHeld,
            MaxHoldingBars = p.MaxHoldingBars,
            ExecutionSource = isLive ? "LIVE" : PaperMirrorSource,
            EntryTime = p.EntryTime,
            SubmittedTime = p.EntryTime,
            ExitTime = p.ExitTime,
            LastUpdatedTime = p.ExitTime,
        };
    }
}
