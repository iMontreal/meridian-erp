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
            throw new UnbalancedJournalException("A journal entry must contain at least 2 lines.");
        }

        decimal totalDebit = 0m;
        decimal totalCredit = 0m;
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line.AccountCode))
            {
                throw new ValidationException("AccountCode is required on every journal line.");
            }
            if (line.Debit < 0m || line.Credit < 0m)
            {
                throw new UnbalancedJournalException("Journal amounts cannot be negative.");
            }
            if (line.Debit == 0m && line.Credit == 0m)
            {
                throw new UnbalancedJournalException("Journal line cannot have both Debit and Credit as zero.");
            }
            if (line.Debit > 0m && line.Credit > 0m)
            {
                throw new UnbalancedJournalException("A single journal line cannot post both Debit and Credit.");
            }

            totalDebit += decimal.Round(line.Debit, 2, MidpointRounding.AwayFromZero);
            totalCredit += decimal.Round(line.Credit, 2, MidpointRounding.AwayFromZero);
        }

        if (totalDebit <= 0m || totalDebit != totalCredit)
        {
            throw new UnbalancedJournalException(
                $"Unbalanced journal entry: TotalDebit={totalDebit:0.00}, TotalCredit={totalCredit:0.00}.");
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
            throw new InvalidStateTransitionException($"Invalid sales order transition: {current} -> {next}.");
        }
    }

    public static void ValidateThreeWayMatch(
        PurchaseOrder po,
        IReadOnlyList<VendorInvoiceLine> invoiceLines)
    {
        if (po.Status is PurchaseOrderStatus.Draft or PurchaseOrderStatus.Closed)
        {
            throw new ThreeWayMatchException($"Purchase order {po.PoNo} is in invalid status '{po.Status}' for invoicing.");
        }
        if (invoiceLines.Count == 0)
        {
            throw new ThreeWayMatchException("Vendor invoice must have at least one line.");
        }

        var poLineMap = po.Lines.ToDictionary(l => l.Sku, StringComparer.OrdinalIgnoreCase);
        foreach (var invLine in invoiceLines)
        {
            if (invLine.Quantity <= 0)
            {
                throw new ThreeWayMatchException($"Invoice quantity for '{invLine.Sku}' must be positive.");
            }
            if (!poLineMap.TryGetValue(invLine.Sku, out var poLine))
            {
                throw new ThreeWayMatchException($"SKU '{invLine.Sku}' does not exist on PO '{po.PoNo}'.");
            }

            int unbilledReceived = poLine.ReceivedQty - poLine.InvoicedQty;
            if (invLine.Quantity > unbilledReceived)
            {
                throw new ThreeWayMatchException(
                    $"3-Way Match failed for '{invLine.Sku}': invoice qty {invLine.Quantity} exceeds unbilled received qty {unbilledReceived}.");
            }

            decimal maxAllowedUnitCost = Math.Round(poLine.UnitCost * (1m + PriceToleranceRatio), 2, MidpointRounding.AwayFromZero);
            if (invLine.UnitCost < 0m || invLine.UnitCost > maxAllowedUnitCost)
            {
                throw new ThreeWayMatchException(
                    $"3-Way Match price mismatch for '{invLine.Sku}': invoice cost {invLine.UnitCost:0.00} exceeds PO cost {poLine.UnitCost:0.00} (+5% tolerance).");
            }
        }
    }
}
