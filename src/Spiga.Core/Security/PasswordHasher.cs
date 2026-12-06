using System.Security.Cryptography;

namespace Spiga.Core.Security;

// PBKDF2-SHA256, random 16-byte salt, stored as
// "pbkdf2-sha256$<iterations>$<salt b64>$<hash b64>" so the cost can be
// raised later without invalidating existing passwords.
public static class PasswordHasher
{
    private const string Scheme = "pbkdf2-sha256";
    private const int Iterations = 210_000;
    private const int SaltSize = 16;
    private const int HashSize = 32;

    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, HashSize);
        return $"{Scheme}${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    // Never verifies a stored value that could not have come from Hash: an
    // empty hash would make Pbkdf2 return an empty array, and two empty arrays
    // compare equal, so ANY password would be accepted (fail open). A
    // corrupted cost must refuse the sign-in, not throw out of it.
    private const int MinIterations = 1_000;
    private const int MinSaltSize = 8;
    private const int MinHashSize = 16;

    public static bool Verify(string password, string stored)
    {
        if (password is null || string.IsNullOrEmpty(stored))
            return false;
        var parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != Scheme || !int.TryParse(parts[1], out var iterations) || iterations < MinIterations)
            return false;
        try
        {
            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            if (salt.Length < MinSaltSize || expected.Length < MinHashSize)
                return false;
            var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or CryptographicException)
        {
            return false;
        }
    }

    // Spent on unknown logins so a wrong login and a wrong password take
    // the same time (no way to probe which accounts exist).
    internal static readonly string Decoy = Hash(Guid.NewGuid().ToString());

    // Temporary password given by an administrator: 12 characters from an
    // alphabet without look-alikes (0/O, 1/l/I).
    public static string GenerateTemporary()
    {
        const string alphabet = "ABCDEFGHJKMNPQRSTUVWXYZabcdefghjkmnpqrstuvwxyz23456789";
        Span<char> chars = stackalloc char[12];
        for (var i = 0; i < chars.Length; i++)
            chars[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        return new string(chars);
    }
}
