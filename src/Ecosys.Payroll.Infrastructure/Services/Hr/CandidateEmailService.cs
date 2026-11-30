using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Ecosys.Payroll.Domain.Common;
using Ecosys.Payroll.Domain.Hr;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Domain.Payroll;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Infrastructure.Services.Hr;

/// <summary>A candidate email ready to send, after any edits.</summary>
public sealed record CandidateEmail(string To, string Subject, string Body);

/// <summary>
/// Interview invitations, "next step" and rejection emails to candidates, worded per legal entity from templates with
/// {placeholders}. An invitation carries a calendar file (.ics) that Outlook and Google Calendar open as a meeting request,
/// and plain "add to calendar" links in case the attachment is stripped; panel members on the employee list get the same
/// invitation. No email ever states pay.
/// </summary>
public sealed partial class CandidateEmailService(PayrollDbContext db, ITenantContext tenant, NotificationService notify, AuditService audit)
{
    public static readonly IReadOnlyDictionary<CandidateEmailKind, (string Subject, string Body)> Defaults = new Dictionary<CandidateEmailKind, (string, string)>
    {
        [CandidateEmailKind.InterviewInvitation] = ("Interview invitation: {JobTitle} at {Company}",
            """
            Dear {FirstName},

            Thank you for applying for the {JobTitle} position at {Company}. We would like to invite you to an interview.

            Date: {InterviewDate}
            Time: {InterviewTime} ({InterviewDuration})
            Where: {InterviewLocation}
            {MeetingLink}

            Please reply to confirm you can attend, or suggest another time if this one doesn't suit you. Bring your national ID and the originals of your academic and professional certificates.

            {CalendarLinks}

            Kind regards,
            {Company} recruitment team
            """),
        [CandidateEmailKind.Progression] = ("Your application for {JobTitle} at {Company}",
            """
            Dear {FirstName},

            Thank you for your interest in the {JobTitle} position at {Company}. We are pleased to tell you that your application has progressed to the next stage of our selection process ({Stage}).

            We will be in touch shortly with the details of what happens next.

            Kind regards,
            {Company} recruitment team
            """),
        [CandidateEmailKind.Rejection] = ("Your application for {JobTitle} at {Company}",
            """
            Dear {FirstName},

            Thank you for your interest in the {JobTitle} position at {Company} and for the time you put into your application.

            After careful consideration, we have decided not to take your application further on this occasion. This was not an easy decision, as we received applications from many strong candidates.

            We wish you every success in your search{RetentionNote}

            Kind regards,
            {Company} recruitment team
            """),
    };

    /// <summary>Placeholders a template may use.</summary>
    public static readonly string[] Placeholders =
        ["FirstName", "LastName", "JobTitle", "Company", "Reference", "Stage", "InterviewDate", "InterviewTime", "InterviewDuration", "InterviewLocation", "MeetingLink", "CalendarLinks", "RetentionNote"];

    [GeneratedRegex(@"\{(\w+)\}")]
    private static partial Regex PlaceholderPattern();

    public async Task<List<CandidateEmailTemplate>> TemplatesAsync(Guid legalEntityId, CancellationToken ct)
    {
        tenant.RequireLegalEntity(legalEntityId);
        var saved = await db.CandidateEmailTemplates.Where(t => t.LegalEntityId == legalEntityId).ToListAsync(ct);
        return Enum.GetValues<CandidateEmailKind>().Select(k => saved.FirstOrDefault(t => t.Kind == k)
            ?? new CandidateEmailTemplate { LegalEntityId = legalEntityId, Kind = k, Subject = Defaults[k].Subject, Body = Defaults[k].Body }).ToList();
    }

    public async Task<CandidateEmailTemplate> SaveTemplateAsync(Guid legalEntityId, CandidateEmailKind kind, string subject, string body, CancellationToken ct)
    {
        tenant.Require(Permissions.HrRecruitment); tenant.RequireLegalEntity(legalEntityId);
        subject = (subject ?? "").Trim(); body = (body ?? "").Trim();
        if (subject.Length is 0 or > 200) throw new DomainException("Give the email a subject (up to 200 characters).", "VALIDATION");
        if (body.Length is 0 or > 8000) throw new DomainException("Write the email (up to 8,000 characters).", "VALIDATION");
        var unknown = PlaceholderPattern().Matches(subject + body).Select(m => m.Groups[1].Value).Where(p => !Placeholders.Contains(p)).Distinct().ToList();
        if (unknown.Count > 0) throw new DomainException($"Unknown placeholder(s): {string.Join(", ", unknown.Select(u => "{" + u + "}"))}. Use: {string.Join(" ", Placeholders.Select(p => "{" + p + "}"))}.", "VALIDATION");
        var t = await db.CandidateEmailTemplates.FirstOrDefaultAsync(x => x.LegalEntityId == legalEntityId && x.Kind == kind, ct);
        if (t is null) db.CandidateEmailTemplates.Add(t = new CandidateEmailTemplate { LegalEntityId = legalEntityId, Kind = kind, Subject = subject, Body = body });
        else { t.Subject = subject; t.Body = body; }
        audit.Record("recruitment.email_template.saved", nameof(CandidateEmailTemplate), t.Id, new { kind }, legalEntityId);
        await db.SaveChangesAsync(ct);
        return t;
    }

    /// <summary>The email as the template words it, for HR to read and edit before sending.</summary>
    public async Task<CandidateEmail> DraftAsync(JobApplication app, CandidateEmailKind kind, Guid? interviewId, CancellationToken ct)
    {
        var (req, company) = await ContextAsync(app, ct);
        var interview = kind == CandidateEmailKind.InterviewInvitation ? FindInterview(app, interviewId) : null;
        var template = (await TemplatesAsync(app.LegalEntityId, ct)).First(t => t.Kind == kind);
        var values = Values(app, req, company, interview);
        return new CandidateEmail(app.Email, Fill(template.Subject, values), Fill(template.Body, values));
    }

    /// <summary>Queues the (possibly edited) email to the candidate; an invitation also goes to the panel with the calendar file.</summary>
    public async Task SendAsync(JobApplication app, CandidateEmailKind kind, Guid? interviewId, string subject, string body, CancellationToken ct)
    {
        subject = (subject ?? "").Trim(); body = (body ?? "").Trim();
        if (subject.Length == 0 || body.Length == 0) throw new DomainException("The email needs a subject and a message.", "VALIDATION");
        if (body.Length > 10000) throw new DomainException("Keep the email under 10,000 characters.", "VALIDATION");
        if (kind == CandidateEmailKind.Rejection && app.Stage != ApplicationStage.Rejected) throw new InvalidStateException("Reject the application before sending a rejection email.");
        var (req, company) = await ContextAsync(app, ct);
        var template = $"recruitment.candidate.{kind.ToString().ToLowerInvariant()}";
        if (kind == CandidateEmailKind.InterviewInvitation)
        {
            var interview = FindInterview(app, interviewId);
            var organiser = await db.LegalEntities.Where(e => e.Id == app.LegalEntityId).Select(e => e.Email).FirstOrDefaultAsync(ct);
            var panel = await db.Employees.Where(e => interview.PanelEmployeeIds.Contains(e.Id)).Select(e => new { e.Email, e.FirstName, e.LastName }).ToListAsync(ct);
            var attendees = panel.Where(p => !string.IsNullOrWhiteSpace(p.Email)).Select(p => (p.Email!, $"{p.FirstName} {p.LastName}")).Prepend((app.Email, $"{app.FirstName} {app.LastName}")).ToList();
            var ics = Calendar.Invitation(interview, $"Interview: {req.Title} at {company}", $"Interview for {req.Title} ({req.Reference}).", organiser, company, attendees);
            Queue(app.Email, app.FirstName, template, subject, body, app.Id, ics);
            var panelBody = $"You are on the interview panel for {app.FirstName} {app.LastName}, applying for {req.Title} ({req.Reference}).\n\n" +
                            $"When: {Values(app, req, company, interview)["InterviewDate"]} at {Values(app, req, company, interview)["InterviewTime"]} ({interview.DurationMinutes} minutes)\n" +
                            $"Where: {interview.Location ?? "to be confirmed"}{(interview.MeetingLink is { } l ? $"\nJoin: {l}" : "")}\n\n" +
                            "The CV and the place to record your feedback are under Recruitment in Ecosys.";
            foreach (var p in panel.Where(p => !string.IsNullOrWhiteSpace(p.Email)))
                Queue(p.Email!, p.FirstName, "recruitment.panel.invitation", $"Interview panel: {app.FirstName} {app.LastName} for {req.Title}", panelBody, app.Id, ics);
            interview.InvitedAt = DateTimeOffset.UtcNow;
            app.Interviews = [.. app.Interviews]; // a new list, so the JSON column is saved
        }
        else Queue(app.Email, app.FirstName, template, subject, body, app.Id, null);
        audit.Record("recruitment.candidate.emailed", nameof(JobApplication), app.Id, new { kind, interviewId }, app.LegalEntityId);
        await db.SaveChangesAsync(ct);
    }

    private void Queue(string to, string name, string template, string subject, string body, Guid applicationId, string? ics)
    {
        var m = notify.Enqueue(NotificationChannel.Email, to, name, template, subject, body, nameof(JobApplication), applicationId);
        if (ics is null || m is null) return;
        m.AttachmentName = "interview.ics"; m.AttachmentContentType = "text/calendar; method=REQUEST; charset=utf-8"; m.AttachmentContent = ics;
    }

    private async Task<(JobRequisition Req, string Company)> ContextAsync(JobApplication app, CancellationToken ct)
    {
        var req = await db.JobRequisitions.FirstAsync(r => r.Id == app.JobRequisitionId, ct);
        var company = await db.LegalEntities.Where(e => e.Id == app.LegalEntityId).Select(e => e.Name).FirstAsync(ct);
        return (req, company);
    }

    private static InterviewRecord FindInterview(JobApplication app, Guid? id) =>
        (id is { } i ? app.Interviews.FirstOrDefault(x => x.Id == i) : app.Interviews.Where(x => x.ScheduledAt > DateTimeOffset.UtcNow).OrderBy(x => x.ScheduledAt).FirstOrDefault())
        ?? throw new DomainException("Schedule the interview first.", "VALIDATION");

    private static Dictionary<string, string> Values(JobApplication app, JobRequisition req, string company, InterviewRecord? iv)
    {
        var local = iv is null ? (DateTimeOffset?)null : BusinessClock.ToLocal(iv.ScheduledAt);
        var en = CultureInfo.GetCultureInfo("en-GB");
        return new()
        {
            ["FirstName"] = app.FirstName, ["LastName"] = app.LastName, ["JobTitle"] = req.Title, ["Company"] = company, ["Reference"] = req.Reference,
            ["Stage"] = app.Stage switch { ApplicationStage.Screening => "screening", ApplicationStage.Interview => "interviews", ApplicationStage.Offer => "offer", _ => app.Stage.ToString().ToLowerInvariant() },
            ["InterviewDate"] = local?.ToString("dddd d MMMM yyyy", en) ?? "",
            ["InterviewTime"] = local is { } t ? $"{t.ToString("HH:mm", en)} {BusinessClock.Abbreviation}" : "",
            ["InterviewDuration"] = iv is null ? "" : iv.DurationMinutes % 60 == 0 ? $"{iv.DurationMinutes / 60} hour{(iv.DurationMinutes == 60 ? "" : "s")}" : $"{iv.DurationMinutes} minutes",
            ["InterviewLocation"] = iv?.Location is { Length: > 0 } where ? where : iv?.MeetingLink is not null ? "Online" : "to be confirmed",
            ["MeetingLink"] = iv?.MeetingLink is { Length: > 0 } link ? $"Join online: {link}" : "",
            ["CalendarLinks"] = iv is null ? "" : $"Add it to your calendar:\nGoogle Calendar: {Calendar.GoogleLink(iv, $"Interview: {req.Title} at {company}")}\nOutlook: {Calendar.OutlookLink(iv, $"Interview: {req.Title} at {company}")}",
            ["RetentionNote"] = app.ConsentToRetain ? ". With your consent we will keep your details on file and may contact you about future vacancies." : ".",
        };
    }

    /// <summary>Fills {placeholders}, then drops lines a blank placeholder left empty (no stray "Join online:" lines).</summary>
    public static string Fill(string text, IReadOnlyDictionary<string, string> values)
    {
        var filled = PlaceholderPattern().Replace(text, m => values.TryGetValue(m.Groups[1].Value, out var v) ? v : m.Value);
        return Regex.Replace(filled, @"\n[ \t]*\n([ \t]*\n)+", "\n\n").Trim();
    }

    /// <summary>iCalendar (RFC 5545) invitations and calendar deep links.</summary>
    public static class Calendar
    {
        private static string Utc(DateTimeOffset t) => t.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

        /// <summary>Escapes TEXT values (RFC 5545 section 3.3.11).</summary>
        private static string Text(string s) => s.Replace("\\", "\\\\").Replace(";", "\\;").Replace(",", "\\,").Replace("\r\n", "\\n").Replace("\n", "\\n");

        /// <summary>Lines longer than 75 octets are folded (RFC 5545 section 3.1).</summary>
        private static void Line(StringBuilder sb, string line)
        {
            var bytes = Encoding.UTF8.GetBytes(line);
            if (bytes.Length <= 75) { sb.Append(line).Append("\r\n"); return; }
            var current = new StringBuilder(); var size = 0; var first = true;
            foreach (var r in line.EnumerateRunes())
            {
                var n = r.Utf8SequenceLength;
                if (size + n > (first ? 75 : 74)) { sb.Append(first ? "" : " ").Append(current).Append("\r\n"); current.Clear(); size = 0; first = false; }
                current.Append(r.ToString()); size += n;
            }
            sb.Append(first ? "" : " ").Append(current).Append("\r\n");
        }

        public static string Invitation(InterviewRecord iv, string summary, string description, string? organiserEmail, string organiserName, IEnumerable<(string Email, string Name)> attendees)
        {
            var sb = new StringBuilder();
            Line(sb, "BEGIN:VCALENDAR"); Line(sb, "VERSION:2.0"); Line(sb, "PRODID:-//Ecosys//Payroll Recruitment//EN"); Line(sb, "METHOD:REQUEST");
            Line(sb, "BEGIN:VEVENT");
            Line(sb, $"UID:{iv.Id}@ecosys-recruitment");
            Line(sb, $"DTSTAMP:{Utc(DateTimeOffset.UtcNow)}");
            Line(sb, $"DTSTART:{Utc(iv.ScheduledAt)}");
            Line(sb, $"DTEND:{Utc(iv.ScheduledAt.AddMinutes(iv.DurationMinutes))}");
            Line(sb, $"SUMMARY:{Text(summary)}");
            Line(sb, $"DESCRIPTION:{Text(description + (iv.MeetingLink is { } l ? $"\nJoin online: {l}" : ""))}");
            if (iv.Location is { Length: > 0 } where) Line(sb, $"LOCATION:{Text(where)}");
            else if (iv.MeetingLink is { } link) Line(sb, $"LOCATION:{Text(link)}");
            if (!string.IsNullOrWhiteSpace(organiserEmail)) Line(sb, $"ORGANIZER;CN=\"{organiserName.Replace("\"", "'")}\":mailto:{organiserEmail}");
            foreach (var (email, name) in attendees)
                Line(sb, $"ATTENDEE;CN=\"{name.Replace("\"", "'")}\";ROLE=REQ-PARTICIPANT;PARTSTAT=NEEDS-ACTION;RSVP=TRUE:mailto:{email}");
            Line(sb, "STATUS:CONFIRMED"); Line(sb, "SEQUENCE:0");
            Line(sb, "BEGIN:VALARM"); Line(sb, "TRIGGER:-PT30M"); Line(sb, "ACTION:DISPLAY"); Line(sb, $"DESCRIPTION:{Text(summary)}"); Line(sb, "END:VALARM");
            Line(sb, "END:VEVENT"); Line(sb, "END:VCALENDAR");
            return sb.ToString();
        }

        public static string GoogleLink(InterviewRecord iv, string title) =>
            "https://calendar.google.com/calendar/render?action=TEMPLATE" +
            $"&text={Uri.EscapeDataString(title)}&dates={Utc(iv.ScheduledAt)}/{Utc(iv.ScheduledAt.AddMinutes(iv.DurationMinutes))}" +
            $"&location={Uri.EscapeDataString(iv.Location ?? iv.MeetingLink ?? "")}" + (iv.MeetingLink is { } l ? $"&details={Uri.EscapeDataString("Join online: " + l)}" : "");

        public static string OutlookLink(InterviewRecord iv, string title) =>
            "https://outlook.office.com/calendar/0/deeplink/compose?path=%2Fcalendar%2Faction%2Fcompose&rru=addevent" +
            $"&subject={Uri.EscapeDataString(title)}&startdt={Uri.EscapeDataString(iv.ScheduledAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture))}" +
            $"&enddt={Uri.EscapeDataString(iv.ScheduledAt.AddMinutes(iv.DurationMinutes).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture))}" +
            $"&location={Uri.EscapeDataString(iv.Location ?? iv.MeetingLink ?? "")}" + (iv.MeetingLink is { } l ? $"&body={Uri.EscapeDataString("Join online: " + l)}" : "");
    }
}
