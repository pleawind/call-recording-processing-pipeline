using System.Net;
using System.Text;
using System.Text.Json;
using CallPipeline.Core;
using CallPipeline.Infrastructure.Extraction;

namespace CallPipeline.Tests;

public sealed class GroqCallAnalyzerTests
{
    private static readonly DateTimeOffset Call = new(2026, 11, 3, 14, 0, 0, TimeSpan.FromHours(3));

    [Fact]
    public async Task Reads_the_meeting_and_the_complaint_and_sends_the_key()
    {
        var handler = new StubHandler(HttpStatusCode.OK, Completion("""
            {"meeting": {"requested": true, "text": "yarın saat 3", "start": "2026-11-04T15:00", "end": null},
             "complaint": {"present": true, "summary": "Invoice charged twice."}}
            """));

        var facts = await Analyzer(handler).AnalyzeAsync("metin", Call, CancellationToken.None);

        Assert.Equal("yarın saat 3", facts.Meeting!.Text);
        Assert.Equal(new DateTimeOffset(2026, 11, 4, 15, 0, 0, TimeSpan.FromHours(3)), facts.Meeting.Start);
        Assert.Null(facts.Meeting.End);
        Assert.Equal("Invoice charged twice.", facts.ComplaintSummary);
        Assert.Equal("Bearer test-key", handler.Sent!.Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task A_call_with_nothing_to_do_gives_no_meeting_and_no_complaint()
    {
        var handler = new StubHandler(HttpStatusCode.OK, Completion("""
            {"meeting": {"requested": false, "text": null, "start": null, "end": null},
             "complaint": {"present": false, "summary": null}}
            """));

        var facts = await Analyzer(handler).AnalyzeAsync("metin", Call, CancellationToken.None);

        Assert.Null(facts.Meeting);
        Assert.Null(facts.ComplaintSummary);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, true)]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    [InlineData(HttpStatusCode.TooManyRequests, false)]
    [InlineData(HttpStatusCode.InternalServerError, false)]
    public async Task Only_rejected_requests_are_permanent_errors(HttpStatusCode status, bool permanent)
    {
        var ex = await Assert.ThrowsAnyAsync<Exception>(() =>
            Analyzer(new StubHandler(status, """{"error":"x"}""")).AnalyzeAsync("metin", Call, CancellationToken.None));

        Assert.Equal(permanent, ex is PermanentStepException);
    }

    [Fact]
    public async Task A_missing_key_fails_without_calling_the_api()
    {
        var handler = new StubHandler(HttpStatusCode.OK, "{}");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Analyzer(handler, apiKey: null).AnalyzeAsync("metin", Call, CancellationToken.None));
        Assert.Null(handler.Sent);
    }

    private static GroqCallAnalyzer Analyzer(StubHandler handler, string? apiKey = "test-key") =>
        new(new HttpClient(handler) { BaseAddress = new Uri("https://api.groq.com/") }, apiKey, "test-model");

    private static string Completion(string answer) =>
        JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = answer } } } });

    private sealed class StubHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public HttpRequestMessage? Sent { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Sent = request;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}
