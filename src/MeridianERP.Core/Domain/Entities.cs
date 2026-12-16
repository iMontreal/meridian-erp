namespace MeridianERP.Core.Domain;

public enum MovementType
{
    Opening = 1,
    PurchaseReceipt = 2,
    SalesReservation = 3,
    ReservationRelease = 4,
    SalesShipment = 5,
    TransferOut = 6,
    TransferIn = 7,
    Adjustment = 8
}

public enum SalesOrderStatus
{
    Draft = 0,
    Confirmed = 1,
    Shipped = 2,
    Invoiced = 3,
    Cancelled = 4
}

public enum PurchaseOrderStatus
{
    Draft = 0,
    Approved = 1,
    PartiallyReceived = 2,
    Received = 3,
    Closed = 4
}

public enum AccountType
{
    Asset = 1,
    Liability = 2,
    Equity = 3,
    Revenue = 4,
    Expense = 5
}

public sealed record Warehouse(
    string Code,
    string Name,
    string City,
    bool IsActive = true);

public sealed record Product(
    string Sku,
    string Name,
    string Category,
    decimal UnitPrice,
    decimal CostPrice,
    decimal VatRate,
    int ReorderAt,
    string DefaultSupplier = "",
    string Description = "");

public sealed record StockBalance(
    string WarehouseCode,
    string Sku,
    int OnHand,
    int Reserved,
    int RowVersion)
{
    public int Available => OnHand - Reserved;
}

public sealed record StockMovement(
    long Id,
    DateTime CreatedAtUtc,
    string WarehouseCode,
    string Sku,
    MovementType Type,
    int QuantityDelta,
    int ReservedDelta,
    string ReferenceNo,
    string Note);

public sealed record SalesOrderLine(
    string Sku,
    int Quantity,
    decimal UnitPrice,
    decimal VatRate);

public sealed record SalesOrder(
    string OrderNo,
    string CustomerName,
    string WarehouseCode,
    SalesOrderStatus Status,
    DateTime CreatedAtUtc,
    int RowVersion,
    IReadOnlyList<SalesOrderLine> Lines)
{
    public decimal TotalNet => Lines.Sum(l => Math.Round(l.UnitPrice * l.Quantity, 2, MidpointRounding.AwayFromZero));
    public decimal TotalVat => Lines.Sum(l => Math.Round(l.UnitPrice * l.Quantity * l.VatRate, 2, MidpointRounding.AwayFromZero));
    public decimal TotalGross => TotalNet + TotalVat;
}

public sealed record PurchaseOrderLine(
    string Sku,
    int OrderedQty,
    int ReceivedQty,
    int InvoicedQty,
    decimal UnitCost,
    decimal VatRate);

public sealed record PurchaseOrder(
    string PoNo,
    string SupplierName,
    string WarehouseCode,
    PurchaseOrderStatus Status,
    DateTime CreatedAtUtc,
    int RowVersion,
    IReadOnlyList<PurchaseOrderLine> Lines);

public sealed record GoodsReceiptLine(string Sku, int Quantity);

public sealed record GoodsReceipt(
    string ReceiptNo,
    string PoNo,
    string WarehouseCode,
    DateTime ReceivedAtUtc,
    IReadOnlyList<GoodsReceiptLine> Lines);

public sealed record VendorInvoiceLine(
    string Sku,
    int Quantity,
    decimal UnitCost,
    decimal VatRate);

public sealed record VendorInvoice(
    string InvoiceNo,
    string PoNo,
    DateTime PostedAtUtc,
    decimal TotalNet,
    decimal TotalVat,
    decimal TotalGross,
    IReadOnlyList<VendorInvoiceLine> Lines);

public sealed record LedgerAccount(
    string Code,
    string Name,
    AccountType Type);

public sealed record JournalLine(
    string AccountCode,
    decimal Debit,
    decimal Credit,
    string Description = "");

public sealed record JournalEntry(
    string EntryNo,
    DateTime EntryDateUtc,
    string SourceType,
    string SourceNo,
    string Description,
    IReadOnlyList<JournalLine> Lines,
    bool IsReversal = false,
    string? ReversedEntryNo = null);

public sealed record TrialBalanceRow(
    string AccountCode,
    string AccountName,
    AccountType Type,
    decimal TotalDebit,
    decimal TotalCredit)
{
    public decimal NetBalance => TotalDebit - TotalCredit;
}

public sealed record DashboardSummary(
    int ProductCount,
    int WarehouseCount,
    int ActiveSalesOrderCount,
    int OpenPurchaseOrderCount,
    int LowStockCount,
    decimal TotalRevenue,
    decimal InventoryValuation);
