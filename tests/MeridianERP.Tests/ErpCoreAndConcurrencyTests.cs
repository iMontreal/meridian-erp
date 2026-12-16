using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MeridianERP.Api;
using MeridianERP.Core.Domain;
using MeridianERP.Infrastructure;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MeridianERP.Tests;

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
    public void SeededTrialBalance_IsBalanced()
    {
        var erp = CreateSeeded();
        var tb = erp.GetTrialBalance();
        Assert.NotEmpty(tb);
        Assert.Equal(tb.Sum(r => r.TotalDebit), tb.Sum(r => r.TotalCredit));
    }

    [Fact]
    public void OrderToCash_FullLifecycle_ReservesShipsInvoicesAndBalancesLedger()
    {
        var erp = CreateSeeded();
        var before = erp.GetStockBalances("IST-MRK").First(b => b.Sku == "MR-1042");

        var so = erp.CreateSalesOrder("Kuzey A.Ş.", "IST-MRK", [("MR-1042", 4)]);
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

    [Fact]
    public void CancelConfirmedOrder_ReleasesReservation()
    {
        var erp = CreateSeeded();
        var before = erp.GetStockBalances("IST-MRK").First(b => b.Sku == "MR-1043");
        var so = erp.CreateSalesOrder("İptal Test", "IST-MRK", [("MR-1043", 3)]);
        erp.ConfirmSalesOrder(so.OrderNo);
        erp.CancelSalesOrder(so.OrderNo);

        var after = erp.GetStockBalances("IST-MRK").First(b => b.Sku == "MR-1043");
        Assert.Equal(before.OnHand, after.OnHand);
        Assert.Equal(before.Reserved, after.Reserved);
        Assert.Equal(before.Available, after.Available);
    }

    [Fact]
    public void ProcureToPay_ThreeWayMatch_ClearsGrIrAndRejectsOverInvoice()
    {
        var erp = CreateSeeded();
        var po = erp.CreatePurchaseOrder("Tekno Tedarik", "IST-MRK", [("MR-1042", 10, 450m, 0.20m)]);
        po = erp.ApprovePurchaseOrder(po.PoNo);
        Assert.Equal(PurchaseOrderStatus.Approved, po.Status);

        erp.ReceivePurchaseOrder(po.PoNo, [new GoodsReceiptLine("MR-1042", 6)]);
        var partialPo = erp.GetPurchaseOrders().First(p => p.PoNo == po.PoNo);
        Assert.Equal(PurchaseOrderStatus.PartiallyReceived, partialPo.Status);

        // Over-invoicing beyond received quantity (6) must be blocked by 3-way match.
        Assert.Throws<ThreeWayMatchException>(() =>
            erp.PostVendorInvoice(po.PoNo, "F-ERR-1", [new VendorInvoiceLine("MR-1042", 7, 450m, 0.20m)]));

        var inv = erp.PostVendorInvoice(po.PoNo, "F-OK-1", [new VendorInvoiceLine("MR-1042", 6, 450m, 0.20m)]);
        Assert.Equal(2700m, inv.TotalNet);
        Assert.Equal(540m, inv.TotalVat);
        Assert.Equal(3240m, inv.TotalGross);

        // GR/IR clearing account 327 must net to zero once received goods are invoiced.
        var grir = erp.GetTrialBalance().FirstOrDefault(r => r.AccountCode == "327");
        Assert.NotNull(grir);
        Assert.Equal(0m, grir!.NetBalance);
    }

    [Fact]
    public void WarehouseTransfer_ConservesGlobalInventory()
    {
        var erp = CreateSeeded();
        var beforeTotal = erp.GetStockBalances().Where(b => b.Sku == "MR-1042").Sum(b => b.OnHand);
        var (src, dst) = erp.TransferStock("IST-MRK", "ANK-SUB", "MR-1042", 5, "TRF-100");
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
                new JournalLine("100", 100m, 0m),
                new JournalLine("102", 0m, 90m)
            ]));

        var posted = erp.PostManualJournalEntry("MAN-2", "Kasa bankaya yatırma",
        [
            new JournalLine("102", 500m, 0m),
            new JournalLine("100", 0m, 500m)
        ]);
        var rev = erp.ReverseJournalEntry(posted.EntryNo, "Düzeltme");
        Assert.True(rev.IsReversal);

        var cash = erp.GetTrialBalance().First(r => r.AccountCode == "100");
        Assert.Equal(0m, cash.NetBalance);
    }

    [Fact]
    public async Task ConcurrentConfirmOrders_NeverOversellsLastUnit()
    {
        var erp = new SqliteErpService(_dbPath);
        erp.EnsureSeeded();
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

    [Fact]
    public async Task HttpApi_IdempotencyKey_PreventsDoubleReservation()
    {
        var app = MeridianApiHost.BuildApp([], dbPath: _dbPath, listenUrl: "http://127.0.0.1:0");
        await app.StartAsync();
        try
        {
            var baseUrl = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            using var http = new HttpClient { BaseAddress = new Uri(baseUrl) };

            var createResp = await http.PostAsJsonAsync("/api/sales-orders", new
            {
                customerName = "API Müşteri",
                warehouseCode = "IST-MRK",
                lines = new[] { new { sku = "MR-1042", quantity = 2 } }
            });
            Assert.Equal(HttpStatusCode.OK, createResp.StatusCode);
            using var doc = JsonDocument.Parse(await createResp.Content.ReadAsStringAsync());
            var orderNo = doc.RootElement.GetProperty("orderNo").GetString()!;

            const string idemKey = "confirm-req-abc-123";
            using var req1 = new HttpRequestMessage(HttpMethod.Post, $"/api/sales-orders/{orderNo}/confirm");
            req1.Headers.Add("Idempotency-Key", idemKey);
            var r1 = await http.SendAsync(req1);
            Assert.Equal(HttpStatusCode.OK, r1.StatusCode);

            using var req2 = new HttpRequestMessage(HttpMethod.Post, $"/api/sales-orders/{orderNo}/confirm");
            req2.Headers.Add("Idempotency-Key", idemKey);
            var r2 = await http.SendAsync(req2);
            Assert.Equal(HttpStatusCode.OK, r2.StatusCode);

            var stocks = await http.GetFromJsonAsync<List<StockBalance>>("/api/stocks?warehouseCode=IST-MRK");
            var mr1042 = stocks!.First(s => s.Sku == "MR-1042");
            Assert.Equal(2, mr1042.Reserved);
        }
        finally
        {
            await app.StopAsync();
        }
    }
}
