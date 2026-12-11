using System.Globalization;
using Microsoft.Data.Sqlite;
using PropertyInsurance.Core.Security;

namespace PropertyInsurance.Core.Database;

public sealed class SyntheticDataSeeder(SqliteConnectionFactory connections)
{
    private static readonly string[] FirstNames =
        ["Avery", "Jordan", "Taylor", "Morgan", "Riley", "Casey", "Quinn", "Cameron", "Drew", "Jamie"];
    private static readonly string[] LastNames =
        ["Parker", "Reed", "Bennett", "Coleman", "Hayes", "Brooks", "Foster", "Ellis", "Morris", "Wells"];
    private static readonly string[] Cities = ["Madison", "Reno", "Salem", "Austin", "Albany", "Tampa", "Denver", "Boise"];
    private static readonly string[] States = ["WI", "NV", "OR", "TX", "NY", "FL", "CO", "ID"];
    private static readonly string[] Construction = ["Frame", "Brick", "Masonry", "FireResistive"];

    public async Task SeedIfEmptyAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        await SeedCorrespondenceTemplatesAsync(connection, cancellationToken);
        await SeedPropertyHistoryBaselinesAsync(connection, cancellationToken);
        await using var count = connection.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM customers;";
        if (Convert.ToInt64(await count.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) > 0)
        {
            return;
        }

        using var transaction = connection.BeginTransaction();
        var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        await InsertUsersAsync(connection, transaction, now, cancellationToken);
        await InsertLookupsAsync(connection, transaction, now, cancellationToken);
        await InsertCustomersAsync(connection, transaction, now, cancellationToken);
        await InsertPropertiesAndPoliciesAsync(connection, transaction, now, cancellationToken);
        await InsertClaimsAndActivitiesAsync(connection, transaction, now, cancellationToken);
        await InsertBillingAndReinsuranceAsync(connection, transaction, now, cancellationToken);
        await InsertWorkItemsAsync(connection, transaction, now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<SeedCounts> GetCountsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        var customers = await ScalarAsync(connection, "SELECT COUNT(*) FROM customers;", cancellationToken);
        var properties = await ScalarAsync(connection, "SELECT COUNT(*) FROM properties;", cancellationToken);
        var policies = await ScalarAsync(connection, "SELECT COUNT(*) FROM policies;", cancellationToken);
        var claims = await ScalarAsync(connection, "SELECT COUNT(*) FROM claims;", cancellationToken);
        var users = await ScalarAsync(connection, "SELECT COUNT(*) FROM users;", cancellationToken);
        var operational = await ScalarAsync(connection, """
            SELECT
                (SELECT COUNT(*) FROM claim_activities) +
                (SELECT COUNT(*) FROM claim_reserves) +
                (SELECT COUNT(*) FROM claim_payments) +
                (SELECT COUNT(*) FROM claim_recoveries) +
                (SELECT COUNT(*) FROM policy_coverages) +
                (SELECT COUNT(*) FROM underwriting_referrals) +
                (SELECT COUNT(*) FROM invoices) +
                (SELECT COUNT(*) FROM billing_payments) +
                (SELECT COUNT(*) FROM commissions) +
                (SELECT COUNT(*) FROM cessions) +
                (SELECT COUNT(*) FROM work_items) +
                (SELECT COUNT(*) FROM property_history);
            """, cancellationToken);
        return new SeedCounts(customers, properties, policies, claims, operational, users);
    }

    private static async Task SeedCorrespondenceTemplatesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR IGNORE INTO correspondence_templates
                (template_code, name, entity_type, subject_template, body_template, active)
            VALUES
                ('CLAIM_ACK', 'Claim acknowledgement', 'Claim',
                 'Claim acknowledgement {{ClaimNumber}}',
                 'Dear {{CustomerName}}, we recorded claim {{ClaimNumber}} under policy {{PolicyNumber}} for a loss reported on {{LossDate}}. This local training correspondence is not sent externally.',
                 1),
                ('POLICY_RENEWAL', 'Policy renewal information', 'Policy',
                 'Policy {{PolicyNumber}} renewal information',
                 'Dear {{CustomerName}}, policy {{PolicyNumber}} currently shows an expiration date of {{ExpirationDate}}. Review the policy status ({{PolicyStatus}}) before preparing a renewal. This local training correspondence is not sent externally.',
                 1),
                ('BILLING_REMINDER', 'Invoice payment reminder', 'Invoice',
                 'Payment reminder for invoice {{InvoiceNumber}}',
                 'Dear {{CustomerName}}, invoice {{InvoiceNumber}} for policy {{PolicyNumber}} has an outstanding balance of {{OutstandingBalance}} due {{DueDate}}. This local training correspondence is not sent externally.',
                 1);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task SeedPropertyHistoryBaselinesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO property_history
                (property_id, action, details, created_by, created_at)
            SELECT p.property_id, 'Baseline', 'Existing property details available for history tracking.',
                   'demo.admin', p.created_at
            FROM properties p
            WHERE NOT EXISTS (
                SELECT 1 FROM property_history h WHERE h.property_id = p.property_id
            )
            AND EXISTS (SELECT 1 FROM users WHERE username = 'demo.admin');
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertUsersAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string now,
        CancellationToken cancellationToken)
    {
        var users = new (string Name, string Display, UserRole Role)[]
        {
            ("demo.admin", "Demo Administrator", UserRole.Administrator),
            ("demo.service1", "Service Representative One", UserRole.ServiceRepresentative),
            ("demo.service2", "Service Representative Two", UserRole.ServiceRepresentative),
            ("demo.underwriter1", "Underwriter One", UserRole.Underwriter),
            ("demo.underwriter2", "Underwriter Two", UserRole.Underwriter),
            ("demo.adjuster1", "Adjuster One", UserRole.Adjuster),
            ("demo.adjuster2", "Adjuster Two", UserRole.Adjuster),
            ("demo.billing1", "Billing Clerk One", UserRole.BillingClerk),
            ("demo.auditor1", "Audit User One", UserRole.Auditor),
            ("demo.auditor2", "Audit User Two", UserRole.Auditor)
        };
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO users (username, display_name, role, active, must_change_password, created_at)
            VALUES ($username, $display, $role, 0, 1, $created);
            """;
        foreach (var user in users)
        {
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$username", user.Name);
            command.Parameters.AddWithValue("$display", user.Display);
            command.Parameters.AddWithValue("$role", user.Role.ToString());
            command.Parameters.AddWithValue("$created", now);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task InsertLookupsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string now,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO rate_factors (factor_code, description, multiplier, active) VALUES
                ('FRAME', 'Frame construction factor', 1.18, 1),
                ('BRICK', 'Brick construction factor', 0.94, 1),
                ('MASONRY', 'Masonry construction factor', 0.88, 1),
                ('FIRE', 'Fire-resistant construction factor', 0.76, 1),
                ('PRIOR_LOSS', 'Prior loss experience factor', 1.22, 1);
            INSERT INTO treaties (treaty_code, reinsurer, treaty_type, retention_cents, limit_cents,
                effective_date, expiration_date, active)
            VALUES ('QS-2025', 'Northstar Re (synthetic)', 'QuotaShare', 0, 500000000,
                '2025-01-01', '2027-12-31', 1);
            INSERT INTO treaties (treaty_code, reinsurer, treaty_type, retention_cents, limit_cents,
                effective_date, expiration_date, active)
            VALUES ('XOL-2025', 'Pine Ridge Re (synthetic)', 'ExcessOfLoss', 100000000, 2500000000,
                '2025-01-01', '2027-12-31', 1);
            INSERT INTO moratoriums (state, peril, starts_on, ends_on, active, reason)
            VALUES ('FL', 'Hurricane', '2026-08-01', '2026-09-30', 1, 'Synthetic seasonal underwriting moratorium');
            INSERT INTO app_config (config_key, config_value, updated_at) VALUES
                ('session_minutes', '30', $now),
                ('lockout_attempts', '5', $now),
                ('lockout_minutes', '15', $now),
                ('referral_risk_score', '75', $now),
                ('claim_approval_cents', '5000000', $now),
                ('billing_payment_limit', '25000000', $now);
            """;
        command.Parameters.AddWithValue("$now", now);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertCustomersAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string now,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO customers
                (customer_id, first_name, last_name, email, phone, status, created_at, updated_at)
            VALUES ($id, $first, $last, $email, $phone, 'Active', $created, $updated);
            """;
        for (var index = 1; index <= 100; index++)
        {
            var first = FirstNames[(index - 1) % FirstNames.Length];
            var last = $"{LastNames[(index * 7) % LastNames.Length]}{(index > 10 ? index.ToString("000", CultureInfo.InvariantCulture) : string.Empty)}";
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$id", $"CUS-{index:0000}");
            command.Parameters.AddWithValue("$first", first);
            command.Parameters.AddWithValue("$last", last);
            command.Parameters.AddWithValue("$email", $"customer{index:000}@example.invalid");
            command.Parameters.AddWithValue("$phone", $"555-01{index % 100:00}");
            command.Parameters.AddWithValue("$created", now);
            command.Parameters.AddWithValue("$updated", now);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task InsertPropertiesAndPoliciesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string now,
        CancellationToken cancellationToken)
    {
        await using var property = connection.CreateCommand();
        property.Transaction = transaction;
        property.CommandText = """
            INSERT INTO properties
                (property_id, customer_id, address_line1, city, state, postal_code, construction_type,
                 year_built, protection_class, insured_value_cents, created_at)
            VALUES ($id, $customer, $address, $city, $state, $postal, $construction,
                    $year, $class, $value, $created);
            """;
        await using var propertyHistory = connection.CreateCommand();
        propertyHistory.Transaction = transaction;
        propertyHistory.CommandText = """
            INSERT INTO property_history
                (property_id, action, details, created_by, created_at)
            VALUES ($property, 'Baseline', 'Synthetic seed property details recorded.', 'demo.admin', $created);
            """;
        await using var policy = connection.CreateCommand();
        policy.Transaction = transaction;
        policy.CommandText = """
            INSERT INTO policies
                (policy_number, customer_id, property_id, status, effective_date, expiration_date,
                 coverage_limit_cents, annual_premium_cents, risk_score, created_by, created_at)
            VALUES ($number, $customer, $property, $status, $effective, $expiration,
                    $limit, $premium, $risk, 'demo.admin', $created);
            """;
        await using var coverage = connection.CreateCommand();
        coverage.Transaction = transaction;
        coverage.CommandText = """
            INSERT INTO policy_coverages
                (policy_number, coverage_code, limit_cents, deductible_cents)
            VALUES ($policy, 'DWELLING', $limit, 100000);
            """;
        await using var referral = connection.CreateCommand();
        referral.Transaction = transaction;
        referral.CommandText = """
            INSERT INTO underwriting_referrals (policy_number, reason, status, created_at)
            VALUES ($policy, 'Synthetic elevated risk score requires review', 'Open', $created);
            """;
        var baseDate = DateOnly.FromDateTime(DateTime.UtcNow.Date).AddDays(-365);
        for (var index = 1; index <= 150; index++)
        {
            var customerNumber = ((index - 1) % 100) + 1;
            var cityIndex = (index - 1) % Cities.Length;
            var propertyId = $"PROP-{index:0000}";
            var customerId = $"CUS-{customerNumber:0000}";
            var propertyValue = 175000m + (index % 25) * 12500m;
            property.Parameters.Clear();
            property.Parameters.AddWithValue("$id", propertyId);
            property.Parameters.AddWithValue("$customer", customerId);
            property.Parameters.AddWithValue("$address", $"{100 + index} Sample Street");
            property.Parameters.AddWithValue("$city", Cities[cityIndex]);
            property.Parameters.AddWithValue("$state", States[cityIndex]);
            property.Parameters.AddWithValue("$postal", $"{53000 + index:00000}");
            property.Parameters.AddWithValue("$construction", Construction[(index - 1) % Construction.Length]);
            property.Parameters.AddWithValue("$year", 1950 + index % 75);
            property.Parameters.AddWithValue("$class", 1 + index % 10);
            property.Parameters.AddWithValue("$value", ToCents(propertyValue));
            property.Parameters.AddWithValue("$created", now);
            await property.ExecuteNonQueryAsync(cancellationToken);

            propertyHistory.Parameters.Clear();
            propertyHistory.Parameters.AddWithValue("$property", propertyId);
            propertyHistory.Parameters.AddWithValue("$created", now);
            await propertyHistory.ExecuteNonQueryAsync(cancellationToken);

            var policyNumber = $"POL-{index:000000}";
            var risk = 25 + index % 70;
            var effective = baseDate.AddDays(index * 3);
            var status = index % 29 == 0 ? "Referred" : index % 31 == 0 ? "Quoted" : "Active";
            var premium = propertyValue * (0.0025m + (risk * 0.00002m));
            policy.Parameters.Clear();
            policy.Parameters.AddWithValue("$number", policyNumber);
            policy.Parameters.AddWithValue("$customer", customerId);
            policy.Parameters.AddWithValue("$property", propertyId);
            policy.Parameters.AddWithValue("$status", status);
            policy.Parameters.AddWithValue("$effective", effective.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            policy.Parameters.AddWithValue("$expiration", effective.AddYears(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            policy.Parameters.AddWithValue("$limit", ToCents(propertyValue * 1.5m));
            policy.Parameters.AddWithValue("$premium", ToCents(premium));
            policy.Parameters.AddWithValue("$risk", risk);
            policy.Parameters.AddWithValue("$created", now);
            await policy.ExecuteNonQueryAsync(cancellationToken);
            coverage.Parameters.Clear();
            coverage.Parameters.AddWithValue("$policy", policyNumber);
            coverage.Parameters.AddWithValue("$limit", ToCents(propertyValue * 1.5m));
            await coverage.ExecuteNonQueryAsync(cancellationToken);
            if (status == "Referred")
            {
                referral.Parameters.Clear();
                referral.Parameters.AddWithValue("$policy", policyNumber);
                referral.Parameters.AddWithValue("$created", now);
                await referral.ExecuteNonQueryAsync(cancellationToken);
            }
        }
    }

    private static async Task InsertClaimsAndActivitiesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string now,
        CancellationToken cancellationToken)
    {
        await using var claim = connection.CreateCommand();
        claim.Transaction = transaction;
        claim.CommandText = """
            INSERT INTO claims
                (claim_number, policy_number, status, loss_date, loss_description, assigned_adjuster,
                 reserve_cents, paid_cents, fraud_score, created_by, created_at)
            VALUES ($number, $policy, $status, $loss, $description, $adjuster,
                    $reserve, $paid, $fraud, 'demo.admin', $created);
            """;
        await using var activity = connection.CreateCommand();
        activity.Transaction = transaction;
        activity.CommandText = """
            INSERT INTO claim_activities (claim_number, activity_type, note, created_by, created_at)
            VALUES ($claim, $type, $note, 'demo.admin', $created);
            """;
        await using var reserve = connection.CreateCommand();
        reserve.Transaction = transaction;
        reserve.CommandText = """
            INSERT INTO claim_reserves (claim_number, amount_cents, reason, approved_by, created_by, created_at)
            VALUES ($claim, $amount, 'Initial synthetic loss estimate', 'demo.admin', 'demo.admin', $created);
            """;
        var claimIndex = 0;
        var today = DateOnly.FromDateTime(DateTime.UtcNow.Date);
        for (var policyIndex = 1; policyIndex <= 150 && claimIndex < 80; policyIndex++)
        {
            if (policyIndex % 29 == 0 || policyIndex % 31 == 0)
            {
                continue;
            }

            claimIndex++;
            var claimNumber = $"CLM-{claimIndex:000000}";
            var policyNumber = $"POL-{policyIndex:000000}";
            var reserveAmount = 125000m + (claimIndex % 9) * 25000m;
            var isClosed = claimIndex % 17 == 0;
            var paid = isClosed ? reserveAmount : claimIndex % 4 == 0 ? reserveAmount / 2m : 0m;
            claim.Parameters.Clear();
            claim.Parameters.AddWithValue("$number", claimNumber);
            claim.Parameters.AddWithValue("$policy", policyNumber);
            claim.Parameters.AddWithValue("$status", isClosed ? "Closed" : claimIndex % 13 == 0 ? "FraudReview" : "Investigating");
            claim.Parameters.AddWithValue("$loss", today.AddDays(-150 + claimIndex).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            claim.Parameters.AddWithValue("$description", "Synthetic wind or water damage report.");
            claim.Parameters.AddWithValue("$adjuster", claimIndex % 2 == 0 ? "demo.adjuster1" : "demo.adjuster2");
            claim.Parameters.AddWithValue("$reserve", ToCents(reserveAmount));
            claim.Parameters.AddWithValue("$paid", ToCents(paid));
            claim.Parameters.AddWithValue("$fraud", claimIndex % 13 == 0 ? 82 : 12 + claimIndex % 40);
            claim.Parameters.AddWithValue("$created", now);
            await claim.ExecuteNonQueryAsync(cancellationToken);
            reserve.Parameters.Clear();
            reserve.Parameters.AddWithValue("$claim", claimNumber);
            reserve.Parameters.AddWithValue("$amount", ToCents(reserveAmount));
            reserve.Parameters.AddWithValue("$created", now);
            await reserve.ExecuteNonQueryAsync(cancellationToken);
            if (paid > 0m)
            {
                await using var payment = connection.CreateCommand();
                payment.Transaction = transaction;
                payment.CommandText = """
                    INSERT INTO claim_payments
                        (claim_number, amount_cents, payee, reference, status, created_by, created_at)
                    VALUES ($claim, $amount, 'Synthetic Policyholder', $reference, 'Issued', 'demo.admin', $created);
                    """;
                payment.Parameters.AddWithValue("$claim", claimNumber);
                payment.Parameters.AddWithValue("$amount", ToCents(paid));
                payment.Parameters.AddWithValue("$reference", $"SEED-CLAIM-PAY-{claimIndex:000000}");
                payment.Parameters.AddWithValue("$created", now);
                await payment.ExecuteNonQueryAsync(cancellationToken);
            }

            for (var step = 1; step <= 6; step++)
            {
                activity.Parameters.Clear();
                activity.Parameters.AddWithValue("$claim", claimNumber);
                activity.Parameters.AddWithValue("$type", step switch
                {
                    1 => "FirstNotice",
                    2 => "Assignment",
                    3 => "Contact",
                    4 => "Inspection",
                    5 => "Estimate",
                    _ => "Review"
                });
                activity.Parameters.AddWithValue("$note", $"Synthetic claim diary entry {step}.");
                activity.Parameters.AddWithValue("$created", now);
                await activity.ExecuteNonQueryAsync(cancellationToken);
            }
        }
    }

    private static async Task InsertBillingAndReinsuranceAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string now,
        CancellationToken cancellationToken)
    {
        await using var invoice = connection.CreateCommand();
        invoice.Transaction = transaction;
        invoice.CommandText = """
            INSERT INTO invoices
                (invoice_number, policy_number, due_date, amount_due_cents, amount_paid_cents, status, created_at)
            VALUES ($number, $policy, $due, $due_amount, $paid, $status, $created);
            """;
        await using var payment = connection.CreateCommand();
        payment.Transaction = transaction;
        payment.CommandText = """
            INSERT INTO billing_payments
                (invoice_number, amount_cents, payment_method, reference, status, posted_by, created_at)
            VALUES ($invoice, $amount, 'ACH', $reference, 'Posted', 'demo.admin', $created);
            """;
        await using var cession = connection.CreateCommand();
        cession.Transaction = transaction;
        cession.CommandText = """
            INSERT INTO cessions
                (treaty_code, policy_number, ceded_premium_cents, ceded_limit_cents, created_at)
            VALUES ('QS-2025', $policy, $premium, $limit, $created);
            """;
        await using var commission = connection.CreateCommand();
        commission.Transaction = transaction;
        commission.CommandText = """
            INSERT INTO commissions
                (policy_number, producer, commission_rate, amount_cents, status, created_at)
            VALUES ($policy, 'demo.admin', 0.10, $amount, 'Accrued', $created);
            """;
        var today = DateOnly.FromDateTime(DateTime.UtcNow.Date);
        for (var index = 1; index <= 150; index++)
        {
            if (index % 29 == 0 || index % 31 == 0)
            {
                continue;
            }

            var policyNumber = $"POL-{index:000000}";
            var premium = ToCents(700m + (index % 25) * 35m);
            var paid = index % 3 == 0 ? premium : index % 5 == 0 ? premium / 2 : 0;
            var dueDate = today.AddDays(index - 75);
            var status = paid == 0
                ? dueDate < today ? "Overdue" : "Open"
                : paid == premium ? "Paid" : "Partial";
            var invoiceNumber = $"INV-{index:000000}";
            invoice.Parameters.Clear();
            invoice.Parameters.AddWithValue("$number", invoiceNumber);
            invoice.Parameters.AddWithValue("$policy", policyNumber);
            invoice.Parameters.AddWithValue("$due", dueDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            invoice.Parameters.AddWithValue("$due_amount", premium);
            invoice.Parameters.AddWithValue("$paid", paid);
            invoice.Parameters.AddWithValue("$status", status);
            invoice.Parameters.AddWithValue("$created", now);
            await invoice.ExecuteNonQueryAsync(cancellationToken);
            if (paid > 0)
            {
                payment.Parameters.Clear();
                payment.Parameters.AddWithValue("$invoice", invoiceNumber);
                payment.Parameters.AddWithValue("$amount", paid);
                payment.Parameters.AddWithValue("$reference", $"SEED-PAY-{index:000000}");
                payment.Parameters.AddWithValue("$created", now);
                await payment.ExecuteNonQueryAsync(cancellationToken);
            }

            cession.Parameters.Clear();
            cession.Parameters.AddWithValue("$policy", policyNumber);
            cession.Parameters.AddWithValue("$premium", premium / 10);
            cession.Parameters.AddWithValue("$limit", ToCents((175000m + (index % 25) * 12500m) * 1.5m));
            cession.Parameters.AddWithValue("$created", now);
            await cession.ExecuteNonQueryAsync(cancellationToken);
            commission.Parameters.Clear();
            commission.Parameters.AddWithValue("$policy", policyNumber);
            commission.Parameters.AddWithValue("$amount", premium / 10);
            commission.Parameters.AddWithValue("$created", now);
            await commission.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task InsertWorkItemsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string now,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO work_items
                (title, description, entity_type, entity_id, assigned_to, status, priority, due_date, created_by, created_at)
            VALUES ($title, $description, $type, $entity, $assigned, $status, $priority, $due, 'demo.admin', $created);
            """;
        for (var index = 1; index <= 60; index++)
        {
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$title", $"Synthetic renewal review {index:000}");
            command.Parameters.AddWithValue("$description", "Review coverage details before policy renewal.");
            command.Parameters.AddWithValue("$type", "Policy");
            command.Parameters.AddWithValue("$entity", $"POL-{index:000000}");
            command.Parameters.AddWithValue("$assigned", index % 2 == 0 ? "demo.underwriter1" : "demo.underwriter2");
            command.Parameters.AddWithValue("$status", index % 6 == 0 ? "Completed" : "Open");
            command.Parameters.AddWithValue("$priority", index % 10 == 0 ? "High" : "Normal");
            command.Parameters.AddWithValue("$due", DateOnly.FromDateTime(DateTime.UtcNow.Date).AddDays(index - 30).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$created", now);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task<long> ScalarAsync(
        SqliteConnection connection,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    internal static long ToCents(decimal amount) =>
        checked((long)decimal.Round(amount * 100m, 0, MidpointRounding.AwayFromZero));
}
