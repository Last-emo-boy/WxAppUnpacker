using System.Globalization;
using System.Text;

namespace WxAppUnpacker.Core;

public sealed class LooseJavaScriptValueParser
{
    private readonly string text;
    private readonly Func<string, object?>? identifierResolver;
    private int position;

    private LooseJavaScriptValueParser(string text, Func<string, object?>? identifierResolver)
    {
        this.text = text;
        this.identifierResolver = identifierResolver;
    }

    public static object? ParseValue(string text, Func<string, object?>? identifierResolver = null)
    {
        var parser = new LooseJavaScriptValueParser(text, identifierResolver);
        var value = parser.ParseValue();
        parser.SkipTrivia();

        if (!parser.IsEnd)
        {
            throw new FormatException($"Unexpected trailing JavaScript literal content near position {parser.position}.");
        }

        return value;
    }

    private bool IsEnd => position >= text.Length;

    private object? ParseValue()
    {
        SkipTrivia();

        if (IsEnd)
        {
            throw new FormatException("Unexpected end of JavaScript literal.");
        }

        var value = Peek() switch
        {
            '\'' or '"' => ParseString(),
            '[' => ParseArray(),
            '{' => ParseObject(),
            '(' => ParseParenthesized(),
            '-' or >= '0' and <= '9' => ParseNumber(),
            _ => ParseIdentifierValue()
        };

        return ParseMemberAccess(value);
    }

    private object? ParseParenthesized()
    {
        Expect('(');
        var value = ParseValue();
        SkipTrivia();
        Expect(')');
        return value;
    }

    private object? ParseMemberAccess(object? value)
    {
        while (true)
        {
            SkipTrivia();

            if (Match('.'))
            {
                var name = ParseIdentifier();
                value = ResolveMemberAccess(value, name);
                continue;
            }

            if (Match('['))
            {
                var indexValue = ParseValue();
                SkipTrivia();
                Expect(']');
                value = ResolveMemberAccess(value, indexValue);
                continue;
            }

            return value;
        }
    }

    private object? ResolveMemberAccess(object? value, object? key)
    {
        return value switch
        {
            IList<object?> list when TryGetIndex(key, out var index) && index >= 0 && index < list.Count => list[index],
            IDictionary<string, object?> dict when key is string name && dict.TryGetValue(name, out var result) => result,
            _ => throw new FormatException($"Unable to resolve member access for key '{key}'.")
        };
    }

    private static bool TryGetIndex(object? key, out int index)
    {
        switch (key)
        {
            case int value:
                index = value;
                return true;
            case long value when value is <= int.MaxValue and >= int.MinValue:
                index = (int)value;
                return true;
            case double value when Math.Abs(value % 1) < double.Epsilon && value is <= int.MaxValue and >= int.MinValue:
                index = (int)value;
                return true;
            default:
                index = -1;
                return false;
        }
    }

    private Dictionary<string, object?> ParseObject()
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        Expect('{');
        SkipTrivia();

        while (!Match('}'))
        {
            var key = Peek() is '\'' or '"' ? ParseString() : ParseIdentifier();
            SkipTrivia();

            if (!Match(':'))
            {
                throw new FormatException($"Expected ':' after object key '{key}'.");
            }

            result[key] = ParseValue();
            SkipTrivia();

            if (Match('}'))
            {
                break;
            }

            Expect(',');
            SkipTrivia();
        }

        return result;
    }

    private List<object?> ParseArray()
    {
        var result = new List<object?>();
        Expect('[');
        SkipTrivia();

        while (!Match(']'))
        {
            result.Add(ParseValue());
            SkipTrivia();

            if (Match(']'))
            {
                break;
            }

            Expect(',');
            SkipTrivia();
        }

        return result;
    }

    private string ParseString()
    {
        var quote = Next();
        var builder = new StringBuilder();

        while (!IsEnd)
        {
            var current = Next();
            if (current == quote)
            {
                return builder.ToString();
            }

            if (current != '\\')
            {
                builder.Append(current);
                continue;
            }

            if (IsEnd)
            {
                throw new FormatException("Unexpected end of string escape sequence.");
            }

            var escaped = Next();
            builder.Append(escaped switch
            {
                '\\' => '\\',
                '\'' => '\'',
                '"' => '"',
                'n' => '\n',
                'r' => '\r',
                't' => '\t',
                'b' => '\b',
                'f' => '\f',
                'v' => '\v',
                '0' => '\0',
                'x' => ParseHexEscape(2),
                'u' => ParseUnicodeEscape(),
                _ => escaped
            });
        }

        throw new FormatException("Unterminated JavaScript string literal.");
    }

    private char ParseHexEscape(int digits)
    {
        var value = 0;
        for (var i = 0; i < digits; i++)
        {
            if (IsEnd)
            {
                throw new FormatException("Unexpected end of hexadecimal escape sequence.");
            }

            value = (value * 16) + HexValue(Next());
        }

        return (char)value;
    }

    private char ParseUnicodeEscape()
    {
        if (Match('{'))
        {
            var builder = new StringBuilder();
            while (!Match('}'))
            {
                if (IsEnd)
                {
                    throw new FormatException("Unexpected end of unicode escape sequence.");
                }

                builder.Append(Next());
            }

            return (char)Convert.ToInt32(builder.ToString(), 16);
        }

        return ParseHexEscape(4);
    }

    private static int HexValue(char ch)
    {
        if (ch is >= '0' and <= '9')
        {
            return ch - '0';
        }

        if (ch is >= 'a' and <= 'f')
        {
            return ch - 'a' + 10;
        }

        if (ch is >= 'A' and <= 'F')
        {
            return ch - 'A' + 10;
        }

        throw new FormatException($"Invalid hexadecimal character '{ch}'.");
    }

    private object ParseNumber()
    {
        var start = position;

        if (Match('-'))
        {
            // Sign is already consumed.
        }

        while (!IsEnd && char.IsDigit(Peek()))
        {
            position++;
        }

        if (!IsEnd && Peek() == '.')
        {
            position++;
            while (!IsEnd && char.IsDigit(Peek()))
            {
                position++;
            }
        }

        if (!IsEnd && (Peek() == 'e' || Peek() == 'E'))
        {
            position++;
            if (!IsEnd && (Peek() == '+' || Peek() == '-'))
            {
                position++;
            }

            while (!IsEnd && char.IsDigit(Peek()))
            {
                position++;
            }
        }

        var literal = text[start..position];

        if (literal.IndexOfAny(['.', 'e', 'E']) >= 0)
        {
            return double.Parse(literal, CultureInfo.InvariantCulture);
        }

        return long.Parse(literal, CultureInfo.InvariantCulture);
    }

    private object? ParseIdentifierValue()
    {
        var identifier = ParseIdentifier();

        return identifier switch
        {
            "true" => true,
            "false" => false,
            "null" => null,
            "undefined" => null,
            _ => identifierResolver?.Invoke(identifier) ?? throw new FormatException($"Unknown identifier '{identifier}'.")
        };
    }

    private string ParseIdentifier()
    {
        SkipTrivia();

        if (IsEnd || !(char.IsLetter(Peek()) || Peek() == '_' || Peek() == '$'))
        {
            throw new FormatException($"Expected JavaScript identifier near position {position}.");
        }

        var start = position++;
        while (!IsEnd && (char.IsLetterOrDigit(Peek()) || Peek() is '_' or '$'))
        {
            position++;
        }

        return text[start..position];
    }

    private void SkipTrivia()
    {
        while (!IsEnd)
        {
            if (char.IsWhiteSpace(Peek()))
            {
                position++;
                continue;
            }

            if (Peek() == '/' && position + 1 < text.Length)
            {
                if (text[position + 1] == '/')
                {
                    position += 2;
                    while (!IsEnd && Peek() is not '\r' and not '\n')
                    {
                        position++;
                    }

                    continue;
                }

                if (text[position + 1] == '*')
                {
                    position += 2;
                    while (!IsEnd && !(Peek() == '*' && position + 1 < text.Length && text[position + 1] == '/'))
                    {
                        position++;
                    }

                    if (!IsEnd)
                    {
                        position += 2;
                    }

                    continue;
                }
            }

            break;
        }
    }

    private void Expect(char expected)
    {
        SkipTrivia();

        if (!Match(expected))
        {
            throw new FormatException($"Expected '{expected}' near position {position}.");
        }
    }

    private bool Match(char ch)
    {
        if (!IsEnd && Peek() == ch)
        {
            position++;
            return true;
        }

        return false;
    }

    private char Peek() => text[position];

    private char Next() => text[position++];
}
