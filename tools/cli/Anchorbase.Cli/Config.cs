using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Anchorbase.Cli;

/// <summary>One saved server and key.</summary>
public sealed class Profile
{
    public string Url { get; set; } = "";
    public string Key { get; set; } = "";
    public string? Kind { get; set; }
    public string? KeyName { get; set; }
    public string? Project { get; set; }
    public string? ProjectName { get; set; }
}

public sealed class ConfigFile
{
    public string? Current { get; set; }
    public SortedDictionary<string, Profile> Profiles { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Profiles live in ~/.anchorbase/config.json (or the folder in ANCHORBASE_CONFIG_DIR). The file holds keys, so only
/// its owner may read it: mode 600 on Linux and macOS, and on Windows an access list with only the current user.
/// </summary>
public sealed class ConfigStore(string folder)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string Folder { get; } = folder;
    public string FilePath => Path.Combine(Folder, "config.json");

    public static string DefaultFolder(Func<string, string?> env) =>
        env("ANCHORBASE_CONFIG_DIR") is { Length: > 0 } dir
            ? dir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".anchorbase");

    public ConfigFile Load()
    {
        if (!File.Exists(FilePath)) return new ConfigFile();
        try
        {
            var config = JsonSerializer.Deserialize<ConfigFile>(File.ReadAllText(FilePath), Options) ?? new ConfigFile();
            config.Profiles = new SortedDictionary<string, Profile>(config.Profiles ?? [], StringComparer.Ordinal);
            return config;
        }
        catch (JsonException e)
        {
            throw new CliException($"{FilePath} is not valid JSON: {e.Message}");
        }
    }

    public void Save(ConfigFile config)
    {
        Directory.CreateDirectory(Folder);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(Folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        // Written to a new file that is locked down first, then moved over the old one.
        var temp = FilePath + ".tmp";
        File.WriteAllText(temp, "");
        Restrict(temp);
        File.WriteAllText(temp, JsonSerializer.Serialize(config, Options));
        File.Move(temp, FilePath, overwrite: true);
        Restrict(FilePath);
    }

    private static void Restrict(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows()) RestrictWindows(path);
            else File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or PlatformNotSupportedException or InvalidOperationException)
        {
            // Best effort: the file still sits in the user's own folder.
        }
    }

    [SupportedOSPlatform("windows")]
    private static void RestrictWindows(string path)
    {
        var user = WindowsIdentity.GetCurrent().User;
        if (user is null) return;
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(security);
    }
}
