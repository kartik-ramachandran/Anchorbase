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
public sealed record AppTableRule(
    string Table, string Read = "none", bool Insert = false, bool Update = false, bool Delete = false, string? OwnerField = null, string AnonRead = "none");

/// <summary>A sign-in provider: google, github, microsoft, or any OpenID Connect provider (kind oidc, with its authority).</summary>
public sealed record AppProvider(string Id, string Kind, string Name, string ClientId, string? ClientSecretProtected, string? Authority, bool Enabled = true);

/// <summary>An app user (or, with no user id, someone not signed in) and the rules they are held to.</summary>
public sealed record AppUserContext(string? UserId, string? Email, string Aal, bool MfaRequired, IReadOnlyDictionary<string, AppTableRule> Rules)
{
    public bool SignedIn => UserId is not null;

    /// <summary>Data is held back until the user has used their second factor, where the project asks for one.</summary>
    public bool Blocked => SignedIn && MfaRequired && Aal != "aal2";

    public AppTableRule? RuleFor(string table) => Rules.GetValueOrDefault(table);

    public bool CanRead(string table) => !Blocked && RuleFor(table) is { } r && (SignedIn ? r.Read != "none" : r.AnonRead == "all");

    /// <summary>Reads limited to the user's own rows: the owner field to filter on, or null for no limit.</summary>
    public string? OwnFilter(string table) => SignedIn && RuleFor(table) is { Read: "own", OwnerField: { } field } ? field : null;
}

/// <summary>The row rules, applied where rows are read and written.</summary>
public static class AppRules
{
    /// <summary>The grants an app user's rules stand for, so the usual table checks apply too.</summary>
    public static IReadOnlyList<Grant> GrantsFor(AppUserContext app) =>
        app.Blocked ? [] : app.Rules.Values.Select(r => new Grant(r.Table,
            Read: app.CanRead(r.Table),
            Write: app.SignedIn && (r.Insert || r.Update),
            Delete: app.SignedIn && r.Delete,
            RequireApproval: false)).ToList();

    public static Principal PrincipalFor(string projectId, AppUserContext app) =>
        new(app.UserId ?? "anon", app.Email ?? "anonymous", PrincipalKind.AppUser, projectId, GrantsFor(app), app: app);

    /// <summary>A read, narrowed to the user's own rows where the rule says so.</summary>
    public static Filter? Narrow(Principal principal, string table, Filter? where)
    {
        if (principal.App is not { } app) return where;
        if (!app.CanRead(table)) throw new ApiError(403, "forbidden", $"You may not read '{table}'.");
        if (app.OwnFilter(table) is not { } field) return where;
        var mine = new Filter.Compare(field, "eq", app.UserId);
        return where is null ? mine : new Filter.And([where, mine]);
    }

    /// <summary>Whether this caller may see one row (by its data).</summary>
    public static bool CanSee(Principal principal, string table, JsonNode? data)
    {
        if (principal.App is not { } app) return true;
        if (!app.CanRead(table)) return false;
        return app.OwnFilter(table) is not { } field || Owner(data, field) == app.UserId;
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

    /// <summary>An update or delete by an app user touches only rows that are theirs.</summary>
    public static void CheckExisting(Principal principal, ChangeRequest req, string? existingJson)
    {
        if (principal.App is not { } app || req.Operation == "create") return;
        if (app.RuleFor(req.Collection)?.OwnerField is not { } field) return;
        var data = existingJson is null ? null : JsonNode.Parse(existingJson);
        if (Owner(data, field) != app.UserId) throw new ApiError(404, "not_found", $"No record '{req.RecordId}' in '{req.Collection}'.");
    }

    private static readonly string[] AppPaths = ["collections", "graphql", "realtime", "sync", "functions", "auth"];

    /// <summary>
    /// App users reach rows, GraphQL, realtime and functions (and sign-in); the rest of the API is for keys and the studio.
    /// History and reads as of an earlier point are left out too: they would show rows as others last had them.
    /// </summary>
    public static bool PathAllowed(HttpRequest request)
    {
        var parts = request.Path.Value?.Split('/', StringSplitOptions.RemoveEmptyEntries) ?? [];
        if (parts.Length < 4 || parts[0] != "v1" || parts[1] != "projects") return false;
        var area = parts[3];
        if (!AppPaths.Contains(area)) return false;
        if (area == "sync") return parts.Length == 5 && parts[4] == "pull";
        if (area == "functions") return parts.Length >= 6 && parts[5] == "invoke";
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
