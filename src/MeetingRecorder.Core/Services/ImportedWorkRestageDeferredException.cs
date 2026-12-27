namespace MeetingRecorder.Core.Services;

/// <summary>Restoring an imported work copy requires conditions that may improve later.</summary>
public sealed class ImportedWorkRestageDeferredException() : IOException(
    "Imported audio recovery is waiting for available disk space, a synced source, or an unmetered connection.")
{
    public const int WorkerExitCode = 75;
}
