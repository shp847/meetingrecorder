namespace MeetingRecorder.Core.Services;

internal interface ICloudHydrationSettlementLease : IDisposable
{
    ImportedCloudHydrationIntent.Observation Observe();
}

// Holds the same no-recall placeholder handle through the final allocation
// check and marker retirement. It never opens or reads the audio data stream.
internal sealed class CloudHydrationSettlementLease : ICloudHydrationSettlementLease
{
    private readonly CloudOfflineSourceLease _source;
    private readonly ImportedCloudHydrationIntent.Record _record;
    private bool _disposed;
    private CloudHydrationSettlementLease(CloudOfflineSourceLease source, ImportedCloudHydrationIntent.Record record)
    { _source = source; _record = record; }

    internal static CloudHydrationSettlementLease? Open(ImportedCloudHydrationIntent.Record record)
    {
        CloudOfflineSourceLease? source = null;
        try
        {
            source = CloudOfflineSourceLease.Open(record.SourcePath);
            if (!Matches(source, record)) return null;
            var result = new CloudHydrationSettlementLease(source, record);
            source = null;
            return result;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException or System.Security.SecurityException)
        { return null; }
        finally { source?.Dispose(); }
    }

    public ImportedCloudHydrationIntent.Observation Observe()
    {
        var unavailable = new ImportedCloudHydrationIntent.Observation(false, false, false, false, -1);
        try
        {
            if (_disposed || !Matches(_source, _record)) return unavailable;
            var before = _source.CurrentPinState();
            if (before is not (CloudOfflineSourceLease.PinState.Pinned or CloudOfflineSourceLease.PinState.Unpinned) ||
                !_source.TryGetAllocatedBytes(out var allocated) || _source.CurrentPinState() != before || !Matches(_source, _record)) return unavailable;
            return new ImportedCloudHydrationIntent.Observation(true, true, before == CloudOfflineSourceLease.PinState.Pinned,
                before == CloudOfflineSourceLease.PinState.Unpinned, allocated);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException or System.Security.SecurityException)
        { return unavailable; }
    }

    private static bool Matches(CloudOfflineSourceLease source, ImportedCloudHydrationIntent.Record record) =>
        string.Equals(source.Identity, record.SourceIdentity, StringComparison.OrdinalIgnoreCase) &&
        ((ICloudEvidenceGuard)source).Length == record.SourceLength && source.LastWriteUtcTicks == record.SourceLastWriteUtcTicks && source.IsStillSynced();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _source.Dispose();
    }
}
