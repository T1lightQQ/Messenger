using System.Security.Cryptography;

namespace Messenger.Server.Data;

/// <summary>
/// Хеширование паролей PBKDF2 с солью (ТЗ 3.2, занятие 4):
/// соль — 16 байт RandomNumberGenerator; хеш — Rfc2898DeriveBytes.Pbkdf2,
/// 100 000 итераций, SHA256, 32 байта; в БД — Base64.
/// Проверка — пересчёт с той же солью и сравнение через FixedTimeEquals.
/// </summary>
public static class PasswordHasher
{
    private const int SaltSize = 16;      // байт
    private const int KeySize = 32;       // байт
    private const int Iterations = 100_000;

    /// <summary>Создаёт соль и хеш пароля; возвращает Base64-строки для хранения в БД.</summary>
    public static (string HashBase64, string SaltBase64) Hash(string password)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(SaltSize);
        byte[] hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, KeySize);
        return (Convert.ToBase64String(hash), Convert.ToBase64String(salt));
    }

    /// <summary>Проверяет пароль: пересчитывает хеш с той же солью и сравнивает за постоянное время.</summary>
    public static bool Verify(string password, string storedHashBase64, string storedSaltBase64)
    {
        byte[] salt = Convert.FromBase64String(storedSaltBase64);
        byte[] storedHash = Convert.FromBase64String(storedHashBase64);
        byte[] actualHash = Rfc2898DeriveBytes.Pbkdf2(
            password, salt, Iterations, HashAlgorithmName.SHA256, storedHash.Length);
        return CryptographicOperations.FixedTimeEquals(actualHash, storedHash);
    }
}