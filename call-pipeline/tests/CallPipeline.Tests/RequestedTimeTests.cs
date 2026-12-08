using CallPipeline.Core.Extraction;

namespace CallPipeline.Tests;

public sealed class RequestedTimeTests
{
    private static readonly TimeSpan Tr = TimeSpan.FromHours(3);
    private static readonly DateTimeOffset Call = new(2026, 11, 3, 14, 0, 0, Tr);

    [Fact]
    public void An_exact_time_has_a_start_only()
    {
        var (start, end) = RequestedTime.Resolve("2026-11-04T15:00", null, Call);

        Assert.Equal(new DateTimeOffset(2026, 11, 4, 15, 0, 0, Tr), start);
        Assert.Null(end);
    }

    [Fact]
    public void A_window_keeps_both_ends()
    {
        var (start, end) = RequestedTime.Resolve("2026-11-04T12:00", "2026-11-04T18:00", Call);

        Assert.Equal(new DateTimeOffset(2026, 11, 4, 12, 0, 0, Tr), start);
        Assert.Equal(new DateTimeOffset(2026, 11, 4, 18, 0, 0, Tr), end);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("yarın", null)]
    [InlineData(null, "2026-11-04T18:00")]
    [InlineData("2026-11-02T10:00", null)] // before the call
    public void Unusable_times_mean_no_time(string? start, string? end)
    {
        Assert.Equal((null, null), RequestedTime.Resolve(start, end, Call));
    }

    [Fact]
    public void An_end_before_the_start_is_dropped()
    {
        var (start, end) = RequestedTime.Resolve("2026-11-04T15:00", "2026-11-04T10:00", Call);

        Assert.NotNull(start);
        Assert.Null(end);
    }

    [Fact]
    public void The_call_time_is_shown_in_Istanbul_with_its_weekday()
    {
        Assert.Equal("2026-11-03T14:00 (Tuesday)", RequestedTime.Local(Call.ToUniversalTime()));
    }
}
