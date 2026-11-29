using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ecosys.Payroll.Api.Infrastructure;
using Ecosys.Payroll.Domain.Billing;
using Ecosys.Payroll.Domain.Common;
using Ecosys.Payroll.Domain.Identity;
using Ecosys.Payroll.Infrastructure.Persistence;
using Ecosys.Payroll.Infrastructure.Security;
using Ecosys.Payroll.Infrastructure.Services.Saas;
using Ecosys.Payroll.Domain.Organisation;
using Ecosys.Payroll.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Ecosys.Payroll.Api.Endpoints;

public sealed record MpesaPromptBody(string Phone);
public sealed record MpesaMatchBody(Guid InvoiceId);

/// <summary>
/// M-Pesa: Safaricom's payment reports (anonymous, but only at addresses containing the callback secret), the customer's
/// "pay with M-Pesa" prompt, and the operator's view for matching payments nobody could place.
/// </summary>
public static class MpesaEndpoints
{
    /// <summary>Daraja reads these exact field names.</summary>
    private static readonly JsonSerializerOptions Daraja = new() { PropertyNamingPolicy = null };
    private static IResult Accepted() => Results.Json(new { ResultCode = 0, ResultDesc = "Accepted" }, Daraja);

    public static void MapMpesa(this WebApplication app)
    {
        var g = app.MapGroup("/api/payments/mpesa").AllowAnonymous();

        // Accept whatever reference the payer typed: a payment with a wrong reference is matched by hand, not bounced.
        g.MapPost("/paybill/{secret}/validation", (string secret, MpesaOptions o) => Callable(o, secret) ? Accepted() : Results.NotFound());

        g.MapPost("/paybill/{secret}/confirmation", async (string secret, JsonElement body, MpesaOptions o, TenantContext ctx, MpesaService mpesa, EntitlementCache cache, CancellationToken ct) =>
        {
            if (!Callable(o, secret)) return Results.NotFound();
            ctx.UserName = "M-Pesa"; ctx.IsSystem = true;
            var tx = await mpesa.PaybillAsync(body, ct);
            if (tx?.TenantId is { } t) cache.Invalidate(t);
            return Accepted();
        });

        g.MapPost("/stk/{secret}", async (string secret, JsonElement body, MpesaOptions o, TenantContext ctx, MpesaService mpesa, EntitlementCache cache, CancellationToken ct) =>
        {
            if (!Callable(o, secret)) return Results.NotFound();
            ctx.UserName = "M-Pesa"; ctx.IsSystem = true;
            var tx = await mpesa.PromptResultAsync(body, ct);
            if (tx?.TenantId is { } t) cache.Invalidate(t);
            return Accepted();
        });
    }

    /// <summary>On the customer's Billing page: send a payment prompt to a phone, then check how it went.</summary>
    public static void MapCustomerMpesa(this RouteGroupBuilder billing)
    {
        billing.MapPost("/invoices/{id:guid}/mpesa", async (Guid id, MpesaPromptBody b, ITenantContext ctx, PayrollDbContext db, MpesaService mpesa, FeatureFlags flags, CancellationToken ct) =>
        {
            ctx.Require(Permissions.BillingManage);
            if (!await flags.IsOnAsync(FeatureFlagCatalog.MpesaPrompt, ctx.RequireTenant(), ct))
                throw new InvalidStateException("Paying with an M-Pesa prompt isn't available for your organisation yet. Pay the Paybill with the invoice number as the account number.");
            if (ctx.SupportGrantId is not null) throw new ForbiddenException("A support session can't make payments.");
            var inv = await db.SubscriptionInvoices.FirstOrDefaultAsync(i => i.Id == id, ct) ?? throw new NotFoundException(nameof(SubscriptionInvoice), id);
            var tx = await mpesa.PromptAsync(inv, b.Phone, ct);
            return Results.Ok(new { tx.Id, tx.Amount, tx.PhoneMasked });
        });

        billing.MapGet("/mpesa/{id:guid}", async (Guid id, ITenantContext ctx, PayrollDbContext db, CancellationToken ct) =>
        {
            ctx.Require(Permissions.BillingManage);
            var tenantId = ctx.RequireTenant();
            var tx = await db.MpesaTransactions.Where(t => t.Id == id && t.TenantId == tenantId)
                .Select(t => new { t.Id, status = t.Status.ToString(), t.Receipt, t.Amount, t.ResultDescription }).FirstOrDefaultAsync(ct);
            return tx is null ? Results.NotFound() : Results.Ok(tx);
        });
    }

    private static bool Callable(MpesaOptions o, string secret) =>
        o.Configured && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(o.CallbackSecret!));
}

public static partial class PlatformEndpoints
{
    private static void MapOperatorMpesa(this RouteGroupBuilder g)
    {
        g.MapGet("/mpesa", async (string? status, PayrollDbContext db, MpesaOptions options, CancellationToken ct) =>
        {
            var q = db.MpesaTransactions.AsQueryable();
            if (Enum.TryParse<MpesaStatus>(status, true, out var s)) q = q.Where(t => t.Status == s);
            var rows = await q.OrderByDescending(t => t.CreatedAt).Take(300).ToListAsync(ct);
            var ids = rows.Where(r => r.TenantId != null).Select(r => r.TenantId!.Value).Distinct().ToList();
            var names = await db.Tenants.Where(t => ids.Contains(t.Id)).ToDictionaryAsync(t => t.Id, t => t.Name, ct);
            return Results.Ok(new
            {
                enabled = options.Configured, paybill = options.ShortCode, environment = options.Environment,
                transactions = rows.Select(t => new
                {
                    t.Id, kind = t.Kind.ToString(), status = t.Status.ToString(), t.Receipt, t.Amount, t.Excess, t.AccountReference, t.PhoneMasked, t.PayerName, t.PaidAt, t.CreatedAt,
                    t.ResultDescription, t.MatchedByName, t.TenantId, organisation = t.TenantId is { } x ? names.GetValueOrDefault(x) : null,
                }),
            });
        }).Need(PlatformPermissions.BillingRead);

        g.MapPost("/mpesa/{id:guid}/match", async (Guid id, MpesaMatchBody b, ITenantContext ctx, PayrollDbContext db, MpesaService mpesa, EntitlementCache cache, CancellationToken ct) =>
        {
            var tx = await mpesa.MatchAsync(id, b.InvoiceId, ctx.UserName, ct);
            if (tx.TenantId is { } t)
            {
                // The payment itself is audited as billing.payment.recorded; this says who placed it.
                TenantAudit(db, ctx, t, "billing.mpesa.matched", new { tx.Receipt, tx.AccountReference, tx.Amount, tx.Excess, invoiceId = b.InvoiceId });
                await db.SaveChangesAsync(ct);
                cache.Invalidate(t);
            }
            return Results.Ok(new { tx.Id, status = tx.Status.ToString(), tx.Excess });
        }).Need(PlatformPermissions.BillingManage);

        // Tells Safaricom where to report Paybill payments. Once per short code (and again if the address changes).
        g.MapPost("/mpesa/register-urls", async (ITenantContext ctx, PayrollDbContext db, IMpesaClient client, MpesaOptions options, CancellationToken ct) =>
        {
            if (!options.Configured) throw new InvalidStateException("Set Mpesa:Enabled, ShortCode, CallbackSecret and CallbackBaseUrl on the server first.");
            await client.RegisterPaybillUrlsAsync(ct);
            OperatorAudit(db, ctx, "platform.mpesa.urls_registered", new { options.ShortCode, options.Environment });
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).Need(PlatformPermissions.ConfigManage);
    }
}
