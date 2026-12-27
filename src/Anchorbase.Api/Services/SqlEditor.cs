using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Import;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Anchorbase.Api.Silver;
using Microsoft.EntityFrameworkCore;

namespace Anchorbase.Api.Services;

/// <summary>What one statement did, or would do in a preview.</summary>
public sealed record SqlStatementResult(
    string Sql, string Kind, string? Table = null, string? Operation = null,
    IReadOnlyList<SilverService.SilverColumn>? Columns = null, IReadOnlyList<object?[]>? Rows = null, bool Truncated = false,
    int Count = 0, int Applied = 0, int Pending = 0, IReadOnlyList<string>? Proposals = null,
    IReadOnlyList<JsonObject>? Sample = null, string? Message = null, string? Error = null, int Ms = 0);

/// <summary>
/// The studio's SQL editor, on PostgreSQL. Queries run as is, on the project's silver copy, as a role that may only read
/// it. Changes never touch the database straight: INSERT, UPDATE and DELETE are turned into a query that works out the
/// rows they would write (so their WHERE, SET and SELECT parts can use all of PostgreSQL), and those rows are then
/// written through Anchorbase like any other change, checked, audited, and held for approval where the key needs it.
/// CREATE, ALTER and DROP TABLE become the same schema changes the studio makes; a dropped table can be restored.
/// Anything else (functions, grants, triggers) is refused: it would change the database around the audit log.
/// </summary>
public sealed class SqlEditor(
    AnchorDb db, SilverService silver, RecordService records, SchemaService schema, AdminService admin, Microsoft.Extensions.Options.IOptions<AnchorOptions> options,
    AgentSql agentSql)
{
    /// <summary>The most rows one statement may write.</summary>
    public const int MaxWrites = 5000;

    // ---------------------------------------------------------------- Reading SQL

    private enum K { Word, Ident, Str, Num, Sym }

    private readonly record struct Tok(K Kind, string Text, int Start, int End)
    {
        public bool Is(string word) => Kind == K.Word && string.Equals(Text, word, StringComparison.OrdinalIgnoreCase);
        public bool IsSym(string s) => Kind == K.Sym && Text == s;
        public bool IsName => Kind is K.Word or K.Ident;

        /// <summary>A name as PostgreSQL reads it: unquoted names fold to lower case.</summary>
        public string Name => Kind == K.Ident ? Text : Text.ToLowerInvariant();
    }

    private sealed record Statement(string Text, List<Tok> Toks);

    /// <summary>Splits a script into statements and their tokens. Strings, quoted names and comments are kept whole.</summary>
    private static List<Statement> Split(string sql)
    {
        var list = new List<Statement>();
        var toks = new List<Tok>();
        var start = -1;
        var i = 0;

        void Finish(int end)
        {
            if (toks.Count > 0) list.Add(new Statement(sql[start..end].Trim(), toks.Select(t => t with { Start = t.Start - start, End = t.End - start }).ToList()));
            toks = [];
            start = -1;
        }

        while (i < sql.Length)
        {
            var c = sql[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-') { while (i < sql.Length && sql[i] != '\n') i++; continue; }
            if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                var close = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = close < 0 ? sql.Length : close + 2;
                continue;
            }

            if (c == ';') { Finish(i); i++; continue; }
            if (start < 0) start = i;
            var from = i;

            if (c is '\'' || ((c is 'e' or 'E') && i + 1 < sql.Length && sql[i + 1] == '\''))
            {
                if (c != '\'') i++;
                i++;
                var text = new StringBuilder();
                while (i < sql.Length)
                {
                    if (sql[i] == '\\' && c != '\'' && i + 1 < sql.Length) { text.Append(sql[i + 1]); i += 2; continue; }
                    if (sql[i] == '\'')
                    {
                        if (i + 1 < sql.Length && sql[i + 1] == '\'') { text.Append('\''); i += 2; continue; }
                        i++;
                        break;
                    }

                    text.Append(sql[i++]);
                }

                toks.Add(new Tok(K.Str, text.ToString(), from, i));
            }
            else if (c == '"')
            {
                i++;
                var text = new StringBuilder();
                while (i < sql.Length)
                {
                    if (sql[i] == '"')
                    {
                        if (i + 1 < sql.Length && sql[i + 1] == '"') { text.Append('"'); i += 2; continue; }
                        i++;
                        break;
                    }

                    text.Append(sql[i++]);
                }

                toks.Add(new Tok(K.Ident, text.ToString(), from, i));
            }
            else if (c == '$' && DollarTag(sql, i) is { } tag)
            {
                var close = sql.IndexOf(tag, i + tag.Length, StringComparison.Ordinal);
                var end = close < 0 ? sql.Length : close + tag.Length;
                toks.Add(new Tok(K.Str, sql[(i + tag.Length)..(close < 0 ? sql.Length : close)], from, end));
                i = end;
            }
            else if (char.IsLetter(c) || c == '_')
            {
                while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] is '_' or '$')) i++;
                toks.Add(new Tok(K.Word, sql[from..i], from, i));
            }
            else if (char.IsDigit(c) || (c == '.' && i + 1 < sql.Length && char.IsDigit(sql[i + 1])))
            {
                while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '.')) i++;
                toks.Add(new Tok(K.Num, sql[from..i], from, i));
            }
            else
            {
                i++;
                toks.Add(new Tok(K.Sym, c.ToString(), from, i));
            }
        }

        if (start >= 0) Finish(sql.Length);
        return list;
    }

    private static string? DollarTag(string sql, int i)
    {
        var j = i + 1;
        while (j < sql.Length && (char.IsLetterOrDigit(sql[j]) || sql[j] == '_')) j++;
        return j < sql.Length && sql[j] == '$' ? sql[i..(j + 1)] : null;
    }

    /// <summary>Index of the first top-level keyword (outside brackets) at or after <paramref name="from"/>, or -1.</summary>
    private static int Find(List<Tok> t, int from, params string[] words)
    {
        var depth = 0;
        for (var i = from; i < t.Count; i++)
        {
            if (t[i].IsSym("(")) depth++;
            else if (t[i].IsSym(")")) depth--;
            else if (depth == 0 && words.Any(t[i].Is)) return i;
        }

        return -1;
    }

    /// <summary>Splits tokens [from, to) at top-level commas.</summary>
    private static List<(int From, int To)> Commas(List<Tok> t, int from, int to)
    {
        var parts = new List<(int, int)>();
        var depth = 0;
        var start = from;
        for (var i = from; i < to; i++)
        {
            if (t[i].IsSym("(")) depth++;
            else if (t[i].IsSym(")")) depth--;
            else if (depth == 0 && t[i].IsSym(",")) { parts.Add((start, i)); start = i + 1; }
        }

        if (start < to) parts.Add((start, to));
        return parts;
    }

    private static string Text(Statement s, int from, int to) => from >= to ? "" : s.Text[s.Toks[from].Start..s.Toks[to - 1].End];

    /// <summary>A table name: name, schema.name, either part quoted. Returns where it ends.</summary>
    private static (string Name, int Next) NameAt(List<Tok> t, int i)
    {
        if (i >= t.Count || !t[i].IsName) throw new ApiError(422, "sql_unsupported", "Expected a table name.");
        var name = t[i].Name;
        if (i + 2 < t.Count && t[i + 1].IsSym(".") && t[i + 2].IsName) return (name + "." + t[i + 2].Name, i + 3);
        return (name, i + 1);
    }

    // ---------------------------------------------------------------- Running a script

    public async Task<IReadOnlyList<SqlStatementResult>> RunAsync(Principal principal, string projectId, string sql, bool preview, int maxRows, CancellationToken ct)
    {
        if (!db.Database.IsNpgsql()) throw new ApiError(409, "sql_unavailable", "The SQL editor needs PostgreSQL. This server runs on SQLite.");
        if (string.IsNullOrWhiteSpace(sql)) throw new ApiError(422, "invalid", "Write a statement to run.");
        var statements = Split(sql);
        if (statements.Count == 0) throw new ApiError(422, "invalid", "Write a statement to run.");
        if (statements.Count > 50) throw new ApiError(422, "invalid", "Run at most 50 statements at a time.");

        var results = new List<SqlStatementResult>();
        foreach (var s in statements)
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            SqlStatementResult result;
            try
            {
                result = await RunOneAsync(principal, projectId, s, preview, maxRows, ct);
            }
            catch (ApiError e)
            {
                // Stop at the first statement that fails: the ones after it may depend on it.
                results.Add(new SqlStatementResult(Short(s.Text), "error", Error: e.Message, Ms: (int)started.ElapsedMilliseconds));
                break;
            }

            results.Add(result with { Ms = (int)started.ElapsedMilliseconds });
        }

        return results;
    }

    private static string Short(string sql) => sql.Length <= 400 ? sql : sql[..400] + "…";

    private async Task<SqlStatementResult> RunOneAsync(Principal principal, string projectId, Statement s, bool preview, int maxRows, CancellationToken ct)
    {
        var t = s.Toks;
        var head = t[0];
        var reading = head.Is("select") || head.Is("with") || head.Is("values") || head.Is("table") || head.Is("explain") || head.Is("show");
        // Agents, and people held to some tables: queries only, on views of what their grants let them see.
        if (!principal.CanReadAudit)
        {
            if (!reading)
                throw new ApiError(403, "read_only", "Your SQL is for reading. Send changes with submit_change (or the REST API), where they can be held for approval, and table changes with propose_schema_change.");
            var mine = await agentSql.QueryAsync(principal, projectId, s.Text, maxRows, ct);
            return new SqlStatementResult(Short(s.Text), "read", Columns: mine.Columns, Rows: mine.Rows, Truncated: mine.Truncated, Count: mine.Rows.Count);
        }

        if (reading)
        {
            // The role it runs as can only read silver, so whatever this says, it cannot change anything.
            var r = await silver.QueryAsync(projectId, s.Text, maxRows, ct);
            return new SqlStatementResult(Short(s.Text), "read", Columns: r.Columns, Rows: r.Rows, Truncated: r.Truncated, Count: r.Rows.Count);
        }

        if (head.Is("begin") || head.Is("commit") || head.Is("rollback") || head.Is("start") || head.Is("end"))
            return new SqlStatementResult(Short(s.Text), "skip", Message: "Each statement is applied on its own, as soon as it runs, so transaction commands are not needed here.");

        if (head.Is("insert")) return await InsertAsync(principal, projectId, s, preview, ct);
        if (head.Is("update")) return await UpdateAsync(principal, projectId, s, preview, ct);
        if (head.Is("delete")) return await DeleteAsync(principal, projectId, s, preview, ct);
        if (head.Is("truncate")) return await TruncateAsync(principal, projectId, s, preview, ct);
        if (head.Is("create") && t.Count > 1 && t[1].Is("table")) return await CreateTableAsync(principal, projectId, s, preview, ct);
        if (head.Is("alter") && t.Count > 1 && t[1].Is("table")) return await AlterTableAsync(principal, projectId, s, preview, ct);
        if (head.Is("drop") && t.Count > 1 && t[1].Is("table")) return await DropTablesAsync(principal, projectId, s, preview, ct);
        if (head.Is("comment") && t.Count > 3 && t[1].Is("on") && t[2].Is("table")) return await CommentAsync(principal, projectId, s, preview, ct);

        throw new ApiError(422, "sql_unsupported",
            $"{head.Text.ToUpperInvariant()} is not run here. The SQL editor runs queries, INSERT, UPDATE, DELETE, TRUNCATE, and CREATE, ALTER, DROP and COMMENT ON TABLE. Other statements would change the database around the audit log.");
    }

    // ---------------------------------------------------------------- Tables and their silver names

    private sealed record Target(CollectionDef Def, List<FieldDef> Fields, string Sql, string Alias);

    private async Task<Target> TargetAsync(string projectId, string name, CancellationToken ct)
    {
        // sales.orders, or its silver name sales__orders.
        var def = await RecordService.FindCollectionAsync(db, projectId, name, ct)
                  ?? (name.Contains("__", StringComparison.Ordinal) ? await RecordService.FindCollectionAsync(db, projectId, name.Replace("__", ".", StringComparison.Ordinal), ct) : null)
                  ?? throw new ApiError(404, "not_found", $"No table '{name}'.");
        var project = await db.Projects.AsNoTracking().SingleAsync(p => p.Id == projectId, ct);
        if (project.SilverSchema is not { } schemaName) throw new ApiError(409, "silver_off", "Silver is off for this project. Turn it on (Data layers) to use SQL.");
        var bare = def.Name.Contains('.') ? def.Name[(def.Name.IndexOf('.') + 1)..] : def.Name;
        return new Target(def, Json.Read<List<FieldDef>>(def.FieldsJson), $"{SilverService.Quote(schemaName)}.{SilverService.Quote(SilverService.TableFor(def.Name))}", SilverService.Quote(bare));
    }

    /// <summary>Runs the query that works out a write's rows, as the read-only role. One row more than allowed means too many.</summary>
    private async Task<SilverService.SqlResult> RowsForAsync(string projectId, string query, string what, CancellationToken ct)
    {
        var r = await silver.QueryAsync(projectId, query, MaxWrites + 1, ct, unlimited: true);
        if (r.Rows.Count > MaxWrites)
            throw new ApiError(413, "too_many", $"This {what} would change more than {MaxWrites:N0} rows. Narrow it with WHERE, or run it in parts.");
        return r;
    }

    private static JsonNode? Value(FieldDef f, object? v)
    {
        try { return TypeMap.Convert(v, f.Type); }
        catch (FormatException e) { throw new ApiError(422, "invalid", $"{f.Name}: {e.Message}."); }
    }

    // ---------------------------------------------------------------- Writes

    private async Task<SqlStatementResult> WriteAsync(
        Principal principal, string projectId, Statement s, string table, string op, List<ChangeRequest> changes, bool preview, CancellationToken ct)
    {
        var sample = changes.Take(20).Select(c =>
        {
            var o = new JsonObject { ["_id"] = c.RecordId };
            foreach (var (k, v) in c.Data ?? []) o[k] = v?.DeepClone();
            return o;
        }).ToList();
        var verb = op switch { "create" => "insert", "update" => "update", _ => "delete" };
        if (preview)
        {
            return new SqlStatementResult(Short(s.Text), "write", table, verb, Count: changes.Count, Sample: sample,
                Message: changes.Count == 0 ? "Changes no rows." : $"Would {verb} {changes.Count:N0} {(changes.Count == 1 ? "row" : "rows")} in {table}.");
        }

        if (changes.Count == 0) return new SqlStatementResult(Short(s.Text), "write", table, verb, Message: "No rows matched, so nothing changed.");
        var outcomes = await records.SubmitManyAsync(principal, projectId, changes, ct, MaxWrites);
        var applied = outcomes.Count(o => o is WriteOutcome.Applied);
        var pending = outcomes.OfType<WriteOutcome.Pending>().Select(p => p.Proposal.Id).ToList();
        var past = verb switch { "insert" => "Inserted", "update" => "Updated", _ => "Deleted" };
        var message = applied > 0 ? $"{past} {applied:N0} {(applied == 1 ? "row" : "rows")} in {table}, each in the audit log." : "";
        if (pending.Count > 0) message += (message.Length > 0 ? " " : "") + $"{pending.Count:N0} {(pending.Count == 1 ? "change waits" : "changes wait")} for approval.";
        return new SqlStatementResult(Short(s.Text), "write", table, verb, Count: changes.Count, Applied: applied, Pending: pending.Count, Proposals: pending, Sample: sample, Message: message);
    }

    private async Task<SqlStatementResult> InsertAsync(Principal principal, string projectId, Statement s, bool preview, CancellationToken ct)
    {
        var t = s.Toks;
        if (t.Count < 3 || !t[1].Is("into")) throw new ApiError(422, "sql_unsupported", "Write INSERT INTO table (columns) VALUES (…) or INSERT INTO table (columns) SELECT ….");
        var (name, i) = NameAt(t, 2);
        var target = await TargetAsync(projectId, name, ct);
        if (Find(t, i, "on") is >= 0 and var on && on + 1 < t.Count && t[on + 1].Is("conflict"))
            throw new ApiError(422, "sql_unsupported", "ON CONFLICT is not supported. Insert new rows, or UPDATE the ones that exist.");
        if (Find(t, i, "returning") >= 0) throw new ApiError(422, "sql_unsupported", "RETURNING is not supported. Query the table afterwards.");

        var columns = new List<string>();
        if (i < t.Count && t[i].IsSym("("))
        {
            var close = i;
            var depth = 0;
            for (; close < t.Count; close++)
            {
                if (t[close].IsSym("(")) depth++;
                else if (t[close].IsSym(")") && --depth == 0) break;
            }

            columns.AddRange(Commas(t, i + 1, close).Select(p => t[p.From].Name));
            i = close + 1;
        }
        else columns.AddRange(target.Fields.Select(f => f.Name));

        var byName = target.Fields.ToDictionary(f => f.Name);
        if (columns.FirstOrDefault(c => c != "_id" && !byName.ContainsKey(c)) is { } unknown)
            throw new ApiError(422, "invalid", $"{target.Def.Name} has no field '{unknown}'.");

        if (i >= t.Count) throw new ApiError(422, "sql_unsupported", "Give the rows to insert: VALUES (…) or a SELECT.");
        var source = Text(s, i, t.Count);
        var aliases = string.Join(", ", columns.Select(SilverService.Quote));
        var query = t[i].Is("values")
            ? $"SELECT * FROM ({source}) AS _rows({aliases})"
            : t[i].Is("select") || t[i].Is("with") || t[i].IsSym("(")
                ? $"SELECT * FROM ({source}) AS _rows"
                : throw new ApiError(422, "sql_unsupported", "Give the rows to insert: VALUES (…) or a SELECT. DEFAULT VALUES is not supported.");
        var rows = await RowsForAsync(projectId, query, "INSERT", ct);
        if (rows.Columns.Count != columns.Count)
            throw new ApiError(422, "invalid", $"The rows have {rows.Columns.Count} columns but {columns.Count} were named.");

        var changes = new List<ChangeRequest>();
        foreach (var row in rows.Rows)
        {
            var data = new JsonObject();
            string? id = null;
            for (var c = 0; c < columns.Count; c++)
            {
                if (columns[c] == "_id") { id = row[c]?.ToString(); continue; }
                var value = Value(byName[columns[c]], row[c]);
                if (value is not null) data[columns[c]] = value;
            }

            // A field named id doubles as the row's id, as it does on import.
            id ??= byName.ContainsKey("id") ? data["id"]?.ToString() : null;
            changes.Add(new ChangeRequest(target.Def.Name, "create", id, data, null, "SQL editor"));
        }

        return await WriteAsync(principal, projectId, s, target.Def.Name, "create", changes, preview, ct);
    }

    private async Task<SqlStatementResult> UpdateAsync(Principal principal, string projectId, Statement s, bool preview, CancellationToken ct)
    {
        var t = s.Toks;
        var (name, i) = NameAt(t, 1);
        var target = await TargetAsync(projectId, name, ct);
        var alias = target.Alias;
        if (i < t.Count && t[i].Is("as")) i++;
        if (i < t.Count && t[i].IsName && !t[i].Is("set")) { alias = SilverService.Quote(t[i].Name); i++; }
        if (i >= t.Count || !t[i].Is("set")) throw new ApiError(422, "sql_unsupported", "Write UPDATE table SET field = value WHERE ….");
        if (Find(t, i, "returning") >= 0) throw new ApiError(422, "sql_unsupported", "RETURNING is not supported. Query the table afterwards.");

        var from = Find(t, i + 1, "from");
        var where = Find(t, i + 1, "where");
        var setEnd = from >= 0 ? from : where >= 0 ? where : t.Count;
        var byName = target.Fields.ToDictionary(f => f.Name);
        var sets = new List<(string Field, string Expr)>();
        foreach (var (a, b) in Commas(t, i + 1, setEnd))
        {
            if (b - a < 3 || !t[a].IsName || !t[a + 1].IsSym("="))
                throw new ApiError(422, "sql_unsupported", "Each SET part is field = value.");
            var field = t[a].Name;
            if (!byName.ContainsKey(field)) throw new ApiError(422, "invalid", $"{target.Def.Name} has no field '{field}'.");
            sets.Add((field, Text(s, a + 2, b)));
        }

        if (sets.Count == 0) throw new ApiError(422, "sql_unsupported", "Say what to change: SET field = value.");
        var query = new StringBuilder($"SELECT {alias}.\"_id\", {alias}.\"_version\"");
        foreach (var (field, expr) in sets) query.Append($", ({expr}) AS {SilverService.Quote(field)}");
        query.Append($" FROM {target.Sql} AS {alias}");
        if (from >= 0) query.Append(", ").Append(Text(s, from + 1, where >= 0 ? where : t.Count));
        if (where >= 0) query.Append(" WHERE ").Append(Text(s, where + 1, t.Count));
        var rows = await RowsForAsync(projectId, query.ToString(), "UPDATE", ct);

        var changes = new List<ChangeRequest>();
        var seen = new HashSet<string>();
        foreach (var row in rows.Rows)
        {
            var id = row[0]!.ToString()!;
            if (!seen.Add(id)) throw new ApiError(422, "invalid", $"Row '{id}' matched more than once. Make the FROM part match each row once.");
            var data = new JsonObject();
            // A null removes the field from the row, as in a PATCH.
            for (var c = 0; c < sets.Count; c++) data[sets[c].Field] = Value(byName[sets[c].Field], row[c + 2]);
            changes.Add(new ChangeRequest(target.Def.Name, "update", id, data, Convert.ToInt64(row[1], CultureInfo.InvariantCulture), "SQL editor"));
        }

        return await WriteAsync(principal, projectId, s, target.Def.Name, "update", changes, preview, ct);
    }

    private async Task<SqlStatementResult> DeleteAsync(Principal principal, string projectId, Statement s, bool preview, CancellationToken ct)
    {
        var t = s.Toks;
        if (t.Count < 3 || !t[1].Is("from")) throw new ApiError(422, "sql_unsupported", "Write DELETE FROM table WHERE ….");
        var (name, i) = NameAt(t, 2);
        var target = await TargetAsync(projectId, name, ct);
        var alias = target.Alias;
        if (i < t.Count && t[i].Is("as")) i++;
        if (i < t.Count && t[i].IsName && !t[i].Is("using") && !t[i].Is("where")) { alias = SilverService.Quote(t[i].Name); i++; }
        if (Find(t, i, "returning") >= 0) throw new ApiError(422, "sql_unsupported", "RETURNING is not supported. Query the table first.");
        var usingAt = Find(t, i, "using");
        var where = Find(t, i, "where");
        var query = new StringBuilder($"SELECT DISTINCT {alias}.\"_id\", {alias}.\"_version\" FROM {target.Sql} AS {alias}");
        if (usingAt >= 0) query.Append(", ").Append(Text(s, usingAt + 1, where >= 0 ? where : t.Count));
        if (where >= 0) query.Append(" WHERE ").Append(Text(s, where + 1, t.Count));
        var rows = await RowsForAsync(projectId, query.ToString(), "DELETE", ct);
        var changes = rows.Rows.Select(r => new ChangeRequest(target.Def.Name, "delete", r[0]!.ToString(), null, Convert.ToInt64(r[1], CultureInfo.InvariantCulture), "SQL editor")).ToList();
        return await WriteAsync(principal, projectId, s, target.Def.Name, "delete", changes, preview, ct);
    }

    private async Task<SqlStatementResult> TruncateAsync(Principal principal, string projectId, Statement s, bool preview, CancellationToken ct)
    {
        var t = s.Toks;
        var i = t.Count > 1 && t[1].Is("table") ? 2 : 1;
        var (name, next) = NameAt(t, i);
        if (next < t.Count && t[next].IsSym(",")) throw new ApiError(422, "sql_unsupported", "TRUNCATE one table at a time.");
        var target = await TargetAsync(projectId, name, ct);
        var rows = await RowsForAsync(projectId, $"SELECT \"_id\", \"_version\" FROM {target.Sql}", "TRUNCATE", ct);
        var changes = rows.Rows.Select(r => new ChangeRequest(target.Def.Name, "delete", r[0]!.ToString(), null, Convert.ToInt64(r[1], CultureInfo.InvariantCulture), "SQL editor")).ToList();
        return await WriteAsync(principal, projectId, s, target.Def.Name, "delete", changes, preview, ct);
    }

    // ---------------------------------------------------------------- Schema

    private static void RequireOwner(Principal p)
    {
        if (!p.IsOwner) throw new ApiError(403, "forbidden", "Only a project admin can change tables.");
    }

    private SqlStatementResult Schema(Statement s, string table, string message) => new(Short(s.Text), "schema", table, Message: message);

    private async Task<SqlStatementResult> CreateTableAsync(Principal principal, string projectId, Statement s, bool preview, CancellationToken ct)
    {
        RequireOwner(principal);
        var t = s.Toks;
        var i = 2;
        var ifNotExists = i + 2 < t.Count && t[i].Is("if") && t[i + 1].Is("not") && t[i + 2].Is("exists");
        if (ifNotExists) i += 3;
        var (name, _) = NameAt(t, i);
        name = name.Contains("__", StringComparison.Ordinal) ? name.Replace("__", ".", StringComparison.Ordinal) : name;
        if (await RecordService.FindCollectionAsync(db, projectId, name, ct) is not null)
        {
            if (ifNotExists) return Schema(s, name, $"{name} exists already, so nothing changed.");
            throw new ApiError(409, "exists", $"A table named '{name}' exists already.");
        }

        var parsed = SqlScriptParser.Parse(s.Text + ";", maxRows: 0);
        var source = parsed.Tables.FirstOrDefault() ?? throw new ApiError(422, "sql_unsupported", "Could not read that CREATE TABLE.");
        var fields = new List<FieldDef>();
        foreach (var c in source.Columns)
        {
            var type = TypeMap.FromSql(c.Type) is { Length: > 0 } known ? known : "string";
            string? references = null;
            if (c.References is { } r)
            {
                var targetName = r.Contains("__", StringComparison.Ordinal) ? r.Replace("__", ".", StringComparison.Ordinal) : r;
                references = await RecordService.FindCollectionAsync(db, projectId, targetName, ct) is not null ? targetName
                    : throw new ApiError(422, "invalid", $"'{c.Name}' references '{r}', which does not exist. Create it first.");
            }

            fields.Add(new FieldDef(TypeMap.Name(c.Name), type, !c.Nullable, c.Values is { Count: > 0 } && type == "string" ? c.Values.ToArray() : null, null, references));
        }

        if (fields.Count == 0) throw new ApiError(422, "invalid", "A table needs at least one column.");
        var summary = $"{fields.Count} {(fields.Count == 1 ? "field" : "fields")}: {string.Join(", ", fields.Select(f => $"{f.Name} {f.Type}{(f.Required ? " required" : "")}"))}";
        if (preview) return Schema(s, name, $"Would create {name} with {summary}.");
        await admin.CreateCollectionAsync(principal, projectId, name, null, fields, ct);
        return Schema(s, name, $"Created {name} with {summary}.");
    }

    private async Task<SqlStatementResult> AlterTableAsync(Principal principal, string projectId, Statement s, bool preview, CancellationToken ct)
    {
        RequireOwner(principal);
        var t = s.Toks;
        var i = 2;
        if (i + 1 < t.Count && t[i].Is("if") && t[i + 1].Is("exists")) i += 2;
        if (i < t.Count && t[i].Is("only")) i++;
        var (name, next) = NameAt(t, i);
        var target = await TargetAsync(projectId, name, ct);
        var table = target.Def.Name;
        var done = new List<string>();

        foreach (var (a, b) in Commas(t, next, t.Count))
        {
            var w = t.Skip(a).Take(b - a).ToList();
            bool At(int k, string word) => k < w.Count && w[k].Is(word);
            if (At(0, "add") && !At(1, "constraint") && !At(1, "primary") && !At(1, "foreign") && !At(1, "unique"))
            {
                var k = At(1, "column") ? 2 : 1;
                if (At(k, "if")) k += 3;
                var field = w[k].Name;
                var rest = Text(s, a + k + 1, b);
                var refAt = w.FindIndex(x => x.Is("references"));
                var typeText = refAt > k ? Text(s, a + k + 1, a + refAt) : rest;
                typeText = typeText.Replace("not null", "", StringComparison.OrdinalIgnoreCase).Replace("null", "", StringComparison.OrdinalIgnoreCase).Trim();
                var cut = typeText.IndexOf(" default", StringComparison.OrdinalIgnoreCase);
                if (cut >= 0) throw new ApiError(422, "sql_unsupported", "DEFAULT is not supported: add the field, then UPDATE the rows.");
                var type = TypeMap.FromSql(typeText) is { Length: > 0 } known ? known : "string";
                var required = rest.Contains("not null", StringComparison.OrdinalIgnoreCase);
                var references = refAt > 0 && refAt + 1 < w.Count ? w[refAt + 1].Name : null;
                if (references is not null && references.Contains("__", StringComparison.Ordinal)) references = references.Replace("__", ".", StringComparison.Ordinal);
                if (!preview) await schema.AddFieldAsync(principal, projectId, table, new FieldDef(field, type, required, null, null, references), ct);
                done.Add($"add {field} {type}{(required ? " required" : "")}{(references is null ? "" : $" referencing {references}")}");
            }
            else if (At(0, "drop") && !At(1, "constraint"))
            {
                var k = At(1, "column") ? 2 : 1;
                if (At(k, "if")) k += 2;
                var field = w[k].Name;
                if (!preview) await schema.DropFieldAsync(principal, projectId, table, field, ct);
                done.Add($"drop {field}");
            }
            else if (At(0, "rename") && At(1, "to"))
            {
                var to = w[2].Name;
                if (w.Count > 4 && w[3].IsSym(".")) to += "." + w[4].Name;
                if (!preview) table = (await schema.ChangeTableAsync(principal, projectId, table, new TableChange(Name: to), ct)).Name;
                done.Add($"rename to {to}");
            }
            else if (At(0, "rename"))
            {
                var k = At(1, "column") ? 2 : 1;
                if (!At(k + 1, "to")) throw new ApiError(422, "sql_unsupported", "Write RENAME COLUMN old TO new.");
                var (from, to) = (w[k].Name, w[k + 2].Name);
                if (!preview) await schema.ChangeFieldAsync(principal, projectId, table, from, new FieldChange(Name: to), ct);
                done.Add($"rename {from} to {to}");
            }
            else if (At(0, "alter"))
            {
                var k = At(1, "column") ? 2 : 1;
                var field = w[k].Name;
                FieldChange change;
                string what;
                if (At(k + 1, "set") && At(k + 2, "not") && At(k + 3, "null")) (change, what) = (new FieldChange(Required: true), $"{field} required");
                else if (At(k + 1, "drop") && At(k + 2, "not") && At(k + 3, "null")) (change, what) = (new FieldChange(Required: false), $"{field} optional");
                else if (At(k + 1, "type") || (At(k + 1, "set") && At(k + 2, "data") && At(k + 3, "type")))
                {
                    var typeFrom = At(k + 1, "type") ? k + 2 : k + 4;
                    var usingAt = w.FindIndex(x => x.Is("using"));
                    var typeText = Text(s, a + typeFrom, usingAt > 0 ? a + usingAt : b);
                    var type = TypeMap.FromSql(typeText) is { Length: > 0 } known ? known : "string";
                    (change, what) = (new FieldChange(Type: type), $"{field} to {type}");
                }
                else throw new ApiError(422, "sql_unsupported", "ALTER COLUMN supports TYPE, SET NOT NULL and DROP NOT NULL.");

                if (!preview) await schema.ChangeFieldAsync(principal, projectId, table, field, change, ct);
                done.Add(what);
            }
            else throw new ApiError(422, "sql_unsupported", $"ALTER TABLE {Text(s, a, b)} is not supported. Use ADD, DROP, RENAME and ALTER COLUMN.");
        }

        return Schema(s, table, (preview ? "Would change " : "Changed ") + $"{target.Def.Name}: {string.Join("; ", done)}.");
    }

    private async Task<SqlStatementResult> DropTablesAsync(Principal principal, string projectId, Statement s, bool preview, CancellationToken ct)
    {
        RequireOwner(principal);
        var t = s.Toks;
        var i = 2;
        var ifExists = i + 1 < t.Count && t[i].Is("if") && t[i + 1].Is("exists");
        if (ifExists) i += 2;
        var end = t.FindIndex(i, x => x.Is("cascade") || x.Is("restrict"));
        var names = Commas(t, i, end < 0 ? t.Count : end).Select(p => NameAt(t, p.From).Name).ToList();
        var days = Math.Max(0, options.Value.DroppedTableDays);
        var done = new List<string>();
        foreach (var n in names)
        {
            var def = await RecordService.FindCollectionAsync(db, projectId, n, ct)
                      ?? (n.Contains("__", StringComparison.Ordinal) ? await RecordService.FindCollectionAsync(db, projectId, n.Replace("__", ".", StringComparison.Ordinal), ct) : null);
            if (def is null)
            {
                if (ifExists) continue;
                throw new ApiError(404, "not_found", $"No table '{n}'.");
            }

            if (!preview) await schema.DropTableAsync(principal, projectId, def.Name, def.Name, ct);
            done.Add(def.Name);
        }

        if (done.Count == 0) return Schema(s, names.FirstOrDefault() ?? "", "No such table, so nothing changed.");
        var list = string.Join(", ", done);
        return Schema(s, done[0], (preview ? $"Would drop {list}." : $"Dropped {list}.") +
                                  (days > 0 ? $" It can be restored for {days} {(days == 1 ? "day" : "days")} under Dropped tables." : " It can be recovered from the audit log under Dropped tables."));
    }

    private async Task<SqlStatementResult> CommentAsync(Principal principal, string projectId, Statement s, bool preview, CancellationToken ct)
    {
        RequireOwner(principal);
        var t = s.Toks;
        var (name, i) = NameAt(t, 3);
        var target = await TargetAsync(projectId, name, ct);
        if (i + 1 >= t.Count || !t[i].Is("is")) throw new ApiError(422, "sql_unsupported", "Write COMMENT ON TABLE name IS 'text'.");
        var text = t[i + 1].Is("null") ? "" : t[i + 1].Kind == K.Str ? t[i + 1].Text : throw new ApiError(422, "sql_unsupported", "The comment is a quoted string.");
        if (!preview) await schema.ChangeTableAsync(principal, projectId, target.Def.Name, new TableChange(Description: text), ct);
        return Schema(s, target.Def.Name, (preview ? "Would set" : "Set") + $" the description of {target.Def.Name}.");
    }
}
