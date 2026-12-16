using System.Globalization;
using System.Text.Json;
using MeridianERP.Core.Abstractions;
using MeridianERP.Core.Domain;
using MeridianERP.Core.Validation;
using Microsoft.Data.Sqlite;

namespace MeridianERP.Infrastructure;

/// ACID SQLite implementation of IErpService using WAL mode, optimistic RowVersion checks, and idempotency records.
public sealed class SqliteErpService : IErpService
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly string _connectionString;
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    public SqliteErpService(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
        {
            throw new ArgumentException("Veritabanı yolu boş olamaz.", nameof(databasePath));
        }

        var fullPath = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
            DefaultTimeout = 10
        };
        _connectionString = builder.ToString();
        InitializeSchema();
    }

    public static string DefaultDatabasePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MeridianERP-TR",
        "meridian.db");

    public void EnsureSeeded()
    {
        ExecuteWrite<object?>("seed-init", null, (conn, tx) =>
        {
            SeedAccountsLocked(conn, tx);

            using var checkCmd = conn.CreateCommand();
            checkCmd.Transaction = tx;
            checkCmd.CommandText = "SELECT COUNT(1) FROM Warehouses;";
            var whCount = Convert.ToInt32(checkCmd.ExecuteScalar());
            if (whCount > 0)
            {
                return null;
            }

            InsertWarehouseLocked(conn, tx, new Warehouse("IST-MRK", "İstanbul Merkez Depo", "İstanbul", true));
            InsertWarehouseLocked(conn, tx, new Warehouse("ANK-SUB", "Ankara Bölge Depo", "Ankara", true));

            var samples = new List<(Product Prod, int IstQty, int AnkQty)>
            {
                (new Product("MR-1042", "Kablosuz Mouse Pro", "Aksesuarlar", 799m, 450m, 0.20m, 12, "Tekno Tedarik A.Ş.", "Çift modlu ergonomik fare"), 34, 14),
                (new Product("MR-1043", "Mekanik Klavye TKL", "Aksesuarlar", 2899m, 1750m, 0.20m, 10, "Tekno Tedarik A.Ş.", "Hot-swap alüminyum gövde"), 8, 5),
                (new Product("MR-1044", "USB-C 7-in-1 Hub", "Adaptörler", 1599m, 920m, 0.20m, 8, "Bağlantı Ltd.", "100W PD + 4K60 HDMI"), 21, 9),
                (new Product("MR-1045", "27 QHD IPS Monitör", "Ekranlar", 10499m, 7600m, 0.20m, 6, "Görüntü Teknoloji", "165Hz sRGB %99"), 5, 2),
                (new Product("MR-1046", "Alüminyum Laptop Standı", "Aksesuarlar", 1249m, 640m, 0.20m, 12, "Tekno Tedarik A.Ş."), 42, 18),
                (new Product("MR-1047", "1080p Pro Webcam", "Kameralar", 2399m, 1450m, 0.20m, 8, "Görüntü Teknoloji"), 11, 4),
                (new Product("MR-1048", "Kondenser Masa Mikrofonu", "Ses Sistemleri", 3899m, 2300m, 0.20m, 6, "Ses Deposu"), 3, 2)
            };

            decimal totalOpeningValue = 0m;
            foreach (var (prod, istQty, ankQty) in samples)
            {
                InsertProductLocked(conn, tx, prod);
                SetOpeningStockLocked(conn, tx, "IST-MRK", prod, istQty);
                SetOpeningStockLocked(conn, tx, "ANK-SUB", prod, ankQty);
                totalOpeningValue += prod.CostPrice * (istQty + ankQty);
            }

            if (totalOpeningValue > 0m)
            {
                InsertJournalEntryLocked(conn, tx,
                    sourceType: "Opening",
                    sourceNo: "ACILIS-001",
                    description: "Açılış envanter sermaye kaydı",
                    lines:
                    [
                        new JournalLine("153", totalOpeningValue, 0m, "Açılış ticari mal mevcudu"),
                        new JournalLine("500", 0m, totalOpeningValue, "Kuruluş sermaye karşılığı")
                    ]);
            }

            return null;
        });
    }

    public IReadOnlyList<Warehouse> GetWarehouses() => ExecuteRead(conn =>
    {
        var list = new List<Warehouse>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Code, Name, City, IsActive FROM Warehouses ORDER BY Code;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new Warehouse(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt32(3) == 1));
        }
        return list;
    });

    public Warehouse UpsertWarehouse(Warehouse warehouse)
    {
        if (string.IsNullOrWhiteSpace(warehouse.Code) || string.IsNullOrWhiteSpace(warehouse.Name))
        {
            throw new ValidationException("Depo kodu ve depo adı zorunludur.");
        }

        return ExecuteWrite("upsert-warehouse", null, (conn, tx) =>
        {
            var normalized = warehouse with { Code = warehouse.Code.Trim().ToUpperInvariant(), Name = warehouse.Name.Trim(), City = warehouse.City.Trim() };
            InsertWarehouseLocked(conn, tx, normalized);
            return normalized;
        });
    }

    public IReadOnlyList<Product> GetProducts() => ExecuteRead(conn =>
    {
        var list = new List<Product>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Sku, Name, Category, UnitPrice, CostPrice, VatRate, ReorderAt, DefaultSupplier, Description FROM Products ORDER BY Sku;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(ReadProduct(r));
        }
        return list;
    });

    public Product UpsertProduct(Product product)
    {
        if (string.IsNullOrWhiteSpace(product.Sku) || string.IsNullOrWhiteSpace(product.Name))
        {
            throw new ValidationException("Stok kodu (SKU) ve ürün adı zorunludur.");
        }
        if (product.UnitPrice < 0m || product.CostPrice < 0m || product.VatRate < 0m || product.VatRate > 1m || product.ReorderAt < 0)
        {
            throw new ValidationException("Ürün fiyatları, KDV oranı [0..1] ve kritik stok eşiği geçerli pozitif/sıfır değerler olmalıdır.");
        }

        return ExecuteWrite("upsert-product", null, (conn, tx) =>
        {
            var normalized = product with { Sku = product.Sku.Trim().ToUpperInvariant(), Name = product.Name.Trim(), Category = product.Category.Trim() };
            InsertProductLocked(conn, tx, normalized);
            return normalized;
        });
    }

    public IReadOnlyList<StockBalance> GetStockBalances(string? warehouseCode = null) => ExecuteRead(conn =>
    {
        var list = new List<StockBalance>();
        using var cmd = conn.CreateCommand();
        if (string.IsNullOrWhiteSpace(warehouseCode))
        {
            cmd.CommandText = "SELECT WarehouseCode, Sku, OnHand, Reserved, RowVersion FROM StockBalances ORDER BY WarehouseCode, Sku;";
        }
        else
        {
            cmd.CommandText = "SELECT WarehouseCode, Sku, OnHand, Reserved, RowVersion FROM StockBalances WHERE WarehouseCode = @w ORDER BY Sku;";
            cmd.Parameters.AddWithValue("@w", warehouseCode.Trim().ToUpperInvariant());
        }
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new StockBalance(r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4)));
        }
        return list;
    });

    public IReadOnlyList<StockMovement> GetStockMovements(string? sku = null, int limit = 200) => ExecuteRead(conn =>
    {
        var list = new List<StockMovement>();
        using var cmd = conn.CreateCommand();
        var safeLimit = Math.Clamp(limit, 1, 1000);
        if (string.IsNullOrWhiteSpace(sku))
        {
            cmd.CommandText = "SELECT Id, CreatedAtUtc, WarehouseCode, Sku, MovementType, QuantityDelta, ReservedDelta, ReferenceNo, Note FROM StockMovements ORDER BY Id DESC LIMIT @lim;";
        }
        else
        {
            cmd.CommandText = "SELECT Id, CreatedAtUtc, WarehouseCode, Sku, MovementType, QuantityDelta, ReservedDelta, ReferenceNo, Note FROM StockMovements WHERE Sku = @sku ORDER BY Id DESC LIMIT @lim;";
            cmd.Parameters.AddWithValue("@sku", sku.Trim().ToUpperInvariant());
        }
        cmd.Parameters.AddWithValue("@lim", safeLimit);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new StockMovement(
                r.GetInt64(0),
                DateTime.Parse(r.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                r.GetString(2),
                r.GetString(3),
                (MovementType)r.GetInt32(4),
                r.GetInt32(5),
                r.GetInt32(6),
                r.GetString(7),
                r.GetString(8)));
        }
        return list;
    });

    public StockBalance AdjustStock(string warehouseCode, string sku, int delta, string referenceNo, string note, string? idempotencyKey = null)
    {
        if (delta == 0)
        {
            throw new ValidationException("Stok düzeltme miktarı sıfır olamaz.");
        }

        var w = NormalizeKey(warehouseCode, "WarehouseCode");
        var s = NormalizeKey(sku, "Sku");

        return ExecuteWrite("adjust-stock", idempotencyKey, (conn, tx) =>
        {
            EnsureWarehouseExistsLocked(conn, tx, w);
            var prod = GetProductLocked(conn, tx, s);
            var bal = GetOrCreateStockBalanceLocked(conn, tx, w, s);
            if (delta < 0 && bal.Available < -delta)
            {
                throw new InsufficientStockException($"{w}/{s} deposundan {-delta} adet düşülemez; kullanılabilir stok={bal.Available}.");
            }

            var updated = UpdateStockBalanceOptimisticLocked(conn, tx, bal, delta, 0);
            AppendMovementLocked(conn, tx, w, s, MovementType.Adjustment, delta, 0, referenceNo, note);

            decimal value = Math.Round(Math.Abs(delta) * prod.CostPrice, 2, MidpointRounding.AwayFromZero);
            if (value > 0m)
            {
                if (delta > 0)
                {
                    InsertJournalEntryLocked(conn, tx, "StockAdjustment", referenceNo, $"Stok sayım fazlası ({w}/{s})",
                    [
                        new JournalLine("153", value, 0m, $"{s} +{delta}"),
                        new JournalLine("397", 0m, value, "Sayım tesellüm fazlası")
                    ]);
                }
                else
                {
                    InsertJournalEntryLocked(conn, tx, "StockAdjustment", referenceNo, $"Stok sayım noksanı ({w}/{s})",
                    [
                        new JournalLine("197", value, 0m, "Sayım tesellüm noksanı"),
                        new JournalLine("153", 0m, value, $"{s} {delta}")
                    ]);
                }
            }

            return updated;
        });
    }

    public (StockBalance Source, StockBalance Target) TransferStock(
        string fromWarehouse,
        string toWarehouse,
        string sku,
        int quantity,
        string referenceNo,
        string? idempotencyKey = null)
    {
        if (quantity <= 0)
        {
            throw new ValidationException("Transfer miktarı 0'dan büyük olmalıdır.");
        }

        var from = NormalizeKey(fromWarehouse, "FromWarehouse");
        var to = NormalizeKey(toWarehouse, "ToWarehouse");
        var s = NormalizeKey(sku, "Sku");
        if (from == to)
        {
            throw new ValidationException("Kaynak depo ile hedef depo farklı olmalıdır.");
        }

        return ExecuteWrite("transfer-stock", idempotencyKey, (conn, tx) =>
        {
            EnsureWarehouseExistsLocked(conn, tx, from);
            EnsureWarehouseExistsLocked(conn, tx, to);
            _ = GetProductLocked(conn, tx, s);

            var srcBal = GetOrCreateStockBalanceLocked(conn, tx, from, s);
            if (srcBal.Available < quantity)
            {
                throw new InsufficientStockException($"{from}/{s} için kullanılabilir stok yetersiz: mevcut={srcBal.Available}, istenen={quantity}.");
            }

            var dstBal = GetOrCreateStockBalanceLocked(conn, tx, to, s);
            var updatedSrc = UpdateStockBalanceOptimisticLocked(conn, tx, srcBal, -quantity, 0);
            var updatedDst = UpdateStockBalanceOptimisticLocked(conn, tx, dstBal, +quantity, 0);

            AppendMovementLocked(conn, tx, from, s, MovementType.TransferOut, -quantity, 0, referenceNo, $"Transfer -> {to}");
            AppendMovementLocked(conn, tx, to, s, MovementType.TransferIn, +quantity, 0, referenceNo, $"Transfer <- {from}");
            return (updatedSrc, updatedDst);
        });
    }

    public IReadOnlyList<SalesOrder> GetSalesOrders() => ExecuteRead(conn =>
    {
        var orders = new List<SalesOrder>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT OrderNo, CustomerName, WarehouseCode, Status, CreatedAtUtc, RowVersion FROM SalesOrders ORDER BY CreatedAtUtc DESC, OrderNo DESC;";
        using var r = cmd.ExecuteReader();
        var headers = new List<(string No, string Cust, string Wh, SalesOrderStatus Status, DateTime Dt, int Rv)>();
        while (r.Read())
        {
            headers.Add((
                r.GetString(0),
                r.GetString(1),
                r.GetString(2),
                (SalesOrderStatus)r.GetInt32(3),
                DateTime.Parse(r.GetString(4), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                r.GetInt32(5)));
        }
        r.Close();

        foreach (var h in headers)
        {
            orders.Add(new SalesOrder(h.No, h.Cust, h.Wh, h.Status, h.Dt, h.Rv, LoadSalesOrderLines(conn, null, h.No)));
        }
        return orders;
    });

    public SalesOrder CreateSalesOrder(
        string customerName,
        string warehouseCode,
        IReadOnlyList<(string Sku, int Quantity)> items,
        string? idempotencyKey = null)
    {
        if (string.IsNullOrWhiteSpace(customerName) || items.Count == 0)
        {
            throw new ValidationException("Müşteri adı ve en az bir sipariş kalemi zorunludur.");
        }

        var w = NormalizeKey(warehouseCode, "WarehouseCode");
        return ExecuteWrite("create-so", idempotencyKey, (conn, tx) =>
        {
            EnsureWarehouseExistsLocked(conn, tx, w);

            var aggregated = items
                .GroupBy(i => NormalizeKey(i.Sku, "Sku"))
                .Select(g => (Sku: g.Key, Qty: g.Sum(x => x.Quantity)))
                .ToList();

            var lines = new List<SalesOrderLine>();
            foreach (var (sku, qty) in aggregated)
            {
                if (qty <= 0)
                {
                    throw new ValidationException($"{sku} için sipariş miktarı 0'dan büyük olmalıdır.");
                }
                var prod = GetProductLocked(conn, tx, sku);
                lines.Add(new SalesOrderLine(sku, qty, prod.UnitPrice, prod.VatRate));
            }

            var orderNo = GenerateDocNo(conn, tx, "SalesOrders", "SIP");
            var now = DateTime.UtcNow;

            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO SalesOrders (OrderNo, CustomerName, WarehouseCode, Status, CreatedAtUtc, RowVersion) VALUES (@no, @c, @w, @st, @dt, 1);";
                cmd.Parameters.AddWithValue("@no", orderNo);
                cmd.Parameters.AddWithValue("@c", customerName.Trim());
                cmd.Parameters.AddWithValue("@w", w);
                cmd.Parameters.AddWithValue("@st", (int)SalesOrderStatus.Draft);
                cmd.Parameters.AddWithValue("@dt", now.ToString("O"));
                cmd.ExecuteNonQuery();
            }

            foreach (var line in lines)
            {
                using var lcmd = conn.CreateCommand();
                lcmd.Transaction = tx;
                lcmd.CommandText = "INSERT INTO SalesOrderLines (OrderNo, Sku, Quantity, UnitPrice, VatRate) VALUES (@no, @sku, @q, @p, @v);";
                lcmd.Parameters.AddWithValue("@no", orderNo);
                lcmd.Parameters.AddWithValue("@sku", line.Sku);
                lcmd.Parameters.AddWithValue("@q", line.Quantity);
                lcmd.Parameters.AddWithValue("@p", line.UnitPrice);
                lcmd.Parameters.AddWithValue("@v", line.VatRate);
                lcmd.ExecuteNonQuery();
            }

            return new SalesOrder(orderNo, customerName.Trim(), w, SalesOrderStatus.Draft, now, 1, lines);
        });
    }

    public SalesOrder ConfirmSalesOrder(string orderNo, string? idempotencyKey = null)
    {
        var no = NormalizeKey(orderNo, "OrderNo");
        return ExecuteWrite($"confirm-so:{no}", idempotencyKey, (conn, tx) =>
        {
            var so = GetSalesOrderLocked(conn, tx, no);
            ErpInvariants.ValidateSalesTransition(so.Status, SalesOrderStatus.Confirmed);

            foreach (var line in so.Lines)
            {
                var bal = GetOrCreateStockBalanceLocked(conn, tx, so.WarehouseCode, line.Sku);
                if (bal.Available < line.Quantity)
                {
                    throw new InsufficientStockException(
                        $"{so.WarehouseCode} deposunda {line.Sku} için kullanılabilir stok yetersiz: mevcut={bal.Available}, gereken={line.Quantity}.");
                }
                UpdateStockBalanceOptimisticLocked(conn, tx, bal, 0, +line.Quantity);
                AppendMovementLocked(conn, tx, so.WarehouseCode, line.Sku, MovementType.SalesReservation, 0, +line.Quantity, so.OrderNo, $"Rezervasyon ({so.CustomerName})");
            }

            return UpdateSalesOrderStatusOptimisticLocked(conn, tx, so, SalesOrderStatus.Confirmed);
        });
    }

    public SalesOrder ShipSalesOrder(string orderNo, string? idempotencyKey = null)
    {
        var no = NormalizeKey(orderNo, "OrderNo");
        return ExecuteWrite($"ship-so:{no}", idempotencyKey, (conn, tx) =>
        {
            var so = GetSalesOrderLocked(conn, tx, no);
            ErpInvariants.ValidateSalesTransition(so.Status, SalesOrderStatus.Shipped);

            decimal totalCogs = 0m;
            foreach (var line in so.Lines)
            {
                var prod = GetProductLocked(conn, tx, line.Sku);
                var bal = GetOrCreateStockBalanceLocked(conn, tx, so.WarehouseCode, line.Sku);
                if (bal.OnHand < line.Quantity || bal.Reserved < line.Quantity)
                {
                    throw new InsufficientStockException($"{so.OrderNo}/{line.Sku} için rezervasyon tutarsızlığı oluştu.");
                }
                UpdateStockBalanceOptimisticLocked(conn, tx, bal, -line.Quantity, -line.Quantity);
                AppendMovementLocked(conn, tx, so.WarehouseCode, line.Sku, MovementType.SalesShipment, -line.Quantity, -line.Quantity, so.OrderNo, $"Sevkiyat ({so.CustomerName})");
                totalCogs += Math.Round(prod.CostPrice * line.Quantity, 2, MidpointRounding.AwayFromZero);
            }

            if (totalCogs > 0m)
            {
                InsertJournalEntryLocked(conn, tx, "SalesShipment", so.OrderNo, $"Satış maliyet kaydı ({so.OrderNo})",
                [
                    new JournalLine("621", totalCogs, 0m, "Satılan ticari mallar maliyeti"),
                    new JournalLine("153", 0m, totalCogs, $"{so.WarehouseCode} stok çıkışı")
                ]);
            }

            return UpdateSalesOrderStatusOptimisticLocked(conn, tx, so, SalesOrderStatus.Shipped);
        });
    }

    public SalesOrder InvoiceSalesOrder(string orderNo, string? idempotencyKey = null)
    {
        var no = NormalizeKey(orderNo, "OrderNo");
        return ExecuteWrite($"invoice-so:{no}", idempotencyKey, (conn, tx) =>
        {
            var so = GetSalesOrderLocked(conn, tx, no);
            ErpInvariants.ValidateSalesTransition(so.Status, SalesOrderStatus.Invoiced);

            if (so.TotalGross > 0m)
            {
                var lines = new List<JournalLine>
                {
                    new("120", so.TotalGross, 0m, $"{so.CustomerName} cari borç"),
                    new("600", 0m, so.TotalNet, $"{so.OrderNo} satış hasılatı")
                };
                if (so.TotalVat > 0m)
                {
                    lines.Add(new JournalLine("391", 0m, so.TotalVat, "Hesaplanan KDV"));
                }
                InsertJournalEntryLocked(conn, tx, "SalesInvoice", so.OrderNo, $"Satış faturası ({so.OrderNo})", lines);
            }

            return UpdateSalesOrderStatusOptimisticLocked(conn, tx, so, SalesOrderStatus.Invoiced);
        });
    }

    public SalesOrder CancelSalesOrder(string orderNo, string? idempotencyKey = null)
    {
        var no = NormalizeKey(orderNo, "OrderNo");
        return ExecuteWrite($"cancel-so:{no}", idempotencyKey, (conn, tx) =>
        {
            var so = GetSalesOrderLocked(conn, tx, no);
            ErpInvariants.ValidateSalesTransition(so.Status, SalesOrderStatus.Cancelled);

            if (so.Status == SalesOrderStatus.Confirmed)
            {
                foreach (var line in so.Lines)
                {
                    var bal = GetOrCreateStockBalanceLocked(conn, tx, so.WarehouseCode, line.Sku);
                    int release = Math.Min(bal.Reserved, line.Quantity);
                    if (release > 0)
                    {
                        UpdateStockBalanceOptimisticLocked(conn, tx, bal, 0, -release);
                        AppendMovementLocked(conn, tx, so.WarehouseCode, line.Sku, MovementType.ReservationRelease, 0, -release, so.OrderNo, $"İptal rezerve çözümü ({so.CustomerName})");
                    }
                }
            }

            return UpdateSalesOrderStatusOptimisticLocked(conn, tx, so, SalesOrderStatus.Cancelled);
        });
    }

    public IReadOnlyList<PurchaseOrder> GetPurchaseOrders() => ExecuteRead(conn =>
    {
        var list = new List<PurchaseOrder>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT PoNo, SupplierName, WarehouseCode, Status, CreatedAtUtc, RowVersion FROM PurchaseOrders ORDER BY CreatedAtUtc DESC;";
        using var r = cmd.ExecuteReader();
        var headers = new List<(string No, string Sup, string Wh, PurchaseOrderStatus St, DateTime Dt, int Rv)>();
        while (r.Read())
        {
            headers.Add((
                r.GetString(0),
                r.GetString(1),
                r.GetString(2),
                (PurchaseOrderStatus)r.GetInt32(3),
                DateTime.Parse(r.GetString(4), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                r.GetInt32(5)));
        }
        r.Close();
        foreach (var h in headers)
        {
            list.Add(new PurchaseOrder(h.No, h.Sup, h.Wh, h.St, h.Dt, h.Rv, LoadPurchaseOrderLines(conn, null, h.No)));
        }
        return list;
    });

    public PurchaseOrder CreatePurchaseOrder(
        string supplierName,
        string warehouseCode,
        IReadOnlyList<(string Sku, int Quantity, decimal UnitCost, decimal VatRate)> items,
        string? idempotencyKey = null)
    {
        if (string.IsNullOrWhiteSpace(supplierName) || items.Count == 0)
        {
            throw new ValidationException("Tedarikçi adı ve en az bir satınalma kalemi zorunludur.");
        }
        var w = NormalizeKey(warehouseCode, "WarehouseCode");

        return ExecuteWrite("create-po", idempotencyKey, (conn, tx) =>
        {
            EnsureWarehouseExistsLocked(conn, tx, w);
            var lines = new List<PurchaseOrderLine>();
            foreach (var item in items)
            {
                var sku = NormalizeKey(item.Sku, "Sku");
                _ = GetProductLocked(conn, tx, sku);
                if (item.Quantity <= 0 || item.UnitCost < 0m || item.VatRate < 0m || item.VatRate > 1m)
                {
                    throw new ValidationException($"{sku} için satınalma satırı geçersiz (miktar > 0, fiyat >= 0, KDV [0..1]).");
                }
                lines.Add(new PurchaseOrderLine(sku, item.Quantity, 0, 0, item.UnitCost, item.VatRate));
            }

            var poNo = GenerateDocNo(conn, tx, "PurchaseOrders", "SA");
            var now = DateTime.UtcNow;

            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO PurchaseOrders (PoNo, SupplierName, WarehouseCode, Status, CreatedAtUtc, RowVersion) VALUES (@no, @s, @w, @st, @dt, 1);";
                cmd.Parameters.AddWithValue("@no", poNo);
                cmd.Parameters.AddWithValue("@s", supplierName.Trim());
                cmd.Parameters.AddWithValue("@w", w);
                cmd.Parameters.AddWithValue("@st", (int)PurchaseOrderStatus.Draft);
                cmd.Parameters.AddWithValue("@dt", now.ToString("O"));
                cmd.ExecuteNonQuery();
            }

            foreach (var l in lines)
            {
                using var lcmd = conn.CreateCommand();
                lcmd.Transaction = tx;
                lcmd.CommandText = "INSERT INTO PurchaseOrderLines (PoNo, Sku, OrderedQty, ReceivedQty, InvoicedQty, UnitCost, VatRate) VALUES (@no, @sku, @oq, 0, 0, @c, @v);";
                lcmd.Parameters.AddWithValue("@no", poNo);
                lcmd.Parameters.AddWithValue("@sku", l.Sku);
                lcmd.Parameters.AddWithValue("@oq", l.OrderedQty);
                lcmd.Parameters.AddWithValue("@c", l.UnitCost);
                lcmd.Parameters.AddWithValue("@v", l.VatRate);
                lcmd.ExecuteNonQuery();
            }

            return new PurchaseOrder(poNo, supplierName.Trim(), w, PurchaseOrderStatus.Draft, now, 1, lines);
        });
    }

    public PurchaseOrder ApprovePurchaseOrder(string poNo, string? idempotencyKey = null)
    {
        var no = NormalizeKey(poNo, "PoNo");
        return ExecuteWrite($"approve-po:{no}", idempotencyKey, (conn, tx) =>
        {
            var po = GetPurchaseOrderLocked(conn, tx, no);
            if (po.Status != PurchaseOrderStatus.Draft)
            {
                throw new InvalidStateTransitionException($"{no} numaralı satınalma emrinin onaylanabilmesi için 'Taslak' durumunda olması gerekir (mevcut durum: {TurkishLabels.PurchaseStatus(po.Status)}).");
            }
            return UpdatePurchaseOrderStatusOptimisticLocked(conn, tx, po, PurchaseOrderStatus.Approved);
        });
    }

    public GoodsReceipt ReceivePurchaseOrder(string poNo, IReadOnlyList<GoodsReceiptLine> lines, string? idempotencyKey = null)
    {
        if (lines.Count == 0)
        {
            throw new ValidationException("Mal kabul işlemi için en az bir kalem girilmelidir.");
        }
        var no = NormalizeKey(poNo, "PoNo");

        return ExecuteWrite($"receive-po:{no}", idempotencyKey, (conn, tx) =>
        {
            var po = GetPurchaseOrderLocked(conn, tx, no);
            if (po.Status is not (PurchaseOrderStatus.Approved or PurchaseOrderStatus.PartiallyReceived))
            {
                throw new InvalidStateTransitionException($"{no} numaralı satınalma emri '{TurkishLabels.PurchaseStatus(po.Status)}' durumundayken mal kabul yapılamaz.");
            }

            var poLineMap = po.Lines.ToDictionary(l => l.Sku, StringComparer.OrdinalIgnoreCase);
            decimal grirNet = 0m;
            var normalizedLines = new List<GoodsReceiptLine>();

            foreach (var rawLine in lines)
            {
                var sku = NormalizeKey(rawLine.Sku, "Sku");
                if (rawLine.Quantity <= 0)
                {
                    throw new ValidationException($"{sku} için mal kabul miktarı 0'dan büyük olmalıdır.");
                }
                if (!poLineMap.TryGetValue(sku, out var poLine))
                {
                    throw new ValidationException($"{sku} stok kodu {no} numaralı satınalma emrinde bulunamadı.");
                }
                int remaining = poLine.OrderedQty - poLine.ReceivedQty;
                if (rawLine.Quantity > remaining)
                {
                    throw new ValidationException($"{sku} için {rawLine.Quantity} adet mal kabul edilemez; kalan açık miktar {remaining}.");
                }

                var bal = GetOrCreateStockBalanceLocked(conn, tx, po.WarehouseCode, sku);
                UpdateStockBalanceOptimisticLocked(conn, tx, bal, +rawLine.Quantity, 0);
                AppendMovementLocked(conn, tx, po.WarehouseCode, sku, MovementType.PurchaseReceipt, +rawLine.Quantity, 0, no, $"Mal kabul ({po.SupplierName})");

                using (var ucmd = conn.CreateCommand())
                {
                    ucmd.Transaction = tx;
                    ucmd.CommandText = "UPDATE PurchaseOrderLines SET ReceivedQty = ReceivedQty + @q WHERE PoNo = @no AND Sku = @sku;";
                    ucmd.Parameters.AddWithValue("@q", rawLine.Quantity);
                    ucmd.Parameters.AddWithValue("@no", no);
                    ucmd.Parameters.AddWithValue("@sku", sku);
                    ucmd.ExecuteNonQuery();
                }

                poLineMap[sku] = poLine with { ReceivedQty = poLine.ReceivedQty + rawLine.Quantity };
                grirNet += Math.Round(rawLine.Quantity * poLine.UnitCost, 2, MidpointRounding.AwayFromZero);
                normalizedLines.Add(new GoodsReceiptLine(sku, rawLine.Quantity));
            }

            bool allReceived = poLineMap.Values.All(l => l.ReceivedQty >= l.OrderedQty);
            var nextStatus = allReceived ? PurchaseOrderStatus.Received : PurchaseOrderStatus.PartiallyReceived;
            UpdatePurchaseOrderStatusOptimisticLocked(conn, tx, po, nextStatus);

            var receiptNo = GenerateDocNo(conn, tx, "GoodsReceipts", "MK");
            var now = DateTime.UtcNow;
            using (var rcmd = conn.CreateCommand())
            {
                rcmd.Transaction = tx;
                rcmd.CommandText = "INSERT INTO GoodsReceipts (ReceiptNo, PoNo, WarehouseCode, ReceivedAtUtc) VALUES (@r, @p, @w, @dt);";
                rcmd.Parameters.AddWithValue("@r", receiptNo);
                rcmd.Parameters.AddWithValue("@p", no);
                rcmd.Parameters.AddWithValue("@w", po.WarehouseCode);
                rcmd.Parameters.AddWithValue("@dt", now.ToString("O"));
                rcmd.ExecuteNonQuery();
            }
            foreach (var nl in normalizedLines)
            {
                using var lcmd = conn.CreateCommand();
                lcmd.Transaction = tx;
                lcmd.CommandText = "INSERT INTO GoodsReceiptLines (ReceiptNo, Sku, Quantity) VALUES (@r, @s, @q);";
                lcmd.Parameters.AddWithValue("@r", receiptNo);
                lcmd.Parameters.AddWithValue("@s", nl.Sku);
                lcmd.Parameters.AddWithValue("@q", nl.Quantity);
                lcmd.ExecuteNonQuery();
            }

            if (grirNet > 0m)
            {
                InsertJournalEntryLocked(conn, tx, "GoodsReceipt", receiptNo, $"Mal kabul tahakkuk ({no})",
                [
                    new JournalLine("153", grirNet, 0m, "Depoya giren ticari mallar"),
                    new JournalLine("327", 0m, grirNet, "Mal kabul borç (GR/IR) karşılığı")
                ]);
            }

            return new GoodsReceipt(receiptNo, no, po.WarehouseCode, now, normalizedLines);
        });
    }

    public VendorInvoice PostVendorInvoice(
        string poNo,
        string invoiceNo,
        IReadOnlyList<VendorInvoiceLine> lines,
        string? idempotencyKey = null)
    {
        var no = NormalizeKey(poNo, "PoNo");
        var invNo = NormalizeKey(invoiceNo, "InvoiceNo");

        return ExecuteWrite($"vendor-inv:{no}:{invNo}", idempotencyKey, (conn, tx) =>
        {
            var po = GetPurchaseOrderLocked(conn, tx, no);
            var normalizedLines = lines.Select(l => l with { Sku = NormalizeKey(l.Sku, "Sku") }).ToList();
            ErpInvariants.ValidateThreeWayMatch(po, normalizedLines);

            var poLineMap = po.Lines.ToDictionary(l => l.Sku, StringComparer.OrdinalIgnoreCase);
            decimal grirClear = 0m;
            decimal invoiceNet = 0m;
            decimal invoiceVat = 0m;

            foreach (var invLine in normalizedLines)
            {
                var poLine = poLineMap[invLine.Sku];
                grirClear += Math.Round(invLine.Quantity * poLine.UnitCost, 2, MidpointRounding.AwayFromZero);
                var lineNet = Math.Round(invLine.Quantity * invLine.UnitCost, 2, MidpointRounding.AwayFromZero);
                var lineVat = Math.Round(lineNet * invLine.VatRate, 2, MidpointRounding.AwayFromZero);
                invoiceNet += lineNet;
                invoiceVat += lineVat;

                using var ucmd = conn.CreateCommand();
                ucmd.Transaction = tx;
                ucmd.CommandText = "UPDATE PurchaseOrderLines SET InvoicedQty = InvoicedQty + @q WHERE PoNo = @po AND Sku = @sku;";
                ucmd.Parameters.AddWithValue("@q", invLine.Quantity);
                ucmd.Parameters.AddWithValue("@po", no);
                ucmd.Parameters.AddWithValue("@sku", invLine.Sku);
                ucmd.ExecuteNonQuery();

                poLineMap[invLine.Sku] = poLine with { InvoicedQty = poLine.InvoicedQty + invLine.Quantity };
            }

            decimal totalGross = invoiceNet + invoiceVat;
            decimal priceVariance = invoiceNet - grirClear;

            bool allDone = poLineMap.Values.All(l => l.InvoicedQty >= l.OrderedQty && l.ReceivedQty >= l.OrderedQty);
            if (allDone)
            {
                UpdatePurchaseOrderStatusOptimisticLocked(conn, tx, po, PurchaseOrderStatus.Closed);
            }

            var now = DateTime.UtcNow;
            using (var icmd = conn.CreateCommand())
            {
                icmd.Transaction = tx;
                icmd.CommandText = "INSERT INTO VendorInvoices (InvoiceNo, PoNo, PostedAtUtc, TotalNet, TotalVat, TotalGross) VALUES (@i, @p, @dt, @n, @v, @g);";
                icmd.Parameters.AddWithValue("@i", invNo);
                icmd.Parameters.AddWithValue("@p", no);
                icmd.Parameters.AddWithValue("@dt", now.ToString("O"));
                icmd.Parameters.AddWithValue("@n", invoiceNet);
                icmd.Parameters.AddWithValue("@v", invoiceVat);
                icmd.Parameters.AddWithValue("@g", totalGross);
                icmd.ExecuteNonQuery();
            }

            foreach (var l in normalizedLines)
            {
                using var lcmd = conn.CreateCommand();
                lcmd.Transaction = tx;
                lcmd.CommandText = "INSERT INTO VendorInvoiceLines (InvoiceNo, Sku, Quantity, UnitCost, VatRate) VALUES (@i, @s, @q, @c, @v);";
                lcmd.Parameters.AddWithValue("@i", invNo);
                lcmd.Parameters.AddWithValue("@s", l.Sku);
                lcmd.Parameters.AddWithValue("@q", l.Quantity);
                lcmd.Parameters.AddWithValue("@c", l.UnitCost);
                lcmd.Parameters.AddWithValue("@v", l.VatRate);
                lcmd.ExecuteNonQuery();
            }

            var journalLines = new List<JournalLine>();
            if (grirClear > 0m)
            {
                journalLines.Add(new JournalLine("327", grirClear, 0m, "Mal kabul (GR/IR) mahsubu"));
            }
            if (priceVariance > 0m)
            {
                journalLines.Add(new JournalLine("153", priceVariance, 0m, "Satın alma fiyat farkı"));
            }
            else if (priceVariance < 0m)
            {
                journalLines.Add(new JournalLine("153", 0m, -priceVariance, "Satın alma fiyat farkı indirimi"));
            }
            if (invoiceVat > 0m)
            {
                journalLines.Add(new JournalLine("191", invoiceVat, 0m, "İndirilecek KDV"));
            }
            if (totalGross > 0m)
            {
                journalLines.Add(new JournalLine("320", 0m, totalGross, $"{po.SupplierName} fatura borcu"));
            }
            if (journalLines.Count >= 2)
            {
                InsertJournalEntryLocked(conn, tx, "VendorInvoice", invNo, $"Satıcı faturası 3-yönlü eşleşme ({no})", journalLines);
            }

            return new VendorInvoice(invNo, no, now, invoiceNet, invoiceVat, totalGross, normalizedLines);
        });
    }

    public IReadOnlyList<LedgerAccount> GetChartOfAccounts() => ExecuteRead(conn =>
    {
        var list = new List<LedgerAccount>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Code, Name, Type FROM LedgerAccounts ORDER BY Code;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new LedgerAccount(r.GetString(0), r.GetString(1), (AccountType)r.GetInt32(2)));
        }
        return list;
    });

    public IReadOnlyList<JournalEntry> GetJournalEntries(int limit = 200) => ExecuteRead(conn =>
    {
        var entries = new List<JournalEntry>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT EntryNo, EntryDateUtc, SourceType, SourceNo, Description, IsReversal, ReversedEntryNo FROM JournalEntries ORDER BY EntryDateUtc DESC, EntryNo DESC LIMIT @lim;";
        cmd.Parameters.AddWithValue("@lim", Math.Clamp(limit, 1, 1000));
        using var r = cmd.ExecuteReader();
        var headers = new List<(string No, DateTime Dt, string SrcType, string SrcNo, string Desc, bool Rev, string? RevNo)>();
        while (r.Read())
        {
            headers.Add((
                r.GetString(0),
                DateTime.Parse(r.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                r.GetString(2),
                r.GetString(3),
                r.GetString(4),
                r.GetInt32(5) == 1,
                r.IsDBNull(6) ? null : r.GetString(6)));
        }
        r.Close();

        foreach (var h in headers)
        {
            entries.Add(new JournalEntry(h.No, h.Dt, h.SrcType, h.SrcNo, h.Desc, LoadJournalLines(conn, null, h.No), h.Rev, h.RevNo));
        }
        return entries;
    });

    public JournalEntry PostManualJournalEntry(
        string sourceNo,
        string description,
        IReadOnlyList<JournalLine> lines,
        string? idempotencyKey = null)
    {
        return ExecuteWrite("manual-journal", idempotencyKey, (conn, tx) =>
            InsertJournalEntryLocked(conn, tx, "Manual", sourceNo, description, lines));
    }

    public JournalEntry ReverseJournalEntry(string entryNo, string reason, string? idempotencyKey = null)
    {
        var targetNo = NormalizeKey(entryNo, "EntryNo");
        return ExecuteWrite($"reverse-journal:{targetNo}", idempotencyKey, (conn, tx) =>
        {
            using var chk = conn.CreateCommand();
            chk.Transaction = tx;
            chk.CommandText = "SELECT EntryNo, Description FROM JournalEntries WHERE EntryNo = @no;";
            chk.Parameters.AddWithValue("@no", targetNo);
            using var r = chk.ExecuteReader();
            if (!r.Read())
            {
                throw new EntityNotFoundException($"'{targetNo}' numaralı yevmiye fişi bulunamadı.");
            }
            var origDesc = r.GetString(1);
            r.Close();

            var origLines = LoadJournalLines(conn, tx, targetNo);
            var reversed = origLines.Select(l => new JournalLine(l.AccountCode, l.Credit, l.Debit, $"Ters kayıt: {l.Description}")).ToList();
            return InsertJournalEntryLocked(
                conn,
                tx,
                "Reversal",
                targetNo,
                string.IsNullOrWhiteSpace(reason) ? $"Ters kayıt ({origDesc})" : reason.Trim(),
                reversed,
                isReversal: true,
                reversedEntryNo: targetNo);
        });
    }

    public IReadOnlyList<TrialBalanceRow> GetTrialBalance() => ExecuteRead(conn =>
    {
        var list = new List<TrialBalanceRow>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT a.Code, a.Name, a.Type,
                   COALESCE(SUM(l.Debit), 0),
                   COALESCE(SUM(l.Credit), 0)
            FROM LedgerAccounts a
            LEFT JOIN JournalLines l ON l.AccountCode = a.Code
            GROUP BY a.Code, a.Name, a.Type
            HAVING COALESCE(SUM(l.Debit), 0) <> 0 OR COALESCE(SUM(l.Credit), 0) <> 0
            ORDER BY a.Code;
            """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new TrialBalanceRow(
                r.GetString(0),
                r.GetString(1),
                (AccountType)r.GetInt32(2),
                r.GetDecimal(3),
                r.GetDecimal(4)));
        }
        return list;
    });

    public DashboardSummary GetDashboardSummary() => ExecuteRead(conn =>
    {
        int products = ScalarInt(conn, "SELECT COUNT(1) FROM Products;");
        int warehouses = ScalarInt(conn, "SELECT COUNT(1) FROM Warehouses WHERE IsActive = 1;");
        int activeSo = ScalarInt(conn, "SELECT COUNT(1) FROM SalesOrders WHERE Status IN (0, 1, 2);");
        int openPo = ScalarInt(conn, "SELECT COUNT(1) FROM PurchaseOrders WHERE Status IN (0, 1, 2, 3);");

        int lowStock;
        using (var lcmd = conn.CreateCommand())
        {
            lcmd.CommandText = """
                SELECT COUNT(1) FROM (
                    SELECT p.Sku, COALESCE(SUM(b.OnHand - b.Reserved), 0) AS Avail, p.ReorderAt
                    FROM Products p
                    LEFT JOIN StockBalances b ON b.Sku = p.Sku
                    GROUP BY p.Sku, p.ReorderAt
                    HAVING COALESCE(SUM(b.OnHand - b.Reserved), 0) <= p.ReorderAt
                );
                """;
            lowStock = Convert.ToInt32(lcmd.ExecuteScalar());
        }

        decimal totalRevenue;
        using (var rcmd = conn.CreateCommand())
        {
            rcmd.CommandText = """
                SELECT COALESCE(SUM(l.UnitPrice * l.Quantity), 0)
                FROM SalesOrderLines l
                JOIN SalesOrders o ON o.OrderNo = l.OrderNo
                WHERE o.Status <> 4;
                """;
            totalRevenue = Convert.ToDecimal(rcmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        decimal valuation;
        using (var vcmd = conn.CreateCommand())
        {
            vcmd.CommandText = """
                SELECT COALESCE(SUM(b.OnHand * p.CostPrice), 0)
                FROM StockBalances b
                JOIN Products p ON p.Sku = b.Sku;
                """;
            valuation = Convert.ToDecimal(vcmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        return new DashboardSummary(products, warehouses, activeSo, openPo, lowStock, totalRevenue, valuation);
    });

    private void InitializeSchema()
    {
        using var conn = OpenConnection();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON;";
        pragma.ExecuteNonQuery();

        using var ddl = conn.CreateCommand();
        ddl.CommandText = """
            CREATE TABLE IF NOT EXISTS Warehouses (
                Code TEXT PRIMARY KEY,
                Name TEXT NOT NULL,
                City TEXT NOT NULL,
                IsActive INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS Products (
                Sku TEXT PRIMARY KEY,
                Name TEXT NOT NULL,
                Category TEXT NOT NULL,
                UnitPrice NUMERIC NOT NULL,
                CostPrice NUMERIC NOT NULL,
                VatRate NUMERIC NOT NULL,
                ReorderAt INTEGER NOT NULL,
                DefaultSupplier TEXT NOT NULL,
                Description TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS StockBalances (
                WarehouseCode TEXT NOT NULL REFERENCES Warehouses(Code),
                Sku TEXT NOT NULL REFERENCES Products(Sku),
                OnHand INTEGER NOT NULL CHECK (OnHand >= 0),
                Reserved INTEGER NOT NULL CHECK (Reserved >= 0 AND Reserved <= OnHand),
                RowVersion INTEGER NOT NULL,
                PRIMARY KEY (WarehouseCode, Sku)
            );
            CREATE TABLE IF NOT EXISTS StockMovements (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                CreatedAtUtc TEXT NOT NULL,
                WarehouseCode TEXT NOT NULL,
                Sku TEXT NOT NULL,
                MovementType INTEGER NOT NULL,
                QuantityDelta INTEGER NOT NULL,
                ReservedDelta INTEGER NOT NULL,
                ReferenceNo TEXT NOT NULL,
                Note TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS SalesOrders (
                OrderNo TEXT PRIMARY KEY,
                CustomerName TEXT NOT NULL,
                WarehouseCode TEXT NOT NULL REFERENCES Warehouses(Code),
                Status INTEGER NOT NULL,
                CreatedAtUtc TEXT NOT NULL,
                RowVersion INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS SalesOrderLines (
                OrderNo TEXT NOT NULL REFERENCES SalesOrders(OrderNo),
                Sku TEXT NOT NULL REFERENCES Products(Sku),
                Quantity INTEGER NOT NULL,
                UnitPrice NUMERIC NOT NULL,
                VatRate NUMERIC NOT NULL,
                PRIMARY KEY (OrderNo, Sku)
            );
            CREATE TABLE IF NOT EXISTS PurchaseOrders (
                PoNo TEXT PRIMARY KEY,
                SupplierName TEXT NOT NULL,
                WarehouseCode TEXT NOT NULL REFERENCES Warehouses(Code),
                Status INTEGER NOT NULL,
                CreatedAtUtc TEXT NOT NULL,
                RowVersion INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS PurchaseOrderLines (
                PoNo TEXT NOT NULL REFERENCES PurchaseOrders(PoNo),
                Sku TEXT NOT NULL REFERENCES Products(Sku),
                OrderedQty INTEGER NOT NULL,
                ReceivedQty INTEGER NOT NULL,
                InvoicedQty INTEGER NOT NULL,
                UnitCost NUMERIC NOT NULL,
                VatRate NUMERIC NOT NULL,
                PRIMARY KEY (PoNo, Sku)
            );
            CREATE TABLE IF NOT EXISTS GoodsReceipts (
                ReceiptNo TEXT PRIMARY KEY,
                PoNo TEXT NOT NULL REFERENCES PurchaseOrders(PoNo),
                WarehouseCode TEXT NOT NULL,
                ReceivedAtUtc TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS GoodsReceiptLines (
                ReceiptNo TEXT NOT NULL REFERENCES GoodsReceipts(ReceiptNo),
                Sku TEXT NOT NULL,
                Quantity INTEGER NOT NULL,
                PRIMARY KEY (ReceiptNo, Sku)
            );
            CREATE TABLE IF NOT EXISTS VendorInvoices (
                InvoiceNo TEXT PRIMARY KEY,
                PoNo TEXT NOT NULL REFERENCES PurchaseOrders(PoNo),
                PostedAtUtc TEXT NOT NULL,
                TotalNet NUMERIC NOT NULL,
                TotalVat NUMERIC NOT NULL,
                TotalGross NUMERIC NOT NULL
            );
            CREATE TABLE IF NOT EXISTS VendorInvoiceLines (
                InvoiceNo TEXT NOT NULL REFERENCES VendorInvoices(InvoiceNo),
                Sku TEXT NOT NULL,
                Quantity INTEGER NOT NULL,
                UnitCost NUMERIC NOT NULL,
                VatRate NUMERIC NOT NULL,
                PRIMARY KEY (InvoiceNo, Sku)
            );
            CREATE TABLE IF NOT EXISTS LedgerAccounts (
                Code TEXT PRIMARY KEY,
                Name TEXT NOT NULL,
                Type INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS JournalEntries (
                EntryNo TEXT PRIMARY KEY,
                EntryDateUtc TEXT NOT NULL,
                SourceType TEXT NOT NULL,
                SourceNo TEXT NOT NULL,
                Description TEXT NOT NULL,
                IsReversal INTEGER NOT NULL,
                ReversedEntryNo TEXT NULL
            );
            CREATE TABLE IF NOT EXISTS JournalLines (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                EntryNo TEXT NOT NULL REFERENCES JournalEntries(EntryNo),
                AccountCode TEXT NOT NULL REFERENCES LedgerAccounts(Code),
                Debit NUMERIC NOT NULL,
                Credit NUMERIC NOT NULL,
                Description TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS IdempotencyRecords (
                IdemKey TEXT PRIMARY KEY,
                Operation TEXT NOT NULL,
                ResultJson TEXT NOT NULL,
                CreatedAtUtc TEXT NOT NULL
            );
            """;
        ddl.ExecuteNonQuery();
    }

    private SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var fk = conn.CreateCommand();
        fk.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;";
        fk.ExecuteNonQuery();
        return conn;
    }

    private T ExecuteRead<T>(Func<SqliteConnection, T> work)
    {
        using var conn = OpenConnection();
        return work(conn);
    }

    private T ExecuteWrite<T>(string operation, string? idempotencyKey, Func<SqliteConnection, SqliteTransaction, T> work)
    {
        _writeGate.Wait();
        try
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction(System.Data.IsolationLevel.Serializable);

            if (!string.IsNullOrWhiteSpace(idempotencyKey))
            {
                using var icmd = conn.CreateCommand();
                icmd.Transaction = tx;
                icmd.CommandText = "SELECT Operation, ResultJson FROM IdempotencyRecords WHERE IdemKey = @k;";
                icmd.Parameters.AddWithValue("@k", idempotencyKey.Trim());
                using var r = icmd.ExecuteReader();
                if (r.Read())
                {
                    var prevOp = r.GetString(0);
                    var raw = r.GetString(1);
                    r.Close();
                    if (!string.Equals(prevOp, operation, StringComparison.Ordinal))
                    {
                        throw new ValidationException($"'{idempotencyKey}' tekrar önleme anahtarı daha önce '{prevOp}' işlemi için kullanılmış.");
                    }
                    tx.Commit();
                    return JsonSerializer.Deserialize<T>(raw, JsonOpts)!;
                }
            }

            var result = work(conn, tx);

            if (!string.IsNullOrWhiteSpace(idempotencyKey))
            {
                using var scmd = conn.CreateCommand();
                scmd.Transaction = tx;
                scmd.CommandText = "INSERT INTO IdempotencyRecords (IdemKey, Operation, ResultJson, CreatedAtUtc) VALUES (@k, @op, @json, @dt);";
                scmd.Parameters.AddWithValue("@k", idempotencyKey.Trim());
                scmd.Parameters.AddWithValue("@op", operation);
                scmd.Parameters.AddWithValue("@json", JsonSerializer.Serialize(result, JsonOpts));
                scmd.Parameters.AddWithValue("@dt", DateTime.UtcNow.ToString("O"));
                scmd.ExecuteNonQuery();
            }

            tx.Commit();
            return result;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private static void SeedAccountsLocked(SqliteConnection conn, SqliteTransaction tx)
    {
        var accounts = new[]
        {
            new LedgerAccount("100", "Kasa", AccountType.Asset),
            new LedgerAccount("102", "Bankalar", AccountType.Asset),
            new LedgerAccount("120", "Alıcılar", AccountType.Asset),
            new LedgerAccount("153", "Ticari Mallar", AccountType.Asset),
            new LedgerAccount("191", "İndirilecek KDV", AccountType.Asset),
            new LedgerAccount("197", "Sayım ve Tesellüm Noksanları", AccountType.Asset),
            new LedgerAccount("320", "Satıcılar", AccountType.Liability),
            new LedgerAccount("327", "Mal Kabul Borç Hesabı (GR/IR)", AccountType.Liability),
            new LedgerAccount("391", "Hesaplanan KDV", AccountType.Liability),
            new LedgerAccount("397", "Sayım ve Tesellüm Fazlaları", AccountType.Liability),
            new LedgerAccount("500", "Sermaye", AccountType.Equity),
            new LedgerAccount("600", "Yurtiçi Satışlar", AccountType.Revenue),
            new LedgerAccount("621", "Satılan Ticari Mallar Maliyeti", AccountType.Expense)
        };

        foreach (var a in accounts)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT OR IGNORE INTO LedgerAccounts (Code, Name, Type) VALUES (@c, @n, @t);";
            cmd.Parameters.AddWithValue("@c", a.Code);
            cmd.Parameters.AddWithValue("@n", a.Name);
            cmd.Parameters.AddWithValue("@t", (int)a.Type);
            cmd.ExecuteNonQuery();
        }
    }

    private static void InsertWarehouseLocked(SqliteConnection conn, SqliteTransaction tx, Warehouse wh)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO Warehouses (Code, Name, City, IsActive) VALUES (@c, @n, @city, @act)
            ON CONFLICT(Code) DO UPDATE SET Name = excluded.Name, City = excluded.City, IsActive = excluded.IsActive;
            """;
        cmd.Parameters.AddWithValue("@c", wh.Code);
        cmd.Parameters.AddWithValue("@n", wh.Name);
        cmd.Parameters.AddWithValue("@city", wh.City);
        cmd.Parameters.AddWithValue("@act", wh.IsActive ? 1 : 0);
        cmd.ExecuteNonQuery();
    }

    private static void InsertProductLocked(SqliteConnection conn, SqliteTransaction tx, Product p)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO Products (Sku, Name, Category, UnitPrice, CostPrice, VatRate, ReorderAt, DefaultSupplier, Description)
            VALUES (@sku, @name, @cat, @up, @cp, @vat, @ra, @sup, @desc)
            ON CONFLICT(Sku) DO UPDATE SET
                Name = excluded.Name,
                Category = excluded.Category,
                UnitPrice = excluded.UnitPrice,
                CostPrice = excluded.CostPrice,
                VatRate = excluded.VatRate,
                ReorderAt = excluded.ReorderAt,
                DefaultSupplier = excluded.DefaultSupplier,
                Description = excluded.Description;
            """;
        cmd.Parameters.AddWithValue("@sku", p.Sku);
        cmd.Parameters.AddWithValue("@name", p.Name);
        cmd.Parameters.AddWithValue("@cat", p.Category);
        cmd.Parameters.AddWithValue("@up", p.UnitPrice);
        cmd.Parameters.AddWithValue("@cp", p.CostPrice);
        cmd.Parameters.AddWithValue("@vat", p.VatRate);
        cmd.Parameters.AddWithValue("@ra", p.ReorderAt);
        cmd.Parameters.AddWithValue("@sup", p.DefaultSupplier);
        cmd.Parameters.AddWithValue("@desc", p.Description);
        cmd.ExecuteNonQuery();
    }

    private static void SetOpeningStockLocked(SqliteConnection conn, SqliteTransaction tx, string warehouseCode, Product prod, int qty)
    {
        if (qty <= 0) return;
        var bal = GetOrCreateStockBalanceLocked(conn, tx, warehouseCode, prod.Sku);
        UpdateStockBalanceOptimisticLocked(conn, tx, bal, qty, 0);
        AppendMovementLocked(conn, tx, warehouseCode, prod.Sku, MovementType.Opening, qty, 0, "ACILIS-001", "İlk kurulum açılış stoğu");
    }

    private static void EnsureWarehouseExistsLocked(SqliteConnection conn, SqliteTransaction tx, string warehouseCode)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COUNT(1) FROM Warehouses WHERE Code = @c AND IsActive = 1;";
        cmd.Parameters.AddWithValue("@c", warehouseCode);
        if (Convert.ToInt32(cmd.ExecuteScalar()) == 0)
        {
            throw new EntityNotFoundException($"'{warehouseCode}' kodlu aktif depo bulunamadı.");
        }
    }

    private static Product GetProductLocked(SqliteConnection conn, SqliteTransaction tx, string sku)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT Sku, Name, Category, UnitPrice, CostPrice, VatRate, ReorderAt, DefaultSupplier, Description FROM Products WHERE Sku = @sku;";
        cmd.Parameters.AddWithValue("@sku", sku);
        using var r = cmd.ExecuteReader();
        if (!r.Read())
        {
            throw new EntityNotFoundException($"'{sku}' stok kodlu ürün bulunamadı.");
        }
        return ReadProduct(r);
    }

    private static StockBalance GetOrCreateStockBalanceLocked(SqliteConnection conn, SqliteTransaction tx, string warehouseCode, string sku)
    {
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT WarehouseCode, Sku, OnHand, Reserved, RowVersion FROM StockBalances WHERE WarehouseCode = @w AND Sku = @s;";
            cmd.Parameters.AddWithValue("@w", warehouseCode);
            cmd.Parameters.AddWithValue("@s", sku);
            using var r = cmd.ExecuteReader();
            if (r.Read())
            {
                return new StockBalance(r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4));
            }
        }

        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO StockBalances (WarehouseCode, Sku, OnHand, Reserved, RowVersion) VALUES (@w, @s, 0, 0, 1);";
            ins.Parameters.AddWithValue("@w", warehouseCode);
            ins.Parameters.AddWithValue("@s", sku);
            ins.ExecuteNonQuery();
        }
        return new StockBalance(warehouseCode, sku, 0, 0, 1);
    }

    private static StockBalance UpdateStockBalanceOptimisticLocked(
        SqliteConnection conn,
        SqliteTransaction tx,
        StockBalance current,
        int onHandDelta,
        int reservedDelta)
    {
        int nextOnHand = current.OnHand + onHandDelta;
        int nextReserved = current.Reserved + reservedDelta;
        if (nextOnHand < 0 || nextReserved < 0 || nextReserved > nextOnHand)
        {
            throw new InsufficientStockException($"{current.WarehouseCode}/{current.Sku} için geçersiz stok bakiye durumu.");
        }

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE StockBalances
            SET OnHand = @oh, Reserved = @res, RowVersion = RowVersion + 1
            WHERE WarehouseCode = @w AND Sku = @s AND RowVersion = @rv;
            """;
        cmd.Parameters.AddWithValue("@oh", nextOnHand);
        cmd.Parameters.AddWithValue("@res", nextReserved);
        cmd.Parameters.AddWithValue("@w", current.WarehouseCode);
        cmd.Parameters.AddWithValue("@s", current.Sku);
        cmd.Parameters.AddWithValue("@rv", current.RowVersion);

        if (cmd.ExecuteNonQuery() != 1)
        {
            throw new ConcurrencyConflictException($"{current.WarehouseCode}/{current.Sku} stok bakiyesinde eşzamanlı değişiklik çakışması oluştu; lütfen tekrar deneyin.");
        }

        return current with { OnHand = nextOnHand, Reserved = nextReserved, RowVersion = current.RowVersion + 1 };
    }

    private static void AppendMovementLocked(
        SqliteConnection conn,
        SqliteTransaction tx,
        string warehouseCode,
        string sku,
        MovementType type,
        int qtyDelta,
        int resDelta,
        string referenceNo,
        string note)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO StockMovements (CreatedAtUtc, WarehouseCode, Sku, MovementType, QuantityDelta, ReservedDelta, ReferenceNo, Note)
            VALUES (@dt, @w, @s, @t, @qd, @rd, @ref, @note);
            """;
        cmd.Parameters.AddWithValue("@dt", DateTime.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("@w", warehouseCode);
        cmd.Parameters.AddWithValue("@s", sku);
        cmd.Parameters.AddWithValue("@t", (int)type);
        cmd.Parameters.AddWithValue("@qd", qtyDelta);
        cmd.Parameters.AddWithValue("@rd", resDelta);
        cmd.Parameters.AddWithValue("@ref", referenceNo);
        cmd.Parameters.AddWithValue("@note", note);
        cmd.ExecuteNonQuery();
    }

    private static SalesOrder GetSalesOrderLocked(SqliteConnection conn, SqliteTransaction tx, string orderNo)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT OrderNo, CustomerName, WarehouseCode, Status, CreatedAtUtc, RowVersion FROM SalesOrders WHERE OrderNo = @no;";
        cmd.Parameters.AddWithValue("@no", orderNo);
        using var r = cmd.ExecuteReader();
        if (!r.Read())
        {
            throw new EntityNotFoundException($"'{orderNo}' numaralı satış siparişi bulunamadı.");
        }
        var dt = DateTime.Parse(r.GetString(4), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        var cust = r.GetString(1);
        var wh = r.GetString(2);
        var st = (SalesOrderStatus)r.GetInt32(3);
        var rv = r.GetInt32(5);
        r.Close();

        return new SalesOrder(orderNo, cust, wh, st, dt, rv, LoadSalesOrderLines(conn, tx, orderNo));
    }

    private static SalesOrder UpdateSalesOrderStatusOptimisticLocked(
        SqliteConnection conn,
        SqliteTransaction tx,
        SalesOrder current,
        SalesOrderStatus nextStatus)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE SalesOrders SET Status = @st, RowVersion = RowVersion + 1 WHERE OrderNo = @no AND RowVersion = @rv;";
        cmd.Parameters.AddWithValue("@st", (int)nextStatus);
        cmd.Parameters.AddWithValue("@no", current.OrderNo);
        cmd.Parameters.AddWithValue("@rv", current.RowVersion);
        if (cmd.ExecuteNonQuery() != 1)
        {
            throw new ConcurrencyConflictException($"'{current.OrderNo}' satış siparişinde eşzamanlı değişiklik çakışması oluştu; lütfen tekrar deneyin.");
        }
        return current with { Status = nextStatus, RowVersion = current.RowVersion + 1 };
    }

    private static PurchaseOrder GetPurchaseOrderLocked(SqliteConnection conn, SqliteTransaction tx, string poNo)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT PoNo, SupplierName, WarehouseCode, Status, CreatedAtUtc, RowVersion FROM PurchaseOrders WHERE PoNo = @no;";
        cmd.Parameters.AddWithValue("@no", poNo);
        using var r = cmd.ExecuteReader();
        if (!r.Read())
        {
            throw new EntityNotFoundException($"'{poNo}' numaralı satınalma emri bulunamadı.");
        }
        var sup = r.GetString(1);
        var wh = r.GetString(2);
        var st = (PurchaseOrderStatus)r.GetInt32(3);
        var dt = DateTime.Parse(r.GetString(4), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        var rv = r.GetInt32(5);
        r.Close();
        return new PurchaseOrder(poNo, sup, wh, st, dt, rv, LoadPurchaseOrderLines(conn, tx, poNo));
    }

    private static PurchaseOrder UpdatePurchaseOrderStatusOptimisticLocked(
        SqliteConnection conn,
        SqliteTransaction tx,
        PurchaseOrder current,
        PurchaseOrderStatus nextStatus)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE PurchaseOrders SET Status = @st, RowVersion = RowVersion + 1 WHERE PoNo = @no AND RowVersion = @rv;";
        cmd.Parameters.AddWithValue("@st", (int)nextStatus);
        cmd.Parameters.AddWithValue("@no", current.PoNo);
        cmd.Parameters.AddWithValue("@rv", current.RowVersion);
        if (cmd.ExecuteNonQuery() != 1)
        {
            throw new ConcurrencyConflictException($"'{current.PoNo}' satınalma emrinde eşzamanlı değişiklik çakışması oluştu; lütfen tekrar deneyin.");
        }
        return current with { Status = nextStatus, RowVersion = current.RowVersion + 1 };
    }

    private static JournalEntry InsertJournalEntryLocked(
        SqliteConnection conn,
        SqliteTransaction tx,
        string sourceType,
        string sourceNo,
        string description,
        IReadOnlyList<JournalLine> lines,
        bool isReversal = false,
        string? reversedEntryNo = null)
    {
        ErpInvariants.ValidateJournalBalanced(lines);

        foreach (var line in lines)
        {
            using var acmd = conn.CreateCommand();
            acmd.Transaction = tx;
            acmd.CommandText = "SELECT COUNT(1) FROM LedgerAccounts WHERE Code = @c;";
            acmd.Parameters.AddWithValue("@c", line.AccountCode);
            if (Convert.ToInt32(acmd.ExecuteScalar()) == 0)
            {
                throw new EntityNotFoundException($"'{line.AccountCode}' kodlu muhasebe hesabı bulunamadı.");
            }
        }

        var entryNo = GenerateDocNo(conn, tx, "JournalEntries", "YEV");
        var now = DateTime.UtcNow;

        using (var hcmd = conn.CreateCommand())
        {
            hcmd.Transaction = tx;
            hcmd.CommandText = """
                INSERT INTO JournalEntries (EntryNo, EntryDateUtc, SourceType, SourceNo, Description, IsReversal, ReversedEntryNo)
                VALUES (@no, @dt, @st, @sn, @desc, @rev, @revNo);
                """;
            hcmd.Parameters.AddWithValue("@no", entryNo);
            hcmd.Parameters.AddWithValue("@dt", now.ToString("O"));
            hcmd.Parameters.AddWithValue("@st", sourceType);
            hcmd.Parameters.AddWithValue("@sn", sourceNo);
            hcmd.Parameters.AddWithValue("@desc", description);
            hcmd.Parameters.AddWithValue("@rev", isReversal ? 1 : 0);
            hcmd.Parameters.AddWithValue("@revNo", (object?)reversedEntryNo ?? DBNull.Value);
            hcmd.ExecuteNonQuery();
        }

        foreach (var l in lines)
        {
            using var lcmd = conn.CreateCommand();
            lcmd.Transaction = tx;
            lcmd.CommandText = "INSERT INTO JournalLines (EntryNo, AccountCode, Debit, Credit, Description) VALUES (@no, @ac, @d, @c, @desc);";
            lcmd.Parameters.AddWithValue("@no", entryNo);
            lcmd.Parameters.AddWithValue("@ac", l.AccountCode);
            lcmd.Parameters.AddWithValue("@d", decimal.Round(l.Debit, 2, MidpointRounding.AwayFromZero));
            lcmd.Parameters.AddWithValue("@c", decimal.Round(l.Credit, 2, MidpointRounding.AwayFromZero));
            lcmd.Parameters.AddWithValue("@desc", l.Description);
            lcmd.ExecuteNonQuery();
        }

        return new JournalEntry(entryNo, now, sourceType, sourceNo, description, lines, isReversal, reversedEntryNo);
    }

    private static IReadOnlyList<SalesOrderLine> LoadSalesOrderLines(SqliteConnection conn, SqliteTransaction? tx, string orderNo)
    {
        var list = new List<SalesOrderLine>();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT Sku, Quantity, UnitPrice, VatRate FROM SalesOrderLines WHERE OrderNo = @no ORDER BY Sku;";
        cmd.Parameters.AddWithValue("@no", orderNo);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new SalesOrderLine(r.GetString(0), r.GetInt32(1), r.GetDecimal(2), r.GetDecimal(3)));
        }
        return list;
    }

    private static IReadOnlyList<PurchaseOrderLine> LoadPurchaseOrderLines(SqliteConnection conn, SqliteTransaction? tx, string poNo)
    {
        var list = new List<PurchaseOrderLine>();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT Sku, OrderedQty, ReceivedQty, InvoicedQty, UnitCost, VatRate FROM PurchaseOrderLines WHERE PoNo = @no ORDER BY Sku;";
        cmd.Parameters.AddWithValue("@no", poNo);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new PurchaseOrderLine(r.GetString(0), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3), r.GetDecimal(4), r.GetDecimal(5)));
        }
        return list;
    }

    private static IReadOnlyList<JournalLine> LoadJournalLines(SqliteConnection conn, SqliteTransaction? tx, string entryNo)
    {
        var list = new List<JournalLine>();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT AccountCode, Debit, Credit, Description FROM JournalLines WHERE EntryNo = @no ORDER BY Id;";
        cmd.Parameters.AddWithValue("@no", entryNo);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new JournalLine(r.GetString(0), r.GetDecimal(1), r.GetDecimal(2), r.GetString(3)));
        }
        return list;
    }

    private static string GenerateDocNo(SqliteConnection conn, SqliteTransaction tx, string table, string prefix)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"SELECT COUNT(1) FROM {table};";
        var seq = Convert.ToInt32(cmd.ExecuteScalar()) + 1;
        return $"{prefix}-{seq:D4}";
    }

    private static Product ReadProduct(SqliteDataReader r) => new(
        r.GetString(0),
        r.GetString(1),
        r.GetString(2),
        r.GetDecimal(3),
        r.GetDecimal(4),
        r.GetDecimal(5),
        r.GetInt32(6),
        r.GetString(7),
        r.GetString(8));

    private static int ScalarInt(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private static string NormalizeKey(string? value, string field)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ValidationException($"{TurkishLabels.FieldName(field)} zorunludur.");
        }
        return value.Trim().ToUpperInvariant();
    }
}
