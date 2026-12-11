using System.Globalization;
using Microsoft.Data.Sqlite;
using PropertyInsurance.Core.Database;
using PropertyInsurance.Core.Security;

namespace PropertyInsurance.Core.Services;

public sealed class BillingService(SqliteConnectionFactory connections, TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public async Task<IReadOnlyList<Invoice>> SearchInvoicesAsync(
        UserSession session,
        string? query = null,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(
            session,
            _clock.GetUtcNow(),
            UserRole.Administrator,
            UserRole.ServiceRepresentative,
            UserRole.BillingClerk,
            UserRole.Auditor);
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT invoice_number, policy_number, due_date, amount_due_cents, amount_paid_cents, status
            FROM invoices
            WHERE ($query = '' OR invoice_number LIKE $pattern OR policy_number LIKE $pattern OR status LIKE $pattern)
            ORDER BY due_date DESC
            LIMIT 250;
            """;
        var term = query?.Trim() ?? string.Empty;
        command.Parameters.AddWithValue("$query", term);
        command.Parameters.AddWithValue("$pattern", $"%{term}%");
        var invoices = new List<Invoice>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            invoices.Add(new Invoice(
                reader.GetString(0),
                reader.GetString(1),
                DateOnly.Parse(reader.GetString(2), CultureInfo.InvariantCulture),
                FromCents(reader.GetInt64(3)),
                FromCents(reader.GetInt64(4)),
                reader.GetString(5)));
        }

        return invoices;
    }

    public Task<string> RecordPaymentAsync(
        UserSession session,
        string invoiceNumber,
        decimal amount,
        string paymentMethod,
        CancellationToken cancellationToken = default) =>
        RecordPaymentCoreAsync(session, invoiceNumber, amount, paymentMethod, null, cancellationToken);

    public Task<string> RecordInstallmentPaymentAsync(
        UserSession session,
        long installmentId,
        decimal amount,
        string paymentMethod,
        CancellationToken cancellationToken = default) =>
        RecordPaymentCoreAsync(session, string.Empty, amount, paymentMethod, installmentId, cancellationToken);

    private async Task<string> RecordPaymentCoreAsync(
        UserSession session,
        string invoiceNumber,
        decimal amount,
        string paymentMethod,
        long? installmentId,
        CancellationToken cancellationToken)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator, UserRole.BillingClerk);
        var cents = ToCents(amount);
        var method = paymentMethod.Trim();
        if (cents <= 0 || method is not ("ACH" or "Check" or "Cash" or "CardToken"))
        {
            throw new DomainValidationException("Payment must be positive and use ACH, Check, Cash, or a tokenized card.");
        }

        var reference = $"BILL-{Guid.NewGuid():N}"[..16].ToUpperInvariant();
        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        if (installmentId is not null)
        {
            await using var installment = connection.CreateCommand();
            installment.Transaction = transaction;
            installment.CommandText = """
                SELECT p.invoice_number, i.amount_cents, i.status
                FROM payment_plan_installments i
                JOIN payment_plans p ON p.payment_plan_id = i.payment_plan_id
                WHERE i.installment_id = $id AND p.status = 'Active';
                """;
            installment.Parameters.AddWithValue("$id", installmentId.Value);
            await using var installmentReader = await installment.ExecuteReaderAsync(cancellationToken);
            if (!await installmentReader.ReadAsync(cancellationToken))
            {
                throw new DomainValidationException("Active payment plan installment was not found.");
            }

            invoiceNumber = installmentReader.GetString(0);
            var installmentAmount = installmentReader.GetInt64(1);
            var installmentStatus = installmentReader.GetString(2);
            await installmentReader.DisposeAsync();
            if (installmentStatus != "Scheduled" || installmentAmount != cents)
            {
                throw new DomainValidationException("Payment must match an unpaid installment amount exactly.");
            }
        }

        var approvalLimit = await ReadConfigIntAsync(connection, transaction, "billing_payment_limit", 25_000_000, cancellationToken);
        if (cents > approvalLimit && session.Role != UserRole.Administrator)
        {
            throw new AuthorizationException("Payments above the configured approval limit require an administrator.");
        }

        var paid = await ReadInvoicePaymentAsync(connection, transaction, invoiceNumber, cancellationToken);
        if (paid.Status is "Paid" or "Voided" || paid.AmountDue - paid.AmountPaid < cents)
        {
            throw new DomainValidationException("Payment exceeds the invoice balance or invoice is closed.");
        }

        var newPaid = checked(paid.AmountPaid + cents);
        var newStatus = newPaid == paid.AmountDue ? "Paid" : "Partial";
        var now = _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
        await using (var payment = connection.CreateCommand())
        {
            payment.Transaction = transaction;
            payment.CommandText = """
                INSERT INTO billing_payments
                    (invoice_number, amount_cents, payment_method, reference, status, posted_by, created_at)
                VALUES ($invoice, $amount, $method, $reference, 'Posted', $user, $created);
                """;
            payment.Parameters.AddWithValue("$invoice", invoiceNumber);
            payment.Parameters.AddWithValue("$amount", cents);
            payment.Parameters.AddWithValue("$method", method);
            payment.Parameters.AddWithValue("$reference", reference);
            payment.Parameters.AddWithValue("$user", session.UserName);
            payment.Parameters.AddWithValue("$created", now);
            await payment.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = """
                UPDATE invoices
                SET amount_paid_cents = $paid, status = $status
                WHERE invoice_number = $invoice
                  AND amount_paid_cents = $old_paid
                  AND amount_paid_cents + $amount <= amount_due_cents;
                """;
            update.Parameters.AddWithValue("$paid", newPaid);
            update.Parameters.AddWithValue("$status", newStatus);
            update.Parameters.AddWithValue("$invoice", invoiceNumber);
            update.Parameters.AddWithValue("$old_paid", paid.AmountPaid);
            update.Parameters.AddWithValue("$amount", cents);
            if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new DomainValidationException("Invoice balance changed; refresh and retry the payment.");
            }
        }

        if (installmentId is not null)
        {
            await using var markPaid = connection.CreateCommand();
            markPaid.Transaction = transaction;
            markPaid.CommandText = """
                UPDATE payment_plan_installments
                SET status = 'Paid', paid_at = $now
                WHERE installment_id = $id AND status = 'Scheduled';
                """;
            markPaid.Parameters.AddWithValue("$now", now);
            markPaid.Parameters.AddWithValue("$id", installmentId.Value);
            if (await markPaid.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new DomainValidationException("Installment changed before payment was applied.");
            }

            await using var updatePlan = connection.CreateCommand();
            updatePlan.Transaction = transaction;
            updatePlan.CommandText = """
                UPDATE payment_plans SET status = 'Complete'
                WHERE payment_plan_id = (
                    SELECT payment_plan_id FROM payment_plan_installments WHERE installment_id = $id
                )
                AND NOT EXISTS (
                    SELECT 1 FROM payment_plan_installments
                    WHERE payment_plan_id = (
                        SELECT payment_plan_id FROM payment_plan_installments WHERE installment_id = $id
                    ) AND status <> 'Paid'
                );
                """;
            updatePlan.Parameters.AddWithValue("$id", installmentId.Value);
            await updatePlan.ExecuteNonQueryAsync(cancellationToken);
        }

        await AuditWriter.WriteAsync(
            connection,
            transaction,
            session.UserName,
            "RecordBillingPayment",
            "Invoice",
            invoiceNumber,
            details: $"Reference={reference}; AmountCents={cents}.",
            cancellationToken: cancellationToken);
        transaction.Commit();
        return reference;
    }

    public async Task<long> CreatePaymentPlanAsync(
        UserSession session,
        string invoiceNumber,
        int installmentCount,
        DateOnly firstDueDate,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator, UserRole.BillingClerk);
        if (installmentCount is < 2 or > 12 || firstDueDate < DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime.Date))
        {
            throw new DomainValidationException("Payment plans require 2-12 installments and a future or current first due date.");
        }

        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        var invoice = await ReadInvoicePaymentAsync(connection, transaction, invoiceNumber, cancellationToken);
        var remaining = invoice.AmountDue - invoice.AmountPaid;
        if (invoice.Status is "Paid" or "Voided" || remaining <= 0)
        {
            throw new DomainValidationException("Invoice has no outstanding balance for a payment plan.");
        }

        var now = _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
        long planId;
        await using (var plan = connection.CreateCommand())
        {
            plan.Transaction = transaction;
            plan.CommandText = """
                INSERT INTO payment_plans (invoice_number, installment_count, status, created_by, created_at)
                VALUES ($invoice, $count, 'Active', $user, $created);
                SELECT last_insert_rowid();
                """;
            plan.Parameters.AddWithValue("$invoice", invoiceNumber);
            plan.Parameters.AddWithValue("$count", installmentCount);
            plan.Parameters.AddWithValue("$user", session.UserName);
            plan.Parameters.AddWithValue("$created", now);
            planId = Convert.ToInt64(await plan.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        }

        var baseAmount = remaining / installmentCount;
        var remainder = remaining % installmentCount;
        await using var installment = connection.CreateCommand();
        installment.Transaction = transaction;
        installment.CommandText = """
            INSERT INTO payment_plan_installments
                (payment_plan_id, sequence_number, due_date, amount_cents, status)
            VALUES ($plan, $sequence, $due, $amount, 'Scheduled');
            """;
        for (var index = 1; index <= installmentCount; index++)
        {
            installment.Parameters.Clear();
            installment.Parameters.AddWithValue("$plan", planId);
            installment.Parameters.AddWithValue("$sequence", index);
            installment.Parameters.AddWithValue("$due", firstDueDate.AddMonths(index - 1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            installment.Parameters.AddWithValue("$amount", baseAmount + (index == installmentCount ? remainder : 0));
            await installment.ExecuteNonQueryAsync(cancellationToken);
        }

        await AuditWriter.WriteAsync(
            connection,
            transaction,
            session.UserName,
            "CreatePaymentPlan",
            "Invoice",
            invoiceNumber,
            details: $"Installments={installmentCount}; RemainingCents={remaining}.",
            cancellationToken: cancellationToken);
        transaction.Commit();
        return planId;
    }

    public async Task<IReadOnlyList<PaymentPlanInstallment>> GetInstallmentsAsync(
        UserSession session,
        string? invoiceNumber = null,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(
            session,
            _clock.GetUtcNow(),
            UserRole.Administrator,
            UserRole.ServiceRepresentative,
            UserRole.BillingClerk,
            UserRole.Auditor);
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT i.installment_id, p.invoice_number, i.sequence_number, i.due_date, i.amount_cents, i.status
            FROM payment_plan_installments i
            JOIN payment_plans p ON p.payment_plan_id = i.payment_plan_id
            WHERE ($invoice = '' OR p.invoice_number = $invoice)
            ORDER BY i.due_date DESC, i.sequence_number LIMIT 500;
            """;
        command.Parameters.AddWithValue("$invoice", invoiceNumber?.Trim() ?? string.Empty);
        var rows = new List<PaymentPlanInstallment>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new PaymentPlanInstallment(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetInt32(2),
                DateOnly.Parse(reader.GetString(3), CultureInfo.InvariantCulture),
                FromCents(reader.GetInt64(4)),
                reader.GetString(5)));
        }

        return rows;
    }

    public async Task<IReadOnlyList<CommissionSummary>> GetCommissionsAsync(
        UserSession session,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(
            session,
            _clock.GetUtcNow(),
            UserRole.Administrator,
            UserRole.BillingClerk,
            UserRole.Auditor);
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT commission_id, policy_number, producer, commission_rate, amount_cents, status, created_at
            FROM commissions ORDER BY created_at DESC LIMIT 500;
            """;
        var rows = new List<CommissionSummary>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new CommissionSummary(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                Convert.ToDecimal(reader.GetDouble(3), CultureInfo.InvariantCulture),
                FromCents(reader.GetInt64(4)),
                reader.GetString(5),
                DateTimeOffset.Parse(reader.GetString(6), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
        }

        return rows;
    }

    public async Task MarkCommissionPaidAsync(
        UserSession session,
        long commissionId,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator);
        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE commissions SET status = 'Paid', paid_at = $now
            WHERE commission_id = $id AND status = 'Accrued';
            """;
        command.Parameters.AddWithValue("$now", _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$id", commissionId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new DomainValidationException("Accrued commission was not found.");
        }

        await AuditWriter.WriteAsync(
            connection,
            transaction,
            session.UserName,
            "PayCommission",
            "Commission",
            commissionId.ToString(CultureInfo.InvariantCulture),
            cancellationToken: cancellationToken);
        transaction.Commit();
    }

    public async Task RefundAsync(
        UserSession session,
        string paymentReference,
        decimal amount,
        string reason,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator);
        var cents = ToCents(amount);
        var note = reason.Trim();
        if (cents <= 0 || note.Length is < 3 or > 300)
        {
            throw new DomainValidationException("Refund must be positive and include a reason of 3-300 characters.");
        }

        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await using var query = connection.CreateCommand();
        query.Transaction = transaction;
        query.CommandText = """
            SELECT billing_payment_id, invoice_number, amount_cents, status
            FROM billing_payments WHERE reference = $reference;
            """;
        query.Parameters.AddWithValue("$reference", paymentReference.Trim());
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new DomainValidationException("Payment reference was not found.");
        }

        var paymentId = reader.GetInt64(0);
        var invoiceNumber = reader.GetString(1);
        var originalAmount = reader.GetInt64(2);
        var paymentStatus = reader.GetString(3);
        await reader.DisposeAsync();
        if (paymentStatus != "Posted")
        {
            throw new DomainValidationException("Only a posted payment can be refunded.");
        }

        await using var refunded = connection.CreateCommand();
        refunded.Transaction = transaction;
        refunded.CommandText = "SELECT COALESCE(SUM(amount_cents), 0) FROM refunds WHERE billing_payment_id = $id;";
        refunded.Parameters.AddWithValue("$id", paymentId);
        var alreadyRefunded = Convert.ToInt64(await refunded.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        if (alreadyRefunded + cents > originalAmount)
        {
            throw new DomainValidationException("Refund exceeds the unrefunded payment amount.");
        }

        await using var invoice = connection.CreateCommand();
        invoice.Transaction = transaction;
        invoice.CommandText = """
            SELECT amount_paid_cents, amount_due_cents FROM invoices WHERE invoice_number = $invoice;
            """;
        invoice.Parameters.AddWithValue("$invoice", invoiceNumber);
        await using var invoiceReader = await invoice.ExecuteReaderAsync(cancellationToken);
        if (!await invoiceReader.ReadAsync(cancellationToken))
        {
            throw new DomainValidationException("The invoice for this payment no longer exists.");
        }

        var currentPaid = invoiceReader.GetInt64(0);
        var due = invoiceReader.GetInt64(1);
        await invoiceReader.DisposeAsync();
        if (currentPaid < cents)
        {
            throw new DomainValidationException("Refund amount exceeds the invoice's posted balance.");
        }

        var now = _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO refunds (billing_payment_id, amount_cents, reason, approved_by, created_at)
                VALUES ($payment, $amount, $reason, $user, $created);
                """;
            insert.Parameters.AddWithValue("$payment", paymentId);
            insert.Parameters.AddWithValue("$amount", cents);
            insert.Parameters.AddWithValue("$reason", note);
            insert.Parameters.AddWithValue("$user", session.UserName);
            insert.Parameters.AddWithValue("$created", now);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        var newPaid = currentPaid - cents;
        var newStatus = newPaid == 0 ? "Open" : newPaid >= due ? "Paid" : "Partial";
        await using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = """
                UPDATE invoices SET amount_paid_cents = $paid, status = $status
                WHERE invoice_number = $invoice AND amount_paid_cents = $old_paid;
                """;
            update.Parameters.AddWithValue("$paid", newPaid);
            update.Parameters.AddWithValue("$status", newStatus);
            update.Parameters.AddWithValue("$invoice", invoiceNumber);
            update.Parameters.AddWithValue("$old_paid", currentPaid);
            if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new DomainValidationException("Invoice balance changed; retry the refund.");
            }
        }

        if (alreadyRefunded + cents == originalAmount)
        {
            await using var mark = connection.CreateCommand();
            mark.Transaction = transaction;
            mark.CommandText = "UPDATE billing_payments SET status = 'Refunded' WHERE billing_payment_id = $id AND status = 'Posted';";
            mark.Parameters.AddWithValue("$id", paymentId);
            await mark.ExecuteNonQueryAsync(cancellationToken);
        }

        await AuditWriter.WriteAsync(
            connection,
            transaction,
            session.UserName,
            "RefundBillingPayment",
            "Invoice",
            invoiceNumber,
            details: $"Payment={paymentReference.Trim()}; AmountCents={cents}.",
            cancellationToken: cancellationToken);
        transaction.Commit();
    }

    private static async Task<(long AmountDue, long AmountPaid, string Status)> ReadInvoicePaymentAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string invoiceNumber,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT amount_due_cents, amount_paid_cents, status FROM invoices
            WHERE invoice_number = $invoice;
            """;
        command.Parameters.AddWithValue("$invoice", invoiceNumber);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new DomainValidationException("Invoice was not found.");
        }

        return (reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2));
    }

    private static long ToCents(decimal amount) =>
        checked((long)decimal.Round(amount * 100m, 0, MidpointRounding.AwayFromZero));

    private static decimal FromCents(long amount) => amount / 100m;

    private static async Task<long> ReadConfigIntAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string key,
        long fallback,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT config_value FROM app_config WHERE config_key = $key;";
        command.Parameters.AddWithValue("$key", key);
        var value = await command.ExecuteScalarAsync(cancellationToken) as string;
        return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : fallback;
    }
}
