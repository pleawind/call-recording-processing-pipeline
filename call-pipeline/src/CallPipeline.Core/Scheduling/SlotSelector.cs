using CallPipeline.Core.Extraction;

namespace CallPipeline.Core.Scheduling;

public sealed record Slot(DateTimeOffset Start, DateTimeOffset End);

// Picks the slot to book. No I/O, so every rule is covered by unit tests.
public static class SlotSelector
{
    // `available` holds free slots only. Null means the call needs a follow-up instead of a booking.
    public static Slot? Choose(MeetingRequest request, IEnumerable<Slot> available, DateTimeOffset callTime)
    {
        if (request.Start is not { } start)
            return null;

        var candidates = available.Where(s => s.Start > callTime).OrderBy(s => s.Start);

        // A window: the earliest slot that fits inside it; nothing outside it is offered.
        if (request.End is { } end)
            return candidates.FirstOrDefault(s => s.Start >= start && s.End <= end);

        // An exact time: that slot if free, otherwise the earliest one after it.
        return candidates.FirstOrDefault(s => s.Start >= start);
    }
}
