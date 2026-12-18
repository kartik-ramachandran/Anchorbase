import threading
import time

import httpx


def test_storage(owner):
    assert owner.storage.create_bucket("docs", max_bytes=1024 * 1024).error is None
    assert any(b["name"] == "docs" for b in owner.storage.list_buckets().data)
    docs = owner.storage.from_("docs")
    up = docs.upload("invoices/2026 march.txt", "hello, files", content_type="text/plain")
    assert up.status == 201 and up.data["size"] == 12
    assert docs.upload("invoices/2026 march.txt", b"hello again", content_type="text/plain").data["version"] == 2
    assert [f["path"] for f in docs.list(prefix="invoices/").data] == ["invoices/2026 march.txt"]
    assert docs.download("invoices/2026 march.txt").data == b"hello again"
    signed = docs.create_signed_url("invoices/2026 march.txt", 60).data["signed_url"]
    assert httpx.get(signed).text == "hello again"
    assert docs.remove("invoices/2026 march.txt").error is None
    assert docs.download("invoices/2026 march.txt").status == 404

    owner.storage.create_bucket("site", public=True)
    owner.storage.from_("site").upload("logo.svg", "<svg/>", content_type="image/svg+xml")
    assert httpx.get(owner.storage.from_("site").get_public_url("logo.svg")).text == "<svg/>"


def test_functions_and_jobs(owner):
    owner.request("POST", "/functions", body={"name": "echo", "code": (
        "export default async (req) => ({ method: req.method, path: req.path, q: req.query.q,"
        " body: req.method === 'GET' ? null : await req.json() });")}).raise_for_error()
    r = owner.functions.invoke("echo", body={"name": "Ada"})
    assert r.error is None and r.data["body"] == {"name": "Ada"}
    g = owner.functions.invoke("echo", method="GET", path="orders/42", query={"q": "x"})
    assert g.data["method"] == "GET" and g.data["path"].endswith("orders/42") and g.data["q"] == "x"

    owner.request("POST", "/functions", body={"name": "boom", "code": "export default async () => { throw new Error('no'); };"})
    boom = owner.functions.invoke("boom")
    assert boom.status >= 500 and boom.error.code == "function_error"

    q = owner.jobs.enqueue("echo", {"n": 7}, key="echo-7", max_attempts=2)
    assert q.status == 201 and q.data["status"] == "queued"
    assert owner.jobs.wait(q.data["job"]["id"], timeout=15).data["status"] == "succeeded"
    assert any(j["id"] == q.data["job"]["id"] for j in owner.jobs.list(function="echo").data)
    later = owner.jobs.enqueue("echo", {"n": 8}, delay_seconds=3600).data["job"]["id"]
    owner.jobs.cancel(later)
    assert owner.jobs.get(later).data["status"] == "cancelled"


def test_streams(owner):
    assert owner.streams.create_topic("orders.events", partitions=2).error is None
    one = owner.streams.publish("orders.events", {"status": "paid"}, key="order-1", headers={"source": "test"})
    assert one.status == 201 and one.data["status"] == "published"
    owner.streams.publish_batch("orders.events", [{"key": "order-1", "value": {"status": "shipped"}}, {"key": "order-2", "value": "text"}])
    read = owner.streams.read("orders.events", from_="earliest", limit=10).data
    assert len(read["messages"]) == 3
    assert [m["value"]["status"] for m in read["messages"] if m["key"] == "order-1"] == ["paid", "shipped"]
    owner.streams.publish("orders.events", {"status": "delivered"}, key="order-1")
    more = owner.streams.read("orders.events", offsets=read["next"]).data
    assert [m["value"]["status"] for m in more["messages"]] == ["delivered"]
    assert owner.streams.verify("orders.events").data["valid"] is True

    owner.streams.create_topic("work", partitions=1)
    owner.streams.publish_batch("work", [{"value": 1}, {"value": 2}, {"value": 3}])
    worker = owner.streams.group("workers")
    first = worker.poll(["work"], max=2, commit="manual").data
    assert worker.member and [m["value"] for m in first["messages"]] == [1, 2]
    worker.commit_messages(first["messages"]).raise_for_error()
    assert [m["value"] for m in worker.poll(["work"], max=10, commit="manual").data["messages"]] == [3]
    worker.leave(commit="manual").raise_for_error()
    resumed = owner.streams.group("workers", "worker-2").poll(["work"], max=10).data
    assert [m["value"] for m in resumed["messages"]] == [3]


def test_graphql(owner):
    owner.table("customers").insert({"name": "Graph Ltd", "credit": 3}).execute().raise_for_error()
    r = owner.graphql("query($n: String) { customersCollection(filter: { name: { eq: $n } }) { edges { node { name credit } } } }", {"n": "Graph Ltd"})
    assert r.error is None
    assert r.data["customersCollection"]["edges"][0]["node"] == {"name": "Graph Ltd", "credit": 3}
    assert owner.graphql("{ nothingHere }").error.code == "graphql"


def test_realtime(owner):
    events = []
    ready = threading.Event()

    def listen():
        for e in owner.realtime.listen(collections=["customers"], channels=["room-1"], presence={"name": "tester"}):
            events.append(e)
            if e["event"] == "ready":
                ready.set()
            if any(x["event"] == "change" for x in events) and any(x["event"] == "broadcast" for x in events):
                return

    t = threading.Thread(target=listen, daemon=True)
    t.start()
    assert ready.wait(10)
    # Ask while the listener is still connected: it leaves the channel once it has what it waits for.
    assert owner.realtime.presence("room-1").data[0]["state"] == {"name": "tester"}
    owner.table("customers").insert({"name": "Live Ltd"}).execute().raise_for_error()
    owner.realtime.broadcast("room-1", "cursor", {"x": 1}).raise_for_error()
    t.join(10)
    kinds = [e["event"] for e in events]
    assert "presence" in kinds
    assert next(e for e in events if e["event"] == "change")["data"]["data"]["name"] == "Live Ltd"
    assert next(e for e in events if e["event"] == "broadcast")["data"]["payload"] == {"x": 1}
