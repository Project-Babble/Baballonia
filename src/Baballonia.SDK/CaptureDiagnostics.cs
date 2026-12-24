namespace Baballonia.SDK;

public enum CaptureConnectionState
{
    Stopped,
    Connecting,
    Streaming,
    Reconnecting,
    Faulted
}

public sealed record CaptureDiagnostics(
    string Source,
    CaptureConnectionState State,
    bool IsReady,
    long FramesReceived,
    DateTimeOffset? LastFrameReceivedUtc,
    int ConsecutiveFailures,
    int ReconnectAttempts,
    long DecodeErrors,
    string? LastFailureReason,
    DateTimeOffset? LastFailureUtc,
    TimeSpan? NextRetryDelay);
