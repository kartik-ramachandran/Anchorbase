using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Anchorbase.Api.Accounts;

/// <summary>PBKDF2-SHA256 password hashes, stored as "pbkdf2-sha256$iterations$salt$hash".</summary>
public static class Passwords
{
    private const int SaltBytes = 16, HashBytes = 32;

    public static string Hash(string password, int iterations)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, HashBytes);
        return $"pbkdf2-sha256${iterations.ToString(CultureInfo.InvariantCulture)}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool Verify(string password, string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return false;
        var parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != "pbkdf2-sha256" || !int.TryParse(parts[1], CultureInfo.InvariantCulture, out var iterations)) return false;
        var salt = Convert.FromBase64String(parts[2]);
        var expected = Convert.FromBase64String(parts[3]);
        var actual = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    /// <summary>A hash to check against when there is no account, so a wrong email takes as long as a wrong password.</summary>
    public static string Decoy(int iterations) => _decoy ??= Hash(Guid.NewGuid().ToString(), iterations);

    private static string? _decoy;

    private static readonly HashSet<string> Common = new(StringComparer.OrdinalIgnoreCase)
    {
        "password", "password1", "password123", "123456789", "1234567890", "qwertyuiop", "iloveyou", "letmein123",
        "welcome123", "anchorbase", "supabase", "passw0rd", "administrator", "changeme123", "1q2w3e4r5t",
    };

    /// <summary>At least 10 characters, not a well-known password and not the email address.</summary>
    public static string? Problem(string? password, string email)
    {
        if (string.IsNullOrEmpty(password) || password.Length < 10) return "Use at least 10 characters.";
        if (password.Length > 200) return "Use at most 200 characters.";
        if (Common.Contains(password)) return "That password is too common. Choose another.";
        if (string.Equals(password, email, StringComparison.OrdinalIgnoreCase) || string.Equals(password, email.Split('@')[0], StringComparison.OrdinalIgnoreCase))
            return "Don't use your email address as your password.";
        return null;
    }
}
