namespace Anchorbase.Cli;

/// <summary>A wrong command line. Exits with 2.</summary>
public sealed class UsageException(string message) : Exception(message);

/// <summary>Something went wrong while running a command. Exits with 1.</summary>
public sealed class CliException(string message) : Exception(message);

/// <summary>
/// The command line, split into words and options. Options are <c>--name value</c>, <c>--name=value</c>, or a flag
/// with no value. Each command reads what it needs, then <see cref="Done"/> refuses anything it did not read.
/// </summary>
public sealed class Args
{
    /// <summary>Options that never take a value.</summary>
    private static readonly HashSet<string> Flags = new(StringComparer.Ordinal)
    {
        "json", "dry-run", "allow-drop", "upsert", "help", "follow", "version", "volumes",
    };

    private static readonly Dictionary<string, string> Short = new(StringComparer.Ordinal)
    {
        ["-o"] = "output", ["-h"] = "help", ["-f"] = "follow", ["-p"] = "profile", ["-l"] = "limit", ["-t"] = "table",
    };

    private readonly List<string> _words = [];
    private readonly Dictionary<string, List<string>> _options = new(StringComparer.Ordinal);
    private readonly HashSet<string> _read = new(StringComparer.Ordinal);
    private int _next;

    public Args(IEnumerable<string> argv)
    {
        var rest = false;
        foreach (var arg in argv)
        {
            if (rest) { _words.Add(arg); continue; }
            if (arg == "--") { rest = true; continue; }
            if (_pendingValueFor is { } pending)
            {
                Add(pending, arg);
                _pendingValueFor = null;
                continue;
            }

            string? name = null, value = null;
            if (arg.StartsWith("--", StringComparison.Ordinal) && arg.Length > 2)
            {
                var eq = arg.IndexOf('=');
                name = eq < 0 ? arg[2..] : arg[2..eq];
                if (eq >= 0) value = arg[(eq + 1)..];
            }
            else if (Short.TryGetValue(arg, out var longName))
            {
                name = longName;
            }

            if (name is null) { _words.Add(arg); continue; }
            if (Flags.Contains(name))
            {
                if (value is not null && value is not ("true" or "false"))
                    throw new UsageException($"--{name} takes no value.");
                Add(name, value ?? "true");
            }
            else if (value is not null) Add(name, value);
            else _pendingValueFor = name;
        }

        if (_pendingValueFor is { } missing) throw new UsageException($"--{missing} needs a value.");
    }

    private string? _pendingValueFor;

    private void Add(string name, string value)
    {
        if (!_options.TryGetValue(name, out var list)) _options[name] = list = [];
        list.Add(value);
    }

    public IReadOnlyList<string> Words => _words;

    /// <summary>The next word, or null when there are no more.</summary>
    public string? NextWord() => _next < _words.Count ? _words[_next++] : null;

    /// <summary>The next word, which the command cannot do without.</summary>
    public string Required(string what) => NextWord() ?? throw new UsageException($"Missing {what}.");

    public string? Option(string name)
    {
        _read.Add(name);
        return _options.TryGetValue(name, out var list) ? list[^1] : null;
    }

    public IReadOnlyList<string> Options(string name)
    {
        _read.Add(name);
        return _options.TryGetValue(name, out var list) ? list : [];
    }

    public bool Flag(string name)
    {
        _read.Add(name);
        return _options.TryGetValue(name, out var list) && list[^1] != "false";
    }

    public int? Int(string name, int min = 0, int max = int.MaxValue)
    {
        var text = Option(name);
        if (text is null) return null;
        if (!int.TryParse(text, out var n) || n < min || n > max)
            throw new UsageException($"--{name} must be a whole number from {min} to {max}.");
        return n;
    }

    public bool Has(string name) => _options.ContainsKey(name);

    /// <summary>Refuses options and words the command did not use.</summary>
    public void Done()
    {
        var unknown = _options.Keys.Where(k => !_read.Contains(k)).ToList();
        if (unknown.Count > 0) throw new UsageException($"Unknown option --{unknown[0]}.");
        if (_next < _words.Count) throw new UsageException($"Unexpected '{_words[_next]}'.");
    }
}
