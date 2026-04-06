using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace WxAppUnpacker.Core;

public static class WxssProcessor
{
    private static readonly Regex AssignedWxssRegex =
        new(@"__wxAppCode__\[\s*['""]([^'""]+\.wxss)['""]\s*\]\s*=\s*$", RegexOptions.Compiled);
    private static readonly Regex CommonStylesDeclarationRegex =
        new(@"var\s+__COMMON_STYLESHEETS__\s*=\s*", RegexOptions.Compiled);
    private static readonly Regex CommonStylesAliasRegex =
        new(@"var\s+_C\s*=\s*", RegexOptions.Compiled);
    private static readonly Regex PathPropertyRegex =
        new(@"path\s*:\s*(['""])([^'""]+)\1", RegexOptions.Compiled);

    public static Task<ReconstructionStageResult> ProcessAsync(string outputDir) => ProcessWxss(outputDir);

    public static async Task<ReconstructionStageResult> ProcessWxss(string outputDir)
    {
        var result = new ReconstructionStageResult("wxss");
        string? sourcePath = ResolveSourcePath(outputDir);
        if (sourcePath == null)
        {
            return result;
        }

        result.TrackSourceArtifact(sourcePath);

        try
        {
            string rawContent = await File.ReadAllTextAsync(sourcePath);
            string script = JavaScriptParsing.ExtractScriptContent(rawContent);

            IList<object?> commonStyles = ExtractCommonStyles(script);
            var entries = ExtractEntries(script, commonStyles);
            foreach (var entry in entries)
            {
                try
                {
                    object? data = LooseJavaScriptValueParser.ParseValue(
                        entry.DataExpression,
                        identifier => identifier == "_C" ? commonStyles : null);
                    string css = BuildCss(data, commonStyles);
                    if (string.IsNullOrWhiteSpace(css))
                    {
                        continue;
                    }

                    string outputPath = Path.Combine(
                        outputDir,
                        JavaScriptParsing.NormalizeSourceFile(entry.Path).Replace('/', Path.DirectorySeparatorChar));

                    string? directory = Path.GetDirectoryName(outputPath);
                    if (!string.IsNullOrEmpty(directory))
                    {
                        Directory.CreateDirectory(directory);
                    }

                    await File.WriteAllTextAsync(outputPath, css);
                    result.AddCreatedFile(outputPath);
                }
                catch (Exception ex)
                {
                    string outputPath = Path.Combine(
                        outputDir,
                        JavaScriptParsing.NormalizeSourceFile(entry.Path).Replace('/', Path.DirectorySeparatorChar));
                    result.AddFailure(sourcePath, outputPath, $"Failed to reconstruct WXSS entry '{entry.Path}': {ex.Message}");
                }
            }

            if (result.CreatedFiles.Count == 0)
            {
                result.AddFailure(sourcePath, null, "No WXSS entries were reconstructed from style artifacts.");
            }

            if (!result.IsVerifiedComplete)
            {
                result.PreserveSourceArtifact(sourcePath);
            }
        }
        catch (Exception ex)
        {
            result.AddFailure(sourcePath, null, $"Failed to reconstruct WXSS: {ex.Message}");
        }

        return result;
    }

    private static string? ResolveSourcePath(string outputDir)
    {
        foreach (string candidate in new[]
                 {
                     Path.Combine(outputDir, "page-frame.html"),
                     Path.Combine(outputDir, "app-wxss.js"),
                     Path.Combine(outputDir, "page-frame.js")
                 })
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static IList<object?> ExtractCommonStyles(string script)
    {
        object? parsed =
            ExtractCommonStylesValue(script, CommonStylesDeclarationRegex) ??
            ExtractCommonStylesValue(script, CommonStylesAliasRegex);

        return parsed switch
        {
            IList<object?> list => list,
            IDictionary<string, object?> map => ConvertIndexedStyleMap(map),
            _ => Array.Empty<object?>()
        };
    }

    private static List<(string Path, string DataExpression)> ExtractEntries(string script, IList<object?> commonStyles)
    {
        var result = new List<(string Path, string DataExpression)>();
        var searchIndex = 0;

        while (true)
        {
            int callIndex = script.IndexOf("setCssToHead(", searchIndex, StringComparison.Ordinal);
            if (callIndex < 0)
            {
                break;
            }

            int openParen = callIndex + "setCssToHead".Length;
            int closeParen = JavaScriptParsing.FindMatching(script, openParen, '(', ')');
            if (closeParen < 0)
            {
                break;
            }

            int nextIndex = JavaScriptParsing.SkipTrivia(script, closeParen + 1);
            if (nextIndex < script.Length && script[nextIndex] == '{')
            {
                searchIndex = closeParen + 1;
                continue;
            }

            List<string> arguments = SplitArguments(script[(openParen + 1)..closeParen]);
            string? assignedPath = ResolveAssignedPath(script, callIndex);
            string? outputPath = ResolveOutputPath(arguments, assignedPath);

            if (!string.IsNullOrWhiteSpace(outputPath))
            {
                string dataExpression = arguments.Count > 0 ? arguments[0] : "[]";
                result.Add((EnsureWxssExtension(outputPath), dataExpression));
            }

            searchIndex = closeParen + 1;
        }

        return result;
    }

    private static string? ResolveAssignedPath(string script, int callIndex)
    {
        int prefixStart = Math.Max(script.LastIndexOf(';', callIndex), script.LastIndexOf('\n', callIndex));
        string prefix = script[(prefixStart + 1)..callIndex];
        Match match = AssignedWxssRegex.Match(prefix);
        return match.Success ? match.Groups[1].Value : null;
    }

    private static string? ResolveOutputPath(IReadOnlyList<string> arguments, string? assignedPath)
    {
        if (arguments.Count >= 3)
        {
            Match pathMatch = PathPropertyRegex.Match(arguments[2]);
            if (pathMatch.Success && !string.IsNullOrWhiteSpace(pathMatch.Groups[2].Value))
            {
                return pathMatch.Groups[2].Value;
            }
        }

        if (!string.IsNullOrWhiteSpace(assignedPath))
        {
            return assignedPath;
        }

        if (arguments.Count >= 2 &&
            TryParseQuotedString(arguments[1], out string? directPath) &&
            directPath is not null &&
            directPath.EndsWith(".wxss", StringComparison.OrdinalIgnoreCase))
        {
            return directPath;
        }

        return arguments.Count > 0 ? "app.wxss" : null;
    }

    private static bool TryParseQuotedString(string expression, out string? value)
    {
        value = null;

        string trimmed = expression.Trim();
        if (trimmed.Length < 2)
        {
            return false;
        }

        char quote = trimmed[0];
        if ((quote != '\'' && quote != '"') || trimmed[^1] != quote)
        {
            return false;
        }

        value = LooseJavaScriptValueParser.ParseValue(trimmed) as string;
        return value is not null;
    }

    private static string EnsureWxssExtension(string path)
    {
        string normalized = JavaScriptParsing.NormalizeSourceFile(path);
        return normalized.EndsWith(".wxss", StringComparison.OrdinalIgnoreCase)
            ? normalized
            : normalized + ".wxss";
    }

    private static object? ExtractCommonStylesValue(string script, Regex declarationRegex)
    {
        Match match = declarationRegex.Match(script);
        if (!match.Success)
        {
            return null;
        }

        int expressionStart = JavaScriptParsing.SkipTrivia(script, match.Index + match.Length);
        if (expressionStart >= script.Length)
        {
            return null;
        }

        int terminator = JavaScriptSyntaxScanner.FindStatementTerminator(script, expressionStart);
        if (terminator < expressionStart)
        {
            return null;
        }

        string expression = script[expressionStart..terminator].Trim();
        if (expression.Length == 0)
        {
            return null;
        }

        foreach (string candidate in EnumerateLiteralCandidates(expression))
        {
            try
            {
                return LooseJavaScriptValueParser.ParseValue(candidate);
            }
            catch (FormatException)
            {
                // Try the next candidate when the initializer uses a fallback expression.
            }
        }

        return null;
    }

    private static IEnumerable<string> EnumerateLiteralCandidates(string expression)
    {
        string trimmed = expression.Trim();
        if (TryExtractLeadingLiteral(trimmed, out string? wholeLiteral) && wholeLiteral is not null)
        {
            yield return wholeLiteral;
        }

        int fallbackIndex = FindTopLevelLogicalOr(trimmed);
        if (fallbackIndex >= 0 &&
            TryExtractLeadingLiteral(trimmed[(fallbackIndex + 2)..], out string? fallbackLiteral) &&
            fallbackLiteral is not null)
        {
            yield return fallbackLiteral;
        }
    }

    private static bool TryExtractLeadingLiteral(string expression, out string? literal)
    {
        literal = null;

        string trimmed = expression.Trim();
        if (trimmed.Length == 0 || (trimmed[0] != '[' && trimmed[0] != '{'))
        {
            return false;
        }

        int endIndex = JavaScriptParsing.FindMatching(trimmed, 0, trimmed[0], trimmed[0] == '[' ? ']' : '}');
        if (endIndex < 0)
        {
            return false;
        }

        literal = trimmed[..(endIndex + 1)];
        return true;
    }

    private static int FindTopLevelLogicalOr(string text)
    {
        var parenDepth = 0;
        var bracketDepth = 0;
        var braceDepth = 0;
        var inString = false;
        char quote = '\0';

        for (var index = 0; index < text.Length - 1; index++)
        {
            char current = text[index];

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

            if (current is '\'' or '"')
            {
                inString = true;
                quote = current;
                continue;
            }

            switch (current)
            {
                case '(':
                    parenDepth++;
                    continue;
                case ')':
                    parenDepth--;
                    continue;
                case '[':
                    bracketDepth++;
                    continue;
                case ']':
                    bracketDepth--;
                    continue;
                case '{':
                    braceDepth++;
                    continue;
                case '}':
                    braceDepth--;
                    continue;
            }

            if (parenDepth == 0 &&
                bracketDepth == 0 &&
                braceDepth == 0 &&
                current == '|' &&
                text[index + 1] == '|')
            {
                return index;
            }
        }

        return -1;
    }

    private static IList<object?> ConvertIndexedStyleMap(IDictionary<string, object?> map)
    {
        if (map.Count == 0)
        {
            return Array.Empty<object?>();
        }

        int maxIndex = -1;
        foreach (string key in map.Keys)
        {
            if (int.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index) && index > maxIndex)
            {
                maxIndex = index;
            }
        }

        if (maxIndex < 0)
        {
            return Array.Empty<object?>();
        }

        var result = Enumerable.Repeat<object?>(null, maxIndex + 1).ToArray();
        foreach ((string key, object? value) in map)
        {
            if (int.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index) &&
                index >= 0 &&
                index < result.Length)
            {
                result[index] = value;
            }
        }

        return result;
    }

    private static string BuildCss(object? data, IList<object?> commonStyles)
    {
        var builder = new StringBuilder();
        AppendCss(builder, data, commonStyles, new HashSet<int>());
        return builder.ToString();
    }

    private static void AppendCss(
        StringBuilder builder,
        object? data,
        IList<object?> commonStyles,
        HashSet<int> importStack)
    {
        switch (data)
        {
            case null:
                return;
            case string text:
                builder.Append(text);
                return;
            case long longIndex:
                AppendCommonStyle(builder, (int)longIndex, commonStyles, importStack);
                return;
            case double doubleIndex when Math.Abs(doubleIndex % 1) < double.Epsilon:
                AppendCommonStyle(builder, (int)doubleIndex, commonStyles, importStack);
                return;
            case IList<object?> list:
                foreach (object? item in list)
                {
                    if (item is string stringItem)
                    {
                        builder.Append(stringItem);
                        continue;
                    }

                    if (item is IList<object?> op && op.Count > 0)
                    {
                        AppendOperation(builder, op, commonStyles, importStack);
                        continue;
                    }

                    if (item is long nestedLong)
                    {
                        AppendCommonStyle(builder, (int)nestedLong, commonStyles, importStack);
                    }
                    else if (item is double nestedDouble && Math.Abs(nestedDouble % 1) < double.Epsilon)
                    {
                        AppendCommonStyle(builder, (int)nestedDouble, commonStyles, importStack);
                    }
                }
                break;
        }
    }

    private static void AppendOperation(
        StringBuilder builder,
        IList<object?> op,
        IList<object?> commonStyles,
        HashSet<int> importStack)
    {
        int code = op[0] switch
        {
            long value => (int)value,
            double value => (int)value,
            _ => -1
        };

        switch (code)
        {
            case 0 when op.Count > 1:
                builder.Append(Convert.ToString(op[1], CultureInfo.InvariantCulture)).Append("rpx");
                break;
            case 1:
                break;
            case 2 when op.Count > 1:
                int importIndex = op[1] switch
                {
                    long value => (int)value,
                    double value => (int)value,
                    _ => -1
                };
                AppendCommonStyle(builder, importIndex, commonStyles, importStack);
                break;
        }
    }

    private static void AppendCommonStyle(
        StringBuilder builder,
        int index,
        IList<object?> commonStyles,
        HashSet<int> importStack)
    {
        if (index < 0 || index >= commonStyles.Count || !importStack.Add(index))
        {
            return;
        }

        try
        {
            AppendCss(builder, commonStyles[index], commonStyles, importStack);
        }
        finally
        {
            importStack.Remove(index);
        }
    }

    private static List<string> SplitArguments(string text)
    {
        var result = new List<string>();
        var start = 0;
        var parenDepth = 0;
        var bracketDepth = 0;
        var braceDepth = 0;
        var inString = false;
        char quote = '\0';

        for (var index = 0; index < text.Length; index++)
        {
            char current = text[index];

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

            if (current is '\'' or '"')
            {
                inString = true;
                quote = current;
                continue;
            }

            switch (current)
            {
                case '(':
                    parenDepth++;
                    break;
                case ')':
                    parenDepth--;
                    break;
                case '[':
                    bracketDepth++;
                    break;
                case ']':
                    bracketDepth--;
                    break;
                case '{':
                    braceDepth++;
                    break;
                case '}':
                    braceDepth--;
                    break;
                case ',' when parenDepth == 0 && bracketDepth == 0 && braceDepth == 0:
                    result.Add(text[start..index].Trim());
                    start = index + 1;
                    break;
            }
        }

        string tail = text[start..].Trim();
        if (tail.Length > 0)
        {
            result.Add(tail);
        }

        return result;
    }
}
