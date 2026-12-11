using System.Globalization;
using Microsoft.Data.Sqlite;
using PropertyInsurance.Core.Database;
using PropertyInsurance.Core.Security;

namespace PropertyInsurance.Core.Services;

public sealed class PolicyService(SqliteConnectionFactory connections, TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public async Task<string> QuoteAsync(
        UserSession session,
        QuoteRequest request,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator, UserRole.ServiceRepresentative);
        if (request.EffectiveDate < DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime.Date) ||
            request.CoverageLimit <= 0m)
        {
            throw new DomainValidationException("Effective date must be today or later and coverage must be positive.");
        }

        var coverageCents = ToCents(request.CoverageLimit);
        var policyNumber = $"POL-{Guid.NewGuid():N}"[..14].ToUpperInvariant();
        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        var property = await ReadPropertyAsync(connection, transaction, request.PropertyId, cancellationToken);
        if (property.CustomerId != request.CustomerId)
        {
            throw new DomainValidationException("The selected property does not belong to this customer.");
        }

        if (coverageCents > ToCents(property.InsuredValue * 2m))
        {
            throw new DomainValidationException("Coverage limit cannot exceed twice the property's insured value.");
        }

        if (await HasMoratoriumAsync(connection, transaction, property.State, request.EffectiveDate, cancellationToken))
        {
            throw new DomainValidationException("A local underwriting moratorium prevents quoting this property and date.");
        }

        var priorClaims = await CountPropertyClaimsAsync(connection, transaction, request.PropertyId, cancellationToken);
        var risk = CalculateRisk(property, priorClaims, _clock.GetUtcNow().Year);
        var premium = CalculatePremium(request.CoverageLimit, risk, property.ConstructionType);
        var referralLimit = await ReadConfigIntAsync(connection, transaction, "referral_risk_score", 75, cancellationToken);
        var status = risk >= referralLimit ? "Referred" : "Quoted";
        var now = _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);

        await using (var policy = connection.CreateCommand())
        {
            policy.Transaction = transaction;
            policy.CommandText = """
                INSERT INTO policies
                    (policy_number, customer_id, property_id, status, effective_date, expiration_date,
                     coverage_limit_cents, annual_premium_cents, risk_score, created_by, created_at)
                VALUES ($number, $customer, $property, $status, $effective, $expiration,
                        $coverage, $premium, $risk, $user, $created);
                """;
            policy.Parameters.AddWithValue("$number", policyNumber);
            policy.Parameters.AddWithValue("$customer", request.CustomerId);
            policy.Parameters.AddWithValue("$property", request.PropertyId);
            policy.Parameters.AddWithValue("$status", status);
            policy.Parameters.AddWithValue("$effective", request.EffectiveDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            policy.Parameters.AddWithValue("$expiration", request.EffectiveDate.AddYears(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            policy.Parameters.AddWithValue("$coverage", coverageCents);
            policy.Parameters.AddWithValue("$premium", ToCents(premium));
            policy.Parameters.AddWithValue("$risk", risk);
            policy.Parameters.AddWithValue("$user", session.UserName);
            policy.Parameters.AddWithValue("$created", now);
            await policy.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var coverage = connection.CreateCommand())
        {
            coverage.Transaction = transaction;
            coverage.CommandText = """
                INSERT INTO policy_coverages
                    (policy_number, coverage_code, limit_cents, deductible_cents)
                VALUES ($policy, 'DWELLING', $limit, 100000);
                """;
            coverage.Parameters.AddWithValue("$policy", policyNumber);
            coverage.Parameters.AddWithValue("$limit", coverageCents);
            await coverage.ExecuteNonQueryAsync(cancellationToken);
        }

        if (status == "Referred")
        {
            await using var referral = connection.CreateCommand();
            referral.Transaction = transaction;
            referral.CommandText = """
                INSERT INTO underwriting_referrals (policy_number, reason, status, created_at)
                VALUES ($policy, $reason, 'Open', $created);
                """;
            referral.Parameters.AddWithValue("$policy", policyNumber);
            referral.Parameters.AddWithValue("$reason", $"Risk score {risk} meets referral threshold {referralLimit}.");
            referral.Parameters.AddWithValue("$created", now);
            await referral.ExecuteNonQueryAsync(cancellationToken);
        }

        await AuditWriter.WriteAsync(
            connection,
            transaction,
            session.UserName,
            "CreateQuote",
            "Policy",
            policyNumber,
            details: $"Status={status}; Risk={risk}.",
            cancellationToken: cancellationToken);
        transaction.Commit();
        return policyNumber;
    }

    public async Task DecideReferralAsync(
        UserSession session,
        string policyNumber,
        bool approve,
        string note,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator, UserRole.Underwriter);
        var decisionNote = string.IsNullOrWhiteSpace(note) ? (approve ? "Approved by underwriter." : "Declined by underwriter.") : note.Trim();
        if (decisionNote.Length > 500)
        {
            throw new DomainValidationException("Referral decision notes cannot exceed 500 characters.");
        }

        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await using var referral = connection.CreateCommand();
        referral.Transaction = transaction;
        referral.CommandText = """
            UPDATE underwriting_referrals
            SET status = $status, decision_by = $user, decision_note = $note, decided_at = $now
            WHERE policy_number = $policy AND status = 'Open';
            """;
        referral.Parameters.AddWithValue("$status", approve ? "Approved" : "Declined");
        referral.Parameters.AddWithValue("$user", session.UserName);
        referral.Parameters.AddWithValue("$note", decisionNote);
        referral.Parameters.AddWithValue("$now", _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
        referral.Parameters.AddWithValue("$policy", policyNumber);
        if (await referral.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new DomainValidationException("An open referral for this policy was not found.");
        }

        await using var policy = connection.CreateCommand();
        policy.Transaction = transaction;
        policy.CommandText = """
            UPDATE policies SET status = $status
            WHERE policy_number = $policy AND status = 'Referred';
            """;
        policy.Parameters.AddWithValue("$status", approve ? "Approved" : "Cancelled");
        policy.Parameters.AddWithValue("$policy", policyNumber);
        if (await policy.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new DomainValidationException("Policy is no longer in a referred state.");
        }

        await AuditWriter.WriteAsync(
            connection,
            transaction,
            session.UserName,
            approve ? "ApproveReferral" : "DeclineReferral",
            "Policy",
            policyNumber,
            details: decisionNote,
            cancellationToken: cancellationToken);
        transaction.Commit();
    }

    public async Task<string> BindAsync(
        UserSession session,
        string policyNumber,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator, UserRole.ServiceRepresentative);
        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await using var query = connection.CreateCommand();
        query.Transaction = transaction;
        query.CommandText = """
            SELECT status, annual_premium_cents, effective_date, expiration_date, coverage_limit_cents
            FROM policies WHERE policy_number = $policy;
            """;
        query.Parameters.AddWithValue("$policy", policyNumber);
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new DomainValidationException("Policy was not found.");
        }

        var status = reader.GetString(0);
        var premium = reader.GetInt64(1);
        var effective = DateOnly.Parse(reader.GetString(2), CultureInfo.InvariantCulture);
        var expires = DateOnly.Parse(reader.GetString(3), CultureInfo.InvariantCulture);
        var coverageLimit = reader.GetInt64(4);
        await reader.DisposeAsync();
        if (status is not ("Quoted" or "Approved"))
        {
            throw new DomainValidationException("Only a quote or approved referral can be bound.");
        }

        if (expires <= DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime.Date) || effective > expires)
        {
            throw new DomainValidationException("Policy dates are not eligible for binding.");
        }

        var now = _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
        await using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = "UPDATE policies SET status = 'Active' WHERE policy_number = $policy AND status = $status;";
            update.Parameters.AddWithValue("$policy", policyNumber);
            update.Parameters.AddWithValue("$status", status);
            if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new DomainValidationException("Policy changed before it could be bound.");
            }
        }

        var invoiceNumber = $"INV-{Guid.NewGuid():N}"[..14].ToUpperInvariant();
        await using (var invoice = connection.CreateCommand())
        {
            invoice.Transaction = transaction;
            invoice.CommandText = """
                INSERT INTO invoices
                    (invoice_number, policy_number, due_date, amount_due_cents, amount_paid_cents, status, created_at)
                VALUES ($invoice, $policy, $due, $premium, 0, 'Open', $created);
                """;
            invoice.Parameters.AddWithValue("$invoice", invoiceNumber);
            invoice.Parameters.AddWithValue("$policy", policyNumber);
            invoice.Parameters.AddWithValue("$due", effective.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            invoice.Parameters.AddWithValue("$premium", premium);
            invoice.Parameters.AddWithValue("$created", now);
            await invoice.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var cession = connection.CreateCommand())
        {
            cession.Transaction = transaction;
            cession.CommandText = """
                INSERT OR IGNORE INTO cessions
                    (treaty_code, policy_number, ceded_premium_cents, ceded_limit_cents, created_at)
                SELECT treaty_code, $policy, $premium / 10, MIN(limit_cents, $limit), $created
                FROM treaties
                WHERE active = 1 AND effective_date <= $effective AND expiration_date >= $effective
                ORDER BY treaty_code LIMIT 1;
                """;
            cession.Parameters.AddWithValue("$policy", policyNumber);
            cession.Parameters.AddWithValue("$premium", premium);
            cession.Parameters.AddWithValue("$limit", coverageLimit);
            cession.Parameters.AddWithValue("$created", now);
            cession.Parameters.AddWithValue("$effective", effective.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            await cession.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var commission = connection.CreateCommand())
        {
            commission.Transaction = transaction;
            commission.CommandText = """
                INSERT INTO commissions
                    (policy_number, producer, commission_rate, amount_cents, status, created_at)
                VALUES ($policy, $producer, 0.10, $amount, 'Accrued', $created);
                """;
            commission.Parameters.AddWithValue("$policy", policyNumber);
            commission.Parameters.AddWithValue("$producer", session.UserName);
            commission.Parameters.AddWithValue("$amount", premium / 10);
            commission.Parameters.AddWithValue("$created", now);
            await commission.ExecuteNonQueryAsync(cancellationToken);
        }

        await AuditWriter.WriteAsync(
            connection,
            transaction,
            session.UserName,
            "BindPolicy",
            "Policy",
            policyNumber,
            details: $"Invoice={invoiceNumber}.",
            cancellationToken: cancellationToken);
        transaction.Commit();
        return invoiceNumber;
    }

    public async Task EndorseAsync(
        UserSession session,
        string policyNumber,
        decimal newCoverageLimit,
        string reason,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator, UserRole.Underwriter);
        if (newCoverageLimit <= 0m || string.IsNullOrWhiteSpace(reason) || reason.Trim().Length > 300)
        {
            throw new DomainValidationException("A positive coverage limit and a reason of at most 300 characters are required.");
        }

        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await using var policy = connection.CreateCommand();
        policy.Transaction = transaction;
        policy.CommandText = """
            SELECT p.status, p.coverage_limit_cents, p.annual_premium_cents, r.insured_value_cents
            FROM policies p JOIN properties r ON r.property_id = p.property_id
            WHERE p.policy_number = $policy;
            """;
        policy.Parameters.AddWithValue("$policy", policyNumber);
        await using var reader = await policy.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken) || reader.GetString(0) != "Active")
        {
            throw new DomainValidationException("Only active policies can be endorsed.");
        }

        var oldLimit = reader.GetInt64(1);
        var oldPremium = reader.GetInt64(2);
        var insuredValue = reader.GetInt64(3);
        await reader.DisposeAsync();
        var newLimit = ToCents(newCoverageLimit);
        if (newLimit > checked(insuredValue * 2))
        {
            throw new DomainValidationException("Coverage limit cannot exceed twice the property's insured value.");
        }

        var increase = Math.Max(0, newLimit - oldLimit) / 100m;
        var newPremium = checked(oldPremium + ToCents(increase * 0.0025m));
        await using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = """
                UPDATE policies
                SET coverage_limit_cents = $limit, annual_premium_cents = $premium
                WHERE policy_number = $policy AND status = 'Active';
                """;
            update.Parameters.AddWithValue("$limit", newLimit);
            update.Parameters.AddWithValue("$premium", newPremium);
            update.Parameters.AddWithValue("$policy", policyNumber);
            if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new DomainValidationException("Policy changed before endorsement could be applied.");
            }
        }

        await using (var updateCoverage = connection.CreateCommand())
        {
            updateCoverage.Transaction = transaction;
            updateCoverage.CommandText = """
                UPDATE policy_coverages SET limit_cents = $limit
                WHERE policy_number = $policy AND coverage_code = 'DWELLING';
                """;
            updateCoverage.Parameters.AddWithValue("$limit", newLimit);
            updateCoverage.Parameters.AddWithValue("$policy", policyNumber);
            if (await updateCoverage.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new DomainValidationException("The policy has no dwelling coverage row.");
            }
        }
        await AuditWriter.WriteAsync(
            connection,
            transaction,
            session.UserName,
            "EndorsePolicy",
            "Policy",
            policyNumber,
            details: reason.Trim(),
            cancellationToken: cancellationToken);
        transaction.Commit();
    }

    public async Task<string> RenewAsync(
        UserSession session,
        string policyNumber,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator, UserRole.ServiceRepresentative);
        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await using var query = connection.CreateCommand();
        query.Transaction = transaction;
        query.CommandText = """
            SELECT customer_id, property_id, status, effective_date, expiration_date,
                   coverage_limit_cents, annual_premium_cents, risk_score
            FROM policies WHERE policy_number = $policy;
            """;
        query.Parameters.AddWithValue("$policy", policyNumber);
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new DomainValidationException("Policy was not found.");
        }

        var customer = reader.GetString(0);
        var property = reader.GetString(1);
        var status = reader.GetString(2);
        var effective = DateOnly.Parse(reader.GetString(3), CultureInfo.InvariantCulture);
        var expiration = DateOnly.Parse(reader.GetString(4), CultureInfo.InvariantCulture);
        var limit = reader.GetInt64(5);
        var premium = reader.GetInt64(6);
        var risk = reader.GetInt32(7);
        await reader.DisposeAsync();
        if (status is not ("Active" or "Expired"))
        {
            throw new DomainValidationException("Only active or expired policies can be renewed.");
        }

        var renewalEffective = expiration.AddDays(1);
        var renewalExpiration = renewalEffective.AddYears(1);
        var renewalNumber = $"POL-{Guid.NewGuid():N}"[..14].ToUpperInvariant();
        var referralThreshold = await ReadConfigIntAsync(connection, transaction, "referral_risk_score", 75, cancellationToken);
        var renewalStatus = risk >= referralThreshold ? "Referred" : "Quoted";
        var now = _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO policies
                    (policy_number, customer_id, property_id, status, effective_date, expiration_date,
                     coverage_limit_cents, annual_premium_cents, risk_score, created_by, created_at)
                VALUES ($number, $customer, $property, $status, $effective, $expiration,
                        $limit, $premium, $risk, $user, $created);
                """;
            insert.Parameters.AddWithValue("$number", renewalNumber);
            insert.Parameters.AddWithValue("$customer", customer);
            insert.Parameters.AddWithValue("$property", property);
            insert.Parameters.AddWithValue("$status", renewalStatus);
            insert.Parameters.AddWithValue("$effective", renewalEffective.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            insert.Parameters.AddWithValue("$expiration", renewalExpiration.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            insert.Parameters.AddWithValue("$limit", limit);
            insert.Parameters.AddWithValue("$premium", premium);
            insert.Parameters.AddWithValue("$risk", risk);
            insert.Parameters.AddWithValue("$user", session.UserName);
            insert.Parameters.AddWithValue("$created", now);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var coverage = connection.CreateCommand())
        {
            coverage.Transaction = transaction;
            coverage.CommandText = """
                INSERT INTO policy_coverages (policy_number, coverage_code, limit_cents, deductible_cents)
                SELECT $new, coverage_code, limit_cents, deductible_cents
                FROM policy_coverages WHERE policy_number = $old;
                """;
            coverage.Parameters.AddWithValue("$new", renewalNumber);
            coverage.Parameters.AddWithValue("$old", policyNumber);
            await coverage.ExecuteNonQueryAsync(cancellationToken);
        }

        if (renewalStatus == "Referred")
        {
            await using var referral = connection.CreateCommand();
            referral.Transaction = transaction;
            referral.CommandText = """
                INSERT INTO underwriting_referrals (policy_number, reason, status, created_at)
                VALUES ($policy, 'Renewal risk score requires review', 'Open', $created);
                """;
            referral.Parameters.AddWithValue("$policy", renewalNumber);
            referral.Parameters.AddWithValue("$created", now);
            await referral.ExecuteNonQueryAsync(cancellationToken);
        }

        await AuditWriter.WriteAsync(
            connection,
            transaction,
            session.UserName,
            "RenewPolicy",
            "Policy",
            policyNumber,
            details: $"Renewal policy {renewalNumber}.",
            cancellationToken: cancellationToken);
        transaction.Commit();
        return renewalNumber;
    }

    public async Task SetStatusAsync(
        UserSession session,
        string policyNumber,
        string action,
        string reason,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator, UserRole.ServiceRepresentative);
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length > 300)
        {
            throw new DomainValidationException("A reason of at most 300 characters is required.");
        }

        var (expected, next) = action switch
        {
            "Cancel" => ("Active", "Cancelled"),
            "Reinstate" => ("Cancelled", "Active"),
            _ => throw new DomainValidationException("Unsupported policy status action.")
        };
        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = """
            UPDATE policies SET status = $next
            WHERE policy_number = $policy AND status = $expected
              AND ($next <> 'Active' OR expiration_date >= $today);
            """;
        update.Parameters.AddWithValue("$next", next);
        update.Parameters.AddWithValue("$policy", policyNumber);
        update.Parameters.AddWithValue("$expected", expected);
        update.Parameters.AddWithValue("$today", DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime.Date).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new DomainValidationException($"Policy cannot transition to {next} from its current state or date.");
        }

        await AuditWriter.WriteAsync(
            connection,
            transaction,
            session.UserName,
            action + "Policy",
            "Policy",
            policyNumber,
            details: reason.Trim(),
            cancellationToken: cancellationToken);
        transaction.Commit();
    }

    public async Task<IReadOnlyList<Policy>> SearchAsync(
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
            SELECT policy_number, customer_id, property_id, status, effective_date, expiration_date,
                   coverage_limit_cents, annual_premium_cents, risk_score
            FROM policies
            WHERE ($query = '' OR policy_number LIKE $pattern OR customer_id LIKE $pattern OR property_id LIKE $pattern)
            ORDER BY created_at DESC
            LIMIT 250;
            """;
        var term = query?.Trim() ?? string.Empty;
        command.Parameters.AddWithValue("$query", term);
        command.Parameters.AddWithValue("$pattern", $"%{term}%");
        var results = new List<Policy>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new Policy(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                DateOnly.Parse(reader.GetString(4), CultureInfo.InvariantCulture),
                DateOnly.Parse(reader.GetString(5), CultureInfo.InvariantCulture),
                FromCents(reader.GetInt64(6)),
                FromCents(reader.GetInt64(7)),
                reader.GetInt32(8)));
        }

        return results;
    }

    private static async Task<(string CustomerId, string State, string ConstructionType, int YearBuilt, int ProtectionClass, decimal InsuredValue)> ReadPropertyAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string propertyId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT customer_id, state, construction_type, year_built, protection_class, insured_value_cents
            FROM properties WHERE property_id = $id;
            """;
        command.Parameters.AddWithValue("$id", propertyId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new DomainValidationException("Property was not found.");
        }

        return (
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetInt32(3),
            reader.GetInt32(4),
            FromCents(reader.GetInt64(5)));
    }

    private static async Task<bool> HasMoratoriumAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string state,
        DateOnly effective,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT EXISTS(
                SELECT 1 FROM moratoriums
                WHERE active = 1 AND state = $state
                  AND starts_on <= $effective AND ends_on >= $effective);
            """;
        command.Parameters.AddWithValue("$state", state);
        command.Parameters.AddWithValue("$effective", effective.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) == 1;
    }

    private static async Task<int> CountPropertyClaimsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string propertyId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT COUNT(*) FROM claims c
            JOIN policies p ON p.policy_number = c.policy_number
            WHERE p.property_id = $property;
            """;
        command.Parameters.AddWithValue("$property", propertyId);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    private static int CalculateRisk(
        (string CustomerId, string State, string ConstructionType, int YearBuilt, int ProtectionClass, decimal InsuredValue) property,
        int priorClaims,
        int currentYear)
    {
        var ageFactor = Math.Max(0, currentYear - property.YearBuilt) / 4;
        var constructionAdjustment = property.ConstructionType switch
        {
            "Brick" => -8,
            "Masonry" => -12,
            "FireResistive" => -18,
            _ => 8
        };
        return Math.Clamp(25 + property.ProtectionClass * 4 + ageFactor + constructionAdjustment + priorClaims * 12, 0, 100);
    }

    private static decimal CalculatePremium(decimal limit, int risk, string constructionType)
    {
        var constructionFactor = constructionType switch
        {
            "Brick" => 0.94m,
            "Masonry" => 0.88m,
            "FireResistive" => 0.76m,
            _ => 1.18m
        };
        var riskFactor = 0.65m + risk / 100m;
        return decimal.Round(limit * 0.0025m * constructionFactor * riskFactor, 2, MidpointRounding.AwayFromZero);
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

    private static long ToCents(decimal amount) =>
        checked((long)decimal.Round(amount * 100m, 0, MidpointRounding.AwayFromZero));

    private static decimal FromCents(long amount) => amount / 100m;
}
