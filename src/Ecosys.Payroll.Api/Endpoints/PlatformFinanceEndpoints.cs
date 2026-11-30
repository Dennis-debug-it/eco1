using Ecosys.Payroll.Api.Infrastructure;
using Ecosys.Payroll.Domain.Billing;
using Ecosys.Payroll.Domain.Common;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Engine.Rules;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Api.Endpoints;

public sealed record ExpenseBody(DateOnly Date, string Category, string Vendor, string Description, decimal Amount, decimal Vat, ExpensePaymentMethod PaymentMethod,
    string? Reference, string? SupplierInvoiceNumber, string? SupplierTaxPin, string? Notes);
public sealed record ExpenseDecisionBody(string? Note);

/// <summary>
/// Ecosys's own finances: expenses (recorded with a receipt, approved by a different operator) and the profit and loss
/// against subscription revenue. Reading needs <see cref="PlatformPermissions.BillingRead"/>; recording and approving
/// <see cref="PlatformPermissions.BillingManage"/>.
/// </summary>
public static partial class PlatformEndpoints
{
    private const int MaxReceiptBytes = 5 * 1024 * 1024;

    private static void MapFinance(this RouteGroupBuilder g)
    {
        var f = g.MapGroup("/finance");

        f.MapGet("/categories", () => Results.Ok(ExpenseCategories.Labels.Select(c => new { code = c.Key, label = c.Value }))).Need(PlatformPermissions.BillingRead);

        f.MapGet("/expenses", async (string? status, string? category, DateOnly? from, DateOnly? to, PayrollDbContext db, CancellationToken ct) =>
        {
            var q = db.PlatformExpenses.AsQueryable();
            if (Enum.TryParse<ExpenseStatus>(status, true, out var st)) q = q.Where(e => e.Status == st);
            if (!string.IsNullOrWhiteSpace(category)) q = q.Where(e => e.Category == category);
            if (from is { } a) q = q.Where(e => e.Date >= a);
            if (to is { } b) q = q.Where(e => e.Date <= b);
            var rows = await q.OrderByDescending(e => e.Date).ThenByDescending(e => e.Number).Take(1000)
                .Select(e => new
                {
                    e.Id, e.Number, e.Date, e.Category, e.Vendor, e.Description, e.Currency, e.Amount, e.Vat, e.Total, e.PaymentMethod, e.Reference, e.SupplierInvoiceNumber,
                    e.SupplierTaxPin, e.Notes, e.Status, e.RecordedByName, e.CreatedBy, e.DecidedByName, e.DecidedAt, e.DecisionNote, hasReceipt = e.Receipt != null, e.ReceiptName,
                }).ToListAsync(ct);
            return Results.Ok(rows.Select(e => new
            {
                e.Id, e.Number, e.Date, e.Category, categoryLabel = ExpenseCategories.Labels.GetValueOrDefault(e.Category, e.Category), e.Vendor, e.Description, e.Currency, e.Amount, e.Vat, e.Total,
                paymentMethod = e.PaymentMethod.ToString(), e.Reference, e.SupplierInvoiceNumber, e.SupplierTaxPin, e.Notes, status = e.Status.ToString(), e.RecordedByName, recordedBy = e.CreatedBy,
                e.DecidedByName, e.DecidedAt, e.DecisionNote, e.hasReceipt, e.ReceiptName,
            }));
        }).Need(PlatformPermissions.BillingRead);

        f.MapPost("/expenses", async (ExpenseBody b, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var e = new PlatformExpense { Number = await db.NextExpenseNumberAsync(ct), Category = "", Vendor = "", Description = "", CreatedBy = ctx.UserId, RecordedByName = ctx.UserName, Status = ExpenseStatus.Pending };
            ApplyExpense(e, b);
            db.PlatformExpenses.Add(e);
            OperatorAudit(db, ctx, "platform.expense.recorded", new { e.Number, e.Vendor, e.Category, e.Total }, nameof(PlatformExpense), e.Id);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/platform/finance/expenses/{e.Id}", new { e.Id, e.Number });
        }).Need(PlatformPermissions.BillingManage);

        f.MapPut("/expenses/{id:guid}", async (Guid id, ExpenseBody b, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var e = await PendingExpenseAsync(db, id, ct);
            ApplyExpense(e, b);
            e.UpdatedAt = DateTimeOffset.UtcNow; e.UpdatedBy = ctx.UserId;
            OperatorAudit(db, ctx, "platform.expense.updated", new { e.Number, e.Vendor, e.Category, e.Total }, nameof(PlatformExpense), e.Id);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).Need(PlatformPermissions.BillingManage);

        f.MapPost("/expenses/{id:guid}/receipt", async (Guid id, HttpRequest http, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var e = await PendingExpenseAsync(db, id, ct);
            var form = await http.ReadFormAsync(ct);
            var file = form.Files.GetFile("file") ?? throw new DomainException("Choose the receipt.", "VALIDATION");
            if (file.Length > MaxReceiptBytes) throw new DomainException("The receipt is larger than 5 MB.", "VALIDATION");
            using var ms = new MemoryStream();
            await file.CopyToAsync(ms, ct);
            var bytes = ms.ToArray();
            // Judge the file by its content, not its name.
            var type = Sniff(bytes) ?? throw new DomainException("Attach the receipt as a PDF, PNG or JPEG.", "VALIDATION");
            e.Receipt = bytes; e.ReceiptContentType = type;
            e.ReceiptName = Path.GetFileName(file.FileName) is { Length: > 0 and <= 200 } n ? n : $"{e.Number}{(type == "application/pdf" ? ".pdf" : type == "image/png" ? ".png" : ".jpg")}";
            OperatorAudit(db, ctx, "platform.expense.receipt", new { e.Number, e.ReceiptName, bytes = bytes.Length }, nameof(PlatformExpense), e.Id);
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { e.ReceiptName });
        }).Need(PlatformPermissions.BillingManage).DisableAntiforgery();

        f.MapGet("/expenses/{id:guid}/receipt", async (Guid id, PayrollDbContext db, CancellationToken ct) =>
        {
            var r = await db.PlatformExpenses.Where(x => x.Id == id).Select(x => new { x.Receipt, x.ReceiptContentType, x.ReceiptName }).FirstOrDefaultAsync(ct) ?? throw new NotFoundException("Expense", id);
            if (r.Receipt is null) throw new NotFoundException("Receipt", id);
            return Results.File(r.Receipt, r.ReceiptContentType ?? "application/octet-stream", r.ReceiptName);
        }).Need(PlatformPermissions.BillingRead);

        // Separation of duties: the person who recorded an expense doesn't approve it.
        f.MapPost("/expenses/{id:guid}/{decision:regex(^(approve|reject)$)}", async (Guid id, string decision, ExpenseDecisionBody b, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var e = await PendingExpenseAsync(db, id, ct);
            if (e.CreatedBy == ctx.UserId) throw new ForbiddenException("Someone other than the person who recorded an expense approves it.");
            var approve = decision == "approve";
            if (!approve && string.IsNullOrWhiteSpace(b.Note)) throw new DomainException("Say why the expense is rejected.", "VALIDATION");
            e.Status = approve ? ExpenseStatus.Approved : ExpenseStatus.Rejected;
            e.DecidedBy = ctx.UserId; e.DecidedByName = ctx.UserName; e.DecidedAt = DateTimeOffset.UtcNow; e.DecisionNote = Clean(b.Note);
            OperatorAudit(db, ctx, approve ? "platform.expense.approved" : "platform.expense.rejected", new { e.Number, e.Total, note = e.DecisionNote }, nameof(PlatformExpense), e.Id);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).Need(PlatformPermissions.BillingManage);

        // Expenses are never deleted: a mistake is voided, with the reason, and drops out of the figures.
        f.MapPost("/expenses/{id:guid}/void", async (Guid id, ReasonBody b, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            var e = await db.PlatformExpenses.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException("Expense", id);
            if (e.Status is ExpenseStatus.Void or ExpenseStatus.Rejected) throw new InvalidStateException("This expense no longer counts.");
            if (string.IsNullOrWhiteSpace(b.Reason)) throw new DomainException("Say why the expense is voided.", "VALIDATION");
            var was = e.Status;
            e.Status = ExpenseStatus.Void; e.DecidedBy = ctx.UserId; e.DecidedByName = ctx.UserName; e.DecidedAt = DateTimeOffset.UtcNow; e.DecisionNote = b.Reason.Trim();
            OperatorAudit(db, ctx, "platform.expense.voided", new { e.Number, e.Total, was = was.ToString(), reason = e.DecisionNote }, nameof(PlatformExpense), e.Id);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).Need(PlatformPermissions.BillingManage);

        // Profit and loss for a year by month: revenue invoiced (ex VAT), cash received, approved expenses, and VAT.
        f.MapGet("/pnl", async (int? year, PayrollDbContext db, CancellationToken ct) =>
        {
            var y = year ?? BusinessClock.Today().Year;
            var start = new DateOnly(y, 1, 1); var end = new DateOnly(y, 12, 31);
            var invoices = await db.SubscriptionInvoices.Where(i => i.Status != InvoiceStatus.Void && i.IssuedOn >= start && i.IssuedOn <= end)
                .Select(i => new { i.IssuedOn, i.Subtotal, i.Vat }).ToListAsync(ct);
            var (from, until) = (new DateTimeOffset(y, 1, 1, 0, 0, 0, TimeSpan.FromHours(3)), new DateTimeOffset(y + 1, 1, 1, 0, 0, 0, TimeSpan.FromHours(3)));
            var payments = await db.SubscriptionPayments.Where(p => p.ReceivedAt >= from && p.ReceivedAt < until).Select(p => new { p.ReceivedAt, p.Amount }).ToListAsync(ct);
            var expenses = await db.PlatformExpenses.Where(e => e.Status == ExpenseStatus.Approved && e.Date >= start && e.Date <= end)
                .Select(e => new { e.Date, e.Category, e.Amount, e.Vat }).ToListAsync(ct);
            var pending = await db.PlatformExpenses.Where(e => e.Status == ExpenseStatus.Pending).Select(e => e.Total).ToListAsync(ct);
            var eat = TimeSpan.FromHours(3);
            var months = Enumerable.Range(1, 12).Select(m =>
            {
                var revenue = invoices.Where(i => i.IssuedOn.Month == m).Sum(i => i.Subtotal);
                var spent = expenses.Where(e => e.Date.Month == m).Sum(e => e.Amount);
                return new
                {
                    month = m, revenue, cashReceived = payments.Where(p => p.ReceivedAt.ToOffset(eat).Month == m).Sum(p => p.Amount), expenses = spent, profit = revenue - spent,
                    outputVat = invoices.Where(i => i.IssuedOn.Month == m).Sum(i => i.Vat), inputVat = expenses.Where(e => e.Date.Month == m).Sum(e => e.Vat),
                };
            }).ToList();
            var totalRevenue = months.Sum(x => x.revenue);
            var totalExpenses = months.Sum(x => x.expenses);
            return Results.Ok(new
            {
                year = y, currency = "KES", months,
                totals = new
                {
                    revenue = totalRevenue, cashReceived = months.Sum(x => x.cashReceived), expenses = totalExpenses, profit = totalRevenue - totalExpenses,
                    marginPercent = totalRevenue == 0 ? (decimal?)null : RoundingRule.Default.Apply(100m * (totalRevenue - totalExpenses) / totalRevenue),
                    outputVat = months.Sum(x => x.outputVat), inputVat = months.Sum(x => x.inputVat), vatPayable = months.Sum(x => x.outputVat) - months.Sum(x => x.inputVat),
                },
                byCategory = expenses.GroupBy(e => e.Category).Select(c => new { category = c.Key, label = ExpenseCategories.Labels.GetValueOrDefault(c.Key, c.Key), amount = c.Sum(e => e.Amount) })
                    .OrderByDescending(c => c.amount),
                awaitingApproval = new { count = pending.Count, total = pending.Sum() },
            });
        }).Need(PlatformPermissions.BillingRead);
    }

    private static async Task<PlatformExpense> PendingExpenseAsync(PayrollDbContext db, Guid id, CancellationToken ct)
    {
        var e = await db.PlatformExpenses.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException("Expense", id);
        if (e.Status != ExpenseStatus.Pending) throw new InvalidStateException("Only an expense awaiting approval can change. Void it and record it again.");
        return e;
    }

    private static void ApplyExpense(PlatformExpense e, ExpenseBody b)
    {
        if (!ExpenseCategories.Labels.ContainsKey(b.Category ?? "")) throw new DomainException("Choose a category.", "VALIDATION");
        e.Vendor = Clean(b.Vendor) ?? throw new DomainException("Who was paid?", "VALIDATION");
        e.Description = Clean(b.Description) ?? throw new DomainException("What was it for?", "VALIDATION");
        if (b.Amount <= 0) throw new DomainException("The amount must be above zero.", "VALIDATION");
        if (b.Vat < 0 || b.Vat > b.Amount) throw new DomainException("VAT can't be negative or more than the amount.", "VALIDATION");
        if (b.Date > BusinessClock.Today()) throw new DomainException("An expense can't be dated in the future.", "VALIDATION");
        if (b.Date < BusinessClock.Today().AddYears(-7)) throw new DomainException("That date is too far back.", "VALIDATION");
        var r = RoundingRule.Default;
        e.Date = b.Date; e.Category = b.Category!; e.Amount = r.Apply(b.Amount); e.Vat = r.Apply(b.Vat); e.Total = e.Amount + e.Vat;
        e.PaymentMethod = b.PaymentMethod; e.Reference = Clean(b.Reference); e.SupplierInvoiceNumber = Clean(b.SupplierInvoiceNumber);
        e.SupplierTaxPin = Clean(b.SupplierTaxPin)?.ToUpperInvariant(); e.Notes = Clean(b.Notes);
    }

    private static string? Sniff(byte[] b) =>
        b.Length > 4 && b[0] == '%' && b[1] == 'P' && b[2] == 'D' && b[3] == 'F' ? "application/pdf"
        : b.Length > 8 && b[0] == 0x89 && b[1] == 'P' && b[2] == 'N' && b[3] == 'G' ? "image/png"
        : b.Length > 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF ? "image/jpeg"
        : null;
}
