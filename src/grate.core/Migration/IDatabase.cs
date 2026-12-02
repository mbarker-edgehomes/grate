using System.Data.Common;
using grate.Configuration;
using Microsoft.Extensions.Logging;

namespace grate.Migration;

public interface IDatabase : IAsyncDisposable, ICloneable
{
    string? ServerName { get; }
    string? DatabaseName { get; }
    string DatabaseType { get; }
    string MasterDatabaseName { get; }
    bool SupportsDdlTransactions { get; }

    bool SplitBatchStatements { get; }
    public string ScriptsRunTable { get; }
    public string ScriptsRunErrorsTable { get; }
    public string VersionTable { get; }
    DbConnection ActiveConnection { set; }
    bool SupportsSchemas { get; }

    Task InitializeConnections(GrateConfiguration configuration);
    Task OpenConnection();
    Task CloseConnection();
    Task OpenAdminConnection();
    Task CloseAdminConnection();
    Task CreateDatabase();
    Task RestoreDatabase(string backupPath);

    void SetLogger(ILogger logger);

    /// <summary>
    /// Drops the database if it exists, and does nothing if it doesn't.
    /// </summary>
    /// <returns></returns>
    Task DropDatabase();

    Task<bool> DatabaseExists();
    Task<string> GetCurrentVersion();
    Task<long> VersionTheDatabase(string newVersion);
    void Rollback();
    Task RunSql(string sql, ConnectionType connectionType, TransactionHandling transactionHandling);
    Task<string?> GetCurrentHash(string scriptName);

    /// <summary>
    /// Returns the catalog text of views, procedures, functions, and triggers named by <paramref name="sql"/>.
    /// Null means the script does not name any of those objects.
    /// </summary>
    Task<string?> TryGetObjectDefinitions(string sql) => Task.FromResult<string?>(null);

    /// <summary>
    /// User schema names visible on the open connection. Empty when this provider has no schema catalog.
    /// </summary>
    Task<IReadOnlyList<string>> ListUserSchemas() => Task.FromResult<IReadOnlyList<string>>([]);

    /// <summary>
    /// Returns the definition fingerprint stored for <paramref name="scriptName"/>, or null when none is stored.
    /// </summary>
    Task<string?> GetDriftHash(string scriptName) => Task.FromResult<string?>(null);

    /// <summary>
    /// Stores the definition fingerprint captured after <paramref name="scriptName"/> was applied.
    /// </summary>
    Task UpsertDriftHash(string scriptName, string definitionHash) => Task.CompletedTask;

    Task<bool> HasRun(string scriptName, TransactionHandling transactionHandling);
    Task InsertScriptRun(string scriptName, string? sql, string hash, bool runOnce, long versionId,
        TransactionHandling transactionHandling);
    Task InsertScriptRunError(string scriptName, string? sql, string errorSql, string errorMessage, long versionId);
    Task<bool> VersionTableExists();
    Task<bool> GrateInternalTablesAreProperlyLogged();
    Task ChangeVersionStatus(string status, long versionId);
    Task DeleteVersionRecord(long versionId);
    void SetDefaultConnectionActive();
    Task<IDisposable> OpenNewActiveConnection();
    Task OpenActiveConnection();
    Task<string?> ExistingTable(string schemaName, string tableName);

    /// <summary>
    /// Split a sql into multiple statements (if supported), or just returns the whole sql in one item, if not supported
    /// </summary>
    /// <param name="sql"></param>
    /// <returns></returns>
    IEnumerable<string> GetStatements(string sql);

    void ThrowScriptFailed(MigrationsFolder folder, string file, string? scriptText, Exception exception);
}
