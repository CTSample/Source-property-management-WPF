namespace PropertyInsurance.Core.Database;

public sealed record DatabaseOptions(string DatabasePath)
{
    public static DatabaseOptions FromEnvironment()
    {
        var configured = Environment.GetEnvironmentVariable("PROPERTY_INSURANCE_DB");
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(root))
        {
            throw new InvalidOperationException("The local application-data directory is unavailable.");
        }

        var path = string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(root, "PropertyInsuranceDemo", "property-insurance.db")
            : Path.GetFullPath(configured);
        return new DatabaseOptions(path);
    }

    public string DocumentDirectory => Path.Combine(
        Path.GetDirectoryName(DatabasePath) ?? throw new InvalidOperationException("Database path has no parent."),
        "Documents");
}
