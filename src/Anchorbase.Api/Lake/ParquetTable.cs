using Parquet;
using Parquet.Schema;

namespace Anchorbase.Api.Lake;

/// <summary>The column types lake files use: enough for any Anchorbase table, and readable by DuckDB, Spark and Fabric.</summary>
public enum LakeType { String, Long, Double, Bool, Timestamp }

/// <summary>A column. An optional one may be missing from older files: it reads as nulls.</summary>
public sealed record LakeColumn(string Name, LakeType Type, bool Optional = false);

/// <summary>Writes and reads simple Parquet files: one row group, nullable columns.</summary>
public static class ParquetTable
{
    private static DataField Field(LakeColumn c) => c.Type switch
    {
        LakeType.Long => new DataField<long?>(c.Name),
        LakeType.Double => new DataField<double?>(c.Name),
        LakeType.Bool => new DataField<bool?>(c.Name),
        LakeType.Timestamp => new DataField<DateTime?>(c.Name),
        _ => new DataField<string>(c.Name),
    };

    public static async Task<byte[]> WriteAsync(IReadOnlyList<LakeColumn> columns, IReadOnlyList<object?[]> rows, CancellationToken ct,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        using var buffer = new MemoryStream();
        await WriteAsync(columns, One(rows), buffer, ct, metadata);
        return buffer.ToArray();

        static async IAsyncEnumerable<IReadOnlyList<object?[]>> One(IReadOnlyList<object?[]> all)
        {
            yield return all;
            await Task.CompletedTask;
        }
    }

    /// <summary>Writes batches of rows as row groups, so a table of any size streams through without being held in memory.</summary>
    public static async Task<long> WriteAsync(IReadOnlyList<LakeColumn> columns, IAsyncEnumerable<IReadOnlyList<object?[]>> batches, Stream output,
        CancellationToken ct, IReadOnlyDictionary<string, string>? metadata = null)
    {
        var fields = columns.Select(Field).ToArray();
        var schema = new ParquetSchema(fields);
        long total = 0;
        await using var writer = await ParquetWriter.CreateAsync(schema, output, cancellationToken: ct);
        if (metadata is not null) writer.CustomMetadata = metadata.ToDictionary();
        var wrote = false;
        await foreach (var rows in batches.WithCancellation(ct))
        {
            if (rows.Count == 0 && wrote) continue;
            await WriteGroupAsync(writer, fields, columns, rows);
            total += rows.Count;
            wrote = true;
        }

        if (!wrote) await WriteGroupAsync(writer, fields, columns, []);
        return total;
    }

    private static async Task WriteGroupAsync(ParquetWriter writer, DataField[] fields, IReadOnlyList<LakeColumn> columns, IReadOnlyList<object?[]> rows)
    {
        using var group = writer.CreateRowGroup();
        for (var i = 0; i < columns.Count; i++)
        {
            var c = columns[i];
            switch (c.Type)
            {
                case LakeType.Long:
                    await group.WriteAsync(fields[i], (ReadOnlyMemory<long?>)rows.Select(r => r[i] is null ? (long?)null : Convert.ToInt64(r[i], System.Globalization.CultureInfo.InvariantCulture)).ToArray());
                    break;
                case LakeType.Double:
                    await group.WriteAsync(fields[i], (ReadOnlyMemory<double?>)rows.Select(r => r[i] is null ? (double?)null : Convert.ToDouble(r[i], System.Globalization.CultureInfo.InvariantCulture)).ToArray());
                    break;
                case LakeType.Bool:
                    await group.WriteAsync(fields[i], (ReadOnlyMemory<bool?>)rows.Select(r => (bool?)r[i]).ToArray());
                    break;
                case LakeType.Timestamp:
                    await group.WriteAsync(fields[i], (ReadOnlyMemory<DateTime?>)rows.Select(r => r[i] is DateTime d ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : (DateTime?)null).ToArray());
                    break;
                default:
                    await group.WriteAsync(fields[i], rows.Select(r => r[i]?.ToString()).ToArray()!);
                    break;
            }
        }
    }

    /// <summary>Reads named string and long columns back (enough to verify an export).</summary>
    public static async Task<(int Rows, Dictionary<string, object?[]> Columns)> ReadAsync(Stream stream, IReadOnlyList<LakeColumn> wanted, CancellationToken ct)
    {
        await using var reader = await ParquetReader.CreateAsync(stream, cancellationToken: ct);
        var result = wanted.ToDictionary(c => c.Name, _ => new List<object?>());
        var total = 0;
        var dataFields = reader.Schema.GetDataFields();
        for (var g = 0; g < reader.RowGroupCount; g++)
        {
            using var group = reader.OpenRowGroupReader(g);
            var n = (int)group.RowCount;
            total += n;
            foreach (var c in wanted)
            {
                var field = dataFields.FirstOrDefault(f => f.Name == c.Name);
                if (field is null && c.Optional) { result[c.Name].AddRange(new object?[n]); continue; }
                if (field is null) throw new InvalidDataException($"The file has no column '{c.Name}'.");
                switch (c.Type)
                {
                    case LakeType.Long:
                        var longs = new long?[n];
                        await group.ReadAsync<long>(field, longs.AsMemory(), null, ct);
                        result[c.Name].AddRange(longs.Cast<object?>());
                        break;
                    default:
                        var strings = new string?[n];
                        await group.ReadAsync(field, strings.AsMemory(), null, ct);
                        result[c.Name].AddRange(strings);
                        break;
                }
            }
        }

        return (total, result.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray()));
    }
}
