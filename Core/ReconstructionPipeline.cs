namespace WxAppUnpacker.Core;

public static class ReconstructionPipeline
{
    public static async Task<ReconstructionRunResult> RunAsync(
        string outputDir,
        IReadOnlyCollection<WxapkgFileEntry> extractedFiles,
        bool keepAllRawArtifacts)
    {
        CleanupGeneratedArtifactDirectories(outputDir);

        var run = new ReconstructionRunResult();

        BundleReconstructionResult logicStage = await JavaScriptBundleReconstructor.ReconstructAsync(outputDir);
        FinalizeStage(logicStage, keepAllRawArtifacts);
        run.AddStage(logicStage);

        ReconstructionStageResult jsCompatibilityStage = await JavaScriptCompatibilityRewriter.ProcessAsync(outputDir);
        run.AddStage(jsCompatibilityStage);

        ConfigReconstructionResult configStage = await ConfigProcessor.ProcessAppConfig(outputDir, logicStage);
        FinalizeStage(configStage, keepAllRawArtifacts);
        run.AddStage(configStage);

        string? pageFramePath = FindPageFrameLikeArtifact(outputDir);
        ReconstructionStageResult? wxmlStage = null;
        if (pageFramePath is not null)
        {
            wxmlStage = await WxmlDecompiler.DecompileAsync(pageFramePath, outputDir);
        }

        ReconstructionStageResult wxssStage = await WxssProcessor.ProcessWxss(outputDir);

        if (wxmlStage is not null)
        {
            if (!wxssStage.IsComplete && pageFramePath is not null)
            {
                wxmlStage.PreserveSourceArtifact(pageFramePath);
            }

            CleanupRuntimeHtmlShells(outputDir, extractedFiles, keepAllRawArtifacts);
            FinalizeStage(wxmlStage, keepAllRawArtifacts);
            run.AddStage(wxmlStage);
        }

        FinalizeStage(wxssStage, keepAllRawArtifacts);
        run.AddStage(wxssStage);

        ReconstructionStageResult sfcStage = await VueSfcAssembler.AssembleAsync(outputDir);
        FinalizeStage(sfcStage, keepAllRawArtifacts);
        run.AddStage(sfcStage);

        return run;
    }

    private static void CleanupGeneratedArtifactDirectories(string outputDir)
    {
        string[] generatedDirectories =
        [
            Path.Combine(outputDir, "decompiled"),
            Path.Combine(outputDir, "__decompiled__")
        ];

        foreach (string directory in generatedDirectories)
        {
            try
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
            catch
            {
                // Ignore stale cleanup failures and let the current run overwrite what it can.
            }
        }
    }

    private static void FinalizeStage(ReconstructionStageResult stage, bool keepAllRawArtifacts)
    {
        foreach (string file in stage.GetDeletableSourceArtifacts(keepAllRawArtifacts))
        {
            try
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                }
            }
            catch
            {
                stage.PreserveSourceArtifact(file);
                stage.MarkIncomplete($"Failed to delete raw artifact '{file}'.");
            }
        }
    }

    private static string? FindPageFrameLikeArtifact(string outputDir)
    {
        string[] candidates =
        [
            Path.Combine(outputDir, "page-frame.html"),
            Path.Combine(outputDir, "page-frame.js")
        ];

        return candidates.FirstOrDefault(File.Exists);
    }

    private static void CleanupRuntimeHtmlShells(
        string outputDir,
        IReadOnlyCollection<WxapkgFileEntry> extractedFiles,
        bool keepAllRawArtifacts)
    {
        if (keepAllRawArtifacts)
        {
            return;
        }

        foreach (WxapkgFileEntry file in extractedFiles)
        {
            string normalized = JavaScriptParsing.NormalizeSourceFile(file.Name);
            if (!normalized.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
                normalized.EndsWith("page-frame.html", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string htmlPath = Path.Combine(outputDir, normalized);
            string wxmlPath = Path.Combine(outputDir, JavaScriptParsing.NormalizeSourcePath(normalized) + ".wxml");
            if (!File.Exists(htmlPath) || !File.Exists(wxmlPath))
            {
                continue;
            }

            try
            {
                File.Delete(htmlPath);
            }
            catch
            {
                // Leave the raw shell in place when cleanup fails.
            }
        }
    }
}
