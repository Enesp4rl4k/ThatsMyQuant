using FluentAssertions;
using Microsoft.Extensions.Configuration;
using ThatsMyQuant.Application.Observability;
using ThatsMyQuant.Application.Strategy;
using ThatsMyQuant.Bot;
using Xunit;

namespace ThatsMyQuant.Tests.Worker;

public class AlertHealthTests
{
    private static IConfiguration Cfg(string? token, string? chat)
    {
        var d = new Dictionary<string, string?>();
        if (token is not null) d["Telegram:BotToken"] = token;
        if (chat is not null) d["Telegram:ChatId"] = chat;
        return new ConfigurationBuilder().AddInMemoryCollection(d).Build();
    }

    [Fact]
    public void No_settings_is_off_with_clear_reason()
    {
        var h = AlertHealth.FromConfiguration(Cfg(null, null));
        h.Configured.Should().BeFalse();
        h.Describe().Should().Be("Alerts=OFF(no telegram settings)");
    }

    [Fact]
    public void Empty_strings_from_launcher_env_count_as_missing()
    {
        // Launch-PaperTrade-Clean.ps1 exports empty Telegram__* env vars when the file is absent.
        AlertHealth.FromConfiguration(Cfg("", "  ")).Describe()
            .Should().Be("Alerts=OFF(no telegram settings)");
    }

    [Fact]
    public void Token_only_or_chat_only_is_off_with_specific_reason()
    {
        AlertHealth.FromConfiguration(Cfg("x", null)).Describe().Should().Be("Alerts=OFF(no telegram chat id)");
        AlertHealth.FromConfiguration(Cfg(null, "1")).Describe().Should().Be("Alerts=OFF(no telegram bot token)");
    }

    [Fact]
    public void Both_present_is_on()
    {
        var h = AlertHealth.FromConfiguration(Cfg("tok", "123"));
        h.Configured.Should().BeTrue();
        h.Describe().Should().Be("Alerts=ON");
    }

    [Fact]
    public void Output_never_contains_the_token_or_chat_values()
    {
        const string token = "SECRET-TOKEN-VALUE-987";
        const string chat = "55501234";
        var h = AlertHealth.FromConfiguration(Cfg(token, chat));
        h.RecordDropped();
        var text = h.Describe() + "|" + h.FormatHeartbeat();
        text.Should().NotContain(token).And.NotContain(chat);

        var off = AlertHealth.FromConfiguration(Cfg(token, null));
        (off.Describe() + off.FormatHeartbeat()).Should().NotContain(token);
    }

    [Fact]
    public void Dropped_counter_counts_and_appears_in_heartbeat_segment()
    {
        var h = AlertHealth.FromConfiguration(Cfg(null, null));
        h.DroppedCount.Should().Be(0);
        h.FormatHeartbeat().Should().Be("Alerts=OFF(no telegram settings) alertsDropped=0");
        h.RecordDropped(); h.RecordDropped(); h.RecordDropped();
        h.DroppedCount.Should().Be(3);
        h.FormatHeartbeat().Should().Be("Alerts=OFF(no telegram settings) alertsDropped=3");
    }

    [Fact]
    public async Task Counter_is_thread_safe()
    {
        var h = AlertHealth.FromConfiguration(Cfg(null, null));
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < 1000; i++) h.RecordDropped();
        })));
        h.DroppedCount.Should().Be(8000);
    }

    [Fact]
    public void Dropped_alerts_are_mirrored_into_telemetry_and_prometheus_output()
    {
        using var telemetry = new OperationalTelemetry("AlertHealthTest");
        var h = AlertHealth.FromConfiguration(Cfg(null, null), telemetry);
        h.RecordDropped(); h.RecordDropped();

        telemetry.GetSnapshot().AlertsDroppedTotal.Should().Be(2);

        var text = PrometheusMetricsFormatter.Format(new ServiceRuntimeState("AlertHealthTest"), telemetry);
        text.Should().Contain("# TYPE tmq_alerts_dropped_total counter");
        text.Should().Contain("tmq_alerts_dropped_total{service=\"AlertHealthTest\"} 2");
    }
}
