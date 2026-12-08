using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using CallPipeline.Core;

namespace CallPipeline.Infrastructure.Stt;

public sealed class ElevenLabsTranscriber(HttpClient http, string? apiKey) : ISpeechToText
{
    public string Provider => "elevenlabs/scribe_v1";

    public async Task<string> TranscribeAsync(Stream audio, string fileName, string language, CancellationToken ct)
    {
        // Not fatal at startup: recordings fail visibly with this reason and can be reprocessed later.
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("ELEVENLABS_API_KEY is not set");

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("scribe_v1"), "model_id");
        form.Add(new StringContent(language), "language_code");
        form.Add(new StringContent("false"), "tag_audio_events");
        var file = new StreamContent(audio);
        file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(file, "file", fileName);

        using var request = new HttpRequestMessage(HttpMethod.Post, "v1/speech-to-text") { Content = form };
        request.Headers.Add("xi-api-key", apiKey);
        using var response = await http.SendAsync(request, ct);

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            var message = $"ElevenLabs returned {(int)response.StatusCode}: {body[..Math.Min(body.Length, 200)]}";
            // 400/422: the request itself is wrong (e.g. unreadable audio), so retrying cannot help.
            throw response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity
                ? new PermanentStepException(message)
                : new HttpRequestException(message, null, response.StatusCode);
        }

        var result = await response.Content.ReadFromJsonAsync<SpeechToTextResponse>(ct);
        return result?.Text ?? throw new InvalidDataException("ElevenLabs response has no text");
    }

    private sealed record SpeechToTextResponse(string Text);
}
