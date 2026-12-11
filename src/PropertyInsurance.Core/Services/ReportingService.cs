using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using PropertyInsurance.Core.Database;
using PropertyInsurance.Core.Security;

namespace PropertyInsurance.Core.Services;

public sealed class ReportingService(SqliteConnectionFactory connections, TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public async Task<DashboardSummary> GetDashboardAsync(
        UserSession session,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(
            session,
            _clock.GetUtcNow(),
            UserRole.Administrator,
            UserRole.ServiceRepresentative,
            UserRole.Underwriter,
            UserRole.Adjuster,
            UserRole.BillingClerk,
            UserRole.Auditor);
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
                (SELECT COUNT(*) FROM policies WHERE status = 'Active'),
                (SELECT COUNT(*) FROM claims WHERE status NOT IN ('Closed','Settled')),
                (SELECT COUNT(*) FROM underwriting_referrals WHERE status = 'Open'),
                (SELECT COALESCE(SUM(amount_due_cents - amount_paid_cents), 0)
                    FROM invoices WHERE status NOT IN ('Paid','Voided')),
                (SELECT COUNT(*) FROM work_items WHERE status IN ('Open','InProgress'));
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException("Dashboard query returned no result.");
        }

        return new DashboardSummary(
            reader.GetInt64(0),
            reader.GetInt64(1),
            reader.GetInt64(2),
            reader.GetInt64(3) / 100m,
            reader.GetInt64(4),
            _clock.GetUtcNow());
    }

    public async Task<IReadOnlyList<ReportRow>> GetReportAsync(
        UserSession session,
        string reportName,
        DateOnly from,
        DateOnly to,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(
            session,
            _clock.GetUtcNow(),
            UserRole.Administrator,
            UserRole.ServiceRepresentative,
            UserRole.Underwriter,
            UserRole.Adjuster,
            UserRole.BillingClerk,
            UserRole.Auditor);
        if (to < from || to.DayNumber - from.DayNumber > 3660)
        {
            throw new DomainValidationException("Choose a valid report range of ten years or less.");
        }

        return reportName switch
        {
            "PolicyProduction" => await PolicyProductionAsync(from, to, cancellationToken),
            "ClaimsLoss" => await ClaimsLossAsync(from, to, cancellationToken),
            "BillingReceivable" => await BillingReceivableAsync(from, to, cancellationToken),
            "Operational" => await OperationalAsync(from, to, cancellationToken),
            _ => throw new DomainValidationException("Select a supported report.")
        };
    }

    public async Task ExportCsvAsync(
        UserSession session,
        string reportName,
        DateOnly from,
        DateOnly to,
        string filePath,
        CancellationToken cancellationToken = default)
    {
        var rows = await GetReportAsync(session, reportName, from, to, cancellationToken);
        var fullPath = Path.GetFullPath(filePath);
        var directory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new DomainValidationException("Choose a valid export path.");
        }

        Directory.CreateDirectory(directory);
        await using var stream = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        await writer.WriteLineAsync("Label,Category,Amount,Status");
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = string.Join(
                ',',
                EscapeCsv(row.Label),
                EscapeCsv(row.Category),
                EscapeCsv(row.Amount.ToString("0.00", CultureInfo.InvariantCulture)),
                EscapeCsv(row.Status));
            await writer.WriteLineAsync(line);
        }
    }

    private async Task<IReadOnlyList<ReportRow>> PolicyProductionAsync(
        DateOnly from,
        DateOnly to,
        CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT p.policy_number, p.status, p.annual_premium_cents, c.first_name || ' ' || c.last_name
            FROM policies p JOIN customers c ON c.customer_id = p.customer_id
            WHERE p.created_at >= $from AND p.created_at < $to
            ORDER BY p.created_at DESC LIMIT 1000;
            """;
        AddDateParameters(command, from, to);
        var rows = new List<ReportRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new ReportRow(reader.GetString(0), reader.GetString(3), reader.GetInt64(2) / 100m, reader.GetString(1)));
        }

        return rows;
    }

    private async Task<IReadOnlyList<ReportRow>> ClaimsLossAsync(
        DateOnly from,
        DateOnly to,
        CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT c.claim_number, c.status, c.paid_cents, c.reserve_cents
            FROM claims c
            WHERE c.created_at >= $from AND c.created_at < $to
            ORDER BY c.created_at DESC LIMIT 1000;
            """;
        AddDateParameters(command, from, to);
        var rows = new List<ReportRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new ReportRow(
                reader.GetString(0),
                "Paid / reserve",
                reader.GetInt64(2) / 100m,
                $"{reader.GetString(1)}; Reserve={reader.GetInt64(3) / 100m:0.00}"));
        }

        return rows;
    }

    private async Task<IReadOnlyList<ReportRow>> BillingReceivableAsync(
        DateOnly from,
        DateOnly to,
        CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT invoice_number, status, amount_due_cents, amount_paid_cents
            FROM invoices
            WHERE due_date >= $from_date AND due_date <= $to_date
            ORDER BY due_date DESC LIMIT 1000;
            """;
        command.Parameters.AddWithValue("$from_date", from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$to_date", to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        var rows = new List<ReportRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new ReportRow(
                reader.GetString(0),
                "Receivable",
                (reader.GetInt64(2) - reader.GetInt64(3)) / 100m,
                reader.GetString(1)));
        }

        return rows;
    }

    private async Task<IReadOnlyList<ReportRow>> OperationalAsync(
        DateOnly from,
        DateOnly to,
        CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT job_name, status, processed_count, message
            FROM batch_runs
            WHERE started_at >= $from AND started_at < $to
            ORDER BY started_at DESC LIMIT 500;
            """;
        AddDateParameters(command, from, to);
        var rows = new List<ReportRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new ReportRow(
                reader.GetString(0),
                $"{reader.GetInt64(2)} items",
                0m,
                $"{reader.GetString(1)}: {reader.GetString(3)}"));
        }

        return rows;
    }

    private static void AddDateParameters(SqliteCommand command, DateOnly from, DateOnly to)
    {
        command.Parameters.AddWithValue("$from", from.ToDateTime(TimeOnly.MinValue).ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$to", to.AddDays(1).ToDateTime(TimeOnly.MinValue).ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
    }

    private static string EscapeCsv(string value)
    {
        var cell = value;
        if (cell.Length > 0 && cell[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            cell = "'" + cell;
        }

        return '"' + cell.Replace("\"", "\"\"", StringComparison.Ordinal) + '"';
    }
}
