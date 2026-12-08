using Npgsql;

namespace CallPipeline.Infrastructure.Queue;

// Stores a step's result inside the transaction that also advances the recording.
public delegate Task SaveResult(NpgsqlConnection connection, NpgsqlTransaction transaction);

public interface IStepHandler
{
    string Step { get; }

    // Does the slow external work outside any transaction and returns how to store the result.
    Task<SaveResult> RunAsync(ClaimedRecording recording, CancellationToken ct);
}
