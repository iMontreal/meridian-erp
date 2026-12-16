using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using MeridianERP.Core.Abstractions;
using MeridianERP.Core.Domain;
using MeridianERP.Core.Export;
using MeridianERP.Core.Licensing;
using MeridianERP.Infrastructure;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

namespace MeridianERP.Api;

public static class MeridianApiHost
{
    private static readonly Dictionary<string, (string Password, string[] Roles)> DemoUsers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["admin"] = ("MeridianAdmin!2026", ["Admin", "Sales", "Warehouse", "Accountant"]),
        ["satis"] = ("MeridianSatis!2026", ["Sales"]),
        ["depo"] = ("MeridianDepo!2026", ["Warehouse"]),
        ["muhasebe"] = ("MeridianMuhasebe!2026", ["Accountant"])
    };

    public static WebApplication BuildApp(
        string[] args,
        string? dbPath = null,
        string? listenUrl = null,
        string? sqlServerConnectionString = null,
        bool? requireLicense = null,
        string? licenseFilePath = null,
        string? authServerUrl = null,
        string? pinnedAuthorityPublicKeySpkiBase64 = null,
        ITpmKeyProvider? customTpmProvider = null,
        HwidSnapshot? customHwid = null)
    {
        var options = new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory
        };

        var builder = WebApplication.CreateBuilder(options);
        if (!string.IsNullOrWhiteSpace(listenUrl))
        {
            builder.WebHost.UseUrls(listenUrl);
        }

        string? sqlConn = sqlServerConnectionString
            ?? Environment.GetEnvironmentVariable("MERIDIAN_SQLSERVER")
            ?? builder.Configuration.GetConnectionString("SqlServer");

        RelationalErpService service = !string.IsNullOrWhiteSpace(sqlConn)
            ? new SqlServerErpService(sqlConn)
            : new SqliteErpService(dbPath ?? Environment.GetEnvironmentVariable("MERIDIAN_DB_PATH") ?? SqliteErpService.DefaultDatabasePath);

        service.EnsureSeeded();
        builder.Services.AddSingleton<IErpService>(service);
        builder.Services.AddSingleton(service);

        bool enforced = requireLicense ?? string.Equals(Environment.GetEnvironmentVariable("MERIDIAN_AUTH_REQUIRED"), "1", StringComparison.Ordinal);
        string? resolvedLicFile = licenseFilePath ?? Environment.GetEnvironmentVariable("MERIDIAN_AUTH_LICENSE");
        string resolvedAuthUrl = authServerUrl ?? Environment.GetEnvironmentVariable("MERIDIAN_AUTH_URL") ?? "http://127.0.0.1:5144";
        string? resolvedPinPub = pinnedAuthorityPublicKeySpkiBase64 ?? Environment.GetEnvironmentVariable("MERIDIAN_AUTH_PUBKEY");

        var licenseGuard = new ErpLicenseGuard(
            licenseFilePath: resolvedLicFile,
            authServerUrl: resolvedAuthUrl,
            requireLicense: enforced,
            pinnedAuthorityPublicKeySpkiBase64: resolvedPinPub,
            customTpmProvider: customTpmProvider,
            customHwid: customHwid,
            allowSoftwareTpmFallback: true);
        builder.Services.AddSingleton(licenseGuard);

        string? configuredKey = builder.Configuration["Jwt:SigningKey"] ?? Environment.GetEnvironmentVariable("MERIDIAN_JWT_KEY");
        byte[] keyBytes = string.IsNullOrWhiteSpace(configuredKey)
            ? RandomNumberGenerator.GetBytes(32)
            : Encoding.UTF8.GetBytes(configuredKey.PadRight(32, '_'));
        var signingKey = new SymmetricSecurityKey(keyBytes);

        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(o =>
            {
                o.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    ValidIssuer = "MeridianERP",
                    ValidAudience = "MeridianERP.Clients",
                    IssuerSigningKey = signingKey,
                    ClockSkew = TimeSpan.FromMinutes(1)
                };
            });

        builder.Services.AddAuthorizationBuilder()
            .AddPolicy("AnyUser", p => p.RequireAuthenticatedUser())
            .AddPolicy("AdminOnly", p => p.RequireRole("Admin"))
            .AddPolicy("WarehouseWrite", p => p.RequireRole("Admin", "Warehouse"))
            .AddPolicy("SalesWrite", p => p.RequireRole("Admin", "Sales"))
            .AddPolicy("ShipWrite", p => p.RequireRole("Admin", "Sales", "Warehouse"))
            .AddPolicy("AccountingWrite", p => p.RequireRole("Admin", "Accountant"));

        var app = builder.Build();
        app.Lifetime.ApplicationStopping.Register(() => licenseGuard.Dispose());

        app.UseDefaultFiles();
        app.UseStaticFiles();

        app.Use(async (ctx, next) =>
        {
            try
            {
                await next();
            }
            catch (EntityNotFoundException ex)
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                await ctx.Response.WriteAsJsonAsync(new { error = ex.Message });
            }
            catch (ErpDomainException ex) when (ex is InsufficientStockException or ConcurrencyConflictException or InvalidStateTransitionException or ThreeWayMatchException)
            {
                ctx.Response.StatusCode = StatusCodes.Status409Conflict;
                await ctx.Response.WriteAsJsonAsync(new { error = ex.Message });
            }
            catch (ErpDomainException ex)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                await ctx.Response.WriteAsJsonAsync(new { error = ex.Message });
            }
        });

        app.UseAuthentication();
        app.UseAuthorization();

        app.Use(async (ctx, next) =>
        {
            string path = ctx.Request.Path.Value ?? string.Empty;
            if (!path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("/api/auth/", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("/api/license/", StringComparison.OrdinalIgnoreCase))
            {
                await next();
                return;
            }

            string? requiredModule = ResolveRequiredModule(path);
            if (requiredModule is not null)
            {
                var (allowed, msg) = licenseGuard.AuthorizeModule(requiredModule);
                if (!allowed)
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await ctx.Response.WriteAsJsonAsync(new { error = msg, code = "LICENSE_REQUIRED", requiredModule });
                    return;
                }
            }
            else
            {
                var st = licenseGuard.GetState();
                if (st.Enforced && !st.Allowed)
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await ctx.Response.WriteAsJsonAsync(new { error = st.Message, code = "LICENSE_REQUIRED" });
                    return;
                }
            }

            await next();
        });

        string? Idem(HttpContext ctx) =>
            ctx.Request.Headers.TryGetValue("Idempotency-Key", out var v) ? v.ToString() : null;

        app.MapGet("/health", () => Results.Ok(new { status = "ok", provider = service.ProviderName }));

        app.MapGet("/api/license/status", (ErpLicenseGuard guard) => Results.Ok(guard.GetState())).AllowAnonymous();
        app.MapPost("/api/license/activate", async (ErpLicenseGuard guard, ActivateLicenseInput req, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(await guard.ActivateAsync(req.AuthServerUrl, req.LicenseKey, ct));
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }).RequireAuthorization("AdminOnly");

        app.MapPost("/api/license/heartbeat", async (ErpLicenseGuard guard, HeartbeatInput? req, CancellationToken ct) =>
        {
            try
            {
                var state = await guard.VerifyHeartbeatAsync(req?.AuthServerUrl, ct);
                return state.Allowed ? Results.Ok(state) : Results.Json(state, statusCode: StatusCodes.Status403Forbidden);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }).RequireAuthorization("AdminOnly");

        app.MapPost("/api/auth/login", (LoginRequest req) =>
        {
            if (string.IsNullOrWhiteSpace(req.Username) || string.IsNullOrWhiteSpace(req.Password))
            {
                return Results.Unauthorized();
            }
            if (!DemoUsers.TryGetValue(req.Username.Trim(), out var entry) || !string.Equals(entry.Password, req.Password, StringComparison.Ordinal))
            {
                return Results.Unauthorized();
            }

            var claims = new List<Claim> { new(ClaimTypes.Name, req.Username.Trim().ToLowerInvariant()) };
            foreach (string role in entry.Roles)
            {
                claims.Add(new Claim(ClaimTypes.Role, role));
            }

            var token = new JwtSecurityToken(
                issuer: "MeridianERP",
                audience: "MeridianERP.Clients",
                claims: claims,
                expires: DateTime.UtcNow.AddHours(8),
                signingCredentials: new SigningCredentials(signingKey, SecurityAlgorithms.HmacSha256));

            return Results.Ok(new
            {
                token = new JwtSecurityTokenHandler().WriteToken(token),
                username = req.Username.Trim().ToLowerInvariant(),
                roles = entry.Roles,
                provider = service.ProviderName
            });
        }).AllowAnonymous();

        app.MapGet("/api/auth/me", (ClaimsPrincipal user) => Results.Ok(new
        {
            username = user.Identity?.Name,
            roles = user.FindAll(ClaimTypes.Role).Select(c => c.Value).ToArray(),
            provider = service.ProviderName
        })).RequireAuthorization("AnyUser");

        app.MapGet("/api/dashboard", (IErpService erp) => Results.Ok(erp.GetDashboardSummary())).RequireAuthorization("AnyUser");

        app.MapGet("/api/warehouses", (IErpService erp) => Results.Ok(erp.GetWarehouses())).RequireAuthorization("AnyUser");
        app.MapPost("/api/warehouses", (IErpService erp, ErpLicenseGuard guard, Warehouse req) =>
        {
            var existing = erp.GetWarehouses();
            bool isNew = !existing.Any(w => string.Equals(w.Code, req.Code, StringComparison.OrdinalIgnoreCase));
            if (isNew)
            {
                var (okQuota, quotaMsg) = guard.CheckWarehouseQuota(existing.Count + 1);
                if (!okQuota)
                {
                    return Results.Json(new { error = quotaMsg, code = "LICENSE_QUOTA" }, statusCode: StatusCodes.Status403Forbidden);
                }
            }
            return Results.Ok(erp.UpsertWarehouse(req));
        }).RequireAuthorization("WarehouseWrite");

        app.MapGet("/api/products", (IErpService erp) => Results.Ok(erp.GetProducts())).RequireAuthorization("AnyUser");
        app.MapPost("/api/products", (IErpService erp, Product req) => Results.Ok(erp.UpsertProduct(req))).RequireAuthorization("WarehouseWrite");

        app.MapGet("/api/stocks", (IErpService erp, string? warehouseCode) => Results.Ok(erp.GetStockBalances(warehouseCode))).RequireAuthorization("AnyUser");
        app.MapGet("/api/stocks/movements", (IErpService erp, string? sku, int? limit) => Results.Ok(erp.GetStockMovements(sku, limit ?? 200))).RequireAuthorization("AnyUser");
        app.MapPost("/api/stocks/adjust", (IErpService erp, HttpContext ctx, AdjustStockRequest req) =>
            Results.Ok(erp.AdjustStock(req.WarehouseCode, req.Sku, req.Delta, req.ReferenceNo, req.Note ?? "", Idem(ctx)))).RequireAuthorization("WarehouseWrite");
        app.MapPost("/api/stocks/transfer", (IErpService erp, HttpContext ctx, TransferStockRequest req) =>
        {
            var (src, dst) = erp.TransferStock(req.FromWarehouse, req.ToWarehouse, req.Sku, req.Quantity, req.ReferenceNo, Idem(ctx));
            return Results.Ok(new { source = src, target = dst });
        }).RequireAuthorization("WarehouseWrite");

        app.MapGet("/api/sales-orders", (IErpService erp) => Results.Ok(erp.GetSalesOrders())).RequireAuthorization("AnyUser");
        app.MapPost("/api/sales-orders", (IErpService erp, HttpContext ctx, CreateSalesOrderRequest req) =>
        {
            var lines = req.Lines.Select(l => (l.Sku, l.Quantity)).ToList();
            return Results.Ok(erp.CreateSalesOrder(req.CustomerName, req.WarehouseCode, lines, Idem(ctx)));
        }).RequireAuthorization("SalesWrite");
        app.MapPost("/api/sales-orders/{orderNo}/confirm", (IErpService erp, HttpContext ctx, string orderNo) =>
            Results.Ok(erp.ConfirmSalesOrder(orderNo, Idem(ctx)))).RequireAuthorization("SalesWrite");
        app.MapPost("/api/sales-orders/{orderNo}/ship", (IErpService erp, HttpContext ctx, string orderNo) =>
            Results.Ok(erp.ShipSalesOrder(orderNo, Idem(ctx)))).RequireAuthorization("ShipWrite");
        app.MapPost("/api/sales-orders/{orderNo}/invoice", (IErpService erp, HttpContext ctx, string orderNo) =>
            Results.Ok(erp.InvoiceSalesOrder(orderNo, Idem(ctx)))).RequireAuthorization("SalesWrite");
        app.MapPost("/api/sales-orders/{orderNo}/cancel", (IErpService erp, HttpContext ctx, string orderNo) =>
            Results.Ok(erp.CancelSalesOrder(orderNo, Idem(ctx)))).RequireAuthorization("SalesWrite");

        app.MapGet("/api/sales-orders/{orderNo}/efatura.xml", (IErpService erp, string orderNo) =>
        {
            var order = erp.GetSalesOrders().FirstOrDefault(o => string.Equals(o.OrderNo, orderNo.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new EntityNotFoundException($"'{orderNo}' numaralı satış siparişi bulunamadı.");
            var prodMap = erp.GetProducts().ToDictionary(p => p.Sku, StringComparer.OrdinalIgnoreCase);
            string xml = SalesOrderUblExporter.GenerateUblXml(order, prodMap);
            return Results.File(Encoding.UTF8.GetBytes(xml), "application/xml; charset=utf-8", $"{order.OrderNo}-efatura.xml");
        }).RequireAuthorization("AnyUser");

        app.MapGet("/api/sales-orders/{orderNo}/efatura.html", (IErpService erp, string orderNo) =>
        {
            var order = erp.GetSalesOrders().FirstOrDefault(o => string.Equals(o.OrderNo, orderNo.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new EntityNotFoundException($"'{orderNo}' numaralı satış siparişi bulunamadı.");
            var prodMap = erp.GetProducts().ToDictionary(p => p.Sku, StringComparer.OrdinalIgnoreCase);
            string html = SalesOrderUblExporter.GenerateHtmlPreview(order, prodMap);
            return Results.Content(html, "text/html; charset=utf-8");
        }).RequireAuthorization("AnyUser");

        app.MapGet("/api/purchase-orders", (IErpService erp) => Results.Ok(erp.GetPurchaseOrders())).RequireAuthorization("AnyUser");
        app.MapPost("/api/purchase-orders", (IErpService erp, HttpContext ctx, CreatePurchaseOrderRequest req) =>
        {
            var lines = req.Lines.Select(l => (l.Sku, l.Quantity, l.UnitCost, l.VatRate)).ToList();
            return Results.Ok(erp.CreatePurchaseOrder(req.SupplierName, req.WarehouseCode, lines, Idem(ctx)));
        }).RequireAuthorization("AccountingWrite");
        app.MapPost("/api/purchase-orders/{poNo}/approve", (IErpService erp, HttpContext ctx, string poNo) =>
            Results.Ok(erp.ApprovePurchaseOrder(poNo, Idem(ctx)))).RequireAuthorization("AccountingWrite");
        app.MapPost("/api/purchase-orders/{poNo}/receive", (IErpService erp, HttpContext ctx, string poNo, ReceivePoRequest req) =>
            Results.Ok(erp.ReceivePurchaseOrder(poNo, req.Lines, Idem(ctx)))).RequireAuthorization("WarehouseWrite");
        app.MapPost("/api/purchase-orders/{poNo}/invoice", (IErpService erp, HttpContext ctx, string poNo, VendorInvoiceRequest req) =>
            Results.Ok(erp.PostVendorInvoice(poNo, req.InvoiceNo, req.Lines, Idem(ctx)))).RequireAuthorization("AccountingWrite");

        app.MapGet("/api/ledger/accounts", (IErpService erp) => Results.Ok(erp.GetChartOfAccounts())).RequireAuthorization("AnyUser");
        app.MapGet("/api/ledger/journals", (IErpService erp, int? limit) => Results.Ok(erp.GetJournalEntries(limit ?? 200))).RequireAuthorization("AnyUser");
        app.MapPost("/api/ledger/journals", (IErpService erp, HttpContext ctx, ManualJournalRequest req) =>
            Results.Ok(erp.PostManualJournalEntry(req.SourceNo, req.Description, req.Lines, Idem(ctx)))).RequireAuthorization("AccountingWrite");
        app.MapPost("/api/ledger/journals/{entryNo}/reverse", (IErpService erp, HttpContext ctx, string entryNo, ReverseJournalRequest? req) =>
            Results.Ok(erp.ReverseJournalEntry(entryNo, req?.Reason ?? "", Idem(ctx)))).RequireAuthorization("AccountingWrite");
        app.MapGet("/api/ledger/trial-balance", (IErpService erp) => Results.Ok(erp.GetTrialBalance())).RequireAuthorization("AnyUser");

        return app;
    }

    private static string? ResolveRequiredModule(string path)
    {
        if (path.StartsWith("/api/stocks", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/api/warehouses", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/api/products", StringComparison.OrdinalIgnoreCase))
        {
            return "Inventory";
        }
        if (path.StartsWith("/api/sales-orders", StringComparison.OrdinalIgnoreCase))
        {
            return path.Contains("/efatura", StringComparison.OrdinalIgnoreCase) ? "EInvoice" : "Sales";
        }
        if (path.StartsWith("/api/purchase-orders", StringComparison.OrdinalIgnoreCase))
        {
            return "Purchasing";
        }
        if (path.StartsWith("/api/ledger", StringComparison.OrdinalIgnoreCase))
        {
            return "Accounting";
        }
        return null;
    }

    public sealed record LoginRequest(string Username, string Password);
    public sealed record ActivateLicenseInput(string LicenseKey, string? AuthServerUrl);
    public sealed record HeartbeatInput(string? AuthServerUrl);
    public sealed record AdjustStockRequest(string WarehouseCode, string Sku, int Delta, string ReferenceNo, string? Note);
    public sealed record TransferStockRequest(string FromWarehouse, string ToWarehouse, string Sku, int Quantity, string ReferenceNo);
    public sealed record SalesOrderLineInput(string Sku, int Quantity);
    public sealed record CreateSalesOrderRequest(string CustomerName, string WarehouseCode, List<SalesOrderLineInput> Lines);
    public sealed record PurchaseOrderLineInput(string Sku, int Quantity, decimal UnitCost, decimal VatRate);
    public sealed record CreatePurchaseOrderRequest(string SupplierName, string WarehouseCode, List<PurchaseOrderLineInput> Lines);
    public sealed record ReceivePoRequest(List<GoodsReceiptLine> Lines);
    public sealed record VendorInvoiceRequest(string InvoiceNo, List<VendorInvoiceLine> Lines);
    public sealed record ManualJournalRequest(string SourceNo, string Description, List<JournalLine> Lines);
    public sealed record ReverseJournalRequest(string? Reason);
}

public partial class Program
{
    public static void Main(string[] args)
    {
        string defaultLic = Environment.GetEnvironmentVariable("MERIDIAN_AUTH_LICENSE") ?? ErpLicenseGuard.DefaultLicenseFile;
        var app = MeridianApiHost.BuildApp(args, licenseFilePath: defaultLic);
        app.Run();
    }
}
