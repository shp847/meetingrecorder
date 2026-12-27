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
