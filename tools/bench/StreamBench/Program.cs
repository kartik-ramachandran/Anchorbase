// Measures Anchorbase streams on this machine: publishing over HTTP, producing and consuming with a real Kafka client,
// and the time from a message being produced to a consumer having it. Makes a throwaway project and deletes it after.
//
//   dotnet run -c Release -- --admin-key <key> [--url http://localhost:5310] [--kafka localhost:9092] [--seconds 15]
//                            [--partitions 12] [--size 200] [--label run1]
//
// The admin key can also come from ANCHORBASE_ADMIN_KEY. Results go to data/bench/streams-<label>.json and the console.

using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Confluent.Kafka;

var o = new Dictionary<string, string>(StringComparer.Ordinal)
{
    ["--url"] = "http://localhost:5310", ["--kafka"] = "localhost:9092", ["--seconds"] = "15", ["--partitions"] = "12",
    ["--size"] = "200", ["--label"] = DateTime.UtcNow.ToString("yyyyMMdd-HHmm"), ["--concurrency"] = "16", ["--batch"] = "100",
    ["--admin-key"] = Environment.GetEnvironmentVariable("ANCHORBASE_ADMIN_KEY") ?? "",
};
for (var i = 0; i + 1 < args.Length; i += 2) o[args[i]] = args[i + 1];
if (o["--admin-key"].Length == 0) { Console.Error.WriteLine("Pass --admin-key or set ANCHORBASE_ADMIN_KEY."); return 1; }
var url = o["--url"].TrimEnd('/');
var seconds = int.Parse(o["--seconds"]);
var partitions = int.Parse(o["--partitions"]);
var size = int.Parse(o["--size"]);
var concurrency = int.Parse(o["--concurrency"]);
var batch = int.Parse(o["--batch"]);
var payload = "{\"pad\":\"" + new string('x', Math.Max(1, size - 12)) + "\"}";

using var http = new HttpClient(new SocketsHttpHandler { MaxConnectionsPerServer = 512 }) { Timeout = TimeSpan.FromMinutes(2) };
async Task<JsonNode> Call(HttpMethod method, string path, string key, object? body = null)
{
    using var req = new HttpRequestMessage(method, url + path);
    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
    if (body is not null) req.Content = JsonContent.Create(body);
    using var res = await http.SendAsync(req);
    var text = await res.Content.ReadAsStringAsync();
    if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"{method} {path}: {(int)res.StatusCode} {text[..Math.Min(200, text.Length)]}");
    return text.Length == 0 ? new JsonObject() : JsonNode.Parse(text)!;
}

const string ProjectName = "Stream benchmark";
var made = await Call(HttpMethod.Post, "/v1/projects", o["--admin-key"], new { name = ProjectName });
var projectId = made["project"]!["id"]!.GetValue<string>();
var key = made["ownerKey"]!["secret"]!.GetValue<string>();
var results = new List<(string Name, string Value, string Note)>();
try
{
    var api = $"/v1/projects/{projectId}/streams";
    await Call(HttpMethod.Post, $"{api}/topics", key, new { name = "bench.http", partitions });
    await Call(HttpMethod.Post, $"{api}/topics", key, new { name = "bench.kafka", partitions });
    await Call(HttpMethod.Post, $"{api}/topics", key, new { name = "bench.latency", partitions = 1 });

    // 1. HTTP: concurrent clients, each publishing batches.
    {
        long sent = 0;
        var stop = DateTime.UtcNow.AddSeconds(seconds);
        var watch = Stopwatch.StartNew();
        var value = JsonNode.Parse(payload);
        await Task.WhenAll(Enumerable.Range(0, concurrency).Select(async w =>
        {
            var n = 0;
            while (DateTime.UtcNow < stop)
            {
                var messages = Enumerable.Range(0, batch).Select(i => new { key = $"k{w}-{n + i}", value }).ToArray();
                await Call(HttpMethod.Post, $"{api}/topics/bench.http/messages", key, new { messages });
                n += batch;
                Interlocked.Add(ref sent, batch);
            }
        }));
        var rate = sent / watch.Elapsed.TotalSeconds;
        results.Add(("HTTP publish", $"{rate:N0} msg/s", $"{concurrency} clients, {batch} messages a request, {size} B each, {partitions} partitions"));
        Console.WriteLine($"HTTP publish:      {rate,10:N0} msg/s");
    }

    var config = new ClientConfig
    {
        BootstrapServers = o["--kafka"], SecurityProtocol = SecurityProtocol.SaslPlaintext, SaslMechanism = SaslMechanism.Plain,
        SaslUsername = projectId, SaslPassword = key,
    };

    // 2. Kafka produce: one producer, as fast as it will go, for the same time.
    long produced = 0;
    {
        using var producer = new ProducerBuilder<string, string>(new ProducerConfig(config) { LingerMs = 5, BatchSize = 1_000_000, Acks = Acks.All }).Build();
        var stop = DateTime.UtcNow.AddSeconds(seconds);
        var watch = Stopwatch.StartNew();
        long failed = 0, n = 0;
        while (DateTime.UtcNow < stop)
        {
            try
            {
                producer.Produce("bench.kafka", new Message<string, string> { Key = $"k{n++}", Value = payload }, r =>
                {
                    if (r.Error.IsError) Interlocked.Increment(ref failed);
                    else Interlocked.Increment(ref produced);
                });
            }
            catch (ProduceException<string, string> e) when (e.Error.Code == ErrorCode.Local_QueueFull) { producer.Poll(TimeSpan.FromMilliseconds(5)); }
        }

        producer.Flush(TimeSpan.FromMinutes(2));
        var rate = produced / watch.Elapsed.TotalSeconds;
        results.Add(("Kafka produce", $"{rate:N0} msg/s", $"one producer (librdkafka), acks=all, {size} B, {partitions} partitions{(failed > 0 ? $", {failed} failed" : "")}"));
        Console.WriteLine($"Kafka produce:     {rate,10:N0} msg/s{(failed > 0 ? $"  ({failed} failed)" : "")}");
    }

    // 3. Kafka consume: a group reading everything just produced.
    {
        using var consumer = new ConsumerBuilder<string, string>(new ConsumerConfig(config)
        {
            GroupId = "bench", AutoOffsetReset = AutoOffsetReset.Earliest, FetchWaitMaxMs = 100, EnableAutoCommit = true,
        }).Build();
        consumer.Subscribe("bench.kafka");
        long got = 0;
        Stopwatch? watch = null;
        var giveUp = DateTime.UtcNow.AddMinutes(3);
        while (got < produced && DateTime.UtcNow < giveUp)
        {
            var r = consumer.Consume(TimeSpan.FromMilliseconds(500));
            if (r is null || r.IsPartitionEOF) continue;
            watch ??= Stopwatch.StartNew(); // From the first message: joining the group is not reading.
            got++;
        }

        var rate = got / Math.Max(0.001, watch?.Elapsed.TotalSeconds ?? 0);
        results.Add(("Kafka consume", $"{rate:N0} msg/s", $"one consumer in a group, {got:N0} of {produced:N0} messages"));
        Console.WriteLine($"Kafka consume:     {rate,10:N0} msg/s  ({got:N0} of {produced:N0})");
        consumer.Close();
    }

    // 4. Latency: one message at a time, from produce to a waiting consumer having it.
    {
        using var producer = new ProducerBuilder<string, string>(new ProducerConfig(config) { LingerMs = 0, Acks = Acks.All }).Build();
        using var consumer = new ConsumerBuilder<string, string>(new ConsumerConfig(config)
        {
            GroupId = "bench-latency", AutoOffsetReset = AutoOffsetReset.Latest, FetchWaitMaxMs = 500, FetchMinBytes = 1,
        }).Build();
        consumer.Subscribe("bench.latency");
        while (consumer.Assignment.Count == 0) consumer.Consume(TimeSpan.FromMilliseconds(200));
        var samples = new List<double>();
        for (var i = 0; i < 200; i++)
        {
            var watch = Stopwatch.StartNew();
            await producer.ProduceAsync("bench.latency", new Message<string, string> { Key = "l", Value = i.ToString() });
            while (true)
            {
                var r = consumer.Consume(TimeSpan.FromSeconds(5));
                if (r is { IsPartitionEOF: false } && r.Message.Value == i.ToString()) break;
            }

            samples.Add(watch.Elapsed.TotalMilliseconds);
        }

        samples.Sort();
        double P(double q) => samples[(int)Math.Min(samples.Count - 1, Math.Round(q * (samples.Count - 1)))];
        results.Add(("End-to-end latency", $"p50 {P(0.5):N1} ms, p99 {P(0.99):N1} ms", "produce (acks=all) until a waiting consumer has it, 200 messages"));
        Console.WriteLine($"End-to-end:        p50 {P(0.5):N1} ms   p95 {P(0.95):N1} ms   p99 {P(0.99):N1} ms");
        consumer.Close();
    }
}
finally
{
    await Call(HttpMethod.Delete, $"/v1/projects/{projectId}?confirm={Uri.EscapeDataString(ProjectName)}", key).ContinueWith(_ => { });
}

var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "data", "bench"));
Directory.CreateDirectory(dir);
var file = Path.Combine(dir, $"streams-{o["--label"]}.json");
File.WriteAllText(file, JsonSerializer.Serialize(new
{
    at = DateTime.UtcNow, cpus = Environment.ProcessorCount, os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
    results = results.Select(r => new { r.Name, r.Value, r.Note }),
}, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine($"Saved {file}");
return 0;
