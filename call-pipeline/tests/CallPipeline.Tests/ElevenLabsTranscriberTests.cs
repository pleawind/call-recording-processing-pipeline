using System.Net;
using System.Text;
using CallPipeline.Core;
using CallPipeline.Infrastructure.Stt;

namespace CallPipeline.Tests;

public sealed class ElevenLabsTranscriberTests
{
    [Fact]
    public async Task Returns_the_text_and_sends_the_key_header()
    {
        HttpRequestMessage? sent = null;
        var stt = new ElevenLabsTranscriber(Client(HttpStatusCode.OK, """{"language_code":"tur","text":"Merhaba"}""", r => sent = r), "test-key");

        var text = await stt.TranscribeAsync(new MemoryStream([1, 2, 3]), "a.wav", "tr", CancellationToken.None);

        Assert.Equal("Merhaba", text);
        Assert.Equal("test-key", sent!.Headers.GetValues("xi-api-key").Single());
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, true)]
    [InlineData(HttpStatusCode.UnprocessableEntity, true)]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    [InlineData(HttpStatusCode.TooManyRequests, false)]
    [InlineData(HttpStatusCode.InternalServerError, false)]
    public async Task Only_rejected_requests_are_permanent_errors(HttpStatusCode status, bool permanent)
    {
        var stt = new ElevenLabsTranscriber(Client(status, """{"detail":"error"}"""), "test-key");

        var ex = await Assert.ThrowsAnyAsync<Exception>(() =>
            stt.TranscribeAsync(new MemoryStream([1]), "a.wav", "tr", CancellationToken.None));

        Assert.Equal(permanent, ex is PermanentStepException);
    }

    [Fact]
    public async Task A_missing_key_fails_without_calling_the_api()
    {
        var called = false;
        var stt = new ElevenLabsTranscriber(Client(HttpStatusCode.OK, "{}", _ => called = true), apiKey: null);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            stt.TranscribeAsync(new MemoryStream([1]), "a.wav", "tr", CancellationToken.None));
        Assert.False(called);
    }

    private static HttpClient Client(HttpStatusCode status, string body, Action<HttpRequestMessage>? onSend = null) =>
        new(new StubHandler(status, body, onSend)) { BaseAddress = new Uri("https://stt.test/") };

    private sealed class StubHandler(HttpStatusCode status, string body, Action<HttpRequestMessage>? onSend)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            onSend?.Invoke(request);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }
}
