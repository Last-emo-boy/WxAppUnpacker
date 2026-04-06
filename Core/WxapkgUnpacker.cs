using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Security.Cryptography;

namespace WxAppUnpacker.Core;

public sealed class WxapkgFileEntry
{
    public string Name { get; set; } = string.Empty;

    public int Offset { get; set; }

    public int Size { get; set; }
}

public sealed class WxapkgHeader
{
    public byte FirstMark { get; set; }

    public uint UnknownInfo { get; set; }

    public uint InfoListLength { get; set; }

    public uint DataLength { get; set; }

    public byte LastMark { get; set; }

    public List<WxapkgFileEntry> Files { get; set; } = new();
}

public static class WxapkgUnpacker
{
    public static WxapkgHeader ParseHeader(byte[] data)
    {
        if (data.Length < 14)
        {
            throw new InvalidDataException("The file is too small to be a valid wxapkg archive.");
        }

        var header = new WxapkgHeader
        {
            FirstMark = data[0],
            UnknownInfo = ReadUInt32BE(data, 1),
            InfoListLength = ReadUInt32BE(data, 5),
            DataLength = ReadUInt32BE(data, 9),
            LastMark = data[13]
        };

        if (header.FirstMark != 0xBE || header.LastMark != 0xED)
        {
            throw new InvalidDataException($"Unexpected wxapkg markers: 0x{header.FirstMark:X2} ... 0x{header.LastMark:X2}");
        }

        var listOffset = 14;
        var fileCount = ReadUInt32BE(data, listOffset);
        if (fileCount > 10000)
        {
            throw new InvalidDataException($"The wxapkg file count looks invalid: {fileCount}");
        }

        listOffset += 4;

        for (var index = 0; index < fileCount; index++)
        {
            var nameLength = ReadUInt32BE(data, listOffset);
            listOffset += 4;

            if (nameLength is 0 or > 4096)
            {
                throw new InvalidDataException($"Invalid wxapkg filename length: {nameLength}");
            }

            var name = Encoding.UTF8.GetString(data, listOffset, (int)nameLength);
            listOffset += (int)nameLength;

            var offset = (int)ReadUInt32BE(data, listOffset);
            listOffset += 4;

            var size = (int)ReadUInt32BE(data, listOffset);
            listOffset += 4;

            header.Files.Add(new WxapkgFileEntry
            {
                Name = name,
                Offset = offset,
                Size = size
            });
        }

        return header;
    }

    public static async Task ExtractFiles(byte[] data, WxapkgHeader header, string outputDir)
    {
        Directory.CreateDirectory(outputDir);

        foreach (var file in header.Files)
        {
            var filePath = Path.Combine(outputDir, file.Name.TrimStart('/'));
            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);

            var buffer = new byte[file.Size];
            Buffer.BlockCopy(data, file.Offset, buffer, 0, file.Size);
            await File.WriteAllBytesAsync(filePath, buffer);
        }
    }

    private static uint ReadUInt32BE(byte[] data, int offset)
    {
        return (uint)((data[offset] << 24) |
                      (data[offset + 1] << 16) |
                      (data[offset + 2] << 8) |
                      data[offset + 3]);
    }
}

public static class ConfigProcessor
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static async Task<ConfigReconstructionResult> ProcessAppConfig(
        string outputDir,
        BundleReconstructionResult logicStage)
    {
        var result = new ConfigReconstructionResult();
        string configPath = Path.Combine(outputDir, "app-config.json");
        if (!File.Exists(configPath))
        {
            return result;
        }

        result.TrackRawArtifact(configPath);

        string content = await File.ReadAllTextAsync(configPath);
        using var document = JsonDocument.Parse(content);
        JsonElement root = document.RootElement;

        var pageConfigs = ExtractPageConfigs(root);
        MergeAttachedPageJson(pageConfigs, logicStage);
        MarkComponents(pageConfigs);

        foreach (var pageConfig in pageConfigs.OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase))
        {
            SanitizeConfigDictionary(pageConfig.Value, isWindowConfig: true);
            string outputPath = Path.Combine(outputDir, pageConfig.Key + ".json");
            string? directory = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await File.WriteAllTextAsync(outputPath, JsonSerializer.Serialize(pageConfig.Value, SerializerOptions));
            result.AddCreatedFile(outputPath);
            result.PageJsonFiles[pageConfig.Key] = outputPath;
            result.PagePaths.Add(pageConfig.Key);
        }

        Dictionary<string, string> assetDigests = BuildAssetDigestLookup(outputDir);
        Dictionary<string, object?> appConfig = BuildAppConfig(root, logicStage, assetDigests);
        SanitizeConfigDictionary(appConfig, isWindowConfig: false);
        string appJsonPath = Path.Combine(outputDir, "app.json");
        await File.WriteAllTextAsync(appJsonPath, JsonSerializer.Serialize(appConfig, SerializerOptions));
        result.AddCreatedFile(appJsonPath);

        if (root.TryGetProperty("extAppid", out var extAppId) &&
            root.TryGetProperty("ext", out var extConfig))
        {
            string extJsonPath = Path.Combine(outputDir, "ext.json");
            var extJson = new Dictionary<string, object?>
            {
                ["extEnable"] = true,
                ["extAppid"] = extAppId.GetString(),
                ["ext"] = JsonElementToObject(extConfig)
            };

            await File.WriteAllTextAsync(extJsonPath, JsonSerializer.Serialize(extJson, SerializerOptions));
            result.AddCreatedFile(extJsonPath);
        }

        return result;
    }

    private static Dictionary<string, Dictionary<string, object?>> ExtractPageConfigs(JsonElement root)
    {
        var pageConfigs = new Dictionary<string, Dictionary<string, object?>>(StringComparer.OrdinalIgnoreCase);
        if (!root.TryGetProperty("page", out var pageElement))
        {
            return pageConfigs;
        }

        foreach (var pageProperty in pageElement.EnumerateObject())
        {
            string normalizedPath = JavaScriptParsing.NormalizeSourcePath(pageProperty.Name);
            Dictionary<string, object?> config = pageProperty.Value.TryGetProperty("window", out var windowConfig)
                ? JsonElementToDictionary(windowConfig)
                : JsonElementToDictionary(pageProperty.Value);

            pageConfigs[normalizedPath] = config;
        }

        return pageConfigs;
    }

    private static void MergeAttachedPageJson(
        IDictionary<string, Dictionary<string, object?>> pageConfigs,
        BundleReconstructionResult logicStage)
    {
        foreach (var attachment in logicStage.AttachedPageJson)
        {
            string pagePath = JavaScriptParsing.NormalizeSourcePath(attachment.Key);
            if (!pageConfigs.TryGetValue(pagePath, out var existing))
            {
                existing = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                pageConfigs[pagePath] = existing;
            }

            MergeDictionary(existing, attachment.Value);
        }
    }

    private static Dictionary<string, object?> BuildAppConfig(
        JsonElement root,
        BundleReconstructionResult logicStage,
        IReadOnlyDictionary<string, string> assetDigests)
    {
        var app = JsonElementToDictionary(root);

        if (logicStage.AttachedPageJson.TryGetValue("app.json", out var attachedApp))
        {
            MergeDictionary(app, CloneDictionary(attachedApp));
        }

        string? entryPagePath = root.TryGetProperty("entryPagePath", out var entryPagePathElement)
            ? entryPagePathElement.GetString()
            : app.TryGetValue("entryPagePath", out var entryPagePathValue)
                ? entryPagePathValue as string
                : null;

        app.Remove("entryPagePath");
        app.Remove("page");
        app.Remove("global");
        app.Remove("ext");
        app.Remove("extAppid");

        app["pages"] = NormalizePages(app, entryPagePath);

        if (root.TryGetProperty("global", out var globalConfig) &&
            globalConfig.TryGetProperty("window", out var globalWindow))
        {
            app["window"] = JsonElementToObject(globalWindow);
        }
        else if (root.TryGetProperty("window", out var window))
        {
            app["window"] = JsonElementToObject(window);
        }

        if (app.TryGetValue("tabBar", out var tabBarValue) &&
            tabBarValue is Dictionary<string, object?> tabBar)
        {
            app["tabBar"] = NormalizeTabBar(tabBar, assetDigests);
        }

        if (app.TryGetValue("subPackages", out var subPackagesValue))
        {
            app["subPackages"] = NormalizeSubPackages(subPackagesValue);
        }

        NormalizeFrameworkSetting(app, "renderer");
        NormalizeFrameworkSetting(app, "componentFramework");

        if (!string.IsNullOrWhiteSpace(logicStage.WorkersDirectory))
        {
            app["workers"] = logicStage.WorkersDirectory;
        }

        return app;
    }

    private static void SanitizeConfigDictionary(
        IDictionary<string, object?> config,
        bool isWindowConfig)
    {
        foreach (string key in config.Keys.ToList())
        {
            if (key.StartsWith("__", StringComparison.Ordinal))
            {
                config.Remove(key);
                continue;
            }

            if (isWindowConfig &&
                string.Equals(key, "navigationBarTitleStyle", StringComparison.OrdinalIgnoreCase))
            {
                config.Remove(key);
                continue;
            }

            if (config[key] is Dictionary<string, object?> childDictionary)
            {
                bool childIsWindowConfig = isWindowConfig ||
                                           string.Equals(key, "window", StringComparison.OrdinalIgnoreCase);
                SanitizeConfigDictionary(childDictionary, childIsWindowConfig);
                continue;
            }

            if (config[key] is List<object?> list)
            {
                SanitizeConfigList(list);
            }
        }
    }

    private static void SanitizeConfigList(List<object?> values)
    {
        foreach (object? value in values)
        {
            if (value is Dictionary<string, object?> dictionary)
            {
                SanitizeConfigDictionary(dictionary, isWindowConfig: false);
                continue;
            }

            if (value is List<object?> nestedList)
            {
                SanitizeConfigList(nestedList);
            }
        }
    }

    private static void NormalizeFrameworkSetting(
        IDictionary<string, object?> app,
        string propertyName)
    {
        if (!app.TryGetValue(propertyName, out object? value))
        {
            return;
        }

        string? normalized = value as string;
        if (string.IsNullOrWhiteSpace(normalized) &&
            value is Dictionary<string, object?> valueDictionary)
        {
            if (valueDictionary.TryGetValue("default", out object? defaultValue) &&
                defaultValue is string defaultString &&
                !string.IsNullOrWhiteSpace(defaultString))
            {
                normalized = defaultString;
            }
            else if (valueDictionary.TryGetValue("allUsed", out object? allUsedValue) &&
                     allUsedValue is List<object?> allUsedList)
            {
                normalized = allUsedList.OfType<string>().FirstOrDefault(item => !string.IsNullOrWhiteSpace(item));
            }
        }

        if (!string.IsNullOrWhiteSpace(normalized))
        {
            app[propertyName] = normalized;
        }
    }

    private static List<string> NormalizePages(
        IDictionary<string, object?> app,
        string? entryPagePath)
    {
        var pages = new List<string>();
        if (!app.TryGetValue("pages", out var pagesValue) ||
            pagesValue is not List<object?> pageArray)
        {
            return pages;
        }

        foreach (string pagePath in pageArray.OfType<string>())
        {
            pages.Add(JavaScriptParsing.NormalizeSourcePath(pagePath));
        }

        if (!string.IsNullOrWhiteSpace(entryPagePath))
        {
            string normalizedEntry = JavaScriptParsing.NormalizeSourcePath(entryPagePath);
            pages.RemoveAll(page => string.Equals(page, normalizedEntry, StringComparison.OrdinalIgnoreCase));
            pages.Insert(0, normalizedEntry);
        }

        return pages;
    }

    private static List<Dictionary<string, object?>> NormalizeSubPackages(object? subPackagesValue)
    {
        var result = new List<Dictionary<string, object?>>();
        if (subPackagesValue is not List<object?> subPackages)
        {
            return result;
        }

        foreach (var subPackage in subPackages.OfType<Dictionary<string, object?>>())
        {
            Dictionary<string, object?> packageDictionary = CloneDictionary(subPackage);

            string rootPath = packageDictionary.TryGetValue("root", out var rootValue) && rootValue is string rootString
                ? JavaScriptParsing.NormalizeSourceFile(rootString).TrimEnd('/') + "/"
                : string.Empty;
            packageDictionary["root"] = rootPath;

            if (packageDictionary.TryGetValue("pages", out var pagesValue) && pagesValue is List<object?> pages)
            {
                packageDictionary["pages"] = pages
                    .OfType<string>()
                    .Select(page => JavaScriptParsing.NormalizeSourcePath(page))
                    .Select(page => page.StartsWith(rootPath, StringComparison.OrdinalIgnoreCase) ? page[rootPath.Length..] : page)
                    .Cast<object?>()
                    .ToList();
            }

            result.Add(packageDictionary);
        }

        return result;
    }

    private static Dictionary<string, object?> NormalizeTabBar(
        Dictionary<string, object?> tabBar,
        IReadOnlyDictionary<string, string> assetDigests)
    {
        if (tabBar.TryGetValue("list", out var listValue) && listValue is List<object?> list)
        {
            foreach (var item in list.OfType<Dictionary<string, object?>>())
            {
                if (item.TryGetValue("pagePath", out var pagePath) && pagePath is string pagePathString)
                {
                    item["pagePath"] = JavaScriptParsing.NormalizeSourcePath(pagePathString);
                }

                ResolveIconData(item, "iconData", "iconPath", assetDigests);
                ResolveIconData(item, "selectedIconData", "selectedIconPath", assetDigests);
            }
        }

        return tabBar;
    }

    private static void ResolveIconData(
        IDictionary<string, object?> item,
        string dataKey,
        string pathKey,
        IReadOnlyDictionary<string, string> assetDigests)
    {
        if (!item.TryGetValue(dataKey, out var iconDataValue) ||
            iconDataValue is not string iconData ||
            string.IsNullOrWhiteSpace(iconData))
        {
            return;
        }

        try
        {
            byte[] bytes = Convert.FromBase64String(iconData);
            string digest = Convert.ToHexString(MD5.HashData(bytes));
            if (assetDigests.TryGetValue(digest, out string? path))
            {
                item.Remove(dataKey);
                item[pathKey] = path;
            }
        }
        catch
        {
            // Leave the inline icon data in place when the payload is not valid base64.
        }
    }

    private static Dictionary<string, string> BuildAssetDigestLookup(string outputDir)
    {
        var digests = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in Directory.EnumerateFiles(outputDir, "*", SearchOption.AllDirectories))
        {
            string relativePath = Path.GetRelativePath(outputDir, file)
                .Replace(Path.DirectorySeparatorChar, '/');

            if (relativePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
                relativePath.EndsWith(".js", StringComparison.OrdinalIgnoreCase) ||
                relativePath.EndsWith(".wxml", StringComparison.OrdinalIgnoreCase) ||
                relativePath.EndsWith(".wxss", StringComparison.OrdinalIgnoreCase) ||
                relativePath.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                byte[] bytes = File.ReadAllBytes(file);
                string digest = Convert.ToHexString(MD5.HashData(bytes));
                digests.TryAdd(digest, relativePath);
            }
            catch
            {
                // Ignore unreadable files and keep scanning.
            }
        }

        return digests;
    }

    private static void MarkComponents(IDictionary<string, Dictionary<string, object?>> pageConfigs)
    {
        foreach (var pageConfig in pageConfigs.ToList())
        {
            if (!pageConfig.Value.TryGetValue("usingComponents", out var usingComponentsObject) ||
                usingComponentsObject is not Dictionary<string, object?> usingComponents)
            {
                continue;
            }

            foreach (var componentPath in usingComponents.Values.OfType<string>())
            {
                string resolvedPath = ResolveComponentPath(pageConfig.Key, componentPath);
                if (!pageConfigs.TryGetValue(resolvedPath, out var componentConfig))
                {
                    componentConfig = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                    pageConfigs[resolvedPath] = componentConfig;
                }

                componentConfig["component"] = true;
            }
        }
    }

    private static string ResolveComponentPath(string pagePath, string componentReference)
    {
        string normalizedReference = JavaScriptParsing.NormalizeSourcePath(componentReference);
        if (componentReference.StartsWith("/", StringComparison.Ordinal))
        {
            return normalizedReference;
        }

        string baseDirectory = Path.GetDirectoryName(pagePath.Replace('/', Path.DirectorySeparatorChar)) ?? string.Empty;
        string workspaceRoot = Path.GetPathRoot(Path.GetFullPath(Environment.CurrentDirectory))
            ?? Path.DirectorySeparatorChar.ToString();
        string combinedPath = Path.GetFullPath(
            Path.Combine(
                workspaceRoot,
                baseDirectory,
                normalizedReference.Replace('/', Path.DirectorySeparatorChar)));

        string combined = Path.GetRelativePath(workspaceRoot, combinedPath)
            .Replace(Path.DirectorySeparatorChar, '/');

        return JavaScriptParsing.NormalizeSourcePath(combined);
    }

    private static void MergeDictionary(IDictionary<string, object?> target, IDictionary<string, object?> source)
    {
        foreach (var pair in source)
        {
            if (pair.Value is Dictionary<string, object?> sourceDictionary &&
                target.TryGetValue(pair.Key, out var existingValue) &&
                existingValue is Dictionary<string, object?> targetDictionary)
            {
                MergeDictionary(targetDictionary, sourceDictionary);
            }
            else
            {
                target[pair.Key] = pair.Value;
            }
        }
    }

    private static Dictionary<string, object?> CloneDictionary(IDictionary<string, object?> source)
    {
        return source.ToDictionary(
            pair => pair.Key,
            pair => CloneObject(pair.Value),
            StringComparer.OrdinalIgnoreCase);
    }

    private static object? CloneObject(object? value)
    {
        return value switch
        {
            Dictionary<string, object?> dictionary => CloneDictionary(dictionary),
            List<object?> list => list.Select(CloneObject).ToList(),
            _ => value
        };
    }

    private static Dictionary<string, object?> JsonElementToDictionary(JsonElement element)
    {
        return element.EnumerateObject()
            .ToDictionary(property => property.Name, property => JsonElementToObject(property.Value), StringComparer.OrdinalIgnoreCase);
    }

    private static object? JsonElementToObject(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.Object => JsonElementToDictionary(element),
            JsonValueKind.Array => element.EnumerateArray().Select(JsonElementToObject).ToList(),
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number when element.TryGetInt64(out var integer) => integer,
            JsonValueKind.Number => element.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => null,
            _ => element.ToString()
        };
    }
}
