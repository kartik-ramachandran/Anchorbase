using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Services;

public sealed record KeyDto(string Id, string Name, string Kind, string Prefix, IReadOnlyList<Grant> Grants, DateTime CreatedAt, DateTime? RevokedAt)
{
    public static KeyDto From(ApiKey k) =>
        new(k.Id, k.Name, k.Kind, k.Prefix, Json.Read<List<Grant>>(k.GrantsJson), k.CreatedAt, k.RevokedAt);
}

/// <summary>A key as created. The secret is shown this once and never stored.</summary>
public sealed record CreatedKey(KeyDto Key, string Secret);

public sealed record ProjectDto(string Id, string Name, string Region, DateTime CreatedAt, long LastSeq)
{
    public static ProjectDto From(Project p) => new(p.Id, p.Name, p.Region, p.CreatedAt, p.LastSeq);
}

/// <summary>Projects, keys, collections and packs: the parts of a project only its owners change.</summary>
public sealed class AdminService(AnchorDb db, ProjectWriter writer, PackCatalog packs, IOptions<AnchorOptions> options,
    Microsoft.Extensions.Caching.Memory.IMemoryCache cache, Regions.ControlPlane directory, Silver.SilverService silver,
    ProjectDatabases databases, IServiceScopeFactory scopes)
{
    /// <summary>
    /// A new project's own database, its first rows written there, and silver turned on in it. The audit entry and
    /// keys go in with the project row, in one save.
    /// </summary>
    private async Task<Project> StartProjectAsync(Project project, Func<WriteScope, CreatedKey?> first, Action<CreatedKey?> created, CancellationToken ct)
    {
        await databases.CreateDatabaseAsync(project.Id, ct);
        await using (var own = databases.Open(project.Id))
        {
            await Data.Partitions.EnsureAsync(own, project.Id, ct); // Its own tables, before its first row.
            own.Projects.Add(project);
            created(first(new WriteScope(own, project)));
            await own.SaveChangesAsync(ct);
        }

        await directory.RegisterProjectAsync(project, ct);
        if (options.Value.SilverByDefault)
        {
            using var scope = scopes.CreateProjectScope(project.Id);
            await scope.ServiceProvider.GetRequiredService<Silver.SilverService>().EnableAsync(project.Id, ct);
        }

        return project;
    }

    public async Task<(ProjectDto Project, CreatedKey OwnerKey)> CreateProjectAsync(Principal admin, string name, CancellationToken ct)
    {
        if (admin.Kind != PrincipalKind.Admin) throw new ApiError(403, "forbidden", "Only the platform admin key creates projects.");
        if (string.IsNullOrWhiteSpace(name)) throw new ApiError(422, "invalid", "A project needs a name.");

        var project = new Project
        {
            Id = Ids.New("prj"),
            Name = name.Trim(),
            Region = options.Value.Region,
            CreatedAt = Clock.Now(),
            LastAuditHash = AuditChain.Genesis,
        };
        CreatedKey? owner = null;
        await StartProjectAsync(project, scope =>
        {
            scope.Audit(admin.Actor, "project.created", detail: $"{project.Name} in {project.Region}");
            return NewKey(scope, admin.Actor, "owner", "owner", []);
        }, key => owner = key, ct);
        await directory.RegisterKeysAsync(project.Id, project.Region, [Keys.Hash(owner!.Secret)], ct);
        return (ProjectDto.From(project), owner);
    }

    /// <summary>A project owned by an organisation. Its members open it in the studio, so no owner key is made.</summary>
    public async Task<ProjectDto> CreateOrgProjectAsync(Actor creator, string organizationId, string name, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ApiError(422, "invalid", "A project needs a name.");
        var project = new Project
        {
            Id = Ids.New("prj"),
            Name = name.Trim(),
            Region = options.Value.Region,
            CreatedAt = Clock.Now(),
            LastAuditHash = AuditChain.Genesis,
            OrganizationId = organizationId,
        };
        await StartProjectAsync(project, scope =>
        {
            scope.Audit(creator, "project.created", detail: $"{project.Name} in {project.Region}");
            return null;
        }, _ => { }, ct);
        return ProjectDto.From(project);
    }

    public async Task<IReadOnlyList<KeyDto>> ListKeysAsync(string projectId, CancellationToken ct) =>
        (await db.ApiKeys.AsNoTracking().Where(k => k.ProjectId == projectId).OrderBy(k => k.CreatedAt).ToListAsync(ct))
        .Select(KeyDto.From).ToList();

    public Task<CreatedKey> CreateKeyAsync(
        Principal owner, string projectId, string name, string kind, string? role, IReadOnlyList<Grant>? grants, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ApiError(422, "invalid", "A key needs a name.");
        if (kind is not ("owner" or "agent")) throw new ApiError(422, "invalid", "Kind must be owner or agent.");

        IReadOnlyList<Grant> resolved = [];
        if (kind == "agent")
        {
            if (role is not null)
            {
                resolved = packs.FindRole(role)?.Grants
                    ?? throw new ApiError(422, "invalid", $"No pack role '{role}'. Use pack/role, for example billing/analyst.");
            }
            else if (grants is { Count: > 0 })
            {
                resolved = grants;
            }
            else
            {
                throw new ApiError(422, "invalid", "An agent key needs a role or at least one grant.");
            }
        }

        return CreateAndListAsync();

        async Task<CreatedKey> CreateAndListAsync()
        {
            var created = await writer.WriteAsync(projectId, scope => Task.FromResult(NewKey(scope, owner.Actor, name.Trim(), kind, resolved)), ct);
            await directory.RegisterKeysAsync(projectId, options.Value.Region, [Keys.Hash(created.Secret)], ct);
            return created;
        }
    }

    public async Task<KeyDto> RevokeKeyAsync(Principal owner, string projectId, string keyId, CancellationToken ct)
    {
        string? hash = null;
        var dto = await writer.WriteAsync(projectId, async scope =>
        {
            var key = await scope.Db.ApiKeys.SingleOrDefaultAsync(k => k.ProjectId == projectId && k.Id == keyId, ct)
                ?? throw new ApiError(404, "not_found", $"No key '{keyId}'.");
            hash = key.KeyHash;
            if (key.RevokedAt is null)
            {
                key.RevokedAt = Clock.Now();
                scope.Audit(owner.Actor, "key.revoked", detail: $"{key.Id} ({key.Name})");
            }

            return KeyDto.From(key);
        }, ct);

        // Forget the cached lookup, so the revoked key stops working on this server at once.
        if (hash is not null)
        {
            cache.Remove(KeyAuthMiddleware.CacheKey(hash));
            await directory.ForgetKeyAsync(hash, ct);
        }

        return dto;
    }

    private static CreatedKey NewKey(WriteScope scope, Actor actor, string name, string kind, IReadOnlyList<Grant> grants)
    {
        var secret = Keys.New();
        var key = new ApiKey
        {
            Id = Ids.New("key"),
            ProjectId = scope.Project.Id,
            Name = name,
            Kind = kind,
            KeyHash = Keys.Hash(secret),
            Prefix = secret[..10],
            GrantsJson = Json.Write(grants),
            CreatedAt = Clock.Now(),
        };
        scope.Db.ApiKeys.Add(key);
        scope.Audit(actor, "key.created", after: key.GrantsJson, detail: $"{key.Id} ({kind}: {name})");
        return new CreatedKey(KeyDto.From(key), secret);
    }

    public async Task<IReadOnlyList<CollectionDto>> ListCollectionsAsync(Principal principal, string projectId, CancellationToken ct) =>
        (await db.Collections.AsNoTracking().Where(c => c.ProjectId == projectId).OrderBy(c => c.Name).ToListAsync(ct))
        .Where(c => principal.CanRead(c.Name))
        .Select(CollectionDto.From).ToList();

    public Task<CollectionDto> CreateCollectionAsync(
        Principal owner, string projectId, string name, string? description, IReadOnlyList<FieldDef> fields, CancellationToken ct)
    {
        CheckDefinition(name, fields);
        return writer.WriteAsync(projectId, async scope =>
        {
            if (await RecordService.FindCollectionAsync(scope.Db, projectId, name, ct) is not null)
                throw new ApiError(409, "conflict", $"Collection '{name}' already exists.");
            foreach (var target in fields.Select(f => f.References).OfType<string>().Distinct())
            {
                if (target != name && await RecordService.FindCollectionAsync(scope.Db, projectId, target, ct) is null)
                    throw new ApiError(422, "invalid", $"There is no table '{target}' to reference. Create it first.");
            }

            return AddCollection(scope, owner.Actor, name, description, fields, pack: null);
        }, ct);
    }

    // ---------------------------------------------------------------- Field indexes

    /// <summary>
    /// Indexes one to four fields of a table, like CREATE INDEX: filters on them then stay fast at any size. On
    /// PostgreSQL this builds a partial expression index (only this table's rows) without blocking writes. Safe to
    /// repeat: asking for the same fields again returns the existing index.
    /// </summary>
    public async Task<IndexDef> CreateIndexAsync(Principal owner, string projectId, string collection, IReadOnlyList<string>? fields, CancellationToken ct)
    {
        if (!owner.IsOwner) throw new ApiError(403, "forbidden", "Only a project admin can add indexes.");
        var def = await RecordService.FindCollectionAsync(db, projectId, collection, ct)
                  ?? throw new ApiError(404, "not_found", $"No table '{collection}'.");
        var known = Json.Read<List<FieldDef>>(def.FieldsJson).Select(f => f.Name).ToHashSet();
        var wanted = (fields ?? []).Select(f => f.Trim()).Where(f => f.Length > 0).ToList();
        if (wanted.Count is 0 or > 4) throw new ApiError(422, "invalid", "Index one to four fields.");
        if (wanted.Distinct().Count() != wanted.Count) throw new ApiError(422, "invalid", "Name each field once.");
        if (wanted.FirstOrDefault(f => !known.Contains(f)) is { } unknown) throw new ApiError(422, "invalid", $"'{collection}' has no field '{unknown}'.");

        var existing = string.IsNullOrEmpty(def.IndexesJson) ? [] : Json.Read<List<IndexDef>>(def.IndexesJson);
        if (existing.FirstOrDefault(i => i.Fields.SequenceEqual(wanted)) is { } same) return same;

        var name = "ix_" + Keys.Hash($"{projectId}|{collection}|{string.Join(',', wanted)}")[..20];
        var vectorFields = Json.Read<List<FieldDef>>(def.FieldsJson).Where(f => f.Type == "vector").Select(f => f.Name).ToHashSet();
        if (wanted.Any(vectorFields.Contains))
        {
            // A vector index is an HNSW index on silver's pgvector column (cosine), for nearest-neighbour search.
            if (wanted.Count != 1) throw new ApiError(422, "invalid", "A vector index covers one vector field on its own.");
            if (db.Database.IsNpgsql())
            {
                var schema = await SilverSchemaAsync(projectId, ct);
                if (schema is null || !Vectors.VectorService.PgVectorReady)
                    throw new ApiError(409, "needs_silver", "A vector index needs silver and pgvector. Turn silver on first (and enable the vector extension).");
                await RunOutsideTransactionAsync(
                    $"CREATE INDEX CONCURRENTLY IF NOT EXISTS {Silver.SilverService.Quote(name + "_s")} ON {Silver.SilverService.Quote(schema)}.{Silver.SilverService.Quote(Silver.SilverService.TableFor(collection))} " +
                    $"USING hnsw ({Silver.SilverService.Quote(wanted[0])} vector_cosine_ops)", ct);
            }
        }
        else if (db.Database.IsNpgsql())
        {
            // On the project's own partition: building it reads only this project's rows.
            var table = await Data.Partitions.RowsTableAsync(db, projectId, ct);
            await RunOutsideTransactionAsync(FieldIndexSql(table, projectId, collection, name, wanted, concurrently: true), ct);
            // Statistics for the new expressions, so the planner knows how selective each value is.
            await RunOutsideTransactionAsync($"ANALYZE \"{table}\"", ct);
            if (await SilverSchemaAsync(projectId, ct) is { } schema)
                await RunOutsideTransactionAsync(Silver.SilverService.CreateIndexSql(schema, collection, new IndexDef(name, wanted, Clock.Now()), concurrently: true), ct);
        }

        var index = new IndexDef(name, wanted, Clock.Now());
        await writer.WriteAsync(projectId, async scope =>
        {
            var row = await scope.Db.Collections.SingleAsync(c => c.ProjectId == projectId && c.Name == collection, ct);
            var list = string.IsNullOrEmpty(row.IndexesJson) ? [] : Json.Read<List<IndexDef>>(row.IndexesJson);
            list.RemoveAll(i => i.Name == name);
            list.Add(index);
            row.IndexesJson = Json.Write(list);
            scope.Audit(owner.Actor, "index.created", collection, detail: $"{name} on {string.Join(", ", wanted)}");
            return true;
        }, ct);
        return index;
    }

    public async Task DropIndexAsync(Principal owner, string projectId, string collection, string name, CancellationToken ct)
    {
        if (!owner.IsOwner) throw new ApiError(403, "forbidden", "Only a project admin can remove indexes.");
        var def = await RecordService.FindCollectionAsync(db, projectId, collection, ct)
                  ?? throw new ApiError(404, "not_found", $"No table '{collection}'.");
        var list = string.IsNullOrEmpty(def.IndexesJson) ? [] : Json.Read<List<IndexDef>>(def.IndexesJson);
        var index = list.FirstOrDefault(i => i.Name == name) ?? throw new ApiError(404, "not_found", $"No index '{name}' on '{collection}'.");
        await DropPhysicalIndexAsync(projectId, collection, index.Name, ct);

        await writer.WriteAsync(projectId, async scope =>
        {
            var row = await scope.Db.Collections.SingleAsync(c => c.ProjectId == projectId && c.Name == collection, ct);
            var current = string.IsNullOrEmpty(row.IndexesJson) ? [] : Json.Read<List<IndexDef>>(row.IndexesJson);
            current.RemoveAll(i => i.Name == name);
            row.IndexesJson = Json.Write(current);
            scope.Audit(owner.Actor, "index.dropped", collection, detail: $"{name} on {string.Join(", ", index.Fields)}");
            return true;
        }, ct);
    }

    /// <summary>
    /// A field index: the fields' values as text (as filters compare them) then the sequence number, so lists return
    /// the newest matches straight off the index. Partial: one table's live rows.
    /// </summary>
    public static string FieldIndexSql(string table, string projectId, string collection, string name, IReadOnlyList<string> fields, bool concurrently)
    {
        static string Literal(string v) => "'" + v.Replace("'", "''") + "'";
        var columns = string.Join(", ", fields.Select(RecordService.FieldExpression)) + ", \"Seq\"";
        return $"CREATE INDEX {(concurrently ? "CONCURRENTLY " : "")}IF NOT EXISTS \"{name}\" ON \"{table}\" ({columns}) " +
               $"WHERE \"ProjectId\" = {Literal(projectId)} AND \"Collection\" = {Literal(collection)} AND NOT \"Deleted\"";
    }

    /// <summary>Drops an index's PostgreSQL indexes (on the rows, and on silver), without touching its definition.</summary>
    public async Task DropPhysicalIndexAsync(string projectId, string collection, string indexName, CancellationToken ct)
    {
        if (!db.Database.IsNpgsql()) return;
        await RunOutsideTransactionAsync($"DROP INDEX CONCURRENTLY IF EXISTS \"{indexName}\"", ct);
        if (await SilverSchemaAsync(projectId, ct) is { } schema)
            await RunOutsideTransactionAsync(Silver.SilverService.DropIndexSql(schema, indexName), ct);
    }

    private Task<string?> SilverSchemaAsync(string projectId, CancellationToken ct) =>
        db.Projects.AsNoTracking().Where(p => p.Id == projectId).Select(p => p.SilverSchema).SingleOrDefaultAsync(ct);

    /// <summary>CREATE/DROP INDEX CONCURRENTLY cannot run inside a transaction: use a connection of its own.</summary>
    private async Task RunOutsideTransactionAsync(string sql, CancellationToken ct)
    {
        await using var conn = new Npgsql.NpgsqlConnection(db.Database.GetConnectionString());
        await conn.OpenAsync(ct);
        await using var cmd = new Npgsql.NpgsqlCommand(sql, conn) { CommandTimeout = 0 };
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public sealed record InstallResult(string Pack, IReadOnlyList<string> Created, IReadOnlyList<string> AlreadyPresent, IReadOnlyList<PackRole> Roles);

    /// <summary>Creates the pack's collections. Re-installing is safe; a clashing collection stops it.</summary>
    public Task<InstallResult> InstallPackAsync(Principal owner, string projectId, string packName, CancellationToken ct)
    {
        var pack = packs.Find(packName) ?? throw new ApiError(404, "not_found", $"No pack '{packName}'.");
        return writer.WriteAsync(projectId, async scope =>
        {
            var created = new List<string>();
            var present = new List<string>();
            foreach (var c in pack.Collections)
            {
                var existing = await RecordService.FindCollectionAsync(scope.Db, projectId, c.Name, ct);
                if (existing is null)
                {
                    AddCollection(scope, owner.Actor, c.Name, c.Description, c.Fields, pack.Name);
                    created.Add(c.Name);
                }
                else if (existing.Pack == pack.Name)
                {
                    present.Add(c.Name);
                }
                else
                {
                    throw new ApiError(409, "conflict",
                        $"Collection '{c.Name}' already exists and was not made by {pack.Name}. Rename it before installing the pack.");
                }
            }

            if (created.Count > 0)
                scope.Audit(owner.Actor, "pack.installed", detail: $"{pack.Name}: {string.Join(", ", created)}");

            return new InstallResult(pack.Name, created, present, pack.Roles);
        }, ct);
    }

    private static void CheckDefinition(string name, IReadOnlyList<FieldDef> fields)
    {
        var errors = SchemaValidator.ValidateDefinition(fields);
        if (!SchemaValidator.IsCollectionName(name))
            errors.Insert(0, "Table names are lower snake_case, optionally in a schema: orders or sales.orders.");
        if (errors.Count > 0) throw new ApiError(422, "invalid", string.Join(" ", errors));
    }

    private static CollectionDto AddCollection(
        WriteScope scope, Actor actor, string name, string? description, IReadOnlyList<FieldDef> fields, string? pack)
    {
        var def = new CollectionDef
        {
            ProjectId = scope.Project.Id,
            Name = name,
            Description = description,
            FieldsJson = Json.Write(fields),
            Pack = pack,
            CreatedAt = Clock.Now(),
        };
        scope.Db.Collections.Add(def);
        Silver.SilverService.OnTableCreated(scope, def);
        scope.Audit(actor, "collection.created", name, after: def.FieldsJson, detail: pack is null ? null : $"from pack {pack}");
        return CollectionDto.From(def);
    }
}
