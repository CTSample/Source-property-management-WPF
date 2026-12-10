# Operations

## Build and test

Run from the project root:

```powershell
.\scripts\Build-Test.ps1
```

The script restores packages, builds `PropertyInsurance.slnx`, and runs the integration suite. A network connection may be needed on the first restore. Normal application use and tests use only local services and databases.

## First-run provisioning

```powershell
.\scripts\Initialize-Demo.ps1
```

The CLI initializes the schema, inserts synthetic rows only when the customer table is empty, and prompts for a new administrator password without echoing it. Use a unique local demo password; no account password is seeded. The other nine seeded users remain inactive until an administrator activates and provisions them.

To isolate the database:

```powershell
$db = "$env:TEMP\NorthstarTraining\sample.db"
.\scripts\Initialize-Demo.ps1 -DatabasePath $db
.\scripts\Launch-Desktop.ps1 -DatabasePath $db
```

Set `PROPERTY_INSURANCE_DB` to the same absolute path when invoking `dotnet` directly. The default database is `%LOCALAPPDATA%\PropertyInsuranceDemo\property-insurance.db`; documents are stored under `%LOCALAPPDATA%\PropertyInsuranceDemo\Documents` by default.

## Batch processing

The supported jobs are `expiration-renewal`, `billing-reconciliation`, `fraud-review`, and `reserve-diary`.

```powershell
.\scripts\Invoke-Job.ps1 -Name reserve-diary
.\scripts\Invoke-Job.ps1 -Name billing-reconciliation -Scheduled
```

The interactive mode requires an application administrator sign-in. Scheduled mode is designed for local Windows Task Scheduler and records a batch run and item outcomes in SQLite. Configure a task to run the supplied script with `-Scheduled`; schedule creation itself is intentionally left to the machine owner. Job records can be inspected in the Operations module. Do not treat the synthetic local scheduler session as a hardened service identity.

## Backup and restore

Create a consistent SQLite online backup (the destination must not already exist):

```powershell
.\scripts\Backup-DemoDatabase.ps1 -DestinationPath "$env:LOCALAPPDATA\PropertyInsuranceDemo\backups\training-20260101.db"
```

The CLI uses SQLite's backup API rather than copying a live database file. To restore, close all desktop instances and jobs first. Restore overwrites the database selected by `PROPERTY_INSURANCE_DB`; the CLI prints the exact target and requires the operator to type that full path:

```powershell
.\scripts\Restore-DemoDatabase.ps1 -BackupPath "$env:LOCALAPPDATA\PropertyInsuranceDemo\backups\training-20260101.db"
```

Back up before restoring. Use a copy of the demo database and do not point restore at a shared or production database.

## Reset and troubleshooting

- Use a new `-DatabasePath` for a clean synthetic database. The sample does not delete or reset an existing database automatically.
- If login fails, confirm that first-run administrator provisioning completed and that the client and CLI use the same `PROPERTY_INSURANCE_DB`.
- If the database is locked, close other sample processes and retry. SQLite permits local concurrency but is not a multi-workstation server.
- If a document cannot be opened, confirm the record remains under the configured database's sibling `Documents` directory. The UI does not accept arbitrary document roots.
- CLI errors are written to standard error. Business mutations and batch outcomes are persisted with audit/batch rows; there is no separate rotating file logger.
