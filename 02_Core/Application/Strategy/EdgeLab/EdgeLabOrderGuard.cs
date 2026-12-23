using System.Collections.Concurrent;
using System.Text.Json;
using ThatsMyQuant.Contracts.Interfaces;

namespace ThatsMyQuant.Application.Strategy.EdgeLab;

/// <summary>A live order whose final fill is not yet known. Quantities are base units.</summary>
public sealed record EdgeLabPendingOrder
{
    public required string ClientOrderId { get; init; }
    public required string Strategy { get; init; }
    public required string Symbol { get; init; }
    /// <summary>+1 buy, −1 sell.</summary>
    public required int Direction { get; init; }
    public required decimal RequestedQty { get; init; }
    /// <summary>Signed exchange position read just before the submit.</summary>
    public required decimal ExchangeQtyBefore { get; init; }
    /// <summary>Unattributed quantity (exchange − Σ shares) that already existed before the submit.</summary>
    public required decimal DriftBefore { get; init; }
    public required DateTime CreatedUtc { get; init; }
    public string[] VenueClientIds { get; init; } = Array.Empty<string>();
    /// <summary>Unsigned quantity already written to the position book.</summary>
    public decimal AppliedQty { get; init; }
    public int Checks { get; init; }
}

public enum PendingResolution
{
    StillUnknown,
    /// <summary>The venue reported a final state.</summary>
    ResolvedByQuery,
    /// <summary>The venue never answered for the order; the fill was taken from the position change.</summary>
    ResolvedFromPosition,
    /// <summary>"No such order" for the whole release window and the position never moved.</summary>
    ReleasedAsNotPlaced
}

/// <summary>
/// "Unknown" is not "not filled". While an order's outcome is unknown the strategy sends nothing on
/// that symbol and no strategy may add exposure to it. Also halts entries when a shared symbol holds
/// quantity no strategy owns. Persisted, so a restart does not forget an unresolved order.
/// </summary>
public sealed class EdgeLabOrderGuard
{
    private readonly string? _path;
    private readonly object _gate = new();
    private readonly Dictionary<string, EdgeLabPendingOrder> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _symbolLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _lastAlertUtc = new(StringComparer.Ordinal);
    private readonly Func<DateTime> _utcNow;

    /// <summary>Unanswered checks before cancel + position attribution are tried.</summary>
    public int ChecksBeforeFallback { get; init; } = 3;

    /// <summary>How long "no such order" with an unmoved position must persist before the order is dropped.</summary>
    public TimeSpan NotFoundReleaseAfter { get; init; } = TimeSpan.FromHours(6);

    /// <summary>The state file exists but cannot be read: unknown orders may have been lost, so no entries.</summary>
    public bool IsCorrupt { get; }

    public EdgeLabOrderGuard(string? persistPath = null, Func<DateTime>? utcNow = null)
    {
        _path = persistPath;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        if (_path is null || !File.Exists(_path)) return;
        try
        {
            foreach (var p in JsonSerializer.Deserialize<List<EdgeLabPendingOrder>>(File.ReadAllText(_path))!)
                _pending[p.ClientOrderId] = p;
        }
        catch (Exception ex) when (ex is IOException or JsonException or NullReferenceException or ArgumentNullException)
        {
            IsCorrupt = true;
        }
    }

    public DateTime UtcNow => _utcNow();

    /// <summary>Serialises read-position → submit → record for all strategies on one symbol.</summary>
    public async Task<IDisposable> LockAsync(string symbol, CancellationToken ct)
    {
        var sem = _symbolLocks.GetOrAdd(symbol, _ => new SemaphoreSlim(1, 1));
        await sem.WaitAsync(ct).ConfigureAwait(false);
        return new Releaser(sem);
    }

    private sealed class Releaser(SemaphoreSlim sem) : IDisposable
    {
        public void Dispose() => sem.Release();
    }

    public IReadOnlyList<EdgeLabPendingOrder> PendingOn(string symbol)
    {
        lock (_gate)
            return _pending.Values.Where(p => string.Equals(p.Symbol, symbol, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    public IReadOnlyList<EdgeLabPendingOrder> PendingFor(string strategy)
    {
        lock (_gate)
            return _pending.Values.Where(p => string.Equals(p.Strategy, strategy, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    /// <summary>Insert or replace. Throws when it cannot be persisted, so callers do not submit unrecorded orders.</summary>
    public void Put(EdgeLabPendingOrder order)
    {
        lock (_gate) { _pending[order.ClientOrderId] = order; Save(); }
    }

    public void Remove(string clientOrderId)
    {
        lock (_gate) { if (_pending.Remove(clientOrderId)) Save(); }
    }

    /// <summary>True at most once per hour and key.</summary>
    public bool ShouldAlert(string key)
    {
        var now = _utcNow();
        if (_lastAlertUtc.TryGetValue(key, out var last) && now - last < TimeSpan.FromHours(1)) return false;
        _lastAlertUtc[key] = now;
        return true;
    }

    /// <summary>
    /// Target notional allowed while entries are halted: only a move from <paramref name="current"/>
    /// toward zero. A flip is cut at flat.
    /// </summary>
    public static decimal ReduceOnlyTarget(decimal current, decimal target)
    {
        if (current == 0m) return 0m;
        if (Math.Sign(target) != Math.Sign(current)) return 0m;
        return Math.Abs(target) < Math.Abs(current) ? target : current;
    }

    /// <summary>
    /// Quantity on the exchange that no strategy owns. Zero for single-owner symbols, where
    /// <see cref="EdgeLabLivePositionBook.Resolve"/> assigns the whole position to that owner.
    /// </summary>
    public static decimal Drift(EdgeLabLivePositionBook book, string symbol, decimal exchangeQty)
    {
        var owners = book.OwnersOf(symbol);
        return owners.Count <= 1 ? 0m : exchangeQty - owners.Sum(o => book.Get(o, symbol));
    }

    /// <summary>
    /// One settlement attempt. Order: (1) ask the venue by client id; (2) cancel what is still open and
    /// ask again; (3) after <see cref="ChecksBeforeFallback"/> unanswered checks, cancel and attribute
    /// the position change since submit to this order. Call while holding the symbol lock.
    /// </summary>
    public async Task<PendingResolution> ReconcileAsync(
        EdgeLabPendingOrder order,
        IExchangeOrderResolver? resolver,
        IExchangePositionReader positions,
        EdgeLabLivePositionBook book,
        CancellationToken ct)
    {
        order = order with { Checks = order.Checks + 1 };
        var ids = order.VenueClientIds.Length > 0 ? order.VenueClientIds : new[] { order.ClientOrderId };

        var state = VenueOrderState.Unknown;
        if (resolver is not null)
        {
            (state, order) = await QueryAsync(resolver, ids, order, book, ct).ConfigureAwait(false);
            if (state == VenueOrderState.Closed) return Done(order, PendingResolution.ResolvedByQuery);
        }
        Put(order);

        var mayFallBack = order.Checks >= ChecksBeforeFallback;
        if (resolver is null || (state != VenueOrderState.Open && !mayFallBack))
            return PendingResolution.StillUnknown;

        var notResting = true;
        foreach (var id in ids)
            notResting &= await resolver.CancelOrderByClientIdAsync(order.Symbol, id, ct).ConfigureAwait(false);

        (state, order) = await QueryAsync(resolver, ids, order, book, ct).ConfigureAwait(false);
        if (state == VenueOrderState.Closed) return Done(order, PendingResolution.ResolvedByQuery);
        Put(order);

        // Attribution needs: no resting order, and no other unknown order that could own the change.
        if (!mayFallBack || !notResting || PendingOn(order.Symbol).Count > 1)
            return PendingResolution.StillUnknown;

        var (ok, snapshots) = await positions.TryGetOpenPositionsAsync(ct).ConfigureAwait(false);
        if (!ok) return PendingResolution.StillUnknown;
        var exchangeQty = snapshots.Where(p => p.Symbol == order.Symbol).Sum(p => (p.IsLong ? 1m : -1m) * p.Quantity);

        var single = book.OwnersOf(order.Symbol).Count <= 1;
        var change = single
            ? exchangeQty - order.ExchangeQtyBefore - order.Direction * order.AppliedQty
            : Drift(book, order.Symbol, exchangeQty) - order.DriftBefore;
        var unrecorded = Math.Min(change * order.Direction, order.RequestedQty - order.AppliedQty);

        if (unrecorded > order.RequestedQty * 0.05m)
        {
            if (single) book.Resolve(order.Strategy, order.Symbol, exchangeQty, out _);
            else book.ApplyFill(order.Strategy, order.Symbol, order.Direction * unrecorded);
            return Done(order, PendingResolution.ResolvedFromPosition);
        }

        if (state == VenueOrderState.NotFound && UtcNow - order.CreatedUtc >= NotFoundReleaseAfter)
            return Done(order, PendingResolution.ReleasedAsNotPlaced);

        return PendingResolution.StillUnknown;
    }

    private PendingResolution Done(EdgeLabPendingOrder order, PendingResolution how)
    {
        Remove(order.ClientOrderId);
        return how;
    }

    /// <summary>Combined state of every venue order behind one signal; newly seen fills go to the book.</summary>
    private static async Task<(VenueOrderState, EdgeLabPendingOrder)> QueryAsync(
        IExchangeOrderResolver resolver, string[] ids, EdgeLabPendingOrder order,
        EdgeLabLivePositionBook book, CancellationToken ct)
    {
        var reports = new List<VenueOrderReport>(ids.Length);
        foreach (var id in ids)
            reports.Add(await resolver.QueryOrderAsync(order.Symbol, id, ct).ConfigureAwait(false));

        var filled = reports.Sum(r => r.FilledQuantity);
        if (filled > order.AppliedQty)
        {
            book.ApplyFill(order.Strategy, order.Symbol, order.Direction * (filled - order.AppliedQty));
            order = order with { AppliedQty = filled };
        }

        var state = reports.Any(r => r.State == VenueOrderState.Unknown) ? VenueOrderState.Unknown
            : reports.Any(r => r.State == VenueOrderState.Open) ? VenueOrderState.Open
            : reports.Any(r => r.State == VenueOrderState.NotFound) ? VenueOrderState.NotFound
            : VenueOrderState.Closed;
        return (state, order);
    }

    private void Save()
    {
        // A corrupt file is kept for the operator: overwriting it would silently lift the halt.
        if (_path is null || IsCorrupt) return;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_pending.Values.ToList(), new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, _path, overwrite: true);
    }
}
