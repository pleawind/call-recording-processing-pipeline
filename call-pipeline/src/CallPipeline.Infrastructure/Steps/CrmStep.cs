using Dapper;
using CallPipeline.Core;
using CallPipeline.Core.Extraction;
using CallPipeline.Core.Scheduling;
using CallPipeline.Infrastructure.Crm;
using CallPipeline.Infrastructure.Queue;

namespace CallPipeline.Infrastructure.Steps;

public sealed class CrmStep(Database db, CrmClient crm) : IStepHandler
{
    public string Step => Pipeline.Crm;

    public async Task<SaveResult> RunAsync(ClaimedRecording recording, CancellationToken ct)
    {
        // Only rows still pending: a booked meeting or a sent complaint is never sent again.
        var work = await db.InTenantAsync(recording.TenantId, (c, tx) =>
            c.QuerySingleAsync<CrmWork>("""
                SELECT r.recorded_at AS RecordedAt, m.requested_text AS RequestedText,
                       m.requested_start AS RequestedStart, m.requested_end AS RequestedEnd, c.summary AS Summary
                FROM recordings r
                LEFT JOIN meetings m ON m.tenant_id = r.tenant_id AND m.recording_id = r.id AND m.status = 'pending'
                LEFT JOIN complaints c ON c.tenant_id = r.tenant_id AND c.recording_id = r.id AND c.status = 'pending'
                WHERE r.id = @Id
                """, new { recording.Id }, tx), ct);

        // Recording ids repeat across tenants, the CRM is shared.
        var callId = $"{recording.TenantId}/{recording.Id}";

        CrmRecord? booking = null;
        if (work.RequestedText is not null)
            booking = await BookAsync(callId, work, ct);

        CrmRecord? complaint = null;
        if (work.Summary is not null)
            complaint = await crm.FindComplaintAsync(callId, ct) ?? await crm.FileComplaintAsync(callId, work.Summary, ct);

        return async (c, tx) =>
        {
            if (work.RequestedText is not null)
                await c.ExecuteAsync("""
                    UPDATE meetings
                    SET status = CASE WHEN @BookingId::text IS NULL THEN 'needs_follow_up' ELSE 'booked' END,
                        crm_booking_id = @BookingId, booked_slot_start = @SlotStart, updated_at = now()
                    WHERE recording_id = @Id
                    """, new { BookingId = booking?.Id, SlotStart = booking?.SlotStart?.ToUniversalTime(), recording.Id }, tx);
            if (complaint is not null)
                await c.ExecuteAsync("""
                    UPDATE complaints SET status = 'sent', crm_complaint_id = @ComplaintId, updated_at = now()
                    WHERE recording_id = @Id
                    """, new { ComplaintId = complaint.Id, recording.Id }, tx);
        };
    }

    // Null means no slot fits: a person follows up.
    private async Task<CrmRecord?> BookAsync(string callId, CrmWork work, CancellationToken ct)
    {
        // An earlier attempt may have booked and lost the response. Booking again would pick another slot,
        // because ours now shows as taken, and create a duplicate.
        if (await crm.FindBookingAsync(callId, ct) is { } existing)
            return existing;

        var request = new MeetingRequest(work.RequestedText!, ToOffset(work.RequestedStart), ToOffset(work.RequestedEnd));
        var free = await crm.GetFreeSlotsAsync(ct);
        while (SlotSelector.Choose(request, free, new DateTimeOffset(work.RecordedAt)) is { } slot)
        {
            if (await crm.BookAsync(callId, slot, request.Start!.Value, request.Text, ct) is { } created)
                return created;
            free.Remove(slot); // taken since we read the calendar: choose again
        }
        return null;
    }

    private static DateTimeOffset? ToOffset(DateTime? utc) => utc is { } value ? new DateTimeOffset(value) : null;

    // Npgsql reads timestamptz as a UTC DateTime.
    private sealed class CrmWork
    {
        public DateTime RecordedAt { get; init; }
        public string? RequestedText { get; init; }
        public DateTime? RequestedStart { get; init; }
        public DateTime? RequestedEnd { get; init; }
        public string? Summary { get; init; }
    }
}
