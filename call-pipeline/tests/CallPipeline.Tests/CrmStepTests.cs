using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Dapper;
using CallPipeline.Core;
using CallPipeline.Infrastructure;
using CallPipeline.Infrastructure.Crm;
using CallPipeline.Infrastructure.Queue;
using CallPipeline.Infrastructure.Steps;

namespace CallPipeline.Tests;

public sealed class CrmStepTests : IAsyncLifetime
{
    private const string Ten = "2026-11-02T10:00:00+03:00", Eleven = "2026-11-02T11:00:00+03:00";

    private readonly PostgresFixture _pg = new();
    private readonly FakeCrm _crm = new();
    private Database _db = null!;

    public async Task InitializeAsync()
    {
        await _pg.InitializeAsync();
        _db = new Database(_pg.AppDataSource);
        await _db.InTenantAsync("callpipeline", async (c, tx) =>
        {
            await c.ExecuteAsync("INSERT INTO tenants (id, name) VALUES ('callpipeline', 'CallPipeline')", transaction: tx);
            await c.ExecuteAsync("""
                INSERT INTO recordings (tenant_id, id, file_path, language, recorded_at, step)
                VALUES ('callpipeline', 'rec_001', 'x.wav', 'tr', '2026-10-30 11:00+03', 'crm')
                """, transaction: tx);
        });
    }

    public Task DisposeAsync() => _pg.DisposeAsync();

    [Fact]
    public async Task Books_the_requested_slot_and_files_the_complaint()
    {
        await Meeting(Ten, end: null);
        await Complaint("Invoice charged twice.");

        await Run();

        Assert.Equal(("booked", Ten), await MeetingState());
        Assert.Equal("sent", await ComplaintState());
        Assert.Equal("callpipeline/rec_001", Assert.Single(_crm.Bookings).CallId);
    }

    [Fact]
    public async Task A_lost_response_does_not_create_a_second_booking()
    {
        await Meeting(Ten, end: null);
        _crm.LoseNextResponse = true;

        await Assert.ThrowsAsync<HttpRequestException>(Run);
        await Run();

        Assert.Single(_crm.Bookings);
        Assert.Equal(("booked", Ten), await MeetingState());
    }

    [Fact]
    public async Task A_lost_response_does_not_create_a_second_complaint()
    {
        await Complaint("Invoice charged twice.");
        _crm.LoseNextResponse = true;

        await Assert.ThrowsAsync<HttpRequestException>(Run);
        await Run();

        Assert.Single(_crm.Complaints);
        Assert.Equal("sent", await ComplaintState());
    }

    [Fact]
    public async Task A_slot_taken_after_reading_the_calendar_moves_to_the_next_one()
    {
        await Meeting(Ten, end: null);
        _crm.TakenAfterRead.Add(Ten);

        await Run();

        Assert.Equal(("booked", Eleven), await MeetingState());
    }

    [Fact]
    public async Task No_free_slot_in_the_window_needs_a_follow_up()
    {
        await Meeting(Ten, end: Eleven);
        _crm.TakenAfterRead.Add(Ten);

        await Run();

        Assert.Equal(("needs_follow_up", null), await MeetingState());
        Assert.Empty(_crm.Bookings);
    }

    [Fact]
    public async Task Rows_already_sent_are_not_sent_again()
    {
        await Meeting(Ten, end: null);
        await Run();
        await Run();

        Assert.Single(_crm.Bookings);
    }

    private async Task Run()
    {
        var step = new CrmStep(_db, new CrmClient(new HttpClient(_crm) { BaseAddress = new Uri("http://crm/") }));
        var save = await step.RunAsync(new ClaimedRecording("callpipeline", "rec_001", Pipeline.Crm, 1), CancellationToken.None);
        await _db.InTenantAsync("callpipeline", (c, tx) => save(c, tx));
    }

    private Task Meeting(string start, string? end) => _db.InTenantAsync("callpipeline", (c, tx) => c.ExecuteAsync("""
        INSERT INTO meetings (tenant_id, recording_id, requested_text, requested_start, requested_end)
        VALUES ('callpipeline', 'rec_001', 'text', @start::timestamptz, @end::timestamptz)
        """, new { start, end }, tx));

    private Task Complaint(string summary) => _db.InTenantAsync("callpipeline", (c, tx) => c.ExecuteAsync(
        "INSERT INTO complaints (tenant_id, recording_id, summary) VALUES ('callpipeline', 'rec_001', @summary)", new { summary }, tx));

    private async Task<(string Status, string? Slot)> MeetingState()
    {
        var (status, slot) = await _db.InTenantAsync("callpipeline", (c, tx) =>
            c.QuerySingleAsync<(string, DateTime?)>("SELECT status, booked_slot_start FROM meetings", transaction: tx));
        return (status, slot is { } utc ? Format(new DateTimeOffset(utc)) : null);
    }

    private Task<string> ComplaintState() =>
        _db.InTenantAsync("callpipeline", (c, tx) => c.QuerySingleAsync<string>("SELECT status FROM complaints", transaction: tx));

    private static string Format(DateTimeOffset time) =>
        time.ToOffset(TimeSpan.FromHours(3)).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    // Follows the mock's rules: idempotency keys (409 included), taken slots, and a response lost after the write.
    private sealed class FakeCrm : HttpMessageHandler
    {
        private static readonly string[] Starts = [Ten, Eleven, "2026-11-02T12:00:00+03:00"];
        private readonly Dictionary<string, (HttpStatusCode Status, string Body)> _seen = [];

        public List<(string Id, string CallId, string Slot)> Bookings { get; } = [];
        public List<(string Id, string CallId)> Complaints { get; } = [];
        public HashSet<string> TakenAfterRead { get; } = [];
        public bool LoseNextResponse { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get)
                return Respond(HttpStatusCode.OK, path switch
                {
                    "/slots" => JsonSerializer.Serialize(new
                    {
                        slots = Starts.Select(s => new
                        {
                            start = s, end = Format(DateTimeOffset.Parse(s).AddHours(1)), available = Bookings.All(b => b.Slot != s),
                        }),
                    }),
                    "/bookings" => JsonSerializer.Serialize(new { bookings = Bookings.Select(b => new { id = b.Id, call_id = b.CallId, slot_start = b.Slot }) }),
                    _ => JsonSerializer.Serialize(new { complaints = Complaints.Select(c => new { id = c.Id, call_id = c.CallId }) }),
                });

            var key = request.Headers.GetValues("Idempotency-Key").Single();
            if (_seen.TryGetValue(key, out var replay))
                return Respond(replay.Status, replay.Body);

            var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement;
            var callId = body.GetProperty("call_id").GetString()!;
            (HttpStatusCode Status, string Body) result;
            if (path == "/bookings")
            {
                var slot = body.GetProperty("slot_start").GetString()!;
                if (TakenAfterRead.Contains(slot) || Bookings.Any(b => b.Slot == slot))
                    result = (HttpStatusCode.Conflict, """{"error":"slot_taken"}""");
                else
                {
                    var id = $"bk_{Bookings.Count + 1}";
                    Bookings.Add((id, callId, slot));
                    result = (HttpStatusCode.Created, JsonSerializer.Serialize(new { id, call_id = callId, slot_start = slot }));
                }
            }
            else
            {
                var id = $"cp_{Complaints.Count + 1}";
                Complaints.Add((id, callId));
                result = (HttpStatusCode.Created, JsonSerializer.Serialize(new { id, call_id = callId }));
            }

            _seen[key] = result;
            if (LoseNextResponse && result.Status == HttpStatusCode.Created)
            {
                LoseNextResponse = false;
                throw new HttpRequestException("connection closed before the response");
            }
            return Respond(result.Status, result.Body);
        }

        private static HttpResponseMessage Respond(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
