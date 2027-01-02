namespace AgentReview.Desktop.Tests;

/// <summary>
/// Checks a query against the GraphQL grammar for the parts codeflow uses: one operation of fields, aliases, arguments,
/// variables and inline fragments. It proves only that the text parses, not that GitHub's schema accepts it.
/// </summary>
internal static class GraphQLSyntax
{
    /// <returns>Why <paramref name="query"/> doesn't parse, or null when it does.</returns>
    public static string? Error(string query)
    {
        try
        {
            new Parser(Tokens(query)).Document();
            return null;
        }
        catch (FormatException failure)
        {
            return failure.Message;
        }
    }

    private static List<string> Tokens(string text)
    {
        var tokens = new List<string>();
        for (var i = 0; i < text.Length;)
        {
            var c = text[i];
            // Commas are insignificant in GraphQL, like white space.
            if (char.IsWhiteSpace(c) || c == ',')
            {
                i++;
            }
            else if (text.AsSpan(i).StartsWith("..."))
            {
                tokens.Add("...");
                i += 3;
            }
            else if ("{}()[]:!$".Contains(c))
            {
                tokens.Add(c.ToString());
                i++;
            }
            else if (c == '"')
            {
                var end = i + 1;
                while (end < text.Length && text[end] != '"')
                    end += text[end] == '\\' ? 2 : 1;
                if (end >= text.Length)
                    throw new FormatException("Unterminated string");
                tokens.Add(text[i..(end + 1)]);
                i = end + 1;
            }
            else if (char.IsLetterOrDigit(c) || c is '_' or '-')
            {
                var end = i;
                while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] is '_' or '-' or '.'))
                    end++;
                tokens.Add(text[i..end]);
                i = end;
            }
            else
            {
                throw new FormatException($"Unexpected character '{c}'");
            }
        }
        return tokens;
    }

    private sealed class Parser(List<string> tokens)
    {
        private int _next;

        private string? Peek => _next < tokens.Count ? tokens[_next] : null;

        private string Take() => _next < tokens.Count ? tokens[_next++] : throw new FormatException("Unexpected end of query");

        private void Expect(string token)
        {
            var actual = Take();
            if (actual != token)
                throw new FormatException($"Expected '{token}' but found '{actual}' at token {_next - 1}");
        }

        private string Name()
        {
            var name = Take();
            if (!IsName(name))
                throw new FormatException($"Expected a name but found '{name}' at token {_next - 1}");
            return name;
        }

        private static bool IsName(string token) => (char.IsLetter(token[0]) || token[0] == '_') && !token.Contains('-') && !token.Contains('.');

        public void Document()
        {
            if (Peek == "query")
            {
                Take();
                if (Peek is { } next && IsName(next))
                    Take();
                if (Peek == "(")
                {
                    Take();
                    do
                    {
                        Expect("$");
                        Name();
                        Expect(":");
                        Type();
                    }
                    while (Peek != ")");
                    Take();
                }
            }
            SelectionSet();
            if (Peek is { } extra)
                throw new FormatException($"Unexpected '{extra}' after the operation at token {_next}");
        }

        private void Type()
        {
            if (Peek == "[")
            {
                Take();
                Type();
                Expect("]");
            }
            else
            {
                Name();
            }
            if (Peek == "!")
                Take();
        }

        private void SelectionSet()
        {
            Expect("{");
            do
                Selection();
            while (Peek != "}");
            Take();
        }

        private void Selection()
        {
            if (Peek == "...")
            {
                Take();
                Expect("on");
                Name();
                SelectionSet();
                return;
            }
            Name();
            if (Peek == ":")
            {
                Take();
                Name();
            }
            if (Peek == "(")
            {
                Take();
                do
                {
                    Name();
                    Expect(":");
                    Value();
                }
                while (Peek != ")");
                Take();
            }
            if (Peek == "{")
                SelectionSet();
        }

        private void Value()
        {
            var token = Take();
            if (token == "$")
            {
                Name();
            }
            else if (token == "[")
            {
                while (Peek != "]")
                    Value();
                Take();
            }
            else if (!(token[0] == '"' || char.IsLetterOrDigit(token[0]) || token[0] == '-'))
            {
                throw new FormatException($"Expected a value but found '{token}' at token {_next - 1}");
            }
        }
    }
}
