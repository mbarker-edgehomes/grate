namespace grate.Exceptions;

/// <summary>
/// A migration would change a schema outside the configured managed-schema list,
/// or would replace the whole database while that list is set.
/// </summary>
public sealed class ManagedSchemaException : Exception
{
    public ManagedSchemaException(string message) : base(message)
    {
    }
}
