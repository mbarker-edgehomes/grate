using System.CommandLine;
using System.Net;
using grate.Ui;

namespace grate.Commands;

internal sealed class UiCommand : Command
{
    public UiCommand() : base("ui", "Open a local page for migrations, drift inspection and repair, schema export, and the other grate commands.")
    {
        var port = new Option<int>("--port")
        {
            Description = "Localhost port. If it is taken, grate tries the next ports.",
            DefaultValueFactory = _ => 5073
        };
        Options.Add(port);
        SetAction(async (result, cancellationToken) =>
        {
            try
            {
                return await GrateUiServer.Listen(result.GetValue(port), cancellationToken);
            }
            catch (Exception error) when (error is IOException or HttpListenerException or InvalidOperationException)
            {
                result.InvocationConfiguration.Error.WriteLine($"UI failed: {error.Message}");
                return 1;
            }
        });
    }
}
