using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using MeridianERP.Core.Domain;

namespace MeridianERP.Core.Export;

/// <summary>
/// Faturalanmış satış siparişlerinden GİB UBL-TR 1.2 uyumlu XML ve HTML önizleme üretir.
/// </summary>
public static class SalesOrderUblExporter
{
    private static readonly XNamespace NsInvoice = "urn:oasis:names:specification:ubl:schema:xsd:Invoice-2";
    private static readonly XNamespace NsCac = "urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2";
    private static readonly XNamespace NsCbc = "urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2";
    private static readonly XNamespace NsExt = "urn:oasis:names:specification:ubl:schema:xsd:CommonExtensionComponents-2";

    public const string DefaultSupplierVkn = "3230512384";
    public const string DefaultSupplierName = "Meridian Tedarik A.Ş.";
    public const string DefaultCustomerVkn = "1234567890";

    public static string BuildGibInvoiceId(SalesOrder order)
    {
        var digits = new string(order.OrderNo.Where(char.IsAsciiDigit).ToArray());
        if (!long.TryParse(digits, out long seq) || seq <= 0)
        {
            seq = 1;
        }
        return $"MRD{order.CreatedAtUtc:yyyy}{seq % 1_000_000_000:D9}";
    }

    public static Guid BuildDeterministicEttn(string orderNo)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"meridian-erp:{orderNo}"));
        Span<byte> g = stackalloc byte[16];
        hash.AsSpan(0, 16).CopyTo(g);
        g[7] = (byte)((g[7] & 0x0F) | 0x40);
        g[8] = (byte)((g[8] & 0x3F) | 0x80);
        return new Guid(g);
    }

    public static string GenerateUblXml(SalesOrder order, IReadOnlyDictionary<string, Product> productMap)
    {
        ArgumentNullException.ThrowIfNull(order);
        if (order.Status != SalesOrderStatus.Invoiced)
        {
            throw new InvalidStateTransitionException(
                $"{order.OrderNo} numaralı sipariş '{TurkishLabels.SalesStatus(order.Status)}' durumunda; e-Fatura XML için siparişin 'Faturalandı' olması gerekir.");
        }

        string invoiceId = BuildGibInvoiceId(order);
        Guid ettn = BuildDeterministicEttn(order.OrderNo);
        DateTime localDt = order.CreatedAtUtc.ToLocalTime();

        var lineData = order.Lines.Select((line, idx) =>
        {
            decimal net = Math.Round(line.UnitPrice * line.Quantity, 2, MidpointRounding.AwayFromZero);
            decimal vat = Math.Round(net * line.VatRate, 2, MidpointRounding.AwayFromZero);
            decimal vatPct = Math.Round(line.VatRate * 100m, 2, MidpointRounding.AwayFromZero);
            string name = productMap.TryGetValue(line.Sku, out var prod) ? prod.Name : line.Sku;
            return (LineNo: idx + 1, line.Sku, Name: name, line.Quantity, line.UnitPrice, Net: net, VatPct: vatPct, Vat: vat);
        }).ToList();

        var vatGroups = lineData
            .GroupBy(x => x.VatPct)
            .OrderBy(g => g.Key)
            .Select(g =>
            {
                decimal taxable = g.Sum(x => x.Net);
                decimal vatAmt = Math.Round(taxable * g.Key / 100m, 2, MidpointRounding.AwayFromZero);
                return (VatPct: g.Key, Taxable: taxable, Vat: vatAmt);
            })
            .ToList();

        decimal totalNet = lineData.Sum(x => x.Net);
        decimal totalVat = vatGroups.Sum(x => x.Vat);
        decimal totalGross = totalNet + totalVat;

        var root = new XElement(
            NsInvoice + "Invoice",
            new XAttribute(XNamespace.Xmlns + "cac", NsCac),
            new XAttribute(XNamespace.Xmlns + "cbc", NsCbc),
            new XAttribute(XNamespace.Xmlns + "ext", NsExt),
            new XElement(NsExt + "UBLExtensions",
                new XElement(NsExt + "UBLExtension",
                    new XElement(NsExt + "ExtensionContent"))),
            Cbc("UBLVersionID", "2.1"),
            Cbc("CustomizationID", "TR1.2"),
            Cbc("ProfileID", "TICARIFATURA"),
            Cbc("ID", invoiceId),
            Cbc("CopyIndicator", "false"),
            Cbc("UUID", ettn.ToString("D")),
            Cbc("IssueDate", localDt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            Cbc("IssueTime", localDt.ToString("HH:mm:ss", CultureInfo.InvariantCulture)),
            Cbc("InvoiceTypeCode", "SATIS"),
            Cbc("Note", $"Meridian ERP satış siparişi {order.OrderNo} üzerinden üretildi."),
            Cbc("DocumentCurrencyCode", "TRY"),
            Cbc("LineCountNumeric", lineData.Count.ToString(CultureInfo.InvariantCulture)),
            BuildParty("AccountingSupplierParty", DefaultSupplierVkn, DefaultSupplierName, "Kozyatağı", "Kadıköy", "İstanbul"),
            BuildParty("AccountingCustomerParty", DefaultCustomerVkn, order.CustomerName, "Merkez", "Merkez", "Türkiye"),
            BuildTaxTotal(totalVat, vatGroups),
            new XElement(
                NsCac + "LegalMonetaryTotal",
                Amount("LineExtensionAmount", totalNet),
                Amount("TaxExclusiveAmount", totalNet),
                Amount("TaxInclusiveAmount", totalGross),
                Amount("AllowanceTotalAmount", 0m),
                Amount("PayableAmount", totalGross)));

        foreach (var l in lineData)
        {
            root.Add(new XElement(
                NsCac + "InvoiceLine",
                Cbc("ID", l.LineNo.ToString(CultureInfo.InvariantCulture)),
                new XElement(NsCbc + "InvoicedQuantity", new XAttribute("unitCode", "C62"), l.Quantity.ToString(CultureInfo.InvariantCulture)),
                Amount("LineExtensionAmount", l.Net),
                new XElement(NsCac + "TaxTotal",
                    Amount("TaxAmount", l.Vat),
                    new XElement(NsCac + "TaxSubtotal",
                        Amount("TaxableAmount", l.Net),
                        Amount("TaxAmount", l.Vat),
                        Cbc("Percent", Fmt2(l.VatPct)),
                        new XElement(NsCac + "TaxCategory",
                            new XElement(NsCac + "TaxScheme", Cbc("Name", "KDV"), Cbc("TaxTypeCode", "0015"))))),
                new XElement(NsCac + "Item",
                    Cbc("Name", l.Name),
                    new XElement(NsCac + "SellersItemIdentification", Cbc("ID", l.Sku))),
                new XElement(NsCac + "Price", Amount("PriceAmount", l.UnitPrice))));
        }

        var doc = new XDocument(new XDeclaration("1.0", "UTF-8", null), root);
        return doc.Declaration + Environment.NewLine + doc.ToString(SaveOptions.None);
    }

    public static string GenerateHtmlPreview(SalesOrder order, IReadOnlyDictionary<string, Product> productMap)
    {
        if (order.Status != SalesOrderStatus.Invoiced)
        {
            throw new InvalidStateTransitionException(
                $"{order.OrderNo} numaralı sipariş '{TurkishLabels.SalesStatus(order.Status)}' durumunda; e-Fatura önizlemesi için siparişin 'Faturalandı' olması gerekir.");
        }

        var tr = CultureInfo.GetCultureInfo("tr-TR");
        string E(string s) => WebUtility.HtmlEncode(s);
        string invoiceId = BuildGibInvoiceId(order);
        Guid ettn = BuildDeterministicEttn(order.OrderNo);

        var rows = new StringBuilder();
        foreach (var l in order.Lines)
        {
            decimal net = Math.Round(l.UnitPrice * l.Quantity, 2, MidpointRounding.AwayFromZero);
            decimal vat = Math.Round(net * l.VatRate, 2, MidpointRounding.AwayFromZero);
            string name = productMap.TryGetValue(l.Sku, out var p) ? p.Name : l.Sku;
            rows.AppendLine($"""
                <tr>
                  <td>{E(l.Sku)}</td>
                  <td>{E(name)}</td>
                  <td class="num">{l.Quantity}</td>
                  <td class="num">{l.UnitPrice.ToString("N2", tr)} TRY</td>
                  <td class="num">%{Math.Round(l.VatRate * 100m, 0)}</td>
                  <td class="num">{vat.ToString("N2", tr)} TRY</td>
                  <td class="num">{net.ToString("N2", tr)} TRY</td>
                </tr>
                """);
        }

        return $$"""
<!DOCTYPE html>
<html lang="tr">
<head>
  <meta charset="utf-8" />
  <title>e-Fatura {{E(invoiceId)}} ({{E(order.OrderNo)}})</title>
  <style>
    body { font-family:"Segoe UI",Arial,sans-serif; margin:28px; color:#0f172a; font-size:13px; }
    .box { max-width:900px; margin:0 auto; border:1px solid #cbd5e1; padding:24px; }
    .head { display:flex; justify-content:space-between; border-bottom:2px solid #0f172a; padding-bottom:12px; margin-bottom:16px; }
    .parties { display:grid; grid-template-columns:1fr 1fr; gap:14px; margin-bottom:16px; }
    .card { border:1px solid #e2e8f0; padding:12px; background:#f8fafc; }
    table { width:100%; border-collapse:collapse; margin-top:12px; }
    th, td { border:1px solid #cbd5e1; padding:8px; text-align:left; }
    th { background:#f1f5f9; }
    .num { text-align:right; font-variant-numeric:tabular-nums; }
    .tot { width:340px; margin-left:auto; margin-top:16px; }
  </style>
</head>
<body>
  <div class="box">
    <div class="head">
      <div>
        <h2 style="margin:0;">TICARIFATURA (SATIS)</h2>
        <div>ETTN: {{ettn:D}}</div>
        <div>Sipariş Ref: {{E(order.OrderNo)}}</div>
      </div>
      <div style="text-align:right;">
        <div><strong>Fatura No:</strong> {{E(invoiceId)}}</div>
        <div><strong>Tarih:</strong> {{order.CreatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}}</div>
      </div>
    </div>
    <div class="parties">
      <div class="card"><strong>Düzenleyen:</strong><br/>{{E(DefaultSupplierName)}}<br/>VKN: {{DefaultSupplierVkn}}</div>
      <div class="card"><strong>Alıcı:</strong><br/>{{E(order.CustomerName)}}<br/>VKN: {{DefaultCustomerVkn}}<br/>Depo: {{E(order.WarehouseCode)}}</div>
    </div>
    <table>
      <thead><tr><th>SKU</th><th>Ürün</th><th class="num">Adet</th><th class="num">Birim Fiyat</th><th class="num">KDV %</th><th class="num">KDV</th><th class="num">Net Tutar</th></tr></thead>
      <tbody>{{rows}}</tbody>
    </table>
    <table class="tot">
      <tr><th>Mal Hizmet Toplam (Net)</th><td class="num">{{order.TotalNet.ToString("N2", tr)}} TRY</td></tr>
      <tr><th>Hesaplanan KDV</th><td class="num">{{order.TotalVat.ToString("N2", tr)}} TRY</td></tr>
      <tr><th><strong>Ödenecek Toplam</strong></th><td class="num"><strong>{{order.TotalGross.ToString("N2", tr)}} TRY</strong></td></tr>
    </table>
  </div>
</body>
</html>
""";
    }

    private static XElement BuildParty(string wrapper, string vkn, string name, string taxOffice, string district, string city) =>
        new(NsCac + wrapper,
            new XElement(NsCac + "Party",
                new XElement(NsCac + "PartyIdentification",
                    new XElement(NsCbc + "ID", new XAttribute("schemeID", "VKN"), vkn)),
                new XElement(NsCac + "PartyName", Cbc("Name", name)),
                new XElement(NsCac + "PostalAddress",
                    Cbc("StreetName", "-"),
                    Cbc("CitySubdivisionName", district),
                    Cbc("CityName", city),
                    new XElement(NsCac + "Country", Cbc("IdentificationCode", "TR"), Cbc("Name", "Türkiye"))),
                new XElement(NsCac + "PartyTaxScheme",
                    new XElement(NsCac + "TaxScheme", Cbc("Name", taxOffice)))));

    private static XElement BuildTaxTotal(decimal totalVat, IEnumerable<(decimal VatPct, decimal Taxable, decimal Vat)> groups)
    {
        var tt = new XElement(NsCac + "TaxTotal", Amount("TaxAmount", totalVat));
        foreach (var g in groups)
        {
            tt.Add(new XElement(NsCac + "TaxSubtotal",
                Amount("TaxableAmount", g.Taxable),
                Amount("TaxAmount", g.Vat),
                Cbc("Percent", Fmt2(g.VatPct)),
                new XElement(NsCac + "TaxCategory",
                    new XElement(NsCac + "TaxScheme", Cbc("Name", "KDV"), Cbc("TaxTypeCode", "0015")))));
        }
        return tt;
    }

    private static XElement Cbc(string name, string value) => new(NsCbc + name, value);
    private static XElement Amount(string name, decimal value) => new(NsCbc + name, new XAttribute("currencyID", "TRY"), Fmt2(value));
    private static string Fmt2(decimal value) => value.ToString("0.00", CultureInfo.InvariantCulture);
}
