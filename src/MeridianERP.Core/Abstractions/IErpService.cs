using MeridianERP.Core.Domain;

namespace MeridianERP.Core.Abstractions;

public interface IErpService
{
    void EnsureSeeded();

    IReadOnlyList<Warehouse> GetWarehouses();
    Warehouse UpsertWarehouse(Warehouse warehouse);

    IReadOnlyList<Product> GetProducts();
    Product UpsertProduct(Product product);

    IReadOnlyList<StockBalance> GetStockBalances(string? warehouseCode = null);
    IReadOnlyList<StockMovement> GetStockMovements(string? sku = null, int limit = 200);

    StockBalance AdjustStock(string warehouseCode, string sku, int delta, string referenceNo, string note, string? idempotencyKey = null);
    (StockBalance Source, StockBalance Target) TransferStock(string fromWarehouse, string toWarehouse, string sku, int quantity, string referenceNo, string? idempotencyKey = null);

    IReadOnlyList<SalesOrder> GetSalesOrders();
    SalesOrder CreateSalesOrder(string customerName, string warehouseCode, IReadOnlyList<(string Sku, int Quantity)> items, string? idempotencyKey = null);
    SalesOrder ConfirmSalesOrder(string orderNo, string? idempotencyKey = null);
    SalesOrder ShipSalesOrder(string orderNo, string? idempotencyKey = null);
    SalesOrder InvoiceSalesOrder(string orderNo, string? idempotencyKey = null);
    SalesOrder CancelSalesOrder(string orderNo, string? idempotencyKey = null);

    IReadOnlyList<PurchaseOrder> GetPurchaseOrders();
    PurchaseOrder CreatePurchaseOrder(string supplierName, string warehouseCode, IReadOnlyList<(string Sku, int Quantity, decimal UnitCost, decimal VatRate)> items, string? idempotencyKey = null);
    PurchaseOrder ApprovePurchaseOrder(string poNo, string? idempotencyKey = null);
    GoodsReceipt ReceivePurchaseOrder(string poNo, IReadOnlyList<GoodsReceiptLine> lines, string? idempotencyKey = null);
    VendorInvoice PostVendorInvoice(string poNo, string invoiceNo, IReadOnlyList<VendorInvoiceLine> lines, string? idempotencyKey = null);

    IReadOnlyList<LedgerAccount> GetChartOfAccounts();
    IReadOnlyList<JournalEntry> GetJournalEntries(int limit = 200);
    JournalEntry PostManualJournalEntry(string sourceNo, string description, IReadOnlyList<JournalLine> lines, string? idempotencyKey = null);
    JournalEntry ReverseJournalEntry(string entryNo, string reason, string? idempotencyKey = null);
    IReadOnlyList<TrialBalanceRow> GetTrialBalance();

    DashboardSummary GetDashboardSummary();
}
