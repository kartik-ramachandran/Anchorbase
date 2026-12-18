using System.Text.Json.Nodes;
using Anchorbase.Api.Auth;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Functions;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Anchorbase.Api.Storage;
using Microsoft.EntityFrameworkCore;

namespace Anchorbase.Api.Services;

/// <summary>A branch, as its parent lists it.</summary>
public sealed record BranchDto(string Id, string Name, DateTime CreatedAt, string CreatedBy, DateTime? MergedAt, string? MergedBy);

/// <summary>One difference between a branch and its parent, and whether merging applies it by default.</summary>
public sealed record BranchChange(string Kind, string Target, string Summary, bool Destructive);

public sealed record BranchStep(string Kind, string Target, bool Ok, string? Error);

/// <summary>
/// Preview branches, like Supabase's: a branch is a new project made from another, for trying changes to its tables,
/// functions, rules and policies without touching it. Diff says what the branch changed; merge applies those changes to
/// the parent through the same code a person's changes go through, each checked and in the parent's audit log.
/// Rows are not merged (a branch's data is test data). Renames show as a drop and an add; drops happen only when asked.
/// </summary>
public sealed class BranchService(IServiceScopeFactory scopes, ProjectDatabases databases)
{
    public const int MaxCopiedRows = 10_000;

    /// <summary>An owner of the given project, acting as the person or key that asked.</summary>
    private static Principal OwnerIn(Principal who, string projectId) =>
        new(who.KeyId, who.Name, PrincipalKind.Owner, projectId, []);

    private sealed record Snapshot(
        Dictionary<string, (CollectionDef Def, List<FieldDef> Fields, List<IndexDef> Indexes)> Tables,
        Dictionary<string, FunctionDef> Functions, GovernanceDto Governance, AppAuthConfigDto Auth, Dictionary<string, BucketDto> Buckets);

    private async Task<Snapshot> SnapshotAsync(Principal who, string projectId, CancellationToken ct)
    {
        using var scope = scopes.CreateProjectScope(projectId);
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AnchorDb>();
        var owner = OwnerIn(who, projectId);
        var tables = (await db.Collections.AsNoTracking().Where(c => c.ProjectId == projectId && !c.Name.StartsWith("~")).ToListAsync(ct))
            .ToDictionary(c => c.Name, c => (c, Json.Read<List<FieldDef>>(c.FieldsJson), string.IsNullOrEmpty(c.IndexesJson) ? new List<IndexDef>() : Json.Read<List<IndexDef>>(c.IndexesJson)));
        var functions = (await db.Functions.AsNoTracking().Where(f => f.ProjectId == projectId).ToListAsync(ct)).ToDictionary(f => f.Name);
        var gov = await sp.GetRequiredService<GovernanceService>().GetAsync(owner, projectId, ct);
        var auth = await sp.GetRequiredService<AppAuthService>().GetConfigAsync(owner, projectId, ct);
        var buckets = (await sp.GetRequiredService<StorageService>().ListBucketsAsync(owner, projectId, ct)).ToDictionary(b => b.Name);
        return new Snapshot(tables, functions, gov, auth, buckets);
    }

    private static async Task<Project> ProjectAsync(AnchorDb db, string id, CancellationToken ct) =>
        await db.Projects.AsNoTracking().SingleOrDefaultAsync(p => p.Id == id, ct) ?? throw new ApiError(404, "not_found", "No such project.");

    /// <summary>Tables in an order where each comes after the tables it references (a table may reference itself).</summary>
    private static List<string> InOrder(IReadOnlyDictionary<string, (CollectionDef Def, List<FieldDef> Fields, List<IndexDef> Indexes)> tables, IEnumerable<string> names)
    {
        var wanted = names.ToHashSet();
        var done = new List<string>();
        var visiting = new HashSet<string>();
        void Visit(string t)
        {
            if (done.Contains(t) || !visiting.Add(t)) return;
            foreach (var r in tables[t].Fields.Select(f => f.References).OfType<string>().Where(r => r != t && wanted.Contains(r))) Visit(r);
            done.Add(t);
        }

        foreach (var t in wanted.Order(StringComparer.Ordinal)) Visit(t);
        return done;
    }

    // ---------------------------------------------------------------- Making and listing branches

    public async Task<object> CreateAsync(Principal who, string parentId, string? name, bool withData, CancellationToken ct)
    {
        var (branch, made, copied, snapshot) = await CreateCoreAsync(who, parentId, name, ct);
        if (withData) copied["rows"] = await CopyRowsAsync(who, parentId, branch.Id, snapshot, ct);
        await RecordAsync(who, parentId, branch, withData ? ", with a copy of the rows" : "", ct);
        return new { branch, project = made.Project, ownerKey = made.OwnerKey, copied };
    }

    /// <summary>
    /// Point in time: a new project (a branch) with this one's tables, functions and rules, and its rows as they were at
    /// a moment (a time, or an entry of the audit log), rebuilt from the log. Data erased since stays erased; fields
    /// dropped since are left out. The copy's own history starts at that moment.
    /// </summary>
    public async Task<object> CopyAsOfAsync(Principal who, string parentId, string? name, DateTime? at, long? seq, CancellationToken ct)
    {
        if (!who.IsOwner) throw new ApiError(403, "forbidden", "Only a project admin restores copies.");
        long upTo;
        var rows = new Dictionary<(string Table, string Id), JsonObject?>();
        await using (var db = databases.Open(parentId))
        {
            upTo = seq ?? (at is { } when
                ? await db.AuditEntries.Where(e => e.ProjectId == parentId && e.At <= when).MaxAsync(e => (long?)e.Seq, ct) ?? 0
                : throw new ApiError(422, "invalid", "Say when: a time (at) or an audit entry (seq)."));
            if (upTo <= 0) throw new ApiError(422, "invalid", "The project had no changes yet at that moment.");
            var entries = db.AuditEntries.AsNoTracking().Where(e => e.ProjectId == parentId && e.Seq <= upTo && e.RecordId != null
                    && (e.Action == "record.created" || e.Action == "record.updated" || e.Action == "record.deleted" || e.Action == "record.erased"))
                .OrderBy(e => e.Seq).Select(e => new { e.Collection, e.RecordId, e.Action, e.AfterJson, e.ErasedAt });
            await foreach (var e in entries.AsAsyncEnumerable().WithCancellation(ct))
                rows[(e.Collection!, e.RecordId!)] = e.Action is "record.deleted" or "record.erased" || e.ErasedAt is not null ? null : JsonNode.Parse(e.AfterJson ?? "null") as JsonObject;
        }

        var live = rows.Where(kv => kv.Value is not null).ToList();
        if (live.Count > MaxCopiedRows) throw new ApiError(409, "too_many_rows", $"{live.Count:N0} rows at that moment; a copy holds at most {MaxCopiedRows:N0}.");
        var label = string.IsNullOrWhiteSpace(name) ? $"as of entry {upTo}" : name;
        var (branch, made, copied, snapshot) = await CreateCoreAsync(who, parentId, label, ct);

        using (var scope = scopes.CreateProjectScope(branch.Id))
        {
            var records = scope.ServiceProvider.GetRequiredService<RecordService>();
            var owner = OwnerIn(who, branch.Id);
            int written = 0, skipped = 0;
            foreach (var table in InOrder(snapshot.Tables, snapshot.Tables.Keys))
            {
                var known = snapshot.Tables[table].Fields.Select(f => f.Name).ToHashSet();
                foreach (var batch in live.Where(kv => kv.Key.Table == table).Chunk(500))
                {
                    var changes = batch.Select(kv => new ChangeRequest(table, "create", kv.Key.Id,
                        new JsonObject(kv.Value!.Where(f => known.Contains(f.Key)).Select(f => KeyValuePair.Create(f.Key, f.Value?.DeepClone()))), null,
                        $"Restored as of entry {upTo} of {parentId}")).ToList();
                    var outcomes = await records.SubmitEachAsync(owner, branch.Id, changes, ct);
                    written += outcomes.Count(o => o is WriteOutcome.Applied);
                    skipped += outcomes.Count(o => o is not WriteOutcome.Applied);
                }
            }

            skipped += live.Count(kv => !snapshot.Tables.ContainsKey(kv.Key.Table)); // Tables renamed or dropped since.
            copied["rows"] = written;
            copied["rowsSkipped"] = skipped;
            copied["asOfSeq"] = upTo;
        }

        await RecordAsync(who, parentId, branch, $", a copy as of entry {upTo}", ct);
        return new { branch, project = made.Project, ownerKey = made.OwnerKey, copied };
    }

    private async Task<(BranchDto Branch, (ProjectDto Project, CreatedKey OwnerKey) Made, JsonObject Copied, Snapshot Snapshot)> CreateCoreAsync(
        Principal who, string parentId, string? name, CancellationToken ct)
    {
        if (!who.IsOwner) throw new ApiError(403, "forbidden", "Only a project admin makes branches.");
        name = name?.Trim() ?? "";
        if (name.Length is 0 or > 80) throw new ApiError(422, "invalid", "Name the branch (up to 80 characters), e.g. the git branch it is for.");

        Project parent;
        await using (var db = databases.Open(parentId)) parent = await ProjectAsync(db, parentId, ct);
        if (parent.BranchOf is not null) throw new ApiError(409, "is_branch", "This project is itself a branch; branch its parent instead.");
        var snapshot = await SnapshotAsync(who, parentId, ct);

        (ProjectDto Project, CreatedKey OwnerKey) made;
        using (var scope = scopes.CreateProjectScope(parentId))
            made = await scope.ServiceProvider.GetRequiredService<AdminService>().CreateBranchProjectAsync(who.Actor, parent, name, ct);
        var branchId = made.Project.Id;

        // The parent's shape, in the branch: tables (in reference order), indexes, buckets, functions, rules, policies.
        var copied = new JsonObject();
        using (var scope = scopes.CreateProjectScope(branchId))
        {
            var sp = scope.ServiceProvider;
            var owner = OwnerIn(who, branchId);
            var admin = sp.GetRequiredService<AdminService>();
            foreach (var t in InOrder(snapshot.Tables, snapshot.Tables.Keys))
            {
                var (def, fields, _) = snapshot.Tables[t];
                await admin.CreateCollectionAsync(owner, branchId, t, def.Description, fields, ct);
            }

            foreach (var (t, (_, _, indexes)) in snapshot.Tables)
                foreach (var ix in indexes)
                    await admin.CreateIndexAsync(owner, branchId, t, ix.Fields, ct, ix.Unique);
            var storage = sp.GetRequiredService<StorageService>();
            foreach (var b in snapshot.Buckets.Values)
                await storage.CreateBucketAsync(owner, branchId, b.Name, b.Public, b.MaxBytes, b.AllowedTypes, ct);
            var functions = sp.GetRequiredService<FunctionService>();
            foreach (var f in snapshot.Functions.Values) await functions.CreateAsync(owner, branchId, BodyOf(f), ct);
            await sp.GetRequiredService<GovernanceService>().UpdateAsync(owner, branchId, GovernanceBodyOf(snapshot.Governance), ct);
            await sp.GetRequiredService<AppAuthService>().UpdateConfigAsync(owner, branchId, AuthBodyOf(snapshot.Auth), ct);
            copied["tables"] = snapshot.Tables.Count;
            copied["functions"] = snapshot.Functions.Count;
            copied["buckets"] = snapshot.Buckets.Count;
        }

        return (new BranchDto(branchId, name, Clock.Now(), who.Name, null, null), made, copied, snapshot);
    }

    /// <summary>The parent keeps the list of its branches, and the fact in its log.</summary>
    private async Task RecordAsync(Principal who, string parentId, BranchDto branch, string note, CancellationToken ct)
    {
        using var scope = scopes.CreateProjectScope(parentId);
        await scope.ServiceProvider.GetRequiredService<ProjectWriter>().WriteAsync(parentId, s =>
        {
            s.Db.Branches.Add(new ProjectBranch { ParentId = parentId, BranchId = branch.Id, Name = branch.Name, CreatedAt = branch.CreatedAt, CreatedBy = who.Name });
            s.Audit(who.Actor, "branch.created", detail: $"{branch.Name} ({branch.Id}){note}");
            return Task.FromResult(true);
        }, ct);
    }

    /// <summary>A copy of the parent's rows (up to <see cref="MaxCopiedRows"/>), written fresh: the branch's history starts here.</summary>
    private async Task<int> CopyRowsAsync(Principal who, string parentId, string branchId, Snapshot snapshot, CancellationToken ct)
    {
        var order = InOrder(snapshot.Tables, snapshot.Tables.Keys);
        var rows = new List<RecordRow>();
        await using (var db = databases.Open(parentId))
        {
            var total = await db.Records.CountAsync(r => r.ProjectId == parentId && !r.Deleted && !r.Collection.StartsWith("~"), ct);
            if (total > MaxCopiedRows) throw new ApiError(409, "too_many_rows", $"The parent has {total:N0} rows; a branch copies at most {MaxCopiedRows:N0}. Make the branch without data, and seed it.");
            rows = await db.Records.AsNoTracking().Where(r => r.ProjectId == parentId && !r.Deleted && !r.Collection.StartsWith("~")).ToListAsync(ct);
        }

        using var scope = scopes.CreateProjectScope(branchId);
        var records = scope.ServiceProvider.GetRequiredService<RecordService>();
        var owner = OwnerIn(who, branchId);
        var copied = 0;
        foreach (var table in order)
        {
            foreach (var batch in rows.Where(r => r.Collection == table).OrderBy(r => r.Seq).Chunk(500))
            {
                var changes = batch.Select(r => new ChangeRequest(table, "create", r.Id, JsonNode.Parse(r.DataJson!) as JsonObject, null, $"Copied from {parentId}")).ToList();
                await records.SubmitManyAsync(owner, branchId, changes, ct);
                copied += batch.Length;
            }
        }

        return copied;
    }

    public async Task<IReadOnlyList<BranchDto>> ListAsync(Principal who, string parentId, CancellationToken ct)
    {
        if (!who.IsOwner) throw new ApiError(403, "forbidden", "Only a project admin sees branches.");
        await using var db = databases.Open(parentId);
        return (await db.Branches.AsNoTracking().Where(b => b.ParentId == parentId && b.DeletedAt == null).OrderByDescending(b => b.CreatedAt).ToListAsync(ct))
            .Select(b => new BranchDto(b.BranchId, b.Name, b.CreatedAt, b.CreatedBy, b.MergedAt, b.MergedBy)).ToList();
    }

    private async Task<ProjectBranch> BranchAsync(string parentId, string branchId, CancellationToken ct)
    {
        await using var db = databases.Open(parentId);
        return await db.Branches.AsNoTracking().SingleOrDefaultAsync(b => b.ParentId == parentId && b.BranchId == branchId && b.DeletedAt == null, ct)
               ?? throw new ApiError(404, "not_found", "No such branch of this project.");
    }

    // ---------------------------------------------------------------- What the branch changed

    public async Task<IReadOnlyList<BranchChange>> DiffAsync(Principal who, string parentId, string branchId, CancellationToken ct)
    {
        if (!who.IsOwner) throw new ApiError(403, "forbidden", "Only a project admin compares branches.");
        await BranchAsync(parentId, branchId, ct);
        var (main, branch) = (await SnapshotAsync(who, parentId, ct), await SnapshotAsync(who, branchId, ct));
        return Diff(main, branch);
    }

    private static List<BranchChange> Diff(Snapshot main, Snapshot branch)
    {
        var changes = new List<BranchChange>();
        foreach (var t in InOrder(branch.Tables, branch.Tables.Keys.Except(main.Tables.Keys)))
            changes.Add(new("table.add", t, $"New table with {branch.Tables[t].Fields.Count} fields", false));
        foreach (var t in main.Tables.Keys.Intersect(branch.Tables.Keys).Order(StringComparer.Ordinal))
        {
            var (m, b) = (main.Tables[t], branch.Tables[t]);
            foreach (var f in b.Fields.Where(f => m.Fields.All(x => x.Name != f.Name))) changes.Add(new("field.add", $"{t}.{f.Name}", $"New {f.Type} field", false));
            foreach (var f in b.Fields)
                if (m.Fields.FirstOrDefault(x => x.Name == f.Name) is { } old && Json.Write(old) != Json.Write(f))
                    changes.Add(new("field.change", $"{t}.{f.Name}", Describe(old, f), false));
            foreach (var f in m.Fields.Where(f => b.Fields.All(x => x.Name != f.Name))) changes.Add(new("field.drop", $"{t}.{f.Name}", "Not in the branch", true));
            foreach (var ix in b.Indexes.Where(i => !m.Indexes.Any(x => x.Fields.SequenceEqual(i.Fields) && x.Unique == i.Unique)))
                changes.Add(new("index.add", $"{t}({string.Join(", ", ix.Fields)})", ix.Unique ? "New unique index" : "New index", false));
            foreach (var ix in m.Indexes.Where(i => !b.Indexes.Any(x => x.Fields.SequenceEqual(i.Fields) && x.Unique == i.Unique)))
                changes.Add(new("index.drop", $"{t}({string.Join(", ", ix.Fields)})", "Not in the branch", true));
        }

        foreach (var t in main.Tables.Keys.Except(branch.Tables.Keys).Order(StringComparer.Ordinal)) changes.Add(new("table.drop", t, "Not in the branch", true));
        foreach (var b in branch.Buckets.Keys.Except(main.Buckets.Keys).Order(StringComparer.Ordinal)) changes.Add(new("bucket.add", b, "New bucket", false));
        foreach (var (name, f) in branch.Functions.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            if (!main.Functions.TryGetValue(name, out var old)) changes.Add(new("function.add", name, $"New {f.Language} function", false));
            else if (Json.Write(BodyOf(old)) != Json.Write(BodyOf(f))) changes.Add(new("function.change", name, old.Code != f.Code ? "Code changed" : "Settings changed", false));
        }

        foreach (var name in main.Functions.Keys.Except(branch.Functions.Keys).Order(StringComparer.Ordinal)) changes.Add(new("function.drop", name, "Not in the branch", true));
        if (Json.Write(GovernanceBodyOf(main.Governance)) != Json.Write(GovernanceBodyOf(branch.Governance)))
            changes.Add(new("governance.change", "governance", $"{branch.Governance.Policies.Count} policies, approval and guard settings", false));
        if (Json.Write(main.Auth.Rules) != Json.Write(branch.Auth.Rules) || Json.Write(main.Auth.StorageRules) != Json.Write(branch.Auth.StorageRules))
            changes.Add(new("auth.change", "auth", "App-user row and file rules", false));
        return changes;
    }

    private static string Describe(FieldDef a, FieldDef b)
    {
        var bits = new List<string>();
        if (a.Type != b.Type) bits.Add($"type {a.Type} → {b.Type}");
        if (a.Required != b.Required) bits.Add(b.Required ? "now required" : "now optional");
        if (a.Unique != b.Unique) bits.Add(b.Unique ? "now unique" : "no longer unique");
        if (a.References != b.References) bits.Add($"references {a.References ?? "nothing"} → {b.References ?? "nothing"}");
        if (a.OnDelete != b.OnDelete) bits.Add($"on delete {a.OnDelete ?? "no rule"} → {b.OnDelete ?? "no rule"}");
        if (!JsonNode.DeepEquals(a.Default, b.Default)) bits.Add("default changed");
        if ((a.Min, a.Max, a.MinLength, a.MaxLength, a.Pattern) != (b.Min, b.Max, b.MinLength, b.MaxLength, b.Pattern)) bits.Add("checks changed");
        if (!(a.Values ?? []).SequenceEqual(b.Values ?? [])) bits.Add("allowed values changed");
        if (a.Description != b.Description) bits.Add("description changed");
        return bits.Count == 0 ? "Changed" : string.Join("; ", bits);
    }

    // ---------------------------------------------------------------- Merging into the parent

    public async Task<object> MergeAsync(Principal who, string parentId, string branchId, bool dryRun, bool allowDrop, CancellationToken ct)
    {
        if (!who.IsOwner) throw new ApiError(403, "forbidden", "Only a project admin merges branches.");
        var record = await BranchAsync(parentId, branchId, ct);
        var (main, branch) = (await SnapshotAsync(who, parentId, ct), await SnapshotAsync(who, branchId, ct));
        var changes = Diff(main, branch);
        var plan = changes.Where(c => allowDrop || !c.Destructive).ToList();
        var skipped = changes.Except(plan).ToList();
        if (dryRun) return new { dryRun = true, plan, skipped };

        // Drops last, and in reverse: indexes and fields before the tables, functions after the rest.
        var ordered = plan.Where(c => !c.Destructive).Concat(plan.Where(c => c.Destructive).OrderBy(c => c.Kind switch { "index.drop" => 0, "field.drop" => 1, "table.drop" => 2, _ => 3 })).ToList();
        var steps = new List<BranchStep>();
        using (var scope = scopes.CreateProjectScope(parentId))
        {
            var sp = scope.ServiceProvider;
            var owner = OwnerIn(who, parentId);
            foreach (var c in ordered)
            {
                try
                {
                    await ApplyAsync(sp, owner, parentId, c, main, branch, ct);
                    steps.Add(new BranchStep(c.Kind, c.Target, true, null));
                }
                catch (ApiError e)
                {
                    steps.Add(new BranchStep(c.Kind, c.Target, false, e.Message));
                    break; // Stop at the first that fails: what is done is done, and says so.
                }
            }

            var ok = steps.All(s => s.Ok);
            await sp.GetRequiredService<ProjectWriter>().WriteAsync(parentId, async s =>
            {
                if (ok)
                {
                    var tracked = await s.Db.Branches.SingleAsync(b => b.ParentId == parentId && b.BranchId == branchId, ct);
                    tracked.MergedAt = Clock.Now();
                    tracked.MergedBy = who.Name;
                }

                s.Audit(who.Actor, ok ? "branch.merged" : "branch.merge_failed",
                    detail: $"{record.Name} ({branchId}): {steps.Count(x => x.Ok)} of {ordered.Count} changes applied" + (skipped.Count > 0 ? $"; {skipped.Count} drops left out" : ""));
                return true;
            }, ct);
            return new { merged = ok, steps, skipped };
        }
    }

    private static async Task ApplyAsync(IServiceProvider sp, Principal owner, string parentId, BranchChange c, Snapshot main, Snapshot branch, CancellationToken ct)
    {
        var admin = sp.GetRequiredService<AdminService>();
        var schema = sp.GetRequiredService<SchemaService>();
        var (table, rest) = c.Target.IndexOf('.') is > 0 and var dot && c.Kind.StartsWith("field.") ? (c.Target[..dot], c.Target[(dot + 1)..]) : (c.Target, "");
        switch (c.Kind)
        {
            case "table.add":
                await admin.CreateCollectionAsync(owner, parentId, c.Target, branch.Tables[c.Target].Def.Description, branch.Tables[c.Target].Fields, ct);
                foreach (var ix in branch.Tables[c.Target].Indexes) await admin.CreateIndexAsync(owner, parentId, c.Target, ix.Fields, ct, ix.Unique);
                break;
            case "field.add":
                await schema.AddFieldAsync(owner, parentId, table, branch.Tables[table].Fields.Single(f => f.Name == rest), ct);
                break;
            case "field.change":
                await schema.ChangeFieldAsync(owner, parentId, table, rest, ChangeOf(main.Tables[table].Fields.Single(f => f.Name == rest), branch.Tables[table].Fields.Single(f => f.Name == rest)), ct);
                break;
            case "field.drop":
                await schema.DropFieldAsync(owner, parentId, table, rest, ct);
                break;
            case "index.add" or "index.drop":
            {
                var name = c.Target[..c.Target.IndexOf('(')];
                var fields = c.Target[(c.Target.IndexOf('(') + 1)..^1].Split(", ");
                if (c.Kind == "index.add")
                    await admin.CreateIndexAsync(owner, parentId, name, fields, ct, branch.Tables[name].Indexes.First(i => i.Fields.SequenceEqual(fields)).Unique);
                else
                    await admin.DropIndexAsync(owner, parentId, name, main.Tables[name].Indexes.First(i => i.Fields.SequenceEqual(fields)).Name, ct);
                break;
            }

            case "table.drop":
                await schema.DropTableAsync(owner, parentId, c.Target, c.Target, ct);
                break;
            case "bucket.add":
            {
                var b = branch.Buckets[c.Target];
                await sp.GetRequiredService<StorageService>().CreateBucketAsync(owner, parentId, b.Name, b.Public, b.MaxBytes, b.AllowedTypes, ct);
                break;
            }

            case "function.add":
                await sp.GetRequiredService<FunctionService>().CreateAsync(owner, parentId, BodyOf(branch.Functions[c.Target]), ct);
                break;
            case "function.change":
                await sp.GetRequiredService<FunctionService>().UpdateAsync(owner, parentId, c.Target, BodyOf(branch.Functions[c.Target]) with { Name = null }, ct);
                break;
            case "function.drop":
                await sp.GetRequiredService<FunctionService>().DeleteAsync(owner, parentId, c.Target, ct);
                break;
            case "governance.change":
                await sp.GetRequiredService<GovernanceService>().UpdateAsync(owner, parentId, GovernanceBodyOf(branch.Governance), ct);
                break;
            case "auth.change":
                await sp.GetRequiredService<AppAuthService>().UpdateConfigAsync(owner, parentId,
                    new AppAuthConfigBody(null, null, null, null, null, null, null, null, null, null, branch.Auth.Rules.ToList(), StorageRules: branch.Auth.StorageRules.ToList()), ct);
                break;
        }
    }

    /// <summary>A field change that takes a field from how the parent has it to how the branch has it.</summary>
    private static FieldChange ChangeOf(FieldDef a, FieldDef b) => new(
        Type: a.Type != b.Type ? b.Type : null, Required: a.Required != b.Required ? b.Required : null,
        Values: b.Values, ClearValues: b.Values is null && a.Values is not null ? true : null,
        Description: a.Description != b.Description ? b.Description ?? "" : null,
        References: b.References, ClearReferences: b.References is null && a.References is not null ? true : null, Dimensions: b.Dimensions,
        Unique: a.Unique != b.Unique ? b.Unique : null,
        Default: b.Default, ClearDefault: b.Default is null && a.Default is not null ? true : null,
        Min: b.Min, Max: b.Max, MinLength: b.MinLength, MaxLength: b.MaxLength, Pattern: b.Pattern,
        ClearChecks: (b.Min, b.Max, b.MinLength, b.MaxLength, b.Pattern) == (null, null, null, null, null) && (a.Min, a.Max, a.MinLength, a.MaxLength, a.Pattern) != (null, null, null, null, null) ? true : null,
        OnDelete: a.OnDelete != b.OnDelete ? b.OnDelete ?? "" : null);

    private static FunctionBody BodyOf(FunctionDef f) => new(
        f.Name, f.Description, f.Code, f.Enabled, f.Public, f.Approval, f.TimeoutSeconds, f.Schedule ?? "", f.TimeZone ?? "", f.Topic ?? "",
        f.Retries, f.MissedRuns, f.JobTimeoutSeconds, f.Concurrency, f.Language);

    private static GovernanceBody GovernanceBodyOf(GovernanceDto g) => new(
        g.Policies.ToList(), g.ApprovalsByPeopleOnly, g.RequireStrongAuthToApprove, g.ProposalLifetimeHours, g.RemindAfterHours,
        null, null, null, g.PauseAgentAbovePerMinute, g.VerifyEveryHours, g.FullVerifyEveryDays);

    private static AppAuthConfigBody AuthBodyOf(AppAuthConfigDto a) => new(
        a.Enabled, a.AllowSignUp, a.PasswordSignIn, a.ConfirmEmail, a.MagicLinks, a.RequireMfa, a.SiteUrl, a.RedirectUrls.ToList(), a.AccessTokenMinutes,
        null, a.Rules.ToList(), a.AllowedOrigins.ToList(), a.StorageRules.ToList());

    // ---------------------------------------------------------------- Deleting

    public async Task DeleteAsync(Principal who, string parentId, string branchId, CancellationToken ct)
    {
        if (!who.IsOwner) throw new ApiError(403, "forbidden", "Only a project admin deletes branches.");
        var record = await BranchAsync(parentId, branchId, ct);
        string name;
        await using (var db = databases.Open(branchId)) name = (await ProjectAsync(db, branchId, ct)).Name;
        using (var scope = scopes.CreateProjectScope(branchId))
            await scope.ServiceProvider.GetRequiredService<Regions.RegionMover>().DeleteProjectAsync(OwnerIn(who, branchId), branchId, name, ct);
        using (var scope = scopes.CreateProjectScope(parentId))
        {
            await scope.ServiceProvider.GetRequiredService<ProjectWriter>().WriteAsync(parentId, async s =>
            {
                var tracked = await s.Db.Branches.SingleAsync(b => b.ParentId == parentId && b.BranchId == branchId, ct);
                tracked.DeletedAt = Clock.Now();
                s.Audit(who.Actor, "branch.deleted", detail: $"{record.Name} ({branchId})");
                return true;
            }, ct);
        }
    }
}
