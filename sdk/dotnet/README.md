# Anchorbase.Client

The .NET client for [Anchorbase](https://github.com/kartik-ramachandran/Anchorbase). It reads and writes rows, handles changes that wait for approval, signs your app's users in, and reaches storage, functions, jobs, streams, realtime and GraphQL.

It targets .NET 8 and works on .NET 8 and later. It uses only `HttpClient` and `System.Text.Json`.

```
dotnet add package Anchorbase.Client
```

## Connect

```csharp
using Anchorbase.Client;

// A project key (owner or agent). The project is found from the key.
using var client = new AnchorbaseClient("http://localhost:5310", "ab_…");

// In an app: the project's address and its publishable key.
using var app = new AnchorbaseClient("https://api.example.com/v1/projects/prj_123", "pk_…");

// With IHttpClientFactory:
var shared = new AnchorbaseClient(url, key, new() { HttpClient = factory.CreateClient("anchorbase") });
```

Every call returns a `Result<T>` with `Data`, `Error` and `Status`. It does not throw for HTTP errors: check `Error`, or call `EnsureSuccess()`, which throws an `AnchorbaseException` and otherwise returns `Data`. `Error.Code` is the server's code (`conflict`, `invalid`, `forbidden`, `not_found`, …). A status of 0 means the request never reached the server.

## Rows

Each row is a `Row<T>`: `Id`, `Version`, `Seq`, `Data` (your fields, read as `T`), `UpdatedAt`, `UpdatedBy`. Use `JsonElement` for `T` to keep the fields as JSON. Field names are matched in camelCase; use `[JsonPropertyName("credit_limit")]` for other names.

```csharp
public sealed record Customer(string Name, decimal? Credit, string? Status);

var result = await client.From("customers")
    .Select("name,credit", count: true)
    .Eq("status", "active")
    .Gte("credit", 1000)
    .Order("credit", ascending: false)
    .Range(0, 9)
    .GetAsync<Customer>();

foreach (var row in result.EnsureSuccess()!) Console.WriteLine($"{row.Id} v{row.Version}: {row.Data!.Name}");
Console.WriteLine(result.Count);
```

Filters: `Eq`, `Neq`, `Gt`, `Gte`, `Lt`, `Lte`, `Like`, `ILike` (`*` or `%` match anything), `In`, `Is` (`null`, `"not_null"`, `true`, `false`), `Not`, `Or("credit.gt.5,status.eq.active")`, `And` and `Filter(column, op, value)`. Then `Order`, `Limit`, `Offset`, `Range`, and `GetAsync<T>()`, `SingleAsync<T>()` or `MaybeSingleAsync<T>()`.

```csharp
var row = await client.From("customers").FindAsync<Customer>("CUS-118");
var then = await client.From("customers").FindAsync<Customer>("CUS-118", asOf: 1042);
var changes = await client.From("customers").HistoryAsync("CUS-118");
```

### Writing, safely

Pass the version you read as `baseVersion`. If someone changed the row since, the result is a 409 and `Error.Current` (or `Error.CurrentAs<T>()`) holds the row as it is now. Pass a `reason`: the approver sees it, and the audit log keeps it.

```csharp
var row = (await client.From("customers").FindAsync<Customer>("CUS-118")).EnsureSuccess()!;
var r = await client.From("customers").UpdateAsync<Customer>("CUS-118", new { credit_limit = 50000 },
    baseVersion: row.Version, reason: "Asked for a higher limit before a large order");

if (r.IsPendingApproval) Console.WriteLine($"Waiting for approval: {r.Proposal!.Id}");
else if (r.Error?.Code == "conflict") Console.WriteLine($"Changed meanwhile: {r.Error.Current}");
```

- `InsertAsync(data, id?, reason?)` and `InsertManyAsync(rows, reason?)` add rows.
- `UpdateAsync<T>(id, changes, baseVersion?, reason?)` changes a row. A null value removes the field: use a `Dictionary<string, object?>` to send one.
- `UpsertAsync(id, data, baseVersion?, reason?)` changes the row, or adds it if there is none.
- `DeleteAsync(id, baseVersion?, reason?)` deletes a row.
- `UpdateWhereAsync<T>(changes, reason?)` and `DeleteWhereAsync(reason?)` change the rows the filters pick, each at the version it was read. They need a filter.

A change that waits for a person comes back with status 202, no row, and the proposal in `Proposal`.

## Approvals

```csharp
var pending = (await owner.Proposals.ListAsync("pending")).EnsureSuccess()!;
await owner.Proposals.ApproveAsync(pending[0].Id, "Checked with finance");
await owner.Proposals.RejectAsync(pending[1].Id, "Too high");
```

### Dry runs, change sets

```csharp
var preview = await agent.From("customers").DryRun().UpdateAsync<Customer>("CUS-118", new { credit = 0 });
Console.WriteLine(preview.Previews[0].GetProperty("wouldBe"));   // nothing was saved

var set = (await agent.ChangeSets.SubmitAsync(
[
    new Change("customers", "create", "CUS-200", new { name = "New Ltd" }),
    new Change("customers", "update", "CUS-118", new { credit = 0 }, BaseVersion: 3),
], "Move the credit")).EnsureSuccess()!;
await owner.ChangeSets.ApproveAsync(set.ChangeSet!, "Checked");   // a part alone answers 409 part_of_change_set
```

## Oversight

```csharp
await owner.Proposals.CommentAsync(id, "Is this the right account?");
await owner.Proposals.ApproveManyAsync([a, b], "Month-end batch");
await owner.Proposals.RejectManyAsync([c]);

await owner.Keys.UpdateAsync(keyId, new KeyChanges { WritesPerDay = 100 });
await owner.Keys.PauseAsync(keyId, "Looking into it");   // its requests answer 403 key_paused
await owner.Keys.ResumeAsync(keyId);
var rotated = (await owner.Keys.RotateAsync(keyId, graceMinutes: 60)).EnsureSuccess()!;

await owner.Audit.UndoAsync(seq, "Typed the wrong number");
await owner.Audit.UndoSinceAsync(keyId, DateTimeOffset.UtcNow.AddHours(-1));
await owner.Audit.AccessLogAsync(actor: keyId);
await owner.Audit.AgentActivityAsync(7);
```

## Your app's users

```csharp
await app.Auth.SignUpAsync(email, password, new { plan = "free" });
var signIn = await app.Auth.SignInWithPasswordAsync(email, password);
if (signIn.Data?.MfaToken is { } mfa) await app.Auth.VerifyMfaAsync(mfa, code);

await app.Auth.SignInWithOtpAsync(email, redirectTo: "https://app.example.com/welcome");
await app.Auth.VerifyOtpAsync("magiclink", token);

var user = (await app.Auth.GetUserAsync()).Data;
await app.Auth.UpdateUserAsync(data: new { plan = "pro" });
app.Auth.StateChanged += (e, session) => Console.WriteLine(e);
await app.Auth.SignOutAsync();
```

Once signed in, requests carry the user's access token, and the project's row rules apply. The client refreshes the token shortly before it ends. Each refresh gives a new refresh token; using an old one again ends the session. `Auth.Session` holds the session, and `Auth.SetSession(...)` puts a kept one back.

Also: `ResetPasswordForEmailAsync`, `GetOAuthUrlAsync`, `RefreshSessionAsync`, and `Auth.Mfa.EnrollAsync()`, `ConfirmAsync(code)`, `UnenrollAsync()`.

## Storage

```csharp
await client.Storage.CreateBucketAsync("invoices", maxBytes: 10_000_000);
var invoices = client.Storage.From("invoices");
await invoices.UploadAsync("2026/march.pdf", File.OpenRead("march.pdf"), "application/pdf");
byte[] content = (await invoices.DownloadAsync("2026/march.pdf")).EnsureSuccess()!;
var link = (await invoices.CreateSignedUrlAsync("2026/march.pdf", 600)).EnsureSuccess()!.Url;
await invoices.RemoveAsync("2026/march.pdf");
```

## Functions and jobs

```csharp
var answer = await client.Functions.InvokeAsync<MyAnswer>("close-order", new { id = "o1" });
var queued = (await client.Jobs.EnqueueAsync("send-reminder", new { user = "u_42" }, delaySeconds: 3600, key: "reminder-u_42")).EnsureSuccess()!;
var job = await client.Jobs.WaitAsync(queued.Job!.Id);
```

## Streams

```csharp
await client.Streams.PublishAsync("orders.events", new { status = "paid" }, key: "order-42");
var page = (await client.Streams.ReadAsync("orders.events", from: "earliest", limit: 100)).EnsureSuccess()!;
var more = await client.Streams.ReadAsync("orders.events", offsets: page.Next, waitMs: 20000);

var worker = client.Streams.Group("billing");
while (true)
{
    var batch = (await worker.PollAsync(["orders.events"], waitMs: 20000)).EnsureSuccess()!;
    foreach (var m in batch.Messages) Handle(m.Value); // the next poll commits these
}
```

## Realtime

```csharp
await foreach (var e in client.Realtime.ListenAsync(["customers"], ["room-1"], new { name = "Ada" }, ct: token))
{
    if (e.Event == "change") Console.WriteLine(e.Data.GetProperty("id"));
}
await client.Realtime.BroadcastAsync("room-1", "cursor", new { x = 10 });
```

## GraphQL and anything else

```csharp
var r = await client.GraphQLAsync("{ customersCollection(first: 5) { edges { node { name } } } }");
var check = await client.RequestAsync<JsonElement>(HttpMethod.Get, "/audit/verify");
var project = await AnchorbaseClient.CreateProjectAsync(url, adminKey, "Billing");
```

## Tests

The tests in `Anchorbase.Client.Tests` run against a live server:

```
ANCHORBASE_URL=http://localhost:5310 ANCHORBASE_ADMIN_KEY=<platform admin key> dotnet test Anchorbase.Client.slnx
```

Each test class makes its own project. The sign-in tests make many sign-in requests from one address, so raise the server's limit for a test run (`Anchorbase__AuthRequestsPerMinute=10000`). The magic-link test reads the server's development outbox (`/dev/outbox`), so run the server in Development without SMTP.

## License

MIT ([LICENSE](LICENSE)). The Anchorbase server itself is Apache 2.0.
