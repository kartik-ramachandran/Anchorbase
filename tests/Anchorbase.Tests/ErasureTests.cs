using System.Net;
using System.Net.Http.Json;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace Anchorbase.Tests;

/// <summary>Erasing a person's data on request, without breaking the audit chain.</summary>
public sealed class ErasureTests(TestHost host) : IClassFixture<TestHost>
{
    private static async Task<TestHost.NewProject> CustomersAsync(TestHost host)
    {
        var p = await host.CreateProjectAsync("Erasure");
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", new
        {
            name = "customers",
            fields = new object[] { new { name = "name", type = "string" }, new { name = "email", type = "string" }, new { name = "credit_limit", type = "number" } },
        })).EnsureSuccessStatusCode();
        foreach (var id in new[] { "c1", "c2" })
            (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/customers/records",
                new { id, data = new { name = $"Person {id}", email = $"{id}@example.test", credit_limit = 5000 } })).EnsureSuccessStatusCode();
        (await p.Owner.PatchAsJsonAsync($"/v1/projects/{p.Id}/collections/customers/records/c1", new { data = new { credit_limit = 6000 } })).EnsureSuccessStatusCode();
        return p;
    }

    [Fact]
    public async Task A_record_is_erased_and_the_chain_still_verifies()
    {
        var p = await CustomersAsync(host);
        var agent = await host.CreateAgentAsync(p, new { name = "agent", kind = "agent", grants = new[] { new { collection = "customers", read = true, write = true, requireApproval = true } } });
        (await agent.PatchAsJsonAsync($"/v1/projects/{p.Id}/collections/customers/records/c1", new { data = new { credit_limit = 9000 }, reason = "x" })).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.UnprocessableEntity,
            (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/erase", new { collection = "customers", ids = new[] { "c1" } })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await agent.PostAsJsonAsync($"/v1/projects/{p.Id}/erase", new { collection = "customers", ids = new[] { "c1" }, reason = "x" })).StatusCode);

        var res = await (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/erase", new { collection = "customers", ids = new[] { "c1" }, reason = "Request ER-1042" })).Json();
        var erased = res["erased"]![0]!;
        Assert.True(erased["entries"]!.GetValue<int>() >= 2, erased.ToJsonString()); // Created, updated, and the proposal's own entries.
        Assert.Equal(1, erased["proposals"]!.GetValue<int>());
        Assert.True(erased["rowDeleted"]!.GetValue<bool>());

        // Gone from the table, from history and from the proposal; the other customer is untouched.
        Assert.Equal(HttpStatusCode.NotFound, (await p.Owner.GetAsync($"/v1/projects/{p.Id}/collections/customers/records/c1")).StatusCode);
        var audit = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit?limit=500")).Json()).AsArray();
        var about = audit.Where(e => e!["recordId"]?.GetValue<string>() == "c1").ToList();
        Assert.DoesNotContain("c1@example.test", string.Join("", about.Select(e => e!.ToJsonString())));
        Assert.Contains(about, e => e!["action"]!.GetValue<string>() == "record.erased" && e["detail"]!.GetValue<string>() == "Request ER-1042");
        Assert.All(about.Where(e => e!["action"]!.GetValue<string>() != "record.erased" && (e["before"] is not null || e["after"] is not null)),
            e => Assert.Fail($"Data left in {e!["action"]}"));
        Assert.All(about.Where(e => e!["action"]!.GetValue<string>().StartsWith("record.") && e["action"]!.GetValue<string>() != "record.erased"),
            e => Assert.NotNull(e!["erasedAt"]));
        var proposals = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/proposals?status=rejected")).Json()).AsArray();
        Assert.Equal("The record was erased.", proposals.Single()!["decisionNote"]!.GetValue<string>());
        Assert.Equal(5000m, (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/collections/customers/records/c2")).Json())["data"]!["credit_limit"]!.GetValue<decimal>());

        var verify = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit/verify")).Json();
        Assert.True(verify["valid"]!.GetValue<bool>(), verify.ToJsonString());
        Assert.Equal(erased["entries"]!.GetValue<int>(), verify["erased"]!.GetValue<int>());
        Assert.Equal(0, verify["erasedUnchecked"]!.GetValue<int>());
    }

    [Fact]
    public async Task Data_removed_from_the_log_without_an_erasure_is_caught()
    {
        var p = await CustomersAsync(host);
        // Someone with database access empties an entry and marks it erased, keeping its digests so the hash still fits.
        host.WithDb(p.Id, db =>
        {
            var e = db.AuditEntries.Single(x => x.ProjectId == p.Id && x.RecordId == "c2" && x.Action == "record.created");
            e.BeforeDigest = AuditChain.Digest(e.BeforeJson);
            e.AfterDigest = AuditChain.Digest(e.AfterJson);
            e.AfterJson = null;
            e.ErasedAt = DateTime.UtcNow;
            db.SaveChanges();
        });
        var verify = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit/verify")).Json();
        Assert.False(verify["valid"]!.GetValue<bool>());
        Assert.Contains("no erasure of it is on record", verify["problem"]!.GetValue<string>());

        // And digests left in place of data on an entry that was never erased do not pass either.
        host.WithDb(p.Id, db => db.AuditEntries.Where(x => x.ProjectId == p.Id && x.RecordId == "c2")
            .ExecuteUpdate(u => u.SetProperty(x => x.ErasedAt, (DateTime?)null)));
        verify = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit/verify")).Json();
        Assert.False(verify["valid"]!.GetValue<bool>());
    }

    [Fact]
    public void Entries_from_before_digests_keep_their_place_and_are_counted()
    {
        // A chain of old-format entries (hashed over the JSON itself); the second is erased, with the erasure on record.
        var project = new Project { Id = "p1" };
        var entries = new List<AuditEntry>();
        AuditEntry Add(string action, string? after, int format = 0)
        {
            var e = new AuditEntry
            {
                ProjectId = "p1", Seq = entries.Count + 1, At = new DateTime(2026, 1, 1, 0, 0, entries.Count, DateTimeKind.Utc), ActorId = "k", ActorName = "k",
                ActorKind = "owner", Action = action, Collection = "customers", RecordId = "c1", AfterJson = after, Format = format,
                PrevHash = entries.Count == 0 ? AuditChain.Genesis : entries[^1].Hash,
            };
            e.Hash = AuditChain.Hash(e);
            entries.Add(e);
            return e;
        }

        Add("record.created", """{"email":"a@example.test"}""");
        var second = Add("record.updated", """{"email":"b@example.test"}""");
        Add("record.erased", """{"seqs":[2]}""", format: 1);
        second.AfterJson = null;
        second.ErasedAt = DateTime.UtcNow;
        project.LastSeq = 3;
        project.LastAuditHash = entries[^1].Hash;

        var result = AuditChain.Verify(entries, project);
        Assert.True(result.Valid, result.Problem);
        Assert.Equal(1, result.Erased);
        Assert.Equal(1, result.ErasedUnchecked);

        // Its link to the chain is still checked: changing what came before it is caught.
        entries[0].AfterJson = """{"email":"c@example.test"}""";
        Assert.False(AuditChain.Verify(entries, project).Valid);
    }
}
