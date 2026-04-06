using System.Text.Json;
using System.Text.RegularExpressions;
using Jint;

namespace WxAppUnpacker.Core;

public static class JavaScriptBundleReconstructor
{
    private sealed class BundleModule
    {
        public string Name { get; set; } = string.Empty;

        public string Source { get; set; } = string.Empty;
    }

    private sealed class ModuleDeclaration
    {
        public string Name { get; set; } = string.Empty;

        public int MatchIndex { get; set; }

        public int FunctionIndex { get; set; }

        public int BraceIndex { get; set; }
    }

    private static readonly Regex DefineModuleRegex = new(
        @"(?<![\w$])(define|definePlugin)\(\s*['""]([^'""]+\.js)['""]\s*,\s*function\s*\(",
        RegexOptions.Compiled);

    private static readonly Regex AssignedModuleRegex = new(
        @"__wxAppCode__\[\s*['""]([^'""]+\.js)['""]\s*\]\s*=\s*function\s*\([^)]*\)\s*\{",
        RegexOptions.Compiled);

    public static async Task<BundleReconstructionResult> ReconstructAsync(string outputDir)
    {
        var result = new BundleReconstructionResult();

        await ReconstructBundleAsync(
            Path.Combine(outputDir, "app-service.js"),
            outputDir,
            result,
            trackPageJson: true);

        await ReconstructBundleAsync(
            Path.Combine(outputDir, "workers.js"),
            outputDir,
            result,
            trackPageJson: false);

        return result;
    }

    private static async Task ReconstructBundleAsync(
        string bundlePath,
        string outputDir,
        BundleReconstructionResult result,
        bool trackPageJson)
    {
        if (!File.Exists(bundlePath))
        {
            return;
        }

        result.TrackRawArtifact(bundlePath);

        string bundleSource = await File.ReadAllTextAsync(bundlePath);
        IReadOnlyList<BundleModule> modules = ScanDefinedModules(bundleSource);
        if (modules.Count == 0)
        {
            modules = EvaluateDefinedModules(bundleSource);
        }

        if (modules.Count > 0 && modules.All(module => LooksLikeNativeCode(module.Source)))
        {
            modules = Array.Empty<BundleModule>();
        }

        if (modules.Count == 0)
        {
            modules = ScanAssignedModules(bundleSource);
        }

        if (modules.Count == 0)
        {
            result.PreserveRawFile(bundlePath);
            result.AddFailure(bundlePath, "No module definitions could be reconstructed from the raw bundle.");
            return;
        }

        foreach (BundleModule module in modules)
        {
            string outputPath = JavaScriptSyntaxScanner.NormalizeModuleOutputPath(outputDir, module.Name);
            string? directory = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string normalizedBody = NormalizeFunctionBody(module.Source);
            await File.WriteAllTextAsync(outputPath, normalizedBody);
            result.AddCreatedFile(outputPath);

            await WebpackChunkDecompiler.DecompileAsync(
                outputDir,
                module.Name,
                normalizedBody,
                result);
        }

        if (string.Equals(Path.GetFileName(bundlePath), "workers.js", StringComparison.OrdinalIgnoreCase))
        {
            result.WorkersDirectory = JavaScriptSyntaxScanner.FindCommonDirectory(modules.Select(module => module.Name));
        }

        if (trackPageJson)
        {
            foreach (KeyValuePair<string, Dictionary<string, object?>> attachment in ExtractAttachedPageJson(bundleSource))
            {
                result.AttachedPageJson[attachment.Key] = attachment.Value;
            }
        }
    }

    private static IReadOnlyList<BundleModule> EvaluateDefinedModules(string bundleSource)
    {
        IReadOnlyList<BundleModule> modules = TryEvaluateModules(bundleSource);
        if (modules.Count > 0)
        {
            return modules;
        }

        int defineIndex = bundleSource.IndexOf("define(", StringComparison.Ordinal);
        if (defineIndex > 0)
        {
            modules = TryEvaluateModules(bundleSource[defineIndex..]);
        }

        return modules;
    }

    private static IReadOnlyList<BundleModule> ScanDefinedModules(string bundleSource)
    {
        IReadOnlyList<ModuleDeclaration> declarations = FindModuleDeclarations(bundleSource, DefineModuleRegex, 2);
        return ExtractDeclaredModules(bundleSource, declarations);
    }

    private static IReadOnlyList<BundleModule> TryEvaluateModules(string script)
    {
        try
        {
            var engine = new Engine(options => options.TimeoutInterval(TimeSpan.FromSeconds(5)));
            engine.Execute(
                """
                var __capturedModules = [];
                var define = function(name, func) {
                    __capturedModules.push({
                        name: String(name),
                        source: Function.prototype.toString.call(func)
                    });
                };
                var definePlugin = define;
                var require = function() { return {}; };
                var requirePlugin = function() { return {}; };
                """);
            engine.Execute(script);

            string payload = engine.Evaluate("JSON.stringify(__capturedModules)").AsString();
            return DeserializeModules(payload);
        }
        catch
        {
            return Array.Empty<BundleModule>();
        }
    }

    private static IReadOnlyList<BundleModule> DeserializeModules(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload) || payload == "undefined")
        {
            return Array.Empty<BundleModule>();
        }

        using var document = JsonDocument.Parse(payload);
        var modules = new List<BundleModule>();

        foreach (JsonElement element in document.RootElement.EnumerateArray())
        {
            if (!element.TryGetProperty("name", out JsonElement nameProperty) ||
                !element.TryGetProperty("source", out JsonElement sourceProperty))
            {
                continue;
            }

            string? name = nameProperty.GetString();
            string? source = sourceProperty.GetString();
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(source))
            {
                continue;
            }

            modules.Add(new BundleModule
            {
                Name = NormalizeModuleName(name),
                Source = source
            });
        }

        return modules;
    }

    private static IReadOnlyList<BundleModule> ScanAssignedModules(string bundleSource)
    {
        IReadOnlyList<ModuleDeclaration> declarations = FindModuleDeclarations(bundleSource, AssignedModuleRegex, 1);
        return ExtractDeclaredModules(bundleSource, declarations);
    }

    private static IReadOnlyList<ModuleDeclaration> FindModuleDeclarations(string bundleSource, Regex regex, int nameGroupIndex)
    {
        var declarations = new List<ModuleDeclaration>();

        foreach (Match match in regex.Matches(bundleSource))
        {
            string name = NormalizeModuleName(match.Groups[nameGroupIndex].Value);
            int functionIndex = bundleSource.IndexOf("function", match.Index, StringComparison.Ordinal);
            if (functionIndex < 0)
            {
                continue;
            }

            int braceIndex = bundleSource.IndexOf('{', functionIndex);
            if (braceIndex < 0)
            {
                continue;
            }

            declarations.Add(new ModuleDeclaration
            {
                Name = name,
                MatchIndex = match.Index,
                FunctionIndex = functionIndex,
                BraceIndex = braceIndex
            });
        }

        return declarations;
    }

    private static IReadOnlyList<BundleModule> ExtractDeclaredModules(string bundleSource, IReadOnlyList<ModuleDeclaration> declarations)
    {
        var modules = new Dictionary<string, BundleModule>(StringComparer.Ordinal);

        for (int index = 0; index < declarations.Count; index++)
        {
            ModuleDeclaration declaration = declarations[index];
            if (TryExtractModuleByBalancedRange(bundleSource, declaration, out BundleModule? module))
            {
                BundleModule extractedModule = module!;
                modules[extractedModule.Name] = extractedModule;
            }
        }

        if (modules.Count == declarations.Count)
        {
            return modules.Values.ToList();
        }

        for (int index = 0; index < declarations.Count; index++)
        {
            ModuleDeclaration declaration = declarations[index];
            if (modules.ContainsKey(declaration.Name))
            {
                continue;
            }

            ModuleDeclaration? nextDeclaration = index + 1 < declarations.Count
                ? declarations[index + 1]
                : null;

            if (TryExtractModuleByBoundary(bundleSource, declaration, nextDeclaration, out BundleModule? module))
            {
                BundleModule extractedModule = module!;
                modules[extractedModule.Name] = extractedModule;
            }
        }

        return declarations
            .Where(declaration => modules.ContainsKey(declaration.Name))
            .Select(declaration => modules[declaration.Name])
            .ToList();
    }

    private static bool TryExtractModuleByBalancedRange(
        string bundleSource,
        ModuleDeclaration declaration,
        out BundleModule? module)
    {
        (int Start, int End)? range = JavaScriptSyntaxScanner.FindBalancedRange(
            bundleSource,
            declaration.BraceIndex,
            '{',
            '}');

        if (range == null)
        {
            module = null;
            return false;
        }

        module = new BundleModule
        {
            Name = declaration.Name,
            Source = bundleSource.Substring(
                declaration.FunctionIndex,
                range.Value.End - declaration.FunctionIndex + 1)
        };

        return true;
    }

    private static bool TryExtractModuleByBoundary(
        string bundleSource,
        ModuleDeclaration declaration,
        ModuleDeclaration? nextDeclaration,
        out BundleModule? module)
    {
        int boundaryExclusive = nextDeclaration?.MatchIndex ?? bundleSource.Length;
        int closingBraceIndex = FindModuleClosingBrace(bundleSource, declaration.BraceIndex, boundaryExclusive);
        if (closingBraceIndex < 0)
        {
            module = null;
            return false;
        }

        module = new BundleModule
        {
            Name = declaration.Name,
            Source = bundleSource.Substring(
                declaration.FunctionIndex,
                closingBraceIndex - declaration.FunctionIndex + 1)
        };

        return true;
    }

    private static int FindModuleClosingBrace(string bundleSource, int openBraceIndex, int boundaryExclusive)
    {
        for (int index = boundaryExclusive - 1; index > openBraceIndex; index--)
        {
            if (bundleSource[index] != '}')
            {
                continue;
            }

            int cursor = index + 1;
            while (cursor < boundaryExclusive && char.IsWhiteSpace(bundleSource[cursor]))
            {
                cursor++;
            }

            if (cursor >= boundaryExclusive || bundleSource[cursor] != ')')
            {
                continue;
            }

            cursor++;
            while (cursor < boundaryExclusive && char.IsWhiteSpace(bundleSource[cursor]))
            {
                cursor++;
            }

            if (cursor < boundaryExclusive && bundleSource[cursor] != ';')
            {
                continue;
            }

            while (cursor < boundaryExclusive)
            {
                if (!char.IsWhiteSpace(bundleSource[cursor]) && bundleSource[cursor] != ';')
                {
                    break;
                }

                cursor++;
            }

            if (cursor == boundaryExclusive)
            {
                return index;
            }
        }

        return -1;
    }

    private static Dictionary<string, Dictionary<string, object?>> ExtractAttachedPageJson(string bundleSource)
    {
        var result = new Dictionary<string, Dictionary<string, object?>>(StringComparer.OrdinalIgnoreCase);
        var pattern = new Regex(
            @"__wxAppCode__\[\s*['""]([^'""]+\.json)['""]\s*\]\s*=",
            RegexOptions.Compiled);

        foreach (Match match in pattern.Matches(bundleSource))
        {
            string jsonName = match.Groups[1].Value;
            int equalsIndex = bundleSource.IndexOf('=', match.Index);
            if (equalsIndex < 0)
            {
                continue;
            }

            int expressionStart = equalsIndex + 1;
            while (expressionStart < bundleSource.Length && char.IsWhiteSpace(bundleSource[expressionStart]))
            {
                expressionStart++;
            }

            int terminator = JavaScriptSyntaxScanner.FindStatementTerminator(bundleSource, expressionStart);
            string expression = bundleSource.Substring(expressionStart, terminator - expressionStart).Trim();
            if (expression.Length == 0)
            {
                continue;
            }

            Dictionary<string, object?>? parsed = EvaluateObjectExpression(expression);
            if (parsed != null)
            {
                result[jsonName] = parsed;
            }
        }

        return result;
    }

    private static Dictionary<string, object?>? EvaluateObjectExpression(string expression)
    {
        try
        {
            var engine = new Engine(options => options.TimeoutInterval(TimeSpan.FromSeconds(2)));
            string payload = engine.Evaluate($"JSON.stringify(({expression}))").AsString();
            using var document = JsonDocument.Parse(payload);

            return document.RootElement.ValueKind == JsonValueKind.Object
                ? (Dictionary<string, object?>?)ConvertJsonElement(document.RootElement)
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static object? ConvertJsonElement(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.Object => element.EnumerateObject()
                .ToDictionary(property => property.Name, property => ConvertJsonElement(property.Value)),
            JsonValueKind.Array => element.EnumerateArray()
                .Select(ConvertJsonElement)
                .ToList(),
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => element.TryGetInt64(out long number)
                ? number
                : element.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => null,
            _ => element.ToString()
        };
    }

    internal static string ExtractModuleBodySource(string functionSource)
    {
        string body = JavaScriptSyntaxScanner.ExtractFunctionBody(functionSource).Trim();

        if (body.StartsWith("\"use strict\";", StringComparison.Ordinal) ||
            body.StartsWith("'use strict';", StringComparison.Ordinal))
        {
            body = body[13..].TrimStart();
        }

        const string wrappedStrictPrefix = "(function(){\"use strict\";";
        const string wrappedStrictPrefixAlt = "(function(){'use strict';";
        if (body.StartsWith(wrappedStrictPrefix, StringComparison.Ordinal) && body.EndsWith("})();", StringComparison.Ordinal))
        {
            body = body[wrappedStrictPrefix.Length..^5].Trim();
        }
        else if (body.StartsWith(wrappedStrictPrefixAlt, StringComparison.Ordinal) && body.EndsWith("})();", StringComparison.Ordinal))
        {
            body = body[wrappedStrictPrefixAlt.Length..^5].Trim();
        }

        return body;
    }

    private static string NormalizeFunctionBody(string functionSource)
    {
        string body = JavaScriptFormatter.Format(ExtractModuleBodySource(functionSource));
        body = JavaScriptCompatibilityPatcher.Apply(body);
        return JavaScriptFormatter.Format(body);
    }

    private static string NormalizeModuleName(string moduleName)
    {
        return moduleName
            .Replace('\\', '/')
            .TrimStart('/');
    }

    private static bool LooksLikeNativeCode(string source)
    {
        return string.Equals(source.Trim(), "[native code]", StringComparison.Ordinal);
    }
}
