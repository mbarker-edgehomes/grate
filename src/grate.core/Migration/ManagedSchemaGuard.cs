using grate.Configuration;
using grate.Exceptions;

namespace grate.Migration;

/// <summary>
/// Rejects SQL that would change a schema outside the managed list.
/// Comments, strings, and dollar-quoted bodies are not inspected, so dynamic SQL inside them is not seen.
/// Reads such as SELECT FROM another schema are allowed.
/// </summary>
internal static class ManagedSchemaGuard
{
    private static readonly HashSet<string> ChangeKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "table", "view", "procedure", "proc", "function", "trigger", "sequence", "type", "synonym", "schema", "index",
        "domain", "package", "policy", "extension"
    };

    private static readonly HashSet<string> Adjectives = new(StringComparer.OrdinalIgnoreCase)
    {
        "unique", "clustered", "nonclustered", "columnstore", "spatial", "xml", "only", "external", "materialized",
        "global", "local", "recursive", "unlogged", "top", "ignore", "delayed", "low_priority", "concurrently"
    };

    // Words that can follow a write verb without naming an object.
    private static readonly HashSet<string> NotObjects = new(StringComparer.OrdinalIgnoreCase)
    {
        "as", "select", "begin", "set", "from", "where", "after", "before", "for", "instead", "of",
        "when", "then", "values", "value", "with", "end", "return", "returns", "each", "row", "statement",
        "insert", "update", "delete", "merge", "truncate", "table", "cascade", "restrict", "action",
        "null", "no", "immediate", "on", "to", "by", "and", "or", "not", "all", "distinct"
    };

    public static void ThrowIfReplacesDatabase(GrateConfiguration configuration)
    {
        if (!HasManagedSchemas(configuration.ManagedSchemas))
        {
            return;
        }

        if (configuration.Drop)
        {
            throw new ManagedSchemaException(
                "Refusing to drop the database while managed schemas are set. Dropping the database would also remove schemas this migration does not manage.");
        }

        if (!string.IsNullOrWhiteSpace(configuration.Restore))
        {
            throw new ManagedSchemaException(
                "Refusing to restore the database while managed schemas are set. Restoring a backup would replace schemas this migration does not manage.");
        }
    }

    public static void ThrowIfOutside(string scriptName, string sql, IReadOnlyList<string> managedSchemas)
    {
        var allowed = Allowed(managedSchemas);
        if (allowed is null)
        {
            return;
        }

        var change = FirstOutside(sql, allowed);
        if (change is null)
        {
            return;
        }

        if (change.Value.Unqualified)
        {
            throw new ManagedSchemaException(
                $"Script '{scriptName}' changes an unqualified object. Qualify it with a managed schema ({string.Join(", ", managedSchemas)}).");
        }

        throw new ManagedSchemaException(
            $"Script '{scriptName}' changes schema '{change.Value.Schema}', which is outside the managed schemas ({string.Join(", ", managedSchemas)}).");
    }

    private static HashSet<string>? Allowed(IReadOnlyList<string> managedSchemas)
    {
        if (!HasManagedSchemas(managedSchemas))
        {
            return null;
        }

        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var schema in managedSchemas)
        {
            if (!string.IsNullOrWhiteSpace(schema))
            {
                allowed.Add(schema.Trim());
            }
        }

        return allowed.Count == 0 ? null : allowed;
    }

    private static bool HasManagedSchemas(IReadOnlyList<string> managedSchemas)
    {
        foreach (var schema in managedSchemas)
        {
            if (!string.IsNullOrWhiteSpace(schema))
            {
                return true;
            }
        }

        return false;
    }

    private readonly record struct Change(string? Schema, bool Unqualified);

    private static Change? FirstOutside(string sql, HashSet<string> allowed)
    {
        var tokens = SqlObjectReferenceParser.Tokenize(sql);
        Change? unqualified = null;
        for (var index = 0; index < tokens.Count; index++)
        {
            foreach (var change in SchemasChangedAt(tokens, ref index))
            {
                if (change.Schema is not null && !allowed.Contains(change.Schema))
                {
                    return change;
                }

                if (change.Unqualified)
                {
                    unqualified ??= change;
                }
            }
        }

        return unqualified;
    }

    private static IEnumerable<Change> SchemasChangedAt(
        IReadOnlyList<SqlObjectReferenceParser.Token> tokens,
        ref int index)
    {
        var token = tokens[index];
        if ((token.IsWord("delete") || token.IsWord("update")) && index > 0 && tokens[index - 1].IsWord("on"))
        {
            return [];
        }

        if (token.IsWord("insert") && index > 0 && (tokens[index - 1].IsWord("then") || tokens[index - 1].IsWord("when") || Is(tokens, index + 1, "on")))
        {
            return [];
        }

        if (token.IsWord("insert") || (token.IsWord("bulk") && Is(tokens, index + 1, "insert")) || token.IsWord("replace"))
        {
            return ReadWriteTarget(tokens, ref index, skipInto: true);
        }

        if (token.IsWord("update") || token.IsWord("merge") || token.IsWord("copy")
            || token.IsWord("exec") || token.IsWord("execute") || token.IsWord("call"))
        {
            return ReadWriteTarget(tokens, ref index, skipInto: token.IsWord("merge"));
        }

        if (token.IsWord("delete"))
        {
            return ReadDelete(tokens, ref index);
        }

        if (token.IsWord("truncate"))
        {
            return ReadTruncate(tokens, ref index);
        }

        if (token.IsWord("grant") || token.IsWord("revoke") || token.IsWord("deny"))
        {
            return ReadOnTarget(tokens, ref index, 16);
        }

        if (token.IsWord("into"))
        {
            return ReadWriteTarget(tokens, ref index, skipInto: false, qualifiedOnly: true);
        }

        if (token.IsWord("rename"))
        {
            return ReadRename(tokens, ref index);
        }

        if (token.IsWord("refresh"))
        {
            return ReadRefresh(tokens, ref index);
        }

        if (token.IsWord("create") || token.IsWord("alter") || token.IsWord("drop"))
        {
            return ReadDdl(tokens, ref index);
        }

        return [];
    }

    private static IEnumerable<Change> ReadDdl(
        IReadOnlyList<SqlObjectReferenceParser.Token> tokens,
        ref int index)
    {
        var cursor = index + 1;
        if (tokens[index].IsWord("create")
            && Is(tokens, cursor, "or")
            && (Is(tokens, cursor + 1, "alter") || Is(tokens, cursor + 1, "replace")))
        {
            cursor += 2;
        }

        cursor = SqlObjectReferenceParser.SkipModifiers(tokens, cursor);
        cursor = SkipAdjectives(tokens, cursor);
        if (cursor >= tokens.Count || !ChangeKinds.Contains(tokens[cursor].Text) || tokens[cursor].Quoted)
        {
            return [];
        }

        var kind = tokens[cursor].Text;
        cursor++;
        cursor = SqlObjectReferenceParser.SkipIfNotExists(tokens, cursor);
        cursor = SkipAdjectives(tokens, cursor);
        var schemas = new List<Change>();
        if (IsWord(kind, "schema"))
        {
            AddSchemaName(tokens, ref cursor, schemas);
            AddTransferTarget(tokens, cursor, schemas);
        }
        else if (IsWord(kind, "index"))
        {
            AddIndexSchemas(tokens, ref cursor, schemas);
        }
        else if (IsWord(kind, "policy"))
        {
            TryParts(tokens, ref cursor, out _);
            AddOnTarget(tokens, cursor, schemas);
        }
        else if (IsWord(kind, "extension"))
        {
            TryParts(tokens, ref cursor, out _);
            AddSchemaKeyword(tokens, cursor, schemas);
        }
        else
        {
            AddObject(tokens, ref cursor, schemas);
            if (IsWord(kind, "trigger"))
            {
                AddOnTarget(tokens, cursor, schemas);
            }

            if (IsWord(kind, "table") || IsWord(kind, "view"))
            {
                AddRelocation(tokens, cursor, schemas);
            }
        }

        index = Math.Max(index, cursor - 1);
        return schemas;
    }

    private static void AddSchemaName(
        IReadOnlyList<SqlObjectReferenceParser.Token> tokens,
        ref int cursor,
        List<Change> schemas)
    {
        if (cursor < tokens.Count && IsIdentifier(tokens[cursor]))
        {
            schemas.Add(new Change(tokens[cursor].Text, false));
            cursor++;
        }
    }

    private static void AddTransferTarget(
        IReadOnlyList<SqlObjectReferenceParser.Token> tokens,
        int cursor,
        List<Change> schemas)
    {
        for (var look = cursor; look < tokens.Count && look < cursor + 8; look++)
        {
            if (!tokens[look].IsWord("transfer"))
            {
                continue;
            }

            var name = look + 1;
            AddObject(tokens, ref name, schemas);
            return;
        }
    }

    private static void AddIndexSchemas(
        IReadOnlyList<SqlObjectReferenceParser.Token> tokens,
        ref int cursor,
        List<Change> schemas)
    {
        var start = cursor;
        var parts = new List<string>();
        if (TryParts(tokens, ref cursor, out parts) && parts.Count >= 2)
        {
            schemas.Add(new Change(parts[^2], false));
        }

        var foundOn = AddOnTarget(tokens, start, schemas);
        if (!foundOn && parts.Count < 2)
        {
            schemas.Add(new Change(null, true));
        }
    }

    private static bool AddOnTarget(
        IReadOnlyList<SqlObjectReferenceParser.Token> tokens,
        int cursor,
        List<Change> schemas)
    {
        for (var look = cursor; look < tokens.Count && look < cursor + 12; look++)
        {
            if (!tokens[look].IsWord("on"))
            {
                continue;
            }

            var name = look + 1;
            AddObject(tokens, ref name, schemas);
            return true;
        }

        return false;
    }

    private static IEnumerable<Change> ReadWriteTarget(
        IReadOnlyList<SqlObjectReferenceParser.Token> tokens,
        ref int index,
        bool skipInto,
        bool qualifiedOnly = false)
    {
        var cursor = index + 1;
        if (tokens[index].IsWord("bulk"))
        {
            cursor++;
        }

        cursor = SkipAdjectives(tokens, cursor);
        if (skipInto && Is(tokens, cursor, "into"))
        {
            cursor++;
        }

        cursor = SkipAdjectives(tokens, cursor);
        var changes = new List<Change>();
        if (!AddObject(tokens, ref cursor, changes, qualifiedOnly))
        {
            return [];
        }

        index = cursor - 1;
        return changes;
    }

    private static IEnumerable<Change> ReadRename(
        IReadOnlyList<SqlObjectReferenceParser.Token> tokens,
        ref int index)
    {
        var cursor = index + 1;
        if (Is(tokens, cursor, "table"))
        {
            cursor++;
        }

        var changes = new List<Change>();
        AddObject(tokens, ref cursor, changes);
        for (var look = cursor; look < tokens.Count && look < cursor + 6; look++)
        {
            if (!tokens[look].IsWord("to") && !tokens[look].IsWord("as"))
            {
                continue;
            }

            var name = look + 1;
            AddObject(tokens, ref name, changes, qualifiedOnly: true);
            cursor = name;
            break;
        }

        index = Math.Max(index, cursor - 1);
        return changes;
    }

    private static IEnumerable<Change> ReadRefresh(
        IReadOnlyList<SqlObjectReferenceParser.Token> tokens,
        ref int index)
    {
        var cursor = index + 1;
        cursor = SkipAdjectives(tokens, cursor);
        if (Is(tokens, cursor, "view"))
        {
            cursor++;
        }

        var changes = new List<Change>();
        if (!AddObject(tokens, ref cursor, changes))
        {
            return [];
        }

        index = cursor - 1;
        return changes;
    }

    private static IEnumerable<Change> ReadDelete(
        IReadOnlyList<SqlObjectReferenceParser.Token> tokens,
        ref int index)
    {
        var cursor = index + 1;
        if (Is(tokens, cursor, "from"))
        {
            cursor++;
        }

        cursor = SkipAdjectives(tokens, cursor);
        var changes = new List<Change>();
        if (!AddObject(tokens, ref cursor, changes))
        {
            return [];
        }

        index = cursor - 1;
        return changes;
    }

    private static IEnumerable<Change> ReadTruncate(
        IReadOnlyList<SqlObjectReferenceParser.Token> tokens,
        ref int index)
    {
        var cursor = index + 1;
        if (Is(tokens, cursor, "table"))
        {
            cursor++;
        }

        cursor = SqlObjectReferenceParser.SkipIfNotExists(tokens, cursor);
        cursor = SkipAdjectives(tokens, cursor);
        var changes = new List<Change>();
        if (!AddObject(tokens, ref cursor, changes))
        {
            return [];
        }

        index = cursor - 1;
        return changes;
    }

    private static IEnumerable<Change> ReadOnTarget(
        IReadOnlyList<SqlObjectReferenceParser.Token> tokens,
        ref int index,
        int window)
    {
        var schemas = new List<Change>();
        AddOnTargetWindow(tokens, index + 1, window, schemas);
        return schemas;
    }

    private static void AddOnTargetWindow(
        IReadOnlyList<SqlObjectReferenceParser.Token> tokens,
        int cursor,
        int window,
        List<Change> schemas)
    {
        var end = Math.Min(tokens.Count, cursor + window);
        for (var look = cursor; look < end; look++)
        {
            if (!tokens[look].IsWord("on"))
            {
                continue;
            }

            var name = look + 1;
            AddObject(tokens, ref name, schemas);
            return;
        }
    }

    private static int SkipAdjectives(IReadOnlyList<SqlObjectReferenceParser.Token> tokens, int cursor)
    {
        while (cursor < tokens.Count && !tokens[cursor].Quoted && Adjectives.Contains(tokens[cursor].Text))
        {
            cursor++;
        }

        return cursor;
    }

    private static bool AddObject(
        IReadOnlyList<SqlObjectReferenceParser.Token> tokens,
        ref int cursor,
        List<Change> changes,
        bool qualifiedOnly = false)
    {
        if (Is(tokens, cursor, "table"))
        {
            cursor++;
        }

        if (Is(tokens, cursor, "schema") && cursor + 1 < tokens.Count && IsIdentifier(tokens[cursor + 1]))
        {
            changes.Add(new Change(tokens[cursor + 1].Text, false));
            cursor += 2;
            return true;
        }

        if (!TryParts(tokens, ref cursor, out var parts))
        {
            return false;
        }

        if (parts.Count >= 2)
        {
            changes.Add(new Change(parts[^2], false));
            return true;
        }

        if (!qualifiedOnly && !IsSessionLocal(parts[0]) && !NotObjects.Contains(parts[0]))
        {
            changes.Add(new Change(null, true));
        }

        return true;
    }

    private static void AddRelocation(
        IReadOnlyList<SqlObjectReferenceParser.Token> tokens,
        int cursor,
        List<Change> changes)
    {
        var end = Math.Min(tokens.Count, cursor + 24);
        for (var look = cursor; look < end; look++)
        {
            if (tokens[look].IsWord("set") && Is(tokens, look + 1, "schema") && look + 2 < tokens.Count && IsIdentifier(tokens[look + 2]))
            {
                changes.Add(new Change(tokens[look + 2].Text, false));
                return;
            }

            if ((tokens[look].IsWord("switch") || tokens[look].IsWord("rename"))
                && (Is(tokens, look + 1, "to") || Is(tokens, look + 1, "as")))
            {
                var name = look + 2;
                AddObject(tokens, ref name, changes, qualifiedOnly: true);
                return;
            }
        }
    }

    private static void AddSchemaKeyword(
        IReadOnlyList<SqlObjectReferenceParser.Token> tokens,
        int cursor,
        List<Change> changes)
    {
        var end = Math.Min(tokens.Count, cursor + 8);
        for (var look = cursor; look < end; look++)
        {
            if (tokens[look].IsWord("schema") && look + 1 < tokens.Count && IsIdentifier(tokens[look + 1]))
            {
                changes.Add(new Change(tokens[look + 1].Text, false));
                return;
            }
        }
    }

    private static bool IsSessionLocal(string name) =>
        name.StartsWith('#') || name.StartsWith('@');

    private static bool TryParts(
        IReadOnlyList<SqlObjectReferenceParser.Token> tokens,
        ref int cursor,
        out List<string> parts)
    {
        parts = [];
        if (cursor >= tokens.Count || !IsIdentifier(tokens[cursor]))
        {
            return false;
        }

        parts.Add(tokens[cursor].Text);
        cursor++;
        while (cursor + 1 < tokens.Count
               && tokens[cursor].Text == "."
               && IsIdentifier(tokens[cursor + 1]))
        {
            parts.Add(tokens[cursor + 1].Text);
            cursor += 2;
        }

        return true;
    }

    private static bool IsIdentifier(SqlObjectReferenceParser.Token token) =>
        token.Text is not "." and not "=";

    private static bool Is(IReadOnlyList<SqlObjectReferenceParser.Token> tokens, int index, string word) =>
        index < tokens.Count && tokens[index].IsWord(word);

    private static bool IsWord(string text, string word) =>
        string.Equals(text, word, StringComparison.OrdinalIgnoreCase);
}
