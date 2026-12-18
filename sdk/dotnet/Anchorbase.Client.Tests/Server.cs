using System.Security.Cryptography;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Xunit;

namespace Anchorbase.Client.Tests;

/// <summary>A row of the test table.</summary>
public sealed record Customer
{
    public string? Name { get; init; }
    public decimal? Credit { get; init; }
    public string? Status { get; init; }
    [JsonPropertyName("owner")] public string? OwnerId { get; init; }
}

/// <summary>
/// The tests run against a live server: ANCHORBASE_URL (default http://localhost:5310) and ANCHORBASE_ADMIN_KEY.
/// Each test class gets a new project with a customers table.
/// </summary>
public sealed class ProjectFixture : IAsyncLifetime
{
    public static readonly string Url = Environment.GetEnvironmentVariable("ANCHORBASE_URL") ?? "http://localhost:5310";
    public static readonly string? AdminKey = Environment.GetEnvironmentVariable("ANCHORBASE_ADMIN_KEY");

    public AnchorbaseClient Owner { get; private set; } = null!;
    public string ProjectId { get; private set; } = "";

    public async Task InitializeAsync()
    {
        if (string.IsNullOrEmpty(AdminKey)) throw new InvalidOperationException("Set ANCHORBASE_ADMIN_KEY to the server's platform admin key.");
        var made = (await AnchorbaseClient.CreateProjectAsync(Url, AdminKey, $"sdk-dotnet-{Guid.NewGuid():N}"[..20])).EnsureSuccess()!;
        ProjectId = made.Project.Id;
        Owner = new AnchorbaseClient(Url, made.OwnerKey.Secret);
        (await Owner.Collections.CreateAsync("customers",
        [
            new Field("name", "string", Required: true),
            new Field("credit", "number"),
            new Field("status", "string", Values: ["active", "on_hold", "closed"]),
            new Field("owner", "string"),
        ])).EnsureSuccess();
    }

    public Task DisposeAsync()
    {
        Owner.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>A six-digit authenticator code for a base32 secret.</summary>
    public static string Totp(string secret)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var bits = string.Concat(secret.TrimEnd('=').ToUpperInvariant().Select(c => Convert.ToString(alphabet.IndexOf(c), 2).PadLeft(5, '0')));
        var key = Enumerable.Range(0, bits.Length / 8).Select(i => Convert.ToByte(bits.Substring(i * 8, 8), 2)).ToArray();
        var counter = BitConverter.GetBytes(DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30);
        if (BitConverter.IsLittleEndian) Array.Reverse(counter);
        var h = HMACSHA1.HashData(key, counter);
        var o = h[^1] & 0xf;
        var n = ((h[o] & 0x7f) << 24) | (h[o + 1] << 16) | (h[o + 2] << 8) | h[o + 3];
        return (n % 1_000_000).ToString("D6");
    }

    /// <summary>The token from the newest emailed link to this address, from the server's development outbox page.</summary>
    public static async Task<string?> LinkTokenAsync(string email, string type)
    {
        using var http = new HttpClient();
        for (var i = 0; i < 20; i++)
        {
            var res = await http.GetAsync($"{Url}/dev/outbox");
            if (!res.IsSuccessStatusCode) return null;
            var html = await res.Content.ReadAsStringAsync();
            foreach (var article in html.Split("<article").Skip(1).Where(a => a.Contains(email)))
            {
                var m = Regex.Match(article, $"type={type}&amp;token=([^&\"<]+)");
                if (m.Success) return Uri.UnescapeDataString(m.Groups[1].Value);
            }

            await Task.Delay(100);
        }

        return null;
    }
}
