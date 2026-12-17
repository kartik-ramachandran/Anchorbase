using System.Text;

namespace Anchorbase.Api.Import;

/// <summary>Reads a CSV (or semicolon- or tab-separated) file with a header row into one source table.</summary>
public static class CsvParser
{
    public static SourceTable Parse(string text, string tableName, int maxRows = 100_000)
    {
        text = text.TrimStart('﻿');
        var delimiter = Detect(text);
        var rows = Rows(text, delimiter).GetEnumerator();
        var table = new SourceTable(tableName);
        if (!rows.MoveNext()) return table;

        foreach (var header in rows.Current)
            table.Columns.Add(new SourceColumn(string.IsNullOrWhiteSpace(header) ? $"column_{table.Columns.Count + 1}" : header.Trim(), "", true));

        long total = 0;
        while (rows.MoveNext())
        {
            var cells = rows.Current;
            if (cells.Count == 1 && cells[0].Length == 0) continue; // blank line
            total++;
            if (table.Rows.Count >= maxRows) continue;
            var row = new object?[table.Columns.Count];
            for (var i = 0; i < row.Length && i < cells.Count; i++) row[i] = cells[i].Length == 0 ? null : cells[i];
            if (cells.Count > table.Columns.Count && !table.Warnings.Contains("extra cells"))
                table.Warnings.Add("extra cells");
            table.Rows.Add(row);
        }

        table.TotalRows = total;
        return table;
    }

    private static char Detect(string text)
    {
        var firstLine = text.Split('\n', 2)[0];
        var candidates = new[] { ',', ';', '\t', '|' };
        return candidates.OrderByDescending(c => firstLine.Count(ch => ch == c)).First();
    }

    /// <summary>RFC 4180: quoted fields may hold the delimiter, newlines and doubled quotes.</summary>
    private static IEnumerable<List<string>> Rows(string text, char delimiter)
    {
        var row = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                    else quoted = false;
                }
                else cell.Append(c);
                continue;
            }

            if (c == '"' && cell.Length == 0) { quoted = true; continue; }
            if (c == delimiter) { row.Add(cell.ToString()); cell.Clear(); continue; }
            if (c == '\r') continue;
            if (c == '\n')
            {
                row.Add(cell.ToString());
                cell.Clear();
                yield return row;
                row = [];
                continue;
            }

            cell.Append(c);
        }

        if (cell.Length > 0 || row.Count > 0)
        {
            row.Add(cell.ToString());
            yield return row;
        }
    }
}
