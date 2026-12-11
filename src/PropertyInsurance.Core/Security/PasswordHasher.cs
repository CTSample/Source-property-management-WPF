using System.Security.Cryptography;

namespace PropertyInsurance.Core.Security;

public sealed class PasswordHasher
{
    public const int Iterations = 600_000;
    private const int SaltLength = 16;
    private const int HashLength = 32;

    public (byte[] Salt, byte[] Hash) CreateHash(string password)
    {
        ValidatePassword(password);
        var salt = RandomNumberGenerator.GetBytes(SaltLength);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, HashLength);
        return (salt, hash);
    }

    public bool Verify(string password, byte[] salt, byte[] expectedHash)
    {
        if (salt.Length < SaltLength || expectedHash.Length != HashLength)
        {
            return false;
        }

        var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, HashLength);
        return CryptographicOperations.FixedTimeEquals(actual, expectedHash);
    }

    public static void ValidatePassword(string password)
    {
        if (password.Length < 12 ||
            !password.Any(char.IsUpper) ||
            !password.Any(char.IsLower) ||
            !password.Any(char.IsDigit) ||
            password.All(char.IsWhiteSpace))
        {
            throw new DomainValidationException(
                "Password must contain at least 12 characters with uppercase, lowercase, and numeric characters.");
        }
    }
}
