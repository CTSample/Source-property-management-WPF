using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using PropertyInsurance.Core.Database;
using PropertyInsurance.Core.Security;

namespace PropertyInsurance.Core.Services;

public sealed class WorkflowService(SqliteConnectionFactory connections, TimeProvider? timeProvider = null)
{
    private const long MaximumDocumentBytes = 10 * 1024 * 1024;
    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".pdf", ".png", ".jpg", ".jpeg"
    };
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public async Task<IReadOnlyList<WorkItem>> GetWorkItemsAsync(
        UserSession session,
        bool includeCompleted = false,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), Enum.GetValues<UserRole>());
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT work_item_id, title, description, COALESCE(assigned_to, ''), status, due_date, priority
            FROM work_items
            WHERE ($include = 1 OR status IN ('Open','InProgress'))
              AND ($role = 'Administrator' OR assigned_to IS NULL OR assigned_to = $user)
            ORDER BY CASE priority WHEN 'Urgent' THEN 0 WHEN 'High' THEN 1 ELSE 2 END, due_date
            LIMIT 250;
            """;
        command.Parameters.AddWithValue("$include", includeCompleted ? 1 : 0);
        command.Parameters.AddWithValue("$role", session.Role.ToString());
        command.Parameters.AddWithValue("$user", session.UserName);
        var rows = new List<WorkItem>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new WorkItem(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                DateOnly.Parse(reader.GetString(5), CultureInfo.InvariantCulture),
                reader.GetString(6)));
        }

        return rows;
    }

    public async Task<long> CreateWorkItemAsync(
        UserSession session,
        string title,
        string description,
        string? entityType,
        string? entityId,
        string? assignedTo,
        DateOnly dueDate,
        string priority,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), Enum.GetValues<UserRole>());
        var cleanTitle = RequireText(title, "Task title", 120);
        var cleanDescription = RequireText(description, "Task description", 1000);
        var cleanPriority = priority.Trim();
        if (cleanPriority is not ("Low" or "Normal" or "High" or "Urgent"))
        {
            throw new DomainValidationException("Task priority is invalid.");
        }

        var assigned = assignedTo?.Trim();
        if (!string.IsNullOrEmpty(assigned))
        {
            await EnsureActiveUserAsync(assigned, cancellationToken);
        }

        var now = _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO work_items
                (title, description, entity_type, entity_id, assigned_to, status, priority, due_date, created_by, created_at)
            VALUES ($title, $description, $entity_type, $entity_id, $assigned, 'Open', $priority, $due, $user, $created);
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("$title", cleanTitle);
        command.Parameters.AddWithValue("$description", cleanDescription);
        command.Parameters.AddWithValue("$entity_type", (object?)entityType?.Trim() ?? DBNull.Value);
        command.Parameters.AddWithValue("$entity_id", (object?)entityId?.Trim() ?? DBNull.Value);
        command.Parameters.AddWithValue("$assigned", (object?)assigned ?? DBNull.Value);
        command.Parameters.AddWithValue("$priority", cleanPriority);
        command.Parameters.AddWithValue("$due", dueDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$user", session.UserName);
        command.Parameters.AddWithValue("$created", now);
        var id = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        if (!string.IsNullOrEmpty(assigned))
        {
            await using var notification = connection.CreateCommand();
            notification.Transaction = transaction;
            notification.CommandText = """
                INSERT INTO notifications (username, title, message, created_at)
                VALUES ($user, 'Task assigned', $message, $created);
                """;
            notification.Parameters.AddWithValue("$user", assigned);
            notification.Parameters.AddWithValue("$message", cleanTitle);
            notification.Parameters.AddWithValue("$created", now);
            await notification.ExecuteNonQueryAsync(cancellationToken);
        }

        await AuditWriter.WriteAsync(
            connection,
            transaction,
            session.UserName,
            "CreateWorkItem",
            "WorkItem",
            id.ToString(CultureInfo.InvariantCulture),
            cancellationToken: cancellationToken);
        transaction.Commit();
        return id;
    }

    public async Task CompleteWorkItemAsync(
        UserSession session,
        long workItemId,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), Enum.GetValues<UserRole>());
        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE work_items
            SET status = 'Completed', completed_at = $now
            WHERE work_item_id = $id AND status IN ('Open','InProgress')
              AND (assigned_to IS NULL OR assigned_to = $user OR $role = 'Administrator');
            """;
        command.Parameters.AddWithValue("$now", _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$id", workItemId);
        command.Parameters.AddWithValue("$user", session.UserName);
        command.Parameters.AddWithValue("$role", session.Role.ToString());
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new DomainValidationException("Task is not open, is assigned to another user, or was not found.");
        }

        await AuditWriter.WriteAsync(
            connection,
            transaction,
            session.UserName,
            "CompleteWorkItem",
            "WorkItem",
            workItemId.ToString(CultureInfo.InvariantCulture),
            cancellationToken: cancellationToken);
        transaction.Commit();
    }

    public async Task<IReadOnlyList<NotificationSummary>> GetNotificationsAsync(
        UserSession session,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), Enum.GetValues<UserRole>());
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT notification_id, title, message, created_at, read_at
            FROM notifications
            WHERE username = $user
            ORDER BY created_at DESC
            LIMIT 250;
            """;
        command.Parameters.AddWithValue("$user", session.UserName);
        var rows = new List<NotificationSummary>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new NotificationSummary(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                reader.IsDBNull(4)
                    ? null
                    : DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
        }

        return rows;
    }

    public async Task MarkNotificationReadAsync(
        UserSession session,
        long notificationId,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), Enum.GetValues<UserRole>());
        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        var now = _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE notifications SET read_at = $now
            WHERE notification_id = $id AND username = $user AND read_at IS NULL;
            """;
        command.Parameters.AddWithValue("$now", now);
        command.Parameters.AddWithValue("$id", notificationId);
        command.Parameters.AddWithValue("$user", session.UserName);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new DomainValidationException("Notification is already read, belongs to another user, or was not found.");
        }

        await AuditWriter.WriteAsync(
            connection,
            transaction,
            session.UserName,
            "MarkNotificationRead",
            "Notification",
            notificationId.ToString(CultureInfo.InvariantCulture),
            cancellationToken: cancellationToken);
        transaction.Commit();
    }

    public async Task<IReadOnlyList<CorrespondenceTemplate>> GetCorrespondenceTemplatesAsync(
        UserSession session,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), Enum.GetValues<UserRole>());
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT template_code, name, entity_type
            FROM correspondence_templates WHERE active = 1 ORDER BY name;
            """;
        var templates = new List<CorrespondenceTemplate>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            templates.Add(new CorrespondenceTemplate(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2)));
        }

        return templates;
    }

    public async Task<long> GenerateCorrespondenceAsync(
        UserSession session,
        string templateCode,
        string entityId,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(
            session,
            _clock.GetUtcNow(),
            UserRole.Administrator,
            UserRole.ServiceRepresentative,
            UserRole.Underwriter,
            UserRole.Adjuster,
            UserRole.BillingClerk);
        var code = RequireText(templateCode, "Template code", 50);
        var id = RequireText(entityId, "Entity id", 80);
        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await using var template = connection.CreateCommand();
        template.Transaction = transaction;
        template.CommandText = """
            SELECT name, entity_type, subject_template, body_template
            FROM correspondence_templates
            WHERE template_code = $code AND active = 1;
            """;
        template.Parameters.AddWithValue("$code", code);
        await using var templateReader = await template.ExecuteReaderAsync(cancellationToken);
        if (!await templateReader.ReadAsync(cancellationToken))
        {
            throw new DomainValidationException("The selected correspondence template is not active.");
        }

        var templateName = templateReader.GetString(0);
        var entityType = templateReader.GetString(1);
        var subjectTemplate = templateReader.GetString(2);
        var bodyTemplate = templateReader.GetString(3);
        await templateReader.DisposeAsync();

        var recipient = await LoadCorrespondenceRecipientAsync(
            connection,
            transaction,
            entityType,
            id,
            cancellationToken);
        var subject = RenderTemplate(subjectTemplate, recipient.Values);
        var body = RenderTemplate(bodyTemplate, recipient.Values);
        var now = _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO correspondence
                (template_code, entity_type, entity_id, recipient_name, recipient_email,
                 subject, body, created_by, created_at)
            VALUES ($template, $type, $id, $name, $email, $subject, $body, $user, $created);
            SELECT last_insert_rowid();
            """;
        insert.Parameters.AddWithValue("$template", code);
        insert.Parameters.AddWithValue("$type", entityType);
        insert.Parameters.AddWithValue("$id", id);
        insert.Parameters.AddWithValue("$name", recipient.Name);
        insert.Parameters.AddWithValue("$email", recipient.Email);
        insert.Parameters.AddWithValue("$subject", subject);
        insert.Parameters.AddWithValue("$body", body);
        insert.Parameters.AddWithValue("$user", session.UserName);
        insert.Parameters.AddWithValue("$created", now);
        var correspondenceId = Convert.ToInt64(
            await insert.ExecuteScalarAsync(cancellationToken),
            CultureInfo.InvariantCulture);
        await AuditWriter.WriteAsync(
            connection,
            transaction,
            session.UserName,
            "GenerateCorrespondence",
            "Correspondence",
            correspondenceId.ToString(CultureInfo.InvariantCulture),
            details: $"Template={templateName}; Entity={entityType}:{id}.",
            cancellationToken: cancellationToken);
        transaction.Commit();
        return correspondenceId;
    }

    public async Task<IReadOnlyList<CorrespondenceSummary>> SearchCorrespondenceAsync(
        UserSession session,
        string? query = null,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), Enum.GetValues<UserRole>());
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT c.correspondence_id, t.name, c.entity_type, c.entity_id,
                   c.recipient_name, c.recipient_email, c.subject, c.created_at
            FROM correspondence c
            JOIN correspondence_templates t ON t.template_code = c.template_code
            WHERE ($query = '' OR c.entity_id LIKE $pattern OR c.subject LIKE $pattern
                OR c.recipient_name LIKE $pattern OR c.recipient_email LIKE $pattern)
            ORDER BY c.created_at DESC
            LIMIT 250;
            """;
        var term = query?.Trim() ?? string.Empty;
        command.Parameters.AddWithValue("$query", term);
        command.Parameters.AddWithValue("$pattern", $"%{term}%");
        var rows = new List<CorrespondenceSummary>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new CorrespondenceSummary(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6),
                DateTimeOffset.Parse(reader.GetString(7), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
        }

        return rows;
    }

    public async Task<string> GetCorrespondenceBodyAsync(
        UserSession session,
        long correspondenceId,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), Enum.GetValues<UserRole>());
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT body FROM correspondence WHERE correspondence_id = $id;";
        command.Parameters.AddWithValue("$id", correspondenceId);
        var body = await command.ExecuteScalarAsync(cancellationToken) as string;
        return body ?? throw new DomainValidationException("Correspondence record was not found.");
    }

    public async Task<string> UploadDocumentAsync(
        UserSession session,
        string entityType,
        string entityId,
        string sourcePath,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(
            session,
            _clock.GetUtcNow(),
            UserRole.Administrator,
            UserRole.ServiceRepresentative,
            UserRole.Underwriter,
            UserRole.Adjuster);
        var type = RequireText(entityType, "Document entity type", 40);
        var id = RequireText(entityId, "Document entity id", 80);
        var info = new FileInfo(sourcePath);
        if (!info.Exists || info.Length is < 1 or > MaximumDocumentBytes ||
            !AllowedExtensions.Contains(info.Extension))
        {
            throw new DomainValidationException("Choose a non-empty TXT, PDF, PNG, or JPEG file no larger than 10 MB.");
        }

        Directory.CreateDirectory(connections.Options.DocumentDirectory);
        var documentId = Guid.NewGuid().ToString("N");
        var safeExtension = info.Extension.ToLowerInvariant();
        var relativePath = documentId + safeExtension;
        var target = Path.Combine(connections.Options.DocumentDirectory, relativePath);
        var hash = await HashFileAsync(info.FullName, cancellationToken);
        await using var connection = await connections.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        try
        {
            await using (var input = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read))
            await using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await input.CopyToAsync(output, cancellationToken);
            }

            var contentType = safeExtension switch
            {
                ".txt" => "text/plain",
                ".pdf" => "application/pdf",
                ".png" => "image/png",
                _ => "image/jpeg"
            };
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO documents
                    (entity_type, entity_id, display_name, relative_path, content_type, sha256, uploaded_by, created_at)
                VALUES ($type, $entity, $name, $path, $content, $hash, $user, $created);
                """;
            command.Parameters.AddWithValue("$type", type);
            command.Parameters.AddWithValue("$entity", id);
            command.Parameters.AddWithValue("$name", Path.GetFileName(info.Name));
            command.Parameters.AddWithValue("$path", relativePath);
            command.Parameters.AddWithValue("$content", contentType);
            command.Parameters.AddWithValue("$hash", hash);
            command.Parameters.AddWithValue("$user", session.UserName);
            command.Parameters.AddWithValue("$created", _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
            await command.ExecuteNonQueryAsync(cancellationToken);
            await AuditWriter.WriteAsync(
                connection,
                transaction,
                session.UserName,
                "UploadDocument",
                type,
                id,
                details: $"Document={documentId}; SHA256={hash}.",
                cancellationToken: cancellationToken);
            transaction.Commit();
            return documentId;
        }
        catch
        {
            transaction.Rollback();
            if (File.Exists(target))
            {
                File.Delete(target);
            }

            throw;
        }
    }

    public async Task<IReadOnlyList<DocumentSummary>> GetDocumentsAsync(
        UserSession session,
        string entityType,
        string entityId,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), Enum.GetValues<UserRole>());
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT document_id, entity_type, entity_id, display_name, sha256 FROM documents
            WHERE entity_type = $type AND entity_id = $id
            ORDER BY created_at DESC LIMIT 100;
            """;
        command.Parameters.AddWithValue("$type", entityType);
        command.Parameters.AddWithValue("$id", entityId);
        var rows = new List<DocumentSummary>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new DocumentSummary(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4)));
        }

        return rows;
    }

    public async Task<string> ResolveDocumentPathAsync(
        UserSession session,
        long documentId,
        CancellationToken cancellationToken = default)
    {
        AuthorizationRules.Ensure(session, _clock.GetUtcNow(), Enum.GetValues<UserRole>());
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT relative_path FROM documents WHERE document_id = $id;";
        command.Parameters.AddWithValue("$id", documentId);
        var relative = await command.ExecuteScalarAsync(cancellationToken) as string;
        if (string.IsNullOrWhiteSpace(relative) || Path.GetFileName(relative) != relative)
        {
            throw new DomainValidationException("Document was not found or has an invalid stored path.");
        }

        var basePath = Path.GetFullPath(connections.Options.DocumentDirectory) + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(Path.Combine(connections.Options.DocumentDirectory, relative));
        if (!fullPath.StartsWith(basePath, StringComparison.OrdinalIgnoreCase) || !File.Exists(fullPath))
        {
            throw new DomainValidationException("Document file is unavailable.");
        }

        return fullPath;
    }

    private static async Task<CorrespondenceRecipient> LoadCorrespondenceRecipientAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string entityType,
        string entityId,
        CancellationToken cancellationToken)
    {
        var query = entityType switch
        {
            "Claim" => """
                SELECT c.claim_number, p.policy_number, c.loss_date, c.status,
                       c.reserve_cents, c.paid_cents, customer.first_name, customer.last_name, customer.email
                FROM claims c
                JOIN policies p ON p.policy_number = c.policy_number
                JOIN customers customer ON customer.customer_id = p.customer_id
                WHERE c.claim_number = $id;
                """,
            "Policy" => """
                SELECT p.policy_number, p.effective_date, p.expiration_date, p.status,
                       p.annual_premium_cents, customer.first_name, customer.last_name, customer.email
                FROM policies p JOIN customers customer ON customer.customer_id = p.customer_id
                WHERE p.policy_number = $id;
                """,
            "Invoice" => """
                SELECT i.invoice_number, p.policy_number, i.due_date, i.status,
                       i.amount_due_cents - i.amount_paid_cents,
                       customer.first_name, customer.last_name, customer.email
                FROM invoices i
                JOIN policies p ON p.policy_number = i.policy_number
                JOIN customers customer ON customer.customer_id = p.customer_id
                WHERE i.invoice_number = $id;
                """,
            _ => throw new DomainValidationException("Correspondence template has an unsupported entity type.")
        };
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = query;
        command.Parameters.AddWithValue("$id", entityId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new DomainValidationException($"{entityType} record was not found.");
        }

        var name = $"{reader.GetString(entityType == "Claim" ? 6 : 5)} {reader.GetString(entityType == "Claim" ? 7 : 6)}";
        var email = reader.GetString(entityType == "Claim" ? 8 : 7);
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["CustomerName"] = name,
            ["CustomerEmail"] = email
        };
        if (entityType == "Claim")
        {
            values["ClaimNumber"] = reader.GetString(0);
            values["PolicyNumber"] = reader.GetString(1);
            values["LossDate"] = reader.GetString(2);
            values["ClaimStatus"] = reader.GetString(3);
            values["Reserve"] = (reader.GetInt64(4) / 100m).ToString("0.00", CultureInfo.InvariantCulture);
            values["PaidAmount"] = (reader.GetInt64(5) / 100m).ToString("0.00", CultureInfo.InvariantCulture);
        }
        else if (entityType == "Policy")
        {
            values["PolicyNumber"] = reader.GetString(0);
            values["EffectiveDate"] = reader.GetString(1);
            values["ExpirationDate"] = reader.GetString(2);
            values["PolicyStatus"] = reader.GetString(3);
            values["AnnualPremium"] = (reader.GetInt64(4) / 100m).ToString("0.00", CultureInfo.InvariantCulture);
        }
        else
        {
            values["InvoiceNumber"] = reader.GetString(0);
            values["PolicyNumber"] = reader.GetString(1);
            values["DueDate"] = reader.GetString(2);
            values["InvoiceStatus"] = reader.GetString(3);
            values["OutstandingBalance"] = (reader.GetInt64(4) / 100m).ToString("0.00", CultureInfo.InvariantCulture);
        }

        return new CorrespondenceRecipient(name, email, values);
    }

    private static string RenderTemplate(string template, IReadOnlyDictionary<string, string> values)
    {
        var rendered = template;
        foreach (var (key, value) in values)
        {
            rendered = rendered.Replace($"{{{{{key}}}}}", value, StringComparison.Ordinal);
        }

        if (rendered.Contains("{{", StringComparison.Ordinal) || rendered.Contains("}}", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Correspondence template contains an unresolved field.");
        }

        return rendered;
    }

    private async Task EnsureActiveUserAsync(string userName, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM users WHERE username = $user COLLATE NOCASE AND active = 1;";
        command.Parameters.AddWithValue("$user", userName);
        if (await command.ExecuteScalarAsync(cancellationToken) is null)
        {
            throw new DomainValidationException("Assigned user must be active.");
        }
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var bytes = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(bytes);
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

    private sealed record CorrespondenceRecipient(
        string Name,
        string Email,
        IReadOnlyDictionary<string, string> Values);
}
