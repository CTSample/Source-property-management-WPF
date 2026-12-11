using System.Text.Json;
using PropertyInsurance.Core;
using PropertyInsurance.Core.Database;
using PropertyInsurance.Core.Security;

var services = new PropertyInsuranceServices(DatabaseOptions.FromEnvironment());
try
{
    if (args.Length > 0 && args[0] == "--restore")
    {
        Environment.ExitCode = await RestoreAsync(args, services);
    }
    else
    {
        await services.Initializer.InitializeAsync();
        await services.Seeder.SeedIfEmptyAsync();
        Environment.ExitCode = await RunAsync(args, services);
    }
}
catch (Exception exception)
{
    Console.Error.WriteLine($"Operation failed: {exception.Message}");
    Environment.ExitCode = 1;
}

static async Task<int> RunAsync(string[] args, PropertyInsuranceServices services)
{
    if (args.Length == 0 || args[0] is "--help" or "-h")
    {
        PrintUsage();
        return 0;
    }

    switch (args[0])
    {
        case "--setup-admin":
        {
            var userName = ReadLineWithDefault("Administrator account", "demo.admin");
            var displayName = ReadLineWithDefault("Display name", "Demo Administrator");
            var password = ReadSecret("New password");
            var confirmation = ReadSecret("Confirm password");
            if (!string.Equals(password, confirmation, StringComparison.Ordinal))
            {
                Console.Error.WriteLine("Passwords did not match.");
                return 2;
            }

            await services.Authentication.BootstrapFirstAdministratorAsync(userName, displayName, password);
            Console.WriteLine("Administrator provisioned. No password was written to disk or printed.");
            return 0;
        }
        case "--counts":
        {
            var counts = await services.Seeder.GetCountsAsync();
            Console.WriteLine(JsonSerializer.Serialize(counts, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }
        case "--backup" when args.Length == 2:
        {
            await new DatabaseMaintenanceService(services.Connections.Options).CreateBackupAsync(args[1]);
            Console.WriteLine($"Consistent SQLite backup created at {Path.GetFullPath(args[1])}.");
            return 0;
        }
        case "--job" when args.Length == 2:
        {
            Console.Write("Administrator user name: ");
            var userName = Console.ReadLine() ?? string.Empty;
            var password = ReadSecret("Password");
            var session = await services.Authentication.SignInAsync(userName, password);
            var run = await services.BatchJobs.RunAsync(session, args[1]);
            Console.WriteLine(JsonSerializer.Serialize(run, new JsonSerializerOptions { WriteIndented = true }));
            await services.Authentication.SignOutAsync(session);
            return 0;
        }
        case "--scheduled-job" when args.Length == 2:
        {
            var run = await services.BatchJobs.RunScheduledAsync(args[1]);
            Console.WriteLine(JsonSerializer.Serialize(run, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }
        default:
            PrintUsage();
            return 2;
    }
}

static async Task<int> RestoreAsync(string[] args, PropertyInsuranceServices services)
{
    if (args.Length != 2 && (args.Length != 4 || args[2] != "--confirm-target"))
    {
        PrintUsage();
        return 2;
    }

    var target = services.Connections.Options.DatabasePath;
    Console.WriteLine($"This replaces the current demo database: {target}");
    var confirmation = args.Length == 4
        ? args[3]
        : ReadRestoreConfirmation();
    var confirmedPath = Path.GetFullPath(confirmation.Trim());
    if (!string.Equals(confirmedPath, target, StringComparison.OrdinalIgnoreCase))
    {
        Console.Error.WriteLine("Restore cancelled; the confirmation did not match.");
        return 2;
    }

    await new DatabaseMaintenanceService(services.Connections.Options).RestoreAsync(args[1]);
    Console.WriteLine("Database restored from the selected backup.");
    return 0;
}

static string ReadRestoreConfirmation()
{
    Console.Write("Close the desktop app and jobs, then type the exact target path to confirm: ");
    return Console.ReadLine()?.Trim() ?? string.Empty;
}

static string ReadLineWithDefault(string prompt, string defaultValue)
{
    Console.Write($"{prompt} [{defaultValue}]: ");
    var value = Console.ReadLine();
    return string.IsNullOrWhiteSpace(value) ? defaultValue : value.Trim();
}

static string ReadSecret(string prompt)
{
    Console.Write($"{prompt}: ");
    var value = new System.Text.StringBuilder();
    while (true)
    {
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter)
        {
            Console.WriteLine();
            return value.ToString();
        }

        if (key.Key == ConsoleKey.Backspace && value.Length > 0)
        {
            value.Length--;
        }
        else if (!char.IsControl(key.KeyChar))
        {
            value.Append(key.KeyChar);
        }
    }
}

static void PrintUsage()
{
    Console.WriteLine("""
        PropertyInsurance local operations
          --setup-admin       Provision demo.admin during first-run setup (interactive)
          --counts            Print actual synthetic seed counts
          --backup <path>     Create a consistent backup (destination must not exist)
          --restore <path>    Restore a backup after exact-path confirmation
            --confirm-target <path>
                              Supply the exact database path as confirmation
          --job <name>        Run a job after interactive administrator sign-in
          --scheduled-job <name>
                              Run a built-in job from a Windows Task Scheduler task

        Jobs: expiration-renewal, billing-reconciliation, fraud-review, reserve-diary
        Database path override: PROPERTY_INSURANCE_DB
        """);
}
