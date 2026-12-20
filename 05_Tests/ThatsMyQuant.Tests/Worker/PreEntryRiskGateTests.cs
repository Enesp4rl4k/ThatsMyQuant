using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using ThatsMyQuant.Bot;
using ThatsMyQuant.Contracts.Models;
using Xunit;

namespace ThatsMyQuant.Tests.Worker;

/// <summary>
/// CHARACTERIZATION tests for <see cref="PreEntryRiskGate"/>: pin today's behaviour only.
/// "Pinned_" tests document behaviour flagged for the owner in the PR. The gate reads the static
/// <see cref="MacroEventCalendarService.Current"/>, so these run in one non-parallel collection and
/// always reset it.
/// </summary>
[Collection("MacroPauseState")]
public sealed class PreEntryRiskGateTests : IDisposable
{
    public PreEntryRiskGateTests() => MacroEventCalendarService.Current = MacroPauseState.Inactive;
    public void Dispose() => MacroEventCalendarService.Current = MacroPauseState.Inactive;

    private static IConfiguration Cfg(params (string Key, string Value)[] kv)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(kv.ToDictionary(x => $"Risk:PreEntry:{x.Key}", x => (string?)x.Value))
            .Build();

    private static PaperPortfolio Book(decimal basis = 2000m, int open = 0)
    {
        var b = new PaperPortfolio { InitialBalance = basis, Cash = basis };
        for (var i = 0; i < open; i++) b.OpenPositions.Add(new PaperPosition { Symbol = $"S{i}" });
        return b;
    }

    private static PreEntryRiskGate Gate(PaperPortfolio book, params (string, string)[] kv)
        => new(NullLogger<PreEntryRiskGate>.Instance, Cfg(kv), book);

    // ── fat-finger ─────────────────────────────────────────────────────────────

    [Fact]
    public void Default_fat_finger_limit_is_15pct_of_basis_strictly_greater_rejects()
    {
        var g = Gate(Book());
        g.CheckEntry("ETH", 300m).Allowed.Should().BeTrue("exactly 15% is allowed (limit is strict >)");
        var r = g.CheckEntry("ETH", 300.01m);
        r.Allowed.Should().BeFalse();
        r.RejectReason.Should().StartWith("PreEntry FAT-FINGER");
    }

    [Fact]
    public void Configured_limit_075_matches_the_paper_config_1125_dollar_eth_leg_allowed()
    {
        var g = Gate(Book(), ("MaxPositionPctOfBasis", "0.75"));
        g.CheckEntry("ETH", 1125m).Allowed.Should().BeTrue();
        g.CheckEntry("ETH", 1500m).Allowed.Should().BeTrue();
        g.CheckEntry("ETH", 1500.01m).Allowed.Should().BeFalse();
    }

    [Fact]
    public void Pinned_basis_is_the_paper_books_InitialBalance_not_current_equity_or_exchange_equity()
    {
        // Position size cap scales with the virtual book's starting balance (2000 in production)
        // even if cash has since changed or the real demo account holds ~$96.8k.
        var book = Book();
        book.Cash = 500m;
        var g = Gate(book);
        g.CheckEntry("ETH", 300m).Allowed.Should().BeTrue();
        g.CheckEntry("ETH", 301m).Allowed.Should().BeFalse();
    }

    [Fact]
    public void Short_notional_sign_is_not_normalised_by_CheckEntry_callers_pass_abs()
    {
        // A negative notional is "smaller than the limit" -> allowed. (Callers use Math.Abs.)
        Gate(Book()).CheckEntry("ETH", -10_000m).Allowed.Should().BeTrue();
    }

    // ── position count ─────────────────────────────────────────────────────────

    [Fact]
    public void Default_max_open_positions_is_10_and_rejects_at_the_limit()
    {
        Gate(Book(open: 9)).CheckEntry("X", 10m).Allowed.Should().BeTrue();
        var r = Gate(Book(open: 10)).CheckEntry("X", 10m);
        r.Allowed.Should().BeFalse();
        r.RejectReason.Should().StartWith("PreEntry POSITION-COUNT");
    }

    [Fact]
    public void Configured_max_open_25_allows_24_and_rejects_25()
    {
        Gate(Book(open: 24), ("MaxOpenPositions", "25")).CheckEntry("X", 10m).Allowed.Should().BeTrue();
        Gate(Book(open: 25), ("MaxOpenPositions", "25")).CheckEntry("X", 10m).Allowed.Should().BeFalse();
    }

    [Fact]
    public void Pinned_position_count_counts_only_the_paper_book_open_positions()
    {
        // The ceiling is OpenPositions of the in-memory PaperPortfolio; positions that exist only
        // on the exchange are not counted by this class.
        var g = Gate(Book(open: 0), ("MaxOpenPositions", "1"));
        g.CheckEntry("X", 10m).Allowed.Should().BeTrue();
    }

    [Fact]
    public void Fat_finger_is_reported_before_position_count_when_both_breach()
    {
        var r = Gate(Book(open: 50)).CheckEntry("X", 5_000m);
        r.RejectReason.Should().StartWith("PreEntry FAT-FINGER");
    }

    // ── basis not initialised ──────────────────────────────────────────────────

    [Fact]
    public void Zero_basis_rejects_every_entry_fail_closed()
    {
        var r = Gate(Book(basis: 0m)).CheckEntry("X", 1m);
        r.Allowed.Should().BeFalse();
        r.RejectReason.Should().Contain("basis not initialised");
    }

    // ── macro blackout ─────────────────────────────────────────────────────────

    [Fact]
    public void Macro_blackout_rejects_with_event_details()
    {
        MacroEventCalendarService.Current =
            new MacroPauseState(true, "FOMC", DateTime.UtcNow.AddMinutes(10), "PRE", 10);
        var r = Gate(Book()).CheckEntry("X", 10m);
        r.Allowed.Should().BeFalse();
        r.RejectReason.Should().StartWith("PreEntry MACRO-BLACKOUT: FOMC PRE");
    }

    [Fact]
    public void Macro_blackout_is_evaluated_after_fat_finger_and_count()
    {
        MacroEventCalendarService.Current =
            new MacroPauseState(true, "FOMC", DateTime.UtcNow, "POST", 0);
        Gate(Book()).CheckEntry("X", 5_000m).RejectReason.Should().StartWith("PreEntry FAT-FINGER");
    }

    // ── enable switch / config fallbacks ───────────────────────────────────────

    [Fact]
    public void Disabled_gate_allows_everything_including_zero_basis_and_blackout()
    {
        MacroEventCalendarService.Current =
            new MacroPauseState(true, "FOMC", DateTime.UtcNow, "POST", 0);
        var g = Gate(Book(basis: 0m, open: 99), ("Enabled", "false"));
        g.CheckEntry("X", 1_000_000m).Allowed.Should().BeTrue();
        g.CheckFundingDrift("X", 0m, 10_000m).Allowed.Should().BeTrue();
    }

    [Fact]
    public void Unparseable_enabled_flag_leaves_the_gate_ON()
    {
        Gate(Book(), ("Enabled", "maybe")).CheckEntry("X", 5_000m).Allowed.Should().BeFalse();
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("nope")]
    public void Non_positive_or_invalid_numeric_config_falls_back_to_defaults(string bad)
    {
        var g = Gate(Book(open: 10), ("MaxPositionPctOfBasis", bad), ("MaxOpenPositions", bad));
        g.CheckEntry("X", 301m).RejectReason.Should().StartWith("PreEntry FAT-FINGER");  // 15% default
        g.CheckEntry("X", 10m).RejectReason.Should().StartWith("PreEntry POSITION-COUNT"); // 10 default
    }

    // ── funding drift ──────────────────────────────────────────────────────────

    [Fact]
    public void Funding_drift_default_limit_100bp_is_strictly_greater_and_symmetric()
    {
        var g = Gate(Book());
        g.CheckFundingDrift("X", 10m, 110m).Allowed.Should().BeTrue("exactly 100bp is allowed");
        g.CheckFundingDrift("X", 10m, 110.1m).Allowed.Should().BeFalse();
        g.CheckFundingDrift("X", 110.1m, 10m).Allowed.Should().BeFalse();
        g.CheckFundingDrift("X", 10m, 110.1m).RejectReason.Should().StartWith("PreEntry FUNDING-DRIFT");
    }

    [Fact]
    public void Funding_drift_limit_is_configurable()
    {
        var g = Gate(Book(), ("MaxFundingDriftBps", "5"));
        g.CheckFundingDrift("X", 0m, 5m).Allowed.Should().BeTrue();
        g.CheckFundingDrift("X", 0m, 5.1m).Allowed.Should().BeFalse();
    }

    [Fact]
    public void Funding_drift_check_does_not_look_at_basis_or_blackout()
    {
        MacroEventCalendarService.Current =
            new MacroPauseState(true, "FOMC", DateTime.UtcNow, "POST", 0);
        Gate(Book(basis: 0m)).CheckFundingDrift("X", 0m, 1m).Allowed.Should().BeTrue();
    }

    // ── callers ────────────────────────────────────────────────────────────────

    [Fact]
    public void Pinned_executors_allow_the_entry_when_the_gate_itself_throws()
    {
        // All three call sites (EdgeLabSingleAsset / FundingHybrid / PairsHybrid) wrap CheckEntry in
        // try/catch and log "allowing entry" -> the gate is fail-OPEN on its own exceptions.
        var root = KillSwitchHostedServiceTests.FindRepoRoot();
        foreach (var f in new[] { "EdgeLabSingleAssetHostedService.cs", "FundingHybridExecutor.cs", "PairsHybridExecutor.cs" })
        {
            var text = File.ReadAllText(Path.Combine(root, "01_Services", "QuantEngine.Worker", f));
            text.Should().Contain("PreEntryRiskGate").And.Contain("allowing entry");
        }
    }
}

[CollectionDefinition("MacroPauseState", DisableParallelization = true)]
public sealed class MacroPauseStateCollection { }
