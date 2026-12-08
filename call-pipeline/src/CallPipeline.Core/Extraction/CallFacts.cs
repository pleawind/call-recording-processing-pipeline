namespace CallPipeline.Core.Extraction;

// What a call asks for. Start only = an exact time; Start and End = a window; neither = no usable time.
public sealed record MeetingRequest(string Text, DateTimeOffset? Start, DateTimeOffset? End);

public sealed record CallFacts(MeetingRequest? Meeting, string? ComplaintSummary);
