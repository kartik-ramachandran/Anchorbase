// Load generator for Anchorbase vs PostgREST (what Supabase's data API runs) on the same machine and database server.
//
//   dotnet run -c Release -- --label before [--seconds 20] [--concurrency 32] [--targets anchorbase,postgrest]
//                            [--scenarios get,filter,latest,insert,update] [--probe filter,latest]
//
// --probe runs the named scenarios as one request each (with a long timeout) instead of a load test: for endpoints
// that are too slow to hammer. Results go to data/bench/results-<label>.json and a table on the console.

using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

var opts = Args.Parse(args);
var project = JsonDocument.Parse(File.ReadAllText(Path.Combine(opts.DataDir, "project.json"))).RootElement;
var projectId = project.GetProperty("projectId").GetString()!;
var ownerKey = project.GetProperty("ownerKey").GetString()!;
const int Rows = 10_000_000;
const int BulkRows = 500;

using var http = new HttpClient(new SocketsHttpHandler
{
    MaxConnectionsPerServer = 2000,
    PooledConnectionLifetime = TimeSpan.FromMinutes(10),
}) { Timeout = TimeSpan.FromSeconds(opts.TimeoutSeconds) };

var targets = new Dictionary<string, Target>
{
    ["anchorbase"] = new Target(
        "Anchorbase",
        $"{opts.AnchorbaseUrl}/v1/projects/{projectId}/collections/listings/records",
        req => req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ownerKey)),
    ["postgrest"] = new Target(
        "PostgREST (Supabase data API)",
        $"{opts.PostgrestUrl}/listings",
        req => { }),
};

var results = new List<Result>();
foreach (var scenario in opts.Scenarios)
{
    foreach (var key in opts.Targets)
    {
        var target = targets[key];
        var probe = opts.Probe.Contains(scenario) && key == "anchorbase";
        Console.Write($"{scenario,-8} {target.Name,-32} ");
        var r = await RunAsync(target, key, scenario, probe);
        results.Add(r);
        Console.WriteLine(r.Line());
    }
}

Directory.CreateDirectory(opts.DataDir);
var file = Path.Combine(opts.DataDir, $"results-{opts.Label}.json");
var environment = new
{
    machine = Environment.MachineName.Length > 0 ? "local" : "",
    os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
    cpus = Environment.ProcessorCount,
    memoryGb = Math.Round(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1024.0 / 1024 / 1024, 1),
    dotnet = Environment.Version.ToString(),
    anchorbase = opts.AnchorbaseUrl,
    postgrest = opts.PostgrestUrl,
    bulkRowsPerRequest = BulkRows,
};
File.WriteAllText(file, JsonSerializer.Serialize(new { opts.Label, opts.Seconds, opts.Concurrency, at = DateTime.UtcNow, environment, results },
    new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine($"\nSaved {file}");

async Task<Result> RunAsync(Target target, string key, string scenario, bool probe)
{
    var concurrency = probe ? 1 : opts.Concurrency;
    var latencies = new List<double>();
    long ok = 0, failed = 0;
    string? firstError = null;

    async Task<bool> OneAsync(Random rng)
    {
        using var req = Build(key, target, scenario, rng);
        target.Auth(req);
        var sw = Stopwatch.StartNew();
        try
        {
            using var res = await http.SendAsync(req, HttpCompletionOption.ResponseContentRead);
            var body = await res.Content.ReadAsStringAsync();
            sw.Stop();
            if (!res.IsSuccessStatusCode)
            {
                firstError ??= $"{(int)res.StatusCode} {body[..Math.Min(160, body.Length)]}";
                Interlocked.Increment(ref failed);
                return false;
            }

            lock (latencies) latencies.Add(sw.Elapsed.TotalMilliseconds);
            Interlocked.Increment(ref ok);
            return true;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            firstError ??= e is TaskCanceledException ? $"timed out after {opts.TimeoutSeconds}s" : e.Message;
            Interlocked.Increment(ref failed);
            return false;
        }
    }

    if (probe)
    {
        var sw = Stopwatch.StartNew();
        await OneAsync(new Random(1));
        return Result.From(key, scenario, latencies, ok, failed, sw.Elapsed.TotalSeconds, 1, firstError, probe: true);
    }

    // Warm up (connections, JIT, caches), then measure for a fixed time.
    var warmEnd = DateTime.UtcNow.AddSeconds(2);
    await Task.WhenAll(Enumerable.Range(0, concurrency).Select(async i =>
    {
        var rng = new Random(i + 1000);
        while (DateTime.UtcNow < warmEnd) await OneAsync(rng);
    }));
    latencies.Clear();
    ok = failed = 0;
    firstError = null;

    var clock = Stopwatch.StartNew();
    var end = DateTime.UtcNow.AddSeconds(opts.Seconds);
    await Task.WhenAll(Enumerable.Range(0, concurrency).Select(async i =>
    {
        var rng = new Random(i);
        while (DateTime.UtcNow < end) await OneAsync(rng);
    }));
    return Result.From(key, scenario, latencies, ok, failed, clock.Elapsed.TotalSeconds, concurrency, firstError, probe: false);
}

HttpRequestMessage Build(string key, Target t, string scenario, Random rng)
{
    var id = $"l{rng.Next(1, Rows + 1)}";
    var suburb = $"suburb_{rng.Next(0, 200):000}";
    var bedrooms = rng.Next(1, 7);
    var price = rng.Next(200_000, 3_000_000);
    var ab = key == "anchorbase";

    switch (scenario)
    {
        case "get":
            if (ab) return new HttpRequestMessage(HttpMethod.Get, $"{t.Url}/{id}");
            var g = new HttpRequestMessage(HttpMethod.Get, $"{t.Url}?id=eq.{id}");
            g.Headers.Accept.ParseAdd("application/vnd.pgrst.object+json");
            return g;

        case "filter":
            return new HttpRequestMessage(HttpMethod.Get, ab
                ? $"{t.Url}?suburb={suburb}&bedrooms={bedrooms}&limit=50"
                : $"{t.Url}?suburb=eq.{suburb}&bedrooms=eq.{bedrooms}&limit=50");

        case "gold":
            // A gold table (per-suburb aggregates over all 10 million listings), read one group at a time.
            return new HttpRequestMessage(HttpMethod.Get,
                $"{opts.AnchorbaseUrl}/v1/projects/{projectId}/gold/listings_by_suburb?suburb={suburb}&refresh=true");

        case "bulk":
        {
            // 500 new rows in one request: a sync push for Anchorbase, an array insert for PostgREST. Both return the rows.
            var batch = Enumerable.Range(0, BulkRows).Select(_ => new Dictionary<string, object?>
            {
                ["address"] = "1 Bulk Street", ["suburb"] = $"suburb_{rng.Next(0, 200):000}", ["price"] = rng.Next(200_000, 3_000_000),
                ["bedrooms"] = rng.Next(1, 7), ["status"] = "active", ["listed_on"] = "2026-12-10",
            }).ToList();
            if (ab)
            {
                var push = new HttpRequestMessage(HttpMethod.Post, $"{opts.AnchorbaseUrl}/v1/projects/{projectId}/sync/push");
                push.Content = Json(new { changes = batch.Select(row => new { collection = "listings", operation = "create", id = $"n{Guid.NewGuid():N}", data = row }) });
                return push;
            }

            foreach (var row in batch) row["id"] = $"n{Guid.NewGuid():N}";
            var insert = new HttpRequestMessage(HttpMethod.Post, t.Url) { Content = Json(batch) };
            insert.Headers.Add("Prefer", "return=representation");
            return insert;
        }

        case "latest":
            return new HttpRequestMessage(HttpMethod.Get, ab ? $"{t.Url}?limit=50" : $"{t.Url}?order=id.desc&limit=50");

        case "insert":
        {
            var newId = $"n{Guid.NewGuid():N}";
            var row = new Dictionary<string, object?>
            {
                ["address"] = "1 New Street", ["suburb"] = suburb, ["price"] = price, ["bedrooms"] = bedrooms,
                ["status"] = "active", ["listed_on"] = "2026-12-09",
            };
            var post = new HttpRequestMessage(HttpMethod.Post, t.Url);
            if (ab)
            {
                post.Content = Json(new { id = newId, data = row });
            }
            else
            {
                row["id"] = newId;
                post.Content = Json(row);
                post.Headers.Add("Prefer", "return=representation");
            }

            return post;
        }

        case "update":
        {
            var patch = new HttpRequestMessage(HttpMethod.Patch, ab ? $"{t.Url}/{id}" : $"{t.Url}?id=eq.{id}");
            if (ab) patch.Content = Json(new { data = new { price } });
            else
            {
                patch.Content = Json(new { price });
                patch.Headers.Add("Prefer", "return=representation");
            }

            return patch;
        }

        default:
            throw new ArgumentException($"Unknown scenario {scenario}");
    }
}

static StringContent Json(object o) => new(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json");

sealed record Target(string Name, string Url, Action<HttpRequestMessage> Auth);

sealed record Result(
    string Target, string Scenario, long Ok, long Failed, double Seconds, int Concurrency, double Rps,
    double P50, double P95, double P99, double Max, string? Error, bool Probe)
{
    public static Result From(string target, string scenario, List<double> lat, long ok, long failed, double seconds, int c, string? error, bool probe)
    {
        lat.Sort();
        double P(double q) => lat.Count == 0 ? double.NaN : lat[Math.Min(lat.Count - 1, (int)Math.Ceiling(q * lat.Count) - 1)];
        return new Result(target, scenario, ok, failed, Math.Round(seconds, 1), c, Math.Round(ok / seconds, 1),
            Math.Round(P(0.50), 1), Math.Round(P(0.95), 1), Math.Round(P(0.99), 1), Math.Round(lat.Count == 0 ? double.NaN : lat[^1], 1), error, probe);
    }

    public string Line() => Probe
        ? $"one request: {(Ok > 0 ? $"{P50:N0} ms" : "failed")}{(Error is null ? "" : $"  ({Error})")}"
        : $"{Rps,9:N0} req/s   p50 {P50,7:N1} ms   p95 {P95,7:N1} ms   p99 {P99,7:N1} ms   ok {Ok,7:N0}   errors {Failed:N0}{(Error is null ? "" : $"  first: {Error}")}";
}

sealed class Args
{
    public string Label { get; private set; } = "run";
    public int Seconds { get; private set; } = 20;
    public int Concurrency { get; private set; } = 32;
    public int TimeoutSeconds { get; private set; } = 300;
    public List<string> Targets { get; private set; } = ["anchorbase", "postgrest"];
    public List<string> Scenarios { get; private set; } = ["get", "filter", "latest", "insert", "update"];
    public HashSet<string> Probe { get; private set; } = [];
    public string AnchorbaseUrl { get; private set; } = "http://127.0.0.1:5310";
    public string PostgrestUrl { get; private set; } = "http://127.0.0.1:3001";
    public string DataDir { get; private set; } = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../data/bench"));

    public static Args Parse(string[] a)
    {
        var o = new Args();
        for (var i = 0; i < a.Length; i++)
        {
            var v = i + 1 < a.Length ? a[i + 1] : "";
            switch (a[i])
            {
                case "--label": o.Label = v; i++; break;
                case "--seconds": o.Seconds = int.Parse(v); i++; break;
                case "--concurrency": o.Concurrency = int.Parse(v); i++; break;
                case "--timeout": o.TimeoutSeconds = int.Parse(v); i++; break;
                case "--targets": o.Targets = [.. v.Split(',')]; i++; break;
                case "--scenarios": o.Scenarios = [.. v.Split(',')]; i++; break;
                case "--probe": o.Probe = [.. v.Split(',')]; i++; break;
                case "--data": o.DataDir = Path.GetFullPath(v); i++; break;
                case "--anchorbase": o.AnchorbaseUrl = v.TrimEnd('/'); i++; break;
                case "--postgrest": o.PostgrestUrl = v.TrimEnd('/'); i++; break;
            }
        }

        return o;
    }
}
