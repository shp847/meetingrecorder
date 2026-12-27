using System.Net.NetworkInformation;

namespace MeetingRecorder.Core.Services;

// Hashes current cloud bytes while their source identity is locked. A caller
// must separately validate receipt, transcript, hold, staged audio and worker
// state before any deletion.
internal sealed class DirectCloudAudioLease : ICloudComparisonLease
{
    private const long ReserveBytes = TranscriptFirstRetention.PressureEvictionBytes;
    private readonly ICloudEvidenceGuard _source;
    private readonly FileStream _content;
    private bool _disposed;

    private DirectCloudAudioLease(ICloudEvidenceGuard source, FileStream content)
    { _source = source; _content = content; }

    public bool IsStillValid() => !_disposed && _source.IsStillSynced();

    internal static Task<DirectCloudAudioLease?> AcquireAsync(string source, string expectedHash,
        Action checkAdmission, CancellationToken token, Func<string, CancellationToken, Task<bool>>? preserveUnpinIntent = null)
    {
        var drive = Path.GetPathRoot(source);
        if (string.IsNullOrWhiteSpace(drive)) return Task.FromResult<DirectCloudAudioLease?>(null);
        return AcquireCoreAsync(() => CloudOfflineSourceLease.Open(source),
            () => new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024, true),
            CloudRecoveryEnvironment.IsConfirmedUnmetered, () => new DriveInfo(drive).AvailableFreeSpace,
            expectedHash, checkAdmission, token, preserveUnpinIntent);
    }

    internal static async Task<DirectCloudAudioLease?> AcquireCoreAsync(Func<ICloudEvidenceGuard> openSource,
        Func<FileStream> openContent, Func<bool> unmetered, Func<long> freeBytes,
        string expectedHash, Action checkAdmission, CancellationToken token,
        Func<string, CancellationToken, Task<bool>>? preserveUnpinIntent = null)
    {
        if (expectedHash is not { Length: 64 } || !expectedHash.All(Uri.IsHexDigit)) return null;
        ICloudEvidenceGuard? source = null;
        FileStream? content = null;
        using var networkGuard = CancellationTokenSource.CreateLinkedTokenSource(token);
        void NetworkChanged()
        {
            try { if (!unmetered()) networkGuard.Cancel(); }
            catch (ObjectDisposedException) { }
            catch { try { networkGuard.Cancel(); } catch (ObjectDisposedException) { } }
        }
        NetworkAddressChangedEventHandler address = (_, _) => NetworkChanged();
        NetworkAvailabilityChangedEventHandler availability = (_, _) => NetworkChanged();
        NetworkChange.NetworkAddressChanged += address;
        NetworkChange.NetworkAvailabilityChanged += availability;
        try
        {
            token.ThrowIfCancellationRequested();
            checkAdmission();
            source = openSource();
            if (!source.IsStillSynced() || source.Length <= 0 || source.Length > CloudRecoveryCopyCache.MaximumFileBytes ||
                !unmetered() || freeBytes() < ReserveBytes + source.Length) return null;
            if (source.WasUnpinned && (preserveUnpinIntent is null ||
                !await preserveUnpinIntent(source.Identity, token))) return null;
            content = openContent();
            if (content.Length != source.Length ||
                !OneDriveAudioRetention.TryGetFileIdentity(content.SafeFileHandle, out var identity) || identity != source.Identity)
                return null;
            void Check()
            {
                networkGuard.Token.ThrowIfCancellationRequested();
                checkAdmission();
                if (!unmetered() || freeBytes() < ReserveBytes || !source.IsStillSynced())
                    throw new IOException("Cloud comparison paused.");
            }
            if (!string.Equals(await IdleRetentionHash.ComputeAsync(content, Check, networkGuard.Token), expectedHash,
                    StringComparison.OrdinalIgnoreCase)) return null;
            Check();
            var result = new DirectCloudAudioLease(source, content);
            source = null; content = null;
            return result;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return null; }
        finally
        {
            NetworkChange.NetworkAddressChanged -= address;
            NetworkChange.NetworkAvailabilityChanged -= availability;
            if (content is not null) await content.DisposeAsync();
            source?.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try { await _content.DisposeAsync(); }
        finally { _source.Dispose(); }
    }
}
