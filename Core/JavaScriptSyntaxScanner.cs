using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace WxAppUnpacker.Core
{
    internal static class JavaScriptSyntaxScanner
    {
        private static readonly Regex ScriptRegex =
            new(@"<script[^>]*>([\s\S]*?)</script>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static string ExtractScriptContent(string content, bool isHtmlContainer)
        {
            if (!isHtmlContainer)
            {
                return content;
            }

            var matches = ScriptRegex.Matches(content);
            if (matches.Count == 0)
            {
                return content;
            }

            var builder = new StringBuilder();
            foreach (Match match in matches)
            {
                if (builder.Length > 0)
                {
                    builder.AppendLine();
                }

                builder.Append(match.Groups[1].Value);
            }

            return builder.ToString();
        }

        public static (int Start, int End)? FindBalancedRange(string source, int openIndex, char openChar, char closeChar)
        {
            if (openIndex < 0 || openIndex >= source.Length || source[openIndex] != openChar)
            {
                return null;
            }

            var depth = 0;
            var inSingleQuote = false;
            var inDoubleQuote = false;
            var inTemplate = false;
            var inLineComment = false;
            var inBlockComment = false;
            char previous = '\0';

            for (var index = openIndex; index < source.Length; index++)
            {
                var current = source[index];
                var next = index + 1 < source.Length ? source[index + 1] : '\0';

                if (inLineComment)
                {
                    if (current == '\n')
                    {
                        inLineComment = false;
                    }

                    previous = current;
                    continue;
                }

                if (inBlockComment)
                {
                    if (previous == '*' && current == '/')
                    {
                        inBlockComment = false;
                    }

                    previous = current;
                    continue;
                }

                if (!inSingleQuote && !inDoubleQuote && !inTemplate)
                {
                    if (current == '/' && next == '/')
                    {
                        inLineComment = true;
                        previous = current;
                        continue;
                    }

                    if (current == '/' && next == '*')
                    {
                        inBlockComment = true;
                        previous = current;
                        continue;
                    }
                }

                if (!inDoubleQuote && !inTemplate && current == '\'' && previous != '\\')
                {
                    inSingleQuote = !inSingleQuote;
                    previous = current;
                    continue;
                }

                if (!inSingleQuote && !inTemplate && current == '"' && previous != '\\')
                {
                    inDoubleQuote = !inDoubleQuote;
                    previous = current;
                    continue;
                }

                if (!inSingleQuote && !inDoubleQuote && current == '`' && previous != '\\')
                {
                    inTemplate = !inTemplate;
                    previous = current;
                    continue;
                }

                if (inSingleQuote || inDoubleQuote || inTemplate)
                {
                    previous = current;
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
                        return (openIndex, index);
                    }
                }

                previous = current;
            }

            return null;
        }

        public static int FindStatementTerminator(string source, int startIndex)
        {
            var depthRound = 0;
            var depthCurly = 0;
            var depthSquare = 0;
            var inSingleQuote = false;
            var inDoubleQuote = false;
            var inTemplate = false;
            var inLineComment = false;
            var inBlockComment = false;
            char previous = '\0';

            for (var index = startIndex; index < source.Length; index++)
            {
                var current = source[index];
                var next = index + 1 < source.Length ? source[index + 1] : '\0';

                if (inLineComment)
                {
                    if (current == '\n')
                    {
                        inLineComment = false;
                    }

                    previous = current;
                    continue;
                }

                if (inBlockComment)
                {
                    if (previous == '*' && current == '/')
                    {
                        inBlockComment = false;
                    }

                    previous = current;
                    continue;
                }

                if (!inSingleQuote && !inDoubleQuote && !inTemplate)
                {
                    if (current == '/' && next == '/')
                    {
                        inLineComment = true;
                        previous = current;
                        continue;
                    }

                    if (current == '/' && next == '*')
                    {
                        inBlockComment = true;
                        previous = current;
                        continue;
                    }
                }

                if (!inDoubleQuote && !inTemplate && current == '\'' && previous != '\\')
                {
                    inSingleQuote = !inSingleQuote;
                    previous = current;
                    continue;
                }

                if (!inSingleQuote && !inTemplate && current == '"' && previous != '\\')
                {
                    inDoubleQuote = !inDoubleQuote;
                    previous = current;
                    continue;
                }

                if (!inSingleQuote && !inDoubleQuote && current == '`' && previous != '\\')
                {
                    inTemplate = !inTemplate;
                    previous = current;
                    continue;
                }

                if (inSingleQuote || inDoubleQuote || inTemplate)
                {
                    previous = current;
                    continue;
                }

                switch (current)
                {
                    case '(':
                        depthRound++;
                        break;
                    case ')':
                        depthRound--;
                        break;
                    case '{':
                        depthCurly++;
                        break;
                    case '}':
                        depthCurly--;
                        break;
                    case '[':
                        depthSquare++;
                        break;
                    case ']':
                        depthSquare--;
                        break;
                    case ';' when depthRound == 0 && depthCurly == 0 && depthSquare == 0:
                        return index;
                }

                previous = current;
            }

            return source.Length - 1;
        }

        public static string? ExtractAssignedFunctionSource(string source, string functionName)
        {
            var match = Regex.Match(
                source,
                $@"var\s+{Regex.Escape(functionName)}\s*=\s*function\s*\([^)]*\)\s*\{{",
                RegexOptions.Compiled);

            if (!match.Success)
            {
                return null;
            }

            var braceIndex = source.IndexOf('{', match.Index);
            var range = FindBalancedRange(source, braceIndex, '{', '}');
            if (range == null)
            {
                return null;
            }

            return source.Substring(match.Index, range.Value.End - match.Index + 1);
        }

        public static string? ExtractNamedFunctionSource(string source, string functionName)
        {
            var match = Regex.Match(
                source,
                $@"function\s+{Regex.Escape(functionName)}\s*\([^)]*\)\s*\{{",
                RegexOptions.Compiled);

            if (!match.Success)
            {
                return null;
            }

            var braceIndex = source.IndexOf('{', match.Index);
            var range = FindBalancedRange(source, braceIndex, '{', '}');
            if (range == null)
            {
                return null;
            }

            return source.Substring(match.Index, range.Value.End - match.Index + 1);
        }

        public static string ExtractFunctionBody(string functionSource)
        {
            var braceIndex = functionSource.IndexOf('{');
            var range = FindBalancedRange(functionSource, braceIndex, '{', '}');
            if (range != null)
            {
                return functionSource.Substring(
                    range.Value.Start + 1,
                    range.Value.End - range.Value.Start - 1);
            }

            var closingBraceIndex = functionSource.Length - 1;
            while (closingBraceIndex > braceIndex && char.IsWhiteSpace(functionSource[closingBraceIndex]))
            {
                closingBraceIndex--;
            }

            if (braceIndex >= 0 && closingBraceIndex > braceIndex && functionSource[closingBraceIndex] == '}')
            {
                return functionSource.Substring(
                    braceIndex + 1,
                    closingBraceIndex - braceIndex - 1);
            }

            return string.Empty;
        }

        public static string NormalizeModuleOutputPath(string outputDir, string moduleName)
        {
            var sanitized = moduleName.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
            return Path.Combine(outputDir, sanitized);
        }

        public static string? FindCommonDirectory(IEnumerable<string> relativePaths)
        {
            var parts = relativePaths
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
                .ToList();

            if (parts.Count == 0)
            {
                return null;
            }

            var common = new List<string>();
            var index = 0;
            while (true)
            {
                if (parts.Any(part => part.Length <= index))
                {
                    break;
                }

                var candidate = parts[0][index];
                if (parts.Any(part => !string.Equals(part[index], candidate, StringComparison.Ordinal)))
                {
                    break;
                }

                common.Add(candidate);
                index++;
            }

            return common.Count == 0 ? string.Empty : string.Join('/', common);
        }
    }
}
