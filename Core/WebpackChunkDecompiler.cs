using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WxAppUnpacker.Core;

internal static class WebpackChunkDecompiler
{
    private const string DecompiledDirectoryName = "decompiled";

    private sealed class CapturedChunk
    {
        public List<string> Names { get; set; } = [];

        public Dictionary<string, string> Modules { get; set; } = new(StringComparer.Ordinal);
    }

    private sealed class VueModuleInfo
    {
        public string AssemblyModuleId { get; set; } = string.Empty;

        public string VueFile { get; set; } = string.Empty;

        public string? ScopeId { get; set; }

        public List<string> ChunkNames { get; set; } = [];

        public string? BootstrapModuleId { get; set; }

        public string? RenderBridgeModuleId { get; set; }

        public string? RenderModuleId { get; set; }

        public string? ScriptBridgeModuleId { get; set; }

        public string? ScriptModuleId { get; set; }
    }

    private static readonly Regex VueFileRegex =
        new(@"__file\s*=\s*['""]([^'""]+\.vue)['""]", RegexOptions.Compiled);

    private static readonly Regex ScopeIdRegex =
        new(@",\s*null\s*,\s*['""]([0-9a-f]{6,})['""]\s*,\s*null\s*,\s*!1", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex NumericRequireRegex =
        new(@"\b[\w$]+\(\s*(\d+)\s*\)", RegexOptions.Compiled);

    private static readonly Regex BootstrapRegex =
        new(@"create(?:App|Page|Component)\b", RegexOptions.Compiled);

    private static readonly Regex ScriptBridgeRegex =
        new(@"\.\s*n\s*\(", RegexOptions.Compiled);

    public static async Task DecompileAsync(
        string outputDir,
        string moduleName,
        string source,
        ReconstructionStageResult result)
    {
        if (string.Equals(moduleName, "common/vendor.js", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(moduleName, "common/runtime.js", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!source.Contains("webpackJsonp", StringComparison.Ordinal) ||
            !source.Contains("__file", StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            IReadOnlyList<CapturedChunk> chunks = CaptureChunks(source);
            if (chunks.Count == 0)
            {
                result.AddWarning($"Detected webpack chunk wrapper in '{moduleName}' but could not capture any chunks.");
                return;
            }

            Dictionary<string, string> allModules = MergeModules(chunks);
            List<VueModuleInfo> vueModules = IdentifyVueModules(chunks, allModules);
            if (vueModules.Count == 0)
            {
                result.AddWarning($"Detected webpack chunk wrapper in '{moduleName}' but could not resolve any Vue modules.");
                return;
            }

            for (var index = 0; index < vueModules.Count; index++)
            {
                VueModuleInfo vueModule = vueModules[index];
                string outputBase = BuildOutputBase(outputDir, moduleName, vueModules.Count, index, vueModule);
                await WriteVueSidecarsAsync(outputBase, moduleName, vueModule, allModules, result);
            }
        }
        catch (Exception ex)
        {
            result.AddWarning($"Failed to decompile webpack chunk '{moduleName}': {ex.Message}");
        }
    }

    private static IReadOnlyList<CapturedChunk> CaptureChunks(string source)
    {
        var chunks = new List<CapturedChunk>();
        var searchIndex = 0;

        while (true)
        {
            int pushIndex = source.IndexOf(".push(", searchIndex, StringComparison.Ordinal);
            if (pushIndex < 0)
            {
                break;
            }

            int openParen = source.IndexOf('(', pushIndex);
            int closeParen = FindMatching(source, openParen, '(', ')');
            if (openParen < 0 || closeParen < 0)
            {
                break;
            }

            string argument = source[(openParen + 1)..closeParen].Trim();
            if (argument.Length == 0 || argument[0] != '[')
            {
                searchIndex = closeParen + 1;
                continue;
            }

            int arrayEnd = FindMatching(argument, 0, '[', ']');
            if (arrayEnd < 0)
            {
                searchIndex = closeParen + 1;
                continue;
            }

            string payload = argument[1..arrayEnd];
            List<string> elements = SplitTopLevel(payload);
            if (elements.Count < 2)
            {
                searchIndex = closeParen + 1;
                continue;
            }

            Dictionary<string, string> modules = ParseModuleObject(elements[1]);
            if (modules.Count > 0)
            {
                chunks.Add(new CapturedChunk
                {
                    Names = ParseChunkNames(elements[0]),
                    Modules = modules
                });
            }

            searchIndex = closeParen + 1;
        }

        return chunks;
    }

    private static Dictionary<string, string> MergeModules(IEnumerable<CapturedChunk> chunks)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (CapturedChunk chunk in chunks)
        {
            foreach ((string moduleId, string moduleSource) in chunk.Modules)
            {
                result[moduleId] = moduleSource;
            }
        }

        return result;
    }

    private static List<VueModuleInfo> IdentifyVueModules(
        IEnumerable<CapturedChunk> chunks,
        IReadOnlyDictionary<string, string> modules)
    {
        var result = new List<VueModuleInfo>();

        foreach (CapturedChunk chunk in chunks)
        {
            foreach ((string moduleId, string moduleSource) in chunk.Modules)
            {
                string assemblyBody = JavaScriptBundleReconstructor.ExtractModuleBodySource(moduleSource);
                Match vueMatch = VueFileRegex.Match(assemblyBody);
                if (!vueMatch.Success)
                {
                    continue;
                }

                var info = new VueModuleInfo
                {
                    AssemblyModuleId = moduleId,
                    VueFile = vueMatch.Groups[1].Value,
                    ScopeId = ExtractScopeId(assemblyBody),
                    ChunkNames = chunk.Names.ToList()
                };

                info.RenderBridgeModuleId = FindDirectModuleId(assemblyBody, modules, LooksLikeRenderBridge);
                info.ScriptBridgeModuleId = FindDirectModuleId(assemblyBody, modules, LooksLikeScriptBridge);
                info.RenderModuleId = ResolveBridgeTarget(info.RenderBridgeModuleId, modules);
                info.ScriptModuleId = ResolveBridgeTarget(info.ScriptBridgeModuleId, modules);
                info.BootstrapModuleId = FindBootstrapModuleId(modules, info.AssemblyModuleId, info.ScriptModuleId);

                result.Add(info);
            }
        }

        return result;
    }

    private static string? FindDirectModuleId(
        string source,
        IReadOnlyDictionary<string, string> modules,
        Func<string, bool> predicate)
    {
        foreach (string moduleId in FindDirectModuleIds(source))
        {
            if (!modules.TryGetValue(moduleId, out string? moduleSource))
            {
                continue;
            }

            string body = JavaScriptBundleReconstructor.ExtractModuleBodySource(moduleSource);
            if (predicate(body))
            {
                return moduleId;
            }
        }

        return null;
    }

    private static string? ResolveBridgeTarget(string? bridgeModuleId, IReadOnlyDictionary<string, string> modules)
    {
        if (string.IsNullOrWhiteSpace(bridgeModuleId) ||
            !modules.TryGetValue(bridgeModuleId, out string? moduleSource))
        {
            return null;
        }

        string body = JavaScriptBundleReconstructor.ExtractModuleBodySource(moduleSource);
        return FindDirectModuleIds(body).FirstOrDefault(moduleId => modules.ContainsKey(moduleId));
    }

    private static string? FindBootstrapModuleId(
        IReadOnlyDictionary<string, string> modules,
        string assemblyModuleId,
        string? scriptModuleId)
    {
        foreach ((string moduleId, string moduleSource) in modules)
        {
            string body = JavaScriptBundleReconstructor.ExtractModuleBodySource(moduleSource);
            if (!BootstrapRegex.IsMatch(body))
            {
                continue;
            }

            if (ReferencesModuleId(body, assemblyModuleId) ||
                (!string.IsNullOrWhiteSpace(scriptModuleId) && ReferencesModuleId(body, scriptModuleId)))
            {
                return moduleId;
            }
        }

        foreach ((string moduleId, string moduleSource) in modules)
        {
            string body = JavaScriptBundleReconstructor.ExtractModuleBodySource(moduleSource);
            if (BootstrapRegex.IsMatch(body))
            {
                return moduleId;
            }
        }

        return null;
    }

    private static bool ReferencesModuleId(string source, string moduleId)
    {
        return Regex.IsMatch(
            source,
            $@"\b[\w$]+\(\s*{Regex.Escape(moduleId)}\s*\)|bind\s*\(\s*null\s*,\s*{Regex.Escape(moduleId)}\s*\)",
            RegexOptions.Compiled);
    }

    private static IEnumerable<string> FindDirectModuleIds(string source)
    {
        return NumericRequireRegex.Matches(source)
            .Select(match => match.Groups[1].Value)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    private static bool LooksLikeRenderBridge(string source)
    {
        return source.Contains("staticRenderFns", StringComparison.Ordinal) &&
               source.Contains("recyclableRender", StringComparison.Ordinal) &&
               !source.Contains("$createElement", StringComparison.Ordinal);
    }

    private static bool LooksLikeScriptBridge(string source)
    {
        return source.Contains("default", StringComparison.Ordinal) &&
               ScriptBridgeRegex.IsMatch(source);
    }

    private static string BuildOutputBase(
        string outputDir,
        string moduleName,
        int moduleCount,
        int index,
        VueModuleInfo module)
    {
        string relative = JavaScriptParsing.NormalizeSourceFile(moduleName);
        string relativeBase = relative.EndsWith(".js", StringComparison.OrdinalIgnoreCase)
            ? relative[..^3]
            : relative;

        if (moduleCount > 1)
        {
            relativeBase += "." + BuildModuleSuffix(index, module);
        }

        return Path.Combine(
            outputDir,
            DecompiledDirectoryName,
            relativeBase.Replace('/', Path.DirectorySeparatorChar));
    }

    private static string BuildModuleSuffix(int index, VueModuleInfo module)
    {
        string candidate = Path.GetFileNameWithoutExtension(module.VueFile);
        if (string.IsNullOrWhiteSpace(candidate))
        {
            candidate = module.AssemblyModuleId;
        }

        var builder = new StringBuilder(candidate.Length);
        foreach (char ch in candidate)
        {
            builder.Append(char.IsLetterOrDigit(ch) || ch is '_' or '-' ? ch : '_');
        }

        return builder.Length == 0 ? $"module{index + 1}" : builder.ToString();
    }

    private static string? ExtractScopeId(string source)
    {
        Match match = ScopeIdRegex.Match(source);
        return match.Success ? match.Groups[1].Value : null;
    }

    private static async Task WriteVueSidecarsAsync(
        string outputBase,
        string moduleName,
        VueModuleInfo module,
        IReadOnlyDictionary<string, string> allModules,
        ReconstructionStageResult result)
    {
        string? directory = Path.GetDirectoryName(outputBase);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var metadata = new Dictionary<string, object?>
        {
            ["sourceModule"] = moduleName,
            ["chunkNames"] = module.ChunkNames,
            ["vueFile"] = module.VueFile,
            ["scopeId"] = module.ScopeId,
            ["assemblyModuleId"] = module.AssemblyModuleId,
            ["bootstrapModuleId"] = module.BootstrapModuleId,
            ["renderBridgeModuleId"] = module.RenderBridgeModuleId,
            ["renderModuleId"] = module.RenderModuleId,
            ["scriptBridgeModuleId"] = module.ScriptBridgeModuleId,
            ["scriptModuleId"] = module.ScriptModuleId
        };

        string metadataPath = outputBase + ".meta.json";
        await File.WriteAllTextAsync(
            metadataPath,
            JsonSerializer.Serialize(metadata, new JsonSerializerOptions { WriteIndented = true }));
        result.AddCreatedFile(metadataPath);

        await WriteModuleSidecarAsync(
            outputBase + ".component.js",
            allModules,
            module.AssemblyModuleId,
            "component",
            result);

        if (!string.IsNullOrWhiteSpace(module.BootstrapModuleId))
        {
            await WriteModuleSidecarAsync(
                outputBase + ".bootstrap.js",
                allModules,
                module.BootstrapModuleId,
                "bootstrap",
                result);
        }

        if (!string.IsNullOrWhiteSpace(module.ScriptModuleId))
        {
            await WriteModuleSidecarAsync(
                outputBase + ".script.js",
                allModules,
                module.ScriptModuleId,
                "script",
                result);
        }

        if (!string.IsNullOrWhiteSpace(module.RenderModuleId))
        {
            await WriteModuleSidecarAsync(
                outputBase + ".render.js",
                allModules,
                module.RenderModuleId,
                "render",
                result);
        }
    }

    private static async Task WriteModuleSidecarAsync(
        string outputPath,
        IReadOnlyDictionary<string, string> modules,
        string moduleId,
        string role,
        ReconstructionStageResult result)
    {
        if (!modules.TryGetValue(moduleId, out string? functionSource))
        {
            return;
        }

        string content = BuildSidecarContent(functionSource);
        if (string.IsNullOrWhiteSpace(content))
        {
            return;
        }

        await File.WriteAllTextAsync(outputPath, content);
        result.AddCreatedFile(outputPath);
    }

    private static string BuildSidecarContent(string functionSource)
    {
        string body = JavaScriptBundleReconstructor.ExtractModuleBodySource(functionSource);
        if (TryUnwrapImmediateInvocation(body, out string? innerBody, out List<(string Parameter, string Argument)> injectedArgs) &&
            !string.IsNullOrWhiteSpace(innerBody))
        {
            var builder = new StringBuilder();
            if (injectedArgs.Count > 0)
            {
                builder.AppendLine("/* injected call args:");
                foreach ((string parameter, string argument) in injectedArgs)
                {
                    builder.Append("   ");
                    builder.Append(parameter);
                    builder.Append(" = ");
                    builder.AppendLine(argument);
                }

                builder.AppendLine("*/");
                builder.AppendLine();
            }

            builder.Append(JavaScriptFormatter.Format(innerBody).TrimEnd());
            builder.AppendLine();
            return builder.ToString();
        }

        return JavaScriptFormatter.Format(body);
    }

    private static bool TryUnwrapImmediateInvocation(
        string body,
        out string? innerBody,
        out List<(string Parameter, string Argument)> injectedArgs)
    {
        innerBody = null;
        injectedArgs = [];

        string trimmed = body.Trim();
        if (!trimmed.StartsWith("(function", StringComparison.Ordinal))
        {
            return false;
        }

        int functionIndex = trimmed.IndexOf("function", StringComparison.Ordinal);
        int paramsStart = trimmed.IndexOf('(', functionIndex + "function".Length);
        if (paramsStart < 0)
        {
            return false;
        }

        int paramsEnd = JavaScriptParsing.FindMatching(trimmed, paramsStart, '(', ')');
        int bodyStart = trimmed.IndexOf('{', paramsEnd);
        int bodyEnd = bodyStart >= 0 ? JavaScriptParsing.FindMatching(trimmed, bodyStart, '{', '}') : -1;
        if (paramsEnd < 0 || bodyStart < 0 || bodyEnd < 0)
        {
            return false;
        }

        string trailer = trimmed[(bodyEnd + 1)..].Trim();
        if (!trailer.StartsWith(").call(", StringComparison.Ordinal) &&
            !trailer.StartsWith(").apply(", StringComparison.Ordinal))
        {
            return false;
        }

        int callStart = trailer.IndexOf('(');
        int callEnd = JavaScriptParsing.FindMatching(trailer, callStart, '(', ')');
        if (callStart < 0 || callEnd < 0)
        {
            return false;
        }

        string tail = trailer[(callEnd + 1)..].Trim();
        if (tail.Length > 0 && tail.Any(ch => !char.IsWhiteSpace(ch) && ch != ';'))
        {
            return false;
        }

        List<string> parameters = SplitTopLevel(paramsStart + 1 <= paramsEnd - 1 ? trimmed[(paramsStart + 1)..paramsEnd] : string.Empty);
        List<string> callArguments = SplitTopLevel(callStart + 1 <= callEnd - 1 ? trailer[(callStart + 1)..callEnd] : string.Empty);
        innerBody = trimmed[(bodyStart + 1)..bodyEnd].Trim();

        if (callArguments.Count > 1 && parameters.Count > 0)
        {
            for (var index = 1; index < callArguments.Count && index - 1 < parameters.Count; index++)
            {
                injectedArgs.Add((parameters[index - 1], callArguments[index]));
            }
        }

        return true;
    }

    private static List<string> SplitTopLevel(string text)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return result;
        }

        var start = 0;
        var parenDepth = 0;
        var bracketDepth = 0;
        var braceDepth = 0;
        var inSingleQuote = false;
        var inDoubleQuote = false;
        var inTemplate = false;
        var inRegexLiteral = false;
        var inRegexCharClass = false;
        var inLineComment = false;
        var inBlockComment = false;
        var lastSignificant = '\0';
        string? lastWord = null;
        char previous = '\0';

        for (var index = 0; index < text.Length; index++)
        {
            char current = text[index];
            char next = index + 1 < text.Length ? text[index + 1] : '\0';

            if (inLineComment)
            {
                if (current is '\r' or '\n')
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

            if (inRegexLiteral)
            {
                if (current == '\\')
                {
                    index++;
                    if (index < text.Length)
                    {
                        previous = text[index];
                    }

                    continue;
                }

                if (current == '[')
                {
                    inRegexCharClass = true;
                    previous = current;
                    continue;
                }

                if (current == ']' && inRegexCharClass)
                {
                    inRegexCharClass = false;
                    previous = current;
                    continue;
                }

                if (current == '/' && !inRegexCharClass)
                {
                    inRegexLiteral = false;
                    lastSignificant = '/';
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

            if (current == '/' && ShouldStartRegexLiteral(lastSignificant, lastWord))
            {
                inRegexLiteral = true;
                inRegexCharClass = false;
                previous = current;
                continue;
            }

            switch (current)
            {
                case '(':
                    parenDepth++;
                    lastSignificant = current;
                    lastWord = null;
                    break;
                case ')':
                    parenDepth--;
                    lastSignificant = current;
                    lastWord = null;
                    break;
                case '[':
                    bracketDepth++;
                    lastSignificant = current;
                    lastWord = null;
                    break;
                case ']':
                    bracketDepth--;
                    lastSignificant = current;
                    lastWord = null;
                    break;
                case '{':
                    braceDepth++;
                    lastSignificant = current;
                    lastWord = null;
                    break;
                case '}':
                    braceDepth--;
                    lastSignificant = current;
                    lastWord = null;
                    break;
                case ',' when parenDepth == 0 && bracketDepth == 0 && braceDepth == 0:
                    result.Add(text[start..index].Trim());
                    start = index + 1;
                    break;
                default:
                    if (char.IsLetter(current) || current is '_' or '$')
                    {
                        int wordEnd = index;
                        while (wordEnd + 1 < text.Length &&
                               (char.IsLetterOrDigit(text[wordEnd + 1]) || text[wordEnd + 1] is '_' or '$'))
                        {
                            wordEnd++;
                        }

                        lastWord = text[index..(wordEnd + 1)];
                        lastSignificant = text[wordEnd];
                        index = wordEnd;
                    }
                    else if (!char.IsWhiteSpace(current))
                    {
                        lastSignificant = current;
                        lastWord = null;
                    }

                    break;
            }

            previous = current;
        }

        string tail = text[start..].Trim();
        if (tail.Length > 0)
        {
            result.Add(tail);
        }

        return result;
    }

    private static List<string> ParseChunkNames(string expression)
    {
        string trimmed = expression.Trim();
        if (trimmed.Length == 0)
        {
            return [];
        }

        if (trimmed[0] == '[')
        {
            int arrayEnd = FindMatching(trimmed, 0, '[', ']');
            if (arrayEnd > 0)
            {
                return SplitTopLevel(trimmed[1..arrayEnd])
                    .Select(ParsePropertyKey)
                    .Where(value => !string.IsNullOrWhiteSpace(value))
                    .ToList();
            }
        }

        string single = ParsePropertyKey(trimmed);
        return string.IsNullOrWhiteSpace(single) ? [] : [single];
    }

    private static Dictionary<string, string> ParseModuleObject(string expression)
    {
        string trimmed = expression.Trim();
        if (trimmed.Length == 0 || trimmed[0] != '{')
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        int objectEnd = FindMatching(trimmed, 0, '{', '}');
        if (objectEnd < 0)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        var modules = new Dictionary<string, string>(StringComparer.Ordinal);
        var index = 1;

        while (index < objectEnd)
        {
            index = SkipTrivia(trimmed, index);
            if (index >= objectEnd || trimmed[index] == '}')
            {
                break;
            }

            (string key, int nextIndex) = ReadObjectKey(trimmed, index);
            if (string.IsNullOrWhiteSpace(key))
            {
                break;
            }

            index = SkipTrivia(trimmed, nextIndex);
            if (index >= objectEnd || trimmed[index] != ':')
            {
                break;
            }

            index = SkipTrivia(trimmed, index + 1);
            if (index >= objectEnd || !trimmed[index..].StartsWith("function", StringComparison.Ordinal))
            {
                break;
            }

            int bodyStart = trimmed.IndexOf('{', index);
            int bodyEnd = bodyStart >= 0 ? FindMatching(trimmed, bodyStart, '{', '}') : -1;
            if (bodyStart < 0 || bodyEnd < 0)
            {
                break;
            }

            modules[key] = trimmed[index..(bodyEnd + 1)];
            index = SkipTrivia(trimmed, bodyEnd + 1);
            if (index < objectEnd && trimmed[index] == ',')
            {
                index++;
            }
        }

        return modules;
    }

    private static (string Key, int NextIndex) ReadObjectKey(string text, int index)
    {
        if (index >= text.Length)
        {
            return (string.Empty, index);
        }

        if (text[index] is '\'' or '"')
        {
            int cursor = index;
            return (ReadQuotedString(text, ref cursor), cursor);
        }

        int start = index;
        while (index < text.Length &&
               (char.IsLetterOrDigit(text[index]) || text[index] is '_' or '$' or '-'))
        {
            index++;
        }

        return (text[start..index], index);
    }

    private static string ParsePropertyKey(string expression)
    {
        string trimmed = expression.Trim();
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        if (trimmed[0] is '\'' or '"')
        {
            int cursor = 0;
            return ReadQuotedString(trimmed, ref cursor);
        }

        return trimmed;
    }

    private static string ReadQuotedString(string text, ref int index)
    {
        char quote = text[index];
        index++;

        var builder = new StringBuilder();
        while (index < text.Length)
        {
            char current = text[index++];
            if (current == '\\' && index < text.Length)
            {
                builder.Append(current);
                builder.Append(text[index++]);
                continue;
            }

            if (current == quote)
            {
                break;
            }

            builder.Append(current);
        }

        return builder.ToString();
    }

    private static int SkipTrivia(string text, int index)
    {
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

    private static int FindMatching(string text, int openIndex, char openChar, char closeChar)
    {
        if (openIndex < 0 || openIndex >= text.Length || text[openIndex] != openChar)
        {
            return -1;
        }

        var depth = 0;
        var inSingleQuote = false;
        var inDoubleQuote = false;
        var inTemplate = false;
        var inRegexLiteral = false;
        var inRegexCharClass = false;
        var inLineComment = false;
        var inBlockComment = false;
        var lastSignificant = '\0';
        string? lastWord = null;
        char previous = '\0';

        for (var index = openIndex; index < text.Length; index++)
        {
            char current = text[index];
            char next = index + 1 < text.Length ? text[index + 1] : '\0';

            if (inLineComment)
            {
                if (current is '\r' or '\n')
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

            if (inSingleQuote || inDoubleQuote || inTemplate)
            {
                if (current == '\\')
                {
                    index++;
                    if (index < text.Length)
                    {
                        previous = text[index];
                    }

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

                previous = current;
                continue;
            }

            if (inRegexLiteral)
            {
                if (current == '\\')
                {
                    index++;
                    if (index < text.Length)
                    {
                        previous = text[index];
                    }

                    continue;
                }

                if (current == '[')
                {
                    inRegexCharClass = true;
                    previous = current;
                    continue;
                }

                if (current == ']' && inRegexCharClass)
                {
                    inRegexCharClass = false;
                    previous = current;
                    continue;
                }

                if (current == '/' && !inRegexCharClass)
                {
                    inRegexLiteral = false;
                    lastSignificant = '/';
                }

                previous = current;
                continue;
            }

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

            if (current == '/' && ShouldStartRegexLiteral(lastSignificant, lastWord))
            {
                inRegexLiteral = true;
                inRegexCharClass = false;
                previous = current;
                continue;
            }

            if (current == '\'' && previous != '\\')
            {
                inSingleQuote = true;
                previous = current;
                continue;
            }

            if (current == '"' && previous != '\\')
            {
                inDoubleQuote = true;
                previous = current;
                continue;
            }

            if (current == '`' && previous != '\\')
            {
                inTemplate = true;
                previous = current;
                continue;
            }

            if (current == openChar)
            {
                depth++;
                lastSignificant = current;
                lastWord = null;
            }
            else if (current == closeChar)
            {
                depth--;
                if (depth == 0)
                {
                    return index;
                }

                lastSignificant = current;
                lastWord = null;
            }
            else if (char.IsLetter(current) || current is '_' or '$')
            {
                int wordEnd = index;
                while (wordEnd + 1 < text.Length &&
                       (char.IsLetterOrDigit(text[wordEnd + 1]) || text[wordEnd + 1] is '_' or '$'))
                {
                    wordEnd++;
                }

                lastWord = text[index..(wordEnd + 1)];
                lastSignificant = text[wordEnd];
                index = wordEnd;
            }
            else if (!char.IsWhiteSpace(current))
            {
                lastSignificant = current;
                lastWord = null;
            }

            previous = current;
        }

        return -1;
    }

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
            '[' or
            '{' or
            ',' or
            '!' or
            '?' or
            ';' or
            '+' or
            '-' or
            '*' or
            '%' or
            '^' or
            '&' or
            '|' or
            '~' or
            '<' or
            '>';
    }
}
