using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Services;
using GraphQL;
using GraphQL.DataLoader;

namespace Anchorbase.Api.Graph;

/// <summary>
/// The aggregates asked for on one collection. Each field (count, sum.total, max.due_date…) adds itself and waits; once
/// GraphQL has seen them all, one query works them all out in the database.
/// </summary>
public sealed class AggregateRequest(GraphContext g, string table, Filter? filter)
{
    private readonly HashSet<AggregateSpec> _specs = [];
    private Task<AggregateResult>? _result;
    private int _asked;

    public IDataLoaderResult Count() => new Value(this, null);

    public IDataLoaderResult Of(string function, string field)
    {
        var spec = new AggregateSpec(function, field);
        _specs.Add(spec);
        return new Value(this, spec);
    }

    /// <summary>The answer for everything asked for so far (asked again if more was asked for since).</summary>
    public Task<AggregateResult> ResultAsync(CancellationToken ct)
    {
        if (_result is null || _asked != _specs.Count)
        {
            _asked = _specs.Count;
            _result = RunAsync(_specs.ToList(), ct);
        }

        return _result;
    }

    private async Task<AggregateResult> RunAsync(IReadOnlyList<AggregateSpec> specs, CancellationToken ct)
    {
        try
        {
            return await g.Services.GetRequiredService<QueryService>().AggregateAsync(g.Principal, g.ProjectId, table, filter, specs, ct);
        }
        catch (ApiError e)
        {
            throw new ExecutionError(e.Message) { Code = e.Code };
        }
    }

    private sealed class Value(AggregateRequest request, AggregateSpec? spec) : IDataLoaderResult
    {
        public async Task<object?> GetResultAsync(CancellationToken cancellationToken = default)
        {
            var result = await request.ResultAsync(cancellationToken);
            return spec is null ? (int)Math.Min(result.Count, int.MaxValue) : result.Values.GetValueOrDefault(spec);
        }
    }
}
