using System.Data;
using System.Data.Common;
using System.Globalization;
using MeridianERP.Core.Domain;
using Microsoft.Data.SqlClient;

namespace MeridianERP.Infrastructure.Data;

public sealed class SqlServerDialect : ISqlDialect
{
    public string Name => "SqlServer";
    public bool RequiresWriteGate => false;
    public string RowUpdateLockHint => " WITH (UPDLOCK, ROWLOCK)";
    public string SequenceLockHint => " WITH (TABLOCKX, HOLDLOCK)";

    public static void EnsureDatabaseCreated(string connectionString)
    {
        var csb = new SqlConnectionStringBuilder(connectionString);
        string dbName = csb.InitialCatalog;
        if (string.IsNullOrWhiteSpace(dbName) || string.Equals(dbName, "master", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var masterCsb = new SqlConnectionStringBuilder(connectionString)
        {
            InitialCatalog = "master"
        };
        using var masterConn = new SqlConnection(masterCsb.ConnectionString);
        masterConn.Open();
        using var cmd = masterConn.CreateCommand();
        string safeDbLiteral = dbName.Replace("]", "]]", StringComparison.Ordinal);
        cmd.CommandText = $"IF DB_ID(@db) IS NULL CREATE DATABASE [{safeDbLiteral}];";
        cmd.Parameters.AddWithValue("@db", dbName);
        cmd.ExecuteNonQuery();
    }

    public DbConnection CreateOpenConnection(string connectionString)
    {
        var conn = new SqlConnection(connectionString);
        conn.Open();
        return conn;
    }

    public void InitializeSchema(DbConnection conn)
    {
        using var ddl = conn.CreateCommand();
        ddl.CommandText = """
            IF OBJECT_ID(N'dbo.Warehouses', N'U') IS NULL
            CREATE TABLE dbo.Warehouses (
                Code NVARCHAR(64) PRIMARY KEY,
                Name NVARCHAR(200) NOT NULL,
                City NVARCHAR(100) NOT NULL,
                IsActive BIT NOT NULL
            );

            IF OBJECT_ID(N'dbo.Products', N'U') IS NULL
            CREATE TABLE dbo.Products (
                Sku NVARCHAR(64) PRIMARY KEY,
                Name NVARCHAR(200) NOT NULL,
                Category NVARCHAR(100) NOT NULL,
                UnitPrice DECIMAL(18,2) NOT NULL,
                CostPrice DECIMAL(18,2) NOT NULL,
                VatRate DECIMAL(9,4) NOT NULL,
                ReorderAt INT NOT NULL,
                DefaultSupplier NVARCHAR(200) NOT NULL,
                Description NVARCHAR(500) NOT NULL
            );

            IF OBJECT_ID(N'dbo.StockBalances', N'U') IS NULL
            CREATE TABLE dbo.StockBalances (
                WarehouseCode NVARCHAR(64) NOT NULL REFERENCES dbo.Warehouses(Code),
                Sku NVARCHAR(64) NOT NULL REFERENCES dbo.Products(Sku),
                OnHand INT NOT NULL CHECK (OnHand >= 0),
                Reserved INT NOT NULL CHECK (Reserved >= 0),
                RowVersion INT NOT NULL,
                PRIMARY KEY (WarehouseCode, Sku),
                CONSTRAINT CK_StockBalances_Reserved CHECK (Reserved <= OnHand)
            );

            IF OBJECT_ID(N'dbo.StockMovements', N'U') IS NULL
            CREATE TABLE dbo.StockMovements (
                Id BIGINT IDENTITY(1,1) PRIMARY KEY,
                CreatedAtUtc DATETIME2 NOT NULL,
                WarehouseCode NVARCHAR(64) NOT NULL,
                Sku NVARCHAR(64) NOT NULL,
                MovementType INT NOT NULL,
                QuantityDelta INT NOT NULL,
                ReservedDelta INT NOT NULL,
                ReferenceNo NVARCHAR(64) NOT NULL,
                Note NVARCHAR(400) NOT NULL
            );

            IF OBJECT_ID(N'dbo.SalesOrders', N'U') IS NULL
            CREATE TABLE dbo.SalesOrders (
                OrderNo NVARCHAR(64) PRIMARY KEY,
                CustomerName NVARCHAR(200) NOT NULL,
                WarehouseCode NVARCHAR(64) NOT NULL REFERENCES dbo.Warehouses(Code),
                Status INT NOT NULL,
                CreatedAtUtc DATETIME2 NOT NULL,
                RowVersion INT NOT NULL
            );

            IF OBJECT_ID(N'dbo.SalesOrderLines', N'U') IS NULL
            CREATE TABLE dbo.SalesOrderLines (
                OrderNo NVARCHAR(64) NOT NULL REFERENCES dbo.SalesOrders(OrderNo),
                Sku NVARCHAR(64) NOT NULL REFERENCES dbo.Products(Sku),
                Quantity INT NOT NULL,
                UnitPrice DECIMAL(18,2) NOT NULL,
                VatRate DECIMAL(9,4) NOT NULL,
                PRIMARY KEY (OrderNo, Sku)
            );

            IF OBJECT_ID(N'dbo.PurchaseOrders', N'U') IS NULL
            CREATE TABLE dbo.PurchaseOrders (
                PoNo NVARCHAR(64) PRIMARY KEY,
                SupplierName NVARCHAR(200) NOT NULL,
                WarehouseCode NVARCHAR(64) NOT NULL REFERENCES dbo.Warehouses(Code),
                Status INT NOT NULL,
                CreatedAtUtc DATETIME2 NOT NULL,
                RowVersion INT NOT NULL
            );

            IF OBJECT_ID(N'dbo.PurchaseOrderLines', N'U') IS NULL
            CREATE TABLE dbo.PurchaseOrderLines (
                PoNo NVARCHAR(64) NOT NULL REFERENCES dbo.PurchaseOrders(PoNo),
                Sku NVARCHAR(64) NOT NULL REFERENCES dbo.Products(Sku),
                OrderedQty INT NOT NULL,
                ReceivedQty INT NOT NULL,
                InvoicedQty INT NOT NULL,
                UnitCost DECIMAL(18,2) NOT NULL,
                VatRate DECIMAL(9,4) NOT NULL,
                PRIMARY KEY (PoNo, Sku)
            );

            IF OBJECT_ID(N'dbo.GoodsReceipts', N'U') IS NULL
            CREATE TABLE dbo.GoodsReceipts (
                ReceiptNo NVARCHAR(64) PRIMARY KEY,
                PoNo NVARCHAR(64) NOT NULL REFERENCES dbo.PurchaseOrders(PoNo),
                WarehouseCode NVARCHAR(64) NOT NULL,
                ReceivedAtUtc DATETIME2 NOT NULL
            );

            IF OBJECT_ID(N'dbo.GoodsReceiptLines', N'U') IS NULL
            CREATE TABLE dbo.GoodsReceiptLines (
                ReceiptNo NVARCHAR(64) NOT NULL REFERENCES dbo.GoodsReceipts(ReceiptNo),
                Sku NVARCHAR(64) NOT NULL,
                Quantity INT NOT NULL,
                PRIMARY KEY (ReceiptNo, Sku)
            );

            IF OBJECT_ID(N'dbo.VendorInvoices', N'U') IS NULL
            CREATE TABLE dbo.VendorInvoices (
                InvoiceNo NVARCHAR(64) PRIMARY KEY,
                PoNo NVARCHAR(64) NOT NULL REFERENCES dbo.PurchaseOrders(PoNo),
                PostedAtUtc DATETIME2 NOT NULL,
                TotalNet DECIMAL(18,2) NOT NULL,
                TotalVat DECIMAL(18,2) NOT NULL,
                TotalGross DECIMAL(18,2) NOT NULL
            );

            IF OBJECT_ID(N'dbo.VendorInvoiceLines', N'U') IS NULL
            CREATE TABLE dbo.VendorInvoiceLines (
                InvoiceNo NVARCHAR(64) NOT NULL REFERENCES dbo.VendorInvoices(InvoiceNo),
                Sku NVARCHAR(64) NOT NULL,
                Quantity INT NOT NULL,
                UnitCost DECIMAL(18,2) NOT NULL,
                VatRate DECIMAL(9,4) NOT NULL,
                PRIMARY KEY (InvoiceNo, Sku)
            );

            IF OBJECT_ID(N'dbo.LedgerAccounts', N'U') IS NULL
            CREATE TABLE dbo.LedgerAccounts (
                Code NVARCHAR(32) PRIMARY KEY,
                Name NVARCHAR(200) NOT NULL,
                Type INT NOT NULL
            );

            IF OBJECT_ID(N'dbo.JournalEntries', N'U') IS NULL
            CREATE TABLE dbo.JournalEntries (
                EntryNo NVARCHAR(64) PRIMARY KEY,
                EntryDateUtc DATETIME2 NOT NULL,
                SourceType NVARCHAR(64) NOT NULL,
                SourceNo NVARCHAR(64) NOT NULL,
                Description NVARCHAR(400) NOT NULL,
                IsReversal BIT NOT NULL,
                ReversedEntryNo NVARCHAR(64) NULL
            );

            IF OBJECT_ID(N'dbo.JournalLines', N'U') IS NULL
            CREATE TABLE dbo.JournalLines (
                Id BIGINT IDENTITY(1,1) PRIMARY KEY,
                EntryNo NVARCHAR(64) NOT NULL REFERENCES dbo.JournalEntries(EntryNo),
                AccountCode NVARCHAR(32) NOT NULL REFERENCES dbo.LedgerAccounts(Code),
                Debit DECIMAL(18,2) NOT NULL,
                Credit DECIMAL(18,2) NOT NULL,
                Description NVARCHAR(400) NOT NULL
            );

            IF OBJECT_ID(N'dbo.IdempotencyRecords', N'U') IS NULL
            CREATE TABLE dbo.IdempotencyRecords (
                IdemKey NVARCHAR(128) PRIMARY KEY,
                Operation NVARCHAR(128) NOT NULL,
                ResultJson NVARCHAR(MAX) NOT NULL,
                CreatedAtUtc DATETIME2 NOT NULL
            );
            """;
        ddl.ExecuteNonQuery();
    }

    public string FormatLimitedSelect(string selectColumnsAndBody, string orderBy, string limitParamName) =>
        $"SELECT TOP (@{limitParamName}) {selectColumnsAndBody} ORDER BY {orderBy};";

    public object ToDbUtc(DateTime utcNow) => utcNow;

    public DateTime FromDbUtc(IDataRecord record, int ordinal)
    {
        object v = record.GetValue(ordinal);
        if (v is DateTime dt)
        {
            return DateTime.SpecifyKind(dt, DateTimeKind.Utc);
        }
        return DateTime.Parse(Convert.ToString(v, CultureInfo.InvariantCulture)!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
    }

    public void SeedAccountIfMissing(DbConnection conn, DbTransaction tx, LedgerAccount account)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            IF NOT EXISTS (SELECT 1 FROM dbo.LedgerAccounts WHERE Code = @c)
                INSERT INTO dbo.LedgerAccounts (Code, Name, Type) VALUES (@c, @n, @t);
            """;
        SqliteDialect.AddParam(cmd, "@c", account.Code);
        SqliteDialect.AddParam(cmd, "@n", account.Name);
        SqliteDialect.AddParam(cmd, "@t", (int)account.Type);
        cmd.ExecuteNonQuery();
    }

    public void UpsertWarehouse(DbConnection conn, DbTransaction tx, Warehouse wh)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE dbo.Warehouses SET Name = @n, City = @city, IsActive = @act WHERE Code = @c;
            IF @@ROWCOUNT = 0
                INSERT INTO dbo.Warehouses (Code, Name, City, IsActive) VALUES (@c, @n, @city, @act);
            """;
        SqliteDialect.AddParam(cmd, "@c", wh.Code);
        SqliteDialect.AddParam(cmd, "@n", wh.Name);
        SqliteDialect.AddParam(cmd, "@city", wh.City);
        SqliteDialect.AddParam(cmd, "@act", wh.IsActive ? 1 : 0);
        cmd.ExecuteNonQuery();
    }

    public void UpsertProduct(DbConnection conn, DbTransaction tx, Product p)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE dbo.Products
            SET Name = @name, Category = @cat, UnitPrice = @up, CostPrice = @cp, VatRate = @vat, ReorderAt = @ra, DefaultSupplier = @sup, Description = @desc
            WHERE Sku = @sku;
            IF @@ROWCOUNT = 0
                INSERT INTO dbo.Products (Sku, Name, Category, UnitPrice, CostPrice, VatRate, ReorderAt, DefaultSupplier, Description)
                VALUES (@sku, @name, @cat, @up, @cp, @vat, @ra, @sup, @desc);
            """;
        SqliteDialect.AddParam(cmd, "@sku", p.Sku);
        SqliteDialect.AddParam(cmd, "@name", p.Name);
        SqliteDialect.AddParam(cmd, "@cat", p.Category);
        SqliteDialect.AddParam(cmd, "@up", p.UnitPrice);
        SqliteDialect.AddParam(cmd, "@cp", p.CostPrice);
        SqliteDialect.AddParam(cmd, "@vat", p.VatRate);
        SqliteDialect.AddParam(cmd, "@ra", p.ReorderAt);
        SqliteDialect.AddParam(cmd, "@sup", p.DefaultSupplier);
        SqliteDialect.AddParam(cmd, "@desc", p.Description);
        cmd.ExecuteNonQuery();
    }

    public Exception? TranslateConcurrencyException(Exception ex)
    {
        if (ex is SqlException sqlEx && (sqlEx.Number == 1205 || sqlEx.Number == 3960 || sqlEx.Number == 2627 || sqlEx.Number == 2601))
        {
            return new ConcurrencyConflictException("Veritabanı eşzamanlı işlem çakışması oluştu; lütfen tekrar deneyin.");
        }
        return null;
    }
}
