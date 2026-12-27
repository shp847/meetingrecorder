using System.Diagnostics;

namespace MeetingRecorder.Core.Services;

/// <summary>Coordinates cooperative app and worker edits for one manifest.</summary>
internal static class MeetingArtifactMutationLock
{
    internal static FileStream? TryAcquire(string manifestPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestPath);
        var lockPath = Path.GetFullPath(manifestPath) + ".artifact-lock";
        try { return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
    }

    internal static async Task<FileStream> AcquireAsync(string manifestPath, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestPath);
        var lockPath = Path.GetFullPath(manifestPath) + ".artifact-lock";
        var timer = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // Keep the empty lock file after release: deleting it could let
                // another process acquire a different file at the same path.
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (timer.Elapsed < TimeSpan.FromSeconds(5))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    internal static async Task<FileStream?> AcquireIfExistingAsync(string? manifestPath, CancellationToken cancellationToken) =>
        !string.IsNullOrWhiteSpace(manifestPath) && File.Exists(manifestPath)
            ? await AcquireAsync(manifestPath, cancellationToken).ConfigureAwait(false)
            : null;
}
