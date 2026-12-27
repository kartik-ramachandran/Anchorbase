using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Anchorbase.Api.Services;
using GraphQL;
using GraphQL.Types;
using GraphQLParser.AST;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Graph;

/// <summary>Limits on GraphQL subscriptions, per server.</summary>
public sealed class GraphQLOptions
{
    /// <summary>Subscriptions one WebSocket may hold at once.</summary>
    public int MaxSubscriptionsPerConnection { get; set; } = 25;

    /// <summary>WebSockets one key (or app user, or signed-in person) may hold open at once.</summary>
    public int MaxConnectionsPerKey { get; set; } = 10;

    /// <summary>How long a new WebSocket has to send connection_init, in seconds.</summary>
    public int InitSeconds { get; set; } = 10;

    /// <summary>How often an open WebSocket checks its key still works (not revoked, paused or expired), in seconds.</summary>
    public int RecheckSeconds { get; set; } = 60;
}

/// <summary>A row change as a subscription's root value.</summary>
public sealed record RowChange(string Table, string Operation, string Id, long Seq, RecordDto Record)
{
    public static readonly string[] Operations = ["INSERT", "UPDATE", "DELETE"];
}

/// <summary>Run as a subscription's root value once, when it starts: reads which table, filter and operations it asked for.</summary>
public sealed class SubscriptionProbe
{
    public string? Table { get; private set; }
    public Filter? Filter { get; private set; }
    public IReadOnlySet<string>? Operations { get; private set; }

    public object? Take(string table, Filter? filter, IReadOnlySet<string>? operations)
    {
        (Table, Filter, Operations) = (table, filter, operations);
        return null;
    }
}

/// <summary>
/// GraphQL subscriptions over a WebSocket, in the graphql-transport-ws protocol (the graphql-ws library's). Connect to
/// <c>/graphql/v1</c> or <c>/v1/projects/{id}/graphql</c>; send the key in the Authorization header, or (from a browser,
/// which cannot set headers on a WebSocket) in connection_init's payload as <c>{"Authorization": "Bearer …"}</c> or
/// <c>{"apikey": "…"}</c>. People signed in to the studio use their session on the project path. Each change is checked
/// as it goes out, as the caller then is: their grant, row filter, hidden and masked fields, and app-user policies. A
/// row they could not read is never sent. Agents' subscriptions show in the access log like their other reads. Queries
/// and mutations work over the socket too, and go through the same approvals as anywhere else.
/// </summary>
public static class GraphSockets
{
    public const string Protocol = "graphql-transport-ws";
    private const int MaxMessageBytes = 256 * 1024;

    public static async Task RunAsync(HttpContext http, string? routeProject)
    {
        if (!http.WebSockets.IsWebSocketRequest)
            throw new ApiError(400, "bad_request", "GET is for subscriptions over a WebSocket (the graphql-transport-ws protocol). Send queries and mutations with POST.");

        // A key in the header, or a signed-in session, is checked before the socket opens: a bad one is refused outright.
        var token = KeyAuthMiddleware.ReadToken(http.Request);
        var session = token is null && routeProject is not null && http.Items[Accounts.AccountApi.UserItem] is not null;
        if (session && !SameOrigin(http))
            throw new ApiError(403, "forbidden", "A signed-in session may only open this socket from the studio's own site. Send a key instead.");
        Auth? auth = null;
        if (token is not null || session) auth = await Auth.CheckAsync(http, routeProject, token, http.RequestAborted);

        using var socket = await http.WebSockets.AcceptWebSocketAsync(http.WebSockets.WebSocketRequestedProtocols.Contains(Protocol) ? Protocol : null);
        if (socket.SubProtocol != Protocol)
        {
            await CloseAsync(socket, 4406, "Subprotocol not acceptable: use graphql-transport-ws.");
            return;
        }

        var connection = new Connection(http, socket, routeProject, auth);
        await connection.RunAsync();
    }

    private static bool SameOrigin(HttpContext http)
    {
        var origin = http.Request.Headers.Origin.ToString();
        return origin.Length == 0 || (Uri.TryCreate(origin, UriKind.Absolute, out var u) && string.Equals(u.Authority, http.Request.Host.Value, StringComparison.OrdinalIgnoreCase));
    }

    internal static async Task CloseAsync(WebSocket socket, int code, string reason)
    {
        if (socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived)) return;
        // A close reason is at most 123 bytes.
        while (Encoding.UTF8.GetByteCount(reason) > 123) reason = reason[..^2] + "…";
        try { await socket.CloseOutputAsync((WebSocketCloseStatus)code, reason, CancellationToken.None); }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    /// <summary>Who the socket acts for, found the way an HTTP request's caller is, and checked again every so often.</summary>
    private sealed record Auth(ProjectAccess Access, string? Token)
    {
        public static async Task<Auth> CheckAsync(HttpContext http, string? routeProject, string? token, CancellationToken ct)
        {
            var services = http.RequestServices;
            var options = services.GetRequiredService<IOptions<AnchorOptions>>().Value;
            if (token is not null)
            {
                var principal = await ResolveAsync(services, options, token, ct)
                                ?? throw new ApiError(401, "unauthorized", "That key is not known here, or no longer works.");
                if (principal.Kind == PrincipalKind.AppUser && routeProject is null)
                    throw new ApiError(403, "forbidden", "App users subscribe at /v1/projects/{id}/graphql.");
                http.Items[KeyAuthMiddleware.ItemKey] = principal;
            }
            else if (http.Request.Cookies[Accounts.AccountService.CookieName] is { Length: > 0 } cookie)
            {
                // Signed out or expired since the socket opened: the session no longer counts.
                http.Items.Remove(KeyAuthMiddleware.ItemKey);
                http.Items[Accounts.AccountApi.UserItem] = await services.GetRequiredService<Accounts.AccountService>().ResolveSessionAsync(cookie, ct)
                                                          ?? throw new ApiError(401, "unauthorized", "The session has ended. Sign in again.");
            }

            var projectId = routeProject ?? http.GetPrincipal()?.ProjectId ?? throw new ApiError(401, "unauthorized", "Send a project key.");
            using var scope = services.GetRequiredService<IServiceScopeFactory>().CreateProjectScope(projectId);
            var access = await Security.Access.ForProjectAsync(http, scope.ServiceProvider.GetRequiredService<AnchorDb>(), options, projectId);
            if (access.Principal.Kind is PrincipalKind.Owner or PrincipalKind.Agent) services.GetRequiredService<ReadLog>().Touch(projectId, access.Principal.KeyId);
            return new Auth(access, token);
        }

        /// <summary>The caller behind a key or app token, as the HTTP middleware finds it, in the project's own database.</summary>
        private static async Task<Principal?> ResolveAsync(IServiceProvider services, AnchorOptions options, string token, CancellationToken ct)
        {
            var scopes = services.GetRequiredService<IServiceScopeFactory>();
            string? projectId;
            if (token.StartsWith("eyJ", StringComparison.Ordinal)) projectId = Anchorbase.Api.Auth.AppAuthService.ProjectOfToken(token);
            else
            {
                using var control = scopes.CreateScope();
                var hash = Keys.Hash(token);
                projectId = await control.ServiceProvider.GetRequiredService<ControlDb>().KeyDirectory.AsNoTracking()
                    .Where(k => k.KeyHash == hash).Select(k => k.ProjectId).FirstOrDefaultAsync(ct);
            }

            if (projectId is null) return null;
            using var scope = scopes.CreateProjectScope(projectId);
            var sp = scope.ServiceProvider;
            return await sp.GetRequiredService<Anchorbase.Api.Auth.AppAuthService>().ResolveAsync(token, ct)
                   ?? await KeyAuthMiddleware.ResolveAsync(token, sp.GetRequiredService<AnchorDb>(), options, sp.GetRequiredService<IMemoryCache>(), ct);
        }
    }

    /// <summary>A subscription: what it asked for, parsed once, run again for each change it should hear about.</summary>
    private sealed record Subscription(string Id, ISchema Schema, GraphQLDocument Document, string? OperationName, Inputs? Variables,
        string Table, Filter? Filter, IReadOnlySet<string>? Operations, long Since, long Order);

    private sealed class Connection(HttpContext http, WebSocket socket, string? routeProject, Auth? auth)
    {
        private readonly SemaphoreSlim _send = new(1, 1);
        private readonly ConcurrentDictionary<string, Subscription> _subscriptions = new(StringComparer.Ordinal);
        private readonly HashSet<string> _running = [];
        private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        private readonly GraphQLOptions _limits = http.RequestServices.GetRequiredService<IOptions<AnchorOptions>>().Value.GraphQL;
        private readonly GraphChangeFeed _feed = http.RequestServices.GetRequiredService<GraphChangeFeed>();
        private volatile Auth? _auth = auth;
        private bool _acknowledged;
        private long _made;
        private string? _slot;
        private GraphChangeFeed.Listener? _listener;
        private Task? _delivering;

        private ProjectAccess Access => _auth!.Access;
        private string ProjectId => Access.Project.Id;

        public async Task RunAsync()
        {
            var ct = _stop.Token;
            _ = CloseIfNotInitialisedAsync(ct);
            try
            {
                while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
                {
                    var text = await ReceiveAsync(ct);
                    if (text is null) break;
                    await HandleAsync(text, ct);
                }
            }
            catch (Exception e) when (e is OperationCanceledException or WebSocketException)
            {
                // The client went away, or the server is stopping.
            }
            finally
            {
                await _stop.CancelAsync();
                _listener?.Dispose();
                if (_slot is not null) _feed.Close(_slot);
                if (_delivering is not null) await _delivering.ContinueWith(_ => { }, TaskScheduler.Default);
                await CloseAsync(socket, 1000, "Bye.");
            }
        }

        private async Task CloseIfNotInitialisedAsync(CancellationToken ct)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, _limits.InitSeconds)), ct); }
            catch (OperationCanceledException) { return; }
            if (!_acknowledged) await FailAsync(4408, "Connection initialisation timeout");
        }

        private async Task<string?> ReceiveAsync(CancellationToken ct)
        {
            var buffer = new byte[16 * 1024];
            using var message = new MemoryStream();
            while (true)
            {
                var part = await socket.ReceiveAsync(buffer, ct);
                if (part.MessageType == WebSocketMessageType.Close) return null;
                message.Write(buffer, 0, part.Count);
                if (message.Length > MaxMessageBytes)
                {
                    await FailAsync(4400, "Message too large");
                    return null;
                }

                if (part.EndOfMessage) return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            }
        }

        private async Task HandleAsync(string text, CancellationToken ct)
        {
            JsonObject? message;
            try { message = JsonNode.Parse(text) as JsonObject; }
            catch (JsonException) { message = null; }
            var type = message?["type"] is JsonValue t && t.TryGetValue(out string? s) ? s : null;
            if (message is null || type is null)
            {
                await FailAsync(4400, "Invalid message received");
                return;
            }

            switch (type)
            {
                case "connection_init":
                    await InitAsync(message["payload"] as JsonObject, ct);
                    break;
                case "ping":
                    await SendAsync(new JsonObject { ["type"] = "pong" }.ToJsonString(), ct);
                    break;
                case "pong":
                    break;
                case "subscribe" when !_acknowledged:
                    await FailAsync(4401, "Unauthorized");
                    break;
                case "subscribe":
                    await SubscribeAsync(message, ct);
                    break;
                case "complete":
                    if (message["id"] is JsonValue id && id.TryGetValue(out string? done)) _subscriptions.TryRemove(done, out _);
                    break;
                default:
                    await FailAsync(4400, $"Invalid message type '{type}'");
                    break;
            }
        }

        private async Task InitAsync(JsonObject? payload, CancellationToken ct)
        {
            if (_acknowledged || _slot is not null)
            {
                await FailAsync(4429, "Too many initialisation requests");
                return;
            }

            try
            {
                if (_auth is null)
                {
                    var token = TokenIn(payload);
                    if (token is null)
                    {
                        await FailAsync(4403, "Forbidden: send a key, as {\"Authorization\": \"Bearer <key>\"} in the payload.");
                        return;
                    }

                    _auth = await Auth.CheckAsync(http, routeProject, token, ct);
                }
            }
            catch (ApiError e)
            {
                await FailAsync(4403, $"Forbidden: {e.Message}");
                return;
            }

            var slot = SlotFor(Access.Principal);
            if (!_feed.TryOpen(slot, Math.Max(1, _limits.MaxConnectionsPerKey)))
            {
                await FailAsync(4403, $"Forbidden: this key already has {_limits.MaxConnectionsPerKey} connections open.");
                return;
            }

            _slot = slot;
            _acknowledged = true;
            await SendAsync(new JsonObject { ["type"] = "connection_ack" }.ToJsonString(), ct);
        }

        /// <summary>Whose connection this counts as: the key, the app user, or (for someone not signed in) their address.</summary>
        private string SlotFor(Principal p) =>
            p.Kind == PrincipalKind.AppUser && p.App is { SignedIn: false }
                ? $"{ProjectId}|anon|{http.Connection.RemoteIpAddress}"
                : $"{ProjectId}|{p.Kind}|{p.KeyId}";

        private static string? TokenIn(JsonObject? payload)
        {
            if (payload is null) return null;
            var headers = payload["headers"] as JsonObject;
            foreach (var source in new[] { payload, headers })
            {
                if (source is null) continue;
                foreach (var (key, value) in source)
                {
                    if (value is not JsonValue v || !v.TryGetValue(out string? text) || string.IsNullOrWhiteSpace(text)) continue;
                    if (key.Equals("authorization", StringComparison.OrdinalIgnoreCase))
                        return text.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? text[7..].Trim() : text.Trim();
                    if (key.Equals("apikey", StringComparison.OrdinalIgnoreCase) || key.Equals("x-api-key", StringComparison.OrdinalIgnoreCase))
                        return text.Trim();
                }
            }

            return null;
        }

        private async Task SubscribeAsync(JsonObject message, CancellationToken ct)
        {
            var id = message["id"] is JsonValue v && v.TryGetValue(out string? s) && s.Length > 0 ? s : null;
            var payload = message["payload"] as JsonObject;
            var query = payload?["query"] is JsonValue q && q.TryGetValue(out string? qs) ? qs : null;
            if (id is null || query is null)
            {
                await FailAsync(4400, "Invalid message received: subscribe needs an id and a query.");
                return;
            }

            lock (_running)
            {
                if (_subscriptions.ContainsKey(id) || !_running.Add(id)) id = null;
            }

            if (id is null)
            {
                await FailAsync(4409, $"Subscriber for {message["id"]} already exists");
                return;
            }

            try
            {
                await StartAsync(id, query, payload!, ct);
            }
            finally
            {
                lock (_running) _running.Remove(id);
            }
        }

        private async Task StartAsync(string id, string query, JsonObject payload, CancellationToken ct)
        {
            GraphQLDocument document;
            try { document = GraphQLParser.Parser.Parse(query); }
            catch (GraphQLParser.Exceptions.GraphQLSyntaxErrorException e)
            {
                await ErrorAsync(id, e.Message, ct);
                return;
            }

            var operationName = payload["operationName"] is JsonValue on && on.TryGetValue(out string? n) ? n : null;
            Inputs? variables;
            try { variables = payload["variables"] is JsonObject vars ? GraphApi.Serializer.Deserialize<Inputs>(vars.ToJsonString()) : null; }
            catch (Exception e) when (e is JsonException or InvalidOperationException)
            {
                await ErrorAsync(id, "The variables are not valid.", ct);
                return;
            }

            var operations = document.Definitions.OfType<GraphQLOperationDefinition>().ToList();
            var operation = operationName is null ? operations.Count == 1 ? operations[0] : null : operations.FirstOrDefault(o => o.Name?.StringValue == operationName);
            if (operation is null)
            {
                await ErrorAsync(id, operationName is null ? "Send one operation, or name the one to run." : $"No operation named '{operationName}'.", ct);
                return;
            }

            using var scope = http.RequestServices.GetRequiredService<IServiceScopeFactory>().CreateProjectScope(ProjectId);
            var services = scope.ServiceProvider;
            var schema = await GraphApi.SchemaAsync(Access, services.GetRequiredService<AnchorDb>(), services.GetRequiredService<IMemoryCache>(), ct);

            if (operation.Operation != OperationType.Subscription)
            {
                // A query or mutation: one answer, then done.
                var once = await GraphApi.ExecuteDocumentAsync(schema, null, document, operationName, variables, null, Access.Principal, ProjectId, services, ct);
                await SendAsync(Next(id, once), ct);
                await SendAsync(new JsonObject { ["type"] = "complete", ["id"] = id }.ToJsonString(), ct);
                return;
            }

            if (_subscriptions.Count >= _limits.MaxSubscriptionsPerConnection)
            {
                await ErrorAsync(id, $"A connection holds at most {_limits.MaxSubscriptionsPerConnection} subscriptions. Close one first, or open another connection.", ct);
                return;
            }

            // Run once with a probe as the root value: it checks the document and reads what was asked for.
            var probe = new SubscriptionProbe();
            var probed = await GraphApi.ExecuteDocumentAsync(schema, null, document, operationName, variables, probe, Access.Principal, ProjectId, services, ct);
            if (probed.Errors is { Count: > 0 } errors)
            {
                await SendAsync(new JsonObject { ["type"] = "error", ["id"] = id, ["payload"] = new JsonArray(errors.Select(e => (JsonNode)new JsonObject { ["message"] = e.Message }).ToArray()) }.ToJsonString(), ct);
                return;
            }

            if (probe.Table is not { } table) return;
            if (FilterProblem(Access.Principal, table, probe.Filter, await FieldsAsync(services.GetRequiredService<AnchorDb>(), table, ct)) is { } problem)
            {
                await ErrorAsync(id, problem, ct);
                return;
            }

            var since = await services.GetRequiredService<AnchorDb>().Projects.AsNoTracking().Where(p => p.Id == ProjectId).Select(p => p.LastSeq).SingleAsync(ct);
            _listener ??= await _feed.ListenAsync(ProjectId, since, ct);
            _delivering ??= Task.Run(() => DeliverAsync(_stop.Token), CancellationToken.None);
            _subscriptions[id] = new Subscription(id, schema, document, operationName, variables, table, probe.Filter, probe.Operations, since, ++_made);
        }

        /// <summary>Why a subscription's filter cannot be used, or null: unknown fields, bad values, or fields the key may not see.</summary>
        private static string? FilterProblem(Principal p, string table, Filter? filter, IReadOnlyList<FieldDef> fields)
        {
            if (filter is null) return null;
            if (FieldAccess.HiddenFieldUsed(p, table, filter, null) is { } hidden) return $"This key may not filter on '{hidden}' in '{table}'.";
            try
            {
                QueryService.Test(filter, "", [], fields);
                return null;
            }
            catch (ApiError e)
            {
                return e.Message;
            }
        }

        private async Task<IReadOnlyList<FieldDef>> FieldsAsync(AnchorDb db, string table, CancellationToken ct) =>
            await RecordService.FindCollectionAsync(db, ProjectId, table, ct) is { } def ? Json.Read<List<FieldDef>>(def.FieldsJson) : [];

        // ---------------------------------------------------------------- Delivering changes

        private async Task DeliverAsync(CancellationToken ct)
        {
            var reader = _listener!.Reader;
            var checkedAt = DateTime.UtcNow;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var recheck = TimeSpan.FromSeconds(Math.Max(1, _limits.RecheckSeconds)) - (DateTime.UtcNow - checkedAt);
                    using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    wait.CancelAfter(recheck > TimeSpan.Zero ? recheck : TimeSpan.Zero);
                    bool ready;
                    try { ready = await reader.WaitToReadAsync(wait.Token); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { ready = true; }

                    if (DateTime.UtcNow - checkedAt >= TimeSpan.FromSeconds(Math.Max(1, _limits.RecheckSeconds)))
                    {
                        checkedAt = DateTime.UtcNow;
                        if (!await RecheckAsync(ct)) return;
                    }

                    if (!ready)
                    {
                        // The feed stopped taking changes for this connection: it fell behind.
                        foreach (var id in _subscriptions.Keys.ToList())
                            if (_subscriptions.TryRemove(id, out _))
                                await ErrorAsync(id, "Changes came faster than this connection read them, so some were dropped. Subscribe again.", ct);
                        await FailAsync(4500, "Fell behind");
                        return;
                    }

                    while (reader.TryRead(out var batch)) await DeliverBatchAsync(batch, ct);
                }
            }
            catch (Exception e) when (e is OperationCanceledException or WebSocketException) { }
            catch (Exception e)
            {
                http.RequestServices.GetRequiredService<ILogger<GraphChangeFeed>>().LogWarning(e, "A GraphQL subscription stopped delivering");
                await FailAsync(4500, "Internal error");
            }
        }

        /// <summary>Checks the key still works. When its grants changed, subscriptions made under the old ones end.</summary>
        private async Task<bool> RecheckAsync(CancellationToken ct)
        {
            Auth fresh;
            try { fresh = await Auth.CheckAsync(http, routeProject, _auth!.Token, ct); }
            catch (ApiError e)
            {
                await FailAsync(4403, $"Forbidden: {e.Message}");
                return false;
            }

            if (GraphApi.AccessPrint(fresh.Access.Principal) != GraphApi.AccessPrint(Access.Principal))
            {
                foreach (var id in _subscriptions.Keys.ToList())
                    if (_subscriptions.TryRemove(id, out _))
                        await ErrorAsync(id, "This key's access changed. Subscribe again.", ct);
            }

            _auth = fresh;
            return true;
        }

        private async Task DeliverBatchAsync(IReadOnlyList<FeedChange> batch, CancellationToken ct)
        {
            var wanted = batch.Where(c => _subscriptions.Values.Any(s => s.Table == c.Table && c.Seq > s.Since)).ToList();
            if (wanted.Count == 0) return;
            var principal = Access.Principal;
            using var scope = http.RequestServices.GetRequiredService<IServiceScopeFactory>().CreateProjectScope(ProjectId);
            var services = scope.ServiceProvider;
            var db = services.GetRequiredService<AnchorDb>();
            var reads = services.GetRequiredService<ReadLog>();
            var fieldsOf = new Dictionary<string, IReadOnlyList<FieldDef>>(StringComparer.Ordinal);

            foreach (var change in wanted)
            {
                // The same checks as a read, made now, as the caller now is.
                if (!principal.CanRead(change.Table)) continue;
                if (!fieldsOf.TryGetValue(change.Table, out var fields)) fieldsOf[change.Table] = fields = await FieldsAsync(db, change.Table, ct);
                if (change.Record.Data is not JsonObject data) continue;
                if (!Anchorbase.Api.Auth.AppRules.CanSee(principal, change.Table, data, change.Id, fields)) continue;
                if (!Allowed(() => FieldAccess.RowAllowed(principal, change.Table, change.Id, data, fields))) continue;
                var record = FieldAccess.Shape(principal, change.Record);
                var root = new RowChange(change.Table, change.Operation, change.Id, change.Seq, record);

                // In the order they were made, so a client hears about one change the same way every time.
                foreach (var sub in _subscriptions.Values.Where(s => s.Table == change.Table && change.Seq > s.Since).OrderBy(s => s.Order).ToList())
                {
                    if (sub.Operations is { } ops && !ops.Contains(change.Operation)) continue;
                    if (sub.Filter is { } filter && !Allowed(() => QueryService.Test(filter, change.Id, data, fields))) continue;
                    var result = await GraphApi.ExecuteDocumentAsync(sub.Schema, null, sub.Document, sub.OperationName, sub.Variables, root, principal, ProjectId, services, ct);
                    if (!_subscriptions.ContainsKey(sub.Id)) continue; // Completed meanwhile.
                    reads.Record(principal, ProjectId, change.Table, "subscription", [change.Id]);
                    await SendAsync(Next(sub.Id, result), ct);
                }
            }
        }

        /// <summary>A test that cannot be made (a field since removed, say) does not let the row through.</summary>
        private static bool Allowed(Func<bool> test)
        {
            try { return test(); }
            catch (ApiError) { return false; }
        }

        // ---------------------------------------------------------------- Sending

        private static string Next(string id, ExecutionResult result) =>
            $"{{\"id\":{JsonSerializer.Serialize(id)},\"type\":\"next\",\"payload\":{GraphApi.Serializer.Serialize(result)}}}";

        private Task ErrorAsync(string id, string message, CancellationToken ct) =>
            SendAsync(new JsonObject { ["type"] = "error", ["id"] = id, ["payload"] = new JsonArray(new JsonObject { ["message"] = message }) }.ToJsonString(), ct);

        private async Task SendAsync(string text, CancellationToken ct)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            await _send.WaitAsync(ct);
            try
            {
                if (socket.State == WebSocketState.Open) await socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
            }
            finally
            {
                _send.Release();
            }
        }

        private async Task FailAsync(int code, string reason)
        {
            await _send.WaitAsync();
            try { await CloseAsync(socket, code, reason); }
            finally { _send.Release(); }
            await _stop.CancelAsync();
        }
    }
}
