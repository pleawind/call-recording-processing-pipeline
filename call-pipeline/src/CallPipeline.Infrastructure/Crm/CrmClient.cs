using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CallPipeline.Core;
using CallPipeline.Core.Extraction;
using CallPipeline.Core.Scheduling;

namespace CallPipeline.Infrastructure.Crm;

public sealed record CrmRecord(string Id, string CallId, DateTimeOffset? SlotStart);

// The CRM is slow, rate-limited and sometimes drops a response after it has written. Every write carries an
// Idempotency-Key derived from the request itself: the same request replays, a different one is new.
public sealed class CrmClient(HttpClient http)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    public async Task<List<Slot>> GetFreeSlotsAsync(CancellationToken ct)
    {
        using var response = await http.GetAsync("slots", ct);
        await EnsureAsync(response, ct, HttpStatusCode.OK);
        var calendar = await response.Content.ReadFromJsonAsync<Calendar>(Json, ct)
            ?? throw new InvalidDataException("CRM returned no calendar");
        return calendar.Slots.Where(s => s.Available).Select(s => new Slot(s.Start, s.End)).ToList();
    }

    public Task<CrmRecord?> FindBookingAsync(string callId, CancellationToken ct) => FindAsync("bookings", callId, ct);

    public Task<CrmRecord?> FindComplaintAsync(string callId, CancellationToken ct) => FindAsync("complaints", callId, ct);

    // Null when the slot was taken after we read the calendar (409).
    public async Task<CrmRecord?> BookAsync(string callId, Slot slot, DateTimeOffset requestedStart, string note, CancellationToken ct)
    {
        using var response = await PostAsync("bookings", new
        {
            call_id = callId, slot_start = Format(slot.Start), requested_start = Format(requestedStart), note,
        }, ct);
        await EnsureAsync(response, ct, HttpStatusCode.Created, HttpStatusCode.Conflict);
        return response.StatusCode == HttpStatusCode.Conflict ? null : await ReadAsync(response, ct);
    }

    public async Task<CrmRecord> FileComplaintAsync(string callId, string summary, CancellationToken ct)
    {
        using var response = await PostAsync("complaints", new { call_id = callId, summary }, ct);
        await EnsureAsync(response, ct, HttpStatusCode.Created);
        return await ReadAsync(response, ct);
    }

    private async Task<CrmRecord?> FindAsync(string collection, string callId, CancellationToken ct)
    {
        using var response = await http.GetAsync(collection, ct);
        await EnsureAsync(response, ct, HttpStatusCode.OK);
        var stored = await response.Content.ReadFromJsonAsync<Dictionary<string, List<CrmRecord>>>(Json, ct);
        return stored?.GetValueOrDefault(collection)?.FirstOrDefault(r => r.CallId == callId);
    }

    private Task<HttpResponseMessage> PostAsync(string path, object body, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(body);
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        request.Headers.Add("Idempotency-Key", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path + json)))[..32]);
        return http.SendAsync(request, ct);
    }

    private static async Task<CrmRecord> ReadAsync(HttpResponseMessage response, CancellationToken ct) =>
        await response.Content.ReadFromJsonAsync<CrmRecord>(Json, ct)
        ?? throw new InvalidDataException("CRM response has no record");

    private static async Task EnsureAsync(HttpResponseMessage response, CancellationToken ct, params HttpStatusCode[] expected)
    {
        if (expected.Contains(response.StatusCode))
            return;
        var body = await response.Content.ReadAsStringAsync(ct);
        var message = $"CRM returned {(int)response.StatusCode} for {response.RequestMessage?.RequestUri?.AbsolutePath}: {body[..Math.Min(body.Length, 200)]}";
        throw response.StatusCode switch
        {
            HttpStatusCode.TooManyRequests => new RateLimitedException(message, response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(1)),
            HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity => new PermanentStepException(message),
            _ => new HttpRequestException(message, null, response.StatusCode),
        };
    }

    // The CRM compares slot strings exactly, in its own format: "2026-11-03T15:00:00+03:00".
    private static string Format(DateTimeOffset time) =>
        TimeZoneInfo.ConvertTime(time, RequestedTime.Istanbul).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    private sealed record Calendar(List<CalendarSlot> Slots);
    private sealed record CalendarSlot(DateTimeOffset Start, DateTimeOffset End, bool Available);
}
