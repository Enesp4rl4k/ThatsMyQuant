using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using ThatsMyQuant.Application.Strategy.EdgeLab;
using ThatsMyQuant.Bot;
using ThatsMyQuant.Contracts.Enums;
using ThatsMyQuant.Contracts.Helpers;
using ThatsMyQuant.Contracts.Interfaces;
using ThatsMyQuant.Contracts.Models;
using ThatsMyQuant.Infrastructure.Services;
using Xunit;

namespace ThatsMyQuant.Tests.Execution;

/// <summary>
/// 2026-12-19 regression: three ETH buys filled but the fill query returned nothing, they were
/// recorded as "0 filled" and re-sent every hour. No network: the venue is a fake.
/// </summary>
public sealed class UnknownFillGuardTests : IDisposable
{
    private const string Eth = "ETHUSDT";
    private const decimal Mark = 1000m;
    // basis 2000 × strategy weight 0.5 × half-Kelly 0.5 × weight 1 = $500 = 0.5 ETH
    private const decimal Full = 0.5m;

    private readonly string _dir = Path.Combine(AppContext.BaseDirectory, "guard-" + Guid.NewGuid().ToString("N"));
    private readonly FakeVenue _venue = new();
    private readonly EdgeLabLivePositionBook _book = new();
    private DateTime _now = DateTime.UtcNow;
    private readonly EdgeLabOrderGuard _guard;
    private readonly IServiceProvider _services;
    private int _bar;

    public UnknownFillGuardTests()
    {
        Directory.CreateDirectory(_dir);
        _guard = new EdgeLabOrderGuard(Path.Combine(_dir, "pending.json"), () => _now);
        var services = new ServiceCollection();
        services.AddSingleton<IExchangeService>(_venue);
        services.AddSingleton<IExchangePositionReader>(_venue);
        services.AddSingleton(Substitute.For<IMarketDataService>());
        services.AddSingleton(_book);
        services.AddSingleton(_guard);
        _services = services.BuildServiceProvider();
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    // ── fill query empty → no new order ──────────────────────────────────────

    [Fact]
    public async Task UnknownFill_NextHour_SendsNoSecondOrder()
    {
        var a = Strategy("a");
        _venue.Next = FakeVenue.Outcome.UnknownButFilled;

        await Cycle(a, "a", 1);
        await Cycle(a, "a", 1);
        await Cycle(a, "a", 1);

        _venue.Sent.Should().HaveCount(1);
        _guard.PendingFor("a").Should().ContainSingle();
    }

    [Fact]
    public async Task UnknownFill_VisibleLater_BookGetsTheFill_AndNoReorder()
    {
        var a = Strategy("a");
        _venue.Next = FakeVenue.Outcome.UnknownButFilled;
        await Cycle(a, "a", 1);
        _book.Get("a", Eth).Should().Be(0m);

        _venue.QueryAnswers = true;
        await Cycle(a, "a", 1);

        _book.Get("a", Eth).Should().Be(Full);
        _guard.PendingFor("a").Should().BeEmpty();
        _venue.Sent.Should().HaveCount(1);
    }

    [Fact]
    public async Task NeverVisible_FillIsTakenFromThePositionChange()
    {
        var a = Strategy("a");
        var b = Strategy("b");
        await Cycle(b, "b", 0);              // second owner: the book no longer self-heals
        _venue.Next = FakeVenue.Outcome.UnknownButFilled;
        await Cycle(a, "a", 1);

        for (var i = 0; i < 4; i++) await a.TickAsync(default);

        _book.Get("a", Eth).Should().Be(Full);
        _book.Get("b", Eth).Should().Be(0m);
        _guard.PendingFor("a").Should().BeEmpty();
        _venue.Sent.Should().HaveCount(1);
    }

    [Fact]
    public async Task PositionAttribution_IgnoresQuantityThatWasAlreadyUnowned()
    {
        var a = Strategy("a");
        var b = Strategy("b");
        await Cycle(b, "b", 0);
        await Cycle(a, "a", 0);
        _venue.Position = 0.2m;
        var order = Pending("a") with { ExchangeQtyBefore = 0.2m, DriftBefore = 0.2m };
        _guard.Put(order);
        _venue.Position = 0.7m;

        for (var i = 0; i < 3; i++) await a.TickAsync(default);

        _book.Get("a", Eth).Should().Be(Full);   // not 0.7
    }

    [Fact]
    public async Task StalePosition_AndNoAnswer_StaysBlocked()
    {
        var a = Strategy("a");
        _venue.Next = FakeVenue.Outcome.UnknownNotFilled;
        await Cycle(a, "a", 1);
        _now = _now.AddDays(2);
        for (var i = 0; i < 6; i++) await Cycle(a, "a", 1);

        _guard.PendingFor("a").Should().ContainSingle();
        _venue.Sent.Should().HaveCount(1);
    }

    [Fact]
    public async Task NotFoundForTheWholeWindow_IsReleased_ThenTheStrategyMayOrderAgain()
    {
        var a = Strategy("a");
        _venue.Next = FakeVenue.Outcome.UnknownNotFilled;
        await Cycle(a, "a", 1);
        _venue.QueryAnswers = true;           // venue now answers "no such order"

        for (var i = 0; i < 4; i++) await Cycle(a, "a", 1);
        _venue.Sent.Should().HaveCount(1);

        _now = _now.AddHours(7);
        _venue.Next = FakeVenue.Outcome.Filled;
        await Cycle(a, "a", 1);

        _venue.Sent.Should().HaveCount(2);
        _book.Get("a", Eth).Should().Be(Full);
    }

    [Fact]
    public async Task PartialFillWithUnknownRest_RecordsOnlyTheDifferenceLater()
    {
        var a = Strategy("a");
        _venue.Next = FakeVenue.Outcome.PartialThenUnknown;   // 0.2 reported, 0.5 really filled
        await Cycle(a, "a", 1);
        _book.Get("a", Eth).Should().Be(0.2m);
        _guard.PendingFor("a").Single().AppliedQty.Should().Be(0.2m);

        _venue.QueryAnswers = true;
        await a.TickAsync(default);

        _book.Get("a", Eth).Should().Be(Full);
        _guard.PendingFor("a").Should().BeEmpty();
    }

    [Fact]
    public async Task OpenOrderWithPartialFill_IsCancelledAndSettled()
    {
        var a = Strategy("a");
        _venue.Next = FakeVenue.Outcome.RestingPartial;       // 0.2 filled, rest on the book
        await Cycle(a, "a", 1);
        _venue.QueryAnswers = true;

        await a.TickAsync(default);

        _venue.Cancelled.Should().ContainSingle();
        _book.Get("a", Eth).Should().Be(0.2m);
        _guard.PendingFor("a").Should().BeEmpty();
    }

    [Fact]
    public async Task SharedSymbol_OtherStrategyAddsNothingWhileOneOrderIsUnknown()
    {
        var a = Strategy("a");
        var b = Strategy("b");
        await Cycle(b, "b", 0);
        _venue.Next = FakeVenue.Outcome.UnknownNotFilled;
        await Cycle(a, "a", 1);

        await Cycle(b, "b", 1);

        _venue.Sent.Should().HaveCount(1);
    }

    [Fact]
    public async Task SubmitThrows_AfterTheOrderMayHaveLeft_Blocks()
    {
        var a = Strategy("a");
        _venue.Next = FakeVenue.Outcome.ThrowAfterSend;
        await Cycle(a, "a", 1);
        await Cycle(a, "a", 1);

        _venue.Sent.Should().HaveCount(1);
        _guard.PendingFor("a").Should().ContainSingle();
    }

    [Fact]
    public async Task DefinitiveRejection_DoesNotBlock()
    {
        var a = Strategy("a");
        _venue.Next = FakeVenue.Outcome.Rejected;
        await Cycle(a, "a", 1);

        _guard.PendingFor("a").Should().BeEmpty();
    }

    [Fact]
    public async Task UnownedQuantity_OnSharedSymbol_HaltsEntries_ButAllowsExit()
    {
        var a = Strategy("a");
        var b = Strategy("b");
        await Cycle(b, "b", 0);
        _venue.Next = FakeVenue.Outcome.Filled;
        await Cycle(a, "a", 1);
        _venue.Position += 0.216m;            // residue nobody owns

        await Cycle(b, "b", 1);
        _venue.Sent.Should().HaveCount(1);

        _venue.Next = FakeVenue.Outcome.Filled;
        await Cycle(a, "a", 0);
        _venue.Sent.Should().HaveCount(2);
        _venue.Sent[1].Side.Should().Be(TradeSide.Sell);
        _venue.Sent[1].Quantity.Should().Be(Full);                       // own share only
        _venue.Sent[1].Metadata["ReduceOnly"].Should().Be("true");
        _venue.Position.Should().Be(0.216m);                             // residue untouched
    }

    [Fact]
    public async Task PendingOrder_SurvivesRestart()
    {
        var a = Strategy("a");
        _venue.Next = FakeVenue.Outcome.UnknownButFilled;
        await Cycle(a, "a", 1);

        new EdgeLabOrderGuard(Path.Combine(_dir, "pending.json")).PendingFor("a").Should().ContainSingle();
    }

    [Fact]
    public void UnreadableStateFile_IsFlagged()
    {
        var path = Path.Combine(_dir, "broken.json");
        File.WriteAllText(path, "{ not json");
        new EdgeLabOrderGuard(path).IsCorrupt.Should().BeTrue();
    }

    [Theory]
    [InlineData(0, 5, 0)]
    [InlineData(10, 4, 4)]
    [InlineData(10, 15, 10)]
    [InlineData(10, -5, 0)]
    [InlineData(-10, -4, -4)]
    public void ReduceOnlyTarget_NeverAddsExposure(int current, int target, int expected) =>
        EdgeLabOrderGuard.ReduceOnlyTarget(current, target).Should().Be(expected);

    // ── OKX adapter (fake HTTP) ──────────────────────────────────────────────

    private sealed class Http(Func<HttpRequestMessage, string?> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var json = respond(request);
            return Task.FromResult(json is null
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("err") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }

    private static OkxExecutionService Okx(Func<HttpRequestMessage, string?> respond)
    {
        var portfolio = Substitute.For<ISharedPortfolioStateManager>();
        portfolio.TryReserve(Arg.Any<VenueKind>(), Arg.Any<string>(), Arg.Any<decimal>()).Returns(true);
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OKX:ApiKey"] = "test", ["OKX:SecretKey"] = "test", ["OKX:Passphrase"] = "test",
        }).Build();
        return new OkxExecutionService(Substitute.For<ILogger<OkxExecutionService>>(),
            new HttpClient(new Http(respond)), cfg, portfolio);
    }

    private static Signal MarketSignal() => new()
    {
        Symbol = Eth, Side = TradeSide.Buy, Quantity = 0.5m, Price = Mark, OrderType = OrderType.Market,
    };

    [Theory]
    [InlineData("""{"code":"0","data":[]}""")]
    [InlineData(null)]                       // HTTP 500
    [InlineData("not json")]                 // parse error
    public async Task Okx_FillQueryGivesNothing_IsUnknownAndOpen(string? poll)
    {
        var svc = Okx(r => r.Method == HttpMethod.Post ? """{"code":"0","data":[{"ordId":"1"}]}""" : poll);
        var signal = MarketSignal();

        var trade = await svc.ExecuteOrderAsync(signal);

        trade.Status.Should().Be(TradeStatus.Unknown);
        VenueOrderTracking.IsOpen(signal).Should().BeTrue();
        VenueOrderTracking.ClientIds(signal).Should().ContainSingle();
    }

    [Fact]
    public async Task Okx_PlacementRejected_IsNotOpen_ButServerErrorIs()
    {
        var rejected = MarketSignal();
        await Okx(_ => """{"code":"1","msg":"no","data":[{"sCode":"51008"}]}""")
            .Invoking(s => s.ExecuteOrderAsync(rejected)).Should().ThrowAsync<InvalidOperationException>();
        VenueOrderTracking.IsOpen(rejected).Should().BeFalse();

        var lost = MarketSignal();
        await Okx(_ => null).Invoking(s => s.ExecuteOrderAsync(lost)).Should().ThrowAsync<InvalidOperationException>();
        VenueOrderTracking.IsOpen(lost).Should().BeTrue();
    }

    [Theory]
    [InlineData("""{"code":"0","data":[{"state":"filled","accFillSz":"0.5","fillSz":"0.1"}]}""", VenueOrderState.Closed, 0.5)]
    [InlineData("""{"code":"0","data":[{"state":"partially_filled","accFillSz":"0.2"}]}""", VenueOrderState.Open, 0.2)]
    [InlineData("""{"code":"51603","msg":"Order does not exist","data":[]}""", VenueOrderState.NotFound, 0)]
    [InlineData("""{"code":"0","data":[]}""", VenueOrderState.Unknown, 0)]
    [InlineData(null, VenueOrderState.Unknown, 0)]
    public async Task Okx_QueryByClientId(string? json, VenueOrderState state, double filled)
    {
        var report = await Okx(_ => json).QueryOrderAsync(Eth, "abc");

        report.State.Should().Be(state);
        report.FilledQuantity.Should().Be((decimal)filled);
    }

    [Theory]
    [InlineData("""{"code":"0","data":[{"sCode":"0"}]}""", true)]
    [InlineData("""{"code":"1","data":[{"sCode":"51400"}]}""", true)]
    [InlineData("""{"code":"1","data":[{"sCode":"50001"}]}""", false)]
    [InlineData(null, false)]
    public async Task Okx_CancelByClientId(string? json, bool notResting) =>
        (await Okx(_ => json).CancelOrderByClientIdAsync(Eth, "abc")).Should().Be(notResting);

    // ── helpers ──────────────────────────────────────────────────────────────

    private EdgeLabSingleAssetHostedService Strategy(string name)
    {
        var options = new EdgeLabSingleAssetOptions
        {
            Enabled = true, InputDir = _dir, Strategies = new() { "a", "b" }, OrderType = "Market",
        };
        return new EdgeLabSingleAssetHostedService(
            NullLogger<EdgeLabSingleAssetHostedService>.Instance, _services, options, name, TimeSpan.FromHours(1),
            new PaperPortfolio { InitialBalance = 2000m },
            new EdgeLabDryRunLedger(Path.Combine(_dir, name + "-dry.jsonl")),
            new EdgeLabSyntheticPortfolio(Path.Combine(_dir, name + "-syn.json")),
            new EdgeLabReconciliationLedger(Path.Combine(_dir, name + "-rec.jsonl")),
            strategyOverride: new EdgeLabStrategyOverride
            {
                HybridMode = "live", PromotionStatus = "approved", MinPaperCyclesForLive = 0, Weight = 0.5m,
            });
    }

    /// <summary>One new signal bar with the given weight, then one poll.</summary>
    private async Task Cycle(EdgeLabSingleAssetHostedService service, string name, double weight)
    {
        // Every call is a fresh, already eligible bar (between 1h and 2h old).
        var asOf = DateTimeOffset.UtcNow.AddMinutes(-110).AddSeconds(++_bar);
        Directory.CreateDirectory(Path.Combine(_dir, name));
        File.WriteAllText(Path.Combine(_dir, name, "latest.json"), JsonSerializer.Serialize(new EdgeLabSignalDocument
        {
            SchemaVersion = 1, Strategy = name, GeneratedAt = asOf, AsOfBar = asOf,
            TargetWeights = new() { [Eth] = weight },
            Metadata = new EdgeLabSignalMetadata { StrategyKind = "single_asset", Timeframe = "1h", Leverage = 1.0 },
        }));
        await service.TickAsync(default);
    }

    private EdgeLabPendingOrder Pending(string strategy) => new()
    {
        ClientOrderId = "p1", Strategy = strategy, Symbol = Eth, Direction = 1, RequestedQty = Full,
        ExchangeQtyBefore = 0m, DriftBefore = 0m, CreatedUtc = _now,
    };

    private sealed class FakeVenue : IExchangeService, IExchangePositionReader, IExchangeOrderResolver
    {
        public enum Outcome { Filled, UnknownButFilled, UnknownNotFilled, PartialThenUnknown, RestingPartial, ThrowAfterSend, Rejected }

        public Outcome Next = Outcome.Filled;
        public decimal Position;
        public bool QueryAnswers;
        public readonly List<Signal> Sent = new();
        public readonly List<string> Cancelled = new();
        private readonly Dictionary<string, (VenueOrderState State, decimal Filled)> _orders = new();

        public Task<Trade> ExecuteOrderAsync(Signal signal)
        {
            Sent.Add(signal);
            var id = ExecutionOrderIdentity.EnsureClientOrderId(signal);
            VenueOrderTracking.AddClientId(signal, id);
            var qty = signal.Quantity;
            var (real, reported, state, status, open) = Next switch
            {
                Outcome.Filled => (qty, qty, VenueOrderState.Closed, TradeStatus.Executed, false),
                Outcome.UnknownButFilled => (qty, 0m, VenueOrderState.Closed, TradeStatus.Unknown, true),
                Outcome.PartialThenUnknown => (qty, 0.2m, VenueOrderState.Closed, TradeStatus.Executed, true),
                Outcome.RestingPartial => (0.2m, 0.2m, VenueOrderState.Open, TradeStatus.Pending, true),
                Outcome.Rejected => (0m, 0m, VenueOrderState.NotFound, TradeStatus.Pending, false),
                _ => (0m, 0m, VenueOrderState.NotFound, TradeStatus.Unknown, true),
            };
            if (state != VenueOrderState.NotFound) _orders[id] = (state, real);
            Position += signal.Side == TradeSide.Buy ? real : -real;
            VenueOrderTracking.SetOpen(signal, open);
            if (Next == Outcome.ThrowAfterSend) throw new TaskCanceledException("timeout");
            if (Next == Outcome.Rejected) throw new InvalidOperationException("rejected");
            return Task.FromResult(new Trade { Status = status, FilledQuantity = reported, Quantity = reported, EntryPrice = signal.Price });
        }

        public Task<VenueOrderReport> QueryOrderAsync(string symbol, string clientOrderId, CancellationToken ct = default) =>
            Task.FromResult(!QueryAnswers ? new VenueOrderReport(VenueOrderState.Unknown, 0m)
                : _orders.TryGetValue(clientOrderId, out var o) ? new VenueOrderReport(o.State, o.Filled)
                : new VenueOrderReport(VenueOrderState.NotFound, 0m));

        public Task<bool> CancelOrderByClientIdAsync(string symbol, string clientOrderId, CancellationToken ct = default)
        {
            // Unanswered venue: only the "never visible" path relies on the cancel getting through.
            if (_orders.TryGetValue(clientOrderId, out var o) && o.State == VenueOrderState.Open)
            {
                Cancelled.Add(clientOrderId);
                _orders[clientOrderId] = (VenueOrderState.Closed, o.Filled);
            }
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<ExchangePositionSnapshot>> GetOpenPositionsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ExchangePositionSnapshot>>(Position == 0m
                ? Array.Empty<ExchangePositionSnapshot>()
                : new[] { new ExchangePositionSnapshot(Eth, Math.Abs(Position), Position > 0m, Mark) });

        public bool TryGetLatestOrderBook(string symbol, out OrderBookSnapshot book)
        {
            book = new OrderBookSnapshot(symbol, 0, new[] { new OrderBookLevel(Mark, 1m) }, new[] { new OrderBookLevel(Mark, 1m) });
            return true;
        }

        public Task<Account> GetAccountStatusAsync() => Task.FromResult(new Account());
        public Task<decimal> GetQueuePositionAsync(string symbol, decimal price, TradeSide side) => Task.FromResult(0m);
        public Task<List<string>> GetFavoritesAsync() => Task.FromResult(new List<string>());
        public Task<int> CancelAllOrdersAsync(CancellationToken ct = default) => Task.FromResult(0);
    }
}
