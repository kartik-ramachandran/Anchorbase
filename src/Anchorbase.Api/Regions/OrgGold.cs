using System.Text.Json;
using System.Text.Json.Nodes;
using Anchorbase.Api.Accounts;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Gold;
using Anchorbase.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Regions;

public sealed record ProjectGold(string ProjectId, string Project, string Region, long BuiltToSeq, string BuiltToHash, int MinGroupSize,
    IReadOnlyList<JsonObject> Rows);

public sealed record OrgGoldReport(string View, string OrganizationId, IReadOnlyList<ProjectGold> Projects, IReadOnlyList<string> Unreachable,
    IReadOnlyList<JsonObject> Rows);

/// <summary>
/// One gold table across all of an organisation's projects, in every region. Each region answers for its own
/// projects, and only with gold tables an admin has shared: aggregates only, groups smaller than the table's
/// minimum left out, never a row of data. The person asking must be able to read the source table in each project.
/// </summary>
public sealed class OrgGold(ControlDb control, AccountService accounts, RegionClient regions, IServiceScopeFactory scopes, IOptions<AnchorOptions> options)
{
    public async Task<OrgGoldReport> ReportAsync(SessionUser who, string orgId, string view, CancellationToken ct)
    {
        if (!await control.Memberships.AnyAsync(m => m.OrganizationId == orgId && m.UserId == who.User.Id, ct))
            throw new ApiError(404, "not_found", "No such organisation.");

        var here = options.Value.Region;
        var inRegions = await control.Directory.AsNoTracking().Where(d => d.OrganizationId == orgId).Select(d => d.Region).Distinct().ToListAsync(ct);
        var projects = new List<ProjectGold>();
        var unreachable = new List<string>();
        foreach (var region in inRegions.Order(StringComparer.Ordinal))
        {
            if (string.Equals(region, here, StringComparison.OrdinalIgnoreCase))
            {
                projects.AddRange(await LocalAsync(who.User.Id, orgId, view, ct));
                continue;
            }

            try
            {
                var json = await regions.SendAsync(region, HttpMethod.Get,
                    $"/internal/v1/orgs/{Uri.EscapeDataString(orgId)}/gold/{Uri.EscapeDataString(view)}?userId={Uri.EscapeDataString(who.User.Id)}", null, ct);
                projects.AddRange(json.Deserialize<List<ProjectGold>>(Json.Web) ?? []);
            }
            catch (ApiError e)
            {
                unreachable.Add($"{region}: {e.Message}");
            }
        }

        var rows = projects.SelectMany(p => p.Rows.Select(r =>
        {
            var tagged = (JsonObject)r.DeepClone();
            tagged["_project"] = p.Project;
            tagged["_region"] = p.Region;
            return tagged;
        })).ToList();
        return new OrgGoldReport(view, orgId, projects, unreachable, rows);
    }

    /// <summary>This region's part of the report.</summary>
    public async Task<IReadOnlyList<ProjectGold>> LocalAsync(string userId, string orgId, string view, CancellationToken ct)
    {
        var user = await control.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null) return [];
        var who = new SessionUser(user, new UserSession { UserId = userId, Method = "region" });
        var here = options.Value.Region;
        var listed = await control.Directory.AsNoTracking().Where(d => d.OrganizationId == orgId).ToListAsync(ct);
        var result = new List<ProjectGold>();
        foreach (var d in listed.Where(d => string.Equals(d.Region, here, StringComparison.OrdinalIgnoreCase)))
        {
            // Each project in its own database.
            using var scope = Data.ProjectScopes.CreateProjectScope(scopes, d.ProjectId);
            var db = scope.ServiceProvider.GetRequiredService<AnchorDb>();
            var gold = scope.ServiceProvider.GetRequiredService<GoldService>();
            var v = await db.GoldViews.AsNoTracking().SingleOrDefaultAsync(x => x.ProjectId == d.ProjectId && x.Name == view && x.Shared, ct);
            if (v is null) continue;
            var principal = await scope.ServiceProvider.GetRequiredService<AccountService>().MemberPrincipalAsync(who, d.ProjectId, ct);
            if (principal is null || !Gold.GoldService.Readable(principal, v)) continue;
            var read = await gold.ReadAsync(principal, d.ProjectId, view, new Dictionary<string, string>(), null, 10_000, refresh: true, ct, forSharing: true);
            result.Add(new ProjectGold(d.ProjectId, d.Name, here, read.BuiltToSeq, read.BuiltToHash, v.MinGroupSize, read.Rows));
        }

        return result;
    }
}
