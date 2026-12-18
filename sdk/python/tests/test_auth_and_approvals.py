import time
import uuid

import pytest

from anchorbase import create_client
from conftest import URL, link_token, totp

EMAIL = f"ada-{uuid.uuid4().hex[:8]}@example.com"
PASSWORD = "Correct-Horse-Battery-9"


@pytest.fixture(scope="module")
def publishable_key(owner):
    r = owner.request("PUT", "/auth-config", body={
        "enabled": True, "confirmEmail": False,
        "rules": [{"table": "customers", "read": "own", "insert": True, "update": True, "ownerField": "owner", "anonRead": "none"}],
    }).raise_for_error()
    owner.table("customers").insert({"name": "Someone else's", "owner": "usr_other"}).execute().raise_for_error()
    return r.data["publicKey"]


@pytest.fixture
def app(owner, publishable_key):
    client = create_client(f"{URL}/v1/projects/{owner.project_id}", publishable_key)
    yield client
    client.close()


# ---------------------------------------------------------------- Approvals


def test_agent_writes_wait_for_approval(owner):
    made = owner.keys.create("billing-agent", "agent", grants=[{"collection": "customers", "read": True, "write": True, "requireApproval": True}])
    agent = create_client(URL, made.data["secret"])
    held = agent.table("customers").insert({"name": "Held Ltd", "credit": 10}, reason="From the web form").execute()
    assert held.status == 202 and held.data == [] and held.proposal["status"] == "pending"

    pending = owner.proposals.list(status="pending").data
    assert [p["id"] for p in pending] == [held.proposal["id"]]
    approved = owner.proposals.approve(held.proposal["id"], note="Checked").raise_for_error()
    row = approved.data["record"]
    assert row["data"]["name"] == "Held Ltd"

    second = agent.table("customers").update({"credit": 999999}, reason="Raise").eq("id", row["id"]).execute()
    assert second.status == 202
    assert owner.proposals.reject(second.proposal["id"], note="Too high").data["status"] == "rejected"
    assert agent.proposals.approve(second.proposal["id"]).status == 403
    assert owner.table("customers").get(row["id"]).data["data"]["credit"] == 10


# ---------------------------------------------------------------- Sign-in


def test_sign_up_and_events(app):
    events = []
    stop = app.auth.on_auth_state_change(lambda e, s: events.append(e))
    r = app.auth.sign_up(EMAIL, PASSWORD, data={"plan": "free"})
    assert r.error is None
    assert r.data["session"].access_token
    assert r.data["user"]["email"] == EMAIL
    assert events == ["SIGNED_IN"]
    stop()


def test_sign_in_user_and_rules(app):
    r = app.auth.sign_in_with_password(EMAIL, PASSWORD)
    assert r.error is None
    me = app.auth.get_user().data
    assert me["metadata"]["plan"] == "free"
    assert app.auth.update_user(data={"plan": "pro"}).data["metadata"]["plan"] == "pro"
    mine = app.table("customers").insert({"name": "My own row", "owner": me["id"]}).execute()
    assert mine.error is None
    assert [x["data"]["name"] for x in app.table("customers").select().execute().data] == ["My own row"]


def test_wrong_password(app):
    r = app.auth.sign_in_with_password(EMAIL, "nope-nope-nope")
    assert r.status == 400 and r.error.code == "invalid_credentials"


def test_refresh_rotation_and_reuse(app):
    first = app.auth.sign_in_with_password(EMAIL, PASSWORD).data["session"].refresh_token
    refreshed = app.auth.refresh_session()
    assert refreshed.error is None and refreshed.data.refresh_token != first
    assert app.auth.refresh_session(first).status == 401
    assert app.auth.refresh_session(refreshed.data.refresh_token).status == 401


def test_expiring_token_is_refreshed_before_a_request(app):
    app.auth.sign_in_with_password(EMAIL, PASSWORD)
    old = app.auth.session.refresh_token
    app.auth.session.expires_at = int(time.time())
    events = []
    app.auth.on_auth_state_change(lambda e, s: events.append(e))
    assert app.auth.get_user().error is None
    assert "TOKEN_REFRESHED" in events and app.auth.session.refresh_token != old


def test_sign_out(app):
    s = app.auth.sign_in_with_password(EMAIL, PASSWORD).data["session"]
    app.auth.sign_out()
    assert app.auth.session is None
    assert app.auth.refresh_session(s.refresh_token).status == 401


def test_magic_link(app):
    other = f"link-{uuid.uuid4().hex[:8]}@example.com"
    assert app.auth.sign_in_with_otp(other).data["sent"] is True
    token = link_token(other, "magiclink")
    if token is None:
        pytest.skip("No development outbox on this server.")
    r = app.auth.verify_otp("magiclink", token)
    assert r.error is None and r.data["user"]["email"] == other


def test_session_from_url(app, owner, publishable_key):
    s = app.auth.sign_in_with_password(EMAIL, PASSWORD).data["session"]
    fresh = create_client(f"{URL}/v1/projects/{owner.project_id}", publishable_key)
    r = fresh.auth.get_session_from_url(f"https://app.example.com/#access_token={s.access_token}&refresh_token={s.refresh_token}&expires_in=3600")
    assert r.error is None and r.data["user"]["email"] == EMAIL


def test_second_factor(app, owner, publishable_key):
    app.auth.sign_in_with_password(EMAIL, PASSWORD)
    secret = app.auth.mfa.enroll().raise_for_error().data["secret"]
    app.auth.mfa.confirm(totp(secret)).raise_for_error()
    again = create_client(f"{URL}/v1/projects/{owner.project_id}", publishable_key)
    first = again.auth.sign_in_with_password(EMAIL, PASSWORD)
    assert first.data["session"] is None and first.data["mfa_token"]
    second = again.auth.verify_mfa(first.data["mfa_token"], totp(secret))
    assert second.error is None and second.data["user"]["mfa"] is True
    assert again.auth.mfa.unenroll().error is None


def test_oauth_address(app):
    url = app.auth.sign_in_with_oauth("github", redirect_to="https://app.example.com/done").data["url"]
    assert "/auth/authorize?provider=github&redirect_to=" in url
