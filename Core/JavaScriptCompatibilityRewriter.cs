namespace WxAppUnpacker.Core;

public static class JavaScriptCompatibilityRewriter
{
    public static async Task<ReconstructionStageResult> ProcessAsync(string outputDir)
    {
        var result = new ReconstructionStageResult("js-compat");
        if (!Directory.Exists(outputDir))
        {
            return result;
        }

        foreach (string file in Directory.EnumerateFiles(outputDir, "*.js", SearchOption.AllDirectories))
        {
            if (ShouldSkip(outputDir, file))
            {
                continue;
            }

            string original = await File.ReadAllTextAsync(file);
            string patched = JavaScriptCompatibilityPatcher.Apply(original);
            if (string.Equals(original, patched, StringComparison.Ordinal))
            {
                continue;
            }

            string normalized = JavaScriptFormatter.Format(patched);
            await File.WriteAllTextAsync(file, normalized);
            result.AddCreatedFile(file);
        }

        return result;
    }

    private static bool ShouldSkip(string outputDir, string file)
    {
        string relative = Path.GetRelativePath(outputDir, file)
            .Replace(Path.DirectorySeparatorChar, '/');

        if (relative.StartsWith("decompiled/", StringComparison.OrdinalIgnoreCase) ||
            relative.StartsWith("__decompiled__/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string fileName = Path.GetFileName(relative);
        return string.Equals(fileName, "app-service.js", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(fileName, "workers.js", StringComparison.OrdinalIgnoreCase);
    }
}
