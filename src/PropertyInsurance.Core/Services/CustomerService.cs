using System.Globalization;
using Microsoft.Data.Sqlite;
using PropertyInsurance.Core.Database;
using PropertyInsurance.Core.Security;

namespace PropertyInsurance.Core.Services;

public sealed class CustomerService(SqliteConnectionFactory connections, TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public async Task<IReadOnlyList<Customer>> SearchAsync(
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
            SELECT customer_id, first_name, last_name, email, phone, status, created_at
            FROM customers
            WHERE ($query = '' OR customer_id LIKE $pattern OR first_name LIKE $pattern OR
                   last_name LIKE $pattern OR email LIKE $pattern)
            ORDER BY last_name, first_name
            LIMIT 250;
            """;
        var term = query?.Trim() ?? string.Empty;
        command.Parameters.AddWithValue("$query", term);
        command.Parameters.AddWithValue("$pattern", $"%{term}%");
        var results = new List<Customer>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new Customer(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                DateTimeOffset.Parse(reader.GetString(6), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
        }

        return results;
    }

    public async Task<string> CreateAsync(
        UserSession session,
        CustomerDraft draft,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator, UserRole.ServiceRepresentative);
        var first = RequireText(draft.FirstName, "First name", 80);
        var last = RequireText(draft.LastName, "Last name", 80);
        var email = RequireText(draft.Email, "Email", 160).ToLowerInvariant();
        var phone = RequireText(draft.Phone, "Phone", 32);
        if (!email.Contains('@', StringComparison.Ordinal) || email.EndsWith('@'))
        {
            throw new DomainValidationException("Enter a valid email address.");
        }

        var id = $"CUS-{Guid.NewGuid():N}"[..12].ToUpperInvariant();
        var now = _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO customers
                (customer_id, first_name, last_name, email, phone, status, created_at, updated_at)
            VALUES ($id, $first, $last, $email, $phone, 'Active', $created, $updated);
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$first", first);
        command.Parameters.AddWithValue("$last", last);
        command.Parameters.AddWithValue("$email", email);
        command.Parameters.AddWithValue("$phone", phone);
        command.Parameters.AddWithValue("$created", now);
        command.Parameters.AddWithValue("$updated", now);
        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
            await AuditWriter.WriteAsync(
                connection,
                transaction,
                session.UserName,
                "CreateCustomer",
                "Customer",
                id,
                details: $"Customer created: {last}, {first}.",
                cancellationToken: cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return id;
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode == 19)
        {
            throw new DomainValidationException("A customer with this email address already exists.");
        }
    }

    public async Task UpdateAsync(
        UserSession session,
        string customerId,
        CustomerDraft draft,
        string status,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator, UserRole.ServiceRepresentative);
        var first = RequireText(draft.FirstName, "First name", 80);
        var last = RequireText(draft.LastName, "Last name", 80);
        var email = RequireText(draft.Email, "Email", 160).ToLowerInvariant();
        var phone = RequireText(draft.Phone, "Phone", 32);
        if (!email.Contains('@', StringComparison.Ordinal) || email.EndsWith('@') ||
            status is not ("Active" or "Inactive" or "Prospect"))
        {
            throw new DomainValidationException("Customer email address or status is invalid.");
        }

        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = """
            UPDATE customers
            SET first_name = $first, last_name = $last, email = $email, phone = $phone,
                status = $status, updated_at = $updated
            WHERE customer_id = $id;
            """;
        update.Parameters.AddWithValue("$first", first);
        update.Parameters.AddWithValue("$last", last);
        update.Parameters.AddWithValue("$email", email);
        update.Parameters.AddWithValue("$phone", phone);
        update.Parameters.AddWithValue("$status", status);
        update.Parameters.AddWithValue("$updated", _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
        update.Parameters.AddWithValue("$id", customerId);
        try
        {
            if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new DomainValidationException("Customer was not found.");
            }

            await AuditWriter.WriteAsync(
                connection,
                transaction,
                session.UserName,
                "UpdateCustomer",
                "Customer",
                customerId,
                details: $"Status={status}.",
                cancellationToken: cancellationToken);
            transaction.Commit();
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode == 19)
        {
            throw new DomainValidationException("Another customer already uses this email address.");
        }
    }

    public async Task<CustomerDetails> GetDetailsAsync(
        UserSession session,
        string customerId,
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
            SELECT c.customer_id, c.first_name, c.last_name, c.email, c.phone, c.status, c.created_at,
                   (SELECT COUNT(*) FROM properties x WHERE x.customer_id = c.customer_id),
                   (SELECT COUNT(*) FROM policies p WHERE p.customer_id = c.customer_id),
                   (SELECT COUNT(*) FROM claims q JOIN policies p ON p.policy_number = q.policy_number
                    WHERE p.customer_id = c.customer_id)
            FROM customers c WHERE c.customer_id = $id;
            """;
        command.Parameters.AddWithValue("$id", customerId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new DomainValidationException("Customer was not found.");
        }

        var customer = new Customer(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            DateTimeOffset.Parse(reader.GetString(6), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
        return new CustomerDetails(customer, reader.GetInt64(7), reader.GetInt64(8), reader.GetInt64(9));
    }

    public async Task<IReadOnlyList<CustomerHistoryEntry>> GetHistoryAsync(
        UserSession session,
        string customerId,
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
            SELECT event_at, entity_type, entity_id, summary
            FROM (
                SELECT c.created_at AS event_at, 'Customer' AS entity_type,
                       c.customer_id AS entity_id, 'Customer record created' AS summary
                FROM customers c WHERE c.customer_id = $customer
                UNION ALL
                SELECT h.created_at, 'Property', h.property_id, h.action || ': ' || h.details
                FROM property_history h
                JOIN properties property ON property.property_id = h.property_id
                WHERE property.customer_id = $customer
                UNION ALL
                SELECT policy.created_at, 'Policy', policy.policy_number,
                       'Policy created with status ' || policy.status
                FROM policies policy WHERE policy.customer_id = $customer
                UNION ALL
                SELECT claim.created_at, 'Claim', claim.claim_number,
                       'Claim reported with status ' || claim.status
                FROM claims claim
                JOIN policies policy ON policy.policy_number = claim.policy_number
                WHERE policy.customer_id = $customer
                UNION ALL
                SELECT invoice.created_at, 'Invoice', invoice.invoice_number,
                       'Invoice created with status ' || invoice.status
                FROM invoices invoice
                JOIN policies policy ON policy.policy_number = invoice.policy_number
                WHERE policy.customer_id = $customer
                UNION ALL
                SELECT activity.created_at, 'Claim activity', activity.claim_number,
                       activity.activity_type || ': ' || activity.note
                FROM claim_activities activity
                JOIN claims claim ON claim.claim_number = activity.claim_number
                JOIN policies policy ON policy.policy_number = claim.policy_number
                WHERE policy.customer_id = $customer
            )
            ORDER BY event_at DESC
            LIMIT 100;
            """;
        command.Parameters.AddWithValue("$customer", customerId);
        var rows = new List<CustomerHistoryEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new CustomerHistoryEntry(
                DateTimeOffset.Parse(reader.GetString(0), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3)));
        }

        return rows;
    }

    public async Task<string> AddPropertyAsync(
        UserSession session,
        PropertyDraft draft,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator, UserRole.ServiceRepresentative);
        var property = ValidatePropertyDraft(draft);
        var propertyId = $"PROP-{Guid.NewGuid():N}"[..13].ToUpperInvariant();
        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO properties
                (property_id, customer_id, address_line1, city, state, postal_code,
                 construction_type, year_built, protection_class, insured_value_cents, created_at)
            VALUES ($id, $customer, $address, $city, $state, $postal, $construction,
                    $year, $class, $value, $created);
            """;
        command.Parameters.AddWithValue("$id", propertyId);
        command.Parameters.AddWithValue("$customer", property.CustomerId);
        command.Parameters.AddWithValue("$address", property.AddressLine1);
        command.Parameters.AddWithValue("$city", property.City);
        command.Parameters.AddWithValue("$state", property.State);
        command.Parameters.AddWithValue("$postal", property.PostalCode);
        command.Parameters.AddWithValue("$construction", property.ConstructionType);
        command.Parameters.AddWithValue("$year", property.YearBuilt);
        command.Parameters.AddWithValue("$class", property.ProtectionClass);
        command.Parameters.AddWithValue("$value", property.InsuredValueCents);
        var createdAt = _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
        command.Parameters.AddWithValue("$created", createdAt);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await using (var history = connection.CreateCommand())
        {
            history.Transaction = transaction;
            history.CommandText = """
                INSERT INTO property_history
                    (property_id, action, details, created_by, created_at)
                VALUES ($property, 'Created', 'Initial property details recorded.', $user, $created);
                """;
            history.Parameters.AddWithValue("$property", propertyId);
            history.Parameters.AddWithValue("$user", session.UserName);
            history.Parameters.AddWithValue("$created", createdAt);
            await history.ExecuteNonQueryAsync(cancellationToken);
        }

        await AuditWriter.WriteAsync(
            connection,
            transaction,
            session.UserName,
            "CreateProperty",
            "Property",
            propertyId,
            cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return propertyId;
    }

    public async Task<IReadOnlyList<PropertyRisk>> SearchPropertiesAsync(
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
            UserRole.Auditor);
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT property_id, customer_id, address_line1, city, state, postal_code,
                   construction_type, year_built, protection_class, insured_value_cents
            FROM properties
            WHERE ($query = '' OR property_id LIKE $pattern OR customer_id LIKE $pattern OR
                   address_line1 LIKE $pattern OR city LIKE $pattern)
            ORDER BY property_id DESC
            LIMIT 250;
            """;
        var term = query?.Trim() ?? string.Empty;
        command.Parameters.AddWithValue("$query", term);
        command.Parameters.AddWithValue("$pattern", $"%{term}%");
        var rows = new List<PropertyRisk>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new PropertyRisk(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6),
                reader.GetInt32(7),
                reader.GetInt32(8),
                FromCents(reader.GetInt64(9))));
        }

        return rows;
    }

    public async Task<PropertyDetails> GetPropertyDetailsAsync(
        UserSession session,
        string propertyId,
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
        var property = (await SearchPropertiesAsync(session, propertyId, cancellationToken))
            .SingleOrDefault(item => string.Equals(item.PropertyId, propertyId, StringComparison.Ordinal))
            ?? throw new DomainValidationException("Property was not found.");
        await using var connection = await connections.OpenAsync(cancellationToken);

        var policies = new List<Policy>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT policy_number, customer_id, property_id, status, effective_date, expiration_date,
                       coverage_limit_cents, annual_premium_cents, risk_score
                FROM policies WHERE property_id = $id ORDER BY effective_date DESC;
                """;
            command.Parameters.AddWithValue("$id", propertyId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                policies.Add(new Policy(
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
        }

        var history = new List<PropertyHistoryEntry>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT action, details, created_at FROM property_history
                WHERE property_id = $id ORDER BY created_at DESC, property_history_id DESC;
                """;
            command.Parameters.AddWithValue("$id", propertyId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                history.Add(new PropertyHistoryEntry(
                    reader.GetString(0),
                    reader.GetString(1),
                    DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
            }
        }

        return new PropertyDetails(property, policies, history);
    }

    public async Task UpdatePropertyAsync(
        UserSession session,
        string propertyId,
        PropertyDraft draft,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), UserRole.Administrator, UserRole.ServiceRepresentative);
        var property = ValidatePropertyDraft(draft);
        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await using var owner = connection.CreateCommand();
        owner.Transaction = transaction;
        owner.CommandText = "SELECT customer_id FROM properties WHERE property_id = $id;";
        owner.Parameters.AddWithValue("$id", propertyId);
        var currentOwner = await owner.ExecuteScalarAsync(cancellationToken) as string;
        if (currentOwner is null)
        {
            throw new DomainValidationException("Property was not found.");
        }

        if (!string.Equals(currentOwner, property.CustomerId, StringComparison.Ordinal))
        {
            throw new DomainValidationException("Property ownership cannot be changed through maintenance.");
        }

        var createdAt = _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
        await using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = """
                UPDATE properties SET address_line1 = $address, city = $city, state = $state,
                    postal_code = $postal, construction_type = $construction, year_built = $year,
                    protection_class = $class, insured_value_cents = $value
                WHERE property_id = $id;
                """;
            update.Parameters.AddWithValue("$address", property.AddressLine1);
            update.Parameters.AddWithValue("$city", property.City);
            update.Parameters.AddWithValue("$state", property.State);
            update.Parameters.AddWithValue("$postal", property.PostalCode);
            update.Parameters.AddWithValue("$construction", property.ConstructionType);
            update.Parameters.AddWithValue("$year", property.YearBuilt);
            update.Parameters.AddWithValue("$class", property.ProtectionClass);
            update.Parameters.AddWithValue("$value", property.InsuredValueCents);
            update.Parameters.AddWithValue("$id", propertyId);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var historyCommand = connection.CreateCommand())
        {
            historyCommand.Transaction = transaction;
            historyCommand.CommandText = """
                INSERT INTO property_history
                    (property_id, action, details, created_by, created_at)
                VALUES ($property, 'Updated', 'Address and risk details updated.', $user, $created);
                """;
            historyCommand.Parameters.AddWithValue("$property", propertyId);
            historyCommand.Parameters.AddWithValue("$user", session.UserName);
            historyCommand.Parameters.AddWithValue("$created", createdAt);
            await historyCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await AuditWriter.WriteAsync(
            connection,
            transaction,
            session.UserName,
            "UpdateProperty",
            "Property",
            propertyId,
            cancellationToken: cancellationToken);
        transaction.Commit();
    }

    private static ValidatedProperty ValidatePropertyDraft(PropertyDraft draft)
    {
        var customer = RequireText(draft.CustomerId, "Customer", 64);
        var address = RequireText(draft.AddressLine1, "Street address", 120);
        var city = RequireText(draft.City, "City", 80);
        var state = RequireText(draft.State, "State", 2).ToUpperInvariant();
        if (state.Length != 2 || draft.YearBuilt is < 1800 or > 2100 ||
            draft.ProtectionClass is < 1 or > 10 || draft.InsuredValue <= 0m)
        {
            throw new DomainValidationException("Property state, year, protection class, or insured value is invalid.");
        }

        return new ValidatedProperty(
            customer,
            address,
            city,
            state,
            RequireText(draft.PostalCode, "Postal code", 16),
            RequireText(draft.ConstructionType, "Construction type", 32),
            draft.YearBuilt,
            draft.ProtectionClass,
            ToCents(draft.InsuredValue));
    }

    private static string RequireText(string? value, string label, int maxLength)
    {
        var trimmed = value?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || trimmed.Length > maxLength)
        {
            throw new DomainValidationException($"{label} is required and must be at most {maxLength} characters.");
        }

        return trimmed;
    }

    private static long ToCents(decimal amount) =>
        checked((long)decimal.Round(amount * 100m, 0, MidpointRounding.AwayFromZero));

    private static decimal FromCents(long amount) => amount / 100m;

    private sealed record ValidatedProperty(
        string CustomerId,
        string AddressLine1,
        string City,
        string State,
        string PostalCode,
        string ConstructionType,
        int YearBuilt,
        int ProtectionClass,
        long InsuredValueCents);
}
