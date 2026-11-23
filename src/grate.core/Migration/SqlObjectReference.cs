namespace grate.Migration;

public enum SqlObjectKind
{
    View,
    Procedure,
    Function,
    Trigger
}

public enum SqlIdentifierCasing
{
    Preserve,
    Lower,
    Upper
}

/// <summary>
/// A view, procedure, function, or trigger named by a migration script.
/// </summary>
public readonly record struct SqlObjectReference(
    SqlObjectKind Kind,
    string? Schema,
    string Name,
    bool SchemaQuoted,
    bool NameQuoted)
{
    public string? ResolvedSchema(SqlIdentifierCasing casing) =>
        Schema is null ? null : Resolve(Schema, SchemaQuoted, casing);

    public string ResolvedName(SqlIdentifierCasing casing) =>
        Resolve(Name, NameQuoted, casing);

    public static string Resolve(string identifier, bool quoted, SqlIdentifierCasing casing)
    {
        if (quoted || casing == SqlIdentifierCasing.Preserve)
        {
            return identifier;
        }

        return casing == SqlIdentifierCasing.Upper
            ? identifier.ToUpperInvariant()
            : identifier.ToLowerInvariant();
    }
}
