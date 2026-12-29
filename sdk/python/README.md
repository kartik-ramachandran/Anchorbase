# anchorbase

The Python client for [Anchorbase](https://github.com/kartik-ramachandran/Anchorbase). It reads and writes rows, handles changes that wait for approval, signs your app's users in, and reaches storage, functions, jobs, streams, realtime and GraphQL.

It needs Python 3.9 or later and one package, `httpx`. Calls are synchronous.

```
pip install anchorbase
```

## Connect

```python
from anchorbase import create_client

# A project key (owner or agent). The project is found from the key.
client = create_client("http://localhost:5310", "ab_...")

# In an app: the project's address and its publishable key.
app = create_client("https://api.example.com/v1/projects/prj_123", "pk_...")
```

Use the client in a `with` block, or call `client.close()` when done.

Every call returns a `Result` with `data`, `error` and `status`. It does not raise for HTTP errors: check `error`, or call `result.raise_for_error()`. `error.code` is the server's code (`conflict`, `invalid`, `forbidden`, `not_found`, …). A status of `0` means the request never reached the server.

## Rows

```python
result = (
    client.table("customers")
    .select("name,credit", count="exact")
    .eq("status", "active")
    .gte("credit", 1000)
    .order("credit", desc=True)
    .range(0, 9)
    .execute()
)
for row in result.data:
    print(row["id"], row["version"], row["data"]["name"])
print(result.count)
```

Each row is a dict: `id`, `version`, `seq`, `data` (your fields), `updatedAt`, `updatedBy`.

Filters: `eq`, `neq`, `gt`, `gte`, `lt`, `lte`, `like`, `ilike` (`*` or `%` match anything), `in_`, `is_` (`None`, `"not_null"`, `True`, `False`), `not_`, `or_("credit.gt.5,status.eq.active")`, `and_`, `match` and `filter(column, operator, value)`. Then `order`, `limit`, `offset`, `range`, and `single()` or `maybe_single()` for one row.

```python
row = client.table("customers").get("CUS-118").data
then = client.table("customers").get("CUS-118", as_of=1042).data
changes = client.table("customers").history("CUS-118").data
```

### Writing, safely

Pass the version you read as `base_version`. If someone changed the row since, the write fails with a 409 and `error.current` holds the row as it is now. Pass a `reason`: the approver sees it, and the audit log keeps it.

```python
row = client.table("customers").get("CUS-118").data
r = (
    client.table("customers")
    .update({"credit_limit": 50000}, base_version=row["version"], reason="Asked for a higher limit")
    .eq("id", "CUS-118")
    .single()
    .execute()
)
if r.status == 202:
    print("Waiting for approval:", r.proposal["id"])
elif r.error and r.error.code == "conflict":
    print("Changed meanwhile:", r.error.current)
```

- `insert(values, id=None, reason=None)` adds one row or a list of rows.
- `update(values, base_version=None, reason=None)` changes the rows the filters pick. With `.eq("id", ...)` it changes that row. With other filters it reads the matching rows and changes each at the version it read. A `None` value removes the field.
- `upsert(values, id=..., base_version=None, reason=None)` changes the row, or adds it if there is none.
- `delete(base_version=None, reason=None)` deletes the rows the filters pick.
- `update` and `delete` need a filter.

Writes return the rows written in `data` (one row with `.single()`). A change that waits for a person comes back with status `202`, no row, and the proposal in `proposal` (and all of them in `proposals`).

## Approvals

```python
pending = owner.proposals.list(status="pending").data
owner.proposals.approve(pending[0]["id"], note="Checked with finance")
owner.proposals.reject(pending[1]["id"], note="Too high")
```

### Dry runs, change sets

```python
r = agent.table("customers").update({"credit": 0}).eq("id", "CUS-118").dry_run().execute()
print(r.previews[0]["wouldBe"], r.previews[0]["after"])   # nothing was saved

s = agent.change_sets.submit([
    {"collection": "customers", "operation": "create", "id": "CUS-200", "data": {"name": "New Ltd"}},
    {"collection": "customers", "operation": "update", "id": "CUS-118", "data": {"credit": 0}, "baseVersion": 3},
], reason="Move the credit")
owner.change_sets.approve(s.data["changeSet"], note="Checked")   # a part alone answers 409 part_of_change_set
```

## Oversight

```python
owner.proposals.comment(pid, "Is this the right account?")
owner.proposals.approve_many([a, b], note="Month-end batch")
owner.proposals.reject_many([c])

owner.keys.update(key_id, writesPerDay=100)
owner.keys.pause(key_id, reason="Looking into it")   # its requests answer 403 key_paused
owner.keys.resume(key_id)
new_secret = owner.keys.rotate(key_id, grace_minutes=60).data["secret"]

owner.audit.undo(seq, reason="Typed the wrong number")
owner.audit.undo_since(key_id, "2026-12-01T00:00:00Z")
owner.audit.access_log(actor=key_id)
owner.audit.agent_activity(days=7)
```

## Your app's users

```python
app.auth.sign_up(email, password, data={"plan": "free"})
r = app.auth.sign_in_with_password(email, password)
if r.data and r.data.get("mfa_token"):
    app.auth.verify_mfa(r.data["mfa_token"], code)

app.auth.sign_in_with_otp(email, redirect_to="https://app.example.com/welcome")  # email a sign-in link
app.auth.verify_otp("magiclink", token)

user = app.auth.get_user().data
app.auth.update_user(data={"plan": "pro"})
stop = app.auth.on_auth_state_change(lambda event, session: print(event))
app.auth.sign_out()
```

Once signed in, requests carry the user's access token, and the project's row rules apply. The client refreshes the token shortly before it ends. Each refresh gives a new refresh token; using an old one again ends the session. The session lives in memory: `app.auth.session` holds it, and `set_session(...)` puts one back.

Also: `reset_password_for_email`, `sign_in_with_oauth` (gives the address to send the browser to), `get_session_from_url`, `refresh_session`, and `auth.mfa.enroll()`, `confirm(code)`, `unenroll()`.

## Storage

```python
client.storage.create_bucket("invoices", max_bytes=10_000_000)
invoices = client.storage.from_("invoices")
invoices.upload("2026/march.pdf", pdf_bytes, content_type="application/pdf")
content = invoices.download("2026/march.pdf").data            # bytes
link = invoices.create_signed_url("2026/march.pdf", 600).data["signed_url"]
files = invoices.list(prefix="2026/").data
invoices.remove("2026/march.pdf")
```

## Functions and jobs

```python
answer = client.functions.invoke("close-order", body={"id": "o1"}).data
client.functions.invoke("report", method="GET", path="monthly", query={"year": "2026"})

queued = client.jobs.enqueue("send-reminder", {"user": "u_42"}, delay_seconds=3600, key="reminder-u_42").data
job = client.jobs.wait(queued["job"]["id"]).data
```

## Streams

```python
client.streams.publish("orders.events", {"status": "paid"}, key="order-42")
page = client.streams.read("orders.events", from_="earliest", limit=100).data
more = client.streams.read("orders.events", offsets=page["next"], wait=20000).data

worker = client.streams.group("billing")
while True:
    batch = worker.poll(["orders.events"], wait_ms=20000).data
    for m in batch["messages"]:
        handle(m["value"])  # the next poll commits these
```

With `commit="manual"`, call `worker.commit(...)` or `worker.commit_messages(messages)` yourself.

## Realtime

`listen` yields events as they come. It blocks, so run it in its own thread.

```python
for event in client.realtime.listen(collections=["customers"], channels=["room-1"], presence={"name": "Ada"}):
    if event["event"] == "change":
        print(event["data"]["id"], event["data"].get("data"))
    elif event["event"] == "broadcast":
        print(event["data"]["payload"])

client.realtime.broadcast("room-1", "cursor", {"x": 10})
```

## GraphQL

```python
r = client.graphql("query($s: String) { customersCollection(filter: { status: { eq: $s } }) { edges { node { name } } } }", {"s": "active"})
```

## Anything else

`client.request(method, path, body=..., query=...)` calls any route under `/v1/projects/{project}`. `create_project(url, admin_key, name)` makes a project with the platform admin key.

## Tests

The tests run against a live server:

```
pip install httpx pytest
ANCHORBASE_URL=http://localhost:5310 ANCHORBASE_ADMIN_KEY=<platform admin key> python -m pytest
```

Each test module makes its own project. The sign-in tests make many sign-in requests from one address, so raise the server's limit for a test run (`Anchorbase__AuthRequestsPerMinute=10000`). The magic-link test reads the server's development outbox (`/dev/outbox`) and is skipped when there is none.

## License

MIT ([LICENSE](LICENSE)). The Anchorbase server itself is Apache 2.0.
