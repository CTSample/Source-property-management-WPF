using System.Globalization;
using Microsoft.Data.Sqlite;
using PropertyInsurance.Core.Database;
using PropertyInsurance.Core.Security;

namespace PropertyInsurance.Core.Services;

public sealed class ReinsuranceService(SqliteConnectionFactory connections, TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public async Task<IReadOnlyList<CessionSummary>> GetCessionsAsync(
        UserSession session,
        string? query = null,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator, UserRole.Underwriter, UserRole.Auditor);
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT treaty_code, policy_number, ceded_premium_cents, ceded_limit_cents, created_at
            FROM cessions
            WHERE ($query = '' OR treaty_code LIKE $pattern OR policy_number LIKE $pattern)
            ORDER BY created_at DESC LIMIT 500;
            """;
        var term = query?.Trim() ?? string.Empty;
        command.Parameters.AddWithValue("$query", term);
        command.Parameters.AddWithValue("$pattern", $"%{term}%");
        var rows = new List<CessionSummary>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new CessionSummary(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetInt64(2) / 100m,
                reader.GetInt64(3) / 100m,
                DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
        }

        return rows;
    }

    public async Task AddTreatyAsync(
        UserSession session,
        string treatyCode,
        string reinsurer,
        string treatyType,
        decimal retention,
        decimal limit,
        DateOnly effective,
        DateOnly expiration,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator, UserRole.Underwriter);
        var code = RequireText(treatyCode, "Treaty code", 32).ToUpperInvariant();
        var carrier = RequireText(reinsurer, "Reinsurer", 100);
        var type = treatyType.Trim();
        if (type is not ("QuotaShare" or "ExcessOfLoss" or "Facultative") ||
            retention < 0m || limit <= 0m || expiration < effective)
        {
            throw new DomainValidationException("Treaty type, limits, or effective dates are invalid.");
        }

        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO treaties
                (treaty_code, reinsurer, treaty_type, retention_cents, limit_cents,
                 effective_date, expiration_date, active)
            VALUES ($code, $reinsurer, $type, $retention, $limit, $effective, $expiration, 1);
            """;
        command.Parameters.AddWithValue("$code", code);
        command.Parameters.AddWithValue("$reinsurer", carrier);
        command.Parameters.AddWithValue("$type", type);
        command.Parameters.AddWithValue("$retention", ToCents(retention));
        command.Parameters.AddWithValue("$limit", ToCents(limit));
        command.Parameters.AddWithValue("$effective", effective.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$expiration", expiration.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(cancellationToken);
        await AuditWriter.WriteAsync(
            connection,
            transaction,
            session.UserName,
            "CreateTreaty",
            "Treaty",
            code,
            cancellationToken: cancellationToken);
        transaction.Commit();
    }

    private static string RequireText(string? value, string label, int limit)
    {
        var text = value?.Trim() ?? string.Empty;
        if (text.Length == 0 || text.Length > limit)
        {
            throw new DomainValidationException($"{label} is required and cannot exceed {limit} characters.");
        }

        return text;
    }

    private static long ToCents(decimal amount) =>
        checked((long)decimal.Round(amount * 100m, 0, MidpointRounding.AwayFromZero));
}
