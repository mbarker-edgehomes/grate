using Dapper;
using grate.Configuration;
using grate.Migration;
using TestCommon.TestInfrastructure;
using static grate.Configuration.KnownFolderKeys;

namespace TestCommon.Generic.Running_MigrationScripts;

//[TestFixture]
// ReSharper disable once InconsistentNaming
public abstract class Anytime_scripts(IGrateTestContext context, ITestOutputHelper testOutput)
    : MigrationsScriptsBase(context, testOutput)
{
    protected Anytime_scripts() : this(null!, null!)
    {
    }


    [Fact]
    public async Task Are_not_run_more_than_once_when_unchanged()
    {
        var db = TestConfig.RandomDatabase();

        var parent = CreateRandomTempDirectory();
        var knownFolders = Folders.Default;
        CreateDummySql(parent, knownFolders[Sprocs]);

        var config = GrateConfigurationBuilder.Create(Context.DefaultConfiguration)
            .WithConnectionString(Context.ConnectionString(db))
            .WithFolders(knownFolders)
            .WithSqlFilesDirectory(parent)
            .Build();

        await using (var migrator = Context.Migrator.WithConfiguration(config))
        {
            await migrator.Migrate();
        }
        await using (var migrator = Context.Migrator.WithConfiguration(config))
        {
            await migrator.Migrate();
        }

        string[] scripts;
        string sql = $"SELECT script_name FROM {Context.Syntax.TableWithSchema("grate", "ScriptsRun")}";

        using (var conn = Context.External.CreateDbConnection(db))
        {
            scripts = (await conn.QueryAsync<string>(sql)).ToArray();
        }

        Assert.Single(scripts);

        //await Context.DropDatabase(db);
    }

    [Fact]
    public async Task Are_run_again_if_changed_between_runs()
    {
        var db = TestConfig.RandomDatabase();

        var parent = CreateRandomTempDirectory();
        var knownFolders = Folders.Default;
        CreateDummySql(parent, knownFolders[Sprocs]);

        var config = GrateConfigurationBuilder.Create(Context.DefaultConfiguration)
            .WithConnectionString(Context.ConnectionString(db))
            .WithFolders(knownFolders)
            .WithSqlFilesDirectory(parent)
            .Build();

        await using (var migrator = Context.Migrator.WithConfiguration(config))
        {
            await migrator.Migrate();
        }

        WriteSomeOtherSql(parent, knownFolders[Sprocs]);

        await using (var migrator = Context.Migrator.WithConfiguration(config))
        {
            await migrator.Migrate();
        }

        string[] scripts;
        string sql = $"SELECT text_of_script FROM {Context.Syntax.TableWithSchema("grate", "ScriptsRun")} ORDER BY id";

        using (var conn = Context.External.CreateDbConnection(db))
        {
            scripts = (await conn.QueryAsync<string>(sql)).ToArray();
        }

        Assert.Equal(2, scripts.Length);

        Assert.Equal(Context.Sql.SelectVersion, scripts.First());
        Assert.Equal(Context.Syntax.CurrentDatabase, scripts.Last());

        //await Context.DropDatabase(db);
    }

    [Fact]
    public async Task Do_not_have_text_logged_if_flag_set()
    {
        var db = TestConfig.RandomDatabase();

        IGrateMigrator? migrator;

        var parent = CreateRandomTempDirectory();
        var knownFolders = Folders.Default;
        CreateDummySql(parent, knownFolders[Sprocs]);

        var config = GrateConfigurationBuilder.Create(Context.DefaultConfiguration)
            .WithConnectionString(Context.ConnectionString(db))
            .WithSqlFilesDirectory(parent)
            .DoNotStoreScriptsRunText() // important
            .Build();

        await using (migrator = Context.Migrator.WithConfiguration(config))
        {
            await migrator.Migrate();
        }

        string[] scripts;
        string sql = $"SELECT text_of_script FROM {Context.Syntax.TableWithSchema("grate", "ScriptsRun")}";

        using (var conn = Context.External.CreateDbConnection(db))
        {
            scripts = (await conn.QueryAsync<string>(sql)).ToArray();
        }

        Assert.Single(scripts);
        Assert.Null(scripts.Single());

        //await Context.DropDatabase(db);
    }

    [Fact]
    public async Task Do_have_text_logged_by_default()
    {
        var db = TestConfig.RandomDatabase();

        IGrateMigrator? migrator;

        var parent = CreateRandomTempDirectory();
        var knownFolders = Folders.Default;
        CreateDummySql(parent, knownFolders[Sprocs]);

        var config = GrateConfigurationBuilder.Create(Context.DefaultConfiguration)
            .WithConnectionString(Context.ConnectionString(db))
            .WithSqlFilesDirectory(parent)
            .Build();

        await using (migrator = Context.External.Migrator.WithConfiguration(config))
        {
            await migrator.Migrate();
        }

        string[] scripts;
        string sql = $"SELECT text_of_script FROM {Context.Syntax.TableWithSchema("grate", "ScriptsRun")}";

        using (var conn = Context.External.CreateDbConnection(db))
        {
            scripts = (await conn.QueryAsync<string>(sql)).ToArray();
        }

        Assert.Single(scripts);
        Assert.Equal(Context.Sql.SelectVersion, scripts.Single());

        //await Context.DropDatabase(db);
    }

    [Fact]
    public async Task Are_run_more_than_once_when_unchanged_but_flag_set()
    {
        var db = TestConfig.RandomDatabase();

        IGrateMigrator? migrator;

        var parent = CreateRandomTempDirectory();
        var knownFolders = Folders.Default;
        CreateDummySql(parent, knownFolders[Sprocs]);

        var config = GrateConfigurationBuilder.Create(Context.DefaultConfiguration)
            .WithConnectionString(Context.ConnectionString(db))
            .WithSqlFilesDirectory(parent)
            .RunAllAnyTimeScripts() // important
            .Build();

        await using (migrator = Context.Migrator.WithConfiguration(config))
        {
            await migrator.Migrate();
        }
        await using (migrator = Context.Migrator.WithConfiguration(config))
        {
            await migrator.Migrate();
        }

        string[] scripts;
        string sql = $"SELECT script_name FROM {Context.Syntax.TableWithSchema("grate", "ScriptsRun")}";

        using (var conn = Context.External.CreateDbConnection(db))
        {
            scripts = (await conn.QueryAsync<string>(sql)).ToArray();
        }

        Assert.Equal(2, scripts.Length);

        //await Context.DropDatabase(db);
    }

    [Fact]
    public async Task Are_reapplied_when_a_view_drifts_and_repair_is_enabled()
    {
        var db = TestConfig.RandomDatabase();
        var config = DriftConfiguration(db, repairDrift: true);

        await using (var migrator = Context.Migrator.WithConfiguration(config))
        {
            await migrator.Migrate();
        }

        Assert.Equal("original", await ReadDriftValue(db));
        await ReplaceDriftView(db);

        await using (var migrator = Context.Migrator.WithConfiguration(config))
        {
            await migrator.Migrate();
        }

        Assert.Equal("original", await ReadDriftValue(db));
        Assert.Equal(2, await CountScripts(db));

        await using (var migrator = Context.Migrator.WithConfiguration(config))
        {
            await migrator.Migrate();
        }

        Assert.Equal(2, await CountScripts(db));
    }

    [Fact]
    public async Task Are_not_reapplied_when_a_view_drifts_and_repair_is_disabled()
    {
        var db = TestConfig.RandomDatabase();
        var config = DriftConfiguration(db, repairDrift: false);

        await using (var migrator = Context.Migrator.WithConfiguration(config))
        {
            await migrator.Migrate();
        }

        await ReplaceDriftView(db);

        await using (var migrator = Context.Migrator.WithConfiguration(config))
        {
            await migrator.Migrate();
        }

        Assert.Equal("drifted", await ReadDriftValue(db));
        Assert.Equal(1, await CountScripts(db));
    }

    [Fact]
    public async Task Are_not_reapplied_when_repair_is_enabled_and_the_view_is_unchanged()
    {
        var db = TestConfig.RandomDatabase();
        var config = DriftConfiguration(db, repairDrift: true);

        await using (var migrator = Context.Migrator.WithConfiguration(config))
        {
            await migrator.Migrate();
        }

        await using (var migrator = Context.Migrator.WithConfiguration(config))
        {
            await migrator.Migrate();
        }

        Assert.Equal("original", await ReadDriftValue(db));
        Assert.Equal(1, await CountScripts(db));
    }

    [Fact]
    public async Task Do_not_reapply_one_time_scripts_when_a_view_drifts()
    {
        var db = TestConfig.RandomDatabase();
        var parent = CreateRandomTempDirectory();
        var knownFolders = Folders.Default;
        var up = knownFolders[Up];
        Assert.NotNull(up);
        WriteSql(parent, up.Path, "01_drift.sql", RequiredDriftSql(Context.Sql.RepeatableDriftView));

        var config = GrateConfigurationBuilder.Create(Context.DefaultConfiguration)
            .WithConnectionString(Context.ConnectionString(db))
            .WithFolders(knownFolders)
            .WithSqlFilesDirectory(parent)
            .RepairDrift()
            .Build();

        await using (var migrator = Context.Migrator.WithConfiguration(config))
        {
            await migrator.Migrate();
        }

        await ReplaceDriftView(db);

        await using (var migrator = Context.Migrator.WithConfiguration(config))
        {
            await migrator.Migrate();
        }

        Assert.Equal("drifted", await ReadDriftValue(db));
        Assert.Equal(1, await CountScripts(db));
    }

    private GrateConfiguration DriftConfiguration(string db, bool repairDrift)
    {
        var parent = CreateRandomTempDirectory();
        var knownFolders = Folders.Default;
        var views = knownFolders[Views];
        Assert.NotNull(views);
        WriteSql(parent, views.Path, "01_drift.sql", RequiredDriftSql(Context.Sql.RepeatableDriftView));

        var builder = GrateConfigurationBuilder.Create(Context.DefaultConfiguration)
            .WithConnectionString(Context.ConnectionString(db))
            .WithFolders(knownFolders)
            .WithSqlFilesDirectory(parent);

        if (repairDrift)
        {
            builder.RepairDrift();
        }

        return builder.Build();
    }

    private async Task ReplaceDriftView(string db)
    {
        using var conn = Context.External.CreateDbConnection(db);
        if (!string.IsNullOrWhiteSpace(Context.Sql.DropDriftView))
        {
            await conn.ExecuteAsync(Context.Sql.DropDriftView);
        }

        await conn.ExecuteAsync(RequiredDriftSql(Context.Sql.DriftedView));
    }

    private async Task<string> ReadDriftValue(string db)
    {
        using var conn = Context.External.CreateDbConnection(db);
        return await conn.QuerySingleAsync<string>(RequiredDriftSql(Context.Sql.ReadDriftView));
    }

    private async Task<int> CountScripts(string db)
    {
        using var conn = Context.External.CreateDbConnection(db);
        return await conn.ExecuteScalarAsync<int>(
            $"SELECT COUNT(*) FROM {Context.Syntax.TableWithSchema("grate", "ScriptsRun")}");
    }

    private static string RequiredDriftSql(string? sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            throw new InvalidOperationException("Drift view SQL is not configured for this provider.");
        }

        return sql;
    }
}
