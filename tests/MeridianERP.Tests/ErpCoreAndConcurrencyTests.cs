using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Xml.Linq;
using MeridianERP.Api;
using MeridianERP.Core.Abstractions;
using MeridianERP.Core.Domain;
using MeridianERP.Infrastructure;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeridianERP.Tests;

internal static class ErpBehaviorAssertions
{
    public static void AssertSeededTrialBalanceIsBalanced(IErpService erp)
    {
        var tb = erp.GetTrialBalance();
        Assert.NotEmpty(tb);
        Assert.Equal(tb.Sum(r => r.TotalDebit), tb.Sum(r => r.TotalCredit));
    }

    public static void AssertOrderToCashFullLifecycle(IErpService erp)
    {
        var before = erp.GetStockBalances("IST-MRK").First(b => b.Sku == "MR-1042");

        var so = erp.CreateSalesOrder("Atlas Bilişim A.Ş.", "IST-MRK", [("MR-1042", 4)]);
        Assert.Equal(SalesOrderStatus.Draft, so.Status);

        so = erp.ConfirmSalesOrder(so.OrderNo);
        var reservedBal = erp.GetStockBalances("IST-MRK").First(b => b.Sku == "MR-1042");
        Assert.Equal(before.OnHand, reservedBal.OnHand);
        Assert.Equal(before.Reserved + 4, reservedBal.Reserved);
        Assert.Equal(before.Available - 4, reservedBal.Available);

        so = erp.ShipSalesOrder(so.OrderNo);
        var shippedBal = erp.GetStockBalances("IST-MRK").First(b => b.Sku == "MR-1042");
        Assert.Equal(before.OnHand - 4, shippedBal.OnHand);
        Assert.Equal(before.Reserved, shippedBal.Reserved);

        so = erp.InvoiceSalesOrder(so.OrderNo);
        Assert.Equal(SalesOrderStatus.Invoiced, so.Status);

        var tb = erp.GetTrialBalance();
        Assert.Equal(tb.Sum(r => r.TotalDebit), tb.Sum(r => r.TotalCredit));
        Assert.Contains(tb, r => r.AccountCode == "600" && r.TotalCredit == so.TotalNet);
        Assert.Contains(tb, r => r.AccountCode == "391" && r.TotalCredit == so.TotalVat);
        Assert.Contains(tb, r => r.AccountCode == "120" && r.TotalDebit == so.TotalGross);
        Assert.Contains(tb, r => r.AccountCode == "621" && r.TotalDebit == 4m * 450m);
    }

    public static void AssertThreeWayMatch(IErpService erp)
    {
        var po = erp.CreatePurchaseOrder("Tekno Tedarik A.Ş.", "ANK-SUB", [("MR-1048", 5, 2250m, 0.20m)]);
        po = erp.ApprovePurchaseOrder(po.PoNo);
        Assert.Equal(PurchaseOrderStatus.Approved, po.Status);

        erp.ReceivePurchaseOrder(po.PoNo, [new GoodsReceiptLine("MR-1048", 3)]);
        var partialPo = erp.GetPurchaseOrders().First(p => p.PoNo == po.PoNo);
        Assert.Equal(PurchaseOrderStatus.PartiallyReceived, partialPo.Status);

        Assert.Throws<ThreeWayMatchException>(() =>
            erp.PostVendorInvoice(po.PoNo, "FAT-OVER", [new VendorInvoiceLine("MR-1048", 4, 2250m, 0.20m)]));

        var inv = erp.PostVendorInvoice(po.PoNo, "FAT-OK", [new VendorInvoiceLine("MR-1048", 3, 900m, 0.20m)]);
        Assert.Equal(2700m, inv.TotalNet);
        Assert.Equal(540m, inv.TotalVat);
        Assert.Equal(3240m, inv.TotalGross);

        var tb = erp.GetTrialBalance();
        var grir = tb.FirstOrDefault(r => r.AccountCode == "327");
        Assert.NotNull(grir);
        Assert.Equal(0m, grir!.NetBalance);
    }

    public static async Task AssertConcurrentConfirmNeverOversells(IErpService erp)
    {
        erp.UpsertProduct(new Product("LAST-1", "Son Adet Ürün", "Test", 1000m, 500m, 0.20m, 1));
        erp.AdjustStock("IST-MRK", "LAST-1", 1, "INIT-1", "Tek adet");

        var draftOrderNos = Enumerable.Range(0, 10)
            .Select(i => erp.CreateSalesOrder($"Müşteri-{i}", "IST-MRK", [("LAST-1", 1)]).OrderNo)
            .ToList();

        var tasks = draftOrderNos.Select(no => Task.Run(() =>
        {
            try
            {
                erp.ConfirmSalesOrder(no);
                return true;
            }
            catch (InsufficientStockException)
            {
                return false;
            }
            catch (ConcurrencyConflictException)
            {
                return false;
            }
        })).ToArray();

        var results = await Task.WhenAll(tasks);
        Assert.Equal(1, results.Count(ok => ok));
        Assert.Equal(9, results.Count(ok => !ok));

        var bal = erp.GetStockBalances("IST-MRK").First(b => b.Sku == "LAST-1");
        Assert.Equal(1, bal.OnHand);
        Assert.Equal(1, bal.Reserved);
        Assert.Equal(0, bal.Available);
    }
}

public sealed class ErpCoreAndConcurrencyTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public ErpCoreAndConcurrencyTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"meridian_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "test.db");
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private SqliteErpService CreateSeeded()
    {
        var erp = new SqliteErpService(_dbPath);
        erp.EnsureSeeded();
        return erp;
    }

    [Fact]
    public void SeededTrialBalance_IsBalanced() =>
        ErpBehaviorAssertions.AssertSeededTrialBalanceIsBalanced(CreateSeeded());

    [Fact]
    public void OrderToCash_FullLifecycle_ReservesShipsInvoicesAndBalancesLedger() =>
        ErpBehaviorAssertions.AssertOrderToCashFullLifecycle(CreateSeeded());

    [Fact]
    public void CancelConfirmedOrder_ReleasesReservation()
    {
        var erp = CreateSeeded();
        var before = erp.GetStockBalances("IST-MRK").First(b => b.Sku == "MR-1042");

        var so = erp.CreateSalesOrder("Deneme Ltd.", "IST-MRK", [("MR-1042", 5)]);
        erp.ConfirmSalesOrder(so.OrderNo);
        erp.CancelSalesOrder(so.OrderNo);

        var after = erp.GetStockBalances("IST-MRK").First(b => b.Sku == "MR-1042");
        Assert.Equal(before.OnHand, after.OnHand);
        Assert.Equal(before.Reserved, after.Reserved);
        Assert.Equal(before.Available, after.Available);
    }

    [Fact]
    public void ProcureToPay_ThreeWayMatch_ClearsGrIrAndRejectsOverInvoice() =>
        ErpBehaviorAssertions.AssertThreeWayMatch(CreateSeeded());

    [Fact]
    public void WarehouseTransfer_ConservesGlobalInventory()
    {
        var erp = CreateSeeded();
        var beforeTotal = erp.GetStockBalances().Where(b => b.Sku == "MR-1042").Sum(b => b.OnHand);
        var (src, dst) = erp.TransferStock("IST-MRK", "ANK-SUB", "MR-1042", 5, "TRF-1");
        var afterTotal = erp.GetStockBalances().Where(b => b.Sku == "MR-1042").Sum(b => b.OnHand);

        Assert.Equal(beforeTotal, afterTotal);
        Assert.Equal(29, src.OnHand);
        Assert.Equal(19, dst.OnHand);
    }

    [Fact]
    public void JournalEntry_RejectsUnbalancedAndSupportsReversal()
    {
        var erp = CreateSeeded();
        Assert.Throws<UnbalancedJournalException>(() =>
            erp.PostManualJournalEntry("MAN-1", "Hatalı fiş",
            [
                new JournalLine("100", 500m, 0m, "Kasa"),
                new JournalLine("102", 0m, 400m, "Banka")
            ]));

        var ok = erp.PostManualJournalEntry("MAN-2", "Kasa bankaya yatırma",
        [
            new JournalLine("102", 1200m, 0m, "Banka girişi"),
            new JournalLine("100", 0m, 1200m, "Kasa çıkışı")
        ]);
        var rev = erp.ReverseJournalEntry(ok.EntryNo, "Hatalı tutar iptali");
        Assert.True(rev.IsReversal);

        var cash = erp.GetTrialBalance().First(r => r.AccountCode == "100");
        Assert.Equal(0m, cash.NetBalance);
    }

    [Fact]
    public Task ConcurrentConfirmOrders_NeverOversellsLastUnit() =>
        ErpBehaviorAssertions.AssertConcurrentConfirmNeverOversells(CreateSeeded());

    [Fact]
    public async Task HttpApi_JwtRbacIdempotencyAndUblExport_WorksEndToEnd()
    {
        var app = MeridianApiHost.BuildApp([], dbPath: _dbPath, listenUrl: "http://127.0.0.1:0");
        await app.StartAsync();
        try
        {
            var baseUrl = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            using var http = new HttpClient { BaseAddress = new Uri(baseUrl) };

            // Yetkisiz erişim 401 dönmeli
            var unauth = await http.GetAsync("/api/sales-orders");
            Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

            // Depo rolü satış siparişi açamamalı (403)
            var depoLogin = await http.PostAsJsonAsync("/api/auth/login", new { username = "depo", password = "MeridianDepo!2026" });
            depoLogin.EnsureSuccessStatusCode();
            string depoToken = JsonDocument.Parse(await depoLogin.Content.ReadAsStringAsync()).RootElement.GetProperty("token").GetString()!;
            using (var deniedReq = new HttpRequestMessage(HttpMethod.Post, "/api/sales-orders"))
            {
                deniedReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", depoToken);
                deniedReq.Content = JsonContent.Create(new { customerName = "X", warehouseCode = "IST-MRK", lines = new[] { new { sku = "MR-1042", quantity = 1 } } });
                var deniedResp = await http.SendAsync(deniedReq);
                Assert.Equal(HttpStatusCode.Forbidden, deniedResp.StatusCode);
            }

            // Admin rolü giriş + idempotent onay + sevk + fatura + UBL-TR XML
            var adminLogin = await http.PostAsJsonAsync("/api/auth/login", new { username = "admin", password = "MeridianAdmin!2026" });
            adminLogin.EnsureSuccessStatusCode();
            string adminToken = JsonDocument.Parse(await adminLogin.Content.ReadAsStringAsync()).RootElement.GetProperty("token").GetString()!;
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

            var createResp = await http.PostAsJsonAsync("/api/sales-orders", new
            {
                customerName = "API Müşteri A.Ş.",
                warehouseCode = "IST-MRK",
                lines = new[] { new { sku = "MR-1042", quantity = 2 } }
            });
            Assert.Equal(HttpStatusCode.OK, createResp.StatusCode);
            var orderNo = JsonDocument.Parse(await createResp.Content.ReadAsStringAsync()).RootElement.GetProperty("orderNo").GetString()!;

            const string idemKey = "confirm-req-abc-123";
            using var req1 = new HttpRequestMessage(HttpMethod.Post, $"/api/sales-orders/{orderNo}/confirm");
            req1.Headers.Add("Idempotency-Key", idemKey);
            Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(req1)).StatusCode);

            using var req2 = new HttpRequestMessage(HttpMethod.Post, $"/api/sales-orders/{orderNo}/confirm");
            req2.Headers.Add("Idempotency-Key", idemKey);
            Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(req2)).StatusCode);

            var stocks = await http.GetFromJsonAsync<List<StockBalance>>("/api/stocks?warehouseCode=IST-MRK");
            Assert.Equal(2, stocks!.First(s => s.Sku == "MR-1042").Reserved);

            Assert.Equal(HttpStatusCode.OK, (await http.PostAsync($"/api/sales-orders/{orderNo}/ship", null)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await http.PostAsync($"/api/sales-orders/{orderNo}/invoice", null)).StatusCode);

            string ublXml = await http.GetStringAsync($"/api/sales-orders/{orderNo}/efatura.xml");
            XDocument doc = XDocument.Parse(ublXml);
            XNamespace cbc = "urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2";
            Assert.Equal("TR1.2", doc.Root!.Element(cbc + "CustomizationID")?.Value);
            Assert.Equal("TICARIFATURA", doc.Root!.Element(cbc + "ProfileID")?.Value);

            string ublHtml = await http.GetStringAsync($"/api/sales-orders/{orderNo}/efatura.html");
            Assert.Contains("API Müşteri A.Ş.", WebUtility.HtmlDecode(ublHtml));
        }
        finally
        {
            await app.StopAsync();
        }
    }
}
