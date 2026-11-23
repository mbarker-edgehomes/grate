namespace TestCommon.TestInfrastructure;

public record SqlStatements
{
    public string SelectVersion { get; init; } = default!;
    public string? RepeatableDriftView { get; init; }
    public string? DropDriftView { get; init; }
    public string? DriftedView { get; init; }
    public string? ReadDriftView { get; init; }
    public string? SleepTwoSeconds { get; init; }
    public Func<string?, string?, string?, string?> CreateUser { get; init; } = (_, _, _) => null;
    public Func<string?, string?, string?> GrantAccess { get; init; } = (_, _) => null;
    public string LineComment { get; init; } = "--";
}
