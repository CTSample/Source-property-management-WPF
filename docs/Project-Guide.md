# Project summary, technology stack, and run guide

## Project summary

Northstar Property Insurance Training Workbench is a Windows desktop sample for exploring property-insurance workflows with synthetic data. It includes customer and property management, policy lifecycle, claims, underwriting, billing, reinsurance, reporting, administration, audit, and batch processing.

The WPF desktop client and command-line tools call shared business services and use a local SQLite database. There is no separate application server or cloud service. This is a training application, not a production insurance system.

## Technology stack

| Area | Technology |
|---|---|
| Language | C# |
| Desktop UI | WPF and XAML, targeting `net10.0-windows` |
| Runtime and build | .NET 10 SDK; SDK 10.0.405 was used for validation |
| Database | Local SQLite file via `Microsoft.Data.Sqlite` 10.0.0 and `SQLitePCLRaw.bundle_e_sqlite3` 3.0.5 |
| Security simulation | Role checks, session expiry, lockout, and salted PBKDF2-SHA256 password hashes |
| Tests | xUnit 2.9.3 and Microsoft.NET.Test.Sdk 17.14.1 |
| Scripts | PowerShell for build, setup, launch, jobs, backup, and restore |
| Operating system | Windows x64 |

This is the agreed modern .NET 10 compatibility profile, not a historically tested 2002-2010 build. See [Architecture](Architecture.md) for the component and dependency inventory.

## Run the application

### Prerequisites

- Windows x64 and the .NET 10 SDK. A .NET runtime alone is not sufficient.
- Windows PowerShell or PowerShell 7.
- Network access may be needed for the initial NuGet package restore. No separate database server is required.

The supplied scripts look for a user-local SDK under `%LOCALAPPDATA%\dotnet-sdk-10` first, then for `dotnet` on PATH.

### Build and test

Open PowerShell and run:

```powershell
cd C:\DeliveryCurator\sonar_skill\PropertyInsurance-WPF
.\scripts\Build-Test.ps1
```

### Initialize the demo account

Run this once for a new demo database:

```powershell
.\scripts\Initialize-Demo.ps1
```

At `Administrator account [demo.admin]:`, press Enter to use **demo.admin**. Enter a display name, then choose and confirm a password. The password must have at least 12 characters, including uppercase, lowercase, and numeric characters. Password entry is not displayed on screen; no default password is supplied.

Initialization opens or creates the configured database and seeds it when empty. It does not reset an existing database; if an active account already exists, manage users from the administration screen instead.

### Launch and sign in

```powershell
.\scripts\Launch-Desktop.ps1
```

Sign in with **demo.admin** and the password chosen during initialization. By default, the database is stored at `%LOCALAPPDATA%\PropertyInsuranceDemo\property-insurance.db`.

### Use a separate database

To create a separate demo, choose a path that does not already exist. Use the same path for initialization and launch:

```powershell
$db = "$env:TEMP\NorthstarTraining\sample.db"
.\scripts\Initialize-Demo.ps1 -DatabasePath $db
.\scripts\Launch-Desktop.ps1 -DatabasePath $db
```

The initialization script sets up the selected file; it does not erase it if it already exists. Never use a production or shared database.

## Troubleshooting and limitations

- **Invalid username or password:** use `demo.admin`, the password chosen during successful setup, and the same database path for both scripts.
- **First-time setup says an active account exists:** that database has already been provisioned. Use its existing account or select a new database path; do not delete the existing database to reset it.
- **SDK not found:** install the .NET 10 SDK, not just the runtime, and reopen PowerShell.
- **Database locked:** close other instances of the sample and any running jobs, then retry.
- The database is local and writable by the operating-system user; application role checks are not a security boundary against that user. Do not use real customer data or production credentials.
- Post-login desktop flows were not manually verified during the recorded acceptance run. Correspondence is a local preview only; there is no email delivery or separate application server.

See [Operations](Operations.md) for jobs and backup/restore, and [Acceptance](Acceptance.md) for recorded test results and limitations.
