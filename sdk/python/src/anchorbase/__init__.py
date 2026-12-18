"""
The Python client for Anchorbase.

    from anchorbase import create_client

    client = create_client("http://localhost:5310", "ab_...")
    result = client.table("customers").select().eq("status", "active").execute()
"""

from __future__ import annotations

from typing import Any, Mapping, Optional

import httpx

from ._core import AnchorbaseError, Core, Result
from .auth import AuthClient, Session
from .query import QueryBuilder
from .services import (
    AuditClient,
    BucketClient,
    ChangeSetsClient,
    CollectionsClient,
    ConsumerGroup,
    FunctionsClient,
    JobsClient,
    KeysClient,
    ProposalsClient,
    RealtimeClient,
    StorageClient,
    StreamsClient,
)

__version__ = "0.1.0"


class Client:
    """A client for one Anchorbase project. Make one with ``create_client``. Use it in a ``with`` block, or call ``close()``."""

    def __init__(self, url: str, key: str, project_id: Optional[str] = None, *, http_client: Optional[httpx.Client] = None,
                 timeout: float = 30.0, headers: Optional[Mapping[str, str]] = None, auto_refresh: bool = True) -> None:
        self.core = Core(url, key, project_id, http=http_client, timeout=timeout, headers=headers)
        self.auth = AuthClient(self.core, auto_refresh=auto_refresh)
        self.storage = StorageClient(self.core)
        self.functions = FunctionsClient(self.core)
        self.jobs = JobsClient(self.core)
        self.streams = StreamsClient(self.core)
        self.realtime = RealtimeClient(self.core)
        self.proposals = ProposalsClient(self.core)
        self.collections = CollectionsClient(self.core)
        self.keys = KeysClient(self.core)
        self.change_sets = ChangeSetsClient(self.core)
        self.audit = AuditClient(self.core)

    def table(self, name: str) -> QueryBuilder:
        """Reads and writes one table."""
        return QueryBuilder(self.core, name)

    from_ = table

    def graphql(self, query: str, variables: Optional[Mapping[str, Any]] = None, *, operation_name: Optional[str] = None) -> Result:
        """Runs a GraphQL query or mutation. ``data`` is the query's data; GraphQL errors come back in ``error``."""
        r = self.core.request("POST", self.core.project_path("/graphql"),
                              body={"query": query, "variables": dict(variables or {}), "operationName": operation_name})
        if r.error:
            return r.result()
        body = r.data or {}
        errors = body.get("errors") or []
        error = AnchorbaseError("graphql", " ".join(e.get("message", "") for e in errors), r.status, body=body) if errors else None
        return Result(data=body.get("data"), error=error, status=r.status)

    def request(self, method: str, path: str, **options: Any) -> Result:
        """Any other call under ``/v1/projects/{project}``: ``client.request("GET", "/audit/verify")``."""
        return self.core.request(method, self.core.project_path(path), **options).result()

    @property
    def project_id(self) -> str:
        """The project id (looked up from the key the first time if it was not given)."""
        return self.core.project()

    def close(self) -> None:
        self.core.close()

    def __enter__(self) -> "Client":
        return self

    def __exit__(self, *exc: Any) -> None:
        self.close()


def create_client(url: str, key: str, project_id: Optional[str] = None, **options: Any) -> Client:
    """
    A client for one project. With a project key (``ab_...``) the project is found from the key. With a publishable key
    (``pk_...``) give the project: ``project_id=`` or a URL ending in ``/v1/projects/<id>``.
    """
    return Client(url, key, project_id, **options)


def create_project(url: str, admin_key: str, name: str, *, http_client: Optional[httpx.Client] = None) -> Result:
    """Makes a project with the platform admin key. ``data["ownerKey"]["secret"]`` is shown only here."""
    core = Core(url, admin_key, "-", http=http_client)
    try:
        return core.request("POST", "/v1/projects", body={"name": name}).result()
    finally:
        core.close()


__all__ = [
    "AnchorbaseError", "AuditClient", "AuthClient", "BucketClient", "ChangeSetsClient", "Client", "CollectionsClient", "ConsumerGroup", "FunctionsClient",
    "JobsClient", "KeysClient", "ProposalsClient", "QueryBuilder", "RealtimeClient", "Result", "Session", "StorageClient",
    "StreamsClient", "create_client", "create_project",
]
