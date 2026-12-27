namespace MeetingRecorder.Core.Services;

/// <summary>Retained import evidence needs review before processing may proceed.</summary>
public sealed class ImportedWorkRestageReviewException() : InvalidOperationException(
    "Imported audio recovery needs review. Existing files were preserved.")
{
    public const int WorkerExitCode = 76;
}
