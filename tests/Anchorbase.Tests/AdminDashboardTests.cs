using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Anchorbase.Tests;

/// <summary>The admin dashboard's API: the platform at a glance and its controls, without ever reading a project's data.</summary>
public sealed class AdminDashboardTests
{
    private static async Task<JsonNode> OkAsync(HttpResponseMessage res)
    {
        Assert.True(res.IsSuccessStatusCode, $"{(int)res.StatusCode}: {await res.Content.ReadAsStringAsync()}");
        return await res.Json();
    }

    [Fact]
    public async Task The_admin_sees_every_project_and_stops_its_agents_without_seeing_its_rows()
    {
        using var host = new TestHost();
        var admin = host.As(TestHost.AdminKey);
        var p = await host.CreateProjectAsync("Billing");
        await OkAsync(await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", new { name = "invoices", fields = new object[] { new { name = "customer", type = "string" }, new { name = "total", type = "number" } } }));
        await OkAsync(await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/invoices/records", new { id = "inv-1", data = new { customer = "Kauri Hardware", total = 4321.5 } }));
        var agent = await host.CreateAgentAsync(p, new { name = "collections bot", kind = "agent", grants = new[] { new { collection = "invoices", read = true, write = true } } });
        Assert.Equal(HttpStatusCode.OK, (await agent.GetAsync($"/v1/projects/{p.Id}/collections/invoices/records")).StatusCode);

        var overview = await OkAsync(await admin.GetAsync("/v1/admin/overview"));
        Assert.True(overview["projects"]!.GetValue<int>() >= 1);
        Assert.True(overview["rows"]!.GetValue<long>() >= 1);

        var listed = (await OkAsync(await admin.GetAsync("/v1/admin/projects?q=billing"))).AsArray().Single()!;
        Assert.Equal(p.Id, listed["id"]!.GetValue<string>());
        Assert.Equal(1, listed["rows"]!.GetValue<long>());
        Assert.Equal(1, listed["tables"]!.GetValue<int>());
        Assert.Equal(1, listed["agentKeys"]!.GetValue<int>());

        // Sizes and settings, never the rows: nothing from the invoice comes back.
        var detail = await admin.GetStringAsync($"/v1/admin/projects/{p.Id}");
        Assert.Contains("collections bot", detail);
        Assert.DoesNotContain("Kauri", detail);
        Assert.DoesNotContain("4321", detail);
        // And the admin still cannot open the project's data directly.
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync($"/v1/projects/{p.Id}/collections/invoices/records")).StatusCode);

        // The emergency stop works on the project's agents, is in the project's own log, and in the platform's.
        await OkAsync(await admin.PostAsync($"/v1/admin/projects/{p.Id}/agents/pause", null));
        Assert.Equal((HttpStatusCode)423, (await agent.GetAsync($"/v1/projects/{p.Id}/collections/invoices/records")).StatusCode);
        Assert.Equal(1, (await OkAsync(await admin.GetAsync("/v1/admin/overview")))["projectsWithAgentsPaused"]!.GetValue<int>());
        await OkAsync(await admin.PostAsync($"/v1/admin/projects/{p.Id}/agents/resume", null));
        Assert.Equal(HttpStatusCode.OK, (await agent.GetAsync($"/v1/projects/{p.Id}/collections/invoices/records")).StatusCode);
        var audit = await p.Owner.GetStringAsync($"/v1/projects/{p.Id}/audit");
        Assert.Contains("agents.paused", audit);
        Assert.Contains("platform admin", audit);

        // One key, paused and resumed.
        var keyId = (await OkAsync(await admin.GetAsync($"/v1/admin/projects/{p.Id}")))["keys"]!.AsArray().Single(k => k!["kind"]!.GetValue<string>() != "owner")!["id"]!.GetValue<string>();
        await OkAsync(await admin.PostAsJsonAsync($"/v1/admin/projects/{p.Id}/keys/{keyId}/pause", new { reason = "Sending odd requests." }));
        var paused = await agent.GetAsync($"/v1/projects/{p.Id}/collections/invoices/records");
        Assert.Equal(HttpStatusCode.Forbidden, paused.StatusCode);
        Assert.Contains("Sending odd requests.", await paused.Content.ReadAsStringAsync());
        await OkAsync(await admin.PostAsync($"/v1/admin/projects/{p.Id}/keys/{keyId}/resume", null));

        // The audit chain checked from the dashboard.
        Assert.True((await OkAsync(await admin.PostAsync($"/v1/admin/projects/{p.Id}/verify", null)))["valid"]!.GetValue<bool>());

        // Stopping every agent at once must be typed out.
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await admin.PostAsJsonAsync("/v1/admin/agents/pause-all", new { pause = true })).StatusCode);
        Assert.True((await OkAsync(await admin.PostAsJsonAsync("/v1/admin/agents/pause-all", new { pause = true, confirm = "pause all agents" })))["changed"]!.GetValue<int>() >= 1);
        Assert.Equal((HttpStatusCode)423, (await agent.GetAsync($"/v1/projects/{p.Id}/collections/invoices/records")).StatusCode);
        await OkAsync(await admin.PostAsJsonAsync("/v1/admin/agents/pause-all", new { pause = false }));

        var log = (await OkAsync(await admin.GetAsync("/v1/admin/log"))).AsArray().Select(e => e!["action"]!.GetValue<string>()).ToList();
        Assert.Contains("project.agents_paused", log);
        Assert.Contains("key.paused", log);
        Assert.Contains("project.verified", log);
        Assert.Contains("platform.agents_paused", log);

        // Deleting a project from the dashboard needs its name typed.
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await admin.DeleteAsync($"/v1/admin/projects/{p.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/v1/admin/projects/{p.Id}?confirm=Billing")).StatusCode);
        Assert.Empty((await OkAsync(await admin.GetAsync("/v1/admin/projects?q=billing"))).AsArray());
    }

    [Fact]
    public async Task Only_the_admin_key_or_a_listed_account_with_a_strong_sign_in_runs_the_platform()
    {
        using var host = new TestHost();
        host.Settings["Anchorbase:PlatformAdmins:0"] = "ops@tasman.test";
        var p = await host.CreateProjectAsync("Ledger");

        Assert.Equal(HttpStatusCode.Unauthorized, (await host.CreateClient().GetAsync("/v1/admin/overview")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await p.Owner.GetAsync("/v1/admin/overview")).StatusCode);
        Assert.Equal("key", (await OkAsync(await host.As(TestHost.AdminKey).GetAsync("/v1/admin/me")))["via"]!.GetValue<string>());

        var (someone, _) = await host.SignUpAsync("someone@tasman.test");
        Assert.Equal(HttpStatusCode.Forbidden, (await someone.GetAsync("/v1/admin/overview")).StatusCode);

        // Listed, but signed in with a password alone: not enough by default.
        var (ops, _) = await host.SignUpAsync("ops@tasman.test");
        var refused = await ops.GetAsync("/v1/admin/overview");
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("strong_sign_in", await refused.Content.ReadAsStringAsync());

        using var relaxed = new TestHost();
        relaxed.Settings["Anchorbase:PlatformAdmins:0"] = "ops@tasman.test";
        relaxed.Settings["Anchorbase:PlatformAdminsNeedStrongSignIn"] = "false";
        var (ops2, _) = await relaxed.SignUpAsync("ops@tasman.test");
        Assert.Equal("account", (await OkAsync(await ops2.GetAsync("/v1/admin/me")))["via"]!.GetValue<string>());
        await OkAsync(await ops2.GetAsync("/v1/admin/overview"));
        // The dashboard's changes carry the studio header like every signed-in change.
        var noHeader = relaxed.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { HandleCookies = false });
        Assert.Equal(HttpStatusCode.Unauthorized, (await noHeader.PostAsync("/v1/admin/agents/pause-all", JsonContent.Create(new { pause = false }))).StatusCode);
    }

    [Fact]
    public async Task A_suspended_person_is_signed_out_and_cannot_sign_in_until_it_is_lifted()
    {
        using var host = new TestHost();
        var admin = host.As(TestHost.AdminKey);
        var (browser, orgId) = await host.SignUpAsync("mere@tasman.test", "Tasman Traders");
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/auth/me")).StatusCode);

        var person = (await OkAsync(await admin.GetAsync("/v1/admin/users?q=mere"))).AsArray().Single()!;
        var userId = person["id"]!.GetValue<string>();
        Assert.Equal(1, person["sessions"]!.GetValue<int>());
        Assert.Equal("Tasman Traders", person["organizations"]![0]!["name"]!.GetValue<string>());
        Assert.Equal(1, (await OkAsync(await admin.GetAsync($"/v1/admin/orgs/{orgId}")))["people"]!.AsArray().Count);

        await OkAsync(await admin.PostAsJsonAsync($"/v1/admin/users/{userId}/suspend", new { reason = "Left the company." }));
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/auth/me")).StatusCode);
        var again = await host.Browser().PostAsJsonAsync("/auth/login", new { email = "mere@tasman.test", password = "correct horse battery staple" });
        Assert.Equal(HttpStatusCode.Forbidden, again.StatusCode);
        Assert.Contains("suspended", await again.Content.ReadAsStringAsync());

        await OkAsync(await admin.PostAsync($"/v1/admin/users/{userId}/unsuspend", null));
        var back = host.Browser();
        Assert.Equal(HttpStatusCode.OK, (await back.PostAsJsonAsync("/auth/login", new { email = "mere@tasman.test", password = "correct horse battery staple" })).StatusCode);
        await OkAsync(await admin.PostAsync($"/v1/admin/users/{userId}/sign-out", null));
        Assert.Equal(HttpStatusCode.Unauthorized, (await back.GetAsync("/auth/me")).StatusCode);

        var log = (await OkAsync(await admin.GetAsync("/v1/admin/log"))).AsArray().Select(e => e!["action"]!.GetValue<string>()).ToList();
        Assert.Contains("person.suspended", log);
        Assert.Contains("person.unsuspended", log);
        Assert.Contains("person.signed_out", log);
    }
}
