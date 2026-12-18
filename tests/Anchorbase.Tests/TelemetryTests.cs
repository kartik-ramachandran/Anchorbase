using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;

namespace Anchorbase.Tests;

/// <summary>Health checks for probes, and the metrics Anchorbase reports.</summary>
public sealed class TelemetryTests(TestHost host) : IClassFixture<TestHost>
{
    [Fact]
    public async Task Readiness_checks_the_databases_and_storage()
    {
        var anon = host.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync("/health")).StatusCode);
        var ready = await anon.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        var body = await ready.Json();
        Assert.Equal("healthy", body["status"]!.GetValue<string>());
        foreach (var check in new[] { "database", "control", "storage" })
            Assert.Equal("healthy", body["checks"]![check]!["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task Changes_refusals_and_write_times_are_measured()
    {
        var seen = new ConcurrentBag<(string Instrument, string Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) => { if (instrument.Meter.Name == "Anchorbase") l.EnableMeasurementEvents(instrument); };
        listener.SetMeasurementEventCallback<long>((i, _, tags, _) => seen.Add((i.Name, string.Join(',', tags.ToArray().Select(t => $"{t.Key}={t.Value}")))));
        listener.SetMeasurementEventCallback<double>((i, _, tags, _) => seen.Add((i.Name, string.Join(',', tags.ToArray().Select(t => $"{t.Key}={t.Value}")))));
        listener.Start();

        var p = await host.CreateProjectAsync("Metrics");
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", new { name = "items", fields = new object[] { new { name = "status", type = "string" } } })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/items/records", new { id = "a", data = new { status = "open" } })).EnsureSuccessStatusCode();
        (await p.Owner.PutAsJsonAsync($"/v1/projects/{p.Id}/governance", new { policies = new[] { new { name = "No closing", table = "items", when = new[] { new { field = "status", op = "eq", value = "closed" } }, action = "deny" } } })).EnsureSuccessStatusCode();
        var agent = await host.CreateAgentAsync(p, new { name = "agent", kind = "agent", grants = new[] { new { collection = "items", read = true, write = true, requireApproval = false } } });
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.PatchAsJsonAsync($"/v1/projects/{p.Id}/collections/items/records/a", new { data = new { status = "closed" } })).StatusCode);

        Assert.Contains(seen, m => m.Instrument == "anchorbase.audit.entries" && m.Tags.Contains("action=record.created") && m.Tags.Contains("actor=owner"));
        Assert.Contains(seen, m => m.Instrument == "anchorbase.writes.refused" && m.Tags == "reason=policy");
        Assert.Contains(seen, m => m.Instrument == "anchorbase.write.duration");
    }

    [Fact]
    public async Task With_telemetry_on_the_server_still_serves_when_the_collector_is_not_there()
    {
        using var on = new TestHost { Settings = { ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://127.0.0.1:9", ["OTEL_SERVICE_NAME"] = "anchorbase-test" } };
        var p = await on.CreateProjectAsync("Telemetry on");
        Assert.Equal(HttpStatusCode.OK, (await p.Owner.GetAsync($"/v1/projects/{p.Id}")).StatusCode);
    }
}
