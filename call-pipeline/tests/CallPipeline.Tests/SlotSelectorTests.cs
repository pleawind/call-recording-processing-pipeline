using CallPipeline.Core.Extraction;
using CallPipeline.Core.Scheduling;

namespace CallPipeline.Tests;

// The cases come from the real calls (all made on Friday 30 October) and the CRM mock's calendar:
// weekdays, one-hour slots starting 10:00 to 17:00, 30 October to 13 November.
public sealed class SlotSelectorTests
{
    private static readonly TimeSpan Tr = TimeSpan.FromHours(3);
    private static readonly DateTimeOffset Call = At(30, 11, 42);

    [Fact]
    public void A_free_exact_time_is_booked_as_asked() // rec_016: "bugün saat 1'de"
    {
        Assert.Equal(At(30, 13), Pick(Exact(At(30, 13))));
    }

    [Fact]
    public void A_taken_exact_time_moves_to_the_next_free_slot()
    {
        Assert.Equal(At(30, 15), Pick(Exact(At(30, 13)), Free(At(30, 13), At(30, 14))));
    }

    [Fact]
    public void A_time_after_working_hours_moves_to_the_next_working_day() // rec_014: "cuma akşam 6"
    {
        Assert.Equal(At(2, 10), Pick(Exact(At(30, 18))));
    }

    [Fact]
    public void A_weekend_time_moves_to_monday() // rec_002: "Cumartesi saat dört"
    {
        Assert.Equal(At(2, 10), Pick(Exact(At(31, 16))));
    }

    [Fact]
    public void A_time_between_slots_takes_the_next_slot_not_the_one_already_running()
    {
        Assert.Equal(At(30, 16), Pick(Exact(At(30, 15, 30))));
    }

    [Fact]
    public void A_window_takes_its_earliest_free_slot() // rec_012: "Pazartesi saat 12-1 civarı"
    {
        Assert.Equal(At(2, 12), Pick(Window(At(2, 12), At(2, 13))));
    }

    [Fact]
    public void A_window_skips_taken_slots_inside_it()
    {
        Assert.Equal(At(2, 14), Pick(Window(At(2, 12), At(2, 18)), Free(At(2, 12), At(2, 13))));
    }

    [Fact]
    public void A_full_window_needs_a_follow_up_instead_of_another_time()
    {
        Assert.Null(Pick(Window(At(2, 12), At(2, 13)), Free(At(2, 12))));
    }

    [Fact]
    public void A_window_only_takes_slots_that_fit_inside_it()
    {
        Assert.Null(Pick(Window(At(2, 12, 30), At(2, 13, 30))));
    }

    [Fact]
    public void No_time_needs_a_follow_up() // rec_013, rec_015
    {
        Assert.Null(Pick(new MeetingRequest("(no time mentioned)", null, null)));
    }

    [Fact]
    public void A_slot_that_started_before_the_call_is_never_chosen()
    {
        Assert.Equal(At(30, 12), Pick(Window(At(30, 10), At(30, 13))));
    }

    [Fact]
    public void A_time_after_the_last_slot_needs_a_follow_up()
    {
        Assert.Null(Pick(Exact(At(13, 18))));
    }

    [Fact]
    public void The_order_of_the_slot_list_does_not_matter()
    {
        var slots = Free();
        slots.Reverse();

        Assert.Equal(At(30, 13), Pick(Exact(At(30, 13)), slots));
    }

    private static DateTimeOffset? Pick(MeetingRequest request, List<Slot>? free = null) =>
        SlotSelector.Choose(request, free ?? Free(), Call)?.Start;

    private static MeetingRequest Exact(DateTimeOffset start) => new("text", start, null);

    private static MeetingRequest Window(DateTimeOffset start, DateTimeOffset end) => new("text", start, end);

    // Days 30 and 31 are October, the rest November.
    private static DateTimeOffset At(int day, int hour, int minute = 0) =>
        new(2026, day >= 30 ? 10 : 11, day, hour, minute, 0, Tr);

    private static List<Slot> Free(params DateTimeOffset[] taken)
    {
        var slots = new List<Slot>();
        for (var date = new DateTime(2026, 10, 30); date <= new DateTime(2026, 11, 13); date = date.AddDays(1))
        {
            if (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                continue;
            for (var hour = 10; hour <= 17; hour++)
            {
                var start = new DateTimeOffset(date.AddHours(hour), Tr);
                if (!taken.Contains(start))
                    slots.Add(new Slot(start, start.AddHours(1)));
            }
        }
        return slots;
    }
}
