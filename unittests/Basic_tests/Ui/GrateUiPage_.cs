using System.Text.Json;
using System.Text.RegularExpressions;
using grate.Ui;

namespace Basic_tests.Ui;

public class GrateUiPage_
{
    [Fact]
    public void Bundled_page_keeps_a_control_for_each_migration_option()
    {
        using var resource = typeof(GrateUiServer).Assembly.GetManifestResourceStream("grate.ui.index.html");
        Assert.NotNull(resource);
        using var reader = new StreamReader(resource);
        var html = reader.ReadToEnd();

        var controls = Regex.Matches(
                html,
                "<(?:input|select|textarea)\\b[^>]*\\sname=\"([^\"]+)\"",
                RegexOptions.CultureInvariant,
                TimeSpan.FromSeconds(1))
            .Select(match => match.Groups[1].Value)
            .ToArray();

        // The selected command and managed schema list are assembled by the page.
        foreach (var property in typeof(UiRunRequest).GetProperties())
        {
            if (property.Name is nameof(UiRunRequest.Action) or nameof(UiRunRequest.ManagedSchemas))
            {
                continue;
            }

            var name = JsonNamingPolicy.CamelCase.ConvertName(property.Name);
            Assert.Single(controls, control => control == name);
        }
    }
}
