using MeridianERP.Infrastructure;
using Microsoft.Data.SqlClient;
using Xunit;

namespace MeridianERP.Tests;

[Trait("Category", "SqlServer")]
public sealed class SqlServerIntegrationTests : IDisposable
{
    private readonly string _dbName;
    private readonly string _connectionString;
    private readonly bool _dropOnDispose;

    public SqlServerIntegrationTests()
    {
        string? envConn = Environment.GetEnvironmentVariable("MERIDIAN_TEST_SQLSERVER");
        if (!string.IsNullOrWhiteSpace(envConn))
        {
            var csb = new SqlConnectionStringBuilder(envConn);
            _dbName = csb.InitialCatalog;
            _connectionString = envConn;
            _dropOnDispose = false;
        }
        else
        {
            _dbName = $"MeridianErpTest_{Guid.NewGuid():N}";
            _connectionString = $"Server=(localdb)\\MSSQLLocalDB;Initial Catalog={_dbName};Integrated Security=True;TrustServerCertificate=True;";
            _dropOnDispose = true;
        }
    }

    public void Dispose()
    {
        SqlConnection.ClearAllPools();
        if (!_dropOnDispose || string.IsNullOrWhiteSpace(_dbName))
        {
            return;
        }

        try
        {
            var masterCs = "Server=(localdb)\\MSSQLLocalDB;Initial Catalog=master;Integrated Security=True;TrustServerCertificate=True;";
            using var conn = new SqlConnection(masterCs);
            conn.Open();
            using var cmd = conn.CreateCommand();
            string safe = _dbName.Replace("]", "]]", StringComparison.Ordinal);
            cmd.CommandText = $"""
                IF DB_ID(@db) IS NOT NULL
                BEGIN
                    ALTER DATABASE [{safe}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                    DROP DATABASE [{safe}];
                END
                """;
            cmd.Parameters.AddWithValue("@db", _dbName);
            cmd.ExecuteNonQuery();
        }
        catch
        {
            // LocalDB test veritabanı temizliği başarısız olursa test sonucunu bozma.
        }
    }

    [Fact]
    public async Task SqlServer_FullLifecycleThreeWayMatchAndConcurrencyRace_Pass()
    {
        var erp = new SqlServerErpService(_connectionString);
        erp.EnsureSeeded();

        ErpBehaviorAssertions.AssertSeededTrialBalanceIsBalanced(erp);
        ErpBehaviorAssertions.AssertOrderToCashFullLifecycle(erp);
        ErpBehaviorAssertions.AssertThreeWayMatch(erp);
        await ErpBehaviorAssertions.AssertConcurrentConfirmNeverOversells(erp);
    }
}
