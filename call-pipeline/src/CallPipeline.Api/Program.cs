using System.Text.Json;
using Dapper;
using CallPipeline.Infrastructure;
using Microsoft.OpenApi;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

// The same callpipeline_app role as the worker, so RLS applies to every query the API makes.
builder.Services.AddSingleton(sp => NpgsqlDataSource.Create(sp.GetRequiredService<IConfiguration>()["CALLPIPELINE_DB"]
    ?? throw new InvalidOperationException("Set CALLPIPELINE_DB to the callpipeline_app connection string.")));
builder.Services.AddSingleton<Database>();

// Swagger's Authorize button sends this header, so the tenant endpoints can be tried from the browser.
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.AddSecurityDefinition("ApiKey", new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.ApiKey,
        In = ParameterLocation.Header,
        Name = "X-Api-Key",
    });
    options.AddSecurityRequirement(document => new OpenApiSecurityRequirement
    {
        [new OpenApiSecuritySchemeReference("ApiKey", document)] = [],
    });
});

var app = builder.Build();

app.UseSwagger();
app.UseSwaggerUI();

app.MapGet("/health", () => Results.Ok());

// A caller acts as exactly one tenant: the one its X-Api-Key belongs to. The queries below have no tenant
// filter on purpose; row-level security limits them to that tenant.
var api = app.MapGroup(string.Empty).AddEndpointFilter(async (context, next) =>
{
    var http = context.HttpContext;
    var key = http.Request.Headers["X-Api-Key"].ToString();
    var tenantId = string.IsNullOrEmpty(key)
        ? null
        : await ApiKeys.FindTenantAsync(http.RequestServices.GetRequiredService<NpgsqlDataSource>(), key, http.RequestAborted);
    if (tenantId is null)
        return Results.Unauthorized();
    http.Items["tenant"] = tenantId;
    return await next(context);
});

api.MapGet("/recordings", (HttpContext http, Database db) =>
    db.InTenantAsync(TenantOf(http), (c, tx) => c.QueryAsync<RecordingView>("""
        SELECT id, status, step, attempts, last_error AS LastError, duplicate_of AS DuplicateOf,
               recorded_at AS RecordedAt, updated_at AS UpdatedAt
        FROM recordings ORDER BY id
        """, transaction: tx), http.RequestAborted));

api.MapGet("/recordings/{id}/transcript", async (string id, HttpContext http, Database db) =>
{
    var row = await db.InTenantAsync(TenantOf(http), (c, tx) => c.QuerySingleOrDefaultAsync<TranscriptRow>("""
        SELECT masked_text AS MaskedText, pii_counts::text AS PiiCounts
        FROM transcripts WHERE recording_id = @id AND masked_text IS NOT NULL
        """, new { id }, tx), http.RequestAborted);
    // Another tenant's recording and one that does not exist get the same answer.
    if (row is null)
        return Results.NotFound();

    return Results.Ok(new
    {
        RecordingId = id,
        row.MaskedText,
        PiiCounts = row.PiiCounts is null ? null : JsonSerializer.Deserialize<Dictionary<string, int>>(row.PiiCounts),
    });
});

api.MapGet("/meetings", (HttpContext http, Database db) =>
    db.InTenantAsync(TenantOf(http), (c, tx) => c.QueryAsync<MeetingView>("""
        SELECT recording_id AS RecordingId, status, requested_text AS RequestedText,
               requested_start AS RequestedStart, requested_end AS RequestedEnd,
               booked_slot_start AS BookedSlotStart, crm_booking_id AS CrmBookingId
        FROM meetings ORDER BY recording_id
        """, transaction: tx), http.RequestAborted));

api.MapGet("/complaints", (HttpContext http, Database db) =>
    db.InTenantAsync(TenantOf(http), (c, tx) => c.QueryAsync<ComplaintView>("""
        SELECT recording_id AS RecordingId, status, summary, crm_complaint_id AS CrmComplaintId
        FROM complaints ORDER BY recording_id
        """, transaction: tx), http.RequestAborted));

await app.RunAsync();

static string TenantOf(HttpContext http) => (string)http.Items["tenant"]!;

// Times are UTC.
internal sealed record RecordingView(string Id, string Status, string Step, int Attempts, string? LastError,
    string? DuplicateOf, DateTime RecordedAt, DateTime UpdatedAt);
internal sealed record TranscriptRow(string MaskedText, string? PiiCounts);
internal sealed record MeetingView(string RecordingId, string Status, string RequestedText, DateTime? RequestedStart,
    DateTime? RequestedEnd, DateTime? BookedSlotStart, string? CrmBookingId);
internal sealed record ComplaintView(string RecordingId, string Status, string Summary, string? CrmComplaintId);

public partial class Program;