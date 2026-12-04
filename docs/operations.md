# Operations runbook

How to install, run, back up, restore and upgrade a single-server Ecosys Payroll deployment for a Kenyan employer.
For what is still outstanding before go-live, see [kenya-deployment-readiness.md](kenya-deployment-readiness.md).

## 1. Server

| | Up to ~2,000 employees | Larger |
|---|---|---|
| VM | 2 vCPU, 4 GB RAM, 40 GB SSD | 4 vCPU, 8 GB RAM; consider managed PostgreSQL |
| OS | Ubuntu 24.04 LTS with Docker Engine and the Compose plugin | |
| Network | Ports 80 and 443 open to users; 22 to administrators only | |
| DNS | An A record for the portal name (e.g. `payroll.example.co.ke`) pointing at the server | |

**Where to host.** Payroll data includes salaries, KRA PINs, ID numbers and bank details. The Data Protection Act 2019
(ss.48–50) only allows a transfer outside Kenya with proof of appropriate safeguards or the data subject's consent.
Hosting in a Kenyan data centre avoids that question. Whatever you choose, record the decision in the data protection
impact assessment.

## 2. First install

```bash
git clone <repository> ecosys-payroll && cd ecosys-payroll
```

```bash
cp .env.example .env
```

Generate the secrets, paste each one into `.env`, and also store each one in the organisation's password manager:

```bash
echo "POSTGRES_PASSWORD=$(openssl rand -base64 24)"; echo "PAYROLL_ENCRYPTION_KEY=$(openssl rand -base64 32)"; echo "AUTH_SIGNING_KEY=$(openssl rand -base64 48)"; echo "BACKUP_PASSPHRASE=$(openssl rand -base64 32)"
```

Set `DOMAIN` and `ACME_EMAIL`, and leave `SEED_DEMO_DATA=false`. Then start the stack:

```bash
docker compose -f docker-compose.yml -f docker-compose.prod.yml up -d --build
```

The application refuses to start in Production if any of these are true. The error names each problem:
- demo data is on
- a key is missing, short or a placeholder
- MFA for privileged roles is off
- the database password is a default

Create the employer's organisation and first administrator:

```bash
docker compose -f docker-compose.yml -f docker-compose.prod.yml run --rm payroll provision-tenant --name "Acme Kenya" --slug acme --entity "Acme Kenya Ltd" --kra-pin P051234567A --admin-email hr.lead@acme.co.ke --admin-name "Jane Wanjiku" --nssf-number 100234567 --sha-number SHA-EMP-1234 --nita-number NITA/1234
```

The command prints a one-time password. Give it to the administrator in person or by phone. At first sign-in
(organisation code `acme`) they choose their own password and enrol an authenticator app. The organisation is created with:
- a monthly payroll group and 24 periods
- standard pay components (check the GL codes against the customer's chart of accounts)
- Employment Act leave types
- gazetted public holidays for this year and next

## 3. Keys

| Secret | If lost | If leaked |
|---|---|---|
| `PAYROLL_ENCRYPTION_KEY` | Bank account numbers, KRA PINs and MFA secrets in the database **and in every backup** become unreadable. Keep two copies off the server. | Rotate it (below). Treat it as a breach (see section 7). |
| `BACKUP_PASSPHRASE` | Backups can't be restored. | Re-encrypt the off-site copies with a new passphrase. |
| `AUTH_SIGNING_KEY` | Everyone signs in again. | Change it; every session ends. |
| `POSTGRES_PASSWORD` | Reset it from inside the db container. | Change it in PostgreSQL and in `.env`. |

### Rotating the encryption key

Encrypted values record which key version wrote them (`enc:v1:…`, `enc:v2:…`), so a new key can be brought in without downtime:

1. Generate a key (`openssl rand -base64 32`) and add it as `Payroll__Encryption__Keys__2`, keeping the existing key. Set `Payroll__Encryption__CurrentVersion=2` and restart. New values are now written with key 2; old ones still read with key 1.
2. Run `docker compose run --rm payroll rotate-encryption`. It rewrites every encrypted column under key 2 and reports anything still on an older key.
3. When it reports nothing left, take a backup, then remove key 1 from the configuration. Keep key 1 with the backups made before the rotation: they still need it.

After the first rotation every value carries a version, so set `Payroll__Encryption__RejectPlaintext=true`: an unencrypted value in an encrypted column is then an error instead of being read as old plaintext.

## 4. Backups

The `backup` service runs `pg_dump` at `BACKUP_AT` (01:30 Nairobi time by default) and writes to `BACKUP_PATH`.

| What | Detail |
|---|---|
| Encryption | AES-256 with `BACKUP_PASSPHRASE` |
| Integrity | A SHA-256 checksum next to each file |
| Daily copies | Kept `BACKUP_KEEP_DAYS` (14) |
| Monthly copies | The first backup of each month, kept `BACKUP_KEEP_MONTHS` (12) |

**Copy backups off the server every day.** Use a second server, or object storage in another facility. A backup on the same disk doesn't survive the disk. For example, using rclone with a remote you have configured:

```bash
rclone sync ./backups offsite:ecosys-payroll-backups --max-age 48h
```

Take an extra backup before an upgrade, or at any other time:

```bash
docker compose run --rm -e RUN_ONCE=1 backup
```

After each backup the service writes `status.json` (time, file, size, whether it is encrypted) into the backup folder, or `last-failure` if it failed. The app reads that folder read-only (`Backup__StatusDirectory`), and Platform → System monitoring shows the last backup. It warns when none has succeeded for 26 hours, the last one failed, or backups aren't encrypted. On a server where the app can't see the backup folder, that card says so; check the backup logs instead.

## 5. Restore (and the monthly restore test)

Test a restore every month into a scratch database. An untested backup isn't a backup.

```bash
docker compose run --rm --entrypoint restore.sh -e RESTORE_DB=ecosys_payroll_restore backup /backups/daily/<file>.dump.enc
```

Check the restored data, for example the employee count and the last finalised run:

```bash
docker compose exec db psql -U payroll -d ecosys_payroll_restore -c "select count(*) from employees; select reference, status from payroll_runs order by created_at desc limit 3;"
```

To recover production from a backup:
1. Stop the app: `docker compose stop payroll`.
2. Restore into `ecosys_payroll`, by running the restore command with `RESTORE_DB=ecosys_payroll`.
3. Start the app again: `docker compose start payroll`.

The restored data is only readable with the same `PAYROLL_ENCRYPTION_KEY`.

## 6. Upgrades

1. Read the release notes. Database migrations run automatically at start-up.
2. Take a backup: `docker compose run --rm -e RUN_ONCE=1 backup`.
3. Pull and restart:

```bash
git pull && docker compose -f docker-compose.yml -f docker-compose.prod.yml up -d --build
```

4. Check `https://<domain>/health/ready` and sign in.

Don't upgrade between payroll approval and payment. Upgrade after the run is finalised.

## 7. Monitoring and incidents

- **Uptime.** Point an uptime monitor at `https://<domain>/health/ready`. It returns 503 if the database is unreachable, and it reports failed notifications from the last 24 hours.
- **Operator console.** Platform → System monitoring shows database response and size, request times and server errors for the last 15 minutes, each background job's last success or failure, delivery queues, stored files and the last backup. A platform administrator can pause a misbehaving job there (every server stops it within 15 seconds) and resume it later.
- **Maintenance.** Platform → Platform configuration → Maintenance mode pauses every customer change while keeping sign-in, reading and exports working. Use it for upgrades that change data, and switch it off afterwards.
- **Logs.** Logs go to stdout in JSON (Caddy) and in console format (the app). Read them with `docker compose logs --since 1h payroll`. Keep them for at least 90 days if you ship them elsewhere. They contain no salary figures, and sensitive identifiers are masked.
- **Audit trail.** Use Reports & audit in the app. It covers sign-ins, failed sign-ins, lockouts, every payroll action, exports and personal-data access.
- **Personal data breach.** Record it at once under Administration → Data protection → Breach register. The Data Commissioner must be notified within 72 hours of becoming aware, if the breach puts people at risk (DPA s.43). The register shows the deadline and won't close the breach until both notification decisions are recorded.
- **Two-step verification by email.** People can choose an emailed code instead of an authenticator app (not operator accounts). Codes last 10 minutes, work once and can be resent after a minute; wrong codes count towards the lockout. They depend on outgoing email: if the email provider is down or `Notifications:Enabled` is off, those people can't sign in until an administrator resets their two-step verification (Settings → Users → Reset 2-step). SMS and voice-call codes will follow once a provider is set up.
- **Locked-out users.** An administrator can unlock them or reset their password under Settings → Users.

## 8. Retention and erasure

**Organisations that leave.** Records are kept for the retention period (Platform configuration, default 90 days) after the subscription is cancelled, or after archiving for an operator-managed organisation. Then, from Platform → Backup & data:
1. Archive the organisation (if it isn't already) and schedule its deletion. Its administrators are emailed and can ask for an export within the 14-day notice period.
2. After the notice, a *different* platform administrator presses **Delete now**. Every record is deleted in one transaction except the subscription, its invoices and payments, which are kept for tax records. The deletion record (who, when, what) is kept.

Restoring one organisation from a whole-database backup is a manual job: restore the backup into a separate database (section 5), copy that organisation's rows back, and record the request and outcome under Backup & data.

Under Administration → Data protection → Retention:
- **Former employees.** They become due for anonymisation `RETENTION_EMPLOYEE_YEARS` (default 7, minimum 5) after leaving. The minimum comes from the Employment Act s.74 and the Tax Procedures Act s.23.
- **Unsuccessful applicants.** Their applications are purged after 12 months, or 24 months with consent.

Review the list quarterly. Anonymising can't be undone, and anonymised data still exists in backups until those backups expire.

## 9. Running as a SaaS (many customers)

One server can host many employers. Each one is a tenant, isolated by the same row-level rules as before. Set `SAAS_ENABLED=true` to add:
- a public sign-up page ("Start a free trial" on the sign-in page) with email confirmation
- plans with prices, employee and company limits, and the HR suite as a plan feature
- a free trial, then monthly invoices in arrears with VAT, sent by email
- reminders, past-due notices and read-only suspension for unpaid invoices
- the operator console for platform administrators

With `SAAS_ENABLED=false` (the default) none of this appears. That is the licensed install for a single employer.

### Before taking sign-ups

1. Configure email delivery (`NOTIFICATIONS_PROVIDER=Ecosys`): sign-up confirmations, invoices and "Forgot password?" links go by email. The app refuses to start with sign-up on and no email delivery. To onboard customers only by hand, set `SAAS_SIGNUP_ENABLED=false` instead.
2. Fill in `SAAS_SELLER_NAME`, `SAAS_SELLER_TAX_PIN`, `SAAS_SELLER_ADDRESS`, `SAAS_SUPPORT_EMAIL` and `SAAS_PAYMENT_INSTRUCTIONS`. They are printed on every invoice. If you are VAT-registered, have your accountant confirm the invoice layout meets KRA requirements (including eTIMS) before the first invoice goes out.
3. Create your operator account:

```bash
docker compose -f docker-compose.yml -f docker-compose.prod.yml run --rm payroll create-platform-admin --email ops@yourcompany.co.ke --name "Operations"
```

   Sign in with organisation code `platform` and the one-time password. You choose a password and enrol an authenticator app, then land in the **Operator console**.

   This is the only way to get an operator account. "Start a free trial" on the sign-in page creates a *customer* organisation, and its administrator only ever sees that customer's portal. If you created your own account that way, it now shows up as a customer in the console; it does not give you the console.
4. Open **Plans & prices**. The first start creates three placeholder plans (Starter, Growth, Enterprise). **Set your real prices before announcing sign-up.** Prices exclude VAT. A price change applies to each subscriber's next invoice; issued invoices keep their prices. Enterprise is private, so only you can assign it.

### How billing works

| Stage | What happens |
|---|---|
| Sign-up | Organisation, first administrator and a trial (`SAAS_TRIAL_DAYS`) on the chosen plan. One account per employer KRA PIN. |
| During the trial | The customer adds billing details under Administration → Billing. A reminder goes out 3 days before the end. |
| Trial ends | With billing details: the subscription starts. Without them: the account becomes read-only until they are added. |
| Each month | When a period ends, an invoice is issued: base fee, plus each employee above the plan's allowance, plus VAT. Employees on the books (active, on leave or suspended) are counted on the day of issue. VAT is the rate in force on the issue date (Reference data → VAT on invoices). |
| Usage charges | Optional, per plan (Plans & prices → edit plan → Usage charges): public API calls, SMS, WhatsApp and file storage above a monthly allowance, in whole units (e.g. per 1,000 calls). Counted from the records at invoice time for the month invoiced (storage as it stands then) and added to the monthly invoice in arrears, also in prepaid quarterly or annual terms. Messages Ecosys sends about billing, support and data requests are never counted. Customers see usage so far on their Billing page. |
| Quarterly or annual | Offered when the plan sets a quarterly or annual discount (0% offers it without one). The base fee for the whole term, less the discount, is invoiced in advance when the term starts. Employees above the allowance are still invoiced monthly in arrears; a month with none above it gets no invoice. A change of interval applies at the next renewal, and customers can't change plan mid-term (operators can, without proration). |
| Unpaid | A reminder goes 3 days before the due date. After the due date (`SAAS_INVOICE_DUE_DAYS`) the account is past due but fully usable. A final notice goes 2 days before it becomes read-only, `SAAS_GRACE_DAYS` after the due date. Both reminder timings are set under Platform configuration (0 switches one off). |
| Paid | Record the payment in the console (Invoices → Record payment). The account reopens as soon as nothing is overdue. |
| Cancelled | Takes effect at the end of the paid period (for quarterly and annual billing, the end of the prepaid term), with a final invoice. The account is then read-only. Nothing is refunded. |

**Read-only** means people can still sign in, view everything, download payslips and reports, and export personal data, but cannot change anything except billing. Nothing is deleted. Employee data stays under the customer's control and the retention rules in section 8.

The billing cycle runs every 6 hours. **Run billing now** in the console runs it immediately. It is safe to run repeatedly and catches up after downtime.

**M-Pesa** is recorded by itself once it is set up (`MPESA_*` in `.env`):

1. Get Daraja keys for the Paybill from Safaricom. For payment prompts, also get the Lipa na M-Pesa Online passkey.
2. Set `MPESA_CALLBACK_SECRET` to a long random string and `MPESA_CALLBACK_BASE_URL` to the public address. Restart the app.
3. In the console, go to Plans & subscriptions → M-Pesa → **Register callback addresses**. Do this once per short code, and again if the address changes.

After that:

- A Paybill payment whose account number is an invoice number is recorded against that invoice, and a receipt is issued.
- Safaricom's retries of the same receipt are ignored.
- Customers can also press **Pay with M-Pesa** on an unpaid invoice and approve the prompt on their phone.
- A payment nobody could place (a wrong reference, or an invoice already paid) waits under M-Pesa → *Waiting to be matched*. Someone with billing rights matches it to an invoice. Any amount above the balance is flagged for a refund or credit by hand.
- Only the masked phone number is kept.

Bank transfers and cheques are still recorded by hand (Invoices → Record payment). Check the Invoices tab (Unpaid) against your statements each week.

**Revenue & retention** (Usage & analytics) rebuilds monthly recurring revenue from invoices, ex VAT. A quarterly or annual invoice is spread over its months. Months not invoiced yet (billing is in arrears) use today's prices and show as *so far*. From that it shows:

- new, growing, shrinking, lost and returning revenue, and churn by organisations and by revenue
- retention by cohort (the month an organisation first paid)
- trial conversion by sign-up month
- the reasons customers gave for leaving

Operations staff see the counts; revenue needs billing access.

### Feature rollouts

A new feature can be switched on gradually from Platform configuration → Feature rollouts (platform administrators only):

1. Name pilot organisations that always get it.
2. Raise the share of other organisations in steps (5%, 25%, 100%), watching System monitoring and support tickets in between.
3. If something goes wrong, use **Roll back**. The feature goes off for everyone, pilots included, within 15 seconds, and the reason is kept. **Resume** brings the rollout back as it was.

Each organisation keeps a fixed place in each feature's rollout, so raising the share only ever adds organisations. Every change is in the audit trail. The features available to roll out are declared by the developers; the console can't invent new ones.

### Unusual-activity alerts

Every ten minutes the platform looks for activity worth a second look and lists it under System monitoring → Unusual activity:

| Alert | Raised when (per organisation, last hour) | Severity |
|---|---|---|
| Failed sign-ins | 20 or more failed sign-ins or verification codes | Warning (Critical for the operator console) |
| Bank account changes | One person adds or changes 5 or more employees' bank accounts | Critical |
| Exports and downloads | One person exports reports or downloads payslips 40 or more times | Warning |
| Public API spike | Today's calls are over 5 times the 14-day average, and over 2,000 | Warning |
| Unmatched M-Pesa payments | A payment has waited more than 24 hours to be matched | Info |

New warnings and critical alerts are emailed to platform administrators and operations staff. The same situation on the same day stays one alert. Acknowledge each alert once you have looked into it; a critical alert needs a note saying what you found. Thresholds are `Alerts__*` settings (for example `Alerts__BankChangesPerHour`); `Alerts__Enabled=false` stops the scan.

### Operator roles

Operators sign in to the `platform` organisation. There are three roles, and the API enforces them:

- **Platform administrator.** Everything below, plus prices, platform configuration, security & audit, and other operators' accounts.
- **Platform operations.** Organisations (create, edit, add an administrator, block sign-in, archive) and system monitoring. No revenue, invoices or prices.
- **Platform finance.** Subscriptions, trials, invoices, payments, receipts, entitlements and payment terms. No account administration.

No operator role holds any permission inside a customer organisation, so operators can't open employee or payroll records. Invite operators under Platform → Operator accounts.

### Operator actions

From Organisations → (organisation):
- **Change plan** (any plan, including private ones). The customer's usage must fit the new limits.
- **Extend trial.** Also reopens an account that was made read-only during its trial (trial ended, suspended by you, or cancelled by the customer), with the new end date.
- **Make read-only.** For problems outside the normal cycle. Only you can lift this.
- **Reopen trial / Reactivate.** An account made read-only during its free trial goes back to that trial with its original end date ("Reopen trial"); billing starts only if the customer adds billing details before then. Once that date has passed there is no trial to return to, so use Extend trial instead. A paying account goes back to active ("Reactivate").
- **Block sign-in.** The hard stop for abuse or a legal hold: everyone in the organisation is signed out and nobody can sign in.
- **Add administrator.** For a customer locked out of their own account. The new administrator gets an email link to choose a password; you never see one. The organisation's other administrators are told who was added and why.
- **Entitlements.** Switch a single module on or off for this organisation, optionally until a date, and agree employee, company or staff-account limits that replace the plan's.
- **Payment terms.** Days of grace after an invoice falls due, in place of the platform default.
- **Cancel subscription.** A trial ends at once; a paid subscription runs to the end of its period (or ends now, if you choose).
- **Archive / Restore.** For an organisation that has left: cancelled or lapsed, nothing owed. Sign-in is blocked and nothing is deleted.
- **New organisation.** Same as `provision-tenant`, optionally on a plan with or without a trial.

Organisations created before SaaS mode, or without a plan, are **managed**: never billed or restricted. Put one on a plan from its page with Start subscription.

Every operator and billing action is written to the customer's own audit log, so they can see what was done to their account. The console shows account and billing data only. It never shows employee or payroll records.

### More than one application server

Each server caches a customer's plan and status for up to 30 seconds, so a change made on one server reaches the others within that time. The billing cycle can run on several servers at once without double-billing (one invoice per subscription per period is enforced by the database). Running it on one server is enough: set `Saas__BillingJobEnabled=false` on the others.

Notifications and webhooks are safe to dispatch from every server: each message is claimed by one server before it is sent, and a claim lapses after five minutes if that server stops, so the message is then sent by another (the notification provider and webhook receivers deduplicate on the message or delivery id). Database migrations at start-up are serialised by a lock on the migrations table, so a rolling deploy can start several servers at once; to migrate from a release step instead, set `Payroll__MigrateOnStartup=false`.

**Behind a load balancer or proxy.** With `Payroll__BehindProxy=true` the client address (for the sign-in throttle and the audit log) is taken from `X-Forwarded-For`, but only when the request comes from a trusted proxy. By default that means a private or loopback address (a proxy on the same Docker network, as in `docker-compose.prod.yml`). If the proxy reaches the application from a public address, list it with `Payroll__KnownProxies=203.0.113.10` (comma-separated addresses) or `Payroll__KnownNetworks=203.0.113.0/28` (CIDR). Never publish the application port itself to the internet.



## 10. Moving a customer in from another payroll system

Plan about four months: load in month M−3, run parallel payrolls in M−2 and M−1, go live in M, then watch closely for two months. January go-lives are simplest: every P9 for the year then comes from Ecosys.

1. **Start migration mode** (Settings → Data import & migration). From now on Ecosys can't approve, pay, finalise or export a return for filing, so a parallel run can never be paid by mistake.
2. **Set up the organisation:** companies, departments, branches, pay groups and pay components. Imports match departments and components by code or name and refuse ones that don't exist.
3. **Import employees.** Download the template, or upload the old system's export as it is. Check the file and fix every row the check lists; nothing is saved until the whole file is clean. Then a second person verifies each bank account against the old system's last bank file. Payment files skip unverified accounts.
4. **Import opening balances:** leave, loans and NSSF to date. For a switch after January, also import **pay to date** so P9s cover the whole year.
5. **Run two parallel payrolls.** Calculate each month in Ecosys while the old system pays. Upload the old register on the run's Parallel run tab, and explain every difference.
6. **Sign go-live** with the first pay period Ecosys pays. The parallel runs are discarded, because the old system paid those months.
7. **Keep the old system licensed and up to date for two months.** To roll back after go-live, export the Ecosys payroll register for each live month (or **Export everything**) and key it into the old system.

A wrong import is undone from the import history, newest first. Undo is refused once a payroll has been approved since the import, or once anything else has been recorded against the employees. After that, correct records one by one.

**Export everything** holds salaries, account numbers and KRA PINs in full. Treat the file like the payroll itself.
