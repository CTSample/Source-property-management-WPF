# Architecture and technology inventory

## Selected profile

| Layer | Selected implementation | Rationale / status |
|---|---|---|
| Client | WPF + XAML, `net10.0-windows` | User-approved modern compatibility profile; Windows only. |
| Runtime/build | .NET 10 SDK; tested SDK 10.0.405 | Local SDK was installed under the current user profile for this sample. |
| Language | C# | Compiled with the installed .NET 10 SDK. |
| Persistence | SQLite file via `Microsoft.Data.Sqlite` 10.0.0 | Embedded local persistence, with parameterized commands and integer cents for money. |
| Native SQLite bundle | `SQLitePCLRaw.bundle_e_sqlite3` 3.0.5 | Bundles the SQLite provider used by the local client. The earlier 2.1.11 dependency was removed after package-audit findings. |
| Tests | xUnit 2.9.3; Microsoft.NET.Test.Sdk 17.14.1 | Local integration tests use isolated temporary SQLite databases. |
| Network | None | No web server, external endpoint, listening port, or runtime download. |

WPF was not available at the start of the entire 2002–2010 interval. Microsoft documents WPF as a Windows desktop UI framework and lists .NET Framework 3.0 in its [Framework version history](https://learn.microsoft.com/en-us/dotnet/framework/install/versions-and-dependencies). This code targets modern .NET 10, not the historical .NET Framework toolchain. Microsoft also documents that WPF only runs on Windows in its [WPF overview](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/overview/). Current .NET release support and servicing are described by Microsoft's [.NET support policy](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core); recheck the patch level before future use.

SQLite's [appropriate-use guidance](https://www.sqlite.org/whentouse.html) describes its embedded, local-application-file use case. This sample accordingly uses one local database per workstation; it is not designed for multi-workstation sharing over a network drive.

## Component map

```mermaid
flowchart LR
    WPF["WPF desktop / XAML"] --> Core["Core domain services"]
    CLI["CLI: setup, counts, jobs, backup/restore"] --> Core
    Core --> Auth["Authentication / authorization / audit"]
    Core --> Domain["Customers, policies, claims, billing, workflow, reports"]
    Core --> SQLite["Microsoft.Data.Sqlite"]
    SQLite --> DB["Local SQLite file"]
    Domain --> Docs["Local generated document directory"]
    Domain --> Batches["Persisted batch runs and outcomes"]
```

There is no application server. WPF and CLI invoke the same Core services in-process; each opens a SQLite connection for work and disposes it when complete. Database transactions group related business rows and audit entries. SQLite WAL mode is enabled during initialization; foreign keys and a bounded busy timeout are applied on each opened connection. Money is persisted as integer cents.

## Persistence inventory

Schema is created by `DatabaseInitializer` and seed data by `SyntheticDataSeeder`. The tables include:

- Identity and controls: `users`, `app_config`, `audit_events`, `app_meta`.
- Customer and underwriting: `customers`, `properties`, `property_history`, `rate_factors`, `moratoriums`, `underwriting_referrals`.
- Policies and reinsurance: `policies`, `policy_coverages`, `treaties`, `cessions`.
- Claims: `claims`, `claim_activities`, `claim_reserves`, `claim_payments`, `subrogation_cases`, `claim_recoveries`.
- Billing: `invoices`, `billing_payments`, `payment_plans`, `payment_plan_installments`, `refunds`, `commissions`.
- Work and operations: `documents`, `work_items`, `notifications`, `correspondence_templates`, `correspondence`, `batch_runs`, `batch_run_items`.

The correspondence templates generate local, persisted text previews for claim, policy, and invoice records. No email, postal service, or other external delivery is performed. Property maintenance is recorded in a linked history table; customer history combines property, policy, claim, claim-activity, and invoice events.

The application stores document metadata and a generated relative path in SQLite. Uploaded file bytes are copied into a local `Documents` directory beside the database. Accepted extensions are limited to TXT/PDF/PNG/JPG/JPEG, uploads are capped at 10 MiB, and path resolution checks that the result remains under the document root.

## Security boundary

Authorization is checked in Core service methods as well as being reflected in role-filtered navigation. Authentication uses per-user salts and PBKDF2-SHA256, lockout/session expiry, forced initial password changes, and sign-out. Sensitive data such as passwords is not written to audit records. Database access is local and direct: a local user with filesystem access can bypass application-layer checks by editing the database or running custom code. This is a training simulation, not production access control.

## Deployment and network matrix

| Component | Profile | Protocol / port | External dependency |
|---|---|---|---|
| WPF client | Windows desktop process on one workstation | None; no listener | Local .NET runtime and database file |
| CLI / batch | Local process or optional Windows Task Scheduler process | None; no listener | Same local database file |
| SQLite | Local file in the user's profile or configured path | Filesystem only | None |
| Documents | Local directory beside configured database | Filesystem only | None |

Firewall changes are not required. Do not put the database or document directory on a shared network path; concurrent multi-user deployment is unsupported.

## Dependency provenance

Versions and licenses below were read from the restored NuGet package metadata. Production dependencies are shipped to the app's local build output by package restore; they are not checked into this source tree. Test-only packages are not application runtime dependencies.

| Package | Version | Purpose | License | Source / distribution |
|---|---:|---|---|---|
| Microsoft.Data.Sqlite | 10.0.0 | .NET SQLite provider | MIT | [NuGet](https://www.nuget.org/packages/Microsoft.Data.Sqlite/10.0.0); [source](https://github.com/dotnet/dotnet) |
| Microsoft.Data.Sqlite.Core | 10.0.0 | Provider core (transitive) | MIT | [NuGet](https://www.nuget.org/packages/Microsoft.Data.Sqlite.Core/10.0.0); [docs](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/) |
| SQLitePCLRaw.bundle_e_sqlite3 | 3.0.5 | Native provider bundle | Apache-2.0 | [NuGet](https://www.nuget.org/packages/SQLitePCLRaw.bundle_e_sqlite3/3.0.5); [source](https://github.com/ericsink/SQLitePCL.raw) |
| SQLitePCLRaw.config.e_sqlite3 | 3.0.5 | Provider initialization (transitive) | Apache-2.0 | [NuGet](https://www.nuget.org/packages/SQLitePCLRaw.config.e_sqlite3/3.0.5); [source](https://github.com/ericsink/SQLitePCL.raw) |
| SQLitePCLRaw.core | 3.0.5 | Native interop core (transitive) | Apache-2.0 | [NuGet](https://www.nuget.org/packages/SQLitePCLRaw.core/3.0.5); [source](https://github.com/ericsink/SQLitePCL.raw) |
| SQLitePCLRaw.provider.e_sqlite3 | 3.0.5 | e_sqlite3 provider (transitive) | Apache-2.0 | [NuGet](https://www.nuget.org/packages/SQLitePCLRaw.provider.e_sqlite3/3.0.5); [source](https://github.com/ericsink/SQLitePCL.raw) |
| SQLite | 3.53.4 | Native SQLite engine (transitive) | Public domain, per package `LICENSE.txt` | [NuGet](https://www.nuget.org/packages/SQLite/3.53.4); [SQLite copyright](https://sqlite.org/copyright.html) |
| Microsoft.NET.Test.Sdk | 17.14.1 | Test host (test only) | MIT | [NuGet](https://www.nuget.org/packages/Microsoft.NET.Test.Sdk/17.14.1); [source](https://github.com/microsoft/vstest) |
| Microsoft.CodeCoverage | 17.14.1 | Test coverage support (test only) | MIT | [NuGet](https://www.nuget.org/packages/Microsoft.CodeCoverage/17.14.1); [source](https://github.com/microsoft/vstest) |
| Microsoft.TestPlatform.ObjectModel / TestHost | 17.14.1 | Test infrastructure (test only) | MIT | [NuGet](https://www.nuget.org/packages/Microsoft.TestPlatform.ObjectModel/17.14.1); [source](https://github.com/microsoft/vstest) |
| coverlet.collector | 6.0.4 | Coverage collector (test only) | MIT | [NuGet](https://www.nuget.org/packages/coverlet.collector/6.0.4); [source](https://github.com/coverlet-coverage/coverlet) |
| xunit / xunit.assert / xunit.core / xunit.extensibility.* | 2.9.3 | Test framework (test only) | Apache-2.0 | [NuGet](https://www.nuget.org/packages/xunit/2.9.3); [source](https://github.com/xunit/xunit) |
| xunit.abstractions | 2.0.3 | Runner API (test only) | License URL declared by package metadata | [NuGet](https://www.nuget.org/packages/xunit.abstractions/2.0.3); [license](https://raw.githubusercontent.com/xunit/xunit/master/license.txt) |
| xunit.analyzers | 1.18.0 | Test analyzers (test only) | Apache-2.0 | [NuGet](https://www.nuget.org/packages/xunit.analyzers/1.18.0); [source](https://github.com/xunit/xunit) |
| xunit.runner.visualstudio | 3.1.4 | Visual Studio test adapter (test only) | Apache-2.0 | [NuGet](https://www.nuget.org/packages/xunit.runner.visualstudio/3.1.4); [source](https://github.com/xunit/visualstudio.xunit) |
| Newtonsoft.Json | 13.0.3 | Test platform serialization (test only, transitive) | MIT | [NuGet](https://www.nuget.org/packages/Newtonsoft.Json/13.0.3); [source](https://github.com/JamesNK/Newtonsoft.Json) |

`Microsoft.TestPlatform.TestHost` 17.14.1 and `xunit.extensibility.execution` 2.9.3 are also resolved transitively with the same licenses as their respective test-platform and xUnit packages. No third-party native or managed binaries are vendored in the source tree. Restore the exact dependency graph using the project files and `dotnet restore`; review the package license files before redistributing build outputs.
