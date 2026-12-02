using grate.Ui;

namespace Basic_tests.Ui;

public class GrateUiServer_
{
    [Fact]
    public void Builds_every_migrate_option()
    {
        var args = GrateUiServer.BuildArguments(new UiRunRequest
        {
            Action = "migrate",
            ConnectionString = "Data Source=app.db",
            AdminConnectionString = "Data Source=admin.db",
            SqlFilesDirectory = "db",
            OutputPath = "out",
            Folders = "up=ddl",
            AccessToken = "token",
            CommandTimeout = "30",
            AdminCommandTimeout = "90",
            DatabaseType = "sqlite",
            SchemaName = "history",
            Environment = "LOCAL",
            RepositoryPath = "repo",
            Version = "1.2.3",
            Verbosity = "Debug",
            LogFormat = "ci",
            Restore = "copy.bak",
            Transaction = true,
            Drop = true,
            CreateDatabase = false,
            WarnOnOneTimeScriptChanges = true,
            WarnAndIgnoreOnOneTimeScriptChanges = true,
            DisableTokenReplacement = true,
            DoNotStoreScriptsRunText = true,
            RunAllAnyTimeScripts = true,
            IgnoreDirectoryNames = true,
            DryRun = true,
            Baseline = true,
            RepairDrift = true,
            UpToDateCheck = true,
            UserTokens = ["color=blue"],
            RestoreMoves = ["Data=/data/app.mdf"],
            ManagedSchemas = ["app", "billing"]
        });

        Assert.Contains("--noninteractive", args);
        Assert.Contains("--connectionstring", args);
        Assert.Contains("Data Source=app.db", args);
        Assert.Contains("--adminconnectionstring", args);
        Assert.Contains("--sqlfilesdirectory", args);
        Assert.Contains("--outputPath", args);
        Assert.Contains("--folders", args);
        Assert.Contains("--accesstoken", args);
        Assert.Contains("--commandtimeout", args);
        Assert.Contains("30", args);
        Assert.Contains("--admincommandtimeout", args);
        Assert.Contains("--databasetype", args);
        Assert.Contains("sqlite", args);
        Assert.Contains("--schemaname", args);
        Assert.Contains("history", args);
        Assert.Contains("--environment", args);
        Assert.Contains("--repositorypath", args);
        Assert.Contains("--version", args);
        Assert.Contains("--verbosity", args);
        Assert.Contains("--log-format", args);
        Assert.Contains("ci", args);
        Assert.Contains("--restore", args);
        Assert.Contains("--transaction", args);
        Assert.Contains("--drop", args);
        Assert.Equal("false", args[args.IndexOf("--createdatabase") + 1]);
        Assert.Contains("--warnononetimescriptchanges", args);
        Assert.Contains("--warnandignoreononetimescriptchanges", args);
        Assert.Contains("--disabletokenreplacement", args);
        Assert.Contains("--donotstorescriptsruntext", args);
        Assert.Contains("--runallanytimescripts", args);
        Assert.Contains("--ignoredirectorynames", args);
        Assert.Contains("--dryrun", args);
        Assert.Contains("--baseline", args);
        Assert.Contains("--repairdrift", args);
        Assert.Contains("--uptodatecheck", args);
        Assert.Contains("--usertokens", args);
        Assert.Contains("color=blue", args);
        Assert.Contains("--restore-move", args);
        var schemas = new List<string>();
        for (var index = 0; index < args.Length - 1; index++)
        {
            if (args[index] == "--managedschema")
            {
                schemas.Add(args[index + 1]);
            }
        }

        Assert.Equal(["app", "billing"], schemas);
    }

    [Fact]
    public void Inspect_drift_is_a_dry_run_and_repair_drift_is_not()
    {
        var inspect = GrateUiServer.BuildArguments(new UiRunRequest
        {
            Action = "inspect-drift",
            ConnectionString = "Data Source=app.db",
            DryRun = false,
            RepairDrift = false
        });
        Assert.Contains("--dryrun", inspect);
        Assert.Contains("--repairdrift", inspect);

        var repair = GrateUiServer.BuildArguments(new UiRunRequest
        {
            Action = "repair-drift",
            ConnectionString = "Data Source=app.db",
            DryRun = true
        });
        Assert.Contains("--repairdrift", repair);
        Assert.DoesNotContain("--dryrun", repair);
    }
}
