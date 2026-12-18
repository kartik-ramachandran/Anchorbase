using Anchorbase.Api.Infrastructure;
using Jint;

namespace Anchorbase.Api.Functions;

/// <summary>
/// TypeScript for edge functions: types are stripped when a function is saved (with sucrase, run in a sandboxed engine
/// once per server), and the JavaScript that is left is what runs. Type errors are not checked here, as in Deno and
/// Node's own type stripping; run tsc in your editor or CI for that. Syntax errors are refused when saving.
/// </summary>
public static class TypeScript
{
    private static readonly Lazy<Engine> Compiler = new(() =>
    {
        using var stream = typeof(TypeScript).Assembly.GetManifestResourceStream("Anchorbase.Api.Functions.Vendor.sucrase.min.js")
                           ?? throw new InvalidOperationException("The TypeScript compiler is missing from the build.");
        using var reader = new StreamReader(stream);
        var engine = new Engine(o => o.LimitMemory(256_000_000).TimeoutInterval(TimeSpan.FromSeconds(10)));
        engine.Execute(reader.ReadToEnd());
        return engine;
    }, LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Lock Gate = new();

    public static readonly string[] Languages = ["javascript", "typescript"];

    /// <summary>The JavaScript for a TypeScript function. Throws a 422 that says where the syntax is wrong.</summary>
    public static string Compile(string source)
    {
        lock (Gate)
        {
            try
            {
                var engine = Compiler.Value;
                engine.SetValue("__source", source);
                return engine.Evaluate("AnchorbaseTs.transform(__source)").AsString();
            }
            catch (Jint.Runtime.JavaScriptException e)
            {
                throw new ApiError(422, "compile_error", $"TypeScript did not compile: {e.Message}");
            }
            finally
            {
                Compiler.Value.SetValue("__source", Jint.Native.JsValue.Undefined);
            }
        }
    }
}
