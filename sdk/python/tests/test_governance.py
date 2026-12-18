from datetime import datetime, timedelta, timezone

import pytest

from anchorbase import create_client
from conftest import URL, new_project

GRANTS = [{"collection": "customers", "read": True, "write": True, "requireApproval": True}]


@pytest.fixture(scope="module")
def setup():
    owner = new_project("sdk-py-gov")
    made = owner.keys.create("billing-agent", "agent", grants=GRANTS).raise_for_error()
    owner.table("customers").insert({"name": "Base Ltd", "credit": 1}, id="cus-base").execute().raise_for_error()
    state = {"owner": owner, "agent": create_client(URL, made.data["secret"], owner.project_id), "key_id": made.data["key"]["id"]}
    yield state
    owner.close()


def test_dry_run(setup):
    owner, agent = setup["owner"], setup["agent"]
    own = owner.table("customers").insert({"name": "Maybe Ltd"}).dry_run().execute()
    assert own.error is None and own.data == [] and own.previews[0]["wouldBe"] == "applied"
    held = agent.table("customers").update({"credit": 2}).eq("id", "cus-base").dry_run().execute()
    assert held.previews[0]["wouldBe"] == "pending_approval" and held.previews[0]["after"]["credit"] == 2
    assert owner.table("customers").select().eq("name", "Maybe Ltd").execute().data == []


def test_change_set(setup):
    owner, agent = setup["owner"], setup["agent"]
    s = agent.change_sets.submit([
        {"collection": "customers", "operation": "create", "id": "cus-new", "data": {"name": "New Ltd"}},
        {"collection": "customers", "operation": "update", "id": "cus-base", "data": {"credit": 0}, "baseVersion": 1},
    ], reason="Move the credit")
    assert s.status == 202 and s.data["status"] == "pending_approval"
    part = s.data["results"][0]["proposal"]["id"]
    alone = owner.proposals.approve(part)
    assert alone.status == 409 and alone.error.code == "part_of_change_set"
    assert owner.proposals.comment(part, "Checked").data["text"] == "Checked"
    assert owner.change_sets.approve(s.data["changeSet"], note="ok").data["status"] == "applied"
    assert owner.table("customers").get("cus-base").data["data"]["credit"] == 0

    other = agent.change_sets.submit([{"collection": "customers", "operation": "create", "data": {"name": "No Ltd"}}], reason="r")
    assert owner.change_sets.reject(other.data["changeSet"]).data["proposals"][0]["status"] == "rejected"
    dry = owner.change_sets.submit([{"collection": "customers", "operation": "delete", "id": "cus-new"}], dry_run=True)
    assert dry.data["status"] == "dry_run"


def test_bulk_decisions(setup):
    owner, agent = setup["owner"], setup["agent"]
    a = agent.table("customers").insert({"name": "One"}, reason="r").execute().proposal["id"]
    b = agent.table("customers").insert({"name": "Two"}, reason="r").execute().proposal["id"]
    results = owner.proposals.approve_many([a, "chg_missing"], note="bulk").data["results"]
    assert [r["status"] for r in results] == ["applied", "error"]
    assert owner.proposals.reject_many([b]).data["results"][0]["status"] == "rejected"


def test_key_lifecycle(setup):
    owner, agent, key_id = setup["owner"], setup["agent"], setup["key_id"]
    assert owner.keys.update(key_id, name="billing-agent-2", writesPerDay=100).data["name"] == "billing-agent-2"
    owner.keys.pause(key_id, reason="Looking into it").raise_for_error()
    paused = agent.table("customers").select().execute()
    assert paused.status == 403 and paused.error.code == "key_paused"
    owner.keys.resume(key_id).raise_for_error()
    assert agent.table("customers").select().execute().error is None
    rotated = owner.keys.rotate(key_id)
    assert rotated.status == 201 and rotated.data["key"]["id"] != key_id
    assert agent.table("customers").select().execute().status == 401
    setup["agent"] = create_client(URL, rotated.data["secret"], owner.project_id)
    assert setup["agent"].table("customers").select().execute().error is None


def test_undo_and_logs(setup):
    owner, agent = setup["owner"], setup["agent"]
    row = owner.table("customers").update({"credit": 99}).eq("id", "cus-base").single().execute().data
    undone = owner.audit.undo(row["seq"], reason="Wrong number")
    assert undone.error is None and undone.data["status"] == "undone"
    assert owner.table("customers").get("cus-base").data["data"]["credit"] == 0
    since = datetime.now(timezone.utc) - timedelta(hours=1)
    assert owner.audit.undo_since("key_nobody", since).data["undone"] == 0
    assert isinstance(owner.audit.list(limit=5).data, list)
    assert isinstance(owner.audit.access_log(limit=5).data, list)
    assert isinstance(owner.audit.agent_activity(days=1).data, list)
    assert agent.audit.undo(row["seq"]).status == 403
