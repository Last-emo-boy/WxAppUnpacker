using System.Text;

namespace WxAppUnpacker.Core;

internal static class JavaScriptFormatter
{
    private static readonly HashSet<string> SpaceBeforeParenKeywords = new(StringComparer.Ordinal)
    {
        "catch",
        "for",
        "function",
        "if",
        "switch",
        "while",
        "with"
    };

    public static string Format(string source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return Environment.NewLine;
        }

        var builder = new StringBuilder(source.Length * 2);
        var forHeaderStack = new Stack<bool>();
        var indentLevel = 0;
        var lineStart = true;
        var inSingleQuote = false;
        var inDoubleQuote = false;
        var inTemplate = false;
        var inRegexLiteral = false;
        var inRegexCharClass = false;
        var inLineComment = false;
        var inBlockComment = false;
        var pendingCaseLabel = false;
        var pendingSpace = false;
        string? lastWord = null;
        char lastSignificant = '\0';

        for (var index = 0; index < source.Length; index++)
        {
            char current = source[index];
            char next = index + 1 < source.Length ? source[index + 1] : '\0';

            if (inLineComment)
            {
                WriteIndentIfNeeded(builder, indentLevel, ref lineStart);
                builder.Append(current);
                if (current is '\r' or '\n')
                {
                    NormalizeTrailingNewline(builder);
                    lineStart = true;
                    inLineComment = false;
                }

                continue;
            }

            if (inBlockComment)
            {
                WriteIndentIfNeeded(builder, indentLevel, ref lineStart);
                builder.Append(current);
                if (current == '*' && next == '/')
                {
                    builder.Append(next);
                    index++;
                    inBlockComment = false;
                }

                continue;
            }

            if (inSingleQuote || inDoubleQuote || inTemplate)
            {
                WriteIndentIfNeeded(builder, indentLevel, ref lineStart);
                builder.Append(current);

                if (current == '\\' && index + 1 < source.Length)
                {
                    builder.Append(source[++index]);
                    continue;
                }

                if ((inSingleQuote && current == '\'') ||
                    (inDoubleQuote && current == '"') ||
                    (inTemplate && current == '`'))
                {
                    inSingleQuote = false;
                    inDoubleQuote = false;
                    inTemplate = false;
                    lastSignificant = current;
                }
                else if (current is '\r' or '\n')
                {
                    NormalizeTrailingNewline(builder);
                    lineStart = true;
                }

                continue;
            }

            if (inRegexLiteral)
            {
                WriteIndentIfNeeded(builder, indentLevel, ref lineStart);
                builder.Append(current);

                if (current == '\\' && index + 1 < source.Length)
                {
                    builder.Append(source[++index]);
                    continue;
                }

                if (current == '[')
                {
                    inRegexCharClass = true;
                    continue;
                }

                if (current == ']' && inRegexCharClass)
                {
                    inRegexCharClass = false;
                    continue;
                }

                if (current == '/' && !inRegexCharClass)
                {
                    while (index + 1 < source.Length && char.IsLetter(source[index + 1]))
                    {
                        builder.Append(source[++index]);
                    }

                    inRegexLiteral = false;
                    lastSignificant = '/';
                }

                continue;
            }

            if (char.IsWhiteSpace(current))
            {
                pendingSpace = !lineStart;
                continue;
            }

            if (current == '/' && next == '/')
            {
                WriteIndentIfNeeded(builder, indentLevel, ref lineStart);
                builder.Append("//");
                index++;
                inLineComment = true;
                pendingSpace = false;
                lastWord = null;
                lastSignificant = '/';
                continue;
            }

            if (current == '/' && next == '*')
            {
                WriteIndentIfNeeded(builder, indentLevel, ref lineStart);
                builder.Append("/*");
                index++;
                inBlockComment = true;
                pendingSpace = false;
                lastWord = null;
                lastSignificant = '*';
                continue;
            }

            if (current == '/' && ShouldStartRegexLiteral(lastSignificant, lastWord))
            {
                WritePendingSpace(builder, ref lineStart, ref pendingSpace, current, lastSignificant);
                WriteIndentIfNeeded(builder, indentLevel, ref lineStart);
                builder.Append(current);
                inRegexLiteral = true;
                inRegexCharClass = false;
                pendingSpace = false;
                lastWord = null;
                lastSignificant = '/';
                continue;
            }

            if (current is '\'' or '"' or '`')
            {
                WritePendingSpace(builder, ref lineStart, ref pendingSpace, current, lastSignificant);
                WriteIndentIfNeeded(builder, indentLevel, ref lineStart);
                builder.Append(current);
                inSingleQuote = current == '\'';
                inDoubleQuote = current == '"';
                inTemplate = current == '`';
                lastWord = null;
                lastSignificant = current;
                continue;
            }

            if (IsIdentifierStart(current))
            {
                string token = ReadIdentifier(source, ref index);
                bool isSwitchLabel = IsSwitchLabel(token, lastSignificant);
                if (isSwitchLabel)
                {
                    TrimTrailingSpaces(builder);
                    if (!lineStart)
                    {
                        AppendNewLine(builder, ref lineStart);
                    }
                }
                else
                {
                    WritePendingSpace(builder, ref lineStart, ref pendingSpace, current, lastSignificant);
                }

                WriteIndentIfNeeded(builder, indentLevel, ref lineStart);
                builder.Append(token);
                lastWord = token;
                lastSignificant = token[^1];
                pendingCaseLabel = isSwitchLabel;
                pendingSpace = false;
                continue;
            }

            if (char.IsDigit(current))
            {
                string token = ReadNumber(source, ref index);
                WritePendingSpace(builder, ref lineStart, ref pendingSpace, current, lastSignificant);
                WriteIndentIfNeeded(builder, indentLevel, ref lineStart);
                builder.Append(token);
                lastWord = null;
                lastSignificant = token[^1];
                continue;
            }

            switch (current)
            {
                case '(':
                    if (!lineStart && lastWord is not null && SpaceBeforeParenKeywords.Contains(lastWord))
                    {
                        EnsureSingleTrailingSpace(builder);
                    }

                    WritePendingSpace(builder, ref lineStart, ref pendingSpace, current, lastSignificant);
                    WriteIndentIfNeeded(builder, indentLevel, ref lineStart);
                    builder.Append('(');
                    forHeaderStack.Push(string.Equals(lastWord, "for", StringComparison.Ordinal));
                    lastWord = null;
                    lastSignificant = '(';
                    break;
                case ')':
                    WriteIndentIfNeeded(builder, indentLevel, ref lineStart);
                    builder.Append(')');
                    if (forHeaderStack.Count > 0)
                    {
                        forHeaderStack.Pop();
                    }

                    pendingSpace = false;
                    lastWord = null;
                    lastSignificant = ')';
                    break;
                case '{':
                    TrimTrailingSpaces(builder);
                    if (!lineStart && ShouldInsertSpaceBeforeBlock(lastSignificant))
                    {
                        builder.Append(' ');
                    }

                    WriteIndentIfNeeded(builder, indentLevel, ref lineStart);
                    builder.Append('{');
                    AppendNewLine(builder, ref lineStart);
                    indentLevel++;
                    pendingSpace = false;
                    lastWord = null;
                    lastSignificant = '{';
                    break;
                case '}':
                    indentLevel = Math.Max(0, indentLevel - 1);
                    TrimTrailingSpaces(builder);
                    if (!lineStart)
                    {
                        AppendNewLine(builder, ref lineStart);
                    }

                    WriteIndentIfNeeded(builder, indentLevel, ref lineStart);
                    builder.Append('}');
                    pendingCaseLabel = false;
                    pendingSpace = false;
                    lastWord = null;
                    lastSignificant = '}';

                    char nextSignificant = FindNextSignificantChar(source, index + 1);
                    if (nextSignificant is not ('\0' or ')' or ',' or ';' or ']' or ':' or '.'))
                    {
                        AppendNewLine(builder, ref lineStart);
                    }
                    break;
                case ';':
                    WriteIndentIfNeeded(builder, indentLevel, ref lineStart);
                    builder.Append(';');
                    pendingSpace = false;
                    lastWord = null;
                    lastSignificant = ';';
                    if (!IsInsideForHeader(forHeaderStack))
                    {
                        AppendNewLine(builder, ref lineStart);
                    }
                    break;
                case ',':
                    WriteIndentIfNeeded(builder, indentLevel, ref lineStart);
                    builder.Append(',');
                    builder.Append(' ');
                    pendingSpace = false;
                    lastWord = null;
                    lastSignificant = ',';
                    break;
                case ':':
                    WriteIndentIfNeeded(builder, indentLevel, ref lineStart);
                    builder.Append(':');
                    pendingSpace = false;
                    lastWord = null;
                    lastSignificant = ':';
                    if (pendingCaseLabel)
                    {
                        pendingCaseLabel = false;
                        AppendNewLine(builder, ref lineStart);
                    }
                    else
                    {
                        builder.Append(' ');
                    }
                    break;
                default:
                    WritePendingSpace(builder, ref lineStart, ref pendingSpace, current, lastSignificant);
                    WriteIndentIfNeeded(builder, indentLevel, ref lineStart);
                    builder.Append(current);
                    pendingSpace = false;
                    lastWord = null;
                    lastSignificant = current;
                    break;
            }
        }

        string formatted = builder.ToString().TrimEnd();
        return formatted.Length == 0
            ? Environment.NewLine
            : formatted + Environment.NewLine;
    }

    private static bool IsInsideForHeader(IEnumerable<bool> forHeaderStack) => forHeaderStack.Any(flag => flag);

    private static bool ShouldStartRegexLiteral(char lastSignificant, string? lastWord)
    {
        if (lastWord is "return" or "throw" or "case" or "delete" or "typeof" or "void" or "yield")
        {
            return true;
        }

        return lastSignificant is
            '\0' or
            '(' or
            '=' or
            ':' or
            ',' or
            '[' or
            '{' or
            '!' or
            '?' or
            ';' or
            '+' or
            '-' or
            '*' or
            '%' or
            '&' or
            '|' or
            '^' or
            '~' or
            '<' or
            '>';
    }

    private static bool IsSwitchLabel(string token, char lastSignificant)
    {
        return token is "case" or "default" && lastSignificant != '.';
    }

    private static bool IsIdentifierStart(char value) => char.IsLetter(value) || value is '_' or '$';

    private static bool IsIdentifierPart(char value) => char.IsLetterOrDigit(value) || value is '_' or '$';

    private static string ReadIdentifier(string source, ref int index)
    {
        int start = index;
        while (index + 1 < source.Length && IsIdentifierPart(source[index + 1]))
        {
            index++;
        }

        return source[start..(index + 1)];
    }

    private static string ReadNumber(string source, ref int index)
    {
        int start = index;
        while (index + 1 < source.Length)
        {
            char next = source[index + 1];
            if (!char.IsLetterOrDigit(next) && next != '.' && next != '_' && next != '$')
            {
                break;
            }

            index++;
        }

        return source[start..(index + 1)];
    }

    private static void WritePendingSpace(
        StringBuilder builder,
        ref bool lineStart,
        ref bool pendingSpace,
        char current,
        char lastSignificant)
    {
        if (!pendingSpace || lineStart || !ShouldInsertWhitespace(lastSignificant, current))
        {
            pendingSpace = false;
            return;
        }

        EnsureSingleTrailingSpace(builder);
        lineStart = false;
        pendingSpace = false;
    }

    private static bool ShouldInsertWhitespace(char previous, char current)
    {
        if (previous == '\0')
        {
            return false;
        }

        if (current is ')' or ']' or '}' or ',' or ';' or ':' or '.')
        {
            return false;
        }

        return previous is not '(' and not '[' and not '{' and not '.';
    }

    private static bool ShouldInsertSpaceBeforeBlock(char previous)
    {
        return previous is not '\0' and not '(' and not '[' and not '{' and not ',' and not ':' and not '=';
    }

    private static void EnsureSingleTrailingSpace(StringBuilder builder)
    {
        if (builder.Length == 0)
        {
            return;
        }

        if (builder[^1] is ' ' or '\n' or '\r')
        {
            return;
        }

        builder.Append(' ');
    }

    private static void WriteIndentIfNeeded(StringBuilder builder, int indentLevel, ref bool lineStart)
    {
        if (!lineStart)
        {
            return;
        }

        builder.Append(' ', indentLevel * 4);
        lineStart = false;
    }

    private static void AppendNewLine(StringBuilder builder, ref bool lineStart)
    {
        TrimTrailingSpaces(builder);
        if (builder.Length > 0 && builder[^1] != '\n')
        {
            builder.AppendLine();
        }

        lineStart = true;
    }

    private static void NormalizeTrailingNewline(StringBuilder builder)
    {
        if (builder.Length >= 2 && builder[^2] == '\r' && builder[^1] == '\n')
        {
            return;
        }

        if (builder.Length > 0 && builder[^1] == '\r')
        {
            builder.Append('\n');
        }
    }

    private static void TrimTrailingSpaces(StringBuilder builder)
    {
        while (builder.Length > 0 && builder[^1] == ' ')
        {
            builder.Length--;
        }
    }

    private static char FindNextSignificantChar(string source, int startIndex)
    {
        for (int index = startIndex; index < source.Length; index++)
        {
            if (!char.IsWhiteSpace(source[index]))
            {
                return source[index];
            }
        }

        return '\0';
    }
}
