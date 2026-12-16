using System.Data;
using System.Data.Common;
using System.Globalization;
using MeridianERP.Core.Domain;
using Microsoft.Data.Sqlite;

namespace MeridianERP.Infrastructure.Data;

public sealed class SqliteDialect : ISqlDialect
{
    public string Name => "SQLite";
    public bool RequiresWriteGate => true;
    public string RowUpdateLockHint => string.Empty;
    public string SequenceLockHint => string.Empty;

    public DbConnection CreateOpenConnection(string connectionString)
    {
        var conn = new SqliteConnection(connectionString);
        conn.Open();
        using var fk = conn.CreateCommand();
        fk.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;";
        fk.ExecuteNonQuery();
        return conn;
    }

    public void InitializeSchema(DbConnection conn)
    {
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

    public string FormatLimitedSelect(string selectColumnsAndBody, string orderBy, string limitParamName) =>
        $"SELECT {selectColumnsAndBody} ORDER BY {orderBy} LIMIT @{limitParamName};";

    public object ToDbUtc(DateTime utcNow) => utcNow.ToString("O");

    public DateTime FromDbUtc(IDataRecord record, int ordinal) =>
        DateTime.Parse(record.GetString(ordinal), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    public void SeedAccountIfMissing(DbConnection conn, DbTransaction tx, LedgerAccount account)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT OR IGNORE INTO LedgerAccounts (Code, Name, Type) VALUES (@c, @n, @t);";
        AddParam(cmd, "@c", account.Code);
        AddParam(cmd, "@n", account.Name);
        AddParam(cmd, "@t", (int)account.Type);
        cmd.ExecuteNonQuery();
    }

    public void UpsertWarehouse(DbConnection conn, DbTransaction tx, Warehouse wh)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO Warehouses (Code, Name, City, IsActive) VALUES (@c, @n, @city, @act)
            ON CONFLICT(Code) DO UPDATE SET Name = excluded.Name, City = excluded.City, IsActive = excluded.IsActive;
            """;
        AddParam(cmd, "@c", wh.Code);
        AddParam(cmd, "@n", wh.Name);
        AddParam(cmd, "@city", wh.City);
        AddParam(cmd, "@act", wh.IsActive ? 1 : 0);
        cmd.ExecuteNonQuery();
    }

    public void UpsertProduct(DbConnection conn, DbTransaction tx, Product p)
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
        AddParam(cmd, "@sku", p.Sku);
        AddParam(cmd, "@name", p.Name);
        AddParam(cmd, "@cat", p.Category);
        AddParam(cmd, "@up", p.UnitPrice);
        AddParam(cmd, "@cp", p.CostPrice);
        AddParam(cmd, "@vat", p.VatRate);
        AddParam(cmd, "@ra", p.ReorderAt);
        AddParam(cmd, "@sup", p.DefaultSupplier);
        AddParam(cmd, "@desc", p.Description);
        cmd.ExecuteNonQuery();
    }

    public Exception? TranslateConcurrencyException(Exception ex) => null;

    internal static void AddParam(DbCommand cmd, string name, object? value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value ?? DBNull.Value;
        cmd.Parameters.Add(p);
    }
}
