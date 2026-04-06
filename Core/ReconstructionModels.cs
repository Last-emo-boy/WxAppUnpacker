using System.Collections.ObjectModel;

namespace WxAppUnpacker.Core;

public sealed class ReconstructionFailure
{
    public ReconstructionFailure(string? sourcePath, string? outputPath, string message)
    {
        SourcePath = sourcePath;
        OutputPath = outputPath;
        Message = message;
    }

    public string? SourcePath { get; }

    public string? OutputPath { get; }

    public string Message { get; }
}

public class ReconstructionStageResult
{
    private readonly HashSet<string> createdFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> sourceArtifacts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> preservedSourceArtifacts = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ReconstructionFailure> failures = new();
    private readonly List<string> warnings = new();

    public ReconstructionStageResult(string stageName)
    {
        StageName = stageName;
    }

    public string StageName { get; }

    public bool IsVerifiedComplete { get; private set; } = true;

    public bool IsComplete => IsVerifiedComplete && failures.Count == 0;

    public IReadOnlyCollection<string> CreatedFiles => new ReadOnlyCollection<string>(createdFiles.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToList());

    public IReadOnlyCollection<string> SourceArtifacts => new ReadOnlyCollection<string>(sourceArtifacts.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToList());

    public IReadOnlyCollection<string> PreservedSourceArtifacts => new ReadOnlyCollection<string>(preservedSourceArtifacts.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToList());

    public IReadOnlyCollection<string> RawArtifacts => SourceArtifacts;

    public IReadOnlyCollection<string> PreservedRawFiles => PreservedSourceArtifacts;

    public IReadOnlyList<ReconstructionFailure> Failures => failures;

    public IReadOnlyList<ReconstructionFailure> FailedOutputs => failures;

    public IReadOnlyList<string> Warnings => warnings;

    public void TrackSourceArtifact(string path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            sourceArtifacts.Add(path);
        }
    }

    public void TrackRawArtifact(string path) => TrackSourceArtifact(path);

    public void AddCreatedFile(string path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            createdFiles.Add(path);
        }
    }

    public void PreserveSourceArtifact(string path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            sourceArtifacts.Add(path);
            preservedSourceArtifacts.Add(path);
        }
    }

    public void PreserveRawFile(string path) => PreserveSourceArtifact(path);

    public void AddWarning(string warning)
    {
        if (!string.IsNullOrWhiteSpace(warning))
        {
            warnings.Add(warning);
        }
    }

    public void AddFailure(string? sourcePath, string? outputPath, string message)
    {
        IsVerifiedComplete = false;
        failures.Add(new ReconstructionFailure(sourcePath, outputPath, message));

        if (!string.IsNullOrWhiteSpace(sourcePath))
        {
            PreserveSourceArtifact(sourcePath);
        }
    }

    public void AddFailure(string sourcePath, string message) => AddFailure(sourcePath, null, message);

    public void MarkIncomplete(string warning)
    {
        IsVerifiedComplete = false;
        AddWarning(warning);
    }

    public IEnumerable<string> GetDeletableSourceArtifacts(bool keepAll)
    {
        if (keepAll)
        {
            return Enumerable.Empty<string>();
        }

        return sourceArtifacts.Where(path => !preservedSourceArtifacts.Contains(path)).OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
    }
}

public sealed class BundleReconstructionResult : ReconstructionStageResult
{
    public BundleReconstructionResult()
        : base("logic")
    {
    }

    public Dictionary<string, Dictionary<string, object?>> AttachedPageJson { get; } =
        new(StringComparer.OrdinalIgnoreCase);

    public string? WorkersDirectory { get; set; }
}

public sealed class ConfigReconstructionResult : ReconstructionStageResult
{
    public ConfigReconstructionResult()
        : base("config")
    {
    }

    public Dictionary<string, string> PageJsonFiles { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<string> PagePaths { get; } = new();
}

public sealed class ReconstructionRunResult
{
    private readonly List<ReconstructionStageResult> stages = new();

    public IReadOnlyList<ReconstructionStageResult> Stages => stages;

    public void AddStage(ReconstructionStageResult stage)
    {
        stages.Add(stage);
    }

    public IEnumerable<string> CreatedFiles => stages.SelectMany(stage => stage.CreatedFiles);

    public IEnumerable<string> PreservedSourceArtifacts => stages.SelectMany(stage => stage.PreservedSourceArtifacts).Distinct(StringComparer.OrdinalIgnoreCase);

    public IEnumerable<string> Warnings => stages.SelectMany(stage => stage.Warnings);

    public IEnumerable<ReconstructionFailure> Failures => stages.SelectMany(stage => stage.Failures);
}
