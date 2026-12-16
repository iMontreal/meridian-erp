using System.Data;
using System.Data.Common;
using MeridianERP.Core.Domain;

namespace MeridianERP.Infrastructure.Data;

public interface ISqlDialect
{
    string Name { get; }
    bool RequiresWriteGate { get; }
    string RowUpdateLockHint { get; }
    string SequenceLockHint { get; }

    DbConnection CreateOpenConnection(string connectionString);
    void InitializeSchema(DbConnection conn);
    string FormatLimitedSelect(string selectColumnsAndBody, string orderBy, string limitParamName);
    object ToDbUtc(DateTime utcNow);
    DateTime FromDbUtc(IDataRecord record, int ordinal);

    void SeedAccountIfMissing(DbConnection conn, DbTransaction tx, LedgerAccount account);
    void UpsertWarehouse(DbConnection conn, DbTransaction tx, Warehouse wh);
    void UpsertProduct(DbConnection conn, DbTransaction tx, Product product);
    Exception? TranslateConcurrencyException(Exception ex);
}
