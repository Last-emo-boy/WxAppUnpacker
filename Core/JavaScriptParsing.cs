using System.Text;
using System.Text.RegularExpressions;

namespace WxAppUnpacker.Core;

public static class JavaScriptParsing
{
    private static readonly Regex ScriptRegex = new(@"<script[^>]*>([\s\S]*?)</script>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string ExtractScriptContent(string content)
    {
        if (!content.Contains("<script", StringComparison.OrdinalIgnoreCase))
        {
            return content;
        }

        var builder = new StringBuilder();
        foreach (Match match in ScriptRegex.Matches(content))
        {
            if (builder.Length > 0)
            {
                builder.AppendLine();
            }

            builder.Append(match.Groups[1].Value);
        }

        return builder.Length > 0 ? builder.ToString() : content;
    }

    public static int FindMatching(string text, int openIndex, char openChar, char closeChar)
    {
        var depth = 0;
        var inString = false;
        char quote = '\0';
        var inLineComment = false;
        var inBlockComment = false;

        for (var index = openIndex; index < text.Length; index++)
        {
            var current = text[index];
            var next = index + 1 < text.Length ? text[index + 1] : '\0';

            if (inLineComment)
            {
                if (current is '\r' or '\n')
                {
                    inLineComment = false;
                }

                continue;
            }

            if (inBlockComment)
            {
                if (current == '*' && next == '/')
                {
                    inBlockComment = false;
                    index++;
                }

                continue;
            }

            if (inString)
            {
                if (current == '\\')
                {
                    index++;
                    continue;
                }

                if (current == quote)
                {
                    inString = false;
                }

                continue;
            }

            if (current == '/' && next == '/')
            {
                inLineComment = true;
                index++;
                continue;
            }

            if (current == '/' && next == '*')
            {
                inBlockComment = true;
                index++;
                continue;
            }

            if (current is '\'' or '"')
            {
                inString = true;
                quote = current;
                continue;
            }

            if (current == openChar)
            {
                depth++;
            }
            else if (current == closeChar)
            {
                depth--;
                if (depth == 0)
                {
                    return index;
                }
            }
        }

        return -1;
    }

    public static int SkipTrivia(string text, int startIndex)
    {
        var index = startIndex;
        while (index < text.Length)
        {
            if (char.IsWhiteSpace(text[index]))
            {
                index++;
                continue;
            }

            if (text[index] == '/' && index + 1 < text.Length)
            {
                if (text[index + 1] == '/')
                {
                    index += 2;
                    while (index < text.Length && text[index] is not '\r' and not '\n')
                    {
                        index++;
                    }

                    continue;
                }

                if (text[index + 1] == '*')
                {
                    index += 2;
                    while (index + 1 < text.Length && !(text[index] == '*' && text[index + 1] == '/'))
                    {
                        index++;
                    }

                    index = Math.Min(index + 2, text.Length);
                    continue;
                }
            }

            break;
        }

        return index;
    }

    public static string NormalizeSourcePath(string path, bool dropExtension = true)
    {
        var normalized = path.Replace('\\', '/').Trim();
        if (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        normalized = normalized.TrimStart('/');
        if (!dropExtension)
        {
            return normalized;
        }

        var extension = Path.GetExtension(normalized);
        return string.IsNullOrEmpty(extension) ? normalized : normalized[..^extension.Length];
    }

    public static string NormalizeSourceFile(string path)
    {
        return path.Replace('\\', '/').TrimStart('/');
    }

    public static bool LooksLikeIdentifier(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        if (!(char.IsLetter(value[0]) || value[0] is '_' or '$'))
        {
            return false;
        }

        return value.Skip(1).All(ch => char.IsLetterOrDigit(ch) || ch is '_' or '$');
    }
}
