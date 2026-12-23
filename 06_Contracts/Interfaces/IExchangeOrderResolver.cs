namespace ThatsMyQuant.Contracts.Interfaces;

/// <summary>What the venue says about one order, looked up by client order id.</summary>
public enum VenueOrderState
{
    /// <summary>The query failed or gave no usable answer. Says nothing about the order.</summary>
    Unknown,
    /// <summary>The venue answered "no such order". Weak evidence: a just-placed order can be invisible for a while.</summary>
    NotFound,
    /// <summary>Still on the book (no fill or partial fill).</summary>
    Open,
    /// <summary>Filled or cancelled: the filled quantity is final.</summary>
    Closed
}

/// <param name="FilledQuantity">Cumulative filled quantity in base-asset units.</param>
public sealed record VenueOrderReport(VenueOrderState State, decimal FilledQuantity);

/// <summary>Venue capability used to settle orders whose outcome was not known at submit time.</summary>
public interface IExchangeOrderResolver
{
    Task<VenueOrderReport> QueryOrderAsync(string symbol, string clientOrderId, CancellationToken cancellationToken = default);

    /// <summary>True when the order is certainly not resting any more (cancel accepted, or the venue says it is not open).</summary>
    Task<bool> CancelOrderByClientIdAsync(string symbol, string clientOrderId, CancellationToken cancellationToken = default);
}
