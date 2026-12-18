"""
The tests run against a live server:

    ANCHORBASE_URL        (default http://localhost:5310)
    ANCHORBASE_ADMIN_KEY  the platform admin key (required)
"""

import base64
import hashlib
import hmac
import html
import os
import re
import struct
import sys
import time
import uuid
from pathlib import Path

import httpx
import pytest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "src"))

from anchorbase import create_client, create_project  # noqa: E402

URL = os.environ.get("ANCHORBASE_URL", "http://localhost:5310")
ADMIN_KEY = os.environ.get("ANCHORBASE_ADMIN_KEY")


def new_project(name: str):
    if not ADMIN_KEY:
        pytest.skip("Set ANCHORBASE_ADMIN_KEY to run the tests against a server.")
    made = create_project(URL, ADMIN_KEY, f"{name}-{uuid.uuid4().hex[:8]}").raise_for_error()
    client = create_client(URL, made.data["ownerKey"]["secret"])
    client.collections.create("customers", [
        {"name": "name", "type": "string", "required": True},
        {"name": "credit", "type": "number"},
        {"name": "status", "type": "string", "values": ["active", "on_hold", "closed"]},
        {"name": "owner", "type": "string"},
    ]).raise_for_error()
    return client


@pytest.fixture(scope="module")
def owner():
    client = new_project("sdk-py")
    yield client
    client.close()


def totp(secret: str, at: float = None) -> str:
    """A six-digit authenticator code, as an authenticator app makes it."""
    key = base64.b32decode(secret + "=" * (-len(secret) % 8), casefold=True)
    counter = struct.pack(">Q", int((at or time.time()) // 30))
    h = hmac.new(key, counter, hashlib.sha1).digest()
    o = h[-1] & 0xF
    return str((struct.unpack(">I", h[o:o + 4])[0] & 0x7FFFFFFF) % 1_000_000).zfill(6)


def link_token(email: str, kind: str):
    """The token from the newest emailed link to this address, from the server's development outbox page."""
    for _ in range(20):
        r = httpx.get(f"{URL}/dev/outbox")
        if r.status_code == 404:
            return None
        for article in r.text.split("<article")[1:]:
            if email not in article:
                continue
            m = re.search(rf"type={kind}&amp;token=([^&\"<]+)", article)
            if m:
                return html.unescape(m.group(1))
        time.sleep(0.1)
    return None
