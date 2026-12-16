using MeridianERP.Core.Abstractions;
using MeridianERP.Core.Domain;
using MeridianERP.Infrastructure;

namespace MeridianERP.Api;

public static class MeridianApiHost
{
    public static WebApplication BuildApp(string[] args, string? dbPath = null, string? listenUrl = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        if (!string.IsNullOrWhiteSpace(listenUrl))
        {
            builder.WebHost.UseUrls(listenUrl);
        }

        var service = new SqliteErpService(dbPath ?? SqliteErpService.DefaultDatabasePath);
        service.EnsureSeeded();
        builder.Services.AddSingleton<IErpService>(service);

        var app = builder.Build();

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

        string? Idem(HttpContext ctx) =>
            ctx.Request.Headers.TryGetValue("Idempotency-Key", out var v) ? v.ToString() : null;

        app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
        app.MapGet("/api/dashboard", (IErpService erp) => Results.Ok(erp.GetDashboardSummary()));

        app.MapGet("/api/warehouses", (IErpService erp) => Results.Ok(erp.GetWarehouses()));
        app.MapPost("/api/warehouses", (IErpService erp, Warehouse req) => Results.Ok(erp.UpsertWarehouse(req)));

        app.MapGet("/api/products", (IErpService erp) => Results.Ok(erp.GetProducts()));
        app.MapPost("/api/products", (IErpService erp, Product req) => Results.Ok(erp.UpsertProduct(req)));

        app.MapGet("/api/stocks", (IErpService erp, string? warehouseCode) => Results.Ok(erp.GetStockBalances(warehouseCode)));
        app.MapGet("/api/stocks/movements", (IErpService erp, string? sku, int? limit) => Results.Ok(erp.GetStockMovements(sku, limit ?? 200)));
        app.MapPost("/api/stocks/adjust", (IErpService erp, HttpContext ctx, AdjustStockRequest req) =>
            Results.Ok(erp.AdjustStock(req.WarehouseCode, req.Sku, req.Delta, req.ReferenceNo, req.Note ?? "", Idem(ctx))));
        app.MapPost("/api/stocks/transfer", (IErpService erp, HttpContext ctx, TransferStockRequest req) =>
        {
            var (src, dst) = erp.TransferStock(req.FromWarehouse, req.ToWarehouse, req.Sku, req.Quantity, req.ReferenceNo, Idem(ctx));
            return Results.Ok(new { source = src, target = dst });
        });

        app.MapGet("/api/sales-orders", (IErpService erp) => Results.Ok(erp.GetSalesOrders()));
        app.MapPost("/api/sales-orders", (IErpService erp, HttpContext ctx, CreateSalesOrderRequest req) =>
        {
            var lines = req.Lines.Select(l => (l.Sku, l.Quantity)).ToList();
            return Results.Ok(erp.CreateSalesOrder(req.CustomerName, req.WarehouseCode, lines, Idem(ctx)));
        });
        app.MapPost("/api/sales-orders/{orderNo}/confirm", (IErpService erp, HttpContext ctx, string orderNo) =>
            Results.Ok(erp.ConfirmSalesOrder(orderNo, Idem(ctx))));
        app.MapPost("/api/sales-orders/{orderNo}/ship", (IErpService erp, HttpContext ctx, string orderNo) =>
            Results.Ok(erp.ShipSalesOrder(orderNo, Idem(ctx))));
        app.MapPost("/api/sales-orders/{orderNo}/invoice", (IErpService erp, HttpContext ctx, string orderNo) =>
            Results.Ok(erp.InvoiceSalesOrder(orderNo, Idem(ctx))));
        app.MapPost("/api/sales-orders/{orderNo}/cancel", (IErpService erp, HttpContext ctx, string orderNo) =>
            Results.Ok(erp.CancelSalesOrder(orderNo, Idem(ctx))));

        app.MapGet("/api/purchase-orders", (IErpService erp) => Results.Ok(erp.GetPurchaseOrders()));
        app.MapPost("/api/purchase-orders", (IErpService erp, HttpContext ctx, CreatePurchaseOrderRequest req) =>
        {
            var lines = req.Lines.Select(l => (l.Sku, l.Quantity, l.UnitCost, l.VatRate)).ToList();
            return Results.Ok(erp.CreatePurchaseOrder(req.SupplierName, req.WarehouseCode, lines, Idem(ctx)));
        });
        app.MapPost("/api/purchase-orders/{poNo}/approve", (IErpService erp, HttpContext ctx, string poNo) =>
            Results.Ok(erp.ApprovePurchaseOrder(poNo, Idem(ctx))));
        app.MapPost("/api/purchase-orders/{poNo}/receive", (IErpService erp, HttpContext ctx, string poNo, ReceivePoRequest req) =>
            Results.Ok(erp.ReceivePurchaseOrder(poNo, req.Lines, Idem(ctx))));
        app.MapPost("/api/purchase-orders/{poNo}/invoice", (IErpService erp, HttpContext ctx, string poNo, VendorInvoiceRequest req) =>
            Results.Ok(erp.PostVendorInvoice(poNo, req.InvoiceNo, req.Lines, Idem(ctx))));

        app.MapGet("/api/ledger/accounts", (IErpService erp) => Results.Ok(erp.GetChartOfAccounts()));
        app.MapGet("/api/ledger/journals", (IErpService erp, int? limit) => Results.Ok(erp.GetJournalEntries(limit ?? 200)));
        app.MapPost("/api/ledger/journals", (IErpService erp, HttpContext ctx, ManualJournalRequest req) =>
            Results.Ok(erp.PostManualJournalEntry(req.SourceNo, req.Description, req.Lines, Idem(ctx))));
        app.MapPost("/api/ledger/journals/{entryNo}/reverse", (IErpService erp, HttpContext ctx, string entryNo, ReverseJournalRequest? req) =>
            Results.Ok(erp.ReverseJournalEntry(entryNo, req?.Reason ?? "", Idem(ctx))));
        app.MapGet("/api/ledger/trial-balance", (IErpService erp) => Results.Ok(erp.GetTrialBalance()));

        return app;
    }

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
        var app = MeridianApiHost.BuildApp(args);
        app.Run();
    }
}
