using Ecosys.Payroll.Domain.Common;
using Ecosys.Payroll.Domain.Compliance;
using Ecosys.Payroll.Engine.Rules;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Domain.Payroll;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Security;
using Ecosys.Payroll.Infrastructure.Services.Hr;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Ecosys.Payroll.Infrastructure.Services;

public sealed record RuleVerificationStatus(Guid RuleVersionId, string RuleCode, string Name, int Version, DateOnly EffectiveFrom, DateOnly? EffectiveTo, bool Platform,
    StatutoryRuleVerification? Verification);

/// <summary>
/// The statutory sign-off gate (PAY-03). The README's rule that a qualified person checks every statutory parameter before
/// live use is enforced here: each organisation records, per approved rule version, who verified it, in what capacity,
/// against which source and with what evidence; approving a payroll run that used an unverified version is refused while
/// <c>Payroll:RequireStatutoryVerification</c> is on (the default in production, off on development and demo servers).
/// </summary>
public sealed class StatutoryVerificationService(PayrollDbContext db, ITenantContext tenant, AuditService audit, FileStore files, IConfiguration config, IHostEnvironment env)
{
    public bool Enforced => config.GetValue<bool?>("Payroll:RequireStatutoryVerification")
                            ?? !(env.IsDevelopment() || env.IsEnvironment("Testing") || config.GetValue("Payroll:AllowDemoData", false));

    /// <summary>Approved rule versions visible to the organisation, with their verification.</summary>
    public async Task<List<RuleVerificationStatus>> ListAsync(CancellationToken ct = default)
    {
        var rules = await db.StatutoryRuleVersions.Where(r => r.ApprovalStatus == RuleApprovalStatus.Approved).OrderBy(r => r.RuleCode).ThenBy(r => r.Version).ToListAsync(ct);
        var verified = (await db.StatutoryRuleVerifications.ToListAsync(ct)).ToDictionary(v => v.StatutoryRuleVersionId);
        return rules.Select(r => new RuleVerificationStatus(r.Id, r.RuleCode, r.Name, r.Version, r.EffectiveFrom, r.EffectiveTo, r.TenantId is null, verified.GetValueOrDefault(r.Id))).ToList();
    }

    public async Task<StatutoryRuleVerification> VerifyAsync(Guid ruleVersionId, string capacity, string source, string? note, string? evidenceName, byte[]? evidence, CancellationToken ct = default)
    {
        tenant.Require(Permissions.StatutoryApprove);
        var me = tenant.RequireUser();
        var rule = await db.StatutoryRuleVersions.FirstOrDefaultAsync(r => r.Id == ruleVersionId, ct) ?? throw new NotFoundException("StatutoryRuleVersion", ruleVersionId);
        if (rule.ApprovalStatus != RuleApprovalStatus.Approved) throw new InvalidStateException("Only an approved rule version can be verified.");
        if (rule.ApprovedBy == me || rule.CreatedBy == me) throw new ForbiddenException("Someone other than the person who drafted or approved this rule version must verify it.");
        if (string.IsNullOrWhiteSpace(capacity) || capacity.Length > 200) throw new DomainException("State the verifier's professional capacity (e.g. CPA, ICPAK member number).", "VALIDATION");
        if (string.IsNullOrWhiteSpace(source) || source.Length > 500) throw new DomainException("Name the law or authority notice the parameters were checked against.", "VALIDATION");
        if (evidence is null || evidenceName is null) throw new DomainException("Attach the evidence: the gazette notice, Act extract or authority publication checked.", "VALIDATION");
        if (await db.StatutoryRuleVerifications.AnyAsync(v => v.StatutoryRuleVersionId == ruleVersionId, ct)) throw new InvalidStateException("This rule version is already verified. Withdraw the verification first to record a new one.");
        var v = new StatutoryRuleVerification
        {
            TenantId = tenant.RequireTenant(), StatutoryRuleVersionId = ruleVersionId, VerifiedBy = me, VerifiedByName = tenant.UserName ?? "unknown",
            Capacity = capacity.Trim(), Source = source.Trim(), Note = note?.Trim(),
        };
        v.EvidenceFileId = (await files.SaveAsync(evidenceName, evidence, nameof(StatutoryRuleVerification), v.Id, null, ct)).Id;
        db.StatutoryRuleVerifications.Add(v);
        audit.Record("statutory.rule.verified", nameof(StatutoryRuleVersionRecord), ruleVersionId, new { rule.RuleCode, rule.Version, v.Capacity, v.Source });
        await db.SaveChangesAsync(ct);
        return v;
    }

    public async Task WithdrawAsync(Guid ruleVersionId, string reason, CancellationToken ct = default)
    {
        tenant.Require(Permissions.StatutoryApprove);
        if (string.IsNullOrWhiteSpace(reason)) throw new DomainException("Give a reason for withdrawing the verification.", "VALIDATION");
        var v = await db.StatutoryRuleVerifications.FirstOrDefaultAsync(x => x.StatutoryRuleVersionId == ruleVersionId, ct) ?? throw new NotFoundException(nameof(StatutoryRuleVerification), ruleVersionId);
        db.StatutoryRuleVerifications.Remove(v); // soft delete keeps the record
        audit.Record("statutory.rule.verification_withdrawn", nameof(StatutoryRuleVersionRecord), ruleVersionId, new { reason });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Refuses approval of a run that used statutory parameters nobody has verified for this organisation.</summary>
    public async Task EnsureVerifiedAsync(PayrollRun run, CancellationToken ct = default)
    {
        if (!Enforced) return;
        var used = (await db.PayrollRunEmployees.Where(e => e.PayrollRunId == run.Id).Select(e => e.StatutoryRuleVersionIds).ToListAsync(ct)).SelectMany(x => x).ToHashSet();
        if (used.Count == 0) return;
        var verified = await db.StatutoryRuleVerifications.Where(v => used.Contains(v.StatutoryRuleVersionId)).Select(v => v.StatutoryRuleVersionId).ToListAsync(ct);
        var missing = used.Except(verified).ToList();
        if (missing.Count == 0) return;
        var names = await db.StatutoryRuleVersions.Where(r => missing.Contains(r.Id)).OrderBy(r => r.RuleCode).Select(r => r.Name + " v" + r.Version).ToListAsync(ct);
        throw new InvalidStateException($"This run uses statutory parameters that have not been verified for your organisation: {string.Join(", ", names)}. " +
            "A qualified person records the verification, with evidence, under Statutory compliance before the run can be approved.");
    }
}
