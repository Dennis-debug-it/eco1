using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Tests.Integration;

/// <summary>Hiring managers, interview panels, candidate email templates and calendar invitations.</summary>
[Collection(PayrollApiCollection.Name)]
[Trait("Category", "Integration")]
public class RecruitmentTests(PayrollApiFixture app)
{
    private const string B = "/api/payroll";

    private async Task<Guid> EmployeeIdAsync(string number) =>
        await app.WithDbAsync(null, db => db.Employees.Where(e => e.EmployeeNumber == number).Select(e => e.Id).FirstAsync());

    /// <summary>An approved requisition managed by Otieno (SL002, approver@), with one candidate who has a CV.</summary>
    private async Task<(Guid Req, Guid App)> OpenRequisitionAsync(string title)
    {
        var hr = await app.LoginAsync("hr@demo.ecosys");
        var le = (await hr.GetJson($"{B}/organisation/legal-entities"))[0]!["id"].Id();
        var req = await hr.PostJson($"{B}/recruitment/requisitions", new { legalEntityId = le, title, openings = 1, salaryMin = 80_000, salaryMax = 95_000, employmentType = "Permanent", hiringManagerEmployeeId = await EmployeeIdAsync("SL002") }, HttpStatusCode.Created);
        await (await app.LoginAsync("admin@demo.ecosys")).PostJson($"{B}/recruitment/requisitions/{req["id"].Id()}/approve");
        var form = new MultipartFormDataContent { { new StringContent("Achieng"), "firstName" }, { new StringContent("Otieno"), "lastName" }, { new StringContent($"achieng.{Guid.NewGuid():N}@candidate.example"), "email" }, { new StringContent("true"), "consent" } };
        form.Add(new ByteArrayContent("%PDF-1.4\n%cv\n"u8.ToArray()), "cv", "cv.pdf");
        var appId = (await (await hr.PostAsync($"{B}/recruitment/requisitions/{req["id"].Id()}/applications", form)).Json(HttpStatusCode.Created))["id"].Id();
        return (req["id"].Id(), appId);
    }

    [Fact]
    public async Task Hiring_manager_runs_their_own_pipeline_without_seeing_pay()
    {
        var (req, application) = await OpenRequisitionAsync("Logistics Planner");
        var manager = await app.LoginAsync("approver@demo.ecosys");   // Otieno, the hiring manager
        var brian = await app.LoginAsync("brian.mwangi@demo.ecosys"); // not involved

        Assert.Contains((await manager.GetJson($"{B}/recruitment/hiring"))["requisitions"]!.AsArray(), r => r!["id"].Id() == req);
        Assert.True((await manager.GetJson($"{B}/hr/me"))["hiring"]!.GetValue<int>() >= 1);
        var apps = (await manager.GetJson($"{B}/recruitment/requisitions/{req}/applications")).AsArray();
        Assert.Single(apps);
        Assert.Equal(HttpStatusCode.Forbidden, (await brian.GetAsync($"{B}/recruitment/requisitions/{req}/applications")).StatusCode);

        // Schedule with Brian on the panel; HR only makes offers.
        var scheduled = await manager.PostJson($"{B}/recruitment/applications/{application}/interviews",
            new { scheduledAt = DateTimeOffset.UtcNow.AddDays(3), durationMinutes = 45, location = "Head office, Mombasa Road", panelEmployeeIds = new[] { await EmployeeIdAsync("SL006") } });
        Assert.Equal("Interview", scheduled["stage"].Str());
        var interview = scheduled["interviews"]![0]!;
        Assert.Contains("Brian Mwangi", interview["panel"]!.AsArray().Select(p => p.Str()));
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.PostAsJsonAsync($"{B}/recruitment/applications/{application}/stage", new { stage = "Offer" })).StatusCode);

        // The panellist sees the candidate, opens the CV and records feedback.
        var mine = (await brian.GetJson($"{B}/recruitment/hiring"))["interviews"]!.AsArray();
        var entry = mine.First(i => i!["applicationId"].Id() == application)!;
        Assert.Equal(HttpStatusCode.OK, (await brian.GetAsync($"{B}/files/{entry["cvFileId"].Id()}?view=true")).StatusCode);
        var scored = await brian.PostJson($"{B}/recruitment/applications/{application}/interviews/{interview["id"].Id()}/feedback", new { score = 4, recommendation = "Proceed to offer", notes = "Strong on route planning." });
        Assert.Equal(4, scored["interviews"]![0]!["score"]!.GetValue<int>());

        // HR settles the terms; HR staff without salary.read don't get the offered figure from the pipeline.
        var admin = await app.LoginAsync("admin@demo.ecosys");
        await admin.PostJson($"{B}/recruitment/applications/{application}/offer", new { basic = 90_000, startDate = "2027-01-04", status = "Draft" });
        var hr = await app.LoginAsync("hr@demo.ecosys");
        Assert.Null((await hr.GetJson($"{B}/recruitment/requisitions/{req}/applications"))[0]!["offerBasic"]);
    }

    [Fact]
    public async Task Department_manager_is_the_default_hiring_manager()
    {
        var hr = await app.LoginAsync("hr@demo.ecosys");
        var le = (await hr.GetJson($"{B}/organisation/legal-entities"))[0]!["id"].Id();
        var manager = await EmployeeIdAsync("SL004");
        var dept = (await (await app.LoginAsync("admin@demo.ecosys")).PostJson($"{B}/organisation/departments", new { legalEntityId = le, code = "WHS", name = "Warehousing", managerEmployeeId = manager, isActive = true }, HttpStatusCode.Created))["id"].Id();
        var req = await hr.PostJson($"{B}/recruitment/requisitions", new { legalEntityId = le, title = "Warehouse Supervisor", openings = 1, employmentType = "Permanent", departmentId = dept }, HttpStatusCode.Created);
        Assert.Equal(manager, req["hiringManagerEmployeeId"].Id());
        Assert.True(await app.WithDbAsync(null, db => db.NotificationMessages.AnyAsync(m => m.Template == "recruitment.hiring_manager" && m.EntityId == req["id"].Id())));
    }

    [Fact]
    public async Task Interview_invitation_carries_a_calendar_file_for_candidate_and_panel()
    {
        var (_, application) = await OpenRequisitionAsync("Fleet Analyst");
        var hr = await app.LoginAsync("hr@demo.ecosys");
        var at = new DateTimeOffset(2027, 2, 10, 7, 0, 0, TimeSpan.Zero); // 10:00 in Nairobi
        var scheduled = await hr.PostJson($"{B}/recruitment/applications/{application}/interviews",
            new { scheduledAt = at, durationMinutes = 60, meetingLink = "https://teams.microsoft.com/l/meetup-join/abc", panelEmployeeIds = new[] { await EmployeeIdAsync("SL006") } });
        var interviewId = scheduled["interviews"]![0]!["id"].Id();

        var draft = await hr.PostJson($"{B}/recruitment/applications/{application}/email/draft", new { kind = "InterviewInvitation", interviewId });
        Assert.Contains("Wednesday 10 February 2027", draft["body"].Str());
        Assert.Contains("10:00 EAT", draft["body"].Str());
        Assert.Contains("https://teams.microsoft.com/l/meetup-join/abc", draft["body"].Str());
        Assert.Contains("calendar.google.com", draft["body"].Str());
        Assert.Contains("outlook.office.com", draft["body"].Str());
        Assert.DoesNotContain("{", draft["subject"].Str() + draft["body"].Str());

        await hr.PostJson($"{B}/recruitment/applications/{application}/email", new { kind = "InterviewInvitation", interviewId, subject = draft["subject"].Str(), body = draft["body"].Str() + "\n\nParking is available at the back." });
        var sent = await app.WithDbAsync(null, db => db.NotificationMessages.Where(m => m.EntityId == application && m.AttachmentName == "interview.ics").ToListAsync());
        Assert.Equal(2, sent.Count); // candidate and Brian
        Assert.Contains(sent, m => m.Template == "recruitment.candidate.interviewinvitation" && m.Body.EndsWith("Parking is available at the back."));
        var ics = sent[0].AttachmentContent!;
        Assert.Contains("METHOD:REQUEST", ics);
        Assert.Contains("DTSTART:20270210T070000Z", ics);
        Assert.Contains("DTEND:20270210T080000Z", ics);
        Assert.Contains($"UID:{interviewId}@ecosys-recruitment", ics);
        Assert.All(ics.Split("\r\n"), l => Assert.True(System.Text.Encoding.UTF8.GetByteCount(l) <= 75, l));
        Assert.NotNull((await hr.GetJson($"{B}/recruitment/requisitions/{scheduled["jobRequisitionId"].Id()}/applications"))[0]!["interviews"]![0]!["invitedAt"]);
    }

    [Fact]
    public async Task Rescheduling_updates_the_same_calendar_entry_and_cancelling_removes_it()
    {
        var (_, application) = await OpenRequisitionAsync("Route Planner");
        var hr = await app.LoginAsync("hr@demo.ecosys");
        var (brian, other) = (await EmployeeIdAsync("SL006"), await EmployeeIdAsync("SL007"));
        var emails = await app.WithDbAsync(null, db => db.Employees.Where(e => e.Id == brian || e.Id == other).ToDictionaryAsync(e => e.Id, e => e.Email!));
        var at = new DateTimeOffset(2027, 3, 3, 7, 0, 0, TimeSpan.Zero);
        var interviewId = (await hr.PostJson($"{B}/recruitment/applications/{application}/interviews", new { scheduledAt = at, durationMinutes = 60, location = "Head office", panelEmployeeIds = new[] { brian } }))["interviews"]![0]!["id"].Id();
        var draft = await hr.PostJson($"{B}/recruitment/applications/{application}/email/draft", new { kind = "InterviewInvitation", interviewId });
        await hr.PostJson($"{B}/recruitment/applications/{application}/email", new { kind = "InterviewInvitation", interviewId, subject = draft["subject"].Str(), body = draft["body"].Str() });
        Task<List<Domain.Payroll.NotificationMessage>> Mail(string template) => app.WithDbAsync(null, db => db.NotificationMessages.Where(m => m.EntityId == application && m.Template == template).ToListAsync());

        // Moved a day later, Brian swapped for a colleague.
        await hr.PutJson($"{B}/recruitment/applications/{application}/interviews/{interviewId}",
            new { scheduledAt = at.AddDays(1), durationMinutes = 90, location = "Head office", panelEmployeeIds = new[] { other }, note = "Sorry for the change: the panel had a clash." });
        var toCandidate = Assert.Single(await Mail("recruitment.candidate.interviewchanged"));
        Assert.Contains("Thursday 4 March 2027", toCandidate.Body);
        Assert.Contains("Sorry for the change", toCandidate.Body);
        var update = toCandidate.AttachmentContent!;
        Assert.Contains("METHOD:REQUEST", update);
        Assert.Contains($"UID:{interviewId}@ecosys-recruitment", update); // the same entry, moved
        Assert.Contains("SEQUENCE:1", update);
        Assert.Contains("DTSTART:20270304T070000Z", update);
        Assert.Contains("DTEND:20270304T083000Z", update);
        Assert.Equal(emails[other], Assert.Single(await Mail("recruitment.panel.update")).Recipient);
        var dropped = Assert.Single(await Mail("recruitment.panel.cancelled"));
        Assert.Equal(emails[brian], dropped.Recipient);
        Assert.Contains("METHOD:CANCEL", dropped.AttachmentContent);
        Assert.Contains("method=CANCEL", dropped.AttachmentContentType);

        // Saving without a change tells nobody anything.
        var count = await app.WithDbAsync(null, db => db.NotificationMessages.CountAsync(m => m.EntityId == application));
        await hr.PutJson($"{B}/recruitment/applications/{application}/interviews/{interviewId}", new { scheduledAt = at.AddDays(1), durationMinutes = 90, location = "Head office", panelEmployeeIds = new[] { other } });
        Assert.Equal(count, await app.WithDbAsync(null, db => db.NotificationMessages.CountAsync(m => m.EntityId == application)));
        Assert.Equal(HttpStatusCode.BadRequest, (await hr.PostAsJsonAsync($"{B}/recruitment/applications/{application}/email", new { kind = "InterviewChanged", interviewId, subject = "x", body = "y" }, PayrollApiFixture.Json)).StatusCode);

        // Cancelled: removed from every calendar; the internal reason stays internal.
        Assert.Equal(HttpStatusCode.BadRequest, (await hr.PostAsJsonAsync($"{B}/recruitment/applications/{application}/interviews/{interviewId}/cancel", new { reason = "" }, PayrollApiFixture.Json)).StatusCode);
        var view = await hr.PostJson($"{B}/recruitment/applications/{application}/interviews/{interviewId}/cancel", new { reason = "Role put on hold by finance", note = "We will be in touch soon." });
        Assert.NotNull(view["interviews"]![0]!["cancelledAt"]);
        var cancelled = Assert.Single(await Mail("recruitment.candidate.interviewcancelled"));
        Assert.Contains("We will be in touch soon.", cancelled.Body);
        Assert.DoesNotContain("finance", cancelled.Body);
        Assert.Contains("METHOD:CANCEL", cancelled.AttachmentContent);
        Assert.Contains("STATUS:CANCELLED", cancelled.AttachmentContent);
        Assert.Contains("SEQUENCE:2", cancelled.AttachmentContent);
        Assert.Contains(await Mail("recruitment.panel.cancelled"), m => m.Recipient == emails[other]);

        Assert.Equal(HttpStatusCode.Conflict, (await hr.PostAsJsonAsync($"{B}/recruitment/applications/{application}/interviews/{interviewId}/feedback", new { score = 4 }, PayrollApiFixture.Json)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await hr.PutAsJsonAsync($"{B}/recruitment/applications/{application}/interviews/{interviewId}", new { scheduledAt = at.AddDays(2) }, PayrollApiFixture.Json)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await hr.PostAsJsonAsync($"{B}/recruitment/applications/{application}/interviews/{interviewId}/cancel", new { reason = "again" }, PayrollApiFixture.Json)).StatusCode);

        // An interview nobody was invited to changes quietly.
        var second = (await hr.PostJson($"{B}/recruitment/applications/{application}/interviews", new { scheduledAt = at.AddDays(7), panelEmployeeIds = new[] { brian } }))["interviews"]!.AsArray().Last()!["id"].Id();
        var before = await app.WithDbAsync(null, db => db.NotificationMessages.CountAsync(m => m.EntityId == application));
        await hr.PutJson($"{B}/recruitment/applications/{application}/interviews/{second}", new { scheduledAt = at.AddDays(8), panelEmployeeIds = new[] { brian } });
        Assert.Equal(before, await app.WithDbAsync(null, db => db.NotificationMessages.CountAsync(m => m.EntityId == application)));
    }

    [Fact]
    public async Task Templates_are_worded_per_company_and_rejections_follow_a_decision()
    {
        var (_, application) = await OpenRequisitionAsync("Customs Clerk");
        var hr = await app.LoginAsync("hr@demo.ecosys");
        var le = (await hr.GetJson($"{B}/organisation/legal-entities"))[0]!["id"].Id();

        var bad = await hr.PutAsJsonAsync($"{B}/recruitment/email-templates/Rejection?legalEntityId={le}", new { subject = "Update", body = "Dear {FirstName}, your salary is {Salary}." });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        await hr.PutJson($"{B}/recruitment/email-templates/Rejection?legalEntityId={le}", new { subject = "{JobTitle}: your application", body = "Dear {FirstName},\n\nThank you for applying to {Company}. We will not be progressing your application{RetentionNote}" });
        var templates = (await hr.GetJson($"{B}/recruitment/email-templates?legalEntityId={le}"))["templates"]!.AsArray();
        Assert.Equal(5, templates.Count); // invitation, next step, rejection, interview changed, interview cancelled

        // A rejection email only after the decision is recorded.
        var early = await hr.PostAsJsonAsync($"{B}/recruitment/applications/{application}/email", new { kind = "Rejection", subject = "x", body = "y" });
        Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);
        await hr.PostJson($"{B}/recruitment/applications/{application}/stage", new { stage = "Rejected", reason = "Another candidate had customs licensing." });
        var draft = await hr.PostJson($"{B}/recruitment/applications/{application}/email/draft", new { kind = "Rejection" });
        Assert.Equal("Customs Clerk: your application", draft["subject"].Str());
        Assert.Contains("future vacancies", draft["body"].Str()); // the candidate consented to be kept on file
        Assert.DoesNotContain("licensing", draft["body"].Str()); // the internal reason stays internal
        await hr.PostJson($"{B}/recruitment/applications/{application}/email", new { kind = "Rejection", subject = draft["subject"].Str(), body = draft["body"].Str() });
        Assert.True(await app.WithDbAsync(null, db => db.PayrollAuditLogs.AnyAsync(a => a.Action == "recruitment.candidate.emailed" && a.EntityId == application)));
    }

    [Fact]
    public async Task Candidates_replies_go_to_hr_not_a_no_reply_sender()
    {
        var (_, application) = await OpenRequisitionAsync("Stores Clerk");
        var hr = await app.LoginAsync("hr@demo.ecosys");
        async Task<string?> SendAsync()
        {
            var draft = await hr.PostJson($"{B}/recruitment/applications/{application}/email/draft", new { kind = "Progression" });
            await hr.PostJson($"{B}/recruitment/applications/{application}/email", new { kind = "Progression", subject = draft["subject"].Str(), body = draft["body"].Str() });
            return await app.WithDbAsync(null, db => db.NotificationMessages.Where(m => m.EntityId == application && m.Template == "recruitment.candidate.progression")
                .OrderByDescending(m => m.CreatedAt).Select(m => m.ReplyTo).FirstAsync());
        }
        // The person in HR who sent it...
        Assert.Equal("hr@demo.ecosys", await SendAsync());

        // ...or the organisation's shared reply-to, when it has one.
        var tenantId = await app.WithDbAsync(null, db => db.Tenants.Where(t => t.Slug == "demo").Select(t => t.Id).FirstAsync());
        var existing = await app.WithDbAsync(null, db => db.TenantEmailSettings.FirstOrDefaultAsync(s => s.TenantId == tenantId));
        var before = existing?.ReplyTo;
        await app.WithDbAsync(null, async db =>
        {
            var s = await db.TenantEmailSettings.FirstOrDefaultAsync(x => x.TenantId == tenantId);
            if (s is null) db.TenantEmailSettings.Add(s = new Domain.Organisation.TenantEmailSettings { TenantId = tenantId });
            s.ReplyTo = "careers@savanna.example";
            return await db.SaveChangesAsync();
        });
        try { Assert.Equal("careers@savanna.example", await SendAsync()); }
        finally
        {
            await app.WithDbAsync(null, async db =>
            {
                var s = await db.TenantEmailSettings.FirstAsync(x => x.TenantId == tenantId);
                if (existing is null) db.TenantEmailSettings.Remove(s); else s.ReplyTo = before;
                return await db.SaveChangesAsync();
            });
        }
    }
}
