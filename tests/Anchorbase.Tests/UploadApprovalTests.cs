using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;

namespace Anchorbase.Tests;

/// <summary>An agent's upload or file delete that needs approval waits for a person, and nothing changes before.</summary>
public sealed class UploadApprovalTests(TestHost host) : IClassFixture<TestHost>
{
    private static ByteArrayContent Text(string s)
    {
        var c = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(s));
        c.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        return c;
    }

    private async Task<int> BlobCountAsync(string projectId)
    {
        var blobs = host.Services.GetRequiredService<Anchorbase.Api.Storage.IBlobStore>();
        var n = 0;
        await foreach (var _ in blobs.ListAsync($"{projectId}/", CancellationToken.None)) n++;
        return n;
    }

    [Fact]
    public async Task A_held_upload_is_seen_by_the_approver_and_becomes_a_file_only_when_approved()
    {
        var p = await host.CreateProjectAsync("Held uploads");
        var api = $"/v1/projects/{p.Id}";
        (await p.Owner.PostAsJsonAsync($"{api}/buckets", new { name = "receipts" })).EnsureSuccessStatusCode();
        var agent = await host.CreateAgentAsync(p, new
        {
            name = "expenses bot", kind = "agent",
            grants = new[] { new { collection = "bucket:receipts", read = true, write = true, delete = true, requireApproval = true } },
        });

        var request = new HttpRequestMessage(HttpMethod.Put, $"{api}/buckets/receipts/files/2026/R-17.txt") { Content = Text("Kauri Hardware, $120.00") };
        request.Headers.Add("x-reason", "Receipt for invoice INV-17.");
        var held = await agent.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, held.StatusCode);
        var proposal = (await held.Json())["proposal"]!;
        Assert.Equal("upload", proposal["operation"]!.GetValue<string>());
        Assert.Equal("Receipt for invoice INV-17.", proposal["reason"]!.GetValue<string>());
        var id = proposal["id"]!.GetValue<string>();

        // Not a file yet: not listed, not readable.
        Assert.Empty((await (await p.Owner.GetAsync($"{api}/buckets/receipts/files")).Json()).AsArray());
        Assert.Equal(HttpStatusCode.NotFound, (await p.Owner.GetAsync($"{api}/buckets/receipts/files/2026/R-17.txt")).StatusCode);

        // The approver can look at it first; the agent cannot open it this way.
        var preview = await p.Owner.GetAsync($"{api}/proposals/{id}/file");
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        Assert.Equal("Kauri Hardware, $120.00", await preview.Content.ReadAsStringAsync());
        Assert.Equal("application/octet-stream", preview.Content.Headers.ContentType!.MediaType); // Downloaded, never shown as a page.
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.GetAsync($"{api}/proposals/{id}/file")).StatusCode);

        // Approved: the file is there, uploaded as the approver, with the agent named.
        var approved = await (await p.Owner.PostAsJsonAsync($"{api}/proposals/{id}/approve", new { note = "Matches the invoice." })).Json();
        Assert.Equal("applied", approved["proposal"]!["status"]!.GetValue<string>());
        Assert.Equal("Kauri Hardware, $120.00", await p.Owner.GetStringAsync($"{api}/buckets/receipts/files/2026/R-17.txt"));
        var audit = (await (await p.Owner.GetAsync($"{api}/audit")).Json()).AsArray();
        var uploaded = audit.Single(e => e!["action"]!.GetValue<string>() == "file.uploaded")!;
        Assert.Equal("owner", uploaded["actorKind"]!.GetValue<string>());
        Assert.Contains("expenses bot", uploaded["detail"]!.GetValue<string>());

        // A delete waits too.
        var del = await agent.DeleteAsync($"{api}/buckets/receipts/files/2026/R-17.txt");
        Assert.Equal(HttpStatusCode.Accepted, del.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await p.Owner.GetAsync($"{api}/buckets/receipts/files/2026/R-17.txt")).StatusCode);
        var delId = (await del.Json())["proposal"]!["id"]!.GetValue<string>();
        (await p.Owner.PostAsync($"{api}/proposals/{delId}/approve", null)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NotFound, (await p.Owner.GetAsync($"{api}/buckets/receipts/files/2026/R-17.txt")).StatusCode);
    }

    [Fact]
    public async Task A_rejected_or_withdrawn_upload_leaves_nothing_behind()
    {
        var p = await host.CreateProjectAsync("Held uploads rejected");
        var api = $"/v1/projects/{p.Id}";
        (await p.Owner.PostAsJsonAsync($"{api}/buckets", new { name = "receipts" })).EnsureSuccessStatusCode();
        var agent = await host.CreateAgentAsync(p, new
        {
            name = "expenses bot", kind = "agent", grants = new[] { new { collection = "bucket:receipts", read = true, write = true, requireApproval = true } },
        });

        var first = await (await agent.PutAsync($"{api}/buckets/receipts/files/a.txt", Text("one"))).Json();
        var second = await (await agent.PutAsync($"{api}/buckets/receipts/files/b.txt", Text("two"))).Json();
        Assert.Equal(2, await BlobCountAsync(p.Id));

        (await p.Owner.PostAsJsonAsync($"{api}/proposals/{first["proposal"]!["id"]!.GetValue<string>()}/reject", new { note = "Wrong receipt." })).EnsureSuccessStatusCode();
        var withdraw = await agent.PostAsync($"{api}/proposals/{second["proposal"]!["id"]!.GetValue<string>()}/withdraw", null);
        Assert.True(withdraw.IsSuccessStatusCode, await withdraw.Content.ReadAsStringAsync());
        Assert.Equal(0, await BlobCountAsync(p.Id));
        Assert.Equal(HttpStatusCode.Gone, (await p.Owner.GetAsync($"{api}/proposals/{first["proposal"]!["id"]!.GetValue<string>()}/file")).StatusCode);
        Assert.Empty((await (await p.Owner.GetAsync($"{api}/buckets/receipts/files")).Json()).AsArray());
    }
}
