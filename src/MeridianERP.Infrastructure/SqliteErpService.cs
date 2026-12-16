using MeridianERP.Infrastructure.Data;
using Microsoft.Data.Sqlite;

namespace MeridianERP.Infrastructure;

public sealed class SqliteErpService : RelationalErpService
{
    public SqliteErpService(string databasePath)
        : base(BuildConnectionString(databasePath), new SqliteDialect())
    {
    }

    public static string DefaultDatabasePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MeridianERP-TR",
        "meridian.db");

    private static string BuildConnectionString(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
        {
            throw new ArgumentException("Veritabanı yolu boş olamaz.", nameof(databasePath));
        }

        var fullPath = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

        return new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
            DefaultTimeout = 10
        }.ToString();
    }
}
