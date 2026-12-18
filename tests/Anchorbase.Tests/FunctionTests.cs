using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Anchorbase.Api.Functions;
using Microsoft.Extensions.DependencyInjection;

namespace Anchorbase.Tests;

/// <summary>Edge functions and cron: JavaScript that reads and writes the project through Anchorbase, audited.</summary>
public sealed class FunctionTests(TestHost host) : IClassFixture<TestHost>
{
    private async Task<TestHost.NewProject> ShopAsync()
    {
        var p = await host.CreateProjectAsync("Functions shop");
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", new
        {
            name = "orders", fields = new object[] { new { name = "item", type = "string" }, new { name = "qty", type = "integer" }, new { name = "status", type = "string" } },
        })).EnsureSuccessStatusCode();
        foreach (var (id, qty, status) in new[] { ("o1", 2, "open"), ("o2", 5, "open"), ("o3", 1, "sent") })
            (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/orders/records", new { id, data = new { item = "tea", qty, status } })).EnsureSuccessStatusCode();
        return p;
    }

    private static async Task<JsonNode> CreateAsync(TestHost.NewProject p, object body)
    {
        var res = await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/functions", body);
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
        return await res.Json();
    }

    [Fact]
    public async Task A_function_answers_requests_and_writes_through_the_audit_log()
    {
        var p = await ShopAsync();
        var api = $"/v1/projects/{p.Id}";
        (await p.Owner.PutAsJsonAsync($"{api}/function-secrets/GREETING", new { value = "kia ora" })).EnsureSuccessStatusCode();
        await CreateAsync(p, new
        {
            name = "close-order",
            code = """
                export default async (req, ctx) => {
                  const { id } = await req.json();
                  const before = await db.table('orders').get(id);
                  if (!before) return Response.json({ error: 'no such order' }, { status: 404 });
                  const done = await db.table('orders').update(id, { status: 'closed' });
                  const { rows } = await db.table('orders').list({ filter: 'status=eq.open' });
                  console.log('closed', id, 'by', ctx.caller ? ctx.caller.name : 'anyone');
                  return { greeting: secrets.GREETING, status: done.status, stillOpen: rows.length, trigger: ctx.trigger };
                };
                """,
        });

        // Called at its address with a key: the row changes as "Function close-order", in the audit log.
        var res = await p.Owner.PostAsJsonAsync($"{api}/functions/close-order/invoke", new { id = "o1" });
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
        var answer = await res.Json();
        Assert.Equal("kia ora", answer["greeting"]!.GetValue<string>());
        Assert.Equal("applied", answer["status"]!.GetValue<string>());
        Assert.Equal(1, answer["stillOpen"]!.GetValue<int>());
        Assert.Equal("request", answer["trigger"]!.GetValue<string>());
        var history = (await (await p.Owner.GetAsync($"{api}/collections/orders/records/o1/history")).Json()).AsArray();
        Assert.Contains(history, e => e!["actorName"]?.GetValue<string>() == "Function close-order" || e!["actor"]?["name"]?.GetValue<string>() == "Function close-order");

        // Its own status codes, and its runs with their logs.
        Assert.Equal(HttpStatusCode.NotFound, (await p.Owner.PostAsJsonAsync($"{api}/functions/close-order/invoke", new { id = "nope" })).StatusCode);
        var runs = (await (await p.Owner.GetAsync($"{api}/functions/close-order/runs")).Json()).AsArray();
        Assert.Equal(2, runs.Count);
        Assert.Contains(runs, r => r!["logs"]?.GetValue<string>()?.Contains("closed o1") == true);

        // Without a key it is refused, until the function is made public.
        var anonymous = host.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync($"{api}/functions/close-order/invoke", new { id = "o2" })).StatusCode);
        (await p.Owner.PatchAsJsonAsync($"{api}/functions/close-order", new { @public = true, approval = true })).EnsureSuccessStatusCode();
        var held = await (await anonymous.PostAsJsonAsync($"{api}/functions/close-order/invoke", new { id = "o2" })).Json();
        Assert.Equal("pending_approval", held["status"]!.GetValue<string>()); // With approval on, its changes wait for a person.

        // Secrets are never shown again, and the audit log says only that one was set.
        var secrets = (await (await p.Owner.GetAsync($"{api}/function-secrets")).Json()).ToJsonString();
        Assert.DoesNotContain("kia ora", secrets);
        var audit = (await (await p.Owner.GetAsync($"{api}/audit?limit=1000")).Json()).ToJsonString();
        Assert.DoesNotContain("kia ora", audit);
        Assert.Contains("function.secret_set", audit);
        Assert.Contains("function.created", audit);
        Assert.True((await (await p.Owner.GetAsync($"{api}/audit/verify")).Json())["valid"]!.GetValue<bool>());

        // Only admins manage functions.
        var agent = await host.CreateAgentAsync(p, new { name = "clerk", kind = "agent", grants = new[] { new { collection = "orders", read = true } } });
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.GetAsync($"{api}/functions")).StatusCode);
    }

    [Fact]
    public async Task A_runaway_or_broken_function_is_stopped_and_says_why()
    {
        var p = await ShopAsync();
        var api = $"/v1/projects/{p.Id}";
        await CreateAsync(p, new { name = "spin", timeoutSeconds = 1, code = "export default async () => { while (true) {} };" });
        var spun = await (await p.Owner.PostAsJsonAsync($"{api}/functions/spin/test", new { })).Json();
        Assert.Equal("timeout", spun["status"]!.GetValue<string>());

        // One that grabs memory without end is stopped too (a job busy for minutes, freeing as it goes, is not).
        await CreateAsync(p, new { name = "hog", timeoutSeconds = 30, code = "export default async () => { const a = []; while (true) a.push('x'.repeat(1000000)); };" });
        var hog = await (await p.Owner.PostAsJsonAsync($"{api}/functions/hog/test", new { })).Json();
        Assert.Equal("error", hog["status"]!.GetValue<string>());
        Assert.Contains("MB in a second", hog["error"]!.GetValue<string>());

        await CreateAsync(p, new { name = "broken", code = "export default async () => { return nope.value; };" });
        var broken = await (await p.Owner.PostAsJsonAsync($"{api}/functions/broken/test", new { })).Json();
        Assert.Equal("error", broken["status"]!.GetValue<string>());
        Assert.Contains("nope", broken["error"]!.GetValue<string>());

        // A draft can be tried before it is saved, and it sees the project's tables.
        var draft = await (await p.Owner.PostAsJsonAsync($"{api}/functions/broken/test", new
        {
            code = "export default async (req) => ({ got: (await req.json()).n * 2, rows: (await db.table('orders').list()).total })",
            body = new { n = 21 },
        })).Json();
        Assert.Equal("ok", draft["status"]!.GetValue<string>());
        Assert.Contains("\"got\":42", draft["body"]!.GetValue<string>());
        Assert.Contains("\"rows\":3", draft["body"]!.GetValue<string>());
    }

    [Fact]
    public async Task Cron_runs_a_scheduled_function_when_it_is_due()
    {
        var p = await ShopAsync();
        var api = $"/v1/projects/{p.Id}";
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await p.Owner.PostAsJsonAsync($"{api}/functions", new { name = "bad-cron", schedule = "every tuesday" })).StatusCode);
        var created = await CreateAsync(p, new
        {
            name = "nightly", schedule = "0 2 * * *", timeZone = "Pacific/Auckland",
            code = "export default async (req, ctx) => { await db.table('orders').insert({ item: 'report', qty: 0, status: ctx.trigger }, 'r-' + Date.now()); return 'done'; };",
        });
        Assert.Equal("0 2 * * *", created["schedule"]!.GetValue<string>());
        Assert.True(created["nextRunAt"]!.GetValue<DateTime>() > DateTime.UtcNow);

        // Not due: nothing runs. Due: it runs once, and its next run moves on.
        var scheduler = host.Services.GetRequiredService<FunctionScheduler>();
        host.WithDb(p.Id, db =>
        {
            var f = db.Functions.Single(x => x.ProjectId == p.Id && x.Name == "nightly");
            f.NextRunAt = DateTime.UtcNow.AddMinutes(-1);
            db.SaveChanges();
        });
        // The server's own scheduler may claim it first (it looks every few seconds); either way it runs exactly once.
        var started = await scheduler.RunDueAsync(CancellationToken.None, wait: true);
        Assert.InRange(started, 0, 1);
        Assert.Equal(0, await scheduler.RunDueAsync(CancellationToken.None, wait: true));
        JsonArray runs = [];
        for (var i = 0; i < 40 && runs.Count == 0; i++)
        {
            runs = (await (await p.Owner.GetAsync($"{api}/functions/nightly/runs")).Json()).AsArray();
            if (runs.Count == 0) await Task.Delay(250);
        }

        var run = Assert.Single(runs)!;
        Assert.Equal("schedule", run["trigger"]!.GetValue<string>());
        Assert.Equal("ok", run["status"]!.GetValue<string>());
        var after = await (await p.Owner.GetAsync($"{api}/functions/nightly")).Json();
        Assert.True(after["nextRunAt"]!.GetValue<DateTime>() > DateTime.UtcNow);

        // Turned off, it is not scheduled.
        var off = await (await p.Owner.PatchAsJsonAsync($"{api}/functions/nightly", new { enabled = false })).Json();
        Assert.Null(off["nextRunAt"]?.GetValue<DateTime?>());
    }

    [Fact]
    public async Task A_function_can_be_written_in_typescript()
    {
        var p = await ShopAsync();
        var api = $"/v1/projects/{p.Id}";
        var source = """
            interface Order { item: string; qty: number; status?: string }
            interface Row<T> { id: string; data: T }
            enum Priority { Low = 1, High = 2 }
            type Answer = { open: number; priority: Priority };

            export default async (req: Request, ctx: any): Promise<Answer> => {
              const { rows } = await db.table('orders').list({ filter: 'status=eq.open' });
              const orders = rows as unknown as Row<Order>[];
              const open: number = orders.filter((o: Row<Order>) => o.data.qty > 0).length;
              return { open, priority: open > 1 ? Priority.High : Priority.Low };
            };
            """;
        var made = await CreateAsync(p, new { name = "open-orders", language = "typescript", code = source });
        Assert.Equal("typescript", made["language"]!.GetValue<string>());
        Assert.Equal(source, made["code"]!.GetValue<string>()); // The source stays as written.

        var res = await p.Owner.PostAsJsonAsync($"{api}/functions/open-orders/invoke", new { });
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
        var answer = await res.Json();
        Assert.Equal(2, answer["open"]!.GetValue<int>());
        Assert.Equal(2, answer["priority"]!.GetValue<int>()); // Priority.High, from a TypeScript enum.

        // A syntax error is refused when saving, with where it is.
        var broken = await p.Owner.PostAsJsonAsync($"{api}/functions", new { name = "broken", language = "typescript", code = "export default async (req: Request => { return 1 }" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, broken.StatusCode);
        Assert.Contains("did not compile", (await broken.Json())["message"]!.GetValue<string>());
    }
}
