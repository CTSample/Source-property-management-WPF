using System.Globalization;
using Microsoft.Data.Sqlite;
using PropertyInsurance.Core.Database;
using PropertyInsurance.Core.Security;

namespace PropertyInsurance.Core.Services;

public sealed class UnderwritingService(SqliteConnectionFactory connections, TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public async Task<IReadOnlyList<ReferralRow>> GetReferralQueueAsync(
        UserSession session,
        string status = "Open",
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator, UserRole.Underwriter);
        if (status is not ("Open" or "Approved" or "Declined" or "All"))
        {
            throw new DomainValidationException("Referral status filter is invalid.");
        }

        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT r.referral_id, r.policy_number, c.first_name || ' ' || c.last_name,
                   r.reason, r.status, r.created_at
            FROM underwriting_referrals r
            JOIN policies p ON p.policy_number = r.policy_number
            JOIN customers c ON c.customer_id = p.customer_id
            WHERE ($status = 'All' OR r.status = $status)
            ORDER BY CASE r.status WHEN 'Open' THEN 0 ELSE 1 END, r.created_at
            LIMIT 250;
            """;
        command.Parameters.AddWithValue("$status", status);
        var rows = new List<ReferralRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new ReferralRow(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                DateTimeOffset.Parse(reader.GetString(5), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
        }

        return rows;
    }

    public async Task<IReadOnlyList<TreatySummary>> GetTreatiesAsync(
        UserSession session,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(
            session,
            _clock.GetUtcNow(),
            UserRole.Administrator,
            UserRole.Underwriter,
            UserRole.Auditor);
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT treaty_code, reinsurer, treaty_type, retention_cents, limit_cents, active
            FROM treaties ORDER BY treaty_code;
            """;
        var rows = new List<TreatySummary>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new TreatySummary(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                FromCents(reader.GetInt64(3)),
                FromCents(reader.GetInt64(4)),
                reader.GetInt64(5) == 1));
        }

        return rows;
    }

    public async Task<IReadOnlyList<MoratoriumEntry>> GetMoratoriumsAsync(
        UserSession session,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator, UserRole.Underwriter, UserRole.Auditor);
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT moratorium_id, state, peril, starts_on, ends_on, active, reason
            FROM moratoriums ORDER BY active DESC, starts_on DESC LIMIT 250;
            """;
        var rows = new List<MoratoriumEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new MoratoriumEntry(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                DateOnly.Parse(reader.GetString(3), CultureInfo.InvariantCulture),
                DateOnly.Parse(reader.GetString(4), CultureInfo.InvariantCulture),
                reader.GetInt64(5) == 1,
                reader.GetString(6)));
        }

        return rows;
    }

    public async Task AddMoratoriumAsync(
        UserSession session,
        string state,
        string peril,
        DateOnly startsOn,
        DateOnly endsOn,
        string reason,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator, UserRole.Underwriter);
        var normalizedState = state.Trim().ToUpperInvariant();
        var normalizedPeril = peril.Trim();
        var normalizedReason = reason.Trim();
        if (normalizedState.Length != 2 || normalizedPeril.Length is < 2 or > 40 ||
            normalizedReason.Length is < 4 or > 300 || endsOn < startsOn)
        {
            throw new DomainValidationException("State, peril, date range, or moratorium reason is invalid.");
        }

        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO moratoriums (state, peril, starts_on, ends_on, active, reason)
            VALUES ($state, $peril, $starts, $ends, 1, $reason);
            """;
        command.Parameters.AddWithValue("$state", normalizedState);
        command.Parameters.AddWithValue("$peril", normalizedPeril);
        command.Parameters.AddWithValue("$starts", startsOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$ends", endsOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$reason", normalizedReason);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await AuditWriter.WriteAsync(
            connection,
            transaction,
            session.UserName,
            "CreateMoratorium",
            "Underwriting",
            $"{normalizedState}-{normalizedPeril}",
            details: normalizedReason,
            cancellationToken: cancellationToken);
        transaction.Commit();
    }

    public async Task DeactivateMoratoriumAsync(
        UserSession session,
        long moratoriumId,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator, UserRole.Underwriter);
        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE moratoriums SET active = 0 WHERE moratorium_id = $id AND active = 1;";
        command.Parameters.AddWithValue("$id", moratoriumId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new DomainValidationException("Active moratorium was not found.");
        }

        await AuditWriter.WriteAsync(
            connection,
            transaction,
            session.UserName,
            "DeactivateMoratorium",
            "Underwriting",
            moratoriumId.ToString(CultureInfo.InvariantCulture),
            cancellationToken: cancellationToken);
        transaction.Commit();
    }

    private static decimal FromCents(long amount) => amount / 100m;
}
