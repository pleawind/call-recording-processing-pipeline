namespace CallPipeline.Core;

// Thrown when retrying cannot help (bad input, missing file): the recording fails right away.
public sealed class PermanentStepException(string message) : Exception(message);
