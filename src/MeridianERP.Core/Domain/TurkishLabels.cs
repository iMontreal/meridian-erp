namespace MeridianERP.Core.Domain;

public static class TurkishLabels
{
    public static string SalesStatus(SalesOrderStatus status) => status switch
    {
        SalesOrderStatus.Draft => "Taslak",
        SalesOrderStatus.Confirmed => "Onaylı",
        SalesOrderStatus.Shipped => "Sevk Edildi",
        SalesOrderStatus.Invoiced => "Faturalandı",
        SalesOrderStatus.Cancelled => "İptal Edildi",
        _ => status.ToString()
    };

    public static string PurchaseStatus(PurchaseOrderStatus status) => status switch
    {
        PurchaseOrderStatus.Draft => "Taslak",
        PurchaseOrderStatus.Approved => "Onaylı",
        PurchaseOrderStatus.PartiallyReceived => "Kısmi Mal Kabul",
        PurchaseOrderStatus.Received => "Mal Kabul Yapıldı",
        PurchaseOrderStatus.Closed => "Kapatıldı",
        _ => status.ToString()
    };

    public static string Movement(MovementType type) => type switch
    {
        MovementType.Opening => "Açılış",
        MovementType.PurchaseReceipt => "Mal Kabul",
        MovementType.SalesReservation => "Satış Rezervasyonu",
        MovementType.ReservationRelease => "Rezervasyon Çözümü",
        MovementType.SalesShipment => "Satış Sevkiyatı",
        MovementType.TransferOut => "Transfer Çıkışı",
        MovementType.TransferIn => "Transfer Girişi",
        MovementType.Adjustment => "Stok Düzeltme",
        _ => type.ToString()
    };

    public static string Account(AccountType type) => type switch
    {
        AccountType.Asset => "Varlık",
        AccountType.Liability => "Yükümlülük",
        AccountType.Equity => "Özkaynak",
        AccountType.Revenue => "Gelir",
        AccountType.Expense => "Gider",
        _ => type.ToString()
    };

    public static string JournalSource(string sourceType) => sourceType switch
    {
        "Opening" => "Açılış",
        "StockAdjustment" => "Stok Düzeltme",
        "SalesShipment" => "Satış Maliyeti",
        "SalesInvoice" => "Satış Faturası",
        "GoodsReceipt" => "Mal Kabul",
        "VendorInvoice" => "Satıcı Faturası",
        "Manual" => "Manuel Mahsup",
        "Reversal" => "Ters Kayıt",
        _ => sourceType
    };

    public static string FieldName(string field) => field switch
    {
        "WarehouseCode" => "Depo kodu",
        "FromWarehouse" => "Kaynak depo kodu",
        "ToWarehouse" => "Hedef depo kodu",
        "Sku" => "Stok kodu (SKU)",
        "OrderNo" => "Sipariş numarası",
        "PoNo" => "Satınalma emri numarası",
        "EntryNo" => "Yevmiye fişi numarası",
        _ => field
    };
}
