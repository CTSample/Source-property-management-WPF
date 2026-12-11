using System.Globalization;
using Microsoft.Data.Sqlite;
using PropertyInsurance.Core.Database;
using PropertyInsurance.Core.Security;

namespace PropertyInsurance.Core.Services;

public sealed class BatchJobService(SqliteConnectionFactory connections, TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public static IReadOnlyList<string> JobNames =>
        ["expiration-renewal", "billing-reconciliation", "fraud-review", "reserve-diary"];

    public async Task<BatchRunSummary> RunAsync(
        UserSession session,
        string jobName,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator);
        if (!JobNames.Contains(jobName, StringComparer.Ordinal))
        {
            throw new DomainValidationException("Unknown job name.");
        }

        var started = _clock.GetUtcNow();
        var runId = await StartRunAsync(jobName, started, cancellationToken);
        try
        {
            var processed = jobName switch
            {
                "expiration-renewal" => await RunExpirationRenewalAsync(runId, cancellationToken),
                "billing-reconciliation" => await RunBillingReconciliationAsync(runId, cancellationToken),
                "fraud-review" => await RunFraudReviewAsync(runId, cancellationToken),
                "reserve-diary" => await RunReserveDiaryAsync(runId, cancellationToken),
                _ => throw new DomainValidationException("Unknown job name.")
            };
            await FinishRunAsync(runId, "Succeeded", processed, "Job completed.", _clock.GetUtcNow(), cancellationToken);
            await using var connection = await connections.OpenAsync(cancellationToken);
            await using var read = connection.CreateCommand();
            read.CommandText = """
                SELECT batch_run_id, job_name, status, started_at, completed_at, processed_count, message
                FROM batch_runs WHERE batch_run_id = $id;
                """;
            read.Parameters.AddWithValue("$id", runId);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new InvalidOperationException("Completed batch run could not be reloaded.");
            }

            return ReadRun(reader);
        }
        catch (Exception exception)
        {
            await FinishRunAsync(
                runId,
                "Failed",
                0,
                $"{exception.GetType().Name}: {exception.Message}",
                _clock.GetUtcNow(),
                CancellationToken.None);
            throw;
        }
    }

    public Task<BatchRunSummary> RunScheduledAsync(
        string jobName,
        CancellationToken cancellationToken = default)
    {
        var operatingSystemSession = new UserSession(
            "system.scheduler",
            "Local Windows Task Scheduler",
            UserRole.Administrator,
            _clock.GetUtcNow().AddMinutes(5));
        return RunAsync(operatingSystemSession, jobName, cancellationToken);
    }

    public async Task<IReadOnlyList<BatchRunSummary>> GetRecentRunsAsync(
        UserSession session,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator, UserRole.Auditor);
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT batch_run_id, job_name, status, started_at, completed_at, processed_count, message
            FROM batch_runs ORDER BY batch_run_id DESC LIMIT 100;
            """;
        var rows = new List<BatchRunSummary>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(ReadRun(reader));
        }

        return rows;
    }

    private async Task<long> StartRunAsync(
        string jobName,
        DateTimeOffset started,
        CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO batch_runs (job_name, status, started_at, message)
            VALUES ($job, 'Running', $started, 'Job started.');
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("$job", jobName);
        command.Parameters.AddWithValue("$started", started.ToString("O", CultureInfo.InvariantCulture));
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    private async Task<int> RunExpirationRenewalAsync(long runId, CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime.Date);
        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        var processed = 0;
        await using (var expired = connection.CreateCommand())
        {
            expired.Transaction = transaction;
            expired.CommandText = """
                SELECT policy_number FROM policies
                WHERE status = 'Active' AND expiration_date < $today;
                """;
            expired.Parameters.AddWithValue("$today", today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            await using var reader = await expired.ExecuteReaderAsync(cancellationToken);
            var ids = new List<string>();
            while (await reader.ReadAsync(cancellationToken))
            {
                ids.Add(reader.GetString(0));
            }

            await reader.DisposeAsync();
            foreach (var id in ids)
            {
                await using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = """
                    UPDATE policies SET status = 'Expired'
                    WHERE policy_number = $policy AND status = 'Active' AND expiration_date < $today;
                    """;
                update.Parameters.AddWithValue("$policy", id);
                update.Parameters.AddWithValue("$today", today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                if (await update.ExecuteNonQueryAsync(cancellationToken) == 1)
                {
                    await AddBatchItemAsync(connection, transaction, runId, "Policy", id, "Expired", cancellationToken);
                    processed++;
                }
            }
        }

        await using (var renewals = connection.CreateCommand())
        {
            renewals.Transaction = transaction;
            renewals.CommandText = """
                SELECT policy_number FROM policies
                WHERE status = 'Active' AND expiration_date >= $today
                  AND expiration_date <= $through
                  AND NOT EXISTS (
                    SELECT 1 FROM work_items w
                    WHERE w.entity_type = 'Policy' AND w.entity_id = policies.policy_number
                      AND w.title = 'Renewal review' AND w.status IN ('Open','InProgress'));
                """;
            renewals.Parameters.AddWithValue("$today", today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            renewals.Parameters.AddWithValue("$through", today.AddDays(60).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            await using var reader = await renewals.ExecuteReaderAsync(cancellationToken);
            var ids = new List<string>();
            while (await reader.ReadAsync(cancellationToken))
            {
                ids.Add(reader.GetString(0));
            }

            await reader.DisposeAsync();
            foreach (var id in ids)
            {
                await using var add = connection.CreateCommand();
                add.Transaction = transaction;
                add.CommandText = """
                    INSERT INTO work_items
                        (title, description, entity_type, entity_id, assigned_to, status, priority, due_date, created_by, created_at)
                    VALUES ('Renewal review', 'Review policy coverage and risk before expiration.',
                            'Policy', $policy, 'demo.underwriter1', 'Open', 'Normal', $due, 'demo.admin', $created);
                    """;
                add.Parameters.AddWithValue("$policy", id);
                add.Parameters.AddWithValue("$due", today.AddDays(30).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                add.Parameters.AddWithValue("$created", _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
                await add.ExecuteNonQueryAsync(cancellationToken);
                await AddBatchItemAsync(connection, transaction, runId, "Policy", id, "RenewalTaskCreated", cancellationToken);
                processed++;
            }
        }

        transaction.Commit();
        return processed;
    }

    private async Task<int> RunBillingReconciliationAsync(long runId, CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime.Date);
        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await using var select = connection.CreateCommand();
        select.Transaction = transaction;
        select.CommandText = """
            SELECT invoice_number, amount_due_cents, amount_paid_cents, status
            FROM invoices WHERE status <> 'Voided';
            """;
        await using var reader = await select.ExecuteReaderAsync(cancellationToken);
        var invoices = new List<(string Number, long Due, long Paid, string Status)>();
        while (await reader.ReadAsync(cancellationToken))
        {
            invoices.Add((reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetString(3)));
        }

        await reader.DisposeAsync();
        var processed = 0;
        foreach (var invoice in invoices)
        {
            var status = invoice.Paid >= invoice.Due
                ? "Paid"
                : invoice.Paid > 0
                    ? "Partial"
                    : await IsInvoiceOverdueAsync(connection, transaction, invoice.Number, today, cancellationToken)
                        ? "Overdue"
                        : "Open";
            if (status == invoice.Status)
            {
                continue;
            }

            await using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = """
                UPDATE invoices SET status = $status
                WHERE invoice_number = $invoice AND status = $old;
                """;
            update.Parameters.AddWithValue("$status", status);
            update.Parameters.AddWithValue("$invoice", invoice.Number);
            update.Parameters.AddWithValue("$old", invoice.Status);
            if (await update.ExecuteNonQueryAsync(cancellationToken) == 1)
            {
                await AddBatchItemAsync(connection, transaction, runId, "Invoice", invoice.Number, status, cancellationToken);
                processed++;
            }
        }

        transaction.Commit();
        return processed;
    }

    private async Task<int> RunFraudReviewAsync(long runId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await using var select = connection.CreateCommand();
        select.Transaction = transaction;
        select.CommandText = """
            SELECT c.claim_number, c.status, c.reserve_cents, p.coverage_limit_cents,
                   c.loss_description,
                   (SELECT COUNT(*) FROM claims c2
                    JOIN policies p2 ON p2.policy_number = c2.policy_number
                    WHERE p2.customer_id = p.customer_id)
            FROM claims c JOIN policies p ON p.policy_number = c.policy_number
            WHERE c.status NOT IN ('Closed','Settled');
            """;
        await using var reader = await select.ExecuteReaderAsync(cancellationToken);
        var claims = new List<(string Number, string Status, long Reserve, long Limit, string Description, long CustomerClaims)>();
        while (await reader.ReadAsync(cancellationToken))
        {
            claims.Add((reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetString(4), reader.GetInt64(5)));
        }

        await reader.DisposeAsync();
        var processed = 0;
        foreach (var claim in claims)
        {
            var score = 10 + (claim.CustomerClaims > 1 ? 35 : 0) +
                        (claim.Limit > 0 && claim.Reserve * 100 >= claim.Limit * 80 ? 25 : 0) +
                        (claim.Description.Contains("fire", StringComparison.OrdinalIgnoreCase) ? 15 : 0);
            score = Math.Clamp(score, 0, 100);
            var nextStatus = score >= 75 ? "FraudReview" : claim.Status == "FraudReview" ? "Investigating" : claim.Status;
            await using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = """
                UPDATE claims SET fraud_score = $score, status = $status
                WHERE claim_number = $claim AND status = $old;
                """;
            update.Parameters.AddWithValue("$score", score);
            update.Parameters.AddWithValue("$status", nextStatus);
            update.Parameters.AddWithValue("$claim", claim.Number);
            update.Parameters.AddWithValue("$old", claim.Status);
            if (await update.ExecuteNonQueryAsync(cancellationToken) == 1 && (score >= 75 || score != 10))
            {
                await AddBatchItemAsync(
                    connection,
                    transaction,
                    runId,
                    "Claim",
                    claim.Number,
                    score >= 75 ? $"FraudReview score={score}" : $"Scored={score}",
                    cancellationToken);
                processed++;
                if (score >= 75)
                {
                    await using var notification = connection.CreateCommand();
                    notification.Transaction = transaction;
                    notification.CommandText = """
                        INSERT INTO notifications (username, title, message, created_at)
                        VALUES ('demo.admin', 'Claim flagged for review', $message, $created);
                        """;
                    notification.Parameters.AddWithValue("$message", $"Claim {claim.Number} scored {score}.");
                    notification.Parameters.AddWithValue("$created", _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
                    await notification.ExecuteNonQueryAsync(cancellationToken);
                }
            }
        }

        transaction.Commit();
        return processed;
    }

    private async Task<int> RunReserveDiaryAsync(long runId, CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime.Date);
        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await using var select = connection.CreateCommand();
        select.Transaction = transaction;
        select.CommandText = """
            SELECT c.claim_number, c.reserve_cents
            FROM claims c
            WHERE c.status NOT IN ('Closed','Settled','FraudReview')
              AND NOT EXISTS (
                SELECT 1 FROM work_items w
                WHERE w.entity_type = 'Claim' AND w.entity_id = c.claim_number
                  AND w.title = 'Reserve review' AND w.status IN ('Open','InProgress'));
            """;
        await using var reader = await select.ExecuteReaderAsync(cancellationToken);
        var claims = new List<(string Number, long Reserve)>();
        while (await reader.ReadAsync(cancellationToken))
        {
            claims.Add((reader.GetString(0), reader.GetInt64(1)));
        }

        await reader.DisposeAsync();
        var processed = 0;
        foreach (var claim in claims)
        {
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO work_items
                    (title, description, entity_type, entity_id, assigned_to, status, priority, due_date, created_by, created_at)
                VALUES ('Reserve review', $description, 'Claim', $claim, 'demo.adjuster1',
                        'Open', $priority, $due, 'demo.admin', $created);
                """;
            insert.Parameters.AddWithValue("$description", $"Review current reserve of {claim.Reserve / 100m:0.00}.");
            insert.Parameters.AddWithValue("$claim", claim.Number);
            insert.Parameters.AddWithValue("$priority", claim.Reserve >= 5_000_000L ? "High" : "Normal");
            insert.Parameters.AddWithValue("$due", today.AddDays(7).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            insert.Parameters.AddWithValue("$created", _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
            await insert.ExecuteNonQueryAsync(cancellationToken);
            await AddBatchItemAsync(connection, transaction, runId, "Claim", claim.Number, "ReserveTaskCreated", cancellationToken);
            processed++;
        }

        transaction.Commit();
        return processed;
    }

    private async Task<bool> IsInvoiceOverdueAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string invoiceNumber,
        DateOnly today,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT due_date < $today FROM invoices WHERE invoice_number = $invoice;
            """;
        command.Parameters.AddWithValue("$today", today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$invoice", invoiceNumber);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) == 1;
    }

    private async Task FinishRunAsync(
        long runId,
        string status,
        int processed,
        string message,
        DateTimeOffset completed,
        CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE batch_runs
            SET status = $status, processed_count = $count, message = $message, completed_at = $completed
            WHERE batch_run_id = $id AND status = 'Running';
            """;
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$count", processed);
        command.Parameters.AddWithValue("$message", message.Length > 500 ? message[..500] : message);
        command.Parameters.AddWithValue("$completed", completed.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$id", runId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task AddBatchItemAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long runId,
        string entityType,
        string entityId,
        string outcome,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO batch_run_items
                (batch_run_id, entity_type, entity_id, outcome, details, created_at)
            VALUES ($run, $type, $id, $outcome, '', $created);
            """;
        command.Parameters.AddWithValue("$run", runId);
        command.Parameters.AddWithValue("$type", entityType);
        command.Parameters.AddWithValue("$id", entityId);
        command.Parameters.AddWithValue("$outcome", outcome);
        command.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static BatchRunSummary ReadRun(SqliteDataReader reader) =>
        new(
            reader.GetInt64(0),
            reader.GetString(1),
            reader.GetString(2),
            DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            reader.IsDBNull(4)
                ? null
                : DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            reader.GetInt32(5),
            reader.GetString(6));
}
