"""Storage, functions, jobs, streams, realtime, approvals, tables and keys."""

from __future__ import annotations

import json
import time
from datetime import datetime
from typing import Any, Dict, Iterator, List, Mapping, Optional, Sequence, Union
from urllib.parse import quote

import httpx

from ._core import AnchorbaseError, Core, Result, encode_path, read_body, to_error


def _q(part: str) -> str:
    return quote(part, safe="")


def _time(value: Union[datetime, str, None]) -> Optional[str]:
    return value.isoformat() if isinstance(value, datetime) else value


# ---------------------------------------------------------------- Storage


class BucketClient:
    """Files in one bucket."""

    def __init__(self, core: Core, bucket: str) -> None:
        self._core = core
        self.bucket = bucket

    def _path(self, rest: str = "") -> str:
        return self._core.project_path(f"/buckets/{_q(self.bucket)}{rest}")

    def upload(self, path: str, content: Union[bytes, str, Any], *, content_type: str = "application/octet-stream") -> Result:
        """Stores a file. Uploading to a path that has a file replaces it (status 200 instead of 201)."""
        if isinstance(content, str):
            content = content.encode("utf-8")
        return self._core.request("PUT", self._path(f"/files/{encode_path(path)}"), raw_body=content,
                                  headers={"Content-Type": content_type}).result()

    def download(self, path: str) -> Result:
        """The file's contents, as bytes."""
        return self._core.request("GET", self._path(f"/files/{encode_path(path)}"), binary=True, headers={"Accept": "*/*"}).result()

    def list(self, *, prefix: Optional[str] = None) -> Result:
        return self._core.request("GET", self._path("/files"), query={"prefix": prefix}).result()

    def remove(self, path: str) -> Result:
        return self._core.request("DELETE", self._path(f"/files/{encode_path(path)}")).result()

    def create_signed_url(self, path: str, expires_in: int = 3600) -> Result:
        """A link anyone can use to download the file until it expires. ``data`` is ``{"signed_url", "expires_at"}``."""
        r = self._core.request("POST", self._path("/sign"), body={"path": path, "expiresIn": expires_in})
        if r.error:
            return r.result()
        return Result(data={"signed_url": r.data["url"], "expires_at": r.data["expiresAt"]}, status=r.status)

    def get_public_url(self, path: str) -> str:
        """The address of a file in a public bucket."""
        return f"{self._core.url}/storage/v1/public/{_q(self._core.project())}/{_q(self.bucket)}/{encode_path(path)}"


class StorageClient:
    """Buckets and files."""

    def __init__(self, core: Core) -> None:
        self._core = core

    def from_(self, bucket: str) -> BucketClient:
        return BucketClient(self._core, bucket)

    bucket = from_

    def list_buckets(self) -> Result:
        return self._core.request("GET", self._core.project_path("/buckets")).result()

    def create_bucket(self, name: str, *, public: bool = False, max_bytes: Optional[int] = None,
                      allowed_types: Optional[Sequence[str]] = None) -> Result:
        """Makes a bucket (project admins)."""
        body = {"name": name, "public": public, "maxBytes": max_bytes, "allowedTypes": list(allowed_types) if allowed_types else None}
        return self._core.request("POST", self._core.project_path("/buckets"), body=body).result()

    def delete_bucket(self, name: str) -> Result:
        return self._core.request("DELETE", self._core.project_path(f"/buckets/{_q(name)}")).result()


# ---------------------------------------------------------------- Functions and jobs


class FunctionsClient:
    """Edge functions: call one at its address."""

    def __init__(self, core: Core) -> None:
        self._core = core

    def invoke(self, name: str, *, body: Any = None, method: str = "POST", headers: Optional[Mapping[str, str]] = None,
               path: Optional[str] = None, query: Optional[Mapping[str, str]] = None) -> Result:
        """Calls a function. ``data`` is its answer: parsed when it is JSON, text otherwise. Bytes and text are sent as they are."""
        rest = f"/functions/{_q(name)}/invoke" + (f"/{encode_path(path)}" if path else "")
        raw = body if isinstance(body, (bytes, str)) else None
        return self._core.request(method, self._core.project_path(rest), body=None if raw is not None else body,
                                  raw_body=raw, headers=headers, query=query).result()


class JobsClient:
    """Background jobs: run a function later, at a time, or now, with retries."""

    def __init__(self, core: Core) -> None:
        self._core = core

    def enqueue(self, function: str, payload: Any = None, *, delay_seconds: Optional[int] = None,
                run_at: Union[datetime, str, None] = None, max_attempts: Optional[int] = None, key: Optional[str] = None,
                reason: Optional[str] = None) -> Result:
        """Queues a job. ``data["status"]`` is ``queued`` (with ``job``) or ``pending_approval`` (with ``proposal``, its id)."""
        body = {"function": function, "payload": payload, "delaySeconds": delay_seconds, "runAt": _time(run_at),
                "maxAttempts": max_attempts, "key": key, "reason": reason}
        return self._core.request("POST", self._core.project_path("/jobs"), body=body).result()

    def get(self, id: str) -> Result:
        return self._core.request("GET", self._core.project_path(f"/jobs/{_q(id)}")).result()

    def list(self, *, function: Optional[str] = None, status: Optional[str] = None, limit: Optional[int] = None) -> Result:
        return self._core.request("GET", self._core.project_path("/jobs"), query={"function": function, "status": status, "limit": limit}).result()

    def retry(self, id: str) -> Result:
        return self._core.request("POST", self._core.project_path(f"/jobs/{_q(id)}/retry")).result()

    def cancel(self, id: str) -> Result:
        return self._core.request("POST", self._core.project_path(f"/jobs/{_q(id)}/cancel")).result()

    def wait(self, id: str, *, timeout: float = 30.0, interval: float = 0.25) -> Result:
        """Waits until the job has succeeded, failed or been cancelled."""
        deadline = time.monotonic() + timeout
        while True:
            r = self.get(id)
            if r.error or not r.data or r.data.get("status") not in ("queued", "running") or time.monotonic() > deadline:
                return r
            time.sleep(interval)


# ---------------------------------------------------------------- Streams


class ConsumerGroup:
    """One consumer in a consumer group. It keeps its member id between polls."""

    def __init__(self, core: Core, name: str, member: Optional[str] = None) -> None:
        self._core = core
        self.name = name
        self.member = member

    def _path(self, rest: str = "") -> str:
        return self._core.project_path(f"/streams/groups/{_q(self.name)}{rest}")

    def poll(self, topics: Sequence[str], *, max: Optional[int] = None, wait_ms: Optional[int] = None, commit: Optional[str] = None,
             from_: Optional[str] = None, session_seconds: Optional[int] = None) -> Result:
        """New messages from the partitions this member holds. ``commit="manual"`` leaves committing to you."""
        body = {"topics": list(topics), "member": self.member, "max": max, "waitMs": wait_ms, "commit": commit,
                "from": from_, "sessionSeconds": session_seconds}
        timeout = max_timeout(self._core.http.timeout.read or 30, wait_ms) if wait_ms else None
        r = self._core.request("POST", self._path("/poll"), body=body, timeout=timeout)
        if isinstance(r.data, dict) and r.data.get("member"):
            self.member = r.data["member"]
        return r.result()

    def commit(self, offsets: Sequence[Mapping[str, Any]]) -> Result:
        """Records where this member got to: ``[{"topic", "partition", "offset"}]``, where ``offset`` is the next one to read."""
        return self._core.request("POST", self._path("/commit"), body={"member": self.member, "offsets": list(offsets)}).result()

    def commit_messages(self, messages: Sequence[Mapping[str, Any]]) -> Result:
        """Commits past these messages: the next offset after the last one in each partition."""
        last: Dict[tuple, Dict[str, Any]] = {}
        for m in messages:
            k = (m["topic"], m["partition"])
            if last.get(k, {}).get("offset", -1) < m["offset"] + 1:
                last[k] = {"topic": m["topic"], "partition": m["partition"], "offset": m["offset"] + 1}
        return self.commit(list(last.values()))

    def leave(self, *, commit: Optional[str] = None) -> Result:
        """Leaves the group at once. It first commits what the last poll returned, unless ``commit="manual"``."""
        return self._core.request("POST", self._path("/leave"), body={"member": self.member, "commit": commit}).result()

    def reset(self, topic: str, to: str, *, partition: Optional[int] = None, offset: Optional[int] = None,
              at: Union[datetime, str, None] = None, force: bool = False) -> Result:
        """Moves the group in a topic: ``to`` is earliest, latest, offset or time."""
        body = {"topic": topic, "to": to, "partition": partition, "offset": offset, "at": _time(at), "force": force}
        return self._core.request("POST", self._path("/reset"), body=body).result()

    def describe(self) -> Result:
        return self._core.request("GET", self._path()).result()


def max_timeout(read: float, wait_ms: int) -> float:
    return max(read, wait_ms / 1000 + 10)


class StreamsClient:
    """Kafka-style topics in the project's database."""

    def __init__(self, core: Core) -> None:
        self._core = core

    def _path(self, rest: str) -> str:
        return self._core.project_path(f"/streams{rest}")

    def list_topics(self) -> Result:
        return self._core.request("GET", self._path("/topics")).result()

    def create_topic(self, name: str, *, partitions: Optional[int] = None, retention_hours: Optional[int] = None,
                     retention_messages: Optional[int] = None, description: Optional[str] = None) -> Result:
        body = {"name": name, "partitions": partitions, "retentionHours": retention_hours,
                "retentionMessages": retention_messages, "description": description}
        return self._core.request("POST", self._path("/topics"), body=body).result()

    def get_topic(self, name: str) -> Result:
        return self._core.request("GET", self._path(f"/topics/{_q(name)}")).result()

    def delete_topic(self, name: str) -> Result:
        return self._core.request("DELETE", self._path(f"/topics/{_q(name)}")).result()

    def publish(self, topic: str, value: Any, *, key: Optional[str] = None, headers: Optional[Mapping[str, str]] = None,
                partition: Optional[int] = None, reason: Optional[str] = None) -> Result:
        """Publishes one message. Messages with the same key stay in order."""
        body = {"value": value, "key": key, "headers": headers, "partition": partition, "reason": reason}
        return self._core.request("POST", self._path(f"/topics/{_q(topic)}/messages"), body=body).result()

    def publish_batch(self, topic: str, messages: Sequence[Mapping[str, Any]], *, reason: Optional[str] = None) -> Result:
        """Publishes several messages: each ``{"key", "value", "headers", "partition"}``."""
        return self._core.request("POST", self._path(f"/topics/{_q(topic)}/messages"),
                                  body={"messages": list(messages), "reason": reason}).result()

    def read(self, topic: str, *, from_: Optional[str] = None, partition: Optional[int] = None, offset: Optional[int] = None,
             offsets: Optional[Mapping[Any, int]] = None, since: Union[datetime, str, None] = None,
             limit: Optional[int] = None, wait: Optional[int] = None) -> Result:
        """Reads without joining a group. Carry on with ``offsets=result.data["next"]``."""
        query = {"from": from_, "partition": partition, "offset": offset, "since": _time(since), "limit": limit, "wait": wait,
                 "offsets": ",".join(f"{p}:{o}" for p, o in offsets.items()) if offsets else None}
        timeout = max_timeout(self._core.http.timeout.read or 30, wait) if wait else None
        return self._core.request("GET", self._path(f"/topics/{_q(topic)}/messages"), query=query, timeout=timeout).result()

    def verify(self, topic: str) -> Result:
        return self._core.request("GET", self._path(f"/topics/{_q(topic)}/verify")).result()

    def group(self, name: str, member: Optional[str] = None) -> ConsumerGroup:
        return ConsumerGroup(self._core, name, member)

    def list_groups(self) -> Result:
        return self._core.request("GET", self._path("/groups")).result()


# ---------------------------------------------------------------- Realtime


class RealtimeClient:
    """Live row changes, broadcast messages and presence."""

    def __init__(self, core: Core) -> None:
        self._core = core

    def listen(self, *, collections: Optional[Sequence[str]] = None, channels: Optional[Sequence[str]] = None,
               presence: Any = None, since: Optional[int] = None) -> Iterator[Dict[str, Any]]:
        """
        Yields events as they come: ``{"event": "ready" | "change" | "broadcast" | "presence", "data": ...}``. It blocks
        while it waits, so run it in its own thread. Stop by breaking out of the loop; the connection closes.
        """
        query = {"since": since, "collections": ",".join(collections) if collections else None,
                 "channels": ",".join(channels) if channels else None,
                 "presence": json.dumps(presence) if presence is not None else None}
        response = self._core.send("GET", self._core.project_path("/realtime"), query=query, headers={"Accept": "text/event-stream"},
                                   stream=True, timeout=httpx.Timeout(10.0, read=None))
        try:
            if not response.is_success:
                response.read()
                raise to_error(response.status_code, read_body(response), response.reason_phrase)
            name, data, eid = "message", [], None
            for line in response.iter_lines():
                if line == "":
                    if data:
                        raw = "\n".join(data)
                        try:
                            value = json.loads(raw)
                        except ValueError:
                            value = raw
                        if name != "cursor":
                            yield {"event": name, "data": value, "id": eid}
                    name, data, eid = "message", [], None
                elif line.startswith(":"):
                    continue
                else:
                    field, _, val = line.partition(":")
                    val = val[1:] if val.startswith(" ") else val
                    if field == "event":
                        name = val
                    elif field == "data":
                        data.append(val)
                    elif field == "id":
                        eid = val
        finally:
            response.close()

    def broadcast(self, channel: str, event: str, payload: Any = None) -> Result:
        """Sends a message to everyone in a channel."""
        return self._core.request("POST", self._core.project_path("/realtime/broadcast"),
                                  body={"channel": channel, "event": event, "payload": payload}).result()

    def presence(self, channel: str) -> Result:
        """Who is in a channel now."""
        return self._core.request("GET", self._core.project_path("/realtime/presence"), query={"channel": channel}).result()


# ---------------------------------------------------------------- Approvals, tables, keys


class ProposalsClient:
    """Changes held for approval. Approving and rejecting are for people and owner keys, not agents."""

    def __init__(self, core: Core) -> None:
        self._core = core

    def list(self, *, status: Optional[str] = None) -> Result:
        """Proposals. ``status``: pending, applied, rejected or conflict. Agents see only their own."""
        return self._core.request("GET", self._core.project_path("/proposals"), query={"status": status}).result()

    def approve(self, id: str, *, note: Optional[str] = None) -> Result:
        """Applies the change. ``data`` is ``{"proposal", "record"}``. A 409 means the row changed since."""
        return self._core.request("POST", self._core.project_path(f"/proposals/{_q(id)}/approve"), body={"note": note}).result()

    def reject(self, id: str, *, note: Optional[str] = None) -> Result:
        return self._core.request("POST", self._core.project_path(f"/proposals/{_q(id)}/reject"), body={"note": note}).result()

    def approve_many(self, ids: Sequence[str], *, note: Optional[str] = None) -> Result:
        """Approves several proposals, each on its own. ``data["results"]`` says how each went."""
        return self._core.request("POST", self._core.project_path("/proposals/approve"), body={"ids": list(ids), "note": note}).result()

    def reject_many(self, ids: Sequence[str], *, note: Optional[str] = None) -> Result:
        return self._core.request("POST", self._core.project_path("/proposals/reject"), body={"ids": list(ids), "note": note}).result()

    def comment(self, id: str, text: str) -> Result:
        """Adds a comment to a proposal, for the people deciding it."""
        return self._core.request("POST", self._core.project_path(f"/proposals/{_q(id)}/comments"), body={"text": text}).result()


class ChangeSetsClient:
    """
    Several changes that are approved, or rejected, together. A part of a set cannot be decided on its own: approving
    one part answers 409 ``part_of_change_set``.
    """

    def __init__(self, core: Core) -> None:
        self._core = core

    def submit(self, changes: Sequence[Mapping[str, Any]], *, reason: Optional[str] = None, dry_run: bool = False) -> Result:
        """Each change is ``{"collection", "operation", "id", "data", "baseVersion", "reason"}``."""
        body = {"reason": reason, "changes": list(changes), "dryRun": dry_run}
        return self._core.request("POST", self._core.project_path("/changesets"), body=body).result()

    def approve(self, id: str, *, note: Optional[str] = None) -> Result:
        return self._core.request("POST", self._core.project_path(f"/changesets/{_q(id)}/approve"), body={"note": note}).result()

    def reject(self, id: str, *, note: Optional[str] = None) -> Result:
        return self._core.request("POST", self._core.project_path(f"/changesets/{_q(id)}/reject"), body={"note": note}).result()


class AuditClient:
    """The audit log, undo, and what agents read. These need access to the audit log."""

    def __init__(self, core: Core) -> None:
        self._core = core

    def list(self, *, after: Optional[int] = None, limit: Optional[int] = None) -> Result:
        return self._core.request("GET", self._core.project_path("/audit"), query={"after": after, "limit": limit}).result()

    def verify(self) -> Result:
        return self._core.request("GET", self._core.project_path("/audit/verify")).result()

    def undo(self, seq: int, *, reason: Optional[str] = None) -> Result:
        """Undoes one change, by its place in the audit log. 202 when the undo waits for approval; 409 when the row changed since."""
        return self._core.request("POST", self._core.project_path(f"/audit/{int(seq)}/undo"), body={"reason": reason}).result()

    def undo_since(self, actor: str, since: Union[datetime, str], *, reason: Optional[str] = None) -> Result:
        """Undoes every change one key or person made since a time."""
        return self._core.request("POST", self._core.project_path("/undo"), body={"actor": actor, "since": _time(since), "reason": reason}).result()

    def access_log(self, *, actor: Optional[str] = None, collection: Optional[str] = None, limit: Optional[int] = None) -> Result:
        """What was read, by whom: newest first."""
        return self._core.request("GET", self._core.project_path("/access-log"), query={"actor": actor, "collection": collection, "limit": limit}).result()

    def agent_activity(self, *, days: Optional[int] = None) -> Result:
        """Each agent key's reads, changes and proposals over the last ``days`` (default 7)."""
        return self._core.request("GET", self._core.project_path("/agents/activity"), query={"days": days}).result()


class CollectionsClient:
    """Tables (project admins create them)."""

    def __init__(self, core: Core) -> None:
        self._core = core

    def list(self) -> Result:
        return self._core.request("GET", self._core.project_path("/collections")).result()

    def create(self, name: str, fields: Sequence[Mapping[str, Any]], *, description: Optional[str] = None) -> Result:
        body = {"name": name, "fields": list(fields), "description": description}
        return self._core.request("POST", self._core.project_path("/collections"), body=body).result()


class KeysClient:
    """Project keys (owner keys only)."""

    def __init__(self, core: Core) -> None:
        self._core = core

    def list(self) -> Result:
        return self._core.request("GET", self._core.project_path("/keys")).result()

    def create(self, name: str, kind: str = "agent", *, grants: Optional[List[Mapping[str, Any]]] = None, role: Optional[str] = None) -> Result:
        """Makes a key. ``data["secret"]`` is shown only here: keep it."""
        body = {"name": name, "kind": kind, "grants": grants, "role": role}
        return self._core.request("POST", self._core.project_path("/keys"), body=body).result()

    def revoke(self, id: str) -> Result:
        return self._core.request("DELETE", self._core.project_path(f"/keys/{_q(id)}")).result()

    def update(self, id: str, **changes: Any) -> Result:
        """Changes a key: ``name``, ``grants``, ``expiresAt``, ``noExpiry``, ``writesPerDay`` or ``noBudget``."""
        return self._core.request("PATCH", self._core.project_path(f"/keys/{_q(id)}"), body=changes).result()

    def rotate(self, id: str, *, grace_minutes: int = 0) -> Result:
        """A new secret for the key. The old one stops working after ``grace_minutes``."""
        return self._core.request("POST", self._core.project_path(f"/keys/{_q(id)}/rotate"), body={"graceMinutes": grace_minutes}).result()

    def pause(self, id: str, *, reason: Optional[str] = None) -> Result:
        """Stops a key at once. Its requests answer 403 ``key_paused`` until it is resumed."""
        return self._core.request("POST", self._core.project_path(f"/keys/{_q(id)}/pause"), body={"reason": reason}).result()

    def resume(self, id: str) -> Result:
        return self._core.request("POST", self._core.project_path(f"/keys/{_q(id)}/resume")).result()


__all__ = [
    "AnchorbaseError", "BucketClient", "StorageClient", "FunctionsClient", "JobsClient", "ConsumerGroup", "StreamsClient",
    "RealtimeClient", "ProposalsClient", "ChangeSetsClient", "AuditClient", "CollectionsClient", "KeysClient",
]
