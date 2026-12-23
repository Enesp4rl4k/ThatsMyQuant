using ThatsMyQuant.Contracts.Models;

namespace ThatsMyQuant.Contracts.Helpers;

/// <summary>
/// Signal-metadata channel between a venue adapter and the caller of <c>ExecuteOrderAsync</c>.
/// It survives an exception, which a returned <c>Trade</c> does not.
/// </summary>
public static class VenueOrderTracking
{
    /// <summary>"true" while an order of this signal may still be open or its outcome is unknown.</summary>
    public const string OpenKey = "VenueOrderOpen";
    /// <summary>Comma-separated client order ids sent to the venue and not definitively rejected.</summary>
    public const string ClientIdsKey = "VenueClientOrderIds";

    public static void SetOpen(Signal signal, bool open) => signal.Metadata[OpenKey] = open ? "true" : "false";

    public static bool IsOpen(Signal signal) =>
        signal.Metadata.TryGetValue(OpenKey, out var v) && v == "true";

    public static IReadOnlyList<string> ClientIds(Signal signal) =>
        signal.Metadata.TryGetValue(ClientIdsKey, out var v)
            ? v.Split(',', StringSplitOptions.RemoveEmptyEntries)
            : Array.Empty<string>();

    public static void AddClientId(Signal signal, string id) =>
        signal.Metadata[ClientIdsKey] = string.Join(',', ClientIds(signal).Append(id).Distinct());

    public static void RemoveClientId(Signal signal, string id) =>
        signal.Metadata[ClientIdsKey] = string.Join(',', ClientIds(signal).Where(x => x != id));
}
