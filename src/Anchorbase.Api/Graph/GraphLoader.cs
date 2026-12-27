using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Services;
using GraphQL;
using GraphQL.DataLoader;

namespace Anchorbase.Api.Graph;

/// <summary>
/// Loads the rows references point at, a table at a time, for one request. Each reference field asks for its row and
/// waits; GraphQL resolves everything else at that level first, so by the time the first answer is needed every row the
/// page refers to has been asked for, and one query brings them all. The query runs as the caller, so the referenced
/// table's grant, row filter, masking and app-user policies all hold.
/// </summary>
public sealed class RowLoader(GraphContext g)
{
    private const int Batch = 1000;

    private readonly Dictionary<string, HashSet<string>> _pending = new(StringComparer.Ordinal);

    /// <summary>The row of a table by id, as the caller may see it (null if missing or not theirs to see).</summary>
    public IDataLoaderResult Load(string table, string id)
    {
        if (!g.Principal.CanRead(table)) return new Done(null);
        if (g.Rows.TryGetValue((table, id), out var known)) return new Done(known);
        if (!_pending.TryGetValue(table, out var ids)) _pending[table] = ids = new HashSet<string>(StringComparer.Ordinal);
        ids.Add(id);
        return new Waiting(this, table, id);
    }

    private async Task<RecordDto?> ResolveAsync(string table, string id, CancellationToken ct)
    {
        if (!g.Rows.ContainsKey((table, id)) && _pending.Remove(table, out var ids))
        {
            var query = g.Services.GetRequiredService<QueryService>();
            foreach (var chunk in ids.Chunk(Batch))
            {
                using var activity = Telemetry.Source.StartActivity("graphql.load");
                activity?.SetTag("anchorbase.table", table);
                activity?.SetTag("anchorbase.rows", chunk.Length);
                RecordPage page;
                try
                {
                    page = await query.RunAsync(g.Principal, g.ProjectId,
                        new RecordQuery(table, new Filter.In(QueryService.Id, chunk.Cast<object?>().ToList()), null, 0, chunk.Length), ct);
                }
                catch (ApiError e)
                {
                    throw new ExecutionError(e.Message) { Code = e.Code };
                }

                foreach (var missing in chunk) g.Rows[(table, missing)] = null;
                foreach (var row in page.Rows) g.Rows[(table, row.Id)] = row;
            }
        }

        return g.Rows.GetValueOrDefault((table, id));
    }

    private sealed class Waiting(RowLoader loader, string table, string id) : IDataLoaderResult
    {
        public async Task<object?> GetResultAsync(CancellationToken cancellationToken = default) =>
            await loader.ResolveAsync(table, id, cancellationToken);
    }

    /// <summary>An answer already known.</summary>
    public sealed class Done(object? value) : IDataLoaderResult
    {
        public Task<object?> GetResultAsync(CancellationToken cancellationToken = default) => Task.FromResult(value);
    }
}
