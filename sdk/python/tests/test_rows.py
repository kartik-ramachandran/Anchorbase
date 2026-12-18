import pytest

from anchorbase import create_client
from conftest import URL


@pytest.fixture(scope="module", autouse=True)
def rows(owner):
    owner.table("customers").insert([
        {"name": "Harbour Foods", "credit": 5000, "status": "active"},
        {"name": "Kauri Timber", "credit": 12000, "status": "active"},
        {"name": "Pukeko Print", "credit": 800, "status": "on_hold"},
        {"name": "Tui Brewing", "credit": 20000, "status": "closed"},
        {"name": "Weta Works"},
    ]).execute().raise_for_error()
    owner.table("customers").insert({"name": "Moa Bakery", "credit": 100}, id="cus-moa", reason="new").execute().raise_for_error()


def names(result):
    assert result.error is None, result.error
    return sorted(r["data"]["name"] for r in result.data)


def test_insert_returns_the_row(owner):
    r = owner.table("customers").insert({"name": "Kiwi Co"}, id="cus-kiwi").single().execute()
    assert r.error is None
    assert r.status == 201
    assert r.data["id"] == "cus-kiwi"
    assert r.data["version"] == 1


def test_comparison_filters(owner):
    t = lambda: owner.table("customers").select()  # noqa: E731
    assert names(t().eq("status", "on_hold").execute()) == ["Pukeko Print"]
    assert "Harbour Foods" not in names(t().neq("status", "active").execute())
    assert names(t().gt("credit", 12000).execute()) == ["Tui Brewing"]
    assert names(t().gte("credit", 12000).execute()) == ["Kauri Timber", "Tui Brewing"]
    assert names(t().lt("credit", 800).execute()) == ["Moa Bakery"]
    assert names(t().lte("credit", 800).execute()) == ["Moa Bakery", "Pukeko Print"]


def test_text_list_null_not_or_filters(owner):
    t = lambda: owner.table("customers").select()  # noqa: E731
    assert names(t().like("name", "K*").execute()) == ["Kauri Timber", "Kiwi Co"]
    assert names(t().ilike("name", "%brew%").execute()) == ["Tui Brewing"]
    assert names(t().in_("status", ["on_hold", "closed"]).execute()) == ["Pukeko Print", "Tui Brewing"]
    assert names(t().in_("name", ["Weta Works", "No, Such"]).execute()) == ["Weta Works"]
    assert "Weta Works" in names(t().is_("credit", None).execute())
    assert "Weta Works" not in names(t().is_("credit", "not_null").execute())
    assert "Kauri Timber" not in names(t().not_("status", "eq", "active").execute())
    assert names(t().or_("credit.gte.20000,status.eq.on_hold").execute()) == ["Pukeko Print", "Tui Brewing"]


def test_order_range_and_count(owner):
    r = owner.table("customers").select("*", count="exact").gte("credit", 100).order("credit", desc=True).limit(2).execute()
    assert [x["data"]["credit"] for x in r.data] == [20000, 12000]
    assert r.count == 5
    page = owner.table("customers").select().gte("credit", 100).order("credit").range(1, 2).execute()
    assert [x["data"]["credit"] for x in page.data] == [800, 5000]


def test_select_picks_fields(owner):
    r = owner.table("customers").select("name").eq("status", "closed").execute()
    assert r.data[0]["data"] == {"name": "Tui Brewing"}


def test_single_and_maybe_single(owner):
    assert owner.table("customers").select().eq("name", "Kauri Timber").single().execute().data["data"]["credit"] == 12000
    none = owner.table("customers").select().eq("name", "Nobody").maybe_single().execute()
    assert none.error is None and none.data is None
    many = owner.table("customers").select().eq("status", "active").single().execute()
    assert many.error.code == "not_single"


def test_get_and_history(owner):
    assert owner.table("customers").get("cus-moa").data["data"]["name"] == "Moa Bakery"
    missing = owner.table("customers").get("nope")
    assert missing.status == 404 and missing.error.code == "not_found"
    assert len(owner.table("customers").history("cus-moa").data) >= 1


def test_update_with_base_version_and_conflict(owner):
    row = owner.table("customers").get("cus-moa").data
    r = owner.table("customers").update({"credit": 150}, base_version=row["version"], reason="raise").eq("id", "cus-moa").single().execute()
    assert r.error is None and r.data["version"] == row["version"] + 1
    stale = owner.table("customers").update({"credit": 999}, base_version=row["version"]).eq("id", "cus-moa").execute()
    assert stale.status == 409
    assert stale.error.code == "conflict"
    assert stale.error.current["data"]["credit"] == 150
    with pytest.raises(Exception):
        stale.raise_for_error()


def test_update_by_filter_and_refusing_no_filter(owner):
    r = owner.table("customers").update({"status": "on_hold"}).eq("status", "closed").execute()
    assert r.error is None and len(r.data) == 1 and r.data[0]["data"]["status"] == "on_hold"
    assert owner.table("customers").update({"status": "closed"}).execute().error.code == "invalid"


def test_invalid_values(owner):
    r = owner.table("customers").insert({"credit": "lots"}).execute()
    assert r.status == 422 and r.error.code == "invalid" and len(r.error.errors) >= 2


def test_upsert_then_delete(owner):
    assert owner.table("customers").upsert({"name": "Kea Cafe", "credit": 1}, id="cus-kea").execute().status == 201
    second = owner.table("customers").upsert({"credit": 2}).eq("id", "cus-kea").single().execute()
    assert second.status == 200 and second.data["version"] == 2
    gone = owner.table("customers").delete(base_version=2, reason="closed").eq("id", "cus-kea").single().execute()
    assert gone.error is None and gone.data["deleted"] is True
    assert owner.table("customers").select().eq("id", "cus-kea").execute().data == []


def test_network_error_is_returned():
    offline = create_client("http://127.0.0.1:9", "ab_x", "prj_x")
    r = offline.table("customers").select().execute()
    assert r.status == 0 and r.error.code == "network_error"


def test_project_from_url_and_from_key(owner):
    assert create_client(URL, owner.core.key).project_id == owner.project_id
    assert create_client(f"{URL}/v1/projects/{owner.project_id}", "pk_x").project_id == owner.project_id
