"""Reading and writing one table."""

from __future__ import annotations

import re
from typing import Any, Dict, List, Mapping, Optional, Sequence, Tuple, Union

from ._core import AnchorbaseError, Core, Result
from urllib.parse import quote

Value = Union[str, int, float, bool, None]


def _plain(v: Value) -> str:
    if v is None:
        return "null"
    if isinstance(v, bool):
        return "true" if v else "false"
    return str(v)


def _list_value(v: Value) -> str:
    s = _plain(v)
    return '"' + s.replace('"', '\\"') + '"' if re.search(r'[,()"\s]', s) else s


class QueryBuilder:
    """
    Reads and writes one table. Chain filters, then call ``execute()``::

        result = client.table("customers").select("name,credit").gte("credit", 1000).order("credit", desc=True).limit(10).execute()
    """

    def __init__(self, core: Core, table: str) -> None:
        self._core = core
        self.table = table
        self._params: List[Tuple[str, str]] = []
        self._orders: List[str] = []
        self._mode = "select"
        self._columns: Optional[str] = None
        self._count = False
        self._single: Optional[str] = None
        self._payload: Any = None
        self._options: Dict[str, Any] = {}
        self._limit: Optional[int] = None
        self._offset: Optional[int] = None
        self._dry_run = False
        self._previews: List[dict] = []

    # ------------------------------------------------------------ Reading

    def select(self, columns: str = "*", *, count: Optional[str] = None) -> "QueryBuilder":
        """Which fields of ``data`` to return (``"name,credit"``). ``count="exact"`` also counts every matching row."""
        self._columns = columns
        if count == "exact":
            self._count = True
        return self

    def filter(self, column: str, operator: str, value: Union[Value, Sequence[Value]]) -> "QueryBuilder":
        """Any operator by name: ``.filter("credit", "gte", 10)``."""
        self._params.append((column, f"{operator}.{self._format(operator, value)}"))
        return self

    def eq(self, column: str, value: Value) -> "QueryBuilder":
        return self.filter(column, "eq", value)

    def neq(self, column: str, value: Value) -> "QueryBuilder":
        return self.filter(column, "neq", value)

    def gt(self, column: str, value: Value) -> "QueryBuilder":
        return self.filter(column, "gt", value)

    def gte(self, column: str, value: Value) -> "QueryBuilder":
        return self.filter(column, "gte", value)

    def lt(self, column: str, value: Value) -> "QueryBuilder":
        return self.filter(column, "lt", value)

    def lte(self, column: str, value: Value) -> "QueryBuilder":
        return self.filter(column, "lte", value)

    def like(self, column: str, pattern: str) -> "QueryBuilder":
        """``*`` or ``%`` match any run of characters."""
        return self.filter(column, "like", pattern)

    def ilike(self, column: str, pattern: str) -> "QueryBuilder":
        """Like ``like``, ignoring case."""
        return self.filter(column, "ilike", pattern)

    def in_(self, column: str, values: Sequence[Value]) -> "QueryBuilder":
        return self.filter(column, "in", list(values))

    def is_(self, column: str, value: Union[None, bool, str]) -> "QueryBuilder":
        """``None``, ``"not_null"``, ``True`` or ``False``."""
        return self.filter(column, "is", value)

    def not_(self, column: str, operator: str, value: Union[Value, Sequence[Value]]) -> "QueryBuilder":
        """The opposite of a filter: ``.not_("status", "eq", "closed")``."""
        self._params.append((column, f"not.{operator}.{self._format(operator, value)}"))
        return self

    def match(self, values: Mapping[str, Value]) -> "QueryBuilder":
        """Equals, for each item."""
        for k, v in values.items():
            self.eq(k, v)
        return self

    def or_(self, conditions: str) -> "QueryBuilder":
        """Either condition: ``.or_("status.eq.active,credit.gt.1000")``."""
        self._params.append(("or", f"({conditions})"))
        return self

    def and_(self, conditions: str) -> "QueryBuilder":
        self._params.append(("and", f"({conditions})"))
        return self

    def order(self, column: str, *, desc: bool = False, nulls_first: Optional[bool] = None) -> "QueryBuilder":
        """Sort by a field. Call again to sort by more fields."""
        part = f"{column}.{'desc' if desc else 'asc'}"
        if nulls_first is not None:
            part += ".nullsfirst" if nulls_first else ".nullslast"
        self._orders.append(part)
        return self

    def limit(self, count: int) -> "QueryBuilder":
        self._limit = count
        return self

    def offset(self, count: int) -> "QueryBuilder":
        self._offset = count
        return self

    def range(self, start: int, end: int) -> "QueryBuilder":
        """Rows ``start`` to ``end``, counting from 0, both included."""
        self._offset = start
        self._limit = end - start + 1
        return self

    def single(self) -> "QueryBuilder":
        """Exactly one row: ``data`` is that row, and no row or several rows is an error."""
        self._single = "single"
        return self

    def maybe_single(self) -> "QueryBuilder":
        """At most one row: ``data`` is the row or None."""
        self._single = "maybe"
        return self

    def get(self, id: str, *, as_of: Optional[int] = None) -> Result:
        """One row by id. ``as_of`` gives the row as it was at that point in the audit log."""
        return self._core.request("GET", f"{self._records()}/{quote(id, safe='')}", query={"asOf": as_of}).result()

    def history(self, id: str) -> Result:
        """Every change to a row."""
        return self._core.request("GET", f"{self._records()}/{quote(id, safe='')}/history").result()

    # ------------------------------------------------------------ Writing

    def insert(self, values: Union[Mapping[str, Any], Sequence[Mapping[str, Any]]], *, id: Optional[str] = None,
               reason: Optional[str] = None) -> "QueryBuilder":
        """Adds one row, or several. ``data`` is the list of rows written; a held change comes back in ``proposal``."""
        self._mode, self._payload, self._options = "insert", values, {"id": id, "reason": reason}
        return self

    def update(self, values: Mapping[str, Any], *, base_version: Optional[int] = None, reason: Optional[str] = None) -> "QueryBuilder":
        """
        Changes the rows the filters pick. With ``.eq("id", ...)`` it changes that row. With other filters it reads the
        matching rows first and changes each at the version it read. A ``None`` value removes the field.
        """
        self._mode, self._payload, self._options = "update", values, {"base_version": base_version, "reason": reason}
        return self

    def upsert(self, values: Mapping[str, Any], *, id: Optional[str] = None, base_version: Optional[int] = None,
               reason: Optional[str] = None) -> "QueryBuilder":
        """Changes the row with this id, or adds it if there is none."""
        self._mode, self._payload = "upsert", values
        self._options = {"id": id, "base_version": base_version, "reason": reason}
        return self

    def delete(self, *, base_version: Optional[int] = None, reason: Optional[str] = None) -> "QueryBuilder":
        """Deletes the rows the filters pick, as ``update`` does."""
        self._mode, self._options = "delete", {"base_version": base_version, "reason": reason}
        return self

    def dry_run(self) -> "QueryBuilder":
        """Makes a write a dry run: the server says what would happen (``previews``) and saves nothing."""
        self._dry_run = True
        return self

    # ------------------------------------------------------------ Running

    def execute(self) -> Result:
        """Runs the query."""
        try:
            if self._mode == "select":
                return self._run_select()
            if self._mode == "insert":
                return self._run_insert()
            if self._mode == "upsert":
                return self._run_upsert()
            return self._run_change()
        except AnchorbaseError as e:
            return self._finish([], [], e, e.status)

    def _format(self, operator: str, value: Any) -> str:
        if operator == "in":
            items = list(value) if isinstance(value, (list, tuple)) else [value]
            return "(" + ",".join(_list_value(v) for v in items) + ")"
        if isinstance(value, (list, tuple)):
            raise AnchorbaseError("invalid", f"'{operator}' takes one value, not a list.", 0)
        return _plain(value)

    def _records(self) -> str:
        return self._core.project_path(f"/collections/{quote(self.table, safe='')}/records")

    def _query(self) -> List[Tuple[str, str]]:
        q = list(self._params)
        if self._columns and self._columns != "*":
            q.append(("select", re.sub(r"\s+", "", self._columns)))
        if self._orders:
            q.append(("order", ",".join(self._orders)))
        if self._limit is not None:
            q.append(("limit", str(self._limit)))
        if self._offset is not None:
            q.append(("offset", str(self._offset)))
        return q

    def _id_filter(self) -> Optional[str]:
        if len(self._params) != 1:
            return None
        k, v = self._params[0]
        return v[3:] if k == "id" and v.startswith("eq.") else None

    def _finish(self, rows: List[dict], proposals: List[dict], error: Optional[AnchorbaseError], status: int,
                count: Optional[int] = None) -> Result:
        first = proposals[0] if proposals else None
        if error is not None:
            return Result(data=None if self._single else rows, error=error, status=status, count=count, proposal=first, proposals=proposals, previews=self._previews)
        if self._single:
            if len(rows) > 1 or (not rows and self._single == "single" and not proposals and not self._previews):
                err = AnchorbaseError("not_single", f"Expected one row, got {len(rows) or 'none'}.", 406)
                return Result(data=None, error=err, status=406, count=count, proposal=first, proposals=proposals, previews=self._previews)
            return Result(data=rows[0] if rows else None, status=status, count=count, proposal=first, proposals=proposals, previews=self._previews)
        return Result(data=rows, status=status, count=count, proposal=first, proposals=proposals, previews=self._previews)

    def _run_select(self) -> Result:
        q = self._query()
        if self._single and self._limit is None:
            q.append(("limit", "2"))
        r = self._core.request("GET", self._records(), query=q, headers={"Prefer": "count=exact"} if self._count else None)
        count = None
        content_range = r.headers.get("content-range") if r.headers is not None else None
        if content_range:
            total = content_range.split("/")[-1]
            count = int(total) if total.isdigit() else None
        if r.error:
            return self._finish([], [], r.error, r.status, count)
        return self._finish(r.data or [], [], None, r.status, count)

    def _write(self, method: str, path: str, body: Any, query: Any, rows: List[dict], proposals: List[dict]) -> Tuple[Optional[AnchorbaseError], int]:
        if self._dry_run:
            query = dict(query or {}, dryRun="true")
        r = self._core.request(method, path, body=body, query=query)
        if r.error:
            return r.error, r.status
        if isinstance(r.data, dict) and r.data.get("status") == "dry_run":
            self._previews.append(r.data)
        elif r.status == 202:
            p = (r.data or {}).get("proposal")
            if isinstance(p, dict):
                proposals.append(p)
        elif r.data:
            rows.append(r.data)
        return None, r.status

    def _run_insert(self) -> Result:
        base = self._records()
        many = isinstance(self._payload, (list, tuple))
        if many and self._options.get("id"):
            raise AnchorbaseError("invalid", "An id is for one row, not a list.", 0)
        items = list(self._payload) if many else [self._payload]
        rows: List[dict] = []
        proposals: List[dict] = []
        status = 201
        for item in items:
            body = {"data": item, "reason": self._options.get("reason")}
            if self._options.get("id"):
                body["id"] = self._options["id"]
            err, status = self._write("POST", base, body, None, rows, proposals)
            if err:
                return self._finish(rows, proposals, err, status)
        return self._finish(rows, proposals, None, 202 if proposals else status)

    def _run_change(self) -> Result:
        if not self._params:
            raise AnchorbaseError("invalid", f"{self._mode} needs a filter, such as .eq(\"id\", ...), so it cannot change every row by accident.", 0)
        base = self._records()
        one = self._id_filter()
        base_version = self._options.get("base_version")
        if one is not None:
            targets = [(one, base_version)]
        else:
            read = self._core.request("GET", base, query=self._query())
            if read.error:
                return self._finish([], [], read.error, read.status)
            targets = [(row["id"], base_version if base_version is not None else row["version"]) for row in read.data or []]
        rows: List[dict] = []
        proposals: List[dict] = []
        status = 200
        reason = self._options.get("reason")
        for rid, version in targets:
            path = f"{base}/{quote(rid, safe='')}"
            if self._mode == "update":
                err, status = self._write("PATCH", path, {"data": self._payload, "baseVersion": version, "reason": reason}, None, rows, proposals)
            else:
                err, status = self._write("DELETE", path, None, {"baseVersion": version, "reason": reason}, rows, proposals)
            if err:
                return self._finish(rows, proposals, err, status)
        return self._finish(rows, proposals, None, 202 if proposals else status)

    def _run_upsert(self) -> Result:
        rid = self._options.get("id") or self._id_filter()
        if not rid:
            raise AnchorbaseError("invalid", "upsert needs the row's id: upsert(values, id=...) or .eq(\"id\", ...).", 0)
        base = self._records()
        rows: List[dict] = []
        proposals: List[dict] = []
        reason = self._options.get("reason")
        err, status = self._write("PATCH", f"{base}/{quote(rid, safe='')}",
                                  {"data": self._payload, "baseVersion": self._options.get("base_version"), "reason": reason}, None, rows, proposals)
        if err is not None and err.status == 404:
            err, status = self._write("POST", base, {"id": rid, "data": self._payload, "reason": reason}, None, rows, proposals)
        return self._finish(rows, proposals, err, status)
