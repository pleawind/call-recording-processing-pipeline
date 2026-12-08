namespace CallPipeline.Core;

// The service is fine but asked us to slow down. Waiting is enough, so this does not use up an attempt.
public sealed class RateLimitedException(string message, TimeSpan retryAfter) : Exception(message)
{
    public TimeSpan RetryAfter { get; } = retryAfter;
}
