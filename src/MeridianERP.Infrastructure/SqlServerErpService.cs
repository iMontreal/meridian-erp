using MeridianERP.Infrastructure.Data;

namespace MeridianERP.Infrastructure;

public sealed class SqlServerErpService : RelationalErpService
{
    public SqlServerErpService(string connectionString)
        : base(PrepareDatabase(connectionString), new SqlServerDialect())
    {
    }

    private static string PrepareDatabase(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("SQL Server bağlantı dizesi boş olamaz.", nameof(connectionString));
        }

        SqlServerDialect.EnsureDatabaseCreated(connectionString);
        return connectionString;
    }
}
