# Northstar Property Insurance Training Workbench

A locally runnable, fictional property-insurance desktop sample built with WPF/XAML, .NET 10, and SQLite. All names, policies, and financial records are synthetic. It has no cloud dependency, external integration, or network listener.

## Historical fit and agreed compatibility profile

The requested technology and era were WPF/XAML, 2002–2010. The range includes years before WPF existed; WPF belongs to the later .NET Framework 3.0 period. The user approved implementing a **modern compatibility profile** instead: WPF on .NET 10 with local SQLite. This project is not a historically accurate 2002–2010 build, and the historical Framework/Visual Studio profile has not been built or tested.

Web search was unavailable during research. The choices were checked against direct official documentation: [WPF overview](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/overview/), [.NET Framework version history](https://learn.microsoft.com/en-us/dotnet/framework/install/versions-and-dependencies), [.NET support policy](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core), and [SQLite appropriate uses](https://www.sqlite.org/whentouse.html). WPF is Windows-only; SQLite is used as an embedded local application database, not as a shared network service.

## Requirements

- Windows x64 with the .NET 10 SDK to build and run the WPF desktop client.
- PowerShell 7 or Windows PowerShell for the supplied scripts.
- No separate database server, administrator-installed service, or inbound firewall rule.
- The tested workspace SDK was .NET SDK 10.0.405, installed under the current user's local profile. Exact validation results are in [Acceptance](docs/Acceptance.md).

## Build, test, and launch

For a combined project summary, technology stack, and first-run walkthrough, see the [Project Guide](docs/Project-Guide.md).

From this directory:

```powershell
.\scripts\Build-Test.ps1
.\scripts\Initialize-Demo.ps1
.\scripts\Launch-Desktop.ps1
```

`Initialize-Demo.ps1` creates or opens the configured local database, seeds it only when empty, then securely prompts for the first `demo.admin` password. No demo password is committed or printed. Other seeded identities are inactive and have no password until an administrator provisions them. Set `-DatabasePath` on initialization and launch to use an isolated database:

```powershell
.\scripts\Initialize-Demo.ps1 -DatabasePath "$env:TEMP\NorthstarTraining\sample.db"
.\scripts\Launch-Desktop.ps1 -DatabasePath "$env:TEMP\NorthstarTraining\sample.db"
```

By default the database is `%LOCALAPPDATA%\PropertyInsuranceDemo\property-insurance.db`; documents live in a sibling `Documents` directory. `PROPERTY_INSURANCE_DB` overrides this path for the process. Do not point the sample at an existing business or production database.

The desktop provides login, role-filtered navigation, bounded search, data grids, input validation, status feedback, and actions for customers/properties and history, policy lifecycle, claims and recoveries, underwriting referrals/moratoriums, billing, reinsurance, workflow/tasks/documents/notifications/local correspondence previews, reports, administration/audit, and batch runs. The business and persistence layer is in `PropertyInsurance.Core`; the client is `PropertyInsurance.Wpf`; the console operations entry point is `PropertyInsurance.Cli`.

## Operations

See [Operations](docs/Operations.md) for user provisioning, scheduled jobs, consistent SQLite backup/restore, and safe reset guidance. See [Architecture](docs/Architecture.md) for modules, data, dependencies, and the no-network matrix.

Useful CLI commands:

```powershell
dotnet run --project .\src\PropertyInsurance.Cli -- --help
dotnet run --project .\src\PropertyInsurance.Cli -- --counts
dotnet run --project .\src\PropertyInsurance.Cli -- --job reserve-diary
dotnet run --project .\src\PropertyInsurance.Cli -- --scheduled-job reserve-diary
```

`--job` authenticates interactively as an application administrator. `--scheduled-job` is intended for a local Windows Task Scheduler invocation and uses a local scheduler session; it is not a server-side identity boundary.

## Security and limitations

This is a non-production training application. Passwords are stored as salted PBKDF2-SHA256 hashes; session expiry, lockout, role checks, audit records, and transaction boundaries are implemented in the local business layer. Since the WPF process directly accesses a user-writable SQLite file, these checks are not a security boundary against a local user who can alter the database or run arbitrary code. Do not use real personal information, credentials, insurance decisions, payment instruments, or production funds.

Known scope gaps are recorded explicitly in [Acceptance](docs/Acceptance.md): correspondence templates are fixed seeded local previews, there is no production deployment model or independently secured server, and post-login desktop flows were not manually exercised. The historical-era environment is untested.

## Source measurement

Run `.\scripts\Measure-Loc.ps1` for reproducible C# and XAML line totals by application and test. It excludes generated `bin`/`obj`, binaries, package code, and documentation; the script explains how comment-only lines are treated. The measured result is recorded in [Acceptance](docs/Acceptance.md), not estimated.
