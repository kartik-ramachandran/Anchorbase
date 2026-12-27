using Microsoft.AspNetCore.WebUtilities;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Endpoints;
using System.Text.Json.Nodes;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Anchorbase.Api.Services;

namespace Anchorbase.Api.Auth;

/// <summary>
/// What a project's app users may do with one table, like a row-level security policy. Read: none, own (rows whose
/// owner field is the user's id) or all. Insert, update and delete apply to the user's own rows; a new row gets the
/// user's id in its owner field whatever the app sends. AnonRead: what someone not signed in (the publishable key) reads.
/// </summary>
/// <remarks>
/// Policies go further, in the REST filter syntax with the user's values filled in: <c>{user.id}</c>, <c>{user.email}</c>,
/// <c>{user.phone}</c> (E.164, once confirmed) and <c>{claims.name}</c> (claims are set by the project, never by the user). ReadWhere: which rows a signed-in user
/// sees, and so may change (like RLS USING), e.g. <c>team_id=eq.{claims.team}</c>. AnonWhere: which rows someone not
/// signed in sees, e.g. <c>published=eq.true</c>. CheckWhere: what a row must be after an insert or update (like RLS
/// WITH CHECK), e.g. <c>status=in.(draft,submitted)</c>.
/// </remarks>
public sealed record AppTableRule(
    string Table, string Read = "none", bool Insert = false, bool Update = false, bool Delete = false, string? OwnerField = null, string AnonRead = "none",
    string? ReadWhere = null, string? AnonWhere = null, string? CheckWhere = null);

/// <summary>
/// What a project's app users may do with one bucket's files. Read: none, own (files under a folder named with the
/// user's id, <c>{user.id}/…</c>) or all. Write: none or own (upload, replace and delete in their own folder). AnonRead:
/// whether someone not signed in may read its files.
/// </summary>
public sealed record AppBucketRule(string Bucket, string Read = "none", string Write = "none", bool AnonRead = false);

/// <summary>A sign-in provider: google, github, microsoft, or any OpenID Connect provider (kind oidc, with its authority).</summary>
public sealed record AppProvider(string Id, string Kind, string Name, string ClientId, string? ClientSecretProtected, string? Authority, bool Enabled = true);

/// <summary>An app user (or, with no user id, someone not signed in) and the rules they are held to.</summary>
public sealed record AppUserContext(string? UserId, string? Email, string Aal, bool MfaRequired, IReadOnlyDictionary<string, AppTableRule> Rules)
{
    /// <summary>What the project says about the user (team, plan, role…), for policies. The user cannot change it.</summary>
    public IReadOnlyDictionary<string, JsonNode?> Claims { get; init; } = new Dictionary<string, JsonNode?>();

    public IReadOnlyDictionary<string, AppBucketRule> Buckets { get; init; } = new Dictionary<string, AppBucketRule>();

    /// <summary>The user's confirmed phone number in E.164, or null.</summary>
    public string? Phone { get; init; }

    public bool SignedIn => UserId is not null;

    /// <summary>Data is held back until the user has used their second factor, where the project asks for one.</summary>
    public bool Blocked => SignedIn && MfaRequired && Aal != "aal2";

    public AppTableRule? RuleFor(string table) => Rules.GetValueOrDefault(table);

    public bool CanRead(string table) => !Blocked && RuleFor(table) is { } r && (SignedIn ? r.Read != "none" : r.AnonRead == "all");

    /// <summary>Reads limited to the user's own rows: the owner field to filter on, or null for no limit.</summary>
    public string? OwnFilter(string table) => SignedIn && RuleFor(table) is { Read: "own", OwnerField: { } field } ? field : null;
}

/// <summary>The row rules, applied where rows are read and written.</summary>
public static partial class AppRules
{
    /// <summary>The grants an app user's rules stand for, so the usual table checks apply too.</summary>
    public static IReadOnlyList<Grant> GrantsFor(AppUserContext app) =>
        app.Blocked ? [] : app.Rules.Values.Select(r => new Grant(r.Table,
            Read: app.CanRead(r.Table),
            Write: app.SignedIn && (r.Insert || r.Update),
            Delete: app.SignedIn && r.Delete,
            RequireApproval: false))
        .Concat(app.Buckets.Values.Select(b => new Grant($"bucket:{b.Bucket}",
            Read: app.SignedIn ? b.Read != "none" : b.AnonRead,
            Write: app.SignedIn && b.Write == "own",
            Delete: app.SignedIn && b.Write == "own",
            RequireApproval: false))).ToList();

    public static Principal PrincipalFor(string projectId, AppUserContext app) =>
        new(app.UserId ?? "anon", app.Email ?? "anonymous", PrincipalKind.AppUser, projectId, GrantsFor(app), app: app);

    /// <summary>A read, narrowed to the user's own rows where the rule says so.</summary>
    public static Filter? Narrow(Principal principal, string table, Filter? where)
    {
        if (principal.App is not { } app) return where;
        if (!app.CanRead(table)) throw new ApiError(403, "forbidden", $"You may not read '{table}'.");
        var parts = new List<Filter>();
        if (where is not null) parts.Add(where);
        if (app.OwnFilter(table) is { } field) parts.Add(new Filter.Compare(field, "eq", app.UserId));
        if (VisibleWhere(app, table) is { } policy) parts.Add(policy);
        return parts.Count switch { 0 => null, 1 => parts[0], _ => new Filter.And(parts) };
    }

    /// <summary>
    /// Whether this caller may see one row (by its id and data). The table's fields are needed to test a policy; without
    /// them a table with a policy shows nothing (closed, not open).
    /// </summary>
    public static bool CanSee(Principal principal, string table, JsonNode? data, string? id = null, IReadOnlyList<FieldDef>? fields = null)
    {
        if (principal.App is not { } app) return true;
        if (!app.CanRead(table)) return false;
        if (app.OwnFilter(table) is { } field && Owner(data, field) != app.UserId) return false;
        if (VisibleWhere(app, table) is not { } policy) return true;
        return fields is not null && data is JsonObject o && QueryService.Test(policy, id ?? "", o, fields);
    }

    /// <summary>
    /// The folder an app user is held to in a bucket ("{user id}/"), or null when they are not held to one. Throws when
    /// they may not do this at all.
    /// </summary>
    public static string? OwnFolder(Principal principal, string bucket, bool writing)
    {
        if (principal.App is not { } app) return null;
        var rule = app.Buckets.GetValueOrDefault(bucket) ?? throw new ApiError(403, "forbidden", $"You may not use bucket '{bucket}'.");
        if (writing)
        {
            if (!app.SignedIn || rule.Write != "own") throw new ApiError(403, "forbidden", $"You may not change files in '{bucket}'.");
            return $"{app.UserId}/";
        }

        if (!app.SignedIn) return rule.AnonRead ? null : throw new ApiError(403, "forbidden", $"You may not read '{bucket}'.");
        return rule.Read switch
        {
            "all" => null,
            "own" => $"{app.UserId}/",
            _ => throw new ApiError(403, "forbidden", $"You may not read '{bucket}'."),
        };
    }

    /// <summary>Whether rows of this table are shown to this user one by one (own rows, or a read policy), not all or none.</summary>
    public static bool HasRowRule(AppUserContext app, string table) => app.OwnFilter(table) is not null || VisibleWhere(app, table) is not null;

    // ---------------------------------------------------------------- Policies

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Filter?> Parsed = new();

    /// <summary>The rows this user sees in this table beyond own/all: the read policy, with their values filled in.</summary>
    private static Filter? VisibleWhere(AppUserContext app, string table) =>
        app.RuleFor(table) is not { } r ? null : Policy(app, app.SignedIn ? r.ReadWhere : r.AnonWhere);

    /// <summary>A policy with the user's values in it, parsed. A placeholder the user has no value for matches no row.</summary>
    public static Filter? Policy(AppUserContext app, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var missing = false;
        var filled = Placeholder().Replace(text, m =>
        {
            var value = m.Groups[1].Value switch
            {
                "user.id" => app.UserId,
                "user.email" => app.Email,
                "user.phone" => app.Phone,
                var c when c.StartsWith("claims.", StringComparison.Ordinal) => Claim(app, c[7..]),
                _ => null,
            };
            missing |= value is null;
            return Uri.EscapeDataString(value ?? "");
        });
        // A placeholder with nothing to fill it (no claim, no user) matches no row: every row has an id.
        if (missing) return new Filter.Is(QueryService.Id, IsNull: true);
        return Parsed.GetOrAdd(filled, f => RestQuery.Parse(new QueryCollection(QueryHelpers.ParseQuery(f)), 1).Where);
    }

    /// <summary>A claim as filter text: a list becomes a comma list, for in.(…).</summary>
    private static string? Claim(AppUserContext app, string name) => app.Claims.GetValueOrDefault(name) switch
    {
        null => null,
        JsonArray a => string.Join(',', a.Select(x => x is JsonValue v && v.TryGetValue(out string? s) ? s : x?.ToJsonString())),
        JsonValue v when v.TryGetValue(out string? s) => s,
        var other => other.ToJsonString(),
    };

    [System.Text.RegularExpressions.GeneratedRegex(@"\{(user\.id|user\.email|user\.phone|claims\.[a-zA-Z0-9_]+)\}")]
    private static partial System.Text.RegularExpressions.Regex Placeholder();

    /// <summary>Problems with a rule's policies, when it is saved: each must be a strict filter, placeholders aside.</summary>
    public static string? PolicyProblem(AppTableRule r)
    {
        foreach (var (name, text) in new[] { ("readWhere", r.ReadWhere), ("anonWhere", r.AnonWhere), ("checkWhere", r.CheckWhere) })
        {
            if (string.IsNullOrWhiteSpace(text)) continue;
            if (name == "anonWhere" && text.Contains("{user.", StringComparison.Ordinal)) return $"{r.Table}: anonWhere is for people not signed in, so it cannot use {{user.…}}.";
            var sample = Placeholder().Replace(text, "x");
            if (sample.Contains('{')) return $"{r.Table}: {name} uses a placeholder that is not {{user.id}}, {{user.email}}, {{user.phone}} or {{claims.name}}.";
            var query = new QueryCollection(QueryHelpers.ParseQuery(sample));
            if (RestQuery.StrictProblem(query) is { } problem) return $"{r.Table}: {name} is not valid: {problem}.";
            try { RestQuery.Parse(query, 1); }
            catch (ApiError e) { return $"{r.Table}: {name} is not valid: {e.Message}"; }
        }

        return null;
    }

    private static string? Owner(JsonNode? data, string field) =>
        data is JsonObject o && o[field] is JsonValue v ? v.ToString() : null;

    /// <summary>
    /// A change by an app user, before it is planned: a new row is stamped with the user's id, and nobody may hand a row
    /// to someone else.
    /// </summary>
    public static ChangeRequest Prepare(Principal principal, ChangeRequest req)
    {
        if (principal.App is not { } app) return req;
        if (!app.SignedIn || app.Blocked) throw new ApiError(app.Blocked ? 403 : 401, app.Blocked ? "mfa_required" : "unauthorized",
            app.Blocked ? "Verify with your second factor first." : "Sign in to change rows.");
        var rule = app.RuleFor(req.Collection) ?? throw new ApiError(403, "forbidden", $"You may not change '{req.Collection}'.");
        var allowed = req.Operation switch { "create" => rule.Insert, "update" => rule.Update, _ => rule.Delete };
        if (!allowed) throw new ApiError(403, "forbidden", $"You may not {req.Operation} rows in '{req.Collection}'.");
        if (rule.OwnerField is not { } field) return req;
        if (req.Data?[field] is JsonValue given && given.ToString() != app.UserId)
            throw new ApiError(403, "forbidden", $"'{field}' is set to your own id; it cannot name someone else.");
        if (req.Operation != "create") return req;
        var data = req.Data?.DeepClone().AsObject() ?? [];
        data[field] = app.UserId;
        return req with { Data = data };
    }

    /// <summary>An update or delete by an app user touches only rows that are theirs, and that their read policy shows them.</summary>
    public static void CheckExisting(Principal principal, ChangeRequest req, string? existingJson, IReadOnlyList<FieldDef>? fields = null)
    {
        if (principal.App is not { } app || req.Operation == "create") return;
        var data = existingJson is null ? null : JsonNode.Parse(existingJson);
        var rule = app.RuleFor(req.Collection);
        if (rule?.OwnerField is { } field && Owner(data, field) != app.UserId)
            throw new ApiError(404, "not_found", $"No record '{req.RecordId}' in '{req.Collection}'.");
        if (data is not null && VisibleWhere(app, req.Collection) is not null && !CanSee(principal, req.Collection, data, req.RecordId, fields))
            throw new ApiError(404, "not_found", $"No record '{req.RecordId}' in '{req.Collection}'.");
    }

    /// <summary>A row as an app user's insert or update leaves it must meet the table's check policy.</summary>
    public static void CheckFinal(Principal principal, ChangeRequest req, string id, JsonObject? final, IReadOnlyList<FieldDef> fields)
    {
        if (principal.App is not { } app || final is null || app.RuleFor(req.Collection) is not { CheckWhere: { } check }) return;
        if (Policy(app, check) is { } policy && !QueryService.Test(policy, id, final, fields))
            throw new ApiError(403, "policy", $"This row would not meet the table's policy ({check}).");
    }

    private static readonly string[] AppPaths = ["collections", "graphql", "realtime", "sync", "functions", "auth", "buckets", "storage"];

    /// <summary>
    /// App users reach rows, GraphQL, realtime and functions (and sign-in); the rest of the API is for keys and the studio.
    /// History and reads as of an earlier point are left out too: they would show rows as others last had them.
    /// </summary>
    public static bool PathAllowed(HttpRequest request)
    {
        var parts = request.Path.Value?.Split('/', StringSplitOptions.RemoveEmptyEntries) ?? [];
        // Downloads, transformed images and resumable uploads, which check the bucket rules themselves.
        if (parts.Length >= 3 && parts[0] == "storage" && parts[1] == "v1") return true;
        if (parts.Length < 4 || parts[0] != "v1" || parts[1] != "projects") return false;
        var area = parts[3];
        if (!AppPaths.Contains(area)) return false;
        if (area == "sync") return parts.Length == 5 && parts[4] == "pull";
        if (area == "functions") return parts.Length >= 6 && parts[5] == "invoke";
        if (area == "storage") return parts.Length >= 6 && parts[4] == "upload" && parts[5] == "resumable";
        if (area == "buckets")
        {
            // Files, as the bucket rules allow; never making or deleting buckets.
            if (parts.Length == 4) return HttpMethods.IsGet(request.Method);
            return parts.Length >= 6 && (parts[5] == "files" || (parts[5] == "sign" && HttpMethods.IsPost(request.Method)));
        }
        if (area == "collections")
        {
            if (parts.Length == 4) return HttpMethods.IsGet(request.Method);
            if (parts.Length < 6 || parts[5] != "records") return false;
            if (parts.Length > 7) return false; // …/history and anything below a row.
            return !request.Query.ContainsKey("asOf");
        }

        return true;
    }
}
