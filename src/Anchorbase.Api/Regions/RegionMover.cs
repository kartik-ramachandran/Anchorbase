using System.Text.Json.Nodes;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Anchorbase.Api.Services;
using Anchorbase.Api.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Regions;

/// <summary>Everything a project is, as it travels from one region to another.</summary>
public sealed class ProjectBundle
{
    public Project Project { get; set; } = new();
    public List<CollectionDef> Collections { get; set; } = [];
    public List<RecordRow> Records { get; set; } = [];
    public List<ApiKey> Keys { get; set; } = [];
    public List<Proposal> Proposals { get; set; } = [];
    public List<AuditEntry> Audit { get; set; } = [];
    public List<A2aTask> Tasks { get; set; } = [];
    public List<RemoteAgent> Agents { get; set; } = [];
    public List<Handoff> Handoffs { get; set; } = [];
    public List<Bucket> Buckets { get; set; } = [];
    public List<StoredFile> Files { get; set; } = [];

    /// <summary>File contents by blob name, base64.</summary>
    public Dictionary<string, string> Blobs { get; set; } = new();

    public List<Webhook> Webhooks { get; set; } = [];

    /// <summary>Gold definitions only: the tables are rebuilt from the chain where they land.</summary>
    public List<GoldView> Gold { get; set; } = [];
    public List<DroppedTable> Dropped { get; set; } = [];
    public List<FunctionDef> Functions { get; set; } = [];
    public List<FunctionSecret> FunctionSecrets { get; set; } = [];

    /// <summary>Jobs waiting or failed; running ones are queued again where they land.</summary>
    public List<FunctionJob> Jobs { get; set; } = [];
    public List<AppAuthConfig> AppAuth { get; set; } = [];
    public List<AppUser> AppUsers { get; set; } = [];
    public List<AppIdentity> AppIdentities { get; set; } = [];

    /// <summary>Streams move whole: topics, every message kept (with its hash) and each group's place. Members reconnect.</summary>
    public List<StreamTopic> Topics { get; set; } = [];
    public List<StreamPartition> StreamHeads { get; set; } = [];
    public List<StreamMessage> Messages { get; set; } = [];
    public List<StreamGroup> Groups { get; set; } = [];
    public List<StreamCursor> Cursors { get; set; } = [];

    /// <summary>Governance settings, comments on proposals, signed anchors, SIEM sinks, and the project's branches.</summary>
    public List<ProjectGovernance> Governance { get; set; } = [];
    public List<ProposalComment> Comments { get; set; } = [];
    public List<AuditAnchor> Anchors { get; set; } = [];
    public List<AuditSink> Sinks { get; set; } = [];
    public List<ProjectBranch> Branches { get; set; } = [];

    public string From { get; set; } = "";
}

public sealed record MoveResult(string ProjectId, string From, string To, long Entries, string Head, string? Endpoint);

/// <summary>
/// Moves a project to another region. The project is locked (no writes) while it is copied; the receiving region
/// checks the whole audit chain before taking it, adds a "moved in" entry to the same chain, and only then does
/// this region delete its copy: rows, audit log, keys, files, silver, gold and lake. A stub is kept so that callers
/// who still come here are sent on (421 with the new address). Keys keep working in the new region.
/// </summary>
public sealed class RegionMover(
    AnchorDb db, ProjectWriter writer, RegionClient regions, ControlPlane directory, IBlobStore blobs, Silver.SilverService silver, ProjectDatabases databases,
    Lake.LakeService lake, IOptions<AnchorOptions> options, Microsoft.Extensions.Caching.Memory.IMemoryCache cache, ILogger<RegionMover> log, Services.QuotaService? quotas = null)
{
    public async Task<MoveResult> MoveAsync(Principal owner, string projectId, string toRegion, CancellationToken ct)
    {
        if (!owner.IsOwner) throw new ApiError(403, "forbidden", "Only a project admin can move a project.");
        toRegion = toRegion?.Trim() ?? "";
        var here = options.Value.Region;
        if (string.Equals(toRegion, here, StringComparison.OrdinalIgnoreCase)) throw new ApiError(422, "invalid", $"The project is already in {here}.");
        if (options.Value.EndpointFor(toRegion) is null) throw new ApiError(422, "unknown_region", $"No region '{toRegion}'.");
        if (!regions.Enabled) throw new ApiError(501, "regions_off", "This deployment has no inter-region key, so it cannot move projects.");
        if (quotas is not null && await quotas.OrganizationOfAsync(projectId, ct) is { } org && Services.QuotaService.RegionProblem(org, toRegion) is { } locked)
            throw new ApiError(403, "region_not_allowed", locked);

        Project? before = null;
        List<string> blobNames = [];
        JsonNode? received = null;
        await writer.WriteAsync(projectId, async scope =>
        {
            var p = scope.Project;
            before = new Project { Id = p.Id, SilverSchema = p.SilverSchema, SilverRole = p.SilverRole };

            // The last entry this region writes: it travels with the chain, and is not kept here.
            var moving = new AuditEntry
            {
                ProjectId = p.Id, Seq = p.LastSeq + 1, At = Clock.Now(), ActorId = owner.Actor.Id, ActorName = owner.Actor.Name,
                ActorKind = owner.Actor.Kind, Action = "project.moved_out", Detail = $"from {here} to {toRegion}",
                PrevHash = string.IsNullOrEmpty(p.LastAuditHash) ? AuditChain.Genesis : p.LastAuditHash,
                Format = AuditChain.CurrentFormat,
            };
            moving.Hash = AuditChain.Hash(moving);

            // Everything but the rows, the log, the messages and the files, which follow in parts: a project of any size
            // moves without being held in memory whole, and the other region checks it all before it takes it.
            var bundle = await BundleAsync(scope.Db, p, ct, bulk: false);
            bundle.Project = new Project
            {
                Id = p.Id, Name = p.Name, Region = toRegion, CreatedAt = p.CreatedAt, LastSeq = moving.Seq, LastAuditHash = moving.Hash,
                OrganizationId = p.OrganizationId,
            };
            blobNames = bundle.Files.Select(f => f.BlobName).ToList();

            received = await SendInPartsAsync(toRegion, scope.Db, p.Id, bundle, moving, ct);

            // Taken: nothing of the project's data stays here.
            await DeleteDataAsync(scope.Db, p.Id, ct);
            p.MovedAt = Clock.Now();
            p.Region = toRegion;
            p.SilverSchema = p.SilverRole = p.SilverPasswordProtected = null;
            scope.MarkChanged();
            return true;
        }, ct);

        // The project now lives in the other region. Clearing up here must not undo that: failures are logged to retry.
        await directory.MoveAsync(projectId, toRegion, ct);
        if (cache is Microsoft.Extensions.Caching.Memory.MemoryCache mc) mc.Clear(); // Forget cached keys of the project.
        try
        {
            await Partitions.DropAsync(db, projectId, CancellationToken.None);
            await silver.DropAsync(before!, CancellationToken.None);
            await lake.DeleteAllAsync(projectId, CancellationToken.None);
            // Its own database goes too; the directory says where it lives now.
            await db.DisposeAsync();
            await databases.DropAsync(projectId, CancellationToken.None);
            foreach (var name in blobNames) await blobs.DeleteAsync(Storage.StorageService.BlobKey(projectId, name), CancellationToken.None);
            await foreach (var key in blobs.ListAsync(Import.ImportService.SourcePrefix(projectId), CancellationToken.None))
                await blobs.DeleteAsync(key, CancellationToken.None);
        }
        catch (Exception e)
        {
            log.LogError(e, "Project {Project} moved to {Region}, but clearing its silver, lake or files here failed; clear them by hand", projectId, toRegion);
        }

        return new MoveResult(projectId, here, toRegion, received?["entries"]?.GetValue<long>() ?? 0,
            received?["head"]?.GetValue<string>() ?? "", options.Value.EndpointFor(toRegion));
    }

    /// <summary>
    /// Deletes a project for good: rows, audit log, keys, files, silver, gold and lake in this region, and its entries
    /// in the directory. The person must type the project's name. Nothing is kept, so nothing can be audited afterwards;
    /// the deletion is logged by the server.
    /// </summary>
    public async Task DeleteProjectAsync(Principal owner, string projectId, string? confirm, CancellationToken ct)
    {
        if (!owner.IsOwner && owner.Kind != PrincipalKind.Admin) throw new ApiError(403, "forbidden", "Only a project admin can delete a project.");
        Project? project = null;
        List<string> blobNames = [];
        await writer.WriteAsync(projectId, async scope =>
        {
            project = scope.Project;
            if (confirm != project.Name)
                throw new ApiError(422, "confirm", $"Deleting a project cannot be undone. Send confirm with its exact name, '{project.Name}'.");
            blobNames = await scope.Db.Files.Where(f => f.ProjectId == projectId).Select(f => f.BlobName).ToListAsync(ct);
            await DeleteDataAsync(scope.Db, projectId, ct);
            await scope.Db.LakeExports.Where(x => x.ProjectId == projectId).ExecuteDeleteAsync(ct);
            scope.Audit(owner.Actor, "project.deleted", detail: project.Name); // Saves the write; removed with the project just below.
            return true;
        }, ct);

        // The project row last, outside the write (which saves the project row as it finishes).
        await DeleteDataAsync(db, projectId, ct);
        await db.Projects.Where(p => p.Id == projectId).ExecuteDeleteAsync(ct);

        log.LogWarning("Project {Project} ({Name}) deleted by {Actor}", projectId, project!.Name, owner.Actor.Name);
        await directory.ForgetProjectAsync(projectId, ct);
        // Its own log goes with it; the organisation's log keeps the fact.
        if (project.OrganizationId is { } orgId)
        {
            Services.OrgAudit.Add(directory.Db, orgId, owner.Actor.Id, owner.Actor.Name, "project.deleted", projectId, project.Name);
            await directory.Db.SaveChangesAsync(ct);
        }
        if (cache is Microsoft.Extensions.Caching.Memory.MemoryCache mc) mc.Clear();
        try
        {
            await Partitions.DropAsync(db, projectId, CancellationToken.None);
            await silver.DropAsync(project, CancellationToken.None);
            await lake.DeleteAllAsync(projectId, CancellationToken.None);
            foreach (var name in blobNames) await blobs.DeleteAsync(Storage.StorageService.BlobKey(projectId, name), CancellationToken.None);
            await foreach (var key in blobs.ListAsync(Import.ImportService.SourcePrefix(projectId), CancellationToken.None))
                await blobs.DeleteAsync(key, CancellationToken.None);
        }
        catch (Exception e)
        {
            log.LogError(e, "Project {Project} was deleted, but clearing its silver, lake or files failed; clear them by hand", projectId);
        }

        try
        {
            await db.DisposeAsync();
            await databases.DropAsync(projectId, CancellationToken.None);
        }
        catch (Exception e)
        {
            log.LogError(e, "Project {Project} was deleted, but dropping its own database failed; drop it by hand", projectId);
        }
    }

    /// <summary>
    /// Sends a project to another region in parts: what it is first, then its rows, audit log and stream messages in
    /// batches, its files and the raw files of its imports one by one, then "finish", when the other region checks the
    /// whole chain and takes the project in one transaction. If anything fails the other region drops what it was sent.
    /// </summary>
    private async Task<JsonNode> SendInPartsAsync(string toRegion, AnchorDb ctx, string id, ProjectBundle meta, AuditEntry last, CancellationToken ct)
    {
        var started = await regions.SendAsync(toRegion, HttpMethod.Post, "/internal/v1/projects/transfers", meta, ct, TimeSpan.FromMinutes(2));
        var transfer = started["transfer"]!.GetValue<string>();
        var path = $"/internal/v1/projects/transfers/{Uri.EscapeDataString(transfer)}";
        var size = Math.Clamp(options.Value.MoveBatchSize, 1, 50_000);
        try
        {
            async Task SendAsync<T>(string kind, IAsyncEnumerable<T> items, T? tail = null) where T : class
            {
                var batch = new List<T>(size);
                await foreach (var item in items.WithCancellation(ct))
                {
                    batch.Add(item);
                    if (batch.Count < size) continue;
                    await regions.SendAsync(toRegion, HttpMethod.Post, $"{path}/{kind}", batch, ct, TimeSpan.FromMinutes(5));
                    batch.Clear();
                }

                if (tail is not null) batch.Add(tail);
                if (batch.Count > 0) await regions.SendAsync(toRegion, HttpMethod.Post, $"{path}/{kind}", batch, ct, TimeSpan.FromMinutes(5));
            }

            await SendAsync("records", ctx.Records.AsNoTracking().Where(x => x.ProjectId == id).OrderBy(x => x.Collection).ThenBy(x => x.Id).AsAsyncEnumerable());
            await SendAsync("audit", ctx.AuditEntries.AsNoTracking().Where(x => x.ProjectId == id).OrderBy(x => x.Seq).AsAsyncEnumerable(), last);
            await SendAsync("messages", ctx.StreamMessages.AsNoTracking().Where(x => x.ProjectId == id)
                .OrderBy(x => x.Topic).ThenBy(x => x.Partition).ThenBy(x => x.Offset).AsAsyncEnumerable());

            async Task SendFileAsync(string kind, string name, string key)
            {
                await using var stream = await blobs.OpenReadAsync(key, ct);
                using var content = new StreamContent(stream);
                content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
                await regions.SendAsync(toRegion, HttpMethod.Put, $"{path}/files?kind={kind}&name={Uri.EscapeDataString(name)}", null, ct, TimeSpan.FromMinutes(30), content);
            }

            foreach (var f in meta.Files) await SendFileAsync("file", f.BlobName, Storage.StorageService.BlobKey(id, f.BlobName));
            var sources = Import.ImportService.SourcePrefix(id);
            await foreach (var key in blobs.ListAsync(sources, ct)) await SendFileAsync("source", key[sources.Length..], key);

            return await regions.SendAsync(toRegion, HttpMethod.Post, $"{path}/finish", new { }, ct, TimeSpan.FromMinutes(30));
        }
        catch
        {
            try { await regions.SendAsync(toRegion, HttpMethod.Delete, path, null, CancellationToken.None); }
            catch (ApiError e) { log.LogWarning("Could not tell {Region} to drop the unfinished transfer {Transfer}: {Error}", toRegion, transfer, e.Message); }
            throw;
        }
    }

    internal async Task<ProjectBundle> BundleAsync(AnchorDb ctx, Project p, CancellationToken ct, bool bulk = true)
    {
        var id = p.Id;
        var bundle = new ProjectBundle
        {
            From = options.Value.Region,
            Collections = await ctx.Collections.AsNoTracking().Where(x => x.ProjectId == id).ToListAsync(ct),
            Records = bulk ? await ctx.Records.AsNoTracking().Where(x => x.ProjectId == id).ToListAsync(ct) : [],
            Keys = await ctx.ApiKeys.AsNoTracking().Where(x => x.ProjectId == id).ToListAsync(ct),
            Proposals = await ctx.Proposals.AsNoTracking().Where(x => x.ProjectId == id).ToListAsync(ct),
            Audit = bulk ? await ctx.AuditEntries.AsNoTracking().Where(x => x.ProjectId == id).OrderBy(x => x.Seq).ToListAsync(ct) : [],
            Tasks = await ctx.A2aTasks.AsNoTracking().Where(x => x.ProjectId == id).ToListAsync(ct),
            Agents = await ctx.RemoteAgents.AsNoTracking().Where(x => x.ProjectId == id).ToListAsync(ct),
            Handoffs = await ctx.Handoffs.AsNoTracking().Where(x => x.ProjectId == id).ToListAsync(ct),
            Buckets = await ctx.Buckets.AsNoTracking().Where(x => x.ProjectId == id).ToListAsync(ct),
            Files = await ctx.Files.AsNoTracking().Where(x => x.ProjectId == id).ToListAsync(ct),
            Webhooks = await ctx.Webhooks.AsNoTracking().Where(x => x.ProjectId == id).ToListAsync(ct),
            Gold = await ctx.GoldViews.AsNoTracking().Where(x => x.ProjectId == id).ToListAsync(ct),
            Dropped = await ctx.DroppedTables.AsNoTracking().Where(x => x.ProjectId == id).ToListAsync(ct),
            Functions = await ctx.Functions.AsNoTracking().Where(x => x.ProjectId == id).ToListAsync(ct),
            // Kept encrypted: the data protection keys are shared by every region.
            FunctionSecrets = await ctx.FunctionSecrets.AsNoTracking().Where(x => x.ProjectId == id).ToListAsync(ct),
            Jobs = await ctx.FunctionJobs.AsNoTracking().Where(x => x.ProjectId == id).ToListAsync(ct),
            AppAuth = await ctx.AppAuthConfigs.AsNoTracking().Where(x => x.ProjectId == id).ToListAsync(ct),
            AppUsers = await ctx.AppUsers.AsNoTracking().Where(x => x.ProjectId == id).ToListAsync(ct),
            AppIdentities = await ctx.AppIdentities.AsNoTracking().Where(x => x.ProjectId == id).ToListAsync(ct),
            Topics = await ctx.StreamTopics.AsNoTracking().Where(x => x.ProjectId == id).ToListAsync(ct),
            StreamHeads = await ctx.StreamPartitions.AsNoTracking().Where(x => x.ProjectId == id).ToListAsync(ct),
            Messages = bulk ? await ctx.StreamMessages.AsNoTracking().Where(x => x.ProjectId == id).OrderBy(x => x.Topic).ThenBy(x => x.Partition).ThenBy(x => x.Offset).ToListAsync(ct) : [],
            Groups = await ctx.StreamGroups.AsNoTracking().Where(x => x.ProjectId == id).ToListAsync(ct),
            Cursors = await ctx.StreamCursors.AsNoTracking().Where(x => x.ProjectId == id).ToListAsync(ct),
            Governance = await ctx.Governance.AsNoTracking().Where(x => x.ProjectId == id).ToListAsync(ct),
            Comments = await ctx.ProposalComments.AsNoTracking().Where(x => x.ProjectId == id).ToListAsync(ct),
            Anchors = await ctx.AuditAnchors.AsNoTracking().Where(x => x.ProjectId == id).ToListAsync(ct),
            Sinks = await ctx.AuditSinks.AsNoTracking().Where(x => x.OwnerId == id).ToListAsync(ct),
            Branches = await ctx.Branches.AsNoTracking().Where(x => x.ParentId == id).ToListAsync(ct),
        };
        foreach (var f in bulk ? bundle.Files : [])
        {
            await using var stream = await blobs.OpenReadAsync(Storage.StorageService.BlobKey(id, f.BlobName), ct);
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, ct);
            bundle.Blobs[f.BlobName] = Convert.ToBase64String(buffer.ToArray());
        }

        return bundle;
    }

    private static async Task DeleteDataAsync(AnchorDb ctx, string id, CancellationToken ct)
    {
        await ctx.Records.Where(x => x.ProjectId == id).ExecuteDeleteAsync(ct);
        await ctx.Collections.Where(x => x.ProjectId == id).ExecuteDeleteAsync(ct);
        await ctx.DroppedTables.Where(x => x.ProjectId == id).ExecuteDeleteAsync(ct);
        await ctx.Functions.Where(x => x.ProjectId == id).ExecuteDeleteAsync(ct);
        await ctx.FunctionSecrets.Where(x => x.ProjectId == id).ExecuteDeleteAsync(ct);
        await ctx.FunctionRuns.Where(x => x.ProjectId == id).ExecuteDeleteAsync(ct);
        await ctx.FunctionJobs.Where(x => x.ProjectId == id).ExecuteDeleteAsync(ct);
        await ctx.AppAuthConfigs.Where(x => x.ProjectId == id).ExecuteDeleteAsync(ct);
        await ctx.AppIdentities.Where(x => x.ProjectId == id).ExecuteDeleteAsync(ct);
        await ctx.AppTokens.Where(x => x.ProjectId == id).ExecuteDeleteAsync(ct);
        await ctx.AppPhoneCodes.Where(x => x.ProjectId == id).ExecuteDeleteAsync(ct);
        await ctx.AppUsers.Where(x => x.ProjectId == id).ExecuteDeleteAsync(ct);
        await ctx.ApiKeys.Where(x => x.ProjectId == id).ExecuteDeleteAsync(ct);
        await ctx.Proposals.Where(x => x.ProjectId == id).ExecuteDeleteAsync(ct);
        await ctx.AuditEntries.Where(x => x.ProjectId == id).ExecuteDeleteAsync(ct);
        await ctx.A2aTasks.Where(x => x.ProjectId == id).ExecuteDeleteAsync(ct);
        await ctx.RemoteAgents.Where(x => x.ProjectId == id).ExecuteDeleteAsync(ct);
        await ctx.Handoffs.Where(x => x.ProjectId == id).ExecuteDeleteAsync(ct);
        await ctx.Files.Where(x => x.ProjectId == id).ExecuteDeleteAsync(ct);
        await ctx.Buckets.Where(x => x.ProjectId == id).ExecuteDeleteAsync(ct);
        await ctx.WebhookDeliveries.Where(x => x.ProjectId == id).ExecuteDeleteAsync(ct);
        await ctx.Webhooks.Where(x => x.ProjectId == id).ExecuteDeleteAsync(ct);
        await ctx.GoldRows.Where(x => x.ProjectId == id).ExecuteDeleteAsync(ct);
        await ctx.GoldViews.Where(x => x.ProjectId == id).ExecuteDeleteAsync(ct);
        await ctx.Presence.Where(x => x.ProjectId == id).ExecuteDeleteAsync(ct);
        await ctx.StreamMessages.Where(x => x.ProjectId == id).ExecuteDeleteAsync(ct);
        await ctx.StreamPartitions.Where(x => x.ProjectId == id).ExecuteDeleteAsync(ct);
        await ctx.StreamTopics.Where(x => x.ProjectId == id).ExecuteDeleteAsync(ct);
        await ctx.StreamCursors.Where(x => x.ProjectId == id).ExecuteDeleteAsync(ct);
        await ctx.StreamMembers.Where(x => x.ProjectId == id).ExecuteDeleteAsync(ct);
        await ctx.StreamGroups.Where(x => x.ProjectId == id).ExecuteDeleteAsync(ct);
        await ctx.Governance.Where(x => x.ProjectId == id).ExecuteDeleteAsync(ct);
        await ctx.ProposalComments.Where(x => x.ProjectId == id).ExecuteDeleteAsync(ct);
        await ctx.AuditAnchors.Where(x => x.ProjectId == id).ExecuteDeleteAsync(ct);
        await ctx.AuditSinks.Where(x => x.OwnerId == id).ExecuteDeleteAsync(ct);
        await ctx.Branches.Where(x => x.ParentId == id).ExecuteDeleteAsync(ct);
        await ctx.AccessLog.Where(x => x.ProjectId == id).ExecuteDeleteAsync(ct);
        await ctx.Idempotency.Where(x => x.ProjectId == id).ExecuteDeleteAsync(ct);
    }

    /// <summary>
    /// Takes in a project moving here. Refuses it unless its audit chain is whole and ends where the sender says.
    /// </summary>
    /// <summary>Takes in a project from a bundle (a move here, or a backup being restored), after checking its chain.</summary>
    public Task<(long Entries, string Head)> ReceiveAsync(ProjectBundle bundle, CancellationToken ct, string action = "project.moved_in", string? detail = null) =>
        ReceiveAsync(bundle, new Parts(() => bundle.Records, () => bundle.Audit.OrderBy(e => e.Seq), () => bundle.Messages,
            bundle.Blobs.Select(kv => new Part("file", kv.Key, () => new MemoryStream(Convert.FromBase64String(kv.Value))))), ct, action, detail);

    /// <summary>A file that travels with a project: one of its stored files, or the raw file of an import.</summary>
    public sealed record Part(string Kind, string Name, Func<Stream> Open);

    /// <summary>The bulk of a project, read as often as needed (once to check the chain, once to write it).</summary>
    public sealed record Parts(Func<IEnumerable<RecordRow>> Records, Func<IEnumerable<AuditEntry>> Audit, Func<IEnumerable<StreamMessage>> Messages, IEnumerable<Part> Files);

    public async Task<(long Entries, string Head)> ReceiveAsync(ProjectBundle bundle, Parts parts, CancellationToken ct, string action = "project.moved_in", string? detail = null)
    {
        var here = options.Value.Region;
        var p = bundle.Project;
        var check = AuditChain.Verify(parts.Audit(), p);
        if (!check.Valid) throw new ApiError(422, "chain_broken", $"The project's audit chain does not hold together: {check.Problem}");

        var existing = await db.Projects.SingleOrDefaultAsync(x => x.Id == p.Id, ct);
        if (existing is { MovedAt: null }) throw new ApiError(409, "exists", $"Project {p.Id} is already in {here}.");
        if (existing is not null) db.Projects.Remove(existing); // A stub from when it moved away before: it is coming back.
        await db.SaveChangesAsync(ct);
        await Partitions.EnsureAsync(db, p.Id, ct);

        // Files first: if anything fails after this, the rows were never written.
        foreach (var file in parts.Files)
        {
            await using var content = file.Open();
            var key = file.Kind == "source" ? Import.ImportService.SourcePrefix(p.Id) + file.Name : Storage.StorageService.BlobKey(p.Id, file.Name);
            await blobs.WriteAsync(key, content, "application/octet-stream", ct);
        }

        // One transaction: the project arrives whole or not at all. The bulk is written in batches.
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        p.Region = here;
        p.MovedAt = null;
        p.SilverSchema = p.SilverRole = p.SilverPasswordProtected = null;
        p.ConcurrencyStamp = Guid.NewGuid();
        db.Projects.Add(p);
        db.Collections.AddRange(bundle.Collections);
        db.ApiKeys.AddRange(bundle.Keys);
        db.Proposals.AddRange(bundle.Proposals);
        db.A2aTasks.AddRange(bundle.Tasks);
        db.RemoteAgents.AddRange(bundle.Agents);
        db.Handoffs.AddRange(bundle.Handoffs);
        db.Buckets.AddRange(bundle.Buckets);
        db.Files.AddRange(bundle.Files);
        foreach (var w in bundle.Webhooks)
        {
            w.LeaseOwner = null;
            w.LeaseUntil = null;
        }

        db.Webhooks.AddRange(bundle.Webhooks);
        foreach (var g in bundle.Gold)
        {
            g.LastSeq = 0;
            g.LastHash = AuditChain.Genesis;
            g.Rows = 0;
            g.BuiltAt = null;
        }

        db.GoldViews.AddRange(bundle.Gold);
        db.DroppedTables.AddRange(bundle.Dropped);
        db.Functions.AddRange(bundle.Functions);
        db.FunctionSecrets.AddRange(bundle.FunctionSecrets);
        foreach (var j in bundle.Jobs.Where(j => j.Status == JobStatus.Running))
        {
            j.Status = JobStatus.Queued;
            j.LeaseOwner = null;
            j.LeaseUntil = null;
        }

        db.FunctionJobs.AddRange(bundle.Jobs);
        // Signed-in app users sign in again after a move: their refresh tokens stay behind.
        db.AppAuthConfigs.AddRange(bundle.AppAuth);
        db.AppUsers.AddRange(bundle.AppUsers);
        db.AppIdentities.AddRange(bundle.AppIdentities);
        db.StreamTopics.AddRange(bundle.Topics);
        db.StreamPartitions.AddRange(bundle.StreamHeads);
        db.StreamGroups.AddRange(bundle.Groups);
        foreach (var c in bundle.Cursors)
        {
            c.Owner = null;
            c.LeaseUntil = null;
            c.Position = c.Committed;
        }

        db.StreamCursors.AddRange(bundle.Cursors);
        db.Governance.AddRange(bundle.Governance);
        db.ProposalComments.AddRange(bundle.Comments);
        db.AuditAnchors.AddRange(bundle.Anchors);
        foreach (var s in bundle.Sinks) s.LeaseUntil = null;
        db.AuditSinks.AddRange(bundle.Sinks);
        db.Branches.AddRange(bundle.Branches);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        var size = Math.Clamp(options.Value.MoveBatchSize, 1, 50_000);
        foreach (var batch in parts.Records().Chunk(size)) { db.Records.AddRange(batch); await db.SaveChangesAsync(ct); db.ChangeTracker.Clear(); }
        foreach (var batch in parts.Audit().Chunk(size)) { db.AuditEntries.AddRange(batch); await db.SaveChangesAsync(ct); db.ChangeTracker.Clear(); }
        foreach (var batch in parts.Messages().Chunk(size)) { db.StreamMessages.AddRange(batch); await db.SaveChangesAsync(ct); db.ChangeTracker.Clear(); }
        await tx.CommitAsync(ct);

        // The chain carries on here.
        await writer.WriteAsync(p.Id, scope =>
        {
            scope.Audit(new Actor("region:" + bundle.From, bundle.From, "system"), action, detail: detail ?? $"from {bundle.From} to {here}, chain checked");
            return Task.FromResult(true);
        }, ct);

        var moved = await db.Projects.AsNoTracking().SingleAsync(x => x.Id == p.Id, ct);
        await directory.RegisterProjectAsync(moved, ct);
        await directory.RegisterKeysAsync(p.Id, here, bundle.Keys.Where(k => k.RevokedAt is null).Select(k => k.KeyHash), ct);
        await silver.EnableAsync(p.Id, ct);
        return (moved.LastSeq, moved.LastAuditHash);
    }
}
