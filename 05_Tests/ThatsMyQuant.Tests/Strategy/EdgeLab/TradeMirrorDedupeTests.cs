using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ThatsMyQuant.Application.Strategy.EdgeLab;
using ThatsMyQuant.Contracts.Enums;
using ThatsMyQuant.Contracts.Models;
using ThatsMyQuant.Infrastructure.Persistence;
using ThatsMyQuant.Infrastructure.Services;
using Xunit;

namespace ThatsMyQuant.Tests.Strategy.EdgeLab;

/// <summary>
/// 2026-12-21 duplicate-rows fix: one OKX position record = one Trades row, however many times
/// OKX updates it; funding/realizedPnl are recorded; the kill switch counts one cycle per
/// position; the one-off dedupe tool is dry-run by default and backs up before applying.
/// </summary>
public class TradeMirrorDedupeTests : IDisposable
{
    private static readonly DateTime Open1 = new(2026, 12, 18, 3, 0, 0, DateTimeKind.Utc);
    private readonly string _dir = Path.Combine(AppContext.BaseDirectory, "tmq-dedupe-" + Guid.NewGuid().ToString("N"));

    public TradeMirrorDedupeTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort, inside test bin only */ }
    }

    private static PaperPosition Okx(string posId, DateTime open, DateTime exit, decimal qty, decimal exitPx,
        string tag = ClosedPositionTradeMapper.UnattributedOkxTag, decimal fee = 1m, decimal funding = 0m,
        decimal realized = 0m, string symbol = "ETHUSDT") => new()
    {
        Symbol = symbol,
        Side = TradeSide.Sell,
        EntryPrice = 3000m,
        CurrentPrice = exitPx,
        Quantity = qty,
        EntryTime = open,
        ExitTime = exit,
        StrategyTag = tag,
        ExecutionMode = ClosedPositionTradeMapper.LiveExecutionMarker,
        PromotionStage = "Live",
        RealFeePaid = fee,
        NetFunding = funding,
        RealizedPnL = realized,
        ExchangePositionId = posId,
    };

    private static (SqliteConnection, Func<QuantDbContext>) NewDb()
    {
        var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        var opts = new DbContextOptionsBuilder<QuantDbContext>().UseSqlite(conn).Options;
        using (var db = new QuantDbContext(opts)) db.Database.EnsureCreated();
        return (conn, () => new QuantDbContext(opts));
    }

    // ── identity ────────────────────────────────────────────────────────────

    [Fact]
    public void MirrorId_OkxRecord_IgnoresMutableFields()
    {
        var a = Okx("p1", Open1, Open1.AddHours(1), 1m, 2900m, tag: "x");
        var b = Okx("p1", Open1, Open1.AddHours(9), 5m, 2800m, tag: ClosedPositionTradeMapper.UnattributedOkxTag, fee: 7m);
        ClosedPositionTradeMapper.MirrorId(a).Should().Be(ClosedPositionTradeMapper.MirrorId(b));
        ClosedPositionTradeMapper.MirrorId(a).Should().NotBe(ClosedPositionTradeMapper.MirrorId(Okx("p2", Open1, Open1, 1m, 1m)));
        ClosedPositionTradeMapper.MirrorId(a).Should().NotBe(ClosedPositionTradeMapper.MirrorId(Okx("p1", Open1.AddDays(2), Open1, 1m, 1m)));
    }

    [Fact]
    public async Task SameRecord_UpdatedThreeTimes_IsOneRow_WithLatestValues()
    {
        var (conn, factory) = NewDb();
        using var _ = conn;
        // partial close, then more closes of the SAME record (exit time/qty/price/fee change)
        foreach (var (h, qty, px, fee) in new[] { (1, 0.2m, 2950m, 1m), (2, 0.5m, 2900m, 2m), (3, 1.0m, 2850m, 3m) })
        {
            using var db = factory();   // fresh context each tick = also a "restart"
            await ClosedTradeMirrorUpserter.UpsertAsync(db, new[] { Okx("p1", Open1, Open1.AddHours(h), qty, px, fee: fee) });
        }

        using var check = factory();
        var rows = await check.Trades.ToListAsync();
        rows.Should().ContainSingle();
        rows[0].Quantity.Should().Be(1.0m);
        rows[0].ExitPrice.Should().Be(2850m);
        rows[0].TotalFeesPaid.Should().Be(3m);
        rows[0].ExitTime.Should().Be(Open1.AddHours(3));
    }

    [Fact]
    public async Task OkxLiveRow_ThenTaggedRow_OfSameClose_AreOneRow_AndTagIsRefined_NeverRegressed()
    {
        var (conn, factory) = NewDb();
        using var _ = conn;
        var exit = Open1.AddHours(5);
        using (var db = factory()) await ClosedTradeMirrorUpserter.UpsertAsync(db, new[] { Okx("p1", Open1, exit, 1m, 2900m) });
        using (var db = factory()) await ClosedTradeMirrorUpserter.UpsertAsync(db, new[] { Okx("p1", Open1, exit, 1m, 2900m, tag: "eth_breakout_1h_long") });
        using (var db = factory()) await ClosedTradeMirrorUpserter.UpsertAsync(db, new[] { Okx("p1", Open1, exit, 1m, 2900m) }); // attribution lost again

        using var check = factory();
        var row = (await check.Trades.ToListAsync()).Should().ContainSingle().Subject;
        row.StrategyTag.Should().Be("eth_breakout_1h_long");
    }

    [Fact]
    public async Task NewPositionOnSameInstrument_IsANewRow()
    {
        var (conn, factory) = NewDb();
        using var _ = conn;
        using var db = factory();
        await ClosedTradeMirrorUpserter.UpsertAsync(db, new[]
        {
            Okx("p1", Open1, Open1.AddHours(2), 1m, 2900m),
            Okx("p2", Open1.AddDays(1), Open1.AddDays(1).AddHours(2), 1m, 2900m),
        });
        (await db.Trades.CountAsync()).Should().Be(2);
        // seeing both again changes nothing
        var r = await ClosedTradeMirrorUpserter.UpsertAsync(db, new[]
        {
            Okx("p1", Open1, Open1.AddHours(2), 1m, 2900m),
            Okx("p2", Open1.AddDays(1), Open1.AddDays(1).AddHours(2), 1m, 2900m),
        });
        r.Inserted.Should().Be(0);
        (await db.Trades.CountAsync()).Should().Be(2);
    }

    // ── funding / realizedPnl ───────────────────────────────────────────────

    [Fact]
    public void Funding_IsRecorded_AndConsumerNetReproducesOkxRealizedPnl()
    {
        // short 1 ETH from 3000, avg close 2900 → price gross +100; fee 2; funding paid -0.8;
        // OKX realizedPnl = 100 - 2 - 0.8 = 97.2 ... but OKX's own figure differs slightly: 97.0.
        var pos = Okx("p1", Open1, Open1.AddHours(4), 1m, 2900m, fee: 2m, funding: -0.8m, realized: 97.0m);
        var t = ClosedPositionTradeMapper.MapToTrade(ClosedPositionTradeMapper.MirrorId(pos), pos);

        t.NetFunding.Should().Be(-0.8m);
        t.TotalFeesPaid.Should().Be(2m);
        var gross = -1m * (t.ExitPrice - t.EntryPrice) * t.Quantity;
        (gross - t.TotalFeesPaid + t.NetFunding).Should().BeApproximately(97.0m, 0.0001m);
    }

    [Fact]
    public void NoRealizedPnl_FromVenue_KeepsRawAverageClosePrice()
    {
        var pos = Okx("p1", Open1, Open1.AddHours(4), 1m, 2900m, realized: 0m);
        ClosedPositionTradeMapper.MapToTrade(Guid.NewGuid(), pos).ExitPrice.Should().Be(2900m);
    }

    // ── old-format rows present ─────────────────────────────────────────────

    [Fact]
    public async Task LegacyDuplicateRows_DoNotCrash_AndAreNotReDuplicated_NorDeleted()
    {
        var (conn, factory) = NewDb();
        using var _ = conn;
        using (var db = factory())
        {
            // 3 old-format rows of the same OKX record (random old ids, differing exit times)
            for (var h = 1; h <= 3; h++)
            {
                var old = Okx(null!, Open1, Open1.AddHours(h), 0.5m * h, 2900m);
                old.ExchangePositionId = null;
                db.Trades.Add(ClosedPositionTradeMapper.MapToTrade(Guid.NewGuid(), old));
            }
            await db.SaveChangesAsync();
        }

        for (var tick = 0; tick < 3; tick++)
        {
            using var db = factory();
            var r = await ClosedTradeMirrorUpserter.UpsertAsync(db,
                new[] { Okx("p1", Open1, Open1.AddHours(4), 2m, 2800m, tag: "eth_breakout_1h_long") });
            r.Inserted.Should().Be(0);
        }

        using var check = factory();
        var rows = await check.Trades.OrderBy(t => t.ExitTime).ToListAsync();
        rows.Should().HaveCount(3, "old duplicates stay until the owner runs the cleanup tool");
        rows[^1].ExitTime.Should().Be(Open1.AddHours(4));   // newest legacy row adopted + updated
        rows[^1].StrategyTag.Should().Be("eth_breakout_1h_long");
    }

    // ── kill switch input ───────────────────────────────────────────────────

    private static EdgeLabKillSwitchInput.TradeRow Row(string tag, string sym, DateTime entry, DateTime exit, decimal exitPx,
        string mode = ClosedPositionTradeMapper.LiveExecutionMarker) =>
        new(Guid.NewGuid(), tag, sym, TradeSide.Buy, 100m, exitPx, 1m, 0m, 0m, entry, exit, mode);

    [Fact]
    public void KillSwitch_TwentyRowsOfOnePosition_IsOneCycle_InsufficientSample()
    {
        var rows = Enumerable.Range(1, 20)
            .Select(h => Row("eth_breakout_1h_long", "ETHUSDT", Open1, Open1.AddHours(h), 100m - h))   // looks like 20 losing cycles
            .ToList();

        var returns = EdgeLabKillSwitchInput.ReturnsByStrategy(rows);
        returns["eth_breakout_1h_long"].Should().HaveCount(1);
        returns["eth_breakout_1h_long"][0].Should().BeApproximately(-0.20m, 0.0001m, "latest snapshot of the record wins");

        var d = EdgeLabKillSwitch.Resolve(returns["eth_breakout_1h_long"], 61, -0.3, -1.0);
        d.Multiplier.Should().Be(EdgeLabKillSwitch.FullKellyMultiplier);
        d.Reason.Should().Contain("insufficient sample");
    }

    [Fact]
    public void KillSwitch_OkxLiveTwin_CollapsesIntoTaggedRow()
    {
        var rows = new[]
        {
            Row("OkxLive", "BTCUSDT", Open1, Open1.AddHours(2), 101m),
            Row("t50e2_btc", "BTCUSDT", Open1, Open1.AddHours(2), 101m),
        };
        var r = EdgeLabKillSwitchInput.ReturnsByStrategy(rows);
        r.Should().ContainKey("t50e2_btc").And.NotContainKey("OkxLive");
        r["t50e2_btc"].Should().ContainSingle();
    }

    [Fact]
    public void KillSwitch_TenDistinctLosingPositions_StillTriggers()
    {
        // thresholds unchanged: 10 genuinely separate losing positions do count as 10 cycles
        var rows = Enumerable.Range(0, 10)
            .Select(i => Row("s", "ETHUSDT", Open1.AddDays(i), Open1.AddDays(i).AddHours(3), 95m - (i % 3)))
            .ToList();
        var returns = EdgeLabKillSwitchInput.ReturnsByStrategy(rows)["s"];
        returns.Should().HaveCount(10);
        EdgeLabKillSwitch.Resolve(returns, 61, -0.3, -1.0).NCycles.Should().Be(10);
    }

    [Fact]
    public void KillSwitch_PaperRowsSameSymbolAndEntry_AreNotCollapsed()
    {
        var rows = new[]
        {
            Row("a", "ETHUSDT", Open1, Open1.AddHours(2), 101m, mode: "PAPER"),
            Row("b", "ETHUSDT", Open1, Open1.AddHours(2), 101m, mode: "PAPER"),
        };
        EdgeLabKillSwitchInput.ReturnsByStrategy(rows).Should().HaveCount(2);
    }

    // ── one-off cleanup tool ────────────────────────────────────────────────

    private string MakeFixtureDb()
    {
        var path = Path.Combine(_dir, "fixture.db");
        var opts = new DbContextOptionsBuilder<QuantDbContext>().UseSqlite($"Data Source={path};Pooling=False").Options;
        using var db = new QuantDbContext(opts);
        db.Database.EnsureCreated();
        // record A: 4 old rows (3 untagged + 1 tagged twin), record B: 2 rows, record C: 1 row, one paper row
        for (var h = 1; h <= 3; h++)
            db.Trades.Add(ClosedPositionTradeMapper.MapToTrade(Guid.NewGuid(), Okx("a", Open1, Open1.AddHours(h), 1m, 2900m - h * 10)));
        db.Trades.Add(ClosedPositionTradeMapper.MapToTrade(Guid.NewGuid(), Okx("a", Open1, Open1.AddHours(2), 1m, 2880m, tag: "eth_breakout_1h_long")));
        var b = Open1.AddDays(1);
        db.Trades.Add(ClosedPositionTradeMapper.MapToTrade(Guid.NewGuid(), Okx("b", b, b.AddHours(1), 1m, 2990m, symbol: "BTCUSDT", tag: "t50e2_btc")));
        db.Trades.Add(ClosedPositionTradeMapper.MapToTrade(Guid.NewGuid(), Okx("b", b, b.AddHours(2), 1m, 2980m, symbol: "BTCUSDT", tag: "t50e2_btc")));
        db.Trades.Add(ClosedPositionTradeMapper.MapToTrade(Guid.NewGuid(), Okx("c", b.AddDays(1), b.AddDays(1).AddHours(1), 1m, 2950m, symbol: "ADAUSDT")));
        var paper = Okx("z", b, b.AddHours(1), 1m, 2990m, tag: "paper_x"); paper.ExecutionMode = "PAPER"; paper.ExchangePositionId = null;
        db.Trades.Add(ClosedPositionTradeMapper.MapToTrade(Guid.NewGuid(), paper));
        db.SaveChanges();
        return path;
    }

    private static int CountRows(string path)
    {
        using var c = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT COUNT(*) FROM Trades";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    [Fact]
    public void Deduper_DryRun_ReportsAndChangesNothing()
    {
        var path = MakeFixtureDb();
        var before = File.ReadAllBytes(path);

        var sw = new StringWriter();
        var code = TradeMirrorDeduper.RunCli(new[] { "dedupe-trades", path }, sw);

        code.Should().Be(0);
        File.ReadAllBytes(path).Should().Equal(before, "dry run must not touch the file");
        Directory.GetFiles(_dir, "*.bak-*").Should().BeEmpty();
        sw.ToString().Should().Contain("DRY RUN").And.Contain("Rows to delete: 4");

        var r = TradeMirrorDeduper.Analyze(path);
        r.Before.Rows.Should().Be(7);        // 7 LIVE_OKX rows (paper row excluded)
        r.After.Rows.Should().Be(3);         // records a, b, c
        r.PositionRecords.Should().Be(3);
        r.RowsToDelete.Should().HaveCount(4);
        r.Before.Gross.Should().NotBe(r.After.Gross);
    }

    [Fact]
    public void Deduper_Apply_BacksUpFirst_ThenKeepsOneRowPerRecord()
    {
        var path = MakeFixtureDb();

        var (report, backup) = TradeMirrorDeduper.Apply(path, new DateTime(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc));

        File.Exists(backup).Should().BeTrue();
        backup.Should().Contain("bak-20261221T100000Z");
        CountRows(backup).Should().Be(8, "backup is the pre-change state (7 OKX + 1 paper)");
        CountRows(path).Should().Be(4, "3 OKX records + 1 untouched paper row");
        report.RowsToDelete.Should().HaveCount(4);

        using var c = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT StrategyTag FROM Trades WHERE Symbol='ETHUSDT' AND ExecutionMode='LIVE_OKX'";
        cmd.ExecuteScalar().Should().Be("eth_breakout_1h_long", "kept row carries the known tag");

        // a second apply is a no-op (nothing left to merge)
        TradeMirrorDeduper.Analyze(path).RowsToDelete.Should().BeEmpty();
    }

    [Fact]
    public void Deduper_Cli_RejectsMissingFile_AndBadArgs()
    {
        TradeMirrorDeduper.RunCli(new[] { "dedupe-trades", Path.Combine(_dir, "nope.db") }, new StringWriter()).Should().Be(2);
        TradeMirrorDeduper.RunCli(new[] { "dedupe-trades" }, new StringWriter()).Should().Be(2);
        File.Exists(Path.Combine(_dir, "nope.db")).Should().BeFalse("the tool must never create a database");
    }
}
