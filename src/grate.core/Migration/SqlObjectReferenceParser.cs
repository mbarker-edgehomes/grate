using System.Text;

namespace grate.Migration;

/// <summary>
/// Finds view, procedure, function, and trigger names in migration SQL.
/// Comments, string literals, and dollar-quoted bodies are ignored.
/// </summary>
internal static class SqlObjectReferenceParser
{
    public static IReadOnlyList<SqlObjectReference> Parse(string sql)
    {
        var tokens = Tokenize(sql);
        var results = new List<SqlObjectReference>();
        for (var index = 0; index < tokens.Count; index++)
        {
            if (!tokens[index].IsWord("create") && !tokens[index].IsWord("alter"))
            {
                continue;
            }

            if (TryReadDefinition(tokens, index, out var reference, out var lastIndex))
            {
                results.Add(reference);
                index = lastIndex;
            }
        }

        return Distinct(results);
    }

    private static bool TryReadDefinition(
        IReadOnlyList<Token> tokens,
        int start,
        out SqlObjectReference reference,
        out int lastIndex)
    {
        reference = default;
        lastIndex = start;
        var cursor = start + 1;
        if (tokens[start].IsWord("create")
            && Is(tokens, cursor, "or")
            && (Is(tokens, cursor + 1, "alter") || Is(tokens, cursor + 1, "replace")))
        {
            cursor += 2;
        }

        cursor = SkipModifiers(tokens, cursor);
        if (cursor >= tokens.Count || !TryGetKind(tokens[cursor], out var kind))
        {
            return false;
        }

        cursor++;
        cursor = SkipIfNotExists(tokens, cursor);
        if (!TryReadName(tokens, ref cursor, out var schema, out var name, out var schemaQuoted, out var nameQuoted))
        {
            return false;
        }

        reference = new SqlObjectReference(kind, schema, name, schemaQuoted, nameQuoted);
        lastIndex = cursor - 1;
        return true;
    }

    // Oracle (editionable, force), PostgreSQL (recursive, constraint trigger) and MariaDB (aggregate) modifiers.
    private static readonly HashSet<string> SingleWordModifiers = new(StringComparer.OrdinalIgnoreCase)
    {
        "temp", "temporary", "force", "noforce", "editionable", "noneditionable", "editioning",
        "recursive", "constraint", "aggregate"
    };

    internal static int SkipModifiers(IReadOnlyList<Token> tokens, int cursor)
    {
        while (cursor < tokens.Count)
        {
            if (cursor < tokens.Count && !tokens[cursor].Quoted && SingleWordModifiers.Contains(tokens[cursor].Text))
            {
                cursor++;
                continue;
            }

            if (Is(tokens, cursor, "or") && Is(tokens, cursor + 1, "replace"))
            {
                cursor += 2;
                continue;
            }

            if (Is(tokens, cursor, "definer"))
            {
                cursor++;
                if (Is(tokens, cursor, "="))
                {
                    cursor++;
                }

                if (cursor < tokens.Count)
                {
                    cursor++;
                }

                if (Is(tokens, cursor, "@"))
                {
                    cursor++;
                    if (cursor < tokens.Count)
                    {
                        cursor++;
                    }
                }

                continue;
            }

            if (Is(tokens, cursor, "algorithm"))
            {
                cursor++;
                if (Is(tokens, cursor, "="))
                {
                    cursor++;
                }

                if (cursor < tokens.Count)
                {
                    cursor++;
                }

                continue;
            }

            if (Is(tokens, cursor, "sql") && Is(tokens, cursor + 1, "security"))
            {
                cursor += 2;
                if (cursor < tokens.Count)
                {
                    cursor++;
                }

                continue;
            }

            break;
        }

        return cursor;
    }

    internal static int SkipIfNotExists(IReadOnlyList<Token> tokens, int cursor)
    {
        if (Is(tokens, cursor, "if") && Is(tokens, cursor + 1, "not") && Is(tokens, cursor + 2, "exists"))
        {
            return cursor + 3;
        }

        if (Is(tokens, cursor, "if") && Is(tokens, cursor + 1, "exists"))
        {
            return cursor + 2;
        }

        return cursor;
    }

    private static bool TryReadName(
        IReadOnlyList<Token> tokens,
        ref int cursor,
        out string? schema,
        out string name,
        out bool schemaQuoted,
        out bool nameQuoted)
    {
        schema = null;
        name = "";
        schemaQuoted = false;
        nameQuoted = false;
        if (!TryIdentifier(tokens, cursor, out var first, out var firstQuoted))
        {
            return false;
        }

        var parts = new List<(string Text, bool Quoted)> { (first, firstQuoted) };
        cursor++;
        while (Is(tokens, cursor, ".") && TryIdentifier(tokens, cursor + 1, out var next, out var nextQuoted))
        {
            parts.Add((next, nextQuoted));
            cursor += 2;
        }

        var namePart = parts[^1];
        name = namePart.Text;
        nameQuoted = namePart.Quoted;
        if (parts.Count >= 2)
        {
            var schemaPart = parts[^2];
            schema = schemaPart.Text;
            schemaQuoted = schemaPart.Quoted;
        }

        return true;
    }

    private static bool TryGetKind(Token token, out SqlObjectKind kind)
    {
        if (token.IsWord("view"))
        {
            kind = SqlObjectKind.View;
            return true;
        }

        if (token.IsWord("procedure") || token.IsWord("proc"))
        {
            kind = SqlObjectKind.Procedure;
            return true;
        }

        if (token.IsWord("function"))
        {
            kind = SqlObjectKind.Function;
            return true;
        }

        if (token.IsWord("trigger"))
        {
            kind = SqlObjectKind.Trigger;
            return true;
        }

        kind = default;
        return false;
    }

    private static bool TryIdentifier(IReadOnlyList<Token> tokens, int index, out string text, out bool quoted)
    {
        if (index >= tokens.Count || tokens[index].Text is "." or "=")
        {
            text = "";
            quoted = false;
            return false;
        }

        text = tokens[index].Text;
        quoted = tokens[index].Quoted;
        return true;
    }

    private static bool Is(IReadOnlyList<Token> tokens, int index, string word) =>
        index < tokens.Count && tokens[index].IsWord(word);

    private static IReadOnlyList<SqlObjectReference> Distinct(List<SqlObjectReference> items)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var results = new List<SqlObjectReference>(items.Count);
        foreach (var item in items)
        {
            var key = string.Join(
                "|",
                item.Kind,
                item.SchemaQuoted,
                item.Schema,
                item.NameQuoted,
                item.Name);
            if (seen.Add(key))
            {
                results.Add(item);
            }
        }

        return results;
    }

    internal static List<Token> Tokenize(string sql)
    {
        var tokens = new List<Token>();
        var index = 0;
        while (index < sql.Length)
        {
            var current = sql[index];
            if (char.IsWhiteSpace(current))
            {
                index++;
                continue;
            }

            if (current == '-' && index + 1 < sql.Length && sql[index + 1] == '-')
            {
                index = SkipLineComment(sql, index);
                continue;
            }

            if (current == '/' && index + 1 < sql.Length && sql[index + 1] == '*')
            {
                index = SkipBlockComment(sql, index);
                continue;
            }

            // MariaDB allows "# comment". A following name character is a temporary-table identifier, not a comment.
            if (current == '#' && index + 1 < sql.Length && char.IsWhiteSpace(sql[index + 1]))
            {
                index = SkipLineComment(sql, index);
                continue;
            }

            if ((current == 'N' || current == 'n') && index + 1 < sql.Length && sql[index + 1] == '\'')
            {
                index = SkipString(sql, index + 1);
                continue;
            }

            if (current == '\'')
            {
                index = SkipString(sql, index);
                continue;
            }

            if (current == '$' && TrySkipDollarQuote(sql, index, out var afterDollar))
            {
                index = afterDollar;
                continue;
            }

            if (current is '[' or '"' or '`')
            {
                var close = current == '[' ? ']' : current;
                if (TryReadQuoted(sql, index, close, out var text, out var next))
                {
                    tokens.Add(new Token(text, true));
                    index = next;
                    continue;
                }

                index++;
                continue;
            }

            if (current is '.' or '=')
            {
                tokens.Add(new Token(current.ToString(), false));
                index++;
                continue;
            }

            if (IsWordStart(current))
            {
                index = ReadWord(sql, index, tokens);
                continue;
            }

            index++;
        }

        return tokens;
    }

    private static int ReadWord(string sql, int start, List<Token> tokens)
    {
        var index = start + 1;
        while (index < sql.Length && IsWordPart(sql[index]))
        {
            index++;
        }

        tokens.Add(new Token(sql[start..index], false));
        return index;
    }

    private static int SkipString(string sql, int start)
    {
        for (var index = start + 1; index < sql.Length; index++)
        {
            if (sql[index] == '\'' && index + 1 < sql.Length && sql[index + 1] == '\'')
            {
                index++;
                continue;
            }

            if (sql[index] == '\'')
            {
                return index + 1;
            }
        }

        return sql.Length;
    }

    private static bool TryReadQuoted(string sql, int start, char close, out string text, out int next)
    {
        var builder = new StringBuilder();
        for (var index = start + 1; index < sql.Length; index++)
        {
            if (sql[index] != close)
            {
                builder.Append(sql[index]);
                continue;
            }

            if (index + 1 < sql.Length && sql[index + 1] == close)
            {
                builder.Append(close);
                index++;
                continue;
            }

            text = builder.ToString();
            next = index + 1;
            return true;
        }

        text = "";
        next = sql.Length;
        return false;
    }

    private static bool TrySkipDollarQuote(string sql, int start, out int next)
    {
        next = start;
        var tagEnd = start + 1;
        while (tagEnd < sql.Length && (char.IsLetterOrDigit(sql[tagEnd]) || sql[tagEnd] == '_'))
        {
            tagEnd++;
        }

        if (tagEnd >= sql.Length || sql[tagEnd] != '$')
        {
            return false;
        }

        var tag = sql.Substring(start, tagEnd - start + 1);
        var close = sql.IndexOf(tag, tagEnd + 1, StringComparison.Ordinal);
        next = close < 0 ? sql.Length : close + tag.Length;
        return true;
    }

    private static int SkipLineComment(string sql, int start)
    {
        var index = start;
        while (index < sql.Length && sql[index] != '\n' && sql[index] != '\r')
        {
            index++;
        }

        return index;
    }

    private static int SkipBlockComment(string sql, int start)
    {
        var depth = 1;
        var index = start + 2;
        while (index < sql.Length && depth > 0)
        {
            if (index + 1 < sql.Length && sql[index] == '/' && sql[index + 1] == '*')
            {
                depth++;
                index += 2;
                continue;
            }

            if (index + 1 < sql.Length && sql[index] == '*' && sql[index + 1] == '/')
            {
                depth--;
                index += 2;
                continue;
            }

            index++;
        }

        return index;
    }

    private static bool IsWordStart(char value) => char.IsLetter(value) || value is '_' or '@' or '#';

    private static bool IsWordPart(char value) => char.IsLetterOrDigit(value) || value is '_' or '@' or '#' or '$';

    internal readonly record struct Token(string Text, bool Quoted)
    {
        public bool IsWord(string word) =>
            !Quoted && string.Equals(Text, word, StringComparison.OrdinalIgnoreCase);
    }
}
