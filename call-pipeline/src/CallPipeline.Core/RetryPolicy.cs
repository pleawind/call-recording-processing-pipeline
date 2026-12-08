namespace CallPipeline.Core;

public sealed record RetryPolicy(int MaxAttempts, TimeSpan BaseDelay, TimeSpan MaxDelay)
{
    public static readonly RetryPolicy Default = new(5, TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5));

    // Exponential backoff with jitter: half fixed, half random, so workers that failed
    // together (e.g. on a CRM outage) do not all retry at the same moment.
    public TimeSpan DelayFor(int attempt, Random random)
    {
        var ceiling = Math.Min(MaxDelay.TotalMilliseconds, BaseDelay.TotalMilliseconds * Math.Pow(2, attempt - 1));
        return TimeSpan.FromMilliseconds(ceiling / 2 + random.NextDouble() * ceiling / 2);
    }
}
