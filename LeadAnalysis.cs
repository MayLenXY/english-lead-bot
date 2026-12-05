namespace EnglishLeadBot;

public sealed class LeadAnalysisResult
{
    public string? StatedLevel { get; init; }
    public string? EstimatedLevel { get; init; }
    public string? Experience { get; init; }
    public string? Goal { get; init; }
    public string? Notes { get; init; }
    public IReadOnlyList<string> MissingFields { get; init; } = [];
    public string? Reply { get; init; }
}

public interface ILeadAnalyzer
{
    Task<LeadAnalysisResult> AnalyzeAsync(string rawText, CancellationToken cancellationToken);
}

public sealed class NoOpLeadAnalyzer : ILeadAnalyzer
{
    public Task<LeadAnalysisResult> AnalyzeAsync(string rawText, CancellationToken cancellationToken) =>
        Task.FromResult(new LeadAnalysisResult());
}
