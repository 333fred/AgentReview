using System.Text;
using System.Text.RegularExpressions;

namespace CopilotWorkspaces.Core.FileWatching;

/// <summary>
/// LSP glob patterns: <c>*</c> and <c>?</c> within a path segment, <c>**</c> across segments, <c>{a,b}</c>
/// alternatives, and <c>[...]</c> character ranges. Paths are matched with <c>/</c> separators.
/// </summary>
internal sealed class GlobPattern
{
    private readonly Regex _regex;

    public GlobPattern(string pattern) =>
        _regex = new Regex(ToRegex(pattern), RegexOptions.CultureInvariant
            | (OperatingSystem.IsLinux() ? RegexOptions.None : RegexOptions.IgnoreCase));

    public bool IsMatch(string path) => _regex.IsMatch(path.Replace('\\', '/'));

    private static string ToRegex(string pattern)
    {
        var regex = new StringBuilder("^");
        var depth = 0;
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            switch (c)
            {
                case '*' when i + 1 < pattern.Length && pattern[i + 1] == '*':
                    i++;
                    if (i + 1 < pattern.Length && pattern[i + 1] == '/')
                    {
                        i++;
                        regex.Append("(?:.*/)?");
                    }
                    else
                    {
                        regex.Append(".*");
                    }

                    break;
                case '*':
                    regex.Append("[^/]*");
                    break;
                case '?':
                    regex.Append("[^/]");
                    break;
                case '{':
                    depth++;
                    regex.Append("(?:");
                    break;
                case '}' when depth > 0:
                    depth--;
                    regex.Append(')');
                    break;
                case ',' when depth > 0:
                    regex.Append('|');
                    break;
                case '[' when pattern.IndexOf(']', i + 1) is var close && close > i + 1:
                    var range = pattern[(i + 1)..close];
                    regex.Append('[');
                    if (range[0] == '!')
                    {
                        regex.Append('^');
                        range = range[1..];
                    }

                    regex.Append(range.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("[", "\\[", StringComparison.Ordinal)).Append(']');
                    i = close;
                    break;
                default:
                    regex.Append(Regex.Escape(c.ToString()));
                    break;
            }
        }

        return regex.Append('$').ToString();
    }
}
