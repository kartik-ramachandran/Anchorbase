# Client SDKs

Clients for the Anchorbase API. Each one reads and writes rows (with `baseVersion` and a `reason`), returns changes held for approval as proposals, and covers dry runs, change sets, bulk decisions and comments, key pause/rotate, undo and the access log, sign-in for your app's users, storage, functions, jobs and streams.

| Folder | Package | Needs |
|---|---|---|
| [typescript](typescript) | `@anchorbase/client` | `fetch` (browsers, Node 18+, Deno, Bun). No dependencies. Also realtime and GraphQL. |
| [python](python) | `anchorbase` | Python 3.9+ and `httpx`. Synchronous. Also realtime and GraphQL. |
| [dotnet](dotnet) | `Anchorbase.Client` | .NET 8 or later. Also realtime and GraphQL. |

Every call returns the data, an error and the HTTP status, and does not throw for HTTP errors. Status 202 means the change waits for a person; the proposal comes with it.

The tests of each SDK run against a live server. Set `ANCHORBASE_URL` and `ANCHORBASE_ADMIN_KEY` (the platform admin key); each test file makes its own project.
