using System.Globalization;
using System.Text;

namespace Anchorbase.Api.Import;

public sealed record SqlParseResult(IReadOnlyList<SourceTable> Tables, IReadOnlyList<string> Skipped, IReadOnlyList<string> Warnings);

/// <summary>
/// Reads the tables and rows out of a SQL script: CREATE TABLE, CREATE TYPE … AS ENUM, ALTER TABLE … PRIMARY KEY,
/// INSERT … VALUES and pg_dump's COPY … FROM stdin. Written for dumps from PostgreSQL, MySQL/MariaDB, SQL Server and
/// SQLite. It never runs anything: other statements (functions, views, triggers, grants) are listed as skipped.
/// </summary>
public sealed class SqlScriptParser
{
    private enum K { Word, Ident, Str, Num, Sym, End }

    private readonly record struct Tok(K Kind, string Text)
    {
        public bool Is(string word) => Kind == K.Word && string.Equals(Text, word, StringComparison.OrdinalIgnoreCase);
        public bool IsSym(string s) => Kind == K.Sym && Text == s;
        public bool IsName => Kind is K.Word or K.Ident;
    }

    private readonly string _s;
    private readonly bool _mysql;
    private readonly int _maxRows;
    private int _pos;
    private readonly List<Tok> _ahead = [];
    private int _rows;

    private readonly Dictionary<string, SourceTable> _tables = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _order = [];
    private readonly Dictionary<string, List<string>> _enums = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _skipped = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _warnings = [];

    private SqlScriptParser(string sql, int maxRows)
    {
        _s = sql;
        _maxRows = maxRows;
        // MySQL dumps quote with backticks and escape quotes with backslashes.
        _mysql = sql.Contains('`') || sql.Contains("ENGINE=", StringComparison.OrdinalIgnoreCase);
    }

    public static SqlParseResult Parse(string sql, int maxRows = 100_000)
    {
        var p = new SqlScriptParser(sql, maxRows);
        p.Run();
        var skipped = p._skipped.Select(kv => kv.Value > 1 ? $"{kv.Key} ×{kv.Value}" : kv.Key).ToList();
        return new SqlParseResult(p._order.Select(n => p._tables[n]).ToList(), skipped, p._warnings);
    }

    // ---------------------------------------------------------------- Statements

    private void Run()
    {
        while (true)
        {
            var t = Next();
            if (t.Kind == K.End) return;
            if (t.IsSym(";")) continue;
            if (t.Kind != K.Word) { SkipStatement(); continue; }

            switch (t.Text.ToUpperInvariant())
            {
                case "CREATE": ParseCreate(); break;
                case "INSERT": ParseInsert(); break;
                case "COPY": ParseCopy(); break;
                case "ALTER": ParseAlter(); break;
                case "GO" or "BEGIN" or "COMMIT" or "END" or "SET" or "USE" or "DROP" or "LOCK" or "UNLOCK" or "START" or "SELECT"
                    or "PRAGMA" or "ROLLBACK" or "TRUNCATE" or "DELETE" or "DECLARE" or "PRINT" or "EXEC" or "SAVEPOINT" or "RELEASE"
                    or "BEGIN_TRANSACTION" or "IF" or "COMMENT" or "GRANT" or "REVOKE" or "ANALYZE" or "VACUUM" or "\\connect":
                    SkipStatement();
                    break;
                default:
                    Skip(t.Text.ToUpperInvariant());
                    SkipStatement();
                    break;
            }
        }
    }

    private void Skip(string what) => _skipped[what] = _skipped.GetValueOrDefault(what) + 1;

    private void ParseCreate()
    {
        var t = Next();
        while (t.Is("OR") || t.Is("REPLACE") || t.Is("TEMP") || t.Is("TEMPORARY") || t.Is("UNLOGGED") || t.Is("GLOBAL") || t.Is("LOCAL"))
            t = Next();

        if (t.Is("TABLE")) { ParseCreateTable(); return; }
        if (t.Is("TYPE")) { ParseCreateType(); return; }
        Skip($"CREATE {t.Text.ToUpperInvariant()}");
        SkipStatement();
    }

    private void ParseCreateType()
    {
        var name = QualifiedName();
        if (Next().Is("AS") && Peek().Is("ENUM"))
        {
            Next();
            _enums[name] = StringList();
        }
        else
        {
            Skip("CREATE TYPE");
        }

        SkipStatement();
    }

    private void ParseCreateTable()
    {
        if (Peek().Is("IF")) { Next(); Next(); Next(); } // IF NOT EXISTS
        var name = QualifiedName();
        if (!Peek().IsSym("("))
        {
            Skip("CREATE TABLE … AS");
            SkipStatement();
            return;
        }

        Next();
        var table = Table(name);
        table.Columns.Clear();
        foreach (var element in Elements())
        {
            if (element.Count == 0) continue;
            var head = element[0];
            if (head.Kind == K.Word && head.Text.ToUpperInvariant() is "CONSTRAINT" or "PRIMARY" or "UNIQUE" or "FOREIGN" or "CHECK"
                    or "KEY" or "INDEX" or "FULLTEXT" or "SPATIAL" or "EXCLUDE" or "LIKE" or "PERIOD")
            {
                TableConstraint(table, element);
                continue;
            }

            Column(table, element);
        }

        SkipStatement();
    }

    /// <summary>Splits a parenthesised list into its top-level elements; consumes the closing parenthesis.</summary>
    private List<List<Tok>> Elements()
    {
        var all = new List<List<Tok>>();
        var current = new List<Tok>();
        var depth = 0;
        while (true)
        {
            var t = Next();
            if (t.Kind == K.End) break;
            if (t.IsSym("(")) depth++;
            if (t.IsSym(")"))
            {
                if (depth == 0) break;
                depth--;
            }

            if (t.IsSym(",") && depth == 0)
            {
                all.Add(current);
                current = [];
                continue;
            }

            current.Add(t);
        }

        all.Add(current);
        return all;
    }

    private static readonly HashSet<string> ColumnStops = new(StringComparer.OrdinalIgnoreCase)
    {
        "NOT", "NULL", "DEFAULT", "PRIMARY", "REFERENCES", "UNIQUE", "CHECK", "CONSTRAINT", "GENERATED", "AUTO_INCREMENT",
        "AUTOINCREMENT", "IDENTITY", "COLLATE", "COMMENT", "ON", "ENCODE", "SPARSE", "ROWGUIDCOL", "FILESTREAM",
    };

    private void Column(SourceTable table, List<Tok> e)
    {
        var name = e[0].Text;
        var type = new StringBuilder();
        var i = 1;
        var depth = 0;
        for (; i < e.Count; i++)
        {
            var t = e[i];
            if (depth == 0 && t.Kind == K.Word && ColumnStops.Contains(t.Text)) break;
            if (depth == 0 && t.Is("CHARACTER") && i + 1 < e.Count && e[i + 1].Is("SET")) break;
            if (t.IsSym("(")) depth++;
            if (t.IsSym(")")) depth--;
            if (t.Kind != K.Sym && type.Length > 0 && type[^1] is not ('(' or ',' or '.')) type.Append(' ');
            type.Append(t.Text);
        }

        var column = new SourceColumn(name, type.ToString(), nullable: true);
        var bareType = type.ToString().Split('.').Last().Trim('"');
        if (_enums.TryGetValue(bareType, out var values)) column.Values = values;

        for (; i < e.Count; i++)
        {
            if (e[i].Is("NOT") && i + 1 < e.Count && e[i + 1].Is("NULL")) column.Nullable = false;
            else if (e[i].Is("PRIMARY"))
            {
                column.Nullable = false;
                if (!table.PrimaryKey.Contains(name)) table.PrimaryKey.Add(name);
            }
            else if (e[i].Is("REFERENCES") && i + 1 < e.Count)
                column.References = LastName(e, i + 1);
            else if (e[i].Is("CHECK"))
                InCheck(table, e, i + 1, column);
        }

        table.Columns.Add(column);
    }

    private void TableConstraint(SourceTable table, List<Tok> e)
    {
        for (var i = 0; i < e.Count; i++)
        {
            if (e[i].Is("PRIMARY") && i + 1 < e.Count && e[i + 1].Is("KEY"))
            {
                table.PrimaryKey.Clear();
                table.PrimaryKey.AddRange(NamesInParens(e, i + 2));
                return;
            }

            if (e[i].Is("FOREIGN") || e[i].Is("REFERENCES"))
            {
                // FOREIGN KEY (col) REFERENCES target (id): kept as a reference when it is one column.
                var from = e.FindIndex(i, x => x.IsSym("("));
                var columns = from < 0 ? [] : NamesInParens(e, from).ToList();
                var at = e.FindIndex(i, x => x.Is("REFERENCES"));
                var target = at < 0 ? null : LastName(e, at + 1);
                if (columns.Count == 1 && target is not null && table.Column(columns[0]) is { } col) col.References = target;
                else _warnings.Add($"{table.Name} has a foreign key over several columns; it is kept as plain values.");
                return;
            }

            if (e[i].Is("CHECK"))
            {
                InCheck(table, e, i + 1, null);
                return;
            }
        }
    }

    /// <summary>CHECK (col IN ('a', 'b')) becomes the column's allowed values.</summary>
    private static void InCheck(SourceTable table, List<Tok> e, int from, SourceColumn? column)
    {
        // Find: name IN ( 'a', 'b', … )
        for (var i = from; i + 2 < e.Count; i++)
        {
            if (!e[i].IsName || !e[i + 1].Is("IN") || !e[i + 2].IsSym("(")) continue;
            var target = column?.Name == e[i].Text ? column : table.Column(e[i].Text) ?? column;
            var values = new List<string>();
            for (var j = i + 3; j < e.Count && !e[j].IsSym(")"); j++)
            {
                if (e[j].Kind == K.Str) values.Add(e[j].Text);
                else if (!e[j].IsSym(",")) return; // Not a plain list of strings.
            }

            if (target is not null && values.Count > 0) target.Values = values;
            return;
        }
    }

    /// <summary>The last part of a possibly qualified name starting at <paramref name="from"/>: public.customers → customers.</summary>
    private static string? LastName(List<Tok> e, int from)
    {
        string? name = null;
        for (var i = from; i < e.Count; i++)
        {
            if (e[i].IsName) name = e[i].Text;
            else if (!e[i].IsSym(".")) break;
        }

        return name;
    }

    private static IEnumerable<string> NamesInParens(List<Tok> e, int from)
    {
        if (from >= e.Count || !e[from].IsSym("(")) yield break;
        for (var i = from + 1; i < e.Count && !e[i].IsSym(")"); i++)
            if (e[i].IsName) yield return e[i].Text;
    }

    private void ParseAlter()
    {
        if (!Next().Is("TABLE")) { SkipStatement(); return; }
        if (Peek().Is("ONLY")) Next();
        if (Peek().Is("IF")) { Next(); Next(); }
        var name = QualifiedName();
        var rest = new List<Tok>();
        while (true)
        {
            var t = Next();
            if (t.Kind == K.End || t.IsSym(";") || t.Is("GO")) break;
            rest.Add(t);
        }

        if (_tables.TryGetValue(name, out var table)) TableConstraint(table, rest);
    }

    private void ParseInsert()
    {
        var t = Next();
        while (t.Is("IGNORE") || t.Is("LOW_PRIORITY") || t.Is("DELAYED") || t.Is("HIGH_PRIORITY") || t.Is("OR") || t.Is("REPLACE"))
            t = Next();
        if (!t.Is("INTO")) { Skip("INSERT"); SkipStatement(); return; }

        var name = QualifiedName();
        var table = Table(name);

        List<string>? columns = null;
        if (Peek().IsSym("("))
        {
            Next();
            columns = Elements().Select(x => x.FirstOrDefault().Text).Where(x => x is not null).ToList()!;
        }

        if (!Next().Is("VALUES"))
        {
            Skip("INSERT … SELECT");
            SkipStatement();
            return;
        }

        if (columns is null)
        {
            if (table.Columns.Count == 0)
            {
                _warnings.Add($"Rows for {name} have no column list and no CREATE TABLE before them; skipped.");
                SkipStatement();
                return;
            }

            columns = table.Columns.Select(c => c.Name).ToList();
        }

        var index = columns.Select(c =>
        {
            var existing = table.Columns.FindIndex(x => string.Equals(x.Name, c, StringComparison.OrdinalIgnoreCase));
            if (existing >= 0) return existing;
            table.Columns.Add(new SourceColumn(c, "", true));
            return table.Columns.Count - 1;
        }).ToArray();

        while (true)
        {
            if (!Next().IsSym("(")) break;
            var values = new List<object?>();
            while (true)
            {
                values.Add(Value(table));
                var sep = Next();
                if (sep.IsSym(",")) continue;
                if (sep.IsSym(")")) break;
                _warnings.Add($"Could not read a row for {name}; stopped reading this statement.");
                SkipStatement();
                return;
            }

            AddRow(table, index, values);
            if (!Peek().IsSym(",")) break;
            Next();
        }

        SkipStatement();
    }

    private void AddRow(SourceTable table, int[] index, IReadOnlyList<object?> values)
    {
        table.TotalRows = (table.TotalRows ?? 0) + 1;
        if (_rows >= _maxRows) return;
        _rows++;
        var row = new object?[table.Columns.Count];
        for (var i = 0; i < index.Length && i < values.Count; i++) row[index[i]] = values[i];
        table.Rows.Add(row);
    }

    /// <summary>A literal: string, number, NULL, TRUE/FALSE, with any ::cast dropped. Expressions become NULL with a warning.</summary>
    private object? Value(SourceTable table)
    {
        var t = Next();
        object? value;
        switch (t.Kind)
        {
            case K.Str:
                value = t.Text;
                break;
            case K.Num:
                value = Number(t.Text);
                break;
            case K.Sym when (t.Text is "-" or "+") && Peek().Kind == K.Num:
                var n = Next();
                value = Number(t.Text == "-" ? "-" + n.Text : n.Text);
                break;
            case K.Word when t.Is("NULL") || t.Is("DEFAULT"):
                value = null;
                break;
            case K.Word when t.Is("TRUE"):
                value = true;
                break;
            case K.Word when t.Is("FALSE"):
                value = false;
                break;
            default:
                // A function call or expression: skip it, balanced.
                if (Peek().IsSym("("))
                {
                    Next();
                    Elements();
                }

                if (!table.Warnings.Contains("expressions"))
                {
                    table.Warnings.Add("expressions");
                    _warnings.Add($"{table.Name} has values computed by SQL expressions (like now()); those are imported as empty.");
                }

                value = null;
                break;
        }

        while (Peek().IsSym("::"))
        {
            Next();
            Next(); // the type name
            while (Peek().IsName && !Peek().IsSym(",")) Next(); // "character varying"
            if (Peek().IsSym("(")) { Next(); Elements(); }
            if (Peek().IsSym("[")) { Next(); Next(); }
        }

        return value;
    }

    private static object Number(string text)
    {
        if (long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l)) return l;
        if (decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        return text;
    }

    /// <summary>pg_dump's COPY name (cols) FROM stdin; followed by tab-separated lines and a closing "\.".</summary>
    private void ParseCopy()
    {
        var name = QualifiedName();
        var table = Table(name);
        List<string>? columns = null;
        if (Peek().IsSym("("))
        {
            Next();
            columns = Elements().Select(x => x.FirstOrDefault().Text).Where(x => x is not null).ToList()!;
        }

        var fromStdin = false;
        while (true)
        {
            var t = Next();
            if (t.Kind == K.End) return;
            if (t.Is("STDIN")) fromStdin = true;
            if (t.IsSym(";")) break;
        }

        if (!fromStdin) { Skip("COPY FROM file"); return; }

        columns ??= table.Columns.Select(c => c.Name).ToList();
        var index = columns.Select(c =>
        {
            var existing = table.Columns.FindIndex(x => string.Equals(x.Name, c, StringComparison.OrdinalIgnoreCase));
            if (existing >= 0) return existing;
            table.Columns.Add(new SourceColumn(c, "", true));
            return table.Columns.Count - 1;
        }).ToArray();

        // The data starts on the line after the statement.
        _ahead.Clear();
        var nl = _s.IndexOf('\n', _pos);
        _pos = nl < 0 ? _s.Length : nl + 1;
        while (_pos < _s.Length)
        {
            var end = _s.IndexOf('\n', _pos);
            var line = (end < 0 ? _s[_pos..] : _s[_pos..end]).TrimEnd('\r');
            _pos = end < 0 ? _s.Length : end + 1;
            if (line == "\\.") break;
            var values = line.Split('\t').Select(v => v == "\\N" ? null : (object?)Unescape(v)).ToList();
            AddRow(table, index, values);
        }
    }

    private static string Unescape(string v)
    {
        if (!v.Contains('\\')) return v;
        var sb = new StringBuilder(v.Length);
        for (var i = 0; i < v.Length; i++)
        {
            if (v[i] != '\\' || i + 1 >= v.Length) { sb.Append(v[i]); continue; }
            var c = v[++i];
            sb.Append(c switch { 't' => '\t', 'n' => '\n', 'r' => '\r', 'b' => '\b', 'f' => '\f', 'v' => '\v', _ => c });
        }

        return sb.ToString();
    }

    private SourceTable Table(string name)
    {
        if (_tables.TryGetValue(name, out var t)) return t;
        t = new SourceTable(name);
        _tables[name] = t;
        _order.Add(name);
        return t;
    }

    private string QualifiedName()
    {
        var name = Next().Text ?? "";
        while (Peek().IsSym("."))
        {
            Next();
            name = Next().Text ?? name;
        }

        return name;
    }

    private List<string> StringList()
    {
        var values = new List<string>();
        if (!Next().IsSym("(")) return values;
        while (true)
        {
            var t = Next();
            if (t.Kind is K.End || t.IsSym(")")) break;
            if (t.Kind == K.Str) values.Add(t.Text);
        }

        return values;
    }

    private void SkipStatement()
    {
        var depth = 0;
        while (true)
        {
            var t = Peek();
            if (t.Kind == K.End) return;
            if (depth == 0 && t.Is("GO")) { Next(); return; }
            // A new top-level statement after one without a semicolon (common in SQL Server scripts).
            if (depth == 0 && (t.Is("CREATE") || t.Is("INSERT")) && _justEndedParen) return;
            Next();
            if (t.IsSym("(")) depth++;
            else if (t.IsSym(")")) depth = Math.Max(0, depth - 1);
            else if (t.IsSym(";") && depth == 0) return;
            _justEndedParen = t.IsSym(")") && depth == 0;
        }
    }

    private bool _justEndedParen;

    // ---------------------------------------------------------------- Tokens

    private Tok Peek()
    {
        if (_ahead.Count == 0) _ahead.Add(Read());
        return _ahead[0];
    }

    private Tok Next()
    {
        if (_ahead.Count > 0)
        {
            var t = _ahead[0];
            _ahead.RemoveAt(0);
            return t;
        }

        return Read();
    }

    private Tok Read()
    {
        _justEndedParen = false;
        SkipSpaceAndComments();
        if (_pos >= _s.Length) return new Tok(K.End, "");
        var c = _s[_pos];

        // Prefixed strings: E'…' (escapes), N'…' (Unicode), X'…' (hex, kept as text).
        if (c is 'E' or 'e' or 'N' or 'n' or 'X' or 'x' && _pos + 1 < _s.Length && _s[_pos + 1] == '\'')
        {
            _pos++;
            return new Tok(K.Str, ReadString(backslashes: c is 'E' or 'e' || _mysql));
        }

        if (c == '\'') return new Tok(K.Str, ReadString(_mysql));
        if (c == '"') return new Tok(K.Ident, ReadQuoted('"', '"'));
        if (c == '`') return new Tok(K.Ident, ReadQuoted('`', '`'));
        if (c == '[' && _pos + 1 < _s.Length && _s[_pos + 1] != ']' && !char.IsDigit(_s[_pos + 1])) return new Tok(K.Ident, ReadQuoted('[', ']'));

        if (c == '$')
        {
            var close = _s.IndexOf('$', _pos + 1);
            if (close > 0 && _s.AsSpan(_pos + 1, close - _pos - 1).ToString().All(ch => char.IsLetterOrDigit(ch) || ch == '_'))
            {
                var tag = _s[_pos..(close + 1)];
                var end = _s.IndexOf(tag, close + 1, StringComparison.Ordinal);
                var body = end < 0 ? _s[(close + 1)..] : _s[(close + 1)..end];
                _pos = end < 0 ? _s.Length : end + tag.Length;
                return new Tok(K.Str, body);
            }
        }

        if (char.IsDigit(c) || (c == '.' && _pos + 1 < _s.Length && char.IsDigit(_s[_pos + 1])))
        {
            var start = _pos;
            while (_pos < _s.Length && (char.IsDigit(_s[_pos]) || _s[_pos] == '.')) _pos++;
            if (_pos < _s.Length && _s[_pos] is 'e' or 'E' && _pos + 1 < _s.Length && (char.IsDigit(_s[_pos + 1]) || _s[_pos + 1] is '+' or '-'))
            {
                _pos += 2;
                while (_pos < _s.Length && char.IsDigit(_s[_pos])) _pos++;
            }

            // 0x1F (hex) and the like: keep as a word.
            if (_pos < _s.Length && (char.IsLetter(_s[_pos]) || _s[_pos] == '_'))
            {
                while (_pos < _s.Length && (char.IsLetterOrDigit(_s[_pos]) || _s[_pos] == '_')) _pos++;
                return new Tok(K.Word, _s[start.._pos]);
            }

            return new Tok(K.Num, _s[start.._pos]);
        }

        if (char.IsLetter(c) || c is '_' or '@' or '#' or '\\')
        {
            var start = _pos++;
            while (_pos < _s.Length && (char.IsLetterOrDigit(_s[_pos]) || _s[_pos] is '_' or '$' or '@' or '#')) _pos++;
            return new Tok(K.Word, _s[start.._pos]);
        }

        if (c == ':' && _pos + 1 < _s.Length && _s[_pos + 1] == ':')
        {
            _pos += 2;
            return new Tok(K.Sym, "::");
        }

        _pos++;
        return new Tok(K.Sym, c.ToString());
    }

    private void SkipSpaceAndComments()
    {
        while (_pos < _s.Length)
        {
            var c = _s[_pos];
            if (char.IsWhiteSpace(c)) { _pos++; continue; }
            if (c == '-' && _pos + 1 < _s.Length && _s[_pos + 1] == '-') { SkipLine(); continue; }
            if (c == '#' && _mysql) { SkipLine(); continue; }
            if (c == '/' && _pos + 1 < _s.Length && _s[_pos + 1] == '*')
            {
                var end = _s.IndexOf("*/", _pos + 2, StringComparison.Ordinal);
                _pos = end < 0 ? _s.Length : end + 2;
                continue;
            }

            return;
        }
    }

    private void SkipLine()
    {
        var nl = _s.IndexOf('\n', _pos);
        _pos = nl < 0 ? _s.Length : nl + 1;
    }

    private string ReadString(bool backslashes)
    {
        var sb = new StringBuilder();
        _pos++; // opening quote
        while (_pos < _s.Length)
        {
            var c = _s[_pos++];
            if (c == '\\' && backslashes && _pos < _s.Length)
            {
                var e = _s[_pos++];
                sb.Append(e switch { 'n' => '\n', 't' => '\t', 'r' => '\r', '0' => '\0', 'b' => '\b', 'Z' => '\x1a', _ => e });
                continue;
            }

            if (c == '\'')
            {
                if (_pos < _s.Length && _s[_pos] == '\'') { sb.Append('\''); _pos++; continue; }
                break;
            }

            sb.Append(c);
        }

        return sb.ToString();
    }

    private string ReadQuoted(char open, char close)
    {
        var sb = new StringBuilder();
        _pos++;
        while (_pos < _s.Length)
        {
            var c = _s[_pos++];
            if (c == close)
            {
                if (_pos < _s.Length && _s[_pos] == close && open == close) { sb.Append(c); _pos++; continue; }
                if (_pos < _s.Length && _s[_pos] == close && open == '[') { sb.Append(c); _pos++; continue; }
                break;
            }

            sb.Append(c);
        }

        return sb.ToString();
    }
}
