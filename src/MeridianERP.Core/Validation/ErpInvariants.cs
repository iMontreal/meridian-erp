using MeridianERP.Core.Domain;

namespace MeridianERP.Core.Validation;

/// Pure domain invariants shared across repositories, API, and desktop UI.
public static class ErpInvariants
{
    public const decimal PriceToleranceRatio = 0.05m;

    public static void ValidateJournalBalanced(IReadOnlyList<JournalLine> lines)
    {
        if (lines is null || lines.Count < 2)
        {
            throw new UnbalancedJournalException("Bir yevmiye fişi en az 2 satırdan oluşmalıdır.");
        }

        decimal totalDebit = 0m;
        decimal totalCredit = 0m;
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line.AccountCode))
            {
                throw new ValidationException("Her yevmiye satırında hesap kodu zorunludur.");
            }
            if (line.Debit < 0m || line.Credit < 0m)
            {
                throw new UnbalancedJournalException("Yevmiye tutarları negatif olamaz.");
            }
            if (line.Debit == 0m && line.Credit == 0m)
            {
                throw new UnbalancedJournalException("Yevmiye satırında Borç ve Alacak aynı anda sıfır olamaz.");
            }
            if (line.Debit > 0m && line.Credit > 0m)
            {
                throw new UnbalancedJournalException("Tek bir yevmiye satırına aynı anda hem Borç hem Alacak yazılamaz.");
            }

            totalDebit += decimal.Round(line.Debit, 2, MidpointRounding.AwayFromZero);
            totalCredit += decimal.Round(line.Credit, 2, MidpointRounding.AwayFromZero);
        }

        if (totalDebit <= 0m || totalDebit != totalCredit)
        {
            throw new UnbalancedJournalException(
                $"Yevmiye fişi dengeli değil: Toplam Borç={totalDebit:0.00}, Toplam Alacak={totalCredit:0.00}.");
        }
    }

    public static void ValidateSalesTransition(SalesOrderStatus current, SalesOrderStatus next)
    {
        bool allowed = (current, next) switch
        {
            (SalesOrderStatus.Draft, SalesOrderStatus.Confirmed) => true,
            (SalesOrderStatus.Draft, SalesOrderStatus.Cancelled) => true,
            (SalesOrderStatus.Confirmed, SalesOrderStatus.Shipped) => true,
            (SalesOrderStatus.Confirmed, SalesOrderStatus.Cancelled) => true,
            (SalesOrderStatus.Shipped, SalesOrderStatus.Invoiced) => true,
            _ => false
        };
        if (!allowed)
        {
            throw new InvalidStateTransitionException(
                $"Geçersiz satış siparişi durum geçişi: {TurkishLabels.SalesStatus(current)} -> {TurkishLabels.SalesStatus(next)}.");
        }
    }

    public static void ValidateThreeWayMatch(
        PurchaseOrder po,
        IReadOnlyList<VendorInvoiceLine> invoiceLines)
    {
        if (po.Status is PurchaseOrderStatus.Draft or PurchaseOrderStatus.Closed)
        {
            throw new ThreeWayMatchException(
                $"Satınalma emri ({po.PoNo}) '{TurkishLabels.PurchaseStatus(po.Status)}' durumunda olduğu için faturalanamaz.");
        }
        if (invoiceLines.Count == 0)
        {
            throw new ThreeWayMatchException("Satıcı faturasında en az bir kalem bulunmalıdır.");
        }

        var poLineMap = po.Lines.ToDictionary(l => l.Sku, StringComparer.OrdinalIgnoreCase);
        foreach (var invLine in invoiceLines)
        {
            if (invLine.Quantity <= 0)
            {
                throw new ThreeWayMatchException($"'{invLine.Sku}' için fatura miktarı 0'dan büyük olmalıdır.");
            }
            if (!poLineMap.TryGetValue(invLine.Sku, out var poLine))
            {
                throw new ThreeWayMatchException($"'{invLine.Sku}' stok kodu '{po.PoNo}' numaralı satınalma emrinde bulunamadı.");
            }

            int unbilledReceived = poLine.ReceivedQty - poLine.InvoicedQty;
            if (invLine.Quantity > unbilledReceived)
            {
                throw new ThreeWayMatchException(
                    $"'{invLine.Sku}' için 3'lü eşleşme başarısız: fatura miktarı ({invLine.Quantity}), faturalanmamış mal kabul miktarını ({unbilledReceived}) aşıyor.");
            }

            decimal maxAllowedUnitCost = Math.Round(poLine.UnitCost * (1m + PriceToleranceRatio), 2, MidpointRounding.AwayFromZero);
            if (invLine.UnitCost < 0m || invLine.UnitCost > maxAllowedUnitCost)
            {
                throw new ThreeWayMatchException(
                    $"'{invLine.Sku}' için 3'lü eşleşme fiyat uyuşmazlığı: fatura birim maliyeti ({invLine.UnitCost:0.00}), sipariş fiyatını ({poLine.UnitCost:0.00} + %5 tolerans) aşıyor.");
            }
        }
    }
}
