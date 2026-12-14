using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace DocumentControl.Infrastructure.Persistence;

/// <summary>
/// Перехватчик EF Core, применяющий per-connection PRAGMA (busy_timeout, synchronous, foreign_keys)
/// при каждом открытии SQLite-соединения из пула.
/// </summary>
public sealed class SqlitePragmaConnectionInterceptor : DbConnectionInterceptor
{
    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        SqliteConnectionHelper.ApplyConnectionPragmas(connection);
        base.ConnectionOpened(connection, eventData);
    }

    public override async Task ConnectionOpenedAsync(
        DbConnection connection,
        ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        await SqliteConnectionHelper.ApplyConnectionPragmasAsync(connection, cancellationToken);
        await base.ConnectionOpenedAsync(connection, eventData, cancellationToken);
    }
}
