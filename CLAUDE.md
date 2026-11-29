# Ecosys Payroll — working notes

## Commands

```bash
dotnet build
```

```bash
dotnet test
```

Integration tests need PostgreSQL on localhost (postgres/postgres) or `PAYROLL_TEST_POSTGRES`.

```bash
dotnet run --project src/Ecosys.Payroll.Api --launch-profile http
```

The API runs on :5247 and seeds the demo tenant in Development.

```bash
cd web && npm run dev
```

The web app runs on :5173 and proxies `/api` to :5247. Type-check it with `npx tsc -b`.

```bash
dotnet ef migrations add <Name> -p src/Ecosys.Payroll.Infrastructure -s src/Ecosys.Payroll.Api -o Persistence/Migrations
```

## Rules of the codebase

- **Money is `decimal`.** Never use `double` or `float`. Round through `RoundingRule`.
- **Statutory sign-off is enforced.** `StatutoryVerificationService.EnsureVerifiedAsync` refuses to approve a run that used a rule version the organisation hasn't verified (with evidence, by someone other than its approver) while `Payroll:RequireStatutoryVerification` is on (production default).
- **Nothing statutory is hardcoded.** Rates, thresholds, caps and reliefs live in `StatutoryRuleVersion`. A change is a new effective-dated version, never an edit of an approved one. Seed versions live in `KenyaStatutoryRules`.
- **The engine is pure.** `Ecosys.Payroll.Engine` has no DB, HTTP or clock access. `PayrollInputAssembler` builds its inputs.
- **Tenant safety:**
  - every tenant row derives from `TenantEntity`
  - query filters handle reads
  - `SaveChangesAsync` stamps inserts and rejects cross-tenant legal-entity references
  - validate other foreign IDs from request bodies against the caller's legal entity (see `EmployeeEndpoints.ValidateReferencesAsync`)
  - cross-organisation work turns isolation off only for a scope: `using var _ = db.SuppressTenantIsolation();` (or `using (...)` around just the lookup). `IgnoreTenantFilter` is read-only; a request that ends with isolation off fails outside production. `TenantIsolationTests` sweeps every list endpoint with two organisations.
- **Authorisation** goes in the service or endpoint via `ITenantContext.Require(Permissions.X)`. Keep salary data behind `salary.read`.
  - Accounts with more than the Employee role are managed only with `users.manage` (tenant administrators). HR administrators manage employee-only accounts. Nobody changes their own roles.
  - Never return a credential in an API response for an account with more than employee access: reset by emailed link (`PasswordResetEndpoints.IssueLink`).
  - Anything that removes a credential or second factor rotates the security stamp and calls `SessionValidator.Invalidate`.
  - The payroll approval workflow (`AllowPreparerToApprove`, `RequireReviewBeforeApproval`, `MinimumApprovals`) changes only with `payroll.policy`, through `ApprovalWorkflowGuard`.
- **Daily pay.** Set a salary's basis through `PayBasisRules.Apply`, never by hand. For a daily-paid worker, `BasicSalary` holds the monthly equivalent (daily rate × standard working days) so monthly consumers keep working; the run pays `DailyRate` × days worked from attendance, never `BasicSalary`.
- **Approved runs are immutable.** Call `PayrollRun.EnsureEditable()` before any change. Use adjustments or reversal for corrections.
- **Concurrency.** `PayrollRun`, `PaymentBatch`, `PayrollPayment` and `User` carry xmin as a concurrency token. A method that decides something about a run calls `db.Claim(run)` after loading it, so a concurrent decision fails with `DbUpdateConcurrencyException` (409 `CONCURRENT_UPDATE`) instead of both being saved.
- **Sensitive fields** use `FieldEncryptor` converters. Mask them (`FieldEncryptor.Mask`) in logs, audit details and read-only views.
- **Audit** every state change or sensitive change with `AuditService.Record`, in the same unit of work. The audit log is append-only in the database (a trigger refuses UPDATE, DELETE and TRUNCATE): never change or remove audit rows. `AuditIntegrity` seals each finished day with a chained hash; `/reports/audit/integrity` re-checks it.
- **New settings fields** on JSON-mapped types (`PayrollSettings`) load as `default` for existing rows. Add a backfill migration and defensive defaults.
- **Notifications** go through `NotificationService` (outbox). Never put salary figures in a message.
- **HR modules pay through `ScheduledPayItem`**, not by editing runs. Use `SystemComponents.EnsureAsync` for the component codes. The run claims items at calculate, marks them processed at finalise and releases them on reversal.
- **HR access** goes through `HrAccess`, which checks self, then line manager, then permission. HR roles do not hold `salary.read`, so hide pay figures from them (see `SeparationEndpoints`, where `duesHidden` is set).
- **SaaS.** Off unless `Saas:Enabled`. A tenant without a `Subscription` is managed: never limit or bill it.
  - Check plan limits on the server with `SubscriptionService.EnsureCanAdd*Async` wherever records that count are created or re-activated.
  - Gate a new HR-suite module by adding its path to `SubscriptionGateMiddleware.HrSuitePaths`.
  - Read-only accounts must keep reads and exports working. Only `/auth` and `/billing` accept writes.
  - Cross-tenant billing work belongs in `BillingService` (each public method holds a `SuppressTenantIsolation` scope). Write its audit rows to the customer's tenant.
  - Call `EntitlementCache.Invalidate` after changing a subscription in a request.
  - The operator console (`/api/platform`) never returns employee or payroll data.
- **Payslips** carry balances captured at issue (`Payslip.NssfContributionsToDate`, `LeaveBalances`, from `PayslipFacts`) so reprints match. Never show the employer's total cost or medical premiums to employees.
- **Dependants and beneficiaries** change only through `DependantService`: documents, then verify, then approve by a different person. Only approved records count (medical cover, death-in-service dues).
- **Recruitment.** A requisition's hiring manager (`HiringManagerEmployeeId`, defaulting to the department's manager) and interview panellists work without `hr.recruitment`: check `Hiring.RequireHrOrHiringManagerAsync`, and return applications through `Hiring.View` so the offered salary needs `salary.read`. Candidate emails go through `CandidateEmailService` (per-entity templates, a draft HR can edit, then send); invitations carry an .ics attachment and calendar links. Interview times are Nairobi time.
- **Offer letters** go through `OfferLetterService`. They state the salary: drafting and sending need `salary.write`, reading needs `salary.read`, and emails to the candidate carry the link but never the figures. A sent letter is frozen; changing the offer needs the letter withdrawn.
- **Contracts and variation letters** go through `ContractService` (templates, draft, issue, signed-copy upload). They state pay: access needs `salary.read` plus `hr.documents` or `salary.write`, and contract-category employee documents need `salary.read` unless the employee is viewing their own.
- **Company documents** draw their header with `LetterheadService.BrandAsync(legalEntityId)` and `Brand.Draw`. Pass the brand to every renderer of a company document.
- **Data migration** loads go through `MigrationImportService`: a dry run, then all-or-nothing as an `ImportBatch` that undo reverses. Keep importer validation on the shared `EmployeeRules`, and add header spellings to the importer's `Columns` aliases.
  - Anything new that pays, finalises or files calls `MigrationGuard.EnsureLiveAsync` first.
  - `CompanyExportService` exports every `TenantEntity` table automatically. Add any new credential column to its `SecretColumns`.
- **Accounting exports** go through `JournalExportService`: check, then write the file, then stamp `ExternalReference` and audit `journal.exported`. A new format gets a writer, a check for what that system rejects, and a test that it balances.
- **Integrations.** Other systems use API keys (`ApiKeyService`) and the published API in `PublicApiEndpoints` (`/api/v1`).
  - A key holds only `ApiScopes.Grantable` permissions, and is limited to `/api/v1` by `ApiClientGateMiddleware`.
  - `/api/v1` shapes are a contract: add fields, never rename or remove them. Reuse the screen endpoints' shared methods (`EmployeeEndpoints.CreateAsync` and the like) so both run the same checks.
  - Webhook events come from audit actions (`IntegrationEventTypes.ForAuditAction`). Give a new event an audit action and a mapping there, and never put pay figures in a payload.
  - Webhook addresses must pass `WebhookAddress`. Never allow private targets outside Development.
- **Disciplinary documents** are shared with the employee they concern (default) or kept internal. Check `DisciplinaryAccess`: staff need `hr.documents` and `hr.cases`, line managers never see them, and nobody handles unshared disciplinary material about themselves. Never name them in emails.
- **Uploads** go through `FileStore`, never raw. Serve files only via `/files/{id}`, which re-checks access to the owning record.

## Layout

- `src/Ecosys.Payroll.Engine`: rules, calculator, Kenya seed rules.
- `src/Ecosys.Payroll.Domain`: entities (`Hr/HrEntities.cs` for HR), state machine, roles and permissions.
- `src/Ecosys.Payroll.Infrastructure`: `PayrollDbContext` (plus `PayrollDbContext.Hr.cs`, `PayrollDbContext.Billing.cs`), `Services/Saas/*` (subscriptions, billing cycle), services (run lifecycle, assembler, journals, reports, notifications), `Services/Hr/*` (leave, separations, performance, learning, HR operations, `HrFoundations`), documents (PDF, xlsx), migrations, seeder (`DemoHrSeeder` for HR demo data).
- `src/Ecosys.Payroll.Api`: `Endpoints/*`, `Infrastructure/ApiSupport.cs` (tenant context middleware, MFA gate, tokens, error mapping).
- `tests/Ecosys.Payroll.Tests`: `Engine/` (unit) and `Integration/` (HTTP + PostgreSQL).
- `web/src`: `pages/*`, `components/ui.tsx`, `lib/{api,auth,types,lookups}.ts`.
