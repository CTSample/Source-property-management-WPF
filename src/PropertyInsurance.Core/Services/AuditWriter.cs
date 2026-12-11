using System.Globalization;
using Microsoft.Data.Sqlite;

namespace PropertyInsurance.Core.Services;

internal static class AuditWriter
{
    public static async Task WriteAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string userName,
        string action,
        string entityType,
        string entityId,
        string outcome = "Success",
        string details = "",
        CancellationToken cancellationToken = default)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO audit_events
                (username, action, entity_type, entity_id, outcome, details, created_at)
            VALUES ($username, $action, $entity, $id, $outcome, $details, $created);
            """;
        command.Parameters.AddWithValue("$username", userName);
        command.Parameters.AddWithValue("$action", action);
        command.Parameters.AddWithValue("$entity", entityType);
        command.Parameters.AddWithValue("$id", entityId);
        command.Parameters.AddWithValue("$outcome", outcome);
        command.Parameters.AddWithValue("$details", details);
        command.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
