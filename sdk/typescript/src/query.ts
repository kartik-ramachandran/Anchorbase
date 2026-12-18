import { AnchorbaseError, Core, Proposal, Result, Row } from "./core.js";
import type { Preview } from "./governance.js";

/** What a table read or write answers. */
export interface QueryResult<R> extends Result<R> {
  /** With `select(..., { count: "exact" })`: how many rows match, before limit and offset. */
  count: number | null;
  /** The first change held for approval, if any (status 202). */
  proposal: Proposal | null;
  /** Every change held for approval, when a write touched several rows. */
  proposals: Proposal[];
  /** With `dryRun()`: what each write would do. Nothing was saved. */
  previews: Preview[];
}

export interface WriteOptions {
  /** Why: shown to the person who approves it, and kept in the audit log. */
  reason?: string;
}

export interface InsertOptions extends WriteOptions {
  /** The new row's id. Without one the server makes one. Only for a single row. */
  id?: string;
}

export interface UpdateOptions extends WriteOptions {
  /** The version you read. If the row has changed since, the write fails with a 409 and `error.current`. */
  baseVersion?: number;
}

export interface UpsertOptions extends UpdateOptions {
  /** The row's id. Or use `.eq("id", ...)`. */
  id?: string;
}

type Value = string | number | boolean | null;
type Mode = "select" | "insert" | "update" | "upsert" | "delete";

/** Quotes a value for a PostgREST list when it holds a comma, a bracket, a quote or a space. */
function listValue(v: Value): string {
  const s = v === null ? "null" : String(v);
  return /[,()"\s]/.test(s) ? `"${s.replace(/"/g, '\\"')}"` : s;
}

function plain(v: Value): string {
  return v === null ? "null" : String(v);
}

/**
 * Reads and writes one table. Chain filters, then `await` it.
 *
 * ```ts
 * const { data, error } = await client.from("customers").select("name,credit").gte("credit", 1000).order("credit", { ascending: false }).limit(10);
 * ```
 */
export class QueryBuilder<T = Record<string, unknown>, R = Row<T>[]> implements PromiseLike<QueryResult<R>> {
  private readonly params: [string, string][] = [];
  private readonly orders: string[] = [];
  private mode: Mode = "select";
  private columns: string | undefined;
  private countExact = false;
  private singleMode: "single" | "maybe" | null = null;
  private payload: unknown;
  private writeOptions: InsertOptions & UpsertOptions = {};
  private limitValue: number | undefined;
  private dryRunFlag = false;
  private readonly previewList: Preview[] = [];
  private offsetValue: number | undefined;

  constructor(private readonly core: Core, readonly table: string) {}

  // ---------------------------------------------------------------- Reading

  /** Which fields of `data` to return (`"name,credit"`). `count: "exact"` also counts every matching row. */
  select(columns = "*", options: { count?: "exact" } = {}): this {
    this.columns = columns;
    if (options.count === "exact") this.countExact = true;
    return this;
  }

  eq(column: string, value: Value): this { return this.filter(column, "eq", value); }
  neq(column: string, value: Value): this { return this.filter(column, "neq", value); }
  gt(column: string, value: Value): this { return this.filter(column, "gt", value); }
  gte(column: string, value: Value): this { return this.filter(column, "gte", value); }
  lt(column: string, value: Value): this { return this.filter(column, "lt", value); }
  lte(column: string, value: Value): this { return this.filter(column, "lte", value); }
  /** `*` or `%` match any run of characters. */
  like(column: string, pattern: string): this { return this.filter(column, "like", pattern); }
  /** Like `like`, ignoring case. */
  ilike(column: string, pattern: string): this { return this.filter(column, "ilike", pattern); }
  in(column: string, values: Value[]): this { return this.filter(column, "in", values); }
  /** `null`, `"not_null"`, `true` or `false`. */
  is(column: string, value: null | boolean | "not_null"): this { return this.filter(column, "is", value); }

  /** The opposite of a filter: `.not("status", "eq", "closed")`, `.not("id", "in", ["a", "b"])`. */
  not(column: string, operator: string, value: Value | Value[]): this {
    this.params.push([column, `not.${operator}.${this.format(operator, value)}`]);
    return this;
  }

  /** Any operator by name: `.filter("credit", "gte", 10)`. */
  filter(column: string, operator: string, value: Value | Value[]): this {
    this.params.push([column, `${operator}.${this.format(operator, value)}`]);
    return this;
  }

  /** Equals, for each field of the object. */
  match(values: Record<string, Value>): this {
    for (const [k, v] of Object.entries(values)) this.eq(k, v);
    return this;
  }

  /** Either condition: `.or("status.eq.active,credit.gt.1000")`. */
  or(conditions: string): this {
    this.params.push(["or", `(${conditions})`]);
    return this;
  }

  /** Both conditions, as one group: `.and("credit.gte.10,credit.lte.20")`. */
  and(conditions: string): this {
    this.params.push(["and", `(${conditions})`]);
    return this;
  }

  /** Sort by a field. Call again to sort by more fields. */
  order(column: string, options: { ascending?: boolean; nullsFirst?: boolean } = {}): this {
    let part = `${column}.${options.ascending === false ? "desc" : "asc"}`;
    if (options.nullsFirst !== undefined) part += options.nullsFirst ? ".nullsfirst" : ".nullslast";
    this.orders.push(part);
    return this;
  }

  limit(count: number): this {
    this.limitValue = count;
    return this;
  }

  offset(count: number): this {
    this.offsetValue = count;
    return this;
  }

  /** Rows `from` to `to`, counting from 0, both included. */
  range(from: number, to: number): this {
    this.offsetValue = from;
    this.limitValue = to - from + 1;
    return this;
  }

  /** Exactly one row: `data` is that row, and no row or several rows is an error. */
  single(): QueryBuilder<T, Row<T>> {
    this.singleMode = "single";
    return this as unknown as QueryBuilder<T, Row<T>>;
  }

  /** At most one row: `data` is the row or null. */
  maybeSingle(): QueryBuilder<T, Row<T> | null> {
    this.singleMode = "maybe";
    return this as unknown as QueryBuilder<T, Row<T> | null>;
  }

  /** One row by id. `asOf` gives the row as it was at that point in the audit log. */
  async get(id: string, options: { asOf?: number } = {}): Promise<Result<Row<T>>> {
    const path = await this.core.projectPath(`/collections/${encodeURIComponent(this.table)}/records/${encodeURIComponent(id)}`);
    const r = await this.core.request<Row<T>>("GET", path, { query: { asOf: options.asOf } });
    return { data: r.data, error: r.error, status: r.status };
  }

  /** Every change to a row, oldest first. */
  async history(id: string): Promise<Result<unknown[]>> {
    const path = await this.core.projectPath(`/collections/${encodeURIComponent(this.table)}/records/${encodeURIComponent(id)}/history`);
    const r = await this.core.request<unknown[]>("GET", path);
    return { data: r.data, error: r.error, status: r.status };
  }

  // ---------------------------------------------------------------- Writing

  /** Adds one row, or several. `data` is the list of rows written; a change held for approval comes back in `proposal`. */
  insert(values: Partial<T> | Partial<T>[], options: InsertOptions = {}): this {
    this.mode = "insert";
    this.payload = values;
    this.writeOptions = options;
    return this;
  }

  /**
   * Changes the rows the filters pick. With `.eq("id", ...)` it changes that row. With other filters it reads the
   * matching rows first and changes each at the version it read, so nothing changed in between is overwritten.
   * A `null` value removes the field.
   */
  update(values: Partial<T> | Record<string, unknown>, options: UpdateOptions = {}): this {
    this.mode = "update";
    this.payload = values;
    this.writeOptions = options;
    return this;
  }

  /** Changes the row with this id, or adds it if there is none. */
  upsert(values: Partial<T>, options: UpsertOptions = {}): this {
    this.mode = "upsert";
    this.payload = values;
    this.writeOptions = options;
    return this;
  }

  /** Deletes the rows the filters pick, as `update` does. */
  delete(options: UpdateOptions = {}): this {
    this.mode = "delete";
    this.writeOptions = options;
    return this;
  }

  /** Makes a write a dry run: the server says what would happen (`previews`) and saves nothing. */
  dryRun(): this {
    this.dryRunFlag = true;
    return this;
  }

  // ---------------------------------------------------------------- Running

  then<A = QueryResult<R>, B = never>(
    onfulfilled?: ((value: QueryResult<R>) => A | PromiseLike<A>) | null,
    onrejected?: ((reason: unknown) => B | PromiseLike<B>) | null,
  ): PromiseLike<A | B> {
    return this.execute().then(onfulfilled, onrejected);
  }

  /** Runs the query. `await builder` does the same. */
  async execute(): Promise<QueryResult<R>> {
    try {
      switch (this.mode) {
        case "select": return await this.runSelect();
        case "insert": return await this.runInsert();
        case "update":
        case "delete": return await this.runChange(this.mode);
        case "upsert": return await this.runUpsert();
      }
    } catch (e) {
      const err = e instanceof AnchorbaseError ? e : new AnchorbaseError("client_error", e instanceof Error ? e.message : String(e), 0);
      return this.finish([], [], err, err.status, null);
    }
  }

  private format(operator: string, value: Value | Value[]): string {
    if (operator === "in") {
      const list = Array.isArray(value) ? value : [value];
      return `(${list.map(listValue).join(",")})`;
    }
    if (Array.isArray(value)) throw new AnchorbaseError("invalid", `'${operator}' takes one value, not a list.`, 0);
    return plain(value);
  }

  private recordsPath(): Promise<string> {
    return this.core.projectPath(`/collections/${encodeURIComponent(this.table)}/records`);
  }

  private query(withPaging: boolean): [string, string][] {
    const q: [string, string][] = [...this.params];
    if (this.columns && this.columns !== "*") q.push(["select", this.columns.replace(/\s+/g, "")]);
    if (this.orders.length) q.push(["order", this.orders.join(",")]);
    if (withPaging && this.limitValue !== undefined) q.push(["limit", String(this.limitValue)]);
    if (withPaging && this.offsetValue !== undefined) q.push(["offset", String(this.offsetValue)]);
    return q;
  }

  /** The id when the only filter is `id=eq.<id>`. */
  private idFilter(): string | undefined {
    if (this.params.length !== 1) return undefined;
    const [k, v] = this.params[0];
    return k === "id" && v.startsWith("eq.") ? v.slice(3) : undefined;
  }

  private finish(rows: Row<T>[], proposals: Proposal[], error: AnchorbaseError | null, status: number, count: number | null): QueryResult<R> {
    let data: unknown = rows;
    if (!error && this.singleMode) {
      if (rows.length > 1 || (rows.length === 0 && this.singleMode === "single" && proposals.length === 0 && this.previewList.length === 0)) {
        const err = new AnchorbaseError("not_single", rows.length ? `Expected one row, got ${rows.length}.` : "Expected one row, got none.", 406);
        return { data: null, error: err, status: 406, count, proposal: proposals[0] ?? null, proposals, previews: this.previewList };
      }
      data = rows[0] ?? null;
    }
    return { data: error ? (this.singleMode ? null : (rows as unknown)) as R | null : (data as R), error, status, count, proposal: proposals[0] ?? null, proposals, previews: this.previewList };
  }

  private async runSelect(): Promise<QueryResult<R>> {
    const headers: Record<string, string> = this.countExact ? { prefer: "count=exact" } : {};
    const q = this.query(true);
    if (this.singleMode && this.limitValue === undefined) q.push(["limit", "2"]);
    const r = await this.core.request<Row<T>[]>("GET", await this.recordsPath(), { query: q, headers });
    let count: number | null = null;
    const range = r.headers?.get("content-range");
    if (range) {
      const total = range.split("/")[1];
      count = total && total !== "*" ? Number(total) : null;
    }
    if (r.error) return this.finish([], [], r.error, r.status, count);
    return this.finish(r.data ?? [], [], null, r.status, count);
  }

  /** One write. Applied rows go to `rows`, held changes to `proposals`. */
  private async write(method: string, path: string, body: unknown, query: Record<string, string | number | undefined> | undefined,
    rows: Row<T>[], proposals: Proposal[]): Promise<{ error: AnchorbaseError | null; status: number }> {
    const q = this.dryRunFlag ? { ...(query ?? {}), dryRun: "true" } : query;
    const r = await this.core.request<Record<string, unknown>>(method, path, { body, query: q });
    if (r.error) return { error: r.error, status: r.status };
    if (r.data?.status === "dry_run") this.previewList.push(r.data as unknown as Preview);
    else if (r.status === 202) {
      const p = r.data?.proposal;
      if (p && typeof p === "object") proposals.push(p as Proposal);
    } else if (r.data) rows.push(r.data as unknown as Row<T>);
    return { error: null, status: r.status };
  }

  private async runInsert(): Promise<QueryResult<R>> {
    const base = await this.recordsPath();
    const items = Array.isArray(this.payload) ? this.payload : [this.payload];
    if (Array.isArray(this.payload) && this.writeOptions.id) throw new AnchorbaseError("invalid", "An id is for one row, not a list.", 0);
    const rows: Row<T>[] = [];
    const proposals: Proposal[] = [];
    let status = 201;
    for (const item of items) {
      const res = await this.write("POST", base, { id: this.writeOptions.id, data: item, reason: this.writeOptions.reason }, undefined, rows, proposals);
      if (res.error) return this.finish(rows, proposals, res.error, res.status, null);
      if (res.status === 202 || status !== 202) status = res.status;
    }
    return this.finish(rows, proposals, null, proposals.length ? 202 : status, null);
  }

  private async runChange(mode: "update" | "delete"): Promise<QueryResult<R>> {
    if (this.params.length === 0) {
      throw new AnchorbaseError("invalid", `${mode} needs a filter, such as .eq("id", ...), so it cannot change every row by accident.`, 0);
    }
    const base = await this.recordsPath();
    const one = this.idFilter();
    let targets: { id: string; version?: number }[];
    if (one !== undefined) targets = [{ id: one, version: this.writeOptions.baseVersion }];
    else {
      const read = await this.core.request<Row<T>[]>("GET", base, { query: this.query(true) });
      if (read.error) return this.finish([], [], read.error, read.status, null);
      targets = (read.data ?? []).map((row) => ({ id: row.id, version: this.writeOptions.baseVersion ?? row.version }));
    }
    const rows: Row<T>[] = [];
    const proposals: Proposal[] = [];
    let status = 200;
    for (const t of targets) {
      const path = `${base}/${encodeURIComponent(t.id)}`;
      const res = mode === "update"
        ? await this.write("PATCH", path, { data: this.payload, baseVersion: t.version, reason: this.writeOptions.reason }, undefined, rows, proposals)
        : await this.write("DELETE", path, undefined, { baseVersion: t.version, reason: this.writeOptions.reason }, rows, proposals);
      if (res.error) return this.finish(rows, proposals, res.error, res.status, null);
      status = res.status;
    }
    return this.finish(rows, proposals, null, proposals.length ? 202 : status, null);
  }

  private async runUpsert(): Promise<QueryResult<R>> {
    const id = this.writeOptions.id ?? this.idFilter();
    if (!id) throw new AnchorbaseError("invalid", "upsert needs the row's id: upsert(values, { id }) or .eq(\"id\", ...).", 0);
    const base = await this.recordsPath();
    const rows: Row<T>[] = [];
    const proposals: Proposal[] = [];
    const patched = await this.write("PATCH", `${base}/${encodeURIComponent(id)}`,
      { data: this.payload, baseVersion: this.writeOptions.baseVersion, reason: this.writeOptions.reason }, undefined, rows, proposals);
    if (patched.error?.status === 404) {
      const created = await this.write("POST", base, { id, data: this.payload, reason: this.writeOptions.reason }, undefined, rows, proposals);
      return this.finish(rows, proposals, created.error, created.status, null);
    }
    return this.finish(rows, proposals, patched.error, patched.status, null);
  }
}

