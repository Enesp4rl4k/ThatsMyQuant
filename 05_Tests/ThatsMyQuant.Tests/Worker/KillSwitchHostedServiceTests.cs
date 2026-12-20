using System.Reflection;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using ThatsMyQuant.Bot;
using ThatsMyQuant.Contracts.Models;
using ThatsMyQuant.Infrastructure.Persistence;
using Xunit;

namespace ThatsMyQuant.Tests.Worker;

/// <summary>
/// CHARACTERIZATION tests: they pin what <see cref="KillSwitchHostedService"/> does TODAY, not what
/// it should do. Tests whose name starts with "Pinned_" document behaviour that looks wrong and is
/// listed under "Sahibin karari gereken" in the PR; changing that behaviour is the owner's call.
/// No network, no exchange: only the in-memory paper book, a temp state dir and in-memory SQLite.
/// </summary>
public sealed class KillSwitchHostedServiceTests : IDisposable
{
    private readonly string _stateDir = Path.Combine(
        AppContext.BaseDirectory, "ks-tests", Guid.NewGuid().ToString("N"));
    private readonly SqliteConnection _conn = new("DataSource=:memory:");

    public KillSwitchHostedServiceTests()
    {
        Directory.CreateDirectory(_stateDir);
        _conn.Open();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE "ManualCloseRequests" (
                "Id" INTEGER PRIMARY KEY AUTOINCREMENT NOT NULL,
                "Symbol" TEXT NOT NULL, "Side" TEXT NULL,
                "Reason" TEXT NOT NULL DEFAULT '', "Status" TEXT NOT NULL DEFAULT 'Pending',
                "RequestedUtc" TEXT NOT NULL, "CompletedUtc" TEXT NULL, "Result" TEXT NULL);
            """;
        cmd.ExecuteNonQuery();
    }

    public void Dispose()
    {
        _conn.Dispose();
        try { Directory.Delete(_stateDir, true); } catch { }
    }

    private IServiceProvider Services(bool withDb = true)
    {
        var sc = new ServiceCollection();
        if (withDb)
            sc.AddDbContext<QuantDbContext>(o => o.UseSqlite(_conn));
        return sc.BuildServiceProvider();
    }

    private IConfiguration Cfg(string? dd = null, string? daily = null)
    {
        var d = new Dictionary<string, string?> { ["StateDirectory"] = _stateDir };
        if (dd is not null) d["Risk:KillSwitch:DrawdownPct"] = dd;
        if (daily is not null) d["Risk:KillSwitch:DailyPnlPct"] = daily;
        return new ConfigurationBuilder().AddInMemoryCollection(d).Build();
    }

    private static PaperPortfolio Book(decimal basis = 2000m, decimal cash = 2000m, decimal dailyPnl = 0m)
        => new() { InitialBalance = basis, Cash = cash, DailyPnL = dailyPnl };

    private KillSwitchHostedService Make(PaperPortfolio book, IConfiguration? cfg = null,
        IRealtimeAlerter? alerter = null, IServiceProvider? sp = null, bool pastBootGrace = true)
    {
        var svc = new KillSwitchHostedService(
            NullLogger<KillSwitchHostedService>.Instance, sp ?? Services(), cfg ?? Cfg(), book, alerter);
        if (pastBootGrace)
        {
            // _bootUtc is readonly + 90s grace; move it back so Evaluate runs (no production change).
            typeof(KillSwitchHostedService)
                .GetField("_bootUtc", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(svc, DateTime.UtcNow.AddMinutes(-10));
        }
        return svc;
    }

    private static Task Evaluate(KillSwitchHostedService svc)
        => (Task)typeof(KillSwitchHostedService)
            .GetMethod("EvaluateAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(svc, new object[] { CancellationToken.None })!;

    private List<(string Symbol, string Reason, string Status)> Requests()
    {
        var rows = new List<(string, string, string)>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT Symbol, Reason, Status FROM ManualCloseRequests";
        using var r = cmd.ExecuteReader();
        while (r.Read()) rows.Add((r.GetString(0), r.GetString(1), r.GetString(2)));
        return rows;
    }

    // ── what equity source it watches ──────────────────────────────────────────

    [Fact]
    public void Pinned_watches_the_internal_paper_book_not_the_exchange_account()
    {
        // The only data dependencies are PaperPortfolio + (optional) alerter + DB scope. There is no
        // exchange / position-reader dependency, so the demo account's real equity (~$96.8k) is
        // invisible to it; it sees the virtual book (basis $2,000 in production).
        var ctor = typeof(KillSwitchHostedService).GetConstructors().Single();
        var paramTypes = ctor.GetParameters().Select(p => p.ParameterType).ToArray();
        paramTypes.Should().Contain(typeof(PaperPortfolio));
        paramTypes.Select(t => t.Name).Should().NotContain(n => n.Contains("Exchange"));
    }

    [Fact]
    public async Task Pinned_flat_paper_book_never_trips_regardless_of_exchange_losses()
    {
        // Whatever happens at the exchange, only the paper book numbers matter.
        var ks = Make(Book());
        await Evaluate(ks);
        await Evaluate(ks);
        ks.IsKilled.Should().BeFalse();
        Requests().Should().BeEmpty();
    }

    // ── thresholds ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Default_drawdown_trigger_is_8pct_from_peak_and_fires_at_exactly_8pct()
    {
        var book = Book();
        var ks = Make(book);
        await Evaluate(ks);                       // peak anchors to 2000
        book.Cash = 1840m;                        // exactly -8.00% from peak
        await Evaluate(ks);
        ks.IsKilled.Should().BeTrue();
        ks.KillReason.Should().StartWith("DRAWDOWN");
    }

    [Fact]
    public async Task Drawdown_just_under_8pct_does_not_fire()
    {
        var book = Book();
        var ks = Make(book);
        await Evaluate(ks);
        book.Cash = 1841m;                        // -7.95%
        await Evaluate(ks);
        ks.IsKilled.Should().BeFalse();
    }

    [Fact]
    public async Task Default_daily_pnl_trigger_is_3pct_of_basis_and_fires_at_exactly_3pct()
    {
        // Equity stays at the peak (cash untouched), only the daily-PnL counter is -3% of basis.
        var ks = Make(Book(dailyPnl: -60m));
        await Evaluate(ks);
        ks.IsKilled.Should().BeTrue();
        ks.KillReason.Should().StartWith("DAILY_PNL");
    }

    [Fact]
    public async Task Daily_pnl_just_under_3pct_does_not_fire()
    {
        var ks = Make(Book(dailyPnl: -59m));
        await Evaluate(ks);
        ks.IsKilled.Should().BeFalse();
    }

    [Fact]
    public async Task Drawdown_is_checked_before_daily_pnl_when_both_breach()
    {
        var book = Book();
        var ks = Make(book);
        await Evaluate(ks);
        book.Cash = 1700m;
        book.DailyPnL = -300m;
        await Evaluate(ks);
        ks.KillReason.Should().StartWith("DRAWDOWN");
    }

    [Fact]
    public async Task Config_overrides_thresholds()
    {
        var book = Book();
        var ks = Make(book, Cfg(dd: "0.02", daily: "0.5"));
        await Evaluate(ks);
        book.Cash = 1960m;                        // -2%
        await Evaluate(ks);
        ks.IsKilled.Should().BeTrue();
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-0.5")]
    [InlineData("abc")]
    public async Task Invalid_or_non_positive_config_falls_back_to_defaults(string bad)
    {
        var book = Book();
        var ks = Make(book, Cfg(dd: bad, daily: bad));
        await Evaluate(ks);
        book.Cash = 1841m;                        // -7.95%: default 8% must still hold
        await Evaluate(ks);
        ks.IsKilled.Should().BeFalse();
        book.Cash = 1840m;
        await Evaluate(ks);
        ks.IsKilled.Should().BeTrue();
    }

    [Fact]
    public async Task Peak_ratchets_up_so_drawdown_is_measured_from_the_new_high()
    {
        var book = Book();
        var ks = Make(book);
        await Evaluate(ks);
        book.Cash = 2200m;                        // new peak
        await Evaluate(ks);
        book.Cash = 2023m;                        // -8.05% from 2200 but +1.2% vs basis
        await Evaluate(ks);
        ks.IsKilled.Should().BeTrue();
    }

    // ── guards that make it skip evaluation ────────────────────────────────────

    [Fact]
    public async Task Boot_grace_90s_skips_evaluation_even_on_a_huge_loss()
    {
        var ks = Make(Book(dailyPnl: -1000m), pastBootGrace: false);
        await Evaluate(ks);
        ks.IsKilled.Should().BeFalse();
    }

    [Fact]
    public async Task Uninitialised_basis_zero_skips_evaluation()
    {
        var ks = Make(Book(basis: 0m, cash: 0m, dailyPnl: -500m));
        await Evaluate(ks);
        ks.IsKilled.Should().BeFalse();
    }

    [Theory]
    [InlineData(5000, 2000)]   // basis/cash = 2.5  (> 2)
    [InlineData(2000, 5000)]   // basis/cash = 0.4  (< 0.5)
    public async Task Basis_cash_mismatch_with_no_open_positions_skips_evaluation(int basis, int cash)
    {
        // A -60% "drawdown" on a flat book is treated as config drift, not a loss.
        var ks = Make(Book(basis, cash, dailyPnl: -1500m));
        await Evaluate(ks);
        ks.IsKilled.Should().BeFalse();
    }

    [Fact]
    public async Task Stale_persisted_peak_over_1_5x_basis_is_reanchored_not_fired()
    {
        File.WriteAllText(Path.Combine(_stateDir, "kill_switch_state.json"),
            """{"Killed": false, "Reason": "", "KilledUtc": "0001-01-01T00:00:00.0000000", "PeakEquity": 5000}""");
        var ks = Make(Book(cash: 1990m));
        await Evaluate(ks);
        ks.IsKilled.Should().BeFalse();
    }

    // ── what firing does ───────────────────────────────────────────────────────

    [Fact]
    public async Task Firing_inserts_flatten_all_request_persists_state_and_sends_critical_alert()
    {
        var alerter = Substitute.For<IRealtimeAlerter>();
        var book = Book();
        var ks = Make(book, alerter: alerter);
        await Evaluate(ks);
        book.Cash = 1800m;
        await Evaluate(ks);

        ks.IsKilled.Should().BeTrue();
        ks.KilledUtc.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1));

        var rows = Requests();
        rows.Should().ContainSingle();
        rows[0].Symbol.Should().Be("__FLATTEN_ALL__");
        rows[0].Status.Should().Be("Pending");
        rows[0].Reason.Should().StartWith("KillSwitch: DRAWDOWN");

        var state = File.ReadAllText(Path.Combine(_stateDir, "kill_switch_state.json"));
        state.Should().Contain("\"Killed\": true");

        // alert is fire-and-forget on the thread pool
        for (var i = 0; i < 50 && alerter.ReceivedCalls().Count() == 0; i++) await Task.Delay(20);
        await alerter.Received(1).SendAsync("kill_switch_fired", AlertSeverity.Critical,
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Once_killed_further_evaluations_do_nothing_no_second_request()
    {
        var book = Book();
        var ks = Make(book);
        await Evaluate(ks);
        book.Cash = 1800m;
        await Evaluate(ks);
        book.Cash = 1000m;
        await Evaluate(ks);
        await Evaluate(ks);
        Requests().Should().ContainSingle();
    }

    [Fact]
    public async Task Pinned_if_the_flatten_request_cannot_be_inserted_the_kill_is_still_recorded_and_nothing_throws()
    {
        // No DB registered -> GetRequiredService throws inside Evaluate; it is swallowed (logged
        // CRITICAL only). IsKilled=true, but no position gets closed by this path.
        var book = Book();
        var ks = Make(book, sp: Services(withDb: false));
        await Evaluate(ks);
        book.Cash = 1800m;
        var act = () => Evaluate(ks);
        await act.Should().NotThrowAsync();
        ks.IsKilled.Should().BeTrue();
        Requests().Should().BeEmpty();
    }

    // ── state persistence / reset ──────────────────────────────────────────────

    [Fact]
    public async Task Killed_state_is_restored_on_restart_and_evaluation_is_a_noop()
    {
        var book = Book();
        var ks = Make(book);
        await Evaluate(ks);
        book.Cash = 1800m;
        await Evaluate(ks);

        var restarted = Make(Book());
        restarted.IsKilled.Should().BeTrue();
        restarted.KillReason.Should().StartWith("DRAWDOWN");
    }

    [Fact]
    public async Task ManualReset_clears_the_kill_and_persists()
    {
        var book = Book();
        var ks = Make(book);
        await Evaluate(ks);
        book.Cash = 1800m;
        await Evaluate(ks);

        ks.ManualReset("test");
        ks.IsKilled.Should().BeFalse();
        ks.KillReason.Should().BeEmpty();
        Make(Book()).IsKilled.Should().BeFalse();
    }

    [Fact]
    public void Corrupt_state_file_is_treated_as_fresh_not_killed()
    {
        File.WriteAllText(Path.Combine(_stateDir, "kill_switch_state.json"), "{not json");
        Make(Book()).IsKilled.Should().BeFalse();
    }

    // ── what is NOT wired (verified by reading the code) ───────────────────────

    [Fact]
    public void Pinned_nothing_in_the_worker_reads_IsKilled_to_block_entries()
    {
        // Program.cs says executors "can read IsKilled before opening entries" and the Telegram
        // body promises "New entries are REFUSED until /kill-reset", but no other class in the
        // Worker consults it. Pin that by scanning the source: when someone wires it up this
        // test fails and should be replaced by a real behaviour test.
        var root = FindRepoRoot();
        var workerDir = Path.Combine(root, "01_Services", "QuantEngine.Worker");
        var hits = Directory.EnumerateFiles(workerDir, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                     && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                     && Path.GetFileName(f) != "KillSwitchHostedService.cs")
            .Where(f => File.ReadAllText(f).Contains(".IsKilled"))
            .ToList();
        hits.Should().BeEmpty();
    }

    internal static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ThatsMyQuant.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
