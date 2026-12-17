using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jint;
using Jint.Native;
using Jint.Runtime;

namespace Anchorbase.Api.Functions;

/// <summary>A request as a function sees it.</summary>
public sealed record FunctionRequest(string Method, string Path, IReadOnlyDictionary<string, string> Query, IReadOnlyDictionary<string, string> Headers, string? Body, string Trigger);

/// <summary>What a function answered, and what it logged on the way.</summary>
public sealed record FunctionResult(string Status, int StatusCode, IReadOnlyDictionary<string, string> Headers, string Body, string Logs, string? Error, int Ms);

/// <summary>
/// Runs one function in a fresh JavaScript engine (Jint): ES2023, no file system, no network but <c>fetch</c>, and no
/// .NET. Each run is held to its time limit, 64 MB of memory and a recursion depth. Everything the code can reach goes
/// through one host function, which answers in JSON: the engine never holds a .NET object.
/// </summary>
public static class FunctionRuntime
{
    /// <summary>
    /// The most a function may allocate in any one second. The engine can only count what a run allocates, not what it
    /// holds, so a limit on the total would stop long jobs that do ordinary work: this stops a runaway (a huge array, a
    /// string grown without end) while letting a job page through rows for minutes.
    /// </summary>
    private const long AllocationPerSecond = 256L * 1024 * 1024;
    private const int MaxLogs = 64 * 1024;

    /// <summary>What every function gets, before its own code runs.</summary>
    private const string Prelude = """
        'use strict';
        const __call = (op, args) => {
          const r = JSON.parse(__host(op, JSON.stringify(args === undefined ? null : args)));
          if (r && r.__error) { const e = new Error(r.__error); e.status = r.status; throw e; }
          return r;
        };
        const __fmt = (v) => { if (typeof v === 'string') return v; try { return JSON.stringify(v); } catch { return String(v); } };
        const __log = (level) => (...a) => { __host('log', JSON.stringify({ level, text: a.map(__fmt).join(' ') })); };
        globalThis.console = Object.freeze({ log: __log('log'), info: __log('info'), warn: __log('warn'), error: __log('error'), debug: __log('debug') });
        globalThis.secrets = Object.freeze(JSON.parse(__secretsJson));
        globalThis.Response = class Response {
          constructor(body, init) { init = init || {}; this.body = body === undefined || body === null ? '' : body; this.status = init.status || 200; this.headers = init.headers || {}; }
          static json(value, init) { init = init || {}; return new Response(JSON.stringify(value), { status: init.status, headers: Object.assign({ 'content-type': 'application/json' }, init.headers || {}) }); }
        };
        globalThis.fetch = async (url, init) => {
          init = init || {};
          const body = init.body === undefined || init.body === null || typeof init.body === 'string' ? init.body : JSON.stringify(init.body);
          const r = __call('fetch', { url: String(url), method: init.method || 'GET', headers: init.headers || {}, body });
          return { status: r.status, ok: r.status >= 200 && r.status < 300, headers: r.headers, text: async () => r.body, json: async () => JSON.parse(r.body) };
        };
        const __table = (name) => Object.freeze({
          list: async (options) => __call('list', Object.assign({ table: name }, options || {})),
          get: async (id) => __call('get', { table: name, id: String(id) }),
          insert: async (data, id) => __call('write', { table: name, op: 'create', id: id === undefined ? null : String(id), data }),
          update: async (id, data) => __call('write', { table: name, op: 'update', id: String(id), data }),
          delete: async (id) => __call('write', { table: name, op: 'delete', id: String(id) }),
        });
        globalThis.db = Object.freeze({ table: __table, from: __table, sql: async (query) => __call('sql', { query: String(query) }) });
        const __seconds = (d) => {
          if (typeof d === 'number') return Math.round(d);
          const m = /^\s*(\d+(?:\.\d+)?)\s*(ms|s|m|h|d|w)?\s*$/.exec(String(d));
          if (!m) throw new Error(`'${d}' is not a delay: use seconds, or a number with s, m, h, d or w ('90s', '15m', '3d').`);
          const n = Number(m[1]);
          return Math.round(n * { ms: 0.001, s: 1, m: 60, h: 3600, d: 86400, w: 604800 }[m[2] || 's']);
        };
        globalThis.jobs = Object.freeze({
          enqueue: async (fn, payload, options) => {
            options = options || {};
            const runAt = options.runAt === undefined || options.runAt === null ? null : (options.runAt instanceof Date ? options.runAt.toISOString() : String(options.runAt));
            return __call('enqueue', { function: String(fn), payload: payload === undefined ? null : payload, runAt,
              delaySeconds: options.delay === undefined || options.delay === null ? null : __seconds(options.delay),
              maxAttempts: options.maxAttempts === undefined ? null : options.maxAttempts, key: options.key === undefined || options.key === null ? null : String(options.key) });
          },
        });
        globalThis.streams = Object.freeze({
          publish: async (topic, value, options) => { options = options || {}; return __call('publish', { topic: String(topic), value: value === undefined ? null : value,
            key: options.key === undefined || options.key === null ? null : String(options.key), headers: options.headers || null, partition: options.partition === undefined ? null : options.partition }); },
        });
        globalThis.__run = async (handler, reqJson, ctxJson) => {
          if (typeof handler !== 'function') throw new Error('Export a function: export default async (req) => { ... }');
          const req = JSON.parse(reqJson);
          req.text = async () => req.body === null ? '' : req.body;
          req.json = async () => JSON.parse(req.body === null ? 'null' : req.body);
          const out = await handler(req, JSON.parse(ctxJson));
          if (out instanceof Response) {
            return JSON.stringify({ status: out.status, headers: out.headers, body: typeof out.body === 'string' ? out.body : JSON.stringify(out.body) });
          }
          if (out === undefined) return JSON.stringify({ status: 204, headers: {}, body: '' });
          return JSON.stringify({ status: 200, headers: { 'content-type': 'application/json' }, body: JSON.stringify(out) });
        };
        """;

    /// <summary>
    /// Runs <paramref name="code"/>'s default export with the request. <paramref name="host"/> answers the calls the code
    /// makes (db, fetch, sql) and returns JSON; it is called on the engine's own thread, one call at a time.
    /// </summary>
    public static FunctionResult Run(
        string code, FunctionRequest request, JsonObject context, IReadOnlyDictionary<string, string> secrets,
        int timeoutSeconds, Func<string, JsonNode?, CancellationToken, JsonNode?> host, CancellationToken ct)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        var logs = new StringBuilder();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        void Log(string level, string text)
        {
            if (logs.Length >= MaxLogs) return;
            var line = $"{DateTime.UtcNow:HH:mm:ss.fff} {level,-5} {text}\n";
            logs.Append(line.Length + logs.Length > MaxLogs ? line[..(MaxLogs - logs.Length)] : line);
        }

        string Host(string op, string argsJson)
        {
            try
            {
                if (op == "log")
                {
                    var entry = JsonNode.Parse(argsJson)!;
                    Log(entry["level"]?.GetValue<string>() ?? "log", entry["text"]?.GetValue<string>() ?? "");
                    return "null";
                }

                return host(op, JsonNode.Parse(argsJson), timeout.Token)?.ToJsonString() ?? "null";
            }
            catch (Infrastructure.ApiError e)
            {
                return new JsonObject { ["__error"] = e.Message, ["status"] = e.Status }.ToJsonString();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e) when (e is JsonException or HttpRequestException or InvalidOperationException or ArgumentException)
            {
                return new JsonObject { ["__error"] = e.Message }.ToJsonString();
            }
        }

        var engine = new Engine(o => o
            .TimeoutInterval(TimeSpan.FromSeconds(timeoutSeconds))
            .Constraint(new MemoryGuard())
            .LimitRecursion(256)
            .CancellationToken(timeout.Token));
        try
        {
            engine.SetValue("__host", new Func<string, string, string>(Host));
            engine.SetValue("__secretsJson", JsonSerializer.Serialize(secrets));
            engine.Execute(Prelude);
            engine.Modules.Add("function", code);
            var module = engine.Modules.Import("function");
            engine.SetValue("__handler", module.Get("default"));
            engine.SetValue("__reqJson", JsonSerializer.Serialize(new
            {
                method = request.Method, path = request.Path, query = request.Query, headers = request.Headers, body = request.Body, trigger = request.Trigger,
            }));
            engine.SetValue("__ctxJson", context.ToJsonString());
            var value = engine.Evaluate("__run(__handler, __reqJson, __ctxJson)").UnwrapIfPromise(TimeSpan.FromSeconds(timeoutSeconds));
            var answer = JsonNode.Parse(value.AsString())!.AsObject();
            var headers = (answer["headers"] as JsonObject ?? []).Where(kv => kv.Value is JsonValue)
                .ToDictionary(kv => kv.Key, kv => kv.Value!.ToString(), StringComparer.OrdinalIgnoreCase);
            var status = answer["status"]?.GetValue<int>() ?? 200;
            return new FunctionResult("ok", status is >= 100 and <= 599 ? status : 200, headers, answer["body"]?.GetValue<string>() ?? "", logs.ToString(), null, (int)started.ElapsedMilliseconds);
        }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException || e.GetType().Name is "ExecutionCanceledException")
        {
            return Failed("timeout", 504, $"The function ran longer than {timeoutSeconds} s and was stopped.");
        }
        catch (MemoryLimitExceededException e)
        {
            return Failed("error", 500, e.Message);
        }
        catch (RecursionDepthOverflowException)
        {
            return Failed("error", 500, "The function called itself too deeply and was stopped.");
        }
        catch (PromiseRejectedException e)
        {
            return Failed("error", 500, Describe(e.RejectedValue));
        }
        catch (JavaScriptException e)
        {
            return Failed("error", 500, e.Error.IsObject() ? Describe(e.Error) : e.Message);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Syntax errors, and anything else the engine refuses.
            return Failed("error", 500, e.Message);
        }

        FunctionResult Failed(string kind, int code, string error)
        {
            Log("error", error);
            return new FunctionResult(kind, code, new Dictionary<string, string>(), "", logs.ToString(), error, (int)started.ElapsedMilliseconds);
        }
    }

    private static string Describe(JsValue error)
    {
        if (error.IsObject())
        {
            var o = error.AsObject();
            var message = o.Get("message");
            var stack = o.Get("stack");
            if (!message.IsUndefined()) return stack.IsString() && stack.AsString().Length > 0 ? $"{message}\n{stack}" : message.ToString();
        }

        return error.ToString();
    }

    /// <summary>
    /// Stops a function that allocates more than <see cref="AllocationPerSecond"/> in a second, or runs while the server
    /// itself is short of memory (90% of what it may use), checked about every 100 ms.
    /// </summary>
    private sealed class MemoryGuard : Jint.Constraint
    {
        private long _windowStart;
        private long _windowBase;
        private long _checkedAt;

        public override void Reset()
        {
            _windowStart = _checkedAt = Environment.TickCount64;
            _windowBase = GC.GetAllocatedBytesForCurrentThread();
        }

        public override void Check()
        {
            var now = Environment.TickCount64;
            if (now - _checkedAt < 100) return;
            _checkedAt = now;
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            if (allocated - _windowBase > AllocationPerSecond)
                throw new MemoryLimitExceededException($"The function allocated more than {AllocationPerSecond / 1024 / 1024} MB in a second and was stopped.");
            if (now - _windowStart >= 1000)
            {
                _windowStart = now;
                _windowBase = allocated;
            }

            var info = GC.GetGCMemoryInfo();
            if (info.TotalAvailableMemoryBytes > 0 && GC.GetTotalMemory(false) > info.TotalAvailableMemoryBytes * 0.9)
                throw new MemoryLimitExceededException("The server ran short of memory, so the function was stopped.");
        }
    }
}
