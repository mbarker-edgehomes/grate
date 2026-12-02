using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using grate;
using grate.Configuration;
using grate.Migration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace grate.Ui;

internal static class GrateUiServer
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    internal static async Task<int> Listen(int port, CancellationToken cancellationToken)
    {
        using var listener = Open(port, out var url);
        Console.WriteLine($"grate UI at {url}");
        Console.WriteLine("Press Ctrl+C to stop.");
        TryOpen(url);
        await using var registration = cancellationToken.Register(() => listener.Stop());
        while (!cancellationToken.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync();
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested || !listener.IsListening)
            {
                break;
            }

            try
            {
                await Handle(context, url);
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException or HttpListenerException)
            {
                // The browser went away or the listener is stopping.
            }
        }

        return 0;
    }

    internal static string[] BuildArguments(UiRunRequest request)
    {
        var dryRun = request.DryRun;
        var baseline = request.Baseline;
        var repairDrift = request.RepairDrift;
        var upToDate = request.UpToDateCheck;
        switch (request.Action)
        {
            case "preview":
                dryRun = true;
                break;
            case "baseline":
                baseline = true;
                break;
            case "uptodate":
                upToDate = true;
                break;
            case "inspect-drift":
                dryRun = true;
                repairDrift = true;
                break;
            case "repair-drift":
                dryRun = false;
                repairDrift = true;
                break;
        }

        var args = new List<string> { "--noninteractive" };
        Add(args, "--connectionstring", request.ConnectionString);
        Add(args, "--adminconnectionstring", request.AdminConnectionString);
        Add(args, "--sqlfilesdirectory", request.SqlFilesDirectory);
        Add(args, "--outputPath", request.OutputPath);
        Add(args, "--folders", request.Folders);
        Add(args, "--accesstoken", request.AccessToken);
        Add(args, "--commandtimeout", request.CommandTimeout);
        Add(args, "--admincommandtimeout", request.AdminCommandTimeout);
        Add(args, "--databasetype", request.DatabaseType);
        Add(args, "--schemaname", request.SchemaName);
        Add(args, "--environment", request.Environment);
        Add(args, "--repositorypath", request.RepositoryPath);
        Add(args, "--version", request.Version);
        Add(args, "--verbosity", request.Verbosity);
        Add(args, "--log-format", string.IsNullOrWhiteSpace(request.LogFormat) ? "console" : request.LogFormat);
        Add(args, "--restore", request.Restore);
        Flag(args, "--transaction", request.Transaction);
        Flag(args, "--drop", request.Drop);
        args.Add("--createdatabase");
        args.Add(request.CreateDatabase ? "true" : "false");
        Flag(args, "--warnononetimescriptchanges", request.WarnOnOneTimeScriptChanges);
        Flag(args, "--warnandignoreononetimescriptchanges", request.WarnAndIgnoreOnOneTimeScriptChanges);
        Flag(args, "--disabletokenreplacement", request.DisableTokenReplacement);
        Flag(args, "--donotstorescriptsruntext", request.DoNotStoreScriptsRunText);
        Flag(args, "--runallanytimescripts", request.RunAllAnyTimeScripts);
        Flag(args, "--ignoredirectorynames", request.IgnoreDirectoryNames);
        Flag(args, "--dryrun", dryRun);
        Flag(args, "--baseline", baseline);
        Flag(args, "--repairdrift", repairDrift);
        Flag(args, "--uptodatecheck", upToDate);
        foreach (var token in request.UserTokens)
        {
            Add(args, "--usertokens", token);
        }

        foreach (var move in request.RestoreMoves)
        {
            Add(args, "--restore-move", move);
        }

        foreach (var schema in request.ManagedSchemas)
        {
            Add(args, "--managedschema", schema);
        }

        return args.ToArray();
    }

    private static async Task Handle(HttpListenerContext context, string origin)
    {
        var request = context.Request;
        var path = request.Url?.AbsolutePath ?? "/";
        if (!SameOrigin(request, origin))
        {
            await Write(context, 403, "application/json", "{\"error\":\"This page only accepts requests from its own localhost origin.\"}");
            return;
        }

        if (request.HttpMethod == "GET" && path is "/" or "/index.html")
        {
            await Write(context, 200, "text/html; charset=utf-8", Page());
            return;
        }

        if (request.HttpMethod != "POST")
        {
            await Write(context, 404, "application/json", "{\"error\":\"Not found.\"}");
            return;
        }

        var body = await ReadBody(request);
        if (body is null)
        {
            await Write(context, 413, "application/json", "{\"error\":\"Request is larger than 1 MB.\"}");
            return;
        }

        using var document = Parse(body);
        if (document is null)
        {
            await Write(context, 400, "application/json", "{\"error\":\"Send a JSON object.\"}");
            return;
        }

        if (path == "/api/schemas")
        {
            await Write(context, 200, "application/json", await Schemas(document.RootElement));
            return;
        }

        if (path == "/api/run")
        {
            await Write(context, 200, "application/json", await Run(document.RootElement));
            return;
        }

        if (path == "/api/export")
        {
            await Write(context, 200, "application/json", await Export(document.RootElement));
            return;
        }

        await Write(context, 404, "application/json", "{\"error\":\"Not found.\"}");
    }

    private static async Task<string> Schemas(JsonElement body)
    {
        try
        {
            var config = new CommandLineGrateConfiguration
            {
                ConnectionString = Text(body, "connectionString"),
                AdminConnectionString = Text(body, "adminConnectionString"),
                AccessToken = Text(body, "accessToken"),
                DatabaseType = ParseDatabase(Text(body, "databaseType")),
                NonInteractive = true,
                CreateDatabase = false,
                Verbosity = LogLevel.Warning
            };
            await using var services = Program.BuildServiceProvider(config, migrationLogger: null);
            await using var scope = services.CreateAsyncScope();
            var database = scope.ServiceProvider.GetRequiredService<IDatabase>();
            await database.InitializeConnections(config);
            await database.OpenConnection();
            try
            {
                var names = await database.ListUserSchemas();
                return "{\"schemas\":" + JsonArray(names) + ",\"error\":null}";
            }
            finally
            {
                await database.CloseConnection();
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return "{\"schemas\":[],\"error\":" + JsonString(error.Message) + "}";
        }
    }

    private static async Task<string> Run(JsonElement body)
    {
        var request = ReadRun(body);
        var output = new StringWriter();
        var error = new StringWriter();
        int exitCode;
        await Gate.WaitAsync();
        var previousOut = Console.Out;
        var previousError = Console.Error;
        try
        {
            Console.SetOut(output);
            Console.SetError(error);
            exitCode = await Program.Main(BuildArguments(request));
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
            Gate.Release();
        }

        var log = output.ToString();
        var errors = error.ToString();
        if (!string.IsNullOrWhiteSpace(errors))
        {
            log = string.IsNullOrWhiteSpace(log) ? errors : log + Environment.NewLine + errors;
        }

        return "{\"exitCode\":" + exitCode.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",\"log\":" + JsonString(log) + "}";
    }

    private static async Task<string> Export(JsonElement body)
    {
        _ = body;
#if ALL_DATABASES || SQLSERVER_ONLY
        var connectionString = Text(body, "connectionString");
        var schemas = Strings(body, "managedSchemas");
        var args = new List<string> { "export-schema" };
        Add(args, "--connectionstring", connectionString);
        Add(args, "--accesstoken", Text(body, "accessToken"));
        foreach (var schema in schemas)
        {
            Add(args, "--managedschema", schema);
        }

        var output = new StringWriter();
        var error = new StringWriter();
        int exitCode;
        await Gate.WaitAsync();
        var previousOut = Console.Out;
        var previousError = Console.Error;
        try
        {
            Console.SetOut(output);
            Console.SetError(error);
            exitCode = await Program.Main(args.ToArray());
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
            Gate.Release();
        }

        return "{\"exitCode\":" + exitCode.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + ",\"script\":" + JsonString(output.ToString())
            + ",\"error\":" + JsonString(error.ToString()) + "}";
#else
        await Task.CompletedTask;
        return "{\"exitCode\":1,\"script\":\"\",\"error\":" + JsonString("This grate build does not include SQL Server schema export.") + "}";
#endif
    }

    private static UiRunRequest ReadRun(JsonElement body) => new()
    {
        Action = Text(body, "action") ?? "migrate",
        ConnectionString = Text(body, "connectionString"),
        AdminConnectionString = Text(body, "adminConnectionString"),
        SqlFilesDirectory = Text(body, "sqlFilesDirectory"),
        OutputPath = Text(body, "outputPath"),
        Folders = Text(body, "folders"),
        AccessToken = Text(body, "accessToken"),
        CommandTimeout = Text(body, "commandTimeout"),
        AdminCommandTimeout = Text(body, "adminCommandTimeout"),
        DatabaseType = Text(body, "databaseType"),
        SchemaName = Text(body, "schemaName"),
        Environment = Text(body, "environment"),
        RepositoryPath = Text(body, "repositoryPath"),
        Version = Text(body, "version"),
        Verbosity = Text(body, "verbosity"),
        LogFormat = Text(body, "logFormat"),
        Restore = Text(body, "restore"),
        Transaction = Bool(body, "transaction", false),
        Drop = Bool(body, "drop", false),
        CreateDatabase = Bool(body, "createDatabase", true),
        WarnOnOneTimeScriptChanges = Bool(body, "warnOnOneTimeScriptChanges", false),
        WarnAndIgnoreOnOneTimeScriptChanges = Bool(body, "warnAndIgnoreOnOneTimeScriptChanges", false),
        DisableTokenReplacement = Bool(body, "disableTokenReplacement", false),
        DoNotStoreScriptsRunText = Bool(body, "doNotStoreScriptsRunText", false),
        RunAllAnyTimeScripts = Bool(body, "runAllAnyTimeScripts", false),
        IgnoreDirectoryNames = Bool(body, "ignoreDirectoryNames", false),
        DryRun = Bool(body, "dryRun", false),
        Baseline = Bool(body, "baseline", false),
        RepairDrift = Bool(body, "repairDrift", false),
        UpToDateCheck = Bool(body, "upToDateCheck", false),
        UserTokens = Lines(Text(body, "userTokens")),
        RestoreMoves = Lines(Text(body, "restoreMoves")),
        ManagedSchemas = Strings(body, "managedSchemas")
    };

    private static string[] Lines(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        return text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static DatabaseType ParseDatabase(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return DatabaseType.SQLServer;
        }

        if (!Enum.TryParse<DatabaseType>(name, ignoreCase: true, out var parsed))
        {
            throw new ArgumentException($"Unknown database type '{name}'.");
        }

        return parsed;
    }

    private static string? Text(JsonElement body, string name)
    {
        if (!body.TryGetProperty(name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString();
    }

    private static bool Bool(JsonElement body, string name, bool fallback)
    {
        if (!body.TryGetProperty(name, out var value))
        {
            return fallback;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(value.GetString(), out var parsed) => parsed,
            _ => fallback
        };
    }

    private static string[] Strings(JsonElement body, string name)
    {
        if (!body.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var names = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
            {
                names.Add(item.GetString()!.Trim());
            }
        }

        return names.ToArray();
    }

    private static void Add(List<string> args, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            args.Add(name);
            args.Add(value);
        }
    }

    private static void Flag(List<string> args, string name, bool enabled)
    {
        if (enabled)
        {
            args.Add(name);
        }
    }

    private static bool SameOrigin(HttpListenerRequest request, string origin)
    {
        var sent = request.Headers["Origin"];
        if (string.IsNullOrEmpty(sent))
        {
            return true;
        }

        return string.Equals(sent.TrimEnd('/'), origin.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<string?> ReadBody(HttpListenerRequest request)
    {
        if (request.ContentLength64 > 1_000_000)
        {
            return null;
        }

        using var reader = new StreamReader(request.InputStream, Encoding.UTF8);
        var body = await reader.ReadToEndAsync();
        return body.Length > 1_000_000 ? null : body;
    }

    private static JsonDocument? Parse(string body)
    {
        try
        {
            var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object ? document : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static HttpListener Open(int port, out string url)
    {
        var start = port is > 0 and < 65536 ? port : 5073;
        for (var candidate = start; candidate < start + 20 && candidate < 65536; candidate++)
        {
            var listener = new HttpListener();
            var prefix = $"http://127.0.0.1:{candidate}/";
            listener.Prefixes.Add(prefix);
            try
            {
                listener.Start();
                url = prefix;
                return listener;
            }
            catch (HttpListenerException)
            {
                listener.Close();
            }
        }

        throw new InvalidOperationException($"No open localhost port from {start} through {Math.Min(start + 19, 65535)}.");
    }

    private static void TryOpen(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception error) when (error is InvalidOperationException or PlatformNotSupportedException or System.ComponentModel.Win32Exception)
        {
            Console.WriteLine($"Open {url} in a browser.");
        }
    }

    private static string Page()
    {
        using var stream = typeof(GrateUiServer).Assembly.GetManifestResourceStream("grate.ui.index.html")
            ?? throw new InvalidOperationException("The grate UI page is missing from the build.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static async Task Write(HttpListenerContext context, int status, string contentType, string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var response = context.Response;
        response.StatusCode = status;
        response.ContentType = contentType;
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers["X-Frame-Options"] = "DENY";
        response.Headers["Content-Security-Policy"] = "frame-ancestors 'none'";
        response.Headers["Cache-Control"] = "no-store";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes);
        response.Close();
    }

    private static string JsonArray(IReadOnlyList<string> values)
    {
        var builder = new StringBuilder("[");
        for (var index = 0; index < values.Count; index++)
        {
            if (index > 0)
            {
                builder.Append(',');
            }

            builder.Append(JsonString(values[index]));
        }

        builder.Append(']');
        return builder.ToString();
    }

    private static string JsonString(string? value)
    {
        if (value is null)
        {
            return "null";
        }

        var builder = new StringBuilder(value.Length + 2);
        builder.Append('"');
        foreach (var character in value)
        {
            switch (character)
            {
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\r':
                    builder.Append("\\r");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                default:
                    if (char.IsControl(character))
                    {
                        builder.Append("\\u");
                        builder.Append(((int)character).ToString("x4", System.Globalization.CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        builder.Append(character);
                    }

                    break;
            }
        }

        builder.Append('"');
        return builder.ToString();
    }
}

internal sealed record UiRunRequest
{
    public string Action { get; init; } = "migrate";
    public string? ConnectionString { get; init; }
    public string? AdminConnectionString { get; init; }
    public string? SqlFilesDirectory { get; init; }
    public string? OutputPath { get; init; }
    public string? Folders { get; init; }
    public string? AccessToken { get; init; }
    public string? CommandTimeout { get; init; }
    public string? AdminCommandTimeout { get; init; }
    public string? DatabaseType { get; init; }
    public string? SchemaName { get; init; }
    public string? Environment { get; init; }
    public string? RepositoryPath { get; init; }
    public string? Version { get; init; }
    public string? Verbosity { get; init; }
    public string? LogFormat { get; init; }
    public string? Restore { get; init; }
    public bool Transaction { get; init; }
    public bool Drop { get; init; }
    public bool CreateDatabase { get; init; } = true;
    public bool WarnOnOneTimeScriptChanges { get; init; }
    public bool WarnAndIgnoreOnOneTimeScriptChanges { get; init; }
    public bool DisableTokenReplacement { get; init; }
    public bool DoNotStoreScriptsRunText { get; init; }
    public bool RunAllAnyTimeScripts { get; init; }
    public bool IgnoreDirectoryNames { get; init; }
    public bool DryRun { get; init; }
    public bool Baseline { get; init; }
    public bool RepairDrift { get; init; }
    public bool UpToDateCheck { get; init; }
    public string[] UserTokens { get; init; } = [];
    public string[] RestoreMoves { get; init; } = [];
    public string[] ManagedSchemas { get; init; } = [];
}
