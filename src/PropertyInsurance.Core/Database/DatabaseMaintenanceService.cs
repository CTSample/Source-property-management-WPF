using Microsoft.Data.Sqlite;

namespace PropertyInsurance.Core.Database;

public sealed class DatabaseMaintenanceService(DatabaseOptions options)
{
    public async Task CreateBackupAsync(
        string destinationPath,
        CancellationToken cancellationToken = default)
    {
        var destination = Path.GetFullPath(destinationPath);
        EnsureDifferentPath(destination);
        if (File.Exists(destination))
        {
            throw new IOException("Backup destination already exists; choose a new path.");
        }

        var directory = Path.GetDirectoryName(destination);
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new InvalidOperationException("Backup path must include a directory.");
        }

        Directory.CreateDirectory(directory);
        await using var source = await OpenAsync(options.DatabasePath, SqliteOpenMode.ReadOnly, cancellationToken);
        await using var target = await OpenAsync(destination, SqliteOpenMode.ReadWriteCreate, cancellationToken);
        source.BackupDatabase(target);
    }

    public async Task RestoreAsync(
        string backupPath,
        CancellationToken cancellationToken = default)
    {
        var sourcePath = Path.GetFullPath(backupPath);
        EnsureDifferentPath(sourcePath);
        if (!File.Exists(sourcePath))
        {
            throw new FileNotFoundException("The selected backup file does not exist.", sourcePath);
        }

        var targetDirectory = Path.GetDirectoryName(options.DatabasePath);
        if (string.IsNullOrWhiteSpace(targetDirectory))
        {
            throw new InvalidOperationException("Database path must include a directory.");
        }

        Directory.CreateDirectory(targetDirectory);
        SqliteConnection.ClearAllPools();
        await using var source = await OpenAsync(sourcePath, SqliteOpenMode.ReadOnly, cancellationToken);
        await using var target = await OpenAsync(options.DatabasePath, SqliteOpenMode.ReadWriteCreate, cancellationToken);
        source.BackupDatabase(target);
    }

    private void EnsureDifferentPath(string otherPath)
    {
        if (string.Equals(
                Path.GetFullPath(options.DatabasePath),
                otherPath,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Source and destination database paths must be different.");
        }
    }

    private static async Task<SqliteConnection> OpenAsync(
        string path,
        SqliteOpenMode mode,
        CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Pooling = false
        }.ToString());
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}
