using System.Globalization;
using Microsoft.Data.Sqlite;
using PropertyInsurance.Core.Database;
using PropertyInsurance.Core.Security;

namespace PropertyInsurance.Core.Services;

public sealed class ClaimsService(SqliteConnectionFactory connections, TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public async Task<string> ReportLossAsync(
        UserSession session,
        ClaimDraft draft,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator, UserRole.ServiceRepresentative);
        var description = RequireText(draft.LossDescription, "Loss description", 1000);
        if (draft.InitialReserve <= 0m)
        {
            throw new DomainValidationException("Initial reserve must be positive.");
        }

        var claimNumber = $"CLM-{Guid.NewGuid():N}"[..14].ToUpperInvariant();
        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await using var policy = connection.CreateCommand();
        policy.Transaction = transaction;
        policy.CommandText = """
            SELECT status, effective_date, expiration_date, coverage_limit_cents
            FROM policies WHERE policy_number = $policy;
            """;
        policy.Parameters.AddWithValue("$policy", draft.PolicyNumber);
        await using var reader = await policy.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new DomainValidationException("Policy was not found.");
        }

        var policyStatus = reader.GetString(0);
        var effective = DateOnly.Parse(reader.GetString(1), CultureInfo.InvariantCulture);
        var expires = DateOnly.Parse(reader.GetString(2), CultureInfo.InvariantCulture);
        var limit = reader.GetInt64(3);
        await reader.DisposeAsync();
        if (policyStatus != "Active" || draft.LossDate < effective || draft.LossDate > expires)
        {
            throw new DomainValidationException("Claim loss date must fall within an active policy period.");
        }

        var reserveCents = ToCents(draft.InitialReserve);
        if (reserveCents > limit)
        {
            throw new DomainValidationException("Initial reserve cannot exceed the policy coverage limit.");
        }

        var now = _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
        await using (var claim = connection.CreateCommand())
        {
            claim.Transaction = transaction;
            claim.CommandText = """
                INSERT INTO claims
                    (claim_number, policy_number, status, loss_date, loss_description, reserve_cents,
                     created_by, created_at)
                VALUES ($claim, $policy, 'Open', $loss, $description, $reserve, $user, $created);
                """;
            claim.Parameters.AddWithValue("$claim", claimNumber);
            claim.Parameters.AddWithValue("$policy", draft.PolicyNumber);
            claim.Parameters.AddWithValue("$loss", draft.LossDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            claim.Parameters.AddWithValue("$description", description);
            claim.Parameters.AddWithValue("$reserve", reserveCents);
            claim.Parameters.AddWithValue("$user", session.UserName);
            claim.Parameters.AddWithValue("$created", now);
            await claim.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var reserve = connection.CreateCommand())
        {
            reserve.Transaction = transaction;
            reserve.CommandText = """
                INSERT INTO claim_reserves
                    (claim_number, amount_cents, reason, created_by, created_at)
                VALUES ($claim, $amount, 'Initial loss estimate', $user, $created);
                """;
            reserve.Parameters.AddWithValue("$claim", claimNumber);
            reserve.Parameters.AddWithValue("$amount", reserveCents);
            reserve.Parameters.AddWithValue("$user", session.UserName);
            reserve.Parameters.AddWithValue("$created", now);
            await reserve.ExecuteNonQueryAsync(cancellationToken);
        }

        await AddActivityCoreAsync(
            connection,
            transaction,
            claimNumber,
            "FirstNotice",
            "First notice of loss recorded.",
            session.UserName,
            now,
            cancellationToken);
        await AuditWriter.WriteAsync(
            connection,
            transaction,
            session.UserName,
            "ReportLoss",
            "Claim",
            claimNumber,
            details: $"Policy={draft.PolicyNumber}.",
            cancellationToken: cancellationToken);
        transaction.Commit();
        return claimNumber;
    }

    public async Task<IReadOnlyList<Claim>> SearchAsync(
        UserSession session,
        string? query = null,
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
            SELECT claim_number, policy_number, status, loss_date, loss_description,
                   COALESCE(assigned_adjuster, ''), reserve_cents, paid_cents
            FROM claims
            WHERE ($query = '' OR claim_number LIKE $pattern OR policy_number LIKE $pattern OR status LIKE $pattern)
            ORDER BY loss_date DESC
            LIMIT 250;
            """;
        var term = query?.Trim() ?? string.Empty;
        command.Parameters.AddWithValue("$query", term);
        command.Parameters.AddWithValue("$pattern", $"%{term}%");
        var rows = new List<Claim>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new Claim(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                DateOnly.Parse(reader.GetString(3), CultureInfo.InvariantCulture),
                reader.GetString(4),
                reader.GetString(5),
                FromCents(reader.GetInt64(6)),
                FromCents(reader.GetInt64(7))));
        }

        return rows;
    }

    public async Task AssignAsync(
        UserSession session,
        string claimNumber,
        string adjuster,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator, UserRole.Adjuster);
        var userName = RequireText(adjuster, "Adjuster username", 64);
        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await using var user = connection.CreateCommand();
        user.Transaction = transaction;
        user.CommandText = """
            SELECT COUNT(*) FROM users
            WHERE username = $username COLLATE NOCASE AND active = 1 AND role IN ('Adjuster','Administrator');
            """;
        user.Parameters.AddWithValue("$username", userName);
        if (Convert.ToInt64(await user.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) != 1)
        {
            throw new DomainValidationException("Select an active adjuster or administrator account.");
        }

        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = """
            UPDATE claims SET assigned_adjuster = $user
            WHERE claim_number = $claim AND status NOT IN ('Closed','Settled');
            """;
        update.Parameters.AddWithValue("$user", userName);
        update.Parameters.AddWithValue("$claim", claimNumber);
        if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new DomainValidationException("Claim was not found or is already closed.");
        }

        await AddActivityCoreAsync(
            connection,
            transaction,
            claimNumber,
            "Assignment",
            $"Assigned to {userName}.",
            session.UserName,
            _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture),
            cancellationToken);
        await AuditWriter.WriteAsync(
            connection,
            transaction,
            session.UserName,
            "AssignClaim",
            "Claim",
            claimNumber,
            cancellationToken: cancellationToken);
        transaction.Commit();
    }

    public async Task AddActivityAsync(
        UserSession session,
        string claimNumber,
        string activityType,
        string note,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator, UserRole.Adjuster);
        var type = RequireText(activityType, "Activity type", 40);
        var text = RequireText(note, "Activity note", 1000);
        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await AddActivityCoreAsync(
            connection,
            transaction,
            claimNumber,
            type,
            text,
            session.UserName,
            _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture),
            cancellationToken);
        await AuditWriter.WriteAsync(
            connection,
            transaction,
            session.UserName,
            "AddClaimActivity",
            "Claim",
            claimNumber,
            details: type,
            cancellationToken: cancellationToken);
        transaction.Commit();
    }

    public async Task SetReserveAsync(
        UserSession session,
        string claimNumber,
        decimal amount,
        string reason,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator, UserRole.Adjuster);
        var reserveCents = ToCents(amount);
        var note = RequireText(reason, "Reserve reason", 300);
        if (reserveCents <= 0)
        {
            throw new DomainValidationException("Reserve must be a positive amount.");
        }

        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await using var claim = connection.CreateCommand();
        claim.Transaction = transaction;
        claim.CommandText = """
            SELECT c.status, c.paid_cents, p.coverage_limit_cents
            FROM claims c JOIN policies p ON p.policy_number = c.policy_number
            WHERE c.claim_number = $claim;
            """;
        claim.Parameters.AddWithValue("$claim", claimNumber);
        await using var reader = await claim.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new DomainValidationException("Claim was not found.");
        }

        var status = reader.GetString(0);
        var paid = reader.GetInt64(1);
        var coverage = reader.GetInt64(2);
        await reader.DisposeAsync();
        if (status is "Closed" or "Settled" || reserveCents < paid || reserveCents > coverage)
        {
            throw new DomainValidationException("Reserve must cover paid amounts and remain within policy limits on an open claim.");
        }

        var approvalThreshold = await ReadConfigIntAsync(connection, transaction, "claim_approval_cents", 5_000_000, cancellationToken);
        if (reserveCents >= approvalThreshold && session.Role != UserRole.Administrator)
        {
            throw new AuthorizationException("Reserves at or above the configured approval threshold require an administrator.");
        }

        var now = _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
        await using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = """
                UPDATE claims SET reserve_cents = $reserve, status = 'Reserved'
                WHERE claim_number = $claim;
                """;
            update.Parameters.AddWithValue("$reserve", reserveCents);
            update.Parameters.AddWithValue("$claim", claimNumber);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var reserve = connection.CreateCommand())
        {
            reserve.Transaction = transaction;
            reserve.CommandText = """
                INSERT INTO claim_reserves
                    (claim_number, amount_cents, reason, approved_by, created_by, created_at)
                VALUES ($claim, $amount, $reason, $approver, $user, $created);
                """;
            reserve.Parameters.AddWithValue("$claim", claimNumber);
            reserve.Parameters.AddWithValue("$amount", reserveCents);
            reserve.Parameters.AddWithValue("$reason", note);
            reserve.Parameters.AddWithValue("$approver", reserveCents >= 5_000_000L ? session.UserName : DBNull.Value);
            reserve.Parameters.AddWithValue("$user", session.UserName);
            reserve.Parameters.AddWithValue("$created", now);
            await reserve.ExecuteNonQueryAsync(cancellationToken);
        }

        await AddActivityCoreAsync(connection, transaction, claimNumber, "Reserve", note, session.UserName, now, cancellationToken);
        await AuditWriter.WriteAsync(connection, transaction, session.UserName, "SetClaimReserve", "Claim", claimNumber, cancellationToken: cancellationToken);
        transaction.Commit();
    }

    public async Task<string> IssuePaymentAsync(
        UserSession session,
        string claimNumber,
        decimal amount,
        string payee,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator, UserRole.Adjuster);
        var cents = ToCents(amount);
        var payeeName = RequireText(payee, "Payee", 120);
        if (cents <= 0)
        {
            throw new DomainValidationException("Claim payment must be positive.");
        }

        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await using var claim = connection.CreateCommand();
        claim.Transaction = transaction;
        claim.CommandText = """
            SELECT c.status, c.reserve_cents, c.paid_cents
            FROM claims c WHERE c.claim_number = $claim;
            """;
        claim.Parameters.AddWithValue("$claim", claimNumber);
        await using var reader = await claim.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new DomainValidationException("Claim was not found.");
        }

        var status = reader.GetString(0);
        var reserve = reader.GetInt64(1);
        var alreadyPaid = reader.GetInt64(2);
        await reader.DisposeAsync();
        var approvalThreshold = await ReadConfigIntAsync(connection, transaction, "claim_approval_cents", 5_000_000, cancellationToken);
        if (cents > approvalThreshold && session.Role != UserRole.Administrator)
        {
            throw new AuthorizationException("Payments above the configured approval threshold require an administrator.");
        }

        if (status is "Closed" or "Settled" or "FraudReview" || alreadyPaid + cents > reserve)
        {
            throw new DomainValidationException("Payment exceeds the remaining reserve or claim is not payable.");
        }

        var reference = $"CLMP-{Guid.NewGuid():N}"[..16].ToUpperInvariant();
        var now = _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
        await using (var payment = connection.CreateCommand())
        {
            payment.Transaction = transaction;
            payment.CommandText = """
                INSERT INTO claim_payments
                    (claim_number, amount_cents, payee, reference, status, created_by, created_at)
                VALUES ($claim, $amount, $payee, $reference, 'Issued', $user, $created);
                """;
            payment.Parameters.AddWithValue("$claim", claimNumber);
            payment.Parameters.AddWithValue("$amount", cents);
            payment.Parameters.AddWithValue("$payee", payeeName);
            payment.Parameters.AddWithValue("$reference", reference);
            payment.Parameters.AddWithValue("$user", session.UserName);
            payment.Parameters.AddWithValue("$created", now);
            await payment.ExecuteNonQueryAsync(cancellationToken);
        }

        var totalPaid = alreadyPaid + cents;
        var nextStatus = totalPaid == reserve ? "Settled" : "Approved";
        await using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = "UPDATE claims SET paid_cents = $paid, status = $status WHERE claim_number = $claim;";
            update.Parameters.AddWithValue("$paid", totalPaid);
            update.Parameters.AddWithValue("$status", nextStatus);
            update.Parameters.AddWithValue("$claim", claimNumber);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await AddActivityCoreAsync(
            connection,
            transaction,
            claimNumber,
            "Payment",
            $"Payment {reference} issued.",
            session.UserName,
            now,
            cancellationToken);
        await AuditWriter.WriteAsync(
            connection,
            transaction,
            session.UserName,
            "IssueClaimPayment",
            "Claim",
            claimNumber,
            details: reference,
            cancellationToken: cancellationToken);
        transaction.Commit();
        return reference;
    }

    public async Task CloseAsync(
        UserSession session,
        string claimNumber,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator, UserRole.Adjuster);
        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await using var close = connection.CreateCommand();
        close.Transaction = transaction;
        close.CommandText = """
            UPDATE claims SET status = 'Closed'
            WHERE claim_number = $claim AND status = 'Settled';
            """;
        close.Parameters.AddWithValue("$claim", claimNumber);
        if (await close.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new DomainValidationException("Only a fully settled claim can be closed.");
        }

        var now = _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
        await AddActivityCoreAsync(connection, transaction, claimNumber, "Closure", "Claim closed after settlement.", session.UserName, now, cancellationToken);
        await AuditWriter.WriteAsync(connection, transaction, session.UserName, "CloseClaim", "Claim", claimNumber, cancellationToken: cancellationToken);
        transaction.Commit();
    }

    public async Task<long> OpenSubrogationCaseAsync(
        UserSession session,
        string claimNumber,
        string liableParty,
        decimal estimatedRecovery,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator, UserRole.Adjuster);
        var liable = RequireText(liableParty, "Liable party", 160);
        var estimateCents = ToCents(estimatedRecovery);
        if (estimateCents <= 0)
        {
            throw new DomainValidationException("Estimated recovery must be positive.");
        }

        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await using var claim = connection.CreateCommand();
        claim.Transaction = transaction;
        claim.CommandText = "SELECT status, paid_cents FROM claims WHERE claim_number = $claim;";
        claim.Parameters.AddWithValue("$claim", claimNumber);
        await using var reader = await claim.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new DomainValidationException("Claim was not found.");
        }

        var status = reader.GetString(0);
        var paidCents = reader.GetInt64(1);
        await reader.DisposeAsync();
        if (status == "FraudReview" || paidCents == 0 || estimateCents > paidCents)
        {
            throw new DomainValidationException(
                "A subrogation case requires a non-fraud claim with payments and an estimate no greater than the paid amount.");
        }

        var now = _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO subrogation_cases
                (claim_number, liable_party, estimated_recovery_cents, status, opened_by, created_at)
            VALUES ($claim, $liable, $estimate, 'Open', $user, $created);
            SELECT last_insert_rowid();
            """;
        insert.Parameters.AddWithValue("$claim", claimNumber);
        insert.Parameters.AddWithValue("$liable", liable);
        insert.Parameters.AddWithValue("$estimate", estimateCents);
        insert.Parameters.AddWithValue("$user", session.UserName);
        insert.Parameters.AddWithValue("$created", now);
        var subrogationId = Convert.ToInt64(
            await insert.ExecuteScalarAsync(cancellationToken),
            CultureInfo.InvariantCulture);
        await AddActivityCoreAsync(
            connection,
            transaction,
            claimNumber,
            "Subrogation",
            $"Recovery case opened for {liable}; estimated {FromCents(estimateCents):0.00}.",
            session.UserName,
            now,
            cancellationToken);
        await AuditWriter.WriteAsync(
            connection,
            transaction,
            session.UserName,
            "OpenSubrogationCase",
            "Claim",
            claimNumber,
            details: $"SubrogationId={subrogationId}.",
            cancellationToken: cancellationToken);
        transaction.Commit();
        return subrogationId;
    }

    public async Task<IReadOnlyList<SubrogationCase>> GetSubrogationCasesAsync(
        UserSession session,
        string? claimNumber = null,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(
            session,
            _clock.GetUtcNow(),
            UserRole.Administrator,
            UserRole.ServiceRepresentative,
            UserRole.Adjuster,
            UserRole.Auditor);
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT subrogation_id, claim_number, liable_party,
                   estimated_recovery_cents, recovered_cents, status
            FROM subrogation_cases
            WHERE ($claim = '' OR claim_number = $claim)
            ORDER BY created_at DESC
            LIMIT 250;
            """;
        command.Parameters.AddWithValue("$claim", claimNumber?.Trim() ?? string.Empty);
        var rows = new List<SubrogationCase>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new SubrogationCase(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                FromCents(reader.GetInt64(3)),
                FromCents(reader.GetInt64(4)),
                reader.GetString(5)));
        }

        return rows;
    }

    public async Task<string> RecordRecoveryAsync(
        UserSession session,
        long subrogationId,
        decimal amount,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator, UserRole.Adjuster);
        var cents = ToCents(amount);
        if (cents <= 0)
        {
            throw new DomainValidationException("Recovery amount must be positive.");
        }

        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await using var current = connection.CreateCommand();
        current.Transaction = transaction;
        current.CommandText = """
            SELECT claim_number, estimated_recovery_cents, recovered_cents, status
            FROM subrogation_cases WHERE subrogation_id = $id;
            """;
        current.Parameters.AddWithValue("$id", subrogationId);
        await using var reader = await current.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new DomainValidationException("Subrogation case was not found.");
        }

        var claimNumber = reader.GetString(0);
        var estimateCents = reader.GetInt64(1);
        var recoveredCents = reader.GetInt64(2);
        var status = reader.GetString(3);
        await reader.DisposeAsync();
        if (status != "Open" || recoveredCents + cents > estimateCents)
        {
            throw new DomainValidationException("Recovery exceeds the remaining estimate or the case is already complete.");
        }

        var reference = $"REC-{Guid.NewGuid():N}"[..16].ToUpperInvariant();
        var now = _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
        var totalRecovered = recoveredCents + cents;
        await using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = """
                UPDATE subrogation_cases
                SET recovered_cents = $recovered, status = $status
                WHERE subrogation_id = $id AND status = 'Open'
                    AND recovered_cents + $amount <= estimated_recovery_cents;
                """;
            update.Parameters.AddWithValue("$recovered", totalRecovered);
            update.Parameters.AddWithValue("$status", totalRecovered == estimateCents ? "Recovered" : "Open");
            update.Parameters.AddWithValue("$id", subrogationId);
            update.Parameters.AddWithValue("$amount", cents);
            if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new DomainValidationException("Recovery could not be recorded because the case changed.");
            }
        }

        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO claim_recoveries
                    (subrogation_id, amount_cents, reference, received_by, created_at)
                VALUES ($id, $amount, $reference, $user, $created);
                """;
            insert.Parameters.AddWithValue("$id", subrogationId);
            insert.Parameters.AddWithValue("$amount", cents);
            insert.Parameters.AddWithValue("$reference", reference);
            insert.Parameters.AddWithValue("$user", session.UserName);
            insert.Parameters.AddWithValue("$created", now);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await AddActivityCoreAsync(
            connection,
            transaction,
            claimNumber,
            "Recovery",
            $"Recovery {reference} received for {FromCents(cents):0.00}.",
            session.UserName,
            now,
            cancellationToken);
        await AuditWriter.WriteAsync(
            connection,
            transaction,
            session.UserName,
            "RecordClaimRecovery",
            "Claim",
            claimNumber,
            details: reference,
            cancellationToken: cancellationToken);
        transaction.Commit();
        return reference;
    }

    public async Task FlagForFraudReviewAsync(
        UserSession session,
        string claimNumber,
        string reason,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator, UserRole.Adjuster);
        var note = RequireText(reason, "Fraud review reason", 500);
        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = """
            UPDATE claims SET status = 'FraudReview'
            WHERE claim_number = $claim
                AND status IN ('Open','Investigating','Reserved','Approved');
            """;
        update.Parameters.AddWithValue("$claim", claimNumber);
        if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new DomainValidationException("Only an active, not-yet-settled claim can be referred for fraud review.");
        }

        var now = _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
        await AddActivityCoreAsync(
            connection,
            transaction,
            claimNumber,
            "FraudReview",
            note,
            session.UserName,
            now,
            cancellationToken);
        await AuditWriter.WriteAsync(
            connection,
            transaction,
            session.UserName,
            "FlagClaimForFraudReview",
            "Claim",
            claimNumber,
            cancellationToken: cancellationToken);
        transaction.Commit();
    }

    public async Task<IReadOnlyList<(string Type, string Note, DateTimeOffset CreatedAt)>> GetActivitiesAsync(
        UserSession session,
        string claimNumber,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(
            session,
            _clock.GetUtcNow(),
            UserRole.Administrator,
            UserRole.ServiceRepresentative,
            UserRole.Underwriter,
            UserRole.Adjuster,
            UserRole.Auditor);
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT activity_type, note, created_at FROM claim_activities
            WHERE claim_number = $claim ORDER BY created_at;
            """;
        command.Parameters.AddWithValue("$claim", claimNumber);
        var rows = new List<(string, string, DateTimeOffset)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add((
                reader.GetString(0),
                reader.GetString(1),
                DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
        }

        return rows;
    }

    private static async Task AddActivityCoreAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string claimNumber,
        string type,
        string note,
        string userName,
        string createdAt,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO claim_activities (claim_number, activity_type, note, created_by, created_at)
            SELECT $claim, $type, $note, $user, $created
            WHERE EXISTS (SELECT 1 FROM claims WHERE claim_number = $claim);
            """;
        command.Parameters.AddWithValue("$claim", claimNumber);
        command.Parameters.AddWithValue("$type", type);
        command.Parameters.AddWithValue("$note", note);
        command.Parameters.AddWithValue("$user", userName);
        command.Parameters.AddWithValue("$created", createdAt);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new DomainValidationException("Claim was not found.");
        }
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
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : fallback;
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

    private static decimal FromCents(long amount) => amount / 100m;
}
