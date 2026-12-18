"""Shapes the server sends, and the plumbing every part of the client shares."""

from __future__ import annotations

import json
import re
from dataclasses import dataclass, field
from typing import Any, Callable, Iterable, List, Mapping, Optional, Sequence, Tuple, Union
from urllib.parse import quote

import httpx

Query = Union[Mapping[str, Any], Sequence[Tuple[str, str]], None]


class AnchorbaseError(Exception):
    """What went wrong. ``code`` is the server's error code, such as ``conflict``, ``invalid``, ``forbidden`` or ``not_found``."""

    def __init__(self, code: str, message: str, status: int, *, errors: Optional[List[str]] = None,
                 current: Optional[dict] = None, body: Any = None) -> None:
        super().__init__(message)
        self.code = code
        self.message = message
        self.status = status
        #: For a 422: each problem with the values sent.
        self.errors = errors
        #: For a 409: the row as it is now.
        self.current = current
        #: The whole error body, as sent.
        self.body = body

    def __repr__(self) -> str:
        return f"AnchorbaseError(code={self.code!r}, status={self.status}, message={self.message!r})"


@dataclass
class Result:
    """Every call answers with this. It does not raise for HTTP errors: check ``error``, or call ``raise_for_error()``."""

    data: Any = None
    error: Optional[AnchorbaseError] = None
    #: The HTTP status. 202 means the change waits for approval; 0 means the request did not reach the server.
    status: int = 0
    #: With ``select(count="exact")``: how many rows match, before limit and offset.
    count: Optional[int] = None
    #: The first change held for approval, if any.
    proposal: Optional[dict] = None
    #: Every change held for approval, when a write touched several rows.
    proposals: List[dict] = field(default_factory=list)
    #: With ``dry_run()``: what each write would do. Nothing was saved.
    previews: List[dict] = field(default_factory=list)

    def raise_for_error(self) -> "Result":
        """Raises the error, if there is one. Returns the result otherwise, so you can chain it."""
        if self.error is not None:
            raise self.error
        return self


def to_error(status: int, body: Any, fallback: Optional[str] = None) -> AnchorbaseError:
    """Turns an error body into an AnchorbaseError."""
    b = body if isinstance(body, dict) else {}
    code = b.get("error") if isinstance(b.get("error"), str) else ("network_error" if status == 0 else f"http_{status}")
    errors = [str(e) for e in b["errors"]] if isinstance(b.get("errors"), list) else None
    if isinstance(b.get("message"), str):
        message = b["message"]
    elif errors:
        message = " ".join(errors)
    elif isinstance(body, str) and body:
        message = body
    else:
        message = fallback or f"The server answered {status}."
    return AnchorbaseError(code, message, status, errors=errors, current=b.get("current"), body=body)


def encode_path(path: str) -> str:
    """Encodes each part of a file path, keeping the slashes."""
    return "/".join(quote(part, safe="") for part in path.lstrip("/").split("/"))


def read_body(response: httpx.Response) -> Any:
    """JSON when the server says JSON (or it parses), text otherwise, None when empty."""
    if not response.content:
        return None
    if "json" in response.headers.get("content-type", ""):
        try:
            return response.json()
        except ValueError:
            return response.text
    return response.text


@dataclass
class Raw:
    data: Any
    error: Optional[AnchorbaseError]
    status: int
    headers: Optional[httpx.Headers] = None

    def result(self) -> Result:
        return Result(data=self.data, error=self.error, status=self.status)


class Core:
    """Sends requests to one Anchorbase server for one project, with the right key or user token."""

    def __init__(self, url: str, key: str, project_id: Optional[str] = None, *, http: Optional[httpx.Client] = None,
                 timeout: float = 30.0, headers: Optional[Mapping[str, str]] = None) -> None:
        trimmed = url.rstrip("/")
        m = re.match(r"^(.*?)/v1/projects/([^/]+)$", trimmed)
        self.url = m.group(1) if m else trimmed
        self.key = key
        self._project_id = project_id or (m.group(2) if m else None)
        self._owns_http = http is None
        self.http = http or httpx.Client(timeout=timeout)
        self.headers = dict(headers or {})
        #: Set by the auth client: gives the signed-in user's access token, refreshing it first if needed.
        self.user_token: Optional[Callable[[], Optional[str]]] = None

    def close(self) -> None:
        if self._owns_http:
            self.http.close()

    @property
    def project_id(self) -> Optional[str]:
        return self._project_id

    def project(self) -> str:
        """The project id: given, read from the URL, or looked up once from a project key with GET /v1/me."""
        if self._project_id:
            return self._project_id
        if not self.key.startswith("ab_"):
            raise AnchorbaseError("project_unknown", "Give the project id: create_client(url, key, project_id=...) or a URL ending in /v1/projects/<id>.", 0)
        r = self.request("GET", "/v1/me", auth="key")
        project = (r.data or {}).get("project") if isinstance(r.data, dict) else None
        if not project:
            raise r.error or AnchorbaseError("project_unknown", "This key does not belong to a project. Pass project_id.", r.status)
        self._project_id = project["id"]
        return self._project_id

    def project_path(self, rest: str = "") -> str:
        return f"/v1/projects/{quote(self.project(), safe='')}{rest}"

    def bearer(self, auth: str = "user") -> Optional[str]:
        if auth == "none":
            return None
        if auth != "key" and self.user_token is not None:
            token = self.user_token()
            if token:
                return token
        return self.key or None

    def build_url(self, path: str, query: Query = None) -> str:
        url = path if path.startswith(("http://", "https://")) else self.url + path
        pairs = _pairs(query)
        if pairs:
            url += ("&" if "?" in url else "?") + "&".join(f"{quote(k, safe='')}={quote(v, safe='')}" for k, v in pairs)
        return url

    def send(self, method: str, path: str, *, query: Query = None, headers: Optional[Mapping[str, str]] = None,
             content: Any = None, auth: str = "user", stream: bool = False, timeout: Any = None) -> httpx.Response:
        h = dict(self.headers)
        h.update(headers or {})
        token = self.bearer(auth)
        if token and not any(k.lower() == "authorization" for k in h):
            h["Authorization"] = f"Bearer {token}"
        request = self.http.build_request(method, self.build_url(path, query), headers=h, content=content,
                                          timeout=timeout if timeout is not None else self.http.timeout)
        return self.http.send(request, stream=stream)

    def request(self, method: str, path: str, *, body: Any = None, raw_body: Any = None, query: Query = None,
                headers: Optional[Mapping[str, str]] = None, auth: str = "user", binary: bool = False,
                timeout: Any = None) -> Raw:
        """One request. Never raises for HTTP or network errors: they come back in ``error``."""
        h = {"Accept": "application/json"}
        h.update(headers or {})
        content = None
        if raw_body is not None:
            content = raw_body
        elif body is not None:
            content = json.dumps(body, default=_json_default)
            h.setdefault("Content-Type", "application/json")
        try:
            response = self.send(method, path, query=query, headers=h, content=content, auth=auth, timeout=timeout)
        except AnchorbaseError as e:
            return Raw(None, e, e.status)
        except httpx.HTTPError as e:
            return Raw(None, AnchorbaseError("network_error", str(e) or type(e).__name__, 0), 0)
        if binary and response.is_success:
            return Raw(response.content, None, response.status_code, response.headers)
        parsed = read_body(response)
        if not response.is_success:
            return Raw(None, to_error(response.status_code, parsed, response.reason_phrase), response.status_code, response.headers)
        return Raw(parsed, None, response.status_code, response.headers)


def _pairs(query: Query) -> List[Tuple[str, str]]:
    if not query:
        return []
    items: Iterable[Tuple[str, Any]] = query.items() if isinstance(query, Mapping) else query
    out = []
    for k, v in items:
        if v is None:
            continue
        if isinstance(v, bool):
            v = "true" if v else "false"
        out.append((k, str(v)))
    return out


def _json_default(o: Any) -> Any:
    if hasattr(o, "isoformat"):
        return o.isoformat()
    raise TypeError(f"Cannot send {type(o).__name__} as JSON.")


def strip(raw: Raw) -> Result:
    return raw.result()

