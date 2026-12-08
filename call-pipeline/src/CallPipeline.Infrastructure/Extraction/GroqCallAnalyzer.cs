using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using CallPipeline.Core;
using CallPipeline.Core.Extraction;

namespace CallPipeline.Infrastructure.Extraction;

// Asks an LLM only what the caller wanted. Whether a slot is free is decided later, in code.
public sealed class GroqCallAnalyzer(HttpClient http, string? apiKey, string model) : ICallAnalyzer
{
    private const string Instructions = """
        You read Turkish phone calls between a company and a customer and answer in JSON.
        Personal data is already replaced by tags such as [NAME]; keep them as they are.

        Answer exactly in this shape:
        {"meeting": {"requested": bool, "text": string|null, "start": string|null, "end": string|null},
         "complaint": {"present": bool, "summary": string|null}}

        meeting: the customer asks for, or agrees to, a meeting, demo, visit or appointment with the company's team.
        - text: the customer's own words for the time, quoted from the transcript (e.g. "yarın öğleden sonra").
        - start/end: local Istanbul wall-clock times as "yyyy-MM-ddTHH:mm", resolved from the call time given.
          An exact time ("yarın saat 3") gives start only and end null; in a business call "saat 3" means 15:00.
          A weekday name means the next such day after the call date.
          A part of a day or a period gives both: morning 09:00-12:00, afternoon (öğleden sonra) 12:00-18:00,
          a whole day 09:00-18:00, next week Monday 09:00 to Friday 18:00.
          The day and the hour may come in different turns ("yarın" ... "saat 18:00"): combine them, using the last time the customer agreed to.
          If the customer named a day and an hour anywhere in the call, start must be set, even if the agent keeps asking for the day again.
          If no time can be worked out, start and end are null.
        - Do not judge whether the time is free; only report what was asked.
        - Asking only to be called back about a complaint is not a meeting.
        complaint: the customer complains about a product, service, invoice or staff.
        - summary: one short English sentence with the problem and what the customer wants. No personal data.
        When there is no meeting request or no complaint, set requested/present to false and the other fields to null.
        """;

    public async Task<CallFacts> AnalyzeAsync(string maskedText, DateTimeOffset callTime, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("GROQ_API_KEY is not set");

        var body = new
        {
            model,
            temperature = 0,
            response_format = new { type = "json_object" },
            messages = new[]
            {
                new { role = "system", content = Instructions },
                new { role = "user", content = $"Call time (Europe/Istanbul): {RequestedTime.Local(callTime)}\n\nTranscript:\n{maskedText}" },
            },
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, "openai/v1/chat/completions") { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        using var response = await http.SendAsync(request, ct);

        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadAsStringAsync(ct);
            var message = $"Groq returned {(int)response.StatusCode}: {error[..Math.Min(error.Length, 200)]}";
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                throw new RateLimitedException(message, response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(30));
            throw response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity
                ? new PermanentStepException(message)
                : new HttpRequestException(message, null, response.StatusCode);
        }

        var completion = await response.Content.ReadFromJsonAsync<Completion>(ct);
        var content = completion?.Choices.FirstOrDefault()?.Message.Content
            ?? throw new InvalidDataException("Groq response has no content");
        // Invalid JSON throws JsonException, which is retried: the next answer may be valid.
        var answer = JsonSerializer.Deserialize<Answer>(content, JsonSerializerOptions.Web)
            ?? throw new InvalidDataException("Groq answer is empty");
        return ToFacts(answer, callTime);
    }

    private static CallFacts ToFacts(Answer answer, DateTimeOffset callTime)
    {
        MeetingRequest? meeting = null;
        if (answer.Meeting is { Requested: true } m)
        {
            var (start, end) = RequestedTime.Resolve(m.Start, m.End, callTime);
            meeting = new MeetingRequest(string.IsNullOrWhiteSpace(m.Text) ? "(no time mentioned)" : m.Text, start, end);
        }
        string? complaint = null;
        if (answer.Complaint is { Present: true } c)
            complaint = string.IsNullOrWhiteSpace(c.Summary) ? "(no summary)" : c.Summary;
        return new CallFacts(meeting, complaint);
    }

    private sealed record Answer(MeetingAnswer? Meeting, ComplaintAnswer? Complaint);
    private sealed record MeetingAnswer(bool Requested, string? Text, string? Start, string? End);
    private sealed record ComplaintAnswer(bool Present, string? Summary);
    private sealed record Completion(List<Choice> Choices);
    private sealed record Choice(Message Message);
    private sealed record Message(string? Content);
}
