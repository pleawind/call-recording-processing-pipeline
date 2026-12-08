using CallPipeline.Core.Extraction;

namespace CallPipeline.Infrastructure.Extraction;

public interface ICallAnalyzer
{
    Task<CallFacts> AnalyzeAsync(string maskedText, DateTimeOffset callTime, CancellationToken ct);
}
