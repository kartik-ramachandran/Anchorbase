using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Functions;
using Microsoft.Extensions.DependencyInjection;

namespace Anchorbase.Tests;

/// <summary>Jobs: functions run later, at a time, or on their schedule, with retries, catch-up and a limit on how many run at once.</summary>
public sealed class JobTests(TestHost host) : IClassFixture<TestHost>
{
    private JobRunner Runner => host.Services.GetRequiredService<JobRunner>();

    private static async Task<JsonNode> OkAsync(HttpResponseMessage res)
    {
        Assert.True(res.IsSuccessStatusCode, $"{(int)res.StatusCode}: {await res.Content.ReadAsStringAsync()}");
        return await res.Json();
    }

    private async Task<TestHost.NewProject> ProjectAsync(string name)
    {
        var p = await host.CreateProjectAsync(name);
        await OkAsync(await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", new { name = "notes", fields = new object[] { new { name = "text", type = "string" } } }));
        return p;
    }

    private static Task<JsonNode> FunctionAsync(TestHost.NewProject p, object body) =>
        OkAsync(p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/functions", body).GetAwaiter().GetResult());

    private void Due(string projectId, string jobId) => host.WithDb(projectId, db =>
    {
        var j = db.FunctionJobs.Single(x => x.Id == jobId);
        j.RunAt = DateTime.UtcNow.AddSeconds(-1);
        db.SaveChanges();
    });

    /// <summary>Runs what is due (the server's own runner may get there first) until the job reaches one of these states.</summary>
    private async Task<JsonNode> UntilAsync(TestHost.NewProject p, string jobId, params string[] statuses)
    {
        JsonNode job = new JsonObject();
        for (var i = 0; i < 60; i++)
        {
            await Runner.RunOnceAsync(CancellationToken.None, wait: true);
            job = await OkAsync(await p.Owner.GetAsync($"/v1/projects/{p.Id}/jobs/{jobId}"));
            if (statuses.Contains(job["status"]!.GetValue<string>())) return job;
            await Task.Delay(100);
        }

        throw new Xunit.Sdk.XunitException($"Job {jobId} stayed {job["status"]}: {job.ToJsonString()}");
    }

    [Fact]
    public async Task A_job_runs_later_with_its_payload_once_and_a_key_is_queued_once()
    {
        var p = await ProjectAsync("Jobs later");
        var api = $"/v1/projects/{p.Id}";
        await FunctionAsync(p, new
        {
            name = "remind",
            code = """
                export default async (req, ctx) => {
                  const p = await req.json();
                  await db.table('notes').insert({ text: `${p.text} (try ${ctx.job.attempt} of ${ctx.job.maxAttempts}, ${ctx.trigger})` }, p.id);
                  return { ok: true };
                };
                """,
        });

        var queued = await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/jobs", new { function = "remind", payload = new { id = "n1", text = "call Mere" }, delaySeconds = 3600 }));
        var job = queued["job"]!;
        Assert.Equal("queued", job["status"]!.GetValue<string>());
        Assert.True(job["runAt"]!.GetValue<DateTime>() > DateTime.UtcNow.AddMinutes(50));

        // Not yet due: nothing runs.
        await Runner.RunOnceAsync(CancellationToken.None, wait: true);
        Assert.Equal("queued", (await OkAsync(await p.Owner.GetAsync($"{api}/jobs/{job["id"]}")))["status"]!.GetValue<string>());

        // Due: it runs once, with its payload, and says which attempt it was.
        Due(p.Id, job["id"]!.GetValue<string>());
        var done = await UntilAsync(p, job["id"]!.GetValue<string>(), "succeeded");
        Assert.Equal(1, done["attempts"]!.GetValue<int>());
        Assert.NotNull(done["lastRunId"]);
        var row = await OkAsync(await p.Owner.GetAsync($"{api}/collections/notes/records/n1"));
        Assert.Equal("call Mere (try 1 of 1, job)", row["data"]!["text"]!.GetValue<string>());
        var runs = (await OkAsync(await p.Owner.GetAsync($"{api}/functions/remind/runs"))).AsArray();
        Assert.Equal("job", Assert.Single(runs)!["trigger"]!.GetValue<string>());

        // The same key twice: one job.
        var a = await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/jobs", new { function = "remind", payload = new { id = "n2", text = "x" }, delaySeconds = 600, key = "invoice-7" }));
        var b = await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/jobs", new { function = "remind", payload = new { id = "n2", text = "x" }, delaySeconds = 600, key = "invoice-7" }));
        Assert.Equal(a["job"]!["id"]!.GetValue<string>(), b["job"]!["id"]!.GetValue<string>());

        // Cancelled before it runs, it does not run.
        await OkAsync(await p.Owner.PostAsync($"{api}/jobs/{a["job"]!["id"]}/cancel", null));
        Assert.Equal(HttpStatusCode.Conflict, (await p.Owner.PostAsync($"{api}/jobs/{a["job"]!["id"]}/cancel", null)).StatusCode);

        // Queuing a job is in the audit log.
        var audit = (await OkAsync(await p.Owner.GetAsync($"{api}/audit?limit=200"))).AsArray();
        Assert.Contains(audit, e => e!["action"]!.GetValue<string>() == "job.queued");
    }

    [Fact]
    public async Task A_failing_job_is_retried_then_held_for_a_person_who_can_retry_it()
    {
        var p = await ProjectAsync("Jobs retries");
        var api = $"/v1/projects/{p.Id}";
        await FunctionAsync(p, new
        {
            name = "flaky",
            code = """
                export default async (req, ctx) => {
                  if (!(await db.table('notes').get('go'))) throw new Error('not ready yet');
                  return 'done';
                };
                """,
        });

        var id = (await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/jobs", new { function = "flaky", maxAttempts = 3 })))["job"]!["id"]!.GetValue<string>();
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var job = await UntilAsync(p, id, "queued", "failed");
            Assert.Equal(attempt, job["attempts"]!.GetValue<int>());
            Assert.Contains("not ready yet", job["lastError"]!.GetValue<string>());
            if (attempt < 3)
            {
                Assert.Equal("queued", job["status"]!.GetValue<string>());
                Assert.True(job["runAt"]!.GetValue<DateTime>() > DateTime.UtcNow, "It waits before trying again.");
                Due(p.Id, id);
            }
            else
            {
                Assert.Equal("failed", job["status"]!.GetValue<string>()); // Out of attempts: held for a person.
            }
        }

        // Fixed, and retried by a person: it runs, its attempts counted afresh.
        await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/collections/notes/records", new { id = "go", data = new { text = "ok" } }));
        await OkAsync(await p.Owner.PostAsync($"{api}/jobs/{id}/retry", null));
        var done = await UntilAsync(p, id, "succeeded");
        Assert.Equal(1, done["attempts"]!.GetValue<int>());
        var failed = (await OkAsync(await p.Owner.GetAsync($"{api}/jobs?status=failed"))).AsArray();
        Assert.Empty(failed);
    }

    [Fact]
    public async Task Scheduled_runs_retry_and_missed_runs_are_made_up_as_the_function_says()
    {
        var p = await ProjectAsync("Jobs schedule");
        var api = $"/v1/projects/{p.Id}";
        var scheduler = host.Services.GetRequiredService<FunctionScheduler>();
        await FunctionAsync(p, new
        {
            name = "hourly", schedule = "0 * * * *", retries = 1,
            code = "export default async (req, ctx) => { if (ctx.job.attempt < 2) throw new Error('first try fails'); return ctx.job.scheduledFor; };",
        });

        // Due: queued as a job; the first try fails, the retry succeeds.
        host.WithDb(p.Id, db =>
        {
            db.Functions.Single(f => f.ProjectId == p.Id && f.Name == "hourly").NextRunAt = DateTime.UtcNow.AddSeconds(-30);
            db.SaveChanges();
        });
        await scheduler.RunDueAsync(CancellationToken.None, wait: true);
        var job = (await OkAsync(await p.Owner.GetAsync($"{api}/jobs?function=hourly"))).AsArray().Single()!;
        Assert.Equal("schedule", job["trigger"]!.GetValue<string>());
        Assert.Equal(2, job["maxAttempts"]!.GetValue<int>());
        var id = job["id"]!.GetValue<string>();
        await UntilAsync(p, id, "queued", "succeeded");
        Due(p.Id, id);
        var done = await UntilAsync(p, id, "succeeded");
        Assert.Equal(2, done["attempts"]!.GetValue<int>());

        // Down for three hours: each missed hour runs ("each"), one run makes up for them ("once"), or none ("skip").
        var hour = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, DateTime.UtcNow.Day, DateTime.UtcNow.Hour, 0, 0, DateTimeKind.Utc);
        // In the first few minutes of an hour, this hour's run is still on time, so "skip" runs it.
        var onTime = DateTime.UtcNow - hour <= FunctionScheduler.Grace ? 1 : 0;
        foreach (var (name, missed, expected) in new[] { ("each-hour", "each", 4), ("once-hour", "once", 1), ("skip-hour", "skip", onTime) })
        {
            await FunctionAsync(p, new { name, schedule = "0 * * * *", missedRuns = missed, code = "export default async () => 'ok';" });
            host.WithDb(p.Id, db =>
            {
                db.Functions.Single(f => f.ProjectId == p.Id && f.Name == name).NextRunAt = hour.AddHours(-3);
                db.SaveChanges();
            });
            await scheduler.RunDueAsync(CancellationToken.None);
            var jobs = (await OkAsync(await p.Owner.GetAsync($"{api}/jobs?function={name}"))).AsArray();
            Assert.Equal(expected, jobs.Count);
            Assert.Equal(expected, jobs.Select(j => j!["scheduledFor"]!.GetValue<DateTime>()).Distinct().Count());
            if (missed == "once") Assert.Equal(hour, DateTime.SpecifyKind(jobs[0]!["scheduledFor"]!.GetValue<DateTime>(), DateTimeKind.Utc));
            var f = await OkAsync(await p.Owner.GetAsync($"{api}/functions/{name}"));
            Assert.True(f["nextRunAt"]!.GetValue<DateTime>() > DateTime.UtcNow);
        }
    }

    [Fact]
    public async Task No_more_than_its_concurrency_runs_at_once_and_a_dead_servers_job_is_taken_up()
    {
        var p = await ProjectAsync("Jobs concurrency");
        var api = $"/v1/projects/{p.Id}";
        var f = await FunctionAsync(p, new
        {
            name = "slow", concurrency = 1, jobTimeoutSeconds = 120, timeoutSeconds = 120,
            code = "export default async () => { const end = Date.now() + 700; while (Date.now() < end) {} return 'ok'; };",
        });
        Assert.Equal(120, f["jobTimeoutSeconds"]!.GetValue<int>()); // Jobs may run longer than requests...
        Assert.Equal(60, f["timeoutSeconds"]!.GetValue<int>()); // ...which stop at FunctionMaxSeconds.

        var ids = new List<string>();
        for (var i = 0; i < 3; i++) ids.Add((await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/jobs", new { function = "slow" })))["job"]!["id"]!.GetValue<string>());

        // Watch how many run at once until all three are done.
        var most = 0;
        var watching = Task.Run(async () =>
        {
            for (var i = 0; i < 200; i++)
            {
                var running = 0;
                host.WithDb(p.Id, db => running = db.FunctionJobs.Count(j => j.ProjectId == p.Id && j.Status == JobStatus.Running));
                most = Math.Max(most, running);
                var left = 0;
                host.WithDb(p.Id, db => left = db.FunctionJobs.Count(j => j.ProjectId == p.Id && j.Status != JobStatus.Succeeded));
                if (left == 0) return;
                await Task.Delay(50);
            }
        });
        foreach (var id in ids) await UntilAsync(p, id, "succeeded");
        await watching;
        Assert.Equal(1, most);

        // A server died running a job: once its lease runs out another takes it up (one attempt counted for the lost run).
        var lost = (await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/jobs", new { function = "slow", maxAttempts = 2, delaySeconds = 3600 })))["job"]!["id"]!.GetValue<string>();
        var last = (await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/jobs", new { function = "slow", maxAttempts = 1, delaySeconds = 3600 })))["job"]!["id"]!.GetValue<string>();
        host.WithDb(p.Id, db =>
        {
            foreach (var j in db.FunctionJobs.Where(j => j.Id == lost || j.Id == last))
            {
                (j.Status, j.Attempts, j.LeaseOwner, j.LeaseUntil) = (JobStatus.Running, 1, "a-dead-server", DateTime.UtcNow.AddSeconds(-5));
            }

            db.SaveChanges();
        });
        var taken = await UntilAsync(p, lost, "succeeded");
        Assert.Equal(2, taken["attempts"]!.GetValue<int>());
        var gone = await UntilAsync(p, last, "failed"); // Its only attempt was the one that was lost.
        Assert.Contains("stopped", gone["lastError"]!.GetValue<string>());
    }

    [Fact]
    public async Task Agents_need_a_grant_their_jobs_can_wait_for_approval_and_functions_queue_jobs()
    {
        var p = await ProjectAsync("Jobs agents");
        var api = $"/v1/projects/{p.Id}";
        await FunctionAsync(p, new { name = "remind", code = "export default async (req) => { const x = await req.json(); await db.table('notes').insert({ text: x.text }, x.id); };" });
        await FunctionAsync(p, new
        {
            name = "fan-out",
            code = """
                export default async () => {
                  const a = await jobs.enqueue('remind', { id: 'f1', text: 'from a function' });
                  const b = await jobs.enqueue('remind', { id: 'f2', text: 'later' }, { delay: '2h', key: 'later-1' });
                  return { a: a.status, b: b.status };
                };
                """,
        });

        var careful = await host.CreateAgentAsync(p, new
        {
            name = "reminder bot", kind = "agent", grants = new[] { new { collection = "function:remind", read = true, write = true, requireApproval = true } },
        });
        var stranger = await host.CreateAgentAsync(p, new { name = "stranger", kind = "agent", grants = new[] { new { collection = "notes", read = true } } });

        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.PostAsJsonAsync($"{api}/jobs", new { function = "remind", reason = "x" })).StatusCode);

        var held = await careful.PostAsJsonAsync($"{api}/jobs", new { function = "remind", payload = new { id = "a1", text = "from an agent" }, reason = "Mere asked to be reminded" });
        Assert.Equal(HttpStatusCode.Accepted, held.StatusCode);
        var proposal = (await held.Json())["proposal"]!.GetValue<string>();
        Assert.Empty((await OkAsync(await p.Owner.GetAsync($"{api}/jobs?function=remind"))).AsArray());
        await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/proposals/{proposal}/approve", new { }));

        // Approved: queued as the agent's job, and it runs.
        var mine = (await OkAsync(await careful.GetAsync($"{api}/jobs"))).AsArray();
        var job = Assert.Single(mine)!;
        Assert.Equal("reminder bot", job["createdBy"]!.GetValue<string>());
        await UntilAsync(p, job["id"]!.GetValue<string>(), "succeeded");
        Assert.Equal("from an agent", (await OkAsync(await p.Owner.GetAsync($"{api}/collections/notes/records/a1")))["data"]!["text"]!.GetValue<string>());

        // A function queues jobs of its own: now, and later with a key.
        var run = await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/functions/fan-out/test", new { method = "POST" }));
        Assert.Contains("queued", run["body"]!.GetValue<string>());
        var queued = (await OkAsync(await p.Owner.GetAsync($"{api}/jobs?function=remind"))).AsArray().Where(j => j!["createdBy"]!.GetValue<string>() == "Function fan-out").ToList();
        Assert.Equal(2, queued.Count);
        Assert.Contains(queued, j => j!["key"]?.GetValue<string>() == "later-1" && j["runAt"]!.GetValue<DateTime>() > DateTime.UtcNow.AddHours(1.9));
    }
}
