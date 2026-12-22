using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Anchorbase.Api.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Anchorbase.Tests;

/// <summary>Audit logs out to SIEMs: downloads as NDJSON or CEF, sinks that stream them, and the organisation's own log.</summary>
public sealed class SiemTests
{
    /// <summary>A collector that keeps what it is sent, and can be told to fail.</summary>
    private sealed class Collector : HttpMessageHandler
    {
        public readonly List<(string Url, string? Auth, string Type, string Body)> Received = [];
        public bool Down;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Down) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            Received.Add((request.RequestUri!.ToString(), request.Headers.Authorization?.ToString() ?? request.Headers.TryGetValues("DD-API-KEY", out var k) switch { true => k.First(), _ => null },
                request.Content!.Headers.ContentType!.MediaType!, await request.Content.ReadAsStringAsync(ct)));
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private static TestHost Host(Collector c) => new() { ExtraServices = s => s.AddHttpClient(Notifier.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => c) };

    [Fact]
    public async Task A_projects_log_streams_to_splunk_and_catches_up_after_an_outage()
    {
        var collector = new Collector();
        using var host = Host(collector);
        var p = await host.CreateProjectAsync("SIEM");
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", new { name = "invoices", fields = new object[] { new { name = "total", type = "number" } } })).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/audit/sinks", new { url = "http://collector.test/hec" })).StatusCode);
        var sink = await (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/audit/sinks", new
        {
            name = "Splunk", url = "https://collector.test/services/collector/event", format = "splunk", headerName = "Authorization", headerValue = "Splunk 00000000-test",
        })).Json();
        Assert.Null(sink["headerValue"]);

        var forwarder = host.Services.GetRequiredService<AuditForwarder>();
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/invoices/records", new { id = "i1", data = new { total = 98765.4321 } })).EnsureSuccessStatusCode();
        await forwarder.RunOnceAsync(CancellationToken.None);
        var batch = Assert.Single(collector.Received);
        Assert.Equal("Splunk 00000000-test", batch.Auth);
        // Only what happened after the sink was added (the sink's own entry and the new invoice), without row data.
        Assert.Contains("\"sourcetype\":\"anchorbase:project\"", batch.Body);
        Assert.Contains("record.created", batch.Body);
        Assert.DoesNotContain("collection.created", batch.Body);
        Assert.DoesNotContain("98765.4321", batch.Body); // A value no hash can contain by chance.

        // The collector is down: nothing is lost, and the next pass sends what was missed.
        collector.Down = true;
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/invoices/records", new { id = "i2", data = new { total = 240 } })).EnsureSuccessStatusCode();
        await forwarder.RunOnceAsync(CancellationToken.None);
        var sinks = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit/sinks")).Json()).AsArray();
        Assert.Contains("503", sinks.Single()!["lastError"]!.GetValue<string>());
        collector.Down = false;
        await forwarder.RunOnceAsync(CancellationToken.None);
        Assert.Equal(2, collector.Received.Count);
        Assert.Contains("\"recordId\":\"i2\"", collector.Received[1].Body);
        await forwarder.RunOnceAsync(CancellationToken.None);
        Assert.Equal(2, collector.Received.Count); // Nothing new, nothing sent.
    }

    [Fact]
    public async Task The_log_downloads_as_ndjson_or_cef()
    {
        using var host = new TestHost();
        var p = await host.CreateProjectAsync("Export");
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", new { name = "invoices", fields = new object[] { new { name = "total", type = "number" } } })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/invoices/records", new { id = "i1", data = new { total = 98765.4321 } })).EnsureSuccessStatusCode();
        var head = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}")).Json())["lastSeq"]!.GetValue<long>();

        var lines = (await p.Owner.GetStringAsync($"/v1/projects/{p.Id}/audit/export")).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(head, lines.Length);
        Assert.Equal("record.created", JsonNode.Parse(lines[^1])!["action"]!.GetValue<string>());
        Assert.Null(JsonNode.Parse(lines[^1])!["after"]);
        Assert.Contains("98765.4321", (await p.Owner.GetStringAsync($"/v1/projects/{p.Id}/audit/export?after={head - 1}&includeData=true")));

        var cef = (await p.Owner.GetStringAsync($"/v1/projects/{p.Id}/audit/export?format=cef")).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.StartsWith("CEF:0|Anchorbase|Anchorbase|1|record.created|record created|3|", cef[^1]);
        Assert.Contains("cs3=invoices", cef[^1]);
    }

    [Fact]
    public async Task The_organisation_keeps_its_own_log_and_streams_it()
    {
        var collector = new Collector();
        using var host = Host(collector);
        var (cookie, orgId) = await TwoRegions.SignUpAsync(host, $"o{Guid.NewGuid():N}"[..12] + "@tasman.test");
        var browser = TwoRegions.Browser(host, cookie);
        var sink = await browser.PostAsJsonAsync($"/v1/orgs/{orgId}/audit/sinks", new { url = "https://collector.test/intake", format = "datadog", headerName = "DD-API-KEY", headerValue = "dd-test" });
        Assert.Equal(HttpStatusCode.Created, sink.StatusCode);

        (await browser.PostAsJsonAsync($"/v1/orgs/{orgId}/invites", new { email = "new.person@tasman.test", role = "member" })).EnsureSuccessStatusCode();
        (await browser.PostAsJsonAsync($"/v1/orgs/{orgId}/projects", new { name = "Ledger" })).EnsureSuccessStatusCode();
        (await TwoRegions.Browser(host, null).PostAsJsonAsync("/auth/login", new { email = "nobody-" + orgId + "@tasman.test", password = "x" })).Dispose();

        var log = (await (await browser.GetAsync($"/v1/orgs/{orgId}/audit")).Json()).AsArray();
        var actions = log.Select(e => e!["action"]!.GetValue<string>()).ToList();
        Assert.Contains("member.signed_in", actions);
        Assert.Contains("audit.sink_added", actions);
        Assert.Contains("member.invited", actions);
        Assert.Contains("project.created", actions);
        Assert.Equal("new.person@tasman.test", log.First(e => e!["action"]!.GetValue<string>() == "member.invited")!["target"]!.GetValue<string>());

        await host.Services.GetRequiredService<AuditForwarder>().RunOnceAsync(CancellationToken.None);
        var batch = Assert.Single(collector.Received);
        Assert.Equal("dd-test", batch.Auth);
        var events = JsonNode.Parse(batch.Body)!.AsArray();
        Assert.Contains(events, e => e!["ddtags"]!.GetValue<string>().Contains("action:project.created"));

        var cef = await browser.GetStringAsync($"/v1/orgs/{orgId}/audit/export?format=cef");
        Assert.Contains("|member.invited|", cef);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.CreateClient().GetAsync($"/v1/orgs/{orgId}/audit")).StatusCode);
    }
}
