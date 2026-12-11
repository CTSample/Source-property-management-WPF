using System.Globalization;
using Microsoft.Data.Sqlite;
using PropertyInsurance.Core.Database;
using PropertyInsurance.Core.Security;

namespace PropertyInsurance.Core.Services;

public sealed class AdministrationService(
    SqliteConnectionFactory connections,
    PasswordHasher passwordHasher,
    TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public async Task<IReadOnlyList<UserAccountSummary>> GetUsersAsync(
        UserSession session,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator, UserRole.Auditor);
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT username, display_name, role, active,
                   CASE WHEN password_hash IS NULL THEN 0 ELSE 1 END,
                   failed_attempts, locked_until
            FROM users ORDER BY username LIMIT 250;
            """;
        var users = new List<UserAccountSummary>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            users.Add(new UserAccountSummary(
                reader.GetString(0),
                reader.GetString(1),
                Enum.Parse<UserRole>(reader.GetString(2)),
                reader.GetInt64(3) == 1,
                reader.GetInt64(4) == 1,
                reader.GetInt32(5),
                reader.IsDBNull(6)
                    ? null
                    : DateTimeOffset.Parse(reader.GetString(6), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
        }

        return users;
    }

    public async Task ResetUserPasswordAsync(
        UserSession session,
        string targetUser,
        string password,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator);
        PasswordHasher.ValidatePassword(password);
        var (salt, hash) = passwordHasher.CreateHash(password);
        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE users
            SET password_salt = $salt, password_hash = $hash, active = 1,
                failed_attempts = 0, locked_until = NULL, must_change_password = 1
            WHERE username = $user COLLATE NOCASE;
            """;
        command.Parameters.AddWithValue("$salt", salt);
        command.Parameters.AddWithValue("$hash", hash);
        command.Parameters.AddWithValue("$user", targetUser.Trim());
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new DomainValidationException("User account was not found.");
        }

        await AuditWriter.WriteAsync(
            connection,
            transaction,
            session.UserName,
            "ResetUserPassword",
            "User",
            targetUser.Trim(),
            details: "Temporary password set; change required at next sign-in.",
            cancellationToken: cancellationToken);
        transaction.Commit();
    }

    public async Task CreateUserAsync(
        UserSession session,
        string userName,
        string displayName,
        UserRole role,
        string temporaryPassword,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator);
        var normalizedUser = userName.Trim();
        var normalizedDisplay = displayName.Trim();
        if (normalizedUser.Length is < 3 or > 64 ||
            normalizedUser.Any(character => !(char.IsLetterOrDigit(character) || character is '.' or '_' or '-')) ||
            normalizedDisplay.Length is < 1 or > 100)
        {
            throw new DomainValidationException("User name or display name is invalid.");
        }

        var (salt, hash) = passwordHasher.CreateHash(temporaryPassword);
        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO users
                (username, display_name, role, password_salt, password_hash, active,
                 failed_attempts, locked_until, must_change_password, created_at)
            VALUES ($username, $display, $role, $salt, $hash, 1, 0, NULL, 1, $created);
            """;
        command.Parameters.AddWithValue("$username", normalizedUser);
        command.Parameters.AddWithValue("$display", normalizedDisplay);
        command.Parameters.AddWithValue("$role", role.ToString());
        command.Parameters.AddWithValue("$salt", salt);
        command.Parameters.AddWithValue("$hash", hash);
        command.Parameters.AddWithValue("$created", _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
            await AuditWriter.WriteAsync(
                connection,
                transaction,
                session.UserName,
                "CreateUser",
                "User",
                normalizedUser,
                details: $"Role={role}; password change required.",
                cancellationToken: cancellationToken);
            transaction.Commit();
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode == 19)
        {
            throw new DomainValidationException("A user account with this name already exists.");
        }
    }

    public async Task SetUserRoleAsync(
        UserSession session,
        string targetUser,
        UserRole role,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator);
        var target = targetUser.Trim();
        if (string.Equals(target, session.UserName, StringComparison.OrdinalIgnoreCase) &&
            role != UserRole.Administrator)
        {
            throw new DomainValidationException("Administrators cannot remove their own administrator role.");
        }

        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        if (role != UserRole.Administrator)
        {
            await EnsureAnotherActiveAdministratorAsync(connection, transaction, target, cancellationToken);
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE users SET role = $role WHERE username = $user COLLATE NOCASE;
            """;
        command.Parameters.AddWithValue("$role", role.ToString());
        command.Parameters.AddWithValue("$user", target);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new DomainValidationException("User account was not found.");
        }

        await AuditWriter.WriteAsync(
            connection,
            transaction,
            session.UserName,
            "ChangeUserRole",
            "User",
            target,
            details: $"Role={role}.",
            cancellationToken: cancellationToken);
        transaction.Commit();
    }

    public async Task SetUserActiveAsync(
        UserSession session,
        string targetUser,
        bool active,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator);
        var target = targetUser.Trim();
        if (string.Equals(target, session.UserName, StringComparison.OrdinalIgnoreCase) && !active)
        {
            throw new DomainValidationException("Administrators cannot deactivate their own signed-in account.");
        }

        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        if (!active)
        {
            await EnsureAnotherActiveAdministratorAsync(connection, transaction, target, cancellationToken);
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE users SET active = $active,
                failed_attempts = CASE WHEN $active = 1 THEN 0 ELSE failed_attempts END,
                locked_until = NULL
            WHERE username = $user COLLATE NOCASE;
            """;
        command.Parameters.AddWithValue("$active", active ? 1 : 0);
        command.Parameters.AddWithValue("$user", target);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new DomainValidationException("User account was not found.");
        }

        await AuditWriter.WriteAsync(
            connection,
            transaction,
            session.UserName,
            active ? "ActivateUser" : "DeactivateUser",
            "User",
            target,
            cancellationToken: cancellationToken);
        transaction.Commit();
    }

    public async Task<IReadOnlyList<AuditEvent>> SearchAuditAsync(
        UserSession session,
        DateOnly from,
        DateOnly to,
        string? userName = null,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator, UserRole.Auditor);
        if (to < from || to.DayNumber - from.DayNumber > 3660)
        {
            throw new DomainValidationException("Audit date range must be valid and no longer than ten years.");
        }

        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT audit_id, username, action, entity_type, entity_id, outcome, details, created_at
            FROM audit_events
            WHERE created_at >= $from AND created_at < $to
              AND ($user = '' OR username LIKE $user_pattern)
            ORDER BY created_at DESC LIMIT 500;
            """;
        command.Parameters.AddWithValue("$from", from.ToDateTime(TimeOnly.MinValue).ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$to", to.AddDays(1).ToDateTime(TimeOnly.MinValue).ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        var userTerm = userName?.Trim() ?? string.Empty;
        command.Parameters.AddWithValue("$user", userTerm);
        command.Parameters.AddWithValue("$user_pattern", $"%{userTerm}%");
        var events = new List<AuditEvent>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            events.Add(new AuditEvent(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6),
                DateTimeOffset.Parse(reader.GetString(7), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
        }

        return events;
    }

    public async Task UpdateConfigurationAsync(
        UserSession session,
        string key,
        string value,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator);
        var normalizedKey = key.Trim();
        var allowedRanges = new Dictionary<string, (int Min, int Max)>(StringComparer.Ordinal)
        {
            ["session_minutes"] = (5, 240),
            ["lockout_attempts"] = (3, 10),
            ["lockout_minutes"] = (5, 1440),
            ["referral_risk_score"] = (50, 100),
            ["claim_approval_cents"] = (10000, 100000000),
            ["billing_payment_limit"] = (10000, 100000000)
        };
        if (!allowedRanges.TryGetValue(normalizedKey, out var range) ||
            !int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ||
            parsed < range.Min || parsed > range.Max)
        {
            throw new DomainValidationException("Configuration key or value is outside the permitted range.");
        }

        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO app_config (config_key, config_value, updated_by, updated_at)
            VALUES ($key, $value, $user, $now)
            ON CONFLICT(config_key) DO UPDATE SET
                config_value = excluded.config_value,
                updated_by = excluded.updated_by,
                updated_at = excluded.updated_at;
            """;
        command.Parameters.AddWithValue("$key", normalizedKey);
        command.Parameters.AddWithValue("$value", parsed.ToString(CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$user", session.UserName);
        command.Parameters.AddWithValue("$now", _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(cancellationToken);
        await AuditWriter.WriteAsync(
            connection,
            transaction,
            session.UserName,
            "UpdateConfiguration",
            "Configuration",
            normalizedKey,
            details: $"Value={parsed}.",
            cancellationToken: cancellationToken);
        transaction.Commit();
    }

    public async Task<IReadOnlyList<ConfigurationEntry>> GetConfigurationAsync(
        UserSession session,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator, UserRole.Auditor);
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT config_key, config_value, COALESCE(updated_by, ''), updated_at
            FROM app_config ORDER BY config_key;
            """;
        var rows = new List<ConfigurationEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new ConfigurationEntry(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
        }

        return rows;
    }

    private static async Task EnsureAnotherActiveAdministratorAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string target,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT COUNT(*) FROM users
            WHERE active = 1 AND role = 'Administrator' AND username <> $target COLLATE NOCASE;
            """;
        command.Parameters.AddWithValue("$target", target);
        if (Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) < 1)
        {
            throw new DomainValidationException("At least one other active administrator must remain.");
        }
    }
}
