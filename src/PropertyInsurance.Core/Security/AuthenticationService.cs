using System.Globalization;
using Microsoft.Data.Sqlite;
using PropertyInsurance.Core.Database;
using PropertyInsurance.Core.Services;

namespace PropertyInsurance.Core.Security;

public sealed class AuthenticationService(
    SqliteConnectionFactory connections,
    PasswordHasher passwordHasher,
    TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public async Task BootstrapFirstAdministratorAsync(
        string userName,
        string displayName,
        string password,
        CancellationToken cancellationToken = default)
    {
        PasswordHasher.ValidatePassword(password);
        var normalizedUser = NormalizeUserName(userName);
        if (string.IsNullOrWhiteSpace(displayName))
        {
            throw new DomainValidationException("Display name is required.");
        }

        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await using var existing = connection.CreateCommand();
        existing.Transaction = transaction;
        existing.CommandText = "SELECT COUNT(*) FROM users WHERE active = 1;";
        if (Convert.ToInt64(await existing.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) > 0)
        {
            throw new DomainValidationException("An active account already exists; use the administration screen instead.");
        }

        await using var account = connection.CreateCommand();
        account.Transaction = transaction;
        account.CommandText = """
            SELECT role FROM users WHERE username = $username COLLATE NOCASE;
            """;
        account.Parameters.AddWithValue("$username", normalizedUser);
        var role = await account.ExecuteScalarAsync(cancellationToken) as string;
        if (role != UserRole.Administrator.ToString())
        {
            throw new DomainValidationException("Choose the seeded demo administrator account for first-time setup.");
        }

        var (salt, hash) = passwordHasher.CreateHash(password);
        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = """
            UPDATE users
            SET display_name = $display, password_salt = $salt, password_hash = $hash,
                active = 1, failed_attempts = 0, locked_until = NULL, must_change_password = 0
            WHERE username = $username COLLATE NOCASE AND active = 0;
            """;
        update.Parameters.AddWithValue("$display", displayName.Trim());
        update.Parameters.AddWithValue("$salt", salt);
        update.Parameters.AddWithValue("$hash", hash);
        update.Parameters.AddWithValue("$username", normalizedUser);
        if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new DomainValidationException("The selected administrator account is already active.");
        }

        await AuditWriter.WriteAsync(
            connection,
            transaction,
            normalizedUser,
            "BootstrapAdministrator",
            "User",
            normalizedUser,
            details: "First local administrator provisioned.",
            cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<UserSession> SignInAsync(
        string userName,
        string password,
        CancellationToken cancellationToken = default)
    {
        var normalizedUser = NormalizeUserName(userName);
        if (string.IsNullOrEmpty(password))
        {
            throw new AuthenticationException("User name or password is not valid.");
        }

        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await using var select = connection.CreateCommand();
        select.Transaction = transaction;
        select.CommandText = """
            SELECT display_name, role, password_salt, password_hash, active, failed_attempts, locked_until,
                   must_change_password
            FROM users WHERE username = $username COLLATE NOCASE;
            """;
        select.Parameters.AddWithValue("$username", normalizedUser);
        await using var reader = await select.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            await reader.DisposeAsync();
            await RecordDeniedAsync(connection, transaction, normalizedUser, "Unknown user.", cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            throw new AuthenticationException("User name or password is not valid.");
        }

        var displayName = reader.GetString(0);
        var roleText = reader.GetString(1);
        var salt = reader.IsDBNull(2) ? null : (byte[])reader[2];
        var expectedHash = reader.IsDBNull(3) ? null : (byte[])reader[3];
        var active = reader.GetInt64(4) == 1;
        var failedAttempts = reader.GetInt32(5);
        var lockedUntil = reader.IsDBNull(6)
            ? (DateTimeOffset?)null
            : DateTimeOffset.Parse(reader.GetString(6), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        var mustChangePassword = reader.GetInt64(7) == 1;
        await reader.DisposeAsync();

        var now = _clock.GetUtcNow();
        if (!active || salt is null || expectedHash is null)
        {
            await RecordDeniedAsync(connection, transaction, normalizedUser, "Inactive account.", cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            throw new AuthenticationException("This account is not active. Contact an administrator.");
        }

        if (lockedUntil is not null && lockedUntil > now)
        {
            await RecordDeniedAsync(connection, transaction, normalizedUser, "Locked account sign-in attempt.", cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            throw new AuthenticationException($"Account is locked until {lockedUntil.Value.LocalDateTime:g}.");
        }

        if (!passwordHasher.Verify(password, salt, expectedHash))
        {
            var attempts = lockedUntil is not null && lockedUntil <= now ? 0 : failedAttempts;
            attempts++;
            var limit = await ReadConfigIntAsync(connection, transaction, "lockout_attempts", 5, cancellationToken);
            var lockMinutes = await ReadConfigIntAsync(connection, transaction, "lockout_minutes", 15, cancellationToken);
            var lockUntil = attempts >= limit ? now.AddMinutes(lockMinutes).ToString("O", CultureInfo.InvariantCulture) : null;
            await using var failed = connection.CreateCommand();
            failed.Transaction = transaction;
            failed.CommandText = """
                UPDATE users SET failed_attempts = $attempts, locked_until = $locked
                WHERE username = $username COLLATE NOCASE;
                """;
            failed.Parameters.AddWithValue("$attempts", attempts);
            failed.Parameters.AddWithValue("$locked", (object?)lockUntil ?? DBNull.Value);
            failed.Parameters.AddWithValue("$username", normalizedUser);
            await failed.ExecuteNonQueryAsync(cancellationToken);
            await RecordDeniedAsync(connection, transaction, normalizedUser, "Invalid password.", cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            throw new AuthenticationException("User name or password is not valid.");
        }

        await using (var reset = connection.CreateCommand())
        {
            reset.Transaction = transaction;
            reset.CommandText = """
                UPDATE users SET failed_attempts = 0, locked_until = NULL
                WHERE username = $username COLLATE NOCASE;
                """;
            reset.Parameters.AddWithValue("$username", normalizedUser);
            await reset.ExecuteNonQueryAsync(cancellationToken);
        }

        var minutes = await ReadConfigIntAsync(connection, transaction, "session_minutes", 30, cancellationToken);
        var session = new UserSession(
            normalizedUser,
            displayName,
            Enum.Parse<UserRole>(roleText),
            now.AddMinutes(Math.Clamp(minutes, 5, 240)),
            mustChangePassword);
        await AuditWriter.WriteAsync(
            connection,
            transaction,
            normalizedUser,
            "SignIn",
            "Session",
            normalizedUser,
            cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return session;
    }

    public async Task<UserSession> ChangePasswordAsync(
        UserSession session,
        string currentPassword,
        string newPassword,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), Enum.GetValues<UserRole>());
        PasswordHasher.ValidatePassword(newPassword);
        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await using var query = connection.CreateCommand();
        query.Transaction = transaction;
        query.CommandText = """
            SELECT password_salt, password_hash FROM users
            WHERE username = $username COLLATE NOCASE AND active = 1;
            """;
        query.Parameters.AddWithValue("$username", session.UserName);
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken) || reader.IsDBNull(0) || reader.IsDBNull(1))
        {
            throw new AuthenticationException("User account is unavailable.");
        }

        var salt = (byte[])reader[0];
        var hash = (byte[])reader[1];
        await reader.DisposeAsync();
        if (!passwordHasher.Verify(currentPassword, salt, hash))
        {
            throw new AuthenticationException("Current password is not valid.");
        }

        if (string.Equals(currentPassword, newPassword, StringComparison.Ordinal))
        {
            throw new DomainValidationException("Choose a password that differs from the current password.");
        }

        var (newSalt, newHash) = passwordHasher.CreateHash(newPassword);
        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = """
            UPDATE users SET password_salt = $salt, password_hash = $hash,
                must_change_password = 0, failed_attempts = 0, locked_until = NULL
            WHERE username = $username COLLATE NOCASE AND active = 1;
            """;
        update.Parameters.AddWithValue("$salt", newSalt);
        update.Parameters.AddWithValue("$hash", newHash);
        update.Parameters.AddWithValue("$username", session.UserName);
        await update.ExecuteNonQueryAsync(cancellationToken);
        await AuditWriter.WriteAsync(
            connection,
            transaction,
            session.UserName,
            "ChangePassword",
            "User",
            session.UserName,
            cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return session with { MustChangePassword = false };
    }

    public async Task SignOutAsync(UserSession session, CancellationToken cancellationToken = default)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await AuditWriter.WriteAsync(
            connection,
            transaction,
            session.UserName,
            "SignOut",
            "Session",
            session.UserName,
            cancellationToken: cancellationToken);
        transaction.Commit();
    }

    private static async Task<int> ReadConfigIntAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string key,
        int fallback,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT config_value FROM app_config WHERE config_key = $key;";
        command.Parameters.AddWithValue("$key", key);
        var value = await command.ExecuteScalarAsync(cancellationToken) as string;
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : fallback;
    }

    private static async Task RecordDeniedAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string userName,
        string reason,
        CancellationToken cancellationToken)
    {
        await using var exists = connection.CreateCommand();
        exists.Transaction = transaction;
        exists.CommandText = "SELECT 1 FROM users WHERE username = $username COLLATE NOCASE;";
        exists.Parameters.AddWithValue("$username", userName);
        if (await exists.ExecuteScalarAsync(cancellationToken) is not null)
        {
            await AuditWriter.WriteAsync(
                connection,
                transaction,
                userName,
                "SignIn",
                "Session",
                userName,
                "Denied",
                reason,
                cancellationToken);
        }
    }

    private static string NormalizeUserName(string userName)
    {
        var normalized = userName.Trim();
        if (normalized.Length is < 3 or > 64 ||
            normalized.Any(character => !(char.IsLetterOrDigit(character) || character is '.' or '_' or '-')))
        {
            throw new DomainValidationException("User name must be 3–64 letters, numbers, dots, underscores, or hyphens.");
        }

        return normalized;
    }
}
