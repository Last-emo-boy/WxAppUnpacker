using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WxAppUnpacker.Core;

public static class VueSfcAssembler
{
    private const string DecompiledDirectoryName = "decompiled";
    private const string MetadataSuffix = ".meta.json";

    private static readonly Regex BindListAttributeRegex =
        new(@"\s+bind:__l=(['""])__l\1", RegexOptions.Compiled);

    private static readonly Regex VueIdAttributeRegex =
        new(@"\s+vueId=(['""])[^'""]*\1", RegexOptions.Compiled);

    private static readonly Regex ClassAttributeRegex =
        new(@"\s+class=(['""])(.*?)\1", RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex VoidElementRegex =
        new(@"<(?<tag>area|base|br|col|embed|hr|img|input|link|meta|param|source|track|wbr)(?<attrs>(?:\s+[^<>]*?)?)>\s*</\k<tag>>", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static async Task<ReconstructionStageResult> AssembleAsync(string outputDir)
    {
        var result = new ReconstructionStageResult("sfc");
        string decompiledDir = Path.Combine(outputDir, DecompiledDirectoryName);
        if (!Directory.Exists(decompiledDir))
        {
            return result;
        }

        foreach (string metadataPath in Directory.EnumerateFiles(decompiledDir, "*" + MetadataSuffix, SearchOption.AllDirectories)
                     .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            await AssembleOneAsync(outputDir, decompiledDir, metadataPath, result);
        }

        return result;
    }

    private static async Task AssembleOneAsync(
        string outputDir,
        string decompiledDir,
        string metadataPath,
        ReconstructionStageResult result)
    {
        string json = await File.ReadAllTextAsync(metadataPath);
        using JsonDocument metadata = JsonDocument.Parse(json);

        string? vueFile = ReadString(metadata.RootElement, "vueFile");
        if (string.IsNullOrWhiteSpace(vueFile))
        {
            result.AddFailure(metadataPath, null, "Missing vueFile in webpack metadata.");
            return;
        }

        string? sourceModule = ReadString(metadata.RootElement, "sourceModule");
        string? scopeId = ReadString(metadata.RootElement, "scopeId");
        string sidecarBase = metadataPath[..^MetadataSuffix.Length];

        string? scriptContent = await ReadFirstExistingAsync(
            sidecarBase + ".script.js",
            sidecarBase + ".component.js");

        string? templatePath = ResolveTemplatePath(outputDir, vueFile, sourceModule);
        string? stylePath = ResolveStylePath(outputDir, vueFile, sourceModule);

        string? templateContent = await ReadIfExistsAsync(templatePath);
        if (!string.IsNullOrWhiteSpace(templateContent))
        {
            templateContent = CleanTemplate(templateContent, scopeId);
        }

        string? styleContent = await ReadIfExistsAsync(stylePath);
        bool isScopedStyle = !string.IsNullOrWhiteSpace(scopeId) && !string.Equals(vueFile, "App.vue", StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(styleContent))
        {
            styleContent = CleanStyle(styleContent, scopeId);
        }

        if (string.IsNullOrWhiteSpace(scriptContent) &&
            string.IsNullOrWhiteSpace(templateContent) &&
            string.IsNullOrWhiteSpace(styleContent))
        {
            result.AddWarning($"Skipped SFC assembly for '{vueFile}' because no sidecar, template, or style content was available.");
            return;
        }

        string relativeVuePath = JavaScriptParsing.NormalizeSourceFile(vueFile);
        string outputPath = Path.Combine(decompiledDir, relativeVuePath.Replace('/', Path.DirectorySeparatorChar));
        string? directory = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string sfc = BuildSfc(vueFile, sourceModule, templateContent, scriptContent, styleContent, isScopedStyle);
        await File.WriteAllTextAsync(outputPath, sfc);
        result.AddCreatedFile(outputPath);
    }

    private static string BuildSfc(
        string vueFile,
        string? sourceModule,
        string? templateContent,
        string? scriptContent,
        string? styleContent,
        bool isScopedStyle)
    {
        var builder = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(sourceModule))
        {
            builder.Append("<!-- generated from ");
            builder.Append(sourceModule);
            builder.AppendLine(" -->");
            builder.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(templateContent))
        {
            builder.AppendLine("<template>");
            builder.AppendLine(templateContent.Trim());
            builder.AppendLine("</template>");
        }

        if (!string.IsNullOrWhiteSpace(scriptContent))
        {
            if (builder.Length > 0 && builder[^1] != '\n')
            {
                builder.AppendLine();
            }

            if (!EndsWithBlankLine(builder))
            {
                builder.AppendLine();
            }

            builder.AppendLine("<script>");
            builder.AppendLine(NormalizeLineEndings(scriptContent).Trim());
            builder.AppendLine("</script>");
        }

        if (!string.IsNullOrWhiteSpace(styleContent))
        {
            if (builder.Length > 0 && builder[^1] != '\n')
            {
                builder.AppendLine();
            }

            if (!EndsWithBlankLine(builder))
            {
                builder.AppendLine();
            }

            builder.AppendLine(isScopedStyle ? "<style scoped>" : "<style>");
            builder.AppendLine(styleContent.Trim());
            builder.AppendLine("</style>");
        }

        if (builder.Length == 0)
        {
            builder.Append("<!-- empty pseudo SFC for ");
            builder.Append(vueFile);
            builder.AppendLine(" -->");
        }

        return NormalizeLineEndings(builder.ToString()).TrimEnd() + Environment.NewLine;
    }

    private static string CleanTemplate(string template, string? scopeId)
    {
        string cleaned = NormalizeLineEndings(template);
        cleaned = BindListAttributeRegex.Replace(cleaned, string.Empty);
        cleaned = VueIdAttributeRegex.Replace(cleaned, string.Empty);

        if (!string.IsNullOrWhiteSpace(scopeId))
        {
            string scopeClass = "data-v-" + scopeId;
            cleaned = ClassAttributeRegex.Replace(cleaned, match => CleanClassAttribute(match, scopeClass));
        }

        cleaned = VoidElementRegex.Replace(
            cleaned,
            match => $"<{match.Groups["tag"].Value}{match.Groups["attrs"].Value} />");

        return cleaned.Trim();
    }

    private static string CleanStyle(string style, string? scopeId)
    {
        string cleaned = NormalizeLineEndings(style).Trim();
        if (!string.IsNullOrWhiteSpace(scopeId))
        {
            cleaned = cleaned.Replace(".data-v-" + scopeId, string.Empty, StringComparison.Ordinal);
        }

        return cleaned;
    }

    private static string CleanClassAttribute(Match match, string scopeClass)
    {
        string quote = match.Groups[1].Value;
        string value = match.Groups[2].Value;
        string cleanedValue = RemoveScopeClassLiteral(value, scopeClass);
        string[] tokens = cleanedValue
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Where(token => !string.Equals(token, scopeClass, StringComparison.Ordinal))
            .ToArray();

        return tokens.Length == 0
            ? string.Empty
            : $" class={quote}{string.Join(' ', tokens)}{quote}";
    }

    private static string RemoveScopeClassLiteral(string value, string scopeClass)
    {
        string cleaned = value;

        cleaned = cleaned.Replace($"'{scopeClass}',", string.Empty, StringComparison.Ordinal);
        cleaned = cleaned.Replace($"\"{scopeClass}\",", string.Empty, StringComparison.Ordinal);
        cleaned = cleaned.Replace($",'{scopeClass}'", string.Empty, StringComparison.Ordinal);
        cleaned = cleaned.Replace($",\"{scopeClass}\"", string.Empty, StringComparison.Ordinal);
        cleaned = cleaned.Replace($"'{scopeClass}'", string.Empty, StringComparison.Ordinal);
        cleaned = cleaned.Replace($"\"{scopeClass}\"", string.Empty, StringComparison.Ordinal);

        cleaned = Regex.Replace(cleaned, @"\[\s*,", "[", RegexOptions.Compiled);
        cleaned = Regex.Replace(cleaned, @",\s*,", ",", RegexOptions.Compiled);
        cleaned = Regex.Replace(cleaned, @",\s*\]", "]", RegexOptions.Compiled);

        return cleaned;
    }

    private static string? ResolveTemplatePath(string outputDir, string vueFile, string? sourceModule)
    {
        if (string.Equals(vueFile, "App.vue", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return ResolveArtifactPath(outputDir, vueFile, sourceModule, ".wxml");
    }

    private static string? ResolveStylePath(string outputDir, string vueFile, string? sourceModule)
    {
        if (string.Equals(vueFile, "App.vue", StringComparison.OrdinalIgnoreCase))
        {
            string appWxssPath = Path.Combine(outputDir, "app.wxss");
            return File.Exists(appWxssPath) ? appWxssPath : null;
        }

        return ResolveArtifactPath(outputDir, vueFile, sourceModule, ".wxss");
    }

    private static string? ResolveArtifactPath(string outputDir, string vueFile, string? sourceModule, string extension)
    {
        foreach (string candidate in BuildArtifactCandidates(outputDir, vueFile, sourceModule, extension))
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static IEnumerable<string> BuildArtifactCandidates(
        string outputDir,
        string vueFile,
        string? sourceModule,
        string extension)
    {
        string vueCandidate = Path.Combine(
            outputDir,
            JavaScriptParsing.NormalizeSourcePath(vueFile).Replace('/', Path.DirectorySeparatorChar) + extension);
        yield return vueCandidate;

        if (!string.IsNullOrWhiteSpace(sourceModule))
        {
            string sourceCandidate = Path.Combine(
                outputDir,
                JavaScriptParsing.NormalizeSourcePath(sourceModule).Replace('/', Path.DirectorySeparatorChar) + extension);
            if (!string.Equals(sourceCandidate, vueCandidate, StringComparison.OrdinalIgnoreCase))
            {
                yield return sourceCandidate;
            }
        }
    }

    private static async Task<string?> ReadFirstExistingAsync(params string[] paths)
    {
        foreach (string path in paths)
        {
            string? content = await ReadIfExistsAsync(path);
            if (!string.IsNullOrWhiteSpace(content))
            {
                return content;
            }
        }

        return null;
    }

    private static async Task<string?> ReadIfExistsAsync(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        return await File.ReadAllTextAsync(path);
    }

    private static string? ReadString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out JsonElement property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
    }

    private static bool EndsWithBlankLine(StringBuilder builder)
    {
        return builder.Length == 0 ||
               builder.ToString().EndsWith(Environment.NewLine + Environment.NewLine, StringComparison.Ordinal) ||
               builder.ToString().EndsWith("\n\n", StringComparison.Ordinal);
    }

    private static string NormalizeLineEndings(string value)
    {
        return value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
    }
}
