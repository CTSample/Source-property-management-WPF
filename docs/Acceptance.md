# Acceptance and validation record

## Environment and deviations

- Requested historical profile: WPF/XAML, 2002–2010.
- Agreed build profile: modern WPF on .NET 10 with local SQLite; this is a compatibility sample, not a historically accurate implementation.
- Build environment: Windows 11 x64, build 26200; .NET SDK 10.0.405 and .NET host runtime 10.0.16. The historically intended .NET Framework environment was unavailable and was not tested.
- Database and seed tests use isolated temporary SQLite files. No production service or real customer data is used.

## Executed validation

| Check | Result |
|---|---|
| `.\scripts\Build-Test.ps1` | Passed: solution restore/build, 0 warnings, 0 errors; 19 integration tests passed. |
| `dotnet list PropertyInsurance.slnx package --vulnerable --include-transitive` | No vulnerable packages reported for CLI, Core, WPF, or tests. |
| Fresh isolated CLI `--counts` | 100 customers, 150 properties, 150 policies, 80 claims, 1,438 counted operational records, 10 users. |
| Isolated CLI backup/restore | Created a consistent backup, restored it with explicit target confirmation (including a short-path input), and verified the seeded counts were unchanged. |
| WPF desktop startup | Launched the built Windows client and inspected its accessible sign-in screen; startup against the local SQLite database succeeded. No demo administrator password had been provisioned, so post-login screens and workflows were not exercised manually. |
| PowerShell scripts | All supplied `.ps1` files passed PowerShell parser validation. |
| Historical-era build/runtime | Not tested; not claimed. |

## Verified workflow coverage

The integration suite covers persistent seed relationships, online backup/restore, login/password change/lockout/session expiry, duplicate customer validation, property updates/ownership/history, customer event history, quote/referral/bind/endorse/status transitions, claim reserve/payment/closure, fraud review, subrogation recovery caps/status, billing installment payments/refunds/approval rules, concurrent payment bounds, transactional audit rollback, CSV escaping, idempotent jobs, user-scoped notifications, generated correspondence templates, and safe document paths.

## Known gaps and limits

- Correspondence templates are seeded fixed text templates with local previews only; there is no template editor, email/postal delivery, or print workflow.
- The UI is built from reusable data grids and prompt dialogs. Only the startup/sign-in screen was inspected; no post-login manual desktop acceptance is recorded.
- No separate server, remote client protocol, multi-workstation deployment, or OS-backed identity provider exists.
- There are no scheduled-task installation scripts; local scheduling is configured by the operator.
- Synthetic data has safe example domains and no working production credentials. Seeded users besides the bootstrapped administrator are inactive.
- The 8,500–11,500 line reference target is a scale goal, not a promise. Use `scripts/Measure-Loc.ps1` and report its result; do not pad code to meet a count.

## Measured source lines

`scripts/Measure-Loc.ps1` reported **8,428 nonblank, non-comment-only lines** and **9,101 physical lines**: application C# 7,722 nonblank / 8,328 physical, test C# 561 / 627, and XAML 145 / 146. The count excludes `bin`/`obj`, generated code, packages, docs, and scripts. This is 72 nonblank lines below the skill's 8,500 lower reference target; no code was padded to close the gap.
