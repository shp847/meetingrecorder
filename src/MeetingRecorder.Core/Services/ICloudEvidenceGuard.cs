namespace MeetingRecorder.Core.Services;

internal interface ICloudEvidenceGuard : IDisposable
{
    string Identity { get; }
    long Length { get; }
    bool WasUnpinned { get; }
    bool IsStillSynced();
}

internal interface ICloudComparisonLease : IAsyncDisposable
{
    bool IsStillValid();
}

// Metadata-only guard for an initially cloud-only source. No method opens its
// audio stream; callers must commit recovery evidence before doing so.
internal interface ICloudHydrationSource : ICloudEvidenceGuard
{
    long LastWriteUtcTicks { get; }
    bool IsCurrentlyUnpinned { get; }
    bool IsCurrentlyUnpinnedOrUnspecified { get; }
    bool TryGetAllocatedBytes(out long bytes);
}
