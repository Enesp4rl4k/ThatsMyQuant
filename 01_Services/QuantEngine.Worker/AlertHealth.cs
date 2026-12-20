using Microsoft.Extensions.Configuration;
using ThatsMyQuant.Application.Observability;

namespace ThatsMyQuant.Bot;

/// <summary>
/// Makes alert delivery health visible. Before this existed Telegram alerting could be silently
/// off (telegram_settings.json missing) and the only trace was a debug-level log line; the
/// watchdog log showed 8,395 dropped alerts that nobody saw.
///
/// Reports only PRESENCE of the Telegram bot token / chat id — never their values.
/// Counts alerts that could not be delivered (not configured, or the send failed) in-process and
/// mirrors the count into <see cref="OperationalTelemetry"/> (Prometheus
/// <c>tmq_alerts_dropped_total</c>) when one is supplied.
/// </summary>
public sealed class AlertHealth
{
    private readonly OperationalTelemetry? _telemetry;
    private long _dropped;

    public AlertHealth(bool configured, string? reasonIfOff, OperationalTelemetry? telemetry = null)
    {
        Configured = configured;
        ReasonIfOff = configured ? null : (string.IsNullOrWhiteSpace(reasonIfOff) ? "not configured" : reasonIfOff);
        _telemetry = telemetry;
    }

    public bool Configured { get; }
    public string? ReasonIfOff { get; }
    public long DroppedCount => Interlocked.Read(ref _dropped);

    /// <summary>Inspect <c>Telegram:BotToken</c> / <c>Telegram:ChatId</c> presence only.</summary>
    public static AlertHealth FromConfiguration(IConfiguration cfg, OperationalTelemetry? telemetry = null)
    {
        var hasToken = !string.IsNullOrWhiteSpace(cfg["Telegram:BotToken"]);
        var hasChat = !string.IsNullOrWhiteSpace(cfg["Telegram:ChatId"]);
        if (hasToken && hasChat) return new AlertHealth(true, null, telemetry);
        var reason = !hasToken && !hasChat ? "no telegram settings"
            : !hasToken ? "no telegram bot token"
            : "no telegram chat id";
        return new AlertHealth(false, reason, telemetry);
    }

    /// <summary>Record one alert that never reached the operator.</summary>
    public void RecordDropped()
    {
        Interlocked.Increment(ref _dropped);
        _telemetry?.RecordAlertDropped();
    }

    /// <summary><c>Alerts=ON</c> or <c>Alerts=OFF(no telegram settings)</c>.</summary>
    public string Describe() => Configured ? "Alerts=ON" : $"Alerts=OFF({ReasonIfOff})";

    /// <summary>Heartbeat segment, e.g. <c>Alerts=OFF(no telegram settings) alertsDropped=12</c>.</summary>
    public string FormatHeartbeat() => $"{Describe()} alertsDropped={DroppedCount}";
}
