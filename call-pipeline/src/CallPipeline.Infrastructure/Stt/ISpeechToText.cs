namespace CallPipeline.Infrastructure.Stt;

public interface ISpeechToText
{
    string Provider { get; }

    Task<string> TranscribeAsync(Stream audio, string fileName, string language, CancellationToken ct);
}
