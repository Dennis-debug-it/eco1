using Ecosys.Payroll.Domain.Common;

namespace Ecosys.Payroll.Domain.Organisation;

public sealed record EmailField(string Name, string Description, string Sample);

/// <summary>
/// One message the system sends. <see cref="Key"/> identifies the wording; <see cref="OutboxTemplate"/> is what the
/// outbox records (several wordings can share one, e.g. a bank account added or verified). <see cref="Required"/>
/// fields must stay in the subject or body (a reset without its link is useless). <see cref="OrganisationCanEdit"/>
/// lets an organisation reword it for its own people; security and Ecosys's own messages never.
/// </summary>
public sealed record EmailTemplateDefinition(string Key, string Group, string Name, string Description, string Subject, string Body,
    IReadOnlyList<EmailField> Fields, IReadOnlyList<string> Required, bool OrganisationCanEdit = false, string? OutboxTemplate = null)
{
    public string Outbox => OutboxTemplate ?? Key;
    /// <summary>Its own fields plus the ones every message has.</summary>
    public IEnumerable<EmailField> AllFields => Fields.Concat(EmailTemplateCatalog.CommonFields);
}

/// <summary>Every system message, with the wording as shipped. Pay figures are never offered as fields.</summary>
public static class EmailTemplateCatalog
{
    public const string Security = "Sign-in & security", Accounts = "Accounts & support access", Payroll = "Payroll", Hr = "People & HR",
        Recruitment = "Recruitment", Billing = "Billing", Platform = "Ecosys operations";

    public static readonly IReadOnlyList<EmailField> CommonFields =
    [
        F("first_name", "Recipient's first name", "Amina"), F("name", "Recipient's full name", "Amina Wanjiru"),
        F("portal_url", "Address of Ecosys Payroll", "https://payroll.ecosys.co.ke"), F("seller", "Ecosys's company name", "Ecosys Technologies Ltd"),
        F("support_email", "Ecosys support email", "support@ecosys.co.ke"),
    ];

    private static EmailField F(string name, string description, string sample) => new(name, description, sample);
    private static readonly EmailField Organisation = F("organisation", "The organisation's name", "Savanna Logistics Ltd");
    private static readonly EmailField OrgCode = F("organisation_code", "Organisation code used to sign in", "savanna");
    private static readonly EmailField Email = F("email", "The account's email address", "amina@savanna.example");
    private static readonly EmailField Time = F("time", "When it happened (Nairobi time)", "14:32 EAT");
    private static readonly EmailField By = F("by", "Who did it", "James Otieno");
    private static readonly EmailField Link = F("link", "The link to follow", "https://payroll.ecosys.co.ke/reset-password?token=…");

    public static readonly IReadOnlyList<EmailTemplateDefinition> All =
    [
        // ---- Sign-in & security: always from Ecosys's server, required parts locked in.
        new("auth.mfa.code", Security, "Verification code", "The one-time code for two-step verification by email.",
            "Your Ecosys Payroll verification code: {code}",
            "Your verification code is {code}. Use it to {purpose}. It works once and expires at {expires_at} (in {minutes} minutes).\n\nNever share this code: Ecosys staff will never ask for it. If you didn't just try to sign in, someone may know your password: change it now and tell your administrator.",
            [F("code", "The 6-digit code", "482915"), F("purpose", "What the code is for", "sign in"), F("expires_at", "When it expires", "14:42 EAT"), F("minutes", "Minutes it lasts", "10")], ["code"]),
        new("auth.password.reset.link", Security, "Password reset link", "Someone asked to reset their password from the sign-in page.",
            "Reset your Ecosys Payroll password",
            "We received a request to reset the password for {email} in {organisation} (organisation code '{organisation_code}'). Choose a new password here: {link}\n\nThe link works for one hour and only once. If you didn't ask for this, ignore this email: your password has not changed.",
            [Email, Organisation, OrgCode, Link], ["link"]),
        new("auth.password.reset.by_admin", Security, "Password reset by an administrator", "An administrator sent someone a reset link.",
            "Reset your Ecosys Payroll password",
            "{by} started a password reset for {email} in {organisation} (organisation code '{organisation_code}'), and every session was signed out. Choose a new password here: {link}\n\nThe link works for one hour and only once. If you didn't ask for this, tell your administrator.",
            [By, Email, Organisation, OrgCode, Link], ["link", "by"], OutboxTemplate: "auth.password.reset.link"),
        new("auth.password.reset.admin", Security, "One-time password issued", "HR gave an employee-only account a one-time password.",
            "Your Ecosys Payroll password was reset",
            "{by} issued you a one-time password for {organisation}. You'll choose your own when you sign in. If you didn't ask for this, tell your HR office.",
            [By, Organisation], ["by"]),
        new("auth.password.changed", Security, "Password changed", "Confirms a password changed through a reset link.",
            "Your Ecosys Payroll password was changed",
            "The password for {email} in {organisation} was changed at {time} using a reset link, and every session was signed out. If this wasn't you, tell your administrator now.",
            [Email, Organisation, Time], ["time"]),
        new("auth.locked", Security, "Account locked", "Too many wrong passwords or codes.",
            "Your Ecosys Payroll account was locked",
            "Your account was locked at {time} {reason}. It unlocks automatically in {minutes} minutes. If this wasn't you, {advice}.",
            [Time, F("reason", "Why it was locked", "after several failed sign-in attempts"), F("minutes", "Minutes until it unlocks", "15"), F("advice", "What to do", "tell your administrator")], ["time", "minutes"]),
        new("auth.mfa.disabled", Security, "Two-step verification turned off", "Someone turned off their own two-step verification.",
            "Two-step verification was turned off",
            "Two-step verification was turned off for {email} at {time}, and every session was signed out. If this wasn't you, tell your administrator now.",
            [Email, Time], ["time"]),
        new("auth.mfa.reset", Security, "Two-step verification reset", "An administrator reset someone's two-step verification.",
            "Your two-step verification was reset",
            "{by} reset two-step verification for {email}, and every session was signed out. Sign in and set up two-step verification again. If you didn't ask for this, tell another administrator now.",
            [By, Email], ["by"]),
        new("signup.verify", Security, "Confirm email after sign-up", "Confirms the email of an organisation that signed up.",
            "Confirm your email for Ecosys Payroll",
            "Welcome to Ecosys Payroll. Confirm your email address to finish setting up {organisation}: {link}\n\nThe link works for 48 hours. Your organisation's sign-in code is '{organisation_code}'.",
            [Organisation, OrgCode, Link], ["link"]),
        new("employee.bank.added", Security, "Pay account added", "Tells an employee a pay account was added to their record (catches diverted salaries).",
            "Your pay account details changed",
            "Hello {first_name}, {account} was added to your payroll record. It will be used once HR verifies it. If you didn't ask for this, contact HR immediately.",
            [F("account", "Bank and last digits only", "KCB account ******7890")], ["account"], OutboxTemplate: "employee.bank.changed"),
        new("employee.bank.verified", Security, "Pay account verified", "Tells an employee their pay now goes to a new account.",
            "Your pay account details changed",
            "Hello {first_name}, {account} has been verified on your payroll record and your pay will now go there. If you didn't ask for this, contact HR immediately.",
            [F("account", "Bank and last digits only", "KCB account ******7890")], ["account"], OutboxTemplate: "employee.bank.changed"),
        new("employee.email.changed", Security, "Email address changed", "Tells an employee, at their old address, that the email on their record changed (catches someone redirecting their invitations and resets).",
            "The email on your employee record changed",
            "Hello {first_name}, {by} changed the email address on your employee record at {organisation} from this address to {new_email} at {time}. Invitations and password links now go there. If you didn't ask for this, contact HR immediately.",
            [By, Organisation, Time, F("new_email", "The new address, partly hidden", "a****@gmail.com")], ["new_email", "time"]),

        // ---- Accounts & support access
        new("platform.welcome", Accounts, "Welcome: organisation opened", "Ecosys opened an organisation; its administrator chooses a password.",
            "Welcome to Ecosys Payroll: set up {organisation}",
            "Hello {first_name},\n\nYour organisation {organisation} is ready on Ecosys Payroll. Your organisation code is '{organisation_code}'.\n\nChoose your password here: {link}\n\nThe link works once, for {days} days. After that you'll set up two-step verification and can start adding your company details and employees.",
            [Organisation, OrgCode, Link, F("days", "Days the link lasts", "3")], ["link"]),
        new("auth.invitation", Accounts, "Account invitation", "An administrator opened an account for someone; they choose their own password.",
            "You've been invited to {organisation} on Ecosys Payroll",
            "{by} opened an Ecosys Payroll account for {email} in {organisation} (organisation code '{organisation_code}'). Choose your password here: {link}\n\nThe link works once, for {days} days. If it has expired, ask {by} to send a new one, or use \"Forgot password\" on the sign-in page.",
            [By, Email, Organisation, OrgCode, Link, F("days", "Days the link lasts", "3")], ["link"]),
        new("tenant.admin.invited", Accounts, "Administrator invited by Ecosys", "Ecosys support opened an administrator account for someone new.",
            "You are now an administrator of {organisation} on Ecosys Payroll",
            "Ecosys support opened an administrator account for you in {organisation} (organisation code '{organisation_code}'). Choose your password here: {link}\n\nThe link works once, for {days} days. You'll then set up an authenticator app.",
            [Organisation, OrgCode, Link, F("days", "Days the link lasts", "3")], ["link"], OutboxTemplate: "tenant.admin.added"),
        new("tenant.admin.added", Accounts, "Made an administrator by Ecosys", "Ecosys support made an existing user an administrator.",
            "You are now an administrator of {organisation} on Ecosys Payroll",
            "Ecosys support made you an administrator of {organisation} (organisation code '{organisation_code}'). Sign in as usual; you'll be asked to set up an authenticator app if you haven't yet.",
            [Organisation, OrgCode], []),
        new("tenant.admin.added.notice", Accounts, "New administrator: notice to the others", "Tells existing administrators that Ecosys added one.",
            "A new administrator was added to {organisation}",
            "Ecosys support added {new_admin} ({new_admin_email}) as an administrator of {organisation}. Reason given: {reason}. If your organisation didn't ask for this, remove their administrator role under Settings and contact Ecosys support.",
            [Organisation, F("new_admin", "The new administrator", "Peter Kamau"), F("new_admin_email", "Their email", "peter@savanna.example"), F("reason", "Why", "Their only administrator left")], ["new_admin", "reason"]),
        new("support.access.requested", Accounts, "Support access requested", "Ecosys asks an organisation for access to help it.",
            "Ecosys support asks for access to {organisation}",
            "{operator} at Ecosys asks for {access}, because: {reason}. Approve or refuse it under Settings → Support access. Nothing happens unless an administrator approves it, and you can end it at any time.",
            [Organisation, F("operator", "The Ecosys operator", "Grace Muthoni"), F("access", "What access, for how long", "read-only access for 60 minutes, without pay figures"), F("reason", "Why", "Ticket T-001042: payslips not sending")], ["operator", "access", "reason"]),
        new("support.access.breakglass", Accounts, "Emergency support access opened", "Ecosys opened access without waiting for approval.",
            "Ecosys support opened emergency access to {organisation}",
            "{operator} at Ecosys opened {access} without waiting for approval, because: {reason}. Every action is recorded in your audit log. You can end it now under Settings → Support access. If you didn't expect this, end it and contact Ecosys.",
            [Organisation, F("operator", "The Ecosys operator", "Grace Muthoni"), F("access", "What access, for how long", "read and change access for 30 minutes"), F("reason", "Why", "Payroll run stuck before the bank cut-off")], ["operator", "access", "reason"]),
        new("support.access.approved", Accounts, "Support access approved (to the operator)", "Tells the operator the organisation approved access.",
            "{organisation} approved your support access request",
            "{organisation} approved your request ({reason}). Open the session from the organisation's page in the operator console before {expires_at}.",
            [Organisation, F("reason", "The request", "Ticket T-001042"), F("expires_at", "When the access ends", "15:30 UTC")], []),
        new("support.access.refused", Accounts, "Support access refused (to the operator)", "Tells the operator the organisation refused access.",
            "{organisation} refused your support access request",
            "{organisation} refused your request ({reason}).{note_sentence}",
            [Organisation, F("reason", "The request", "Ticket T-001042"), F("note_sentence", "Their note, if any", " Their note: please call us first.")], []),
        new("data.deletion.notice", Accounts, "Records to be deleted", "An organisation that left is told its records will be deleted.",
            "{organisation}'s records will be deleted from Ecosys",
            "{organisation} left Ecosys Payroll, and its records will be permanently deleted on or after {date}. If you need a copy of your payroll and employee records first, reply to this email or contact Ecosys support before then. Subscription invoices are kept for tax purposes.",
            [Organisation, F("date", "Earliest deletion date", "14 December 2026")], ["date"]),

        // ---- Payroll: organisations may reword these for their people.
        new("payroll.review", Payroll, "Payroll awaits review", "To reviewers when a run is submitted for review.",
            "Payroll {reference} awaits your review",
            "Payroll run {reference} ({employees} employees) has been submitted for review. Open it at {link}.",
            [F("reference", "Payroll run reference", "PR-2026-11"), F("employees", "Employees in the run", "128"), Link with { Sample = "https://payroll.ecosys.co.ke/payroll/…" }], [], true),
        new("payroll.submitted", Payroll, "Payroll awaits approval", "To approvers when a run is ready for approval.",
            "Payroll {reference} awaits your approval",
            "Payroll run {reference} ({employees} employees) {stage}. Open it at {link}.",
            [F("reference", "Payroll run reference", "PR-2026-11"), F("employees", "Employees in the run", "128"), F("stage", "Where it is", "has been submitted for approval"), Link with { Sample = "https://payroll.ecosys.co.ke/payroll/…" }], [], true),
        new("payroll.approved", Payroll, "Payroll approved", "To whoever prepared and submitted the run.",
            "Payroll {reference} approved", "Payroll run {reference} was approved. Payment files can now be generated.",
            [F("reference", "Payroll run reference", "PR-2026-11")], [], true),
        new("payroll.rejected", Payroll, "Payroll returned", "To whoever prepared and submitted the run.",
            "Payroll {reference} returned", "Payroll run {reference} was returned for correction: {comment}",
            [F("reference", "Payroll run reference", "PR-2026-11"), F("comment", "The approver's comment", "Overtime for the Mombasa depot is missing.")], [], true),
        new("payslip.issued", Payroll, "Payslip ready", "To each employee when payslips are issued. Never contains pay figures.",
            "Your {period} payslip is ready",
            "Hello {first_name}, your payslip for {period} is now available. Sign in to {link} to view or download it.",
            [F("period", "Pay period", "November 2026"), Link with { Sample = "https://payroll.ecosys.co.ke/self-service" }], [], true),

        // ---- People & HR
        new("leave.decided", Hr, "Leave approved or declined", "To the employee when their leave request is decided.",
            "Leave request {decision}",
            "Hello {first_name}, your leave request for {start} – {end} ({days} days) was {decision}.{comment_sentence}",
            [F("decision", "approved or declined", "approved"), F("start", "First day", "08 Dec"), F("end", "Last day", "12 Dec 2026"), F("days", "Days", "5"), F("comment_sentence", "The approver's comment, if any", " Comment: Enjoy the break.")], [], true),
        new("document.shared", Hr, "Document added to employee file", "Names neither the document nor its kind: mailboxes are shared.",
            "A document was added to your employee file",
            "Hello {first_name}, a document has been added to your employee file. Sign in to Ecosys and open My documents to read it.",
            [], [], true),
        new("benefits.dependant.submitted", Hr, "Dependant awaiting verification", "To HR when an employee submits a dependant or beneficiary.",
            "Dependant or beneficiary awaiting verification",
            "{employee} ({employee_number}) submitted a {kind} for verification. Check the supporting documents under People records → Dependants & beneficiaries.",
            [F("employee", "The employee", "Brian Ochieng"), F("employee_number", "Employee number", "EMP-0042"), F("kind", "dependant or beneficiary nomination", "dependant")], [], true),
        new("benefits.dependant.approved", Hr, "Dependant approved", "To the employee.",
            "Dependant or beneficiary approved",
            "Hello {first_name}, your {kind} for {dependant} ({relationship}) has been approved.",
            [F("kind", "dependant record or beneficiary nomination", "dependant record"), F("dependant", "The dependant", "Neema Ochieng"), F("relationship", "Relationship", "daughter")], [], true),
        new("benefits.dependant.rejected", Hr, "Dependant not approved", "To the employee.",
            "Dependant or beneficiary rejected",
            "Hello {first_name}, your {kind} for {dependant} was not approved: {reason}. You can submit it again with corrected details or documents.",
            [F("kind", "dependant record or beneficiary nomination", "dependant record"), F("dependant", "The dependant", "Neema Ochieng"), F("reason", "Why", "The birth certificate is unreadable")], [], true),
        new("hr.reminder.certificate", Hr, "Certificate expiring (to the employee)", "30 and 7 days before a training certificate expires.",
            "Certificate expiring {date}: {course}",
            "Hello {first_name}, your {course} certificate expires on {date}. Please arrange refresher training.",
            [F("course", "The course", "First aid"), F("date", "Expiry date", "31 Dec 2026")], [], true, "hr.reminder"),
        new("hr.reminder.certificate.hr", Hr, "Certificate expiring (to HR)", "30 and 7 days before an employee's training certificate expires.",
            "Certificate expiring {date}: {course}",
            "{employee}'s {course} certificate expires on {date}.",
            [F("employee", "The employee", "Brian Ochieng"), F("course", "The course", "First aid"), F("date", "Expiry date", "31 Dec 2026")], [], true, "hr.reminder"),
        new("hr.reminder.document", Hr, "Document expiring", "30 and 7 days before a work permit, licence or other document expires.",
            "Document expiring: {document}",
            "{employee}: '{document}' expires on {date}.",
            [F("employee", "The employee", "Brian Ochieng"), F("document", "The document's title", "Driving licence"), F("date", "Expiry date", "31 Dec 2026")], [], true, "hr.reminder"),
        new("hr.reminder.confidential", Hr, "Confidential record reaching its end date", "Names nothing about the record.",
            "Confidential record reaching its end date",
            "A confidential record on {employee}'s file reaches its end date on {date}. Review it in People records.",
            [F("employee", "The employee", "Brian Ochieng"), F("date", "End date", "31 Dec 2026")], [], true, "hr.reminder"),
        new("hr.reminder.contract", Hr, "Contract ending", "30 and 7 days before a fixed-term contract ends.",
            "Contract ending: {employee}",
            "{employee}'s contract ends on {date}. Renew, convert or start the exit process.",
            [F("employee", "The employee", "Brian Ochieng"), F("date", "End date", "31 Dec 2026")], [], true, "hr.reminder"),
        new("hr.reminder.probation", Hr, "Probation ending", "30 and 7 days before probation ends.",
            "Probation ending: {employee}",
            "{employee}'s probation ends on {date}. Complete the probation review (s.42: probation may not exceed 12 months in total).",
            [F("employee", "The employee", "Brian Ochieng"), F("date", "End date", "31 Dec 2026")], [], true, "hr.reminder"),
        new("integration.webhook.disabled", Hr, "Webhook switched off", "To administrators when a webhook keeps failing.",
            "Webhook \"{webhook}\" was switched off",
            "Ecosys Payroll could not deliver events to {url} after repeated attempts, so the webhook \"{webhook}\" has been switched off. Check the receiving system, then switch the webhook back on under Settings, Integrations at {link}. Events waiting to be sent will go out then.",
            [F("webhook", "The webhook's name", "ERP sync"), F("url", "Its address", "https://erp.savanna.example/hooks"), Link with { Sample = "https://payroll.ecosys.co.ke/integrations" }], []),

        // ---- Recruitment (candidate invitations, progress and rejections are worded under Recruitment)
        new("recruitment.application.received", Recruitment, "Application received", "Acknowledges an application from the careers page. Says nothing about chances or salary.",
            "Your application for {job} at {company}",
            "Hello {first_name}, thank you for applying for {job} at {company}. We have received your application and CV. If your experience matches what we need, someone from our team will contact you. You don't need to do anything else for now.",
            [F("job", "The job", "Fleet supervisor"), F("company", "The company", "Savanna Logistics Ltd")], [], true),
        new("recruitment.internal.received", Recruitment, "Internal application received (to the employee)", "Acknowledges an employee's application from the internal vacancies board.",
            "Your application for {job}",
            "Hello {first_name}, thank you for applying for {job}. HR has your application and your employee record, so you don't need to send anything else unless they ask. You can follow its progress, or withdraw it, under Vacancies in Ecosys.",
            [F("job", "The job", "Fleet supervisor")], [], true),
        new("recruitment.internal.manager", Recruitment, "Internal application (to the line manager)", "Only where the organisation chose to tell line managers. Never says anything about pay.",
            "{employee} has applied for an internal vacancy",
            "Hello {first_name}, {employee} has applied for the internal vacancy {job}. HR will be in touch if you need to be involved. Please treat this as confidential.",
            [F("employee", "The applicant", "Brian Ochieng"), F("job", "The job", "Fleet supervisor")], ["employee"], true),
        new("recruitment.hiring_manager", Recruitment, "Named hiring manager", "Tells someone they are a vacancy's hiring manager.",
            "You are the hiring manager for {job}",
            "Hello {first_name}, you are the hiring manager for {job} ({reference}). You can follow the candidates, schedule interviews and record feedback under Recruitment in Ecosys.",
            [F("job", "The job", "Fleet supervisor"), F("reference", "Requisition reference", "REQ-0007")], [], true),
        new("recruitment.offer.sent", Recruitment, "Offer sent to the candidate", "Carries the link to the offer, never its figures.",
            "Your offer from {company}",
            "Dear {first_name}, {company} has sent you an offer of employment for the position of {job}. Read the letter and accept or decline it here: {link}\n\nPlease respond by {respond_by}.",
            [F("company", "The company", "Savanna Logistics Ltd"), F("job", "The job", "Fleet supervisor"), Link with { Sample = "https://payroll.ecosys.co.ke/offer/…" }, F("respond_by", "Reply-by date", "15 December 2026")], ["link"], true),
        new("recruitment.offer.accepted", Recruitment, "Offer accepted (to HR)", "To HR when a candidate accepts.",
            "{candidate} accepted the offer",
            "{candidate} accepted the offer for {job} ({reference}), starting {start}. Hire them from Recruitment to create the employee record.",
            [F("candidate", "The candidate", "Faith Wairimu"), F("job", "The job", "Fleet supervisor"), F("reference", "Offer reference", "OL-0012"), F("start", "Start date", "5 January 2027")], [], true),
        new("recruitment.offer.declined", Recruitment, "Offer declined (to HR)", "To HR when a candidate declines.",
            "{candidate} declined the offer",
            "{candidate} declined the offer for {job} ({reference}).{reason_sentence}",
            [F("candidate", "The candidate", "Faith Wairimu"), F("job", "The job", "Fleet supervisor"), F("reference", "Offer reference", "OL-0012"), F("reason_sentence", "Their reason, if given", " Reason given: accepted another offer.")], [], true),

        // ---- Billing: Ecosys to its customers. Amounts here are subscription invoices, never payroll.
        new("billing.trial.ending", Billing, "Trial ending soon", "Three days before a free trial ends.",
            "Your Ecosys Payroll trial ends on {trial_end}",
            "Your free trial ends on {trial_end}. To carry on without interruption, add billing details at {link}. If you do nothing, your account becomes read-only; nothing is deleted.",
            [F("trial_end", "Last day of the trial", "14 December"), Link with { Sample = "https://payroll.ecosys.co.ke/billing" }], []),
        new("billing.trial.extended", Billing, "Trial extended", "Ecosys extended an organisation's free trial.",
            "Your Ecosys Payroll trial now runs to {trial_end}",
            "Your free trial has been extended to {trial_end}. Everything carries on as before. To keep going after that, add billing details at {link}.",
            [F("trial_end", "New last day of the trial", "14 January 2027"), Link with { Sample = "https://payroll.ecosys.co.ke/billing" }], ["trial_end"]),
        new("billing.trial.ended", Billing, "Trial ended", "When a trial ends without billing details.",
            "Your Ecosys Payroll trial has ended",
            "Your free trial has ended. Your data is safe and you can still sign in to view and export it. To keep running payroll, choose a plan and add billing details at {link}.",
            [Link with { Sample = "https://payroll.ecosys.co.ke/billing" }], []),
        new("billing.trial.converted", Billing, "Subscription started", "When a trial becomes a paid subscription.",
            "Your Ecosys Payroll subscription has started",
            "Your free trial has ended and your {plan} subscription is now active. {billing_terms}",
            [F("plan", "The plan", "Growth"), F("billing_terms", "How it is billed", "Your first invoice will be issued on 1 Jan 2027.")], []),
        new("billing.invoice", Billing, "Invoice issued (monthly)", "A month's invoice in arrears.",
            "Ecosys Payroll invoice {invoice}",
            "Invoice {invoice} for {period} is ready: {amount} including VAT, due {due}. View or download it at {link}. {payment_instructions}",
            [F("invoice", "Invoice number", "INV-001042"), F("period", "Period", "1 Nov – 30 Nov 2026"), F("amount", "Total", "KES 30,740.00"), F("due", "Due date", "14 Dec 2026"),
             Link with { Sample = "https://payroll.ecosys.co.ke/billing" }, F("payment_instructions", "How to pay", "M-Pesa Paybill 000000, account INV-001042.")], ["invoice"]),
        new("billing.invoice.term", Billing, "Invoice issued (quarterly or annual)", "A term's base fee, in advance.",
            "Ecosys Payroll invoice {invoice}",
            "Invoice {invoice} for {amount} covers the {plan} base fee for {period}, paid in advance, and is due by {due}. {payment_instructions}",
            [F("invoice", "Invoice number", "INV-001042"), F("amount", "Total", "KES 104,400.00"), F("plan", "The plan", "Growth"), F("period", "Term", "1 Jan 2027 – 31 Mar 2027"), F("due", "Due date", "14 Jan 2027"),
             F("payment_instructions", "How to pay", "M-Pesa Paybill 000000, account INV-001042.")], ["invoice"], OutboxTemplate: "billing.invoice"),
        new("billing.invoice.reminder", Billing, "Invoice due soon", "Before an invoice's due date.",
            "Reminder: invoice {invoice} is due on {due}",
            "Invoice {invoice} ({amount}) is due on {due}. You can pay from {link}. {payment_instructions} If you have already paid, thank you, and please ignore this reminder.",
            [F("invoice", "Invoice number", "INV-001042"), F("amount", "Balance", "KES 30,740.00"), F("due", "Due date", "14 Dec 2026"), Link with { Sample = "https://payroll.ecosys.co.ke/billing" },
             F("payment_instructions", "How to pay", "M-Pesa Paybill 000000.")], ["invoice"]),
        new("billing.past_due", Billing, "Invoice overdue", "The day after the due date.",
            "Invoice {invoice} is overdue",
            "Invoice {invoice} ({amount}) was due on {due}. Please pay by {pay_by} to avoid your account becoming read-only. {payment_instructions}",
            [F("invoice", "Invoice number", "INV-001042"), F("amount", "Balance", "KES 30,740.00"), F("due", "Due date", "14 Dec 2026"), F("pay_by", "Last day of grace", "21 Dec 2026"),
             F("payment_instructions", "How to pay", "M-Pesa Paybill 000000.")], ["invoice"]),
        new("billing.final_notice", Billing, "Final notice", "Before an account becomes read-only.",
            "Final notice: invoice {invoice} is overdue",
            "Invoice {invoice} ({amount}) was due on {due} and is still unpaid. Unless it is paid, your account becomes read-only on {read_only_on}: you can still sign in and export, but not run payroll. You can pay from {link}. {payment_instructions}",
            [F("invoice", "Invoice number", "INV-001042"), F("amount", "Balance", "KES 30,740.00"), F("due", "Due date", "14 Dec 2026"), F("read_only_on", "Read-only from", "21 Dec 2026"),
             Link with { Sample = "https://payroll.ecosys.co.ke/billing" }, F("payment_instructions", "How to pay", "M-Pesa Paybill 000000.")], ["invoice", "read_only_on"]),
        new("billing.suspended", Billing, "Account made read-only", "Unpaid invoice, or suspended by Ecosys.",
            "Your Ecosys Payroll account is read-only",
            "{reason_sentence} You can still sign in and export your data. {next_step}",
            [F("reason_sentence", "Why", "Invoice INV-001042 was due on 14 Dec 2026 and is still unpaid, so your account is now read-only."), F("next_step", "What reopens it", "It reopens as soon as payment is received.")], []),
        new("billing.reinstated", Billing, "Payment recorded, account reopened", "When payment reopens a read-only account.",
            "Thank you, your payment is recorded", "Your payment has been recorded and your Ecosys Payroll account is in good standing.", [], []),
        new("billing.cancelled", Billing, "Subscription ended", "When a subscription ends.",
            "Your Ecosys Payroll subscription has ended",
            "{details} You can still sign in to view and export your records{reopen_sentence}",
            [F("details", "What happened", "Your subscription ended on 31 Dec 2026 as requested."), F("reopen_sentence", "How to reopen", ", and reactivate at any time from https://payroll.ecosys.co.ke/billing.")], []),
        new("billing.cancel_scheduled", Billing, "Subscription will end", "When a cancellation is booked for the end of the paid period.",
            "Your Ecosys Payroll subscription will end",
            "Your subscription will end on {ends_on}: {reason}. Everything works until then; afterwards the account becomes read-only and your records stay available to export.",
            [F("ends_on", "Last day", "31 Dec 2026"), F("reason", "Reason given", "Moving to an in-house system")], []),

        // ---- Ecosys operations
        new("platform.operator.invited", Platform, "Operator invited (to the new operator)", "A platform administrator opened an operator account.",
            "You've been invited to the Ecosys operator console",
            "{by} opened an Ecosys operator account for {email}. Choose your password here: {link}\n\nSign in with organisation code '{organisation_code}'. The link works once, for {days} days; you'll then set up an authenticator app.",
            [By, Email, OrgCode with { Sample = "ecosys-platform" }, Link, F("days", "Days the link lasts", "3")], ["link"]),
        new("platform.operator.password_reset", Platform, "Operator password reset (to the operator)", "A platform administrator reset an operator's password.",
            "Reset your Ecosys operator password",
            "{by} reset the password for your Ecosys operator account {email}, and every session was signed out. Choose a new password here: {link}\n\nThe link works for one hour and only once. If you didn't expect this, tell another platform administrator.",
            [By, Email, Link], ["link", "by"]),
        new("platform.announcement", Platform, "Announcement emailed to administrators", "The announcement's own title and text, in this frame.",
            "{title}", "{message}",
            [F("title", "Announcement title", "Planned maintenance on Saturday"), F("message", "Announcement text", "Ecosys Payroll will be read-only from 22:00 to 23:00 EAT.")], ["message"]),
        new("platform.alert", Platform, "Unusual-activity alert (to operators)", "Warning-level alerts from monitoring.",
            "[{severity}] {title}",
            "{details}\n\nAcknowledge it under System monitoring: {link}",
            [F("severity", "Warning or Critical", "Warning"), F("title", "The alert", "Many failed sign-ins"), F("details", "What was seen", "32 failed sign-ins in 10 minutes at Savanna Logistics Ltd."), Link with { Sample = "https://payroll.ecosys.co.ke/operator/monitoring" }], ["details"]),
        new("support.ticket.new", Platform, "New support ticket (to Ecosys support)", "To the support inbox.",
            "[{ticket}] {priority}: {ticket_subject}",
            "New {priority} ticket from {customer}. Answer it in the operator console under Support tickets.",
            [F("ticket", "Ticket number", "T-001042"), F("priority", "Priority", "High"), F("ticket_subject", "The ticket's subject", "Payslips not sending"), F("customer", "Who raised it", "Amina Wanjiru")], ["ticket"]),
        new("support.ticket.reply", Platform, "Customer replied (to the operator)", "To the assigned operator.",
            "[{ticket}] Customer replied: {ticket_subject}",
            "{customer} replied on {ticket}. Read it in the operator console.",
            [F("ticket", "Ticket number", "T-001042"), F("ticket_subject", "The ticket's subject", "Payslips not sending"), F("customer", "Who replied", "Amina Wanjiru")], ["ticket"]),
        new("support.ticket.answered", Platform, "Ecosys replied (to the customer)", "To whoever raised the ticket.",
            "[{ticket}] Ecosys replied: {ticket_subject}",
            "Ecosys support replied to your ticket {ticket}. Read and answer it in Ecosys Payroll under Help & support.",
            [F("ticket", "Ticket number", "T-001042"), F("ticket_subject", "The ticket's subject", "Payslips not sending")], ["ticket"]),
    ];

    private static readonly Dictionary<string, EmailTemplateDefinition> ByKey = All.ToDictionary(t => t.Key);

    public static EmailTemplateDefinition Get(string key) => ByKey.TryGetValue(key, out var t) ? t : throw new ArgumentException($"No email template '{key}'.");
    public static EmailTemplateDefinition? Find(string key) => ByKey.GetValueOrDefault(key);

    /// <summary>Why a wording can't be saved, or null. Required fields must stay; unknown fields are refused, so a typo can't send "{fist_name}".</summary>
    public static string? Problem(EmailTemplateDefinition t, string subject, string body)
    {
        if (string.IsNullOrWhiteSpace(subject)) return "Enter a subject.";
        if (string.IsNullOrWhiteSpace(body)) return "Enter the message.";
        if (subject.Length > 200) return "Keep the subject under 200 characters.";
        if (body.Length > 10_000) return "Keep the message under 10,000 characters.";
        if (subject.Contains('\n') || subject.Contains('\r')) return "The subject must be one line.";
        var known = t.AllFields.Select(f => f.Name).ToHashSet();
        var used = DocumentMerge.FieldsIn(subject + "\n" + body);
        if (used.FirstOrDefault(f => !known.Contains(f)) is { } unknown) return $"{{{unknown}}} isn't a field this message has.";
        if (t.Required.FirstOrDefault(r => !used.Contains(r)) is { } missing) return $"This message must include {{{missing}}}.";
        return null;
    }

    /// <summary>The sample values, for previews and tests.</summary>
    public static Dictionary<string, string?> Samples(EmailTemplateDefinition t) => t.AllFields.GroupBy(f => f.Name).ToDictionary(g => g.Key, g => (string?)g.Last().Sample);
}

/// <summary>Ecosys's saved wording for a message, over the shipped one. Platform-level.</summary>
public class PlatformEmailTemplate : Entity
{
    public required string Key { get; set; }
    public required string Subject { get; set; }
    public required string Body { get; set; }
}

/// <summary>An organisation's own wording for a message to its people, over Ecosys's. Only for messages it may edit.</summary>
public class TenantEmailTemplate : TenantEntity
{
    public required string Key { get; set; }
    public required string Subject { get; set; }
    public required string Body { get; set; }
}
