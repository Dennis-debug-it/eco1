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
- **Nothing statutory is hardcoded.** Rates, thresholds, caps and reliefs live in `StatutoryRuleVersion`. A change is a new effective-dated version, never an edit of an approved one. Seed versions live in `KenyaStatutoryRules`. Platform-wide versions can also be drafted in the operator console (Reference data) by a platform administrator and approved by a different one (`platform.statutory.*`); organisations never touch them.
- **The engine is pure.** `Ecosys.Payroll.Engine` has no DB, HTTP or clock access. `PayrollInputAssembler` builds its inputs.
- **Tenant safety:**
  - every tenant row derives from `TenantEntity`
  - query filters handle reads
  - `SaveChangesAsync` stamps inserts and rejects cross-tenant legal-entity references
  - validate other foreign IDs from request bodies against the caller's legal entity (see `EmployeeEndpoints.ValidateReferencesAsync`)
  - cross-organisation work turns isolation off only for a scope: `using var _ = db.SuppressTenantIsolation();` (or `using (...)` around just the lookup). `IgnoreTenantFilter` is read-only; a request that ends with isolation off fails outside production. `TenantIsolationTests` sweeps every list endpoint with two organisations.
- **Authorisation** goes in the service or endpoint via `ITenantContext.Require(Permissions.X)`. Keep salary data behind `salary.read`, including totals: `reports.read` alone shows headcounts and progress, never pay.
  - Only `IsSystem` (seeders, provisioning, background jobs) passes every check and skips separation of duties. No role does, not even `PlatformAdministrator`.
  - Accounts with more than the Employee role are managed only with `users.manage` (tenant administrators). HR administrators manage employee-only accounts. Nobody changes their own roles.
  - Never return a credential in an API response for an account with more than employee access: reset by emailed link (`PasswordResetEndpoints.IssueLink`).
  - An account someone else opens (tenant users, operators, console administrators) gets an emailed invitation (`PasswordResetEndpoints.Invite`, 3 days) that can be resent until its owner first signs in. Only employee-only accounts may instead be given a password by an administrator.
  - Anything that removes a credential or second factor rotates the security stamp and calls `SessionValidator.Invalidate`.
  - The payroll approval workflow (`AllowPreparerToApprove`, `RequireReviewBeforeApproval`, `MinimumApprovals`) changes only with `payroll.policy`, through `ApprovalWorkflowGuard`.
- **Daily pay.** Set a salary's basis through `PayBasisRules.Apply`, never by hand. For a daily-paid worker, `BasicSalary` holds the monthly equivalent (daily rate × standard working days) so monthly consumers keep working; the run pays `DailyRate` × days worked from attendance, never `BasicSalary`.
- **Approved runs are immutable.** Call `PayrollRun.EnsureEditable()` before any change. Use adjustments or reversal for corrections.
- **Concurrency.** `PayrollRun`, `PaymentBatch`, `PayrollPayment` and `User` carry xmin as a concurrency token. A method that decides something about a run calls `db.Claim(run)` after loading it, so a concurrent decision fails with `DbUpdateConcurrencyException` (409 `CONCURRENT_UPDATE`) instead of both being saved.
- **Two-step verification** is `User.MfaMethod`: an authenticator app (`Totp`) or a one-time code sent by `OneTimeCodes` (email now; SMS and call will add an enum value and a channel there). Codes are stored only as a hash, used once, last 10 minutes, and wrong ones count towards the lockout. Operator accounts keep the authenticator app. A password reset asks for a second factor only with the authenticator method, because an emailed code would go to the same mailbox as the link.
- **Sensitive fields** use `FieldEncryptor` converters. Mask them (`FieldEncryptor.Mask`) in logs, audit details and read-only views.
- **Audit** every state change or sensitive change with `AuditService.Record`, in the same unit of work. The audit log is append-only in the database (a trigger refuses UPDATE, DELETE and TRUNCATE): never change or remove audit rows. `AuditIntegrity` seals each finished day with a chained hash; `/reports/audit/integrity` re-checks it.
- **New settings fields** on JSON-mapped types (`PayrollSettings`) load as `default` for existing rows. Add a backfill migration and defensive defaults.
- **Notifications** go through `NotificationService` (outbox). Never put salary figures in a message.
  - Every system message is worded by a template: add it to `EmailTemplateCatalog` (key, group, default subject and body with `{fields}`, the fields with samples, the `Required` ones that must stay, whether organisations may reword it) and send it with `NotificationService.Send(key, values)` (or `EmailTemplateService.Render` where messages are built directly). Never pass finished text for a system message, and never offer a pay figure as a field. Wording resolves organisation (only `OrganisationCanEdit`, never security or Ecosys's own) → Ecosys's saved wording (Settings > Email templates) → shipped. The catalog test checks every shipped wording.
  - A message that invites a reply sets `NotificationMessage.ReplyTo` (the `replyTo` argument of `Send`/`Enqueue`), which wins over the sender settings' reply-to, so a reply never goes to a no-reply sender: candidate and offer emails use `NotificationService.HiringReplyToAsync` (the organisation's reply-to, else the HR sender), CRM quotations, letters and emails the sending operator, support answers, billing and the deletion notice `SaasOptions.SupportEmail`.
  - Reminders that must go once (billing, HR expiry) set `NotificationMessage.DedupeKey` and check it, never the subject, which a template can change.
  - Emails go as HTML (`EmailHtml`, `EmailLook`: Ecosys's letterhead on its own and security messages, the organisation's name, logo and colour on theirs, from `OrganisationMark`: its oldest active company's letterhead; a logo over 512 KB is left out of emails) with the plain text alongside. Quotation and letter emails are worded in the Document designer; candidate emails in `CandidateEmailService`.
- **Email delivery.** The outbox sender is `RoutingNotificationSender`: email goes through SMTP (`SmtpEmailSender`, MailKit) when it is switched on, else the configured provider (`Notifications:Provider`: Ecosys, or the log). SMTP settings are `EmailSettings`: `Notifications:Smtp:*` in the configuration with the console's `PlatformSettings` fields over them (Settings > Email delivery, `platform.config.manage`). The SMTP password is the one credential the console holds: encrypted with `FieldEncryptor`, write-only, never returned or audited. With `Notifications:Provider=Smtp` and SMTP not set up, emails fail and retry rather than vanish. A binary attachment is base64 in `AttachmentContent` with `AttachmentIsBase64`.
  - An organisation's own emails use its `TenantEmailSettings` (Settings > Email sender, `organisation.manage`): its name and reply-to on the platform's server, or its own SMTP server once a test through it succeeds (`VerifiedAt`, cleared whenever the server settings change). Its server must be public (`RoutingNotificationSender.EnsurePublicHostAsync`, checked before every send) and on a mail port (`AllowedPorts`). Templates in `RoutingNotificationSender.PlatformOnlyPrefixes` (sign-in, security, bank-change alerts, Ecosys's own) always use the platform's server: add a new security message's prefix there.
- **HR modules pay through `ScheduledPayItem`**, not by editing runs. Use `SystemComponents.EnsureAsync` for the component codes. The run claims items at calculate, marks them processed at finalise and releases them on reversal.
- **HR access** goes through `HrAccess`, which checks self, then line manager, then permission. HR roles do not hold `salary.read`, so hide pay figures from them (see `SeparationEndpoints`, where `duesHidden` is set).
- **SaaS.** Off unless `Saas:Enabled`. A tenant without a `Subscription` is managed: never limit or bill it.
  - Check plan limits on the server with `SubscriptionService.EnsureCanAdd*Async` wherever records that count are created or re-activated.
  - Payroll is the primary product and is in every plan, along with statutory returns, employees, leave and self-service. Never put them behind a plan feature; plans differ only by the add-on modules, limits and price.
  - Gate a module that isn't in every plan with a feature in `PlanFeatures` (with a label) and its paths in `SubscriptionGateMiddleware.FeaturePaths`. Hide its menu with `inPlan(Feature.X)` in the web app.
  - Read features and limits from `Entitlements`, never from the plan: they include the operator's per-organisation overrides (`TenantFeatureOverride`, `Subscription.Max*Override`).
  - Staff accounts (users with any role besides Employee) count against `MaxUsers`; call `EnsureCanAddUsersAsync` wherever an account becomes one. Self-service accounts never count.
  - Read-only accounts must keep reads and exports working. Only `/auth` and `/billing` accept writes.
  - Self sign-up (`/signup`, `SignupEndpoints`) is rate-limited (`Saas:SignupAttemptsPerHour`) and, with `Captcha:Provider=Turnstile` plus `Captcha:SiteKey`/`Captcha:SecretKey`, needs a Cloudflare Turnstile token checked by `ICaptchaVerifier` before anything else runs. The check fails closed. The secret key stays in the server configuration, never the database or console; the CSP allows `challenges.cloudflare.com` only while the check is on.
  - Cross-tenant billing work belongs in `BillingService` (each public method holds a `SuppressTenantIsolation` scope). Write its audit rows to the customer's tenant.
  - Call `EntitlementCache.Invalidate` after changing a subscription in a request.
  - The operator console (`/api/platform`) never returns employee or payroll data.
  - Read SaaS settings by injecting `SaasOptions` (scoped: the server configuration plus the operator's console changes from `PlatformSettingsService`). Never call `SaasOptions.From(config)` outside that service. New `PlatformSettings` fields are nullable, meaning "use the configuration".
  - Maintenance mode (`MaintenanceMiddleware`) refuses customer writes except `/auth`. Reads, exports and the operator console keep working.
  - Quarterly and annual billing: the term's base fee is a `Term` invoice in advance (`InvoiceCalculator.Term`), and months inside a term get `Period` invoices for extra employees only. One invoice per subscription, period start and kind. Interval changes wait for renewal (`Subscription.NextInterval`); cancellation and "paid until" use `Subscription.PaidThrough`.
  - M-Pesa goes through `MpesaService`. Safaricom calls `/api/payments/mpesa/*/{CallbackSecret}` anonymously, so those routes check the secret, are idempotent by receipt, and never trust a reference without matching an open invoice. A payment that can't be placed becomes `Unmatched` for an operator, never a guess. Daraja credentials stay in the server configuration (`Mpesa:*`), never the database or console. Keep only the masked phone number (`MpesaTransaction.Mask`).
  - Gradual rollouts: declare a flag in `FeatureFlagCatalog` (key, name, description, default), check it on the server with `FeatureFlags.IsOnAsync` and in the web app with `useFlag`. Gate the server path too, not only the button. The console rolls it out by percentage plus named organisations, and a rollback switches it off for everyone. Flags are for changes being rolled out, never for what a plan includes (that's `PlanFeatures`). Delete a flag once it is fully on and the old path is gone.
  - Usage charges are `Plan.UsagePrices`, measured by `UsageMeasure.ForPeriodAsync` and priced by `InvoiceCalculator.UsageLines`. A new meter gets a key in `UsageMeters`, a measurement and a test. Never count messages Ecosys sends on its own account (`UsageMeters.OwnTemplatePrefixes`). Payroll itself is never metered.
  - Billing reminders (before the due date, final notice before read-only) are sent from `BillingService.RemindAsync`, once per invoice, and are timed by `SaasOptions.PaymentReminderDays` and `FinalNoticeDays`.
  - Unusual-activity alerts come from `ActivityAlertService`, which reads audit actions and counts and raises `PlatformAlert`s. A new signal gets a kind in `Kinds`, a threshold in `AlertThresholds` and a test. Alerts name organisations and people, never pay figures.
  - VAT on subscription invoices comes from `PlatformSettingsService.VatRateOn(issue date)`: dated `VatRateVersion` rows, else `Saas:VatRate`. Never read `SaasOptions.VatRate` for an invoice. A version in force is never edited; changes start tomorrow at the earliest.
  - Operator roles (`Roles.Platform`: administrator, operations, finance) hold only `PlatformPermissions`, and only when signed in to the `platform` organisation. Give every `/api/platform` endpoint `.Need(PlatformPermissions.X)`, and leave money (revenue, balances, invoices) out of responses for callers without `platform.billing.read`.
  - Opening an organisation from the console (New organisation, or winning a lead: `/crm/leads/{id}/convert`) goes through `PlatformEndpoints.ProvisionFromConsoleAsync`, which emails the administrator a single-use link. Never return a password from it.
  - Ecosys's own expenses (`PlatformExpense`) are recorded by one operator and approved by another (`platform.billing.manage`); only approved ones count in the profit and loss. They are never deleted: void with a reason.
  - Ecosys's documents (quotation, invoice, receipt, letters) are drawn with a `DocumentLook` from `PlatformDocumentService`: the `PlatformBrand` letterhead and a `DocumentTemplate` (saved, else `DocumentTemplateDefaults`). Pass a look to every renderer of a platform document. Template text uses `DocumentMerge` fields. A sent `CompanyLetter`, like a sent quotation, is frozen.
  - The CRM (`Lead`, `LeadActivity`, `Quotation`) is the operator's own platform-level data, not a tenant's. Leads need `platform.crm.manage`; quotations carry prices and need `platform.quotes.manage`, and any amount elsewhere in the CRM needs `platform.billing.read`. A sent quotation is frozen (`Quotation.EnsureDraft`); a change is a revision that replaces it when sent. Price through `QuotationCalculator`. CRM emails use `platform.crm.*` templates, so they are never metered.
  - Operator accounts are managed only under `/api/platform/operators`. Tenant user administration refuses operator roles.
  - An operator never learns a customer's password. Accounts the console opens in a customer organisation get a single-use link (`PasswordResetEndpoints.IssueLink`), and the organisation's administrators are told why.
  - Blocking sign-in or archiving an organisation also ends its open sessions (`EndSessionsAsync`). Archiving never deletes records.
  - Deleting an organisation's records goes only through `TenantDeletionService`, from a `DeletionRequest`: it must be archived, the retention period (`PlatformSettings.DataRetentionDays`, default 90) must be over, administrators get 14 days' notice, and a different administrator approves (`platform.data.delete`). The service deletes every table with a `TenantId` except `TenantDeletionService.Retained` (subscription and invoices, kept for tax), so a new table is covered automatically. A new tax-relevant table must be added to `Retained`.
  - Support access (`SupportAccessGrant`, in the customer's organisation): an operator asks, a tenant administrator approves (`support.approve`), or a platform administrator opens it in an emergency and the administrators are emailed at once. Sessions use a per-tab token checked against the grant on every request by `SupportSessionMiddleware`. That middleware applies only `SupportAccess.PermissionsFor(scope, pay)`, keeps sessions out of `SupportAccess.OutOfBounds`, and records each request as `support.request`. Never give a support session payroll approval, payment, billing, keys or user administration.
- **Payslips** carry balances captured at issue (`Payslip.NssfContributionsToDate`, `LeaveBalances`, from `PayslipFacts`) so reprints match. Never show the employer's total cost or medical premiums to employees.
- **Dependants and beneficiaries** change only through `DependantService`: documents, then verify, then approve by a different person. Only approved records count (medical cover, death-in-service dues).
- **Recruitment.** A requisition's hiring manager (`HiringManagerEmployeeId`, defaulting to the department's manager) and interview panellists work without `hr.recruitment`: check `Hiring.RequireHrOrHiringManagerAsync`, and return applications through `Hiring.View` so the offered salary needs `salary.read`. Candidate emails go through `CandidateEmailService` (per-entity templates, a draft HR can edit, then send); invitations carry an .ics attachment and calendar links. Interview times are Nairobi time. An interview keeps one calendar UID: after inviting, a change goes through `CandidateEmailService.InterviewChangedAsync` (raises `InterviewRecord.Sequence`, updates the candidate and panel, cancels for panellists taken off) and a cancellation through `CancelInterviewAsync` (METHOD:CANCEL). Never schedule a new interview to move one that was invited.
  - Internal vacancies: a posted requisition's `Audience` (Public, Internal, InternalFirst with `PublicFrom`) decides the public careers page; employees see every posted job open to their company (`InternalLegalEntityIds`, `MinimumMonthsInPost`) under `/recruitment/vacancies` and apply with their record (`JobApplication.EmployeeId`, source Internal). The salary range there needs `salary.read`. Their line manager is told only with the company's `NotifyManagerOfInternalApplications`. Hiring an internal applicant of the same company moves them through `InternalMoveService` (a `ScheduledMove`), never creates a second employee: the new salary is an effective-dated assignment at once, and the employee record changes on the start date (at once, or by the hourly `ScheduledMoveJob`, `Hr:ScheduledMovesEnabled`). A move is applied once (xmin) and can be cancelled until it starts, which removes its salary.
- **Offer letters** go through `OfferLetterService`. They state the salary: drafting and sending need `salary.write`, reading needs `salary.read`, and emails to the candidate carry the link but never the figures. A sent letter is frozen; changing the offer needs the letter withdrawn.
- **Contracts and variation letters** go through `ContractService` (templates, draft, issue, signed-copy upload). They state pay: access needs `salary.read` plus `hr.documents` or `salary.write`, and contract-category employee documents need `salary.read` unless the employee is viewing their own.
- **Company documents** draw their header with `LetterheadService.BrandAsync(legalEntityId)` and `Brand.Draw`. Pass the brand to every renderer of a company document.
  - The organisation's workspace header shows the same logo (`/organisation/logo`, any signed-in user of that organisation); operators keep the Ecosys mark.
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
