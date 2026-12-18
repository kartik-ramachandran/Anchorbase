using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Anchorbase.Tests;

/// <summary>Signed anchors of the audit chain's head, published outside the database; and the quick scheduled check.</summary>
public sealed class AnchorTests(TestHost host) : IClassFixture<TestHost>
{
    private static async Task<TestHost.NewProject> NotesAsync(TestHost host)
    {
        var p = await host.CreateProjectAsync("Anchors");
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", new { name = "invoices", fields = new object[] { new { name = "total", type = "number" } } })).EnsureSuccessStatusCode();
        for (var i = 1; i <= 3; i++)
            (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/invoices/records", new { id = $"i{i}", data = new { total = i * 100 } })).EnsureSuccessStatusCode();
        return p;
    }

    [Fact]
    public async Task An_anchor_is_signed_published_and_checkable_without_this_server()
    {
        var p = await NotesAsync(host);
        var res = await p.Owner.PostAsync($"/v1/projects/{p.Id}/audit/anchors", null);
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var anchor = await res.Json();
        var head = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}")).Json();
        Assert.Equal(head["lastSeq"]!.GetValue<long>(), anchor["seq"]!.GetValue<long>());

        // Anyone can check it with the published public key alone.
        var jwks = await (await host.CreateClient().GetAsync("/.well-known/anchorbase-anchor-keys")).Json();
        var jwk = jwks["keys"]!.AsArray().Single(k => k!["kid"]!.GetValue<string>() == anchor["keyId"]!.GetValue<string>())!;
        using var key = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = AnchorKeys.FromBase64Url(jwk["x"]!.GetValue<string>()), Y = AnchorKeys.FromBase64Url(jwk["y"]!.GetValue<string>()) },
        });
        Assert.True(key.VerifyData(Encoding.UTF8.GetBytes(anchor["payload"]!.GetValue<string>()),
            AnchorKeys.FromBase64Url(anchor["signature"]!.GetValue<string>()), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

        // Published as a file of its own, and never replaced.
        var file = Path.Combine(host.StorageRoot, "anchors", p.Id, $"{anchor["seq"]!.GetValue<long>():D12}.json");
        Assert.True(File.Exists(file));
        Assert.Contains(anchor["signature"]!.GetValue<string>(), await File.ReadAllTextAsync(file));
        var again = await (await p.Owner.PostAsync($"/v1/projects/{p.Id}/audit/anchors", null)).Json();
        Assert.Equal(anchor["signature"]!.GetValue<string>(), again["signature"]!.GetValue<string>());

        var verify = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit/anchors/verify")).Json();
        Assert.True(verify["valid"]!.GetValue<bool>(), verify.ToJsonString());
        Assert.Equal(1, verify["published"]!.GetValue<int>());
    }

    [Fact]
    public async Task Rewriting_the_whole_log_consistently_is_caught_by_the_anchors()
    {
        var p = await NotesAsync(host);
        (await p.Owner.PostAsync($"/v1/projects/{p.Id}/audit/anchors", null)).EnsureSuccessStatusCode();

        // Someone with the database changes an invoice in the log and recomputes every hash after it, and the head:
        // the chain alone now looks perfect.
        host.WithDb(p.Id, db =>
        {
            var entries = db.AuditEntries.Where(e => e.ProjectId == p.Id).OrderBy(e => e.Seq).ToList();
            var target = entries.First(e => e.RecordId == "i2" && e.Action == "record.created");
            target.AfterJson = target.AfterJson!.Replace("200", "20");
            var prev = AuditChain.Genesis;
            foreach (var e in entries)
            {
                e.PrevHash = prev;
                e.Hash = AuditChain.Hash(e);
                prev = e.Hash;
            }

            var project = db.Projects.Single(x => x.Id == p.Id);
            project.LastAuditHash = prev;
            var row = db.Records.Single(r => r.ProjectId == p.Id && r.Id == "i2");
            row.DataJson = row.DataJson!.Replace("200", "20");
            db.SaveChanges();
        });
        var chain = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit/verify")).Json();
        Assert.True(chain["valid"]!.GetValue<bool>());

        var anchors = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit/anchors/verify")).Json();
        Assert.False(anchors["valid"]!.GetValue<bool>());
        Assert.Contains(anchors["problems"]!.AsArray(), x => x!.GetValue<string>().Contains("the log was rewritten"));

        // Deleting the anchors from the database does not help: the published copies remain.
        host.WithDb(p.Id, db => db.AuditAnchors.Where(a => a.ProjectId == p.Id).ExecuteDelete());
        anchors = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit/anchors/verify")).Json();
        Assert.False(anchors["valid"]!.GetValue<bool>());
        Assert.Contains(anchors["problems"]!.AsArray(), x => x!.GetValue<string>().Contains("missing from the database"));
    }

    [Fact]
    public async Task The_scheduled_check_is_quick_between_full_ones_and_anchors_the_head()
    {
        using var h = new TestHost();
        var p = await NotesAsync(h);
        var worker = h.Services.GetRequiredService<GovernanceWorker>();
        await worker.RunOnceAsync(CancellationToken.None);
        var gov = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/governance")).Json();
        Assert.NotNull(gov["lastFullVerifiedAt"]);
        Assert.Single((await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit/anchors")).Json()).AsArray());

        // More work, and the next check is due: this time only the new entries are walked.
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/invoices/records", new { id = "i9", data = new { total = 900 } })).EnsureSuccessStatusCode();
        h.WithDb(p.Id, db => db.Governance.Where(g => g.ProjectId == p.Id).ExecuteUpdate(u => u.SetProperty(g => g.LastVerifiedAt, DateTime.UtcNow.AddDays(-2))));
        await worker.RunOnceAsync(CancellationToken.None);
        var audit = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit?limit=500")).Json()).AsArray();
        var checks = audit.Where(e => e!["action"]!.GetValue<string>() == "audit.checked").Select(e => e!["detail"]!.GetValue<string>()).ToList();
        Assert.StartsWith("Full check: all accounted for", checks[0]);
        Assert.StartsWith("Entries since", checks[1]);
        Assert.Equal(2, (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit/anchors")).Json()).AsArray().Count);

        // The quick check still notices an older entry changed since it was checked.
        h.WithDb(p.Id, db =>
        {
            var last = db.Governance.Single(g => g.ProjectId == p.Id).LastVerifiedSeq;
            db.AuditEntries.Where(e => e.ProjectId == p.Id && e.Seq == last).ExecuteUpdate(u => u.SetProperty(e => e.Hash, new string('f', 64)));
            db.Governance.Where(g => g.ProjectId == p.Id).ExecuteUpdate(u => u.SetProperty(g => g.LastVerifiedAt, DateTime.UtcNow.AddDays(-2)));
        });
        await worker.RunOnceAsync(CancellationToken.None);
        gov = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/governance")).Json();
        Assert.False(gov["lastVerifyValid"]!.GetValue<bool>());
    }
}
