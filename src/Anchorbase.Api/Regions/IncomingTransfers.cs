using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Regions;

/// <summary>
/// A project arriving from another region in parts, kept on this region's disk until the sender says it is all here:
/// what the project is, then its rows, audit log and stream messages as lines of JSON, and its files one by one.
/// Nothing reaches the database until "finish", when <see cref="RegionMover"/> checks the chain and takes it in one
/// transaction. Transfers left unfinished for a day are cleared away.
/// </summary>
public sealed partial class IncomingTransfers(IOptions<AnchorOptions> options)
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new();

    private string Root => Path.Combine(Path.GetFullPath(options.Value.StorageRoot), ".incoming");

    [GeneratedRegex("^mv_[a-z0-9]{8,64}$")]
    private static partial Regex IdPattern();

    private string Dir(string transfer) =>
        IdPattern().IsMatch(transfer) && Directory.Exists(Path.Combine(Root, transfer)) ? Path.Combine(Root, transfer)
            : throw new ApiError(404, "not_found", $"No transfer '{transfer}' here.");

    public async Task<string> StartAsync(Regions.ProjectBundle meta, CancellationToken ct)
    {
        ClearOld();
        var id = Ids.New("mv").ToLowerInvariant();
        var dir = Path.Combine(Root, id);
        Directory.CreateDirectory(Path.Combine(dir, "files"));
        await File.WriteAllTextAsync(Path.Combine(dir, "meta.json"), JsonSerializer.Serialize(meta, Json.Web), ct);
        return id;
    }

    public Regions.ProjectBundle Meta(string transfer) =>
        JsonSerializer.Deserialize<Regions.ProjectBundle>(File.ReadAllText(Path.Combine(Dir(transfer), "meta.json")), Json.Web)!;

    /// <summary>Adds a batch to the end of a part. Batches of one transfer are written one at a time, in the order they come.</summary>
    public async Task AppendAsync<T>(string transfer, string part, IEnumerable<T> items, CancellationToken ct)
    {
        var dir = Dir(transfer);
        var gate = Locks.GetOrAdd(transfer, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var lines = new StringBuilder();
            foreach (var item in items) lines.Append(JsonSerializer.Serialize(item, Json.Web)).Append('\n');
            await File.AppendAllTextAsync(Path.Combine(dir, part + ".ndjson"), lines.ToString(), ct);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task SaveFileAsync(string transfer, string kind, string name, Stream body, CancellationToken ct)
    {
        if (kind is not ("file" or "source")) throw new ApiError(422, "invalid", "kind is file or source.");
        if (string.IsNullOrWhiteSpace(name) || name.Contains("..", StringComparison.Ordinal) || name.StartsWith('/') || name.Contains('\\'))
            throw new ApiError(422, "invalid", "That file name cannot be used.");
        var dir = Dir(transfer);
        var gate = Locks.GetOrAdd(transfer, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var n = Directory.GetFiles(Path.Combine(dir, "files")).Length;
            var file = $"{n:D7}.bin";
            await using (var out_ = File.Create(Path.Combine(dir, "files", file))) await body.CopyToAsync(out_, ct);
            await File.AppendAllTextAsync(Path.Combine(dir, "files.ndjson"), JsonSerializer.Serialize(new { kind, name, file }, Json.Web) + "\n", ct);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The parts as they arrived, read from disk each time they are asked for.</summary>
    public RegionMover.Parts Parts(string transfer)
    {
        var dir = Dir(transfer);
        IEnumerable<T> Read<T>(string part)
        {
            var path = Path.Combine(dir, part + ".ndjson");
            if (!File.Exists(path)) yield break;
            foreach (var line in File.ReadLines(path))
                if (line.Length > 0) yield return JsonSerializer.Deserialize<T>(line, Json.Web)!;
        }

        var files = Read<FileLine>("files").Select(f => new RegionMover.Part(f.Kind, f.Name, () => File.OpenRead(Path.Combine(dir, "files", f.File)))).ToList();
        return new RegionMover.Parts(() => Read<RecordRow>("records"), () => Read<AuditEntry>("audit"), () => Read<StreamMessage>("messages"), files);
    }

    private sealed record FileLine(string Kind, string Name, string File);

    public void Drop(string transfer)
    {
        if (!IdPattern().IsMatch(transfer)) return;
        var dir = Path.Combine(Root, transfer);
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (IOException) { /* Cleared with the old ones later. */ }
        Locks.TryRemove(transfer, out _);
    }

    private void ClearOld()
    {
        if (!Directory.Exists(Root)) return;
        foreach (var dir in Directory.GetDirectories(Root))
            if (Directory.GetLastWriteTimeUtc(dir) < DateTime.UtcNow.AddDays(-1)) Drop(Path.GetFileName(dir));
    }
}
