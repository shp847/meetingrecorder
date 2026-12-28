namespace MeetingRecorder.Core.Services;

// Creates one generation-scoped part with a durable identity receipt before
// writing bytes. It never adopts or replaces an existing part or receipt.
// The caller must own the session worker and hold the original capture inputs.
internal sealed class CaptureOwnedPartWrite : IDisposable
{
    private readonly CloudProtectedDirectoryChain _parents;
    private readonly FileStream _part;
    private readonly FileStream _receipt;
    private readonly string _destination;
    private readonly string _identity;
    private readonly string _receiptIdentity;
    private readonly bool _retainReceipt;
    private bool _committed;
    private bool _disposed;

    private CaptureOwnedPartWrite(CloudProtectedDirectoryChain parents, FileStream part, FileStream receipt,
        string destination, string identity, string receiptIdentity, bool retainReceipt)
    { _parents = parents; _part = part; _receipt = receipt; _destination = destination; _identity = identity; _receiptIdentity = receiptIdentity; _retainReceipt = retainReceipt; }

    internal Stream Content => !_disposed && !_committed ? _part : throw new ObjectDisposedException(nameof(CaptureOwnedPartWrite));
    internal string Identity => _identity;

    internal static CaptureOwnedPartWrite Create(string sessionRoot, string partsRoot, Guid generation, string sessionId,
        int index, string inputRevision, Action checkAdmission, CancellationToken token, Action<string>? checkpoint = null, bool retainReceipt = false)
    {
        ArgumentNullException.ThrowIfNull(checkAdmission);
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(sessionRoot) || !Path.IsPathFullyQualified(partsRoot))
            throw new IOException("Capture staging location is unavailable.");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sessionRoot));
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(partsRoot));
        var processing = Path.Combine(root, "processing");
        if (!MeetingRecoverySourceInspector.InputsWithinRoots([directory], [processing]))
            throw new IOException("Capture staging location is outside its work folder.");
        var finalName = $"part-{index:D4}.wav";
        var tempName = finalName + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var destination = Path.Combine(directory, finalName);
        var temporary = Path.Combine(directory, tempName);
        var ownerPath = temporary + ".owner";
        var ownerTemp = ownerPath + ".tmp";
        CloudProtectedDirectoryChain? parents = null;
        FileStream? part = null, receipt = null;
        try
        {
            checkAdmission();
            parents = CloudProtectedDirectoryChain.Open(root, directory);
            if (ImportedOwnedRestage.ExistsOrThrow(destination)) throw new IOException("A recording part already exists.");
            part = ImportedOwnedRestage.CreatePinnedTemporary(temporary);
            var identity = ImportedOwnedRestage.GetIdentity(part.SafeFileHandle);
            checkpoint?.Invoke("part-created");
            receipt = ImportedOwnedRestage.CreatePinnedTemporary(ownerTemp);
            var receiptIdentity = ImportedOwnedRestage.GetIdentity(receipt.SafeFileHandle);
            var owner = new CapturePartOwnerRecord.Owner(1, generation, sessionId, index, tempName, finalName, identity, receiptIdentity, inputRevision);
            var bytes = CapturePartOwnerRecord.Encode(owner) ?? throw new InvalidDataException("Capture part identity is invalid.");
            receipt.Write(bytes);
            receipt.Flush(true);
            checkpoint?.Invoke("receipt-written");
            token.ThrowIfCancellationRequested();
            checkAdmission();
            ImportedOwnedRestage.RenameHandle(receipt.SafeFileHandle, ownerPath);
            checkpoint?.Invoke("receipt-committed");
            var result = new CaptureOwnedPartWrite(parents, part, receipt, destination, identity, receiptIdentity, retainReceipt);
            parents = null; part = null; receipt = null;
            return result;
        }
        catch
        {
            // These handles were created by this call and exclude external
            // writers. Never delete another file found later at the same path.
            var partRetired = part is null;
            if (part is not null)
            {
                try { ImportedOwnedRestage.DeleteHandle(part.SafeFileHandle); partRetired = true; }
                catch (IOException) { }
            }
            if (receipt is not null && partRetired)
            {
                try { ImportedOwnedRestage.DeleteHandle(receipt.SafeFileHandle); }
                catch (IOException) { }
            }
            throw;
        }
        finally { receipt?.Dispose(); part?.Dispose(); parents?.Dispose(); }
    }

    internal void Commit(Action checkAdmission, CancellationToken token, Action<string>? checkpoint = null)
    {
        ArgumentNullException.ThrowIfNull(checkAdmission);
        if (_disposed || _committed) throw new InvalidOperationException("Capture part is no longer writable.");
        token.ThrowIfCancellationRequested();
        _part.Flush(true);
        checkAdmission();
        if (!string.Equals(ImportedOwnedRestage.GetIdentity(_part.SafeFileHandle), _identity, StringComparison.Ordinal))
            throw new IOException("Capture part identity changed.");
        checkpoint?.Invoke("before-part-commit");
        token.ThrowIfCancellationRequested();
        checkAdmission();
        if (!string.Equals(ImportedOwnedRestage.GetIdentity(_part.SafeFileHandle), _identity, StringComparison.Ordinal))
            throw new IOException("Capture part identity changed.");
        ImportedOwnedRestage.RenameHandle(_part.SafeFileHandle, _destination);
        _committed = true;
        checkpoint?.Invoke("part-committed");
        if (!_retainReceipt)
            try { RetireReceipt(); }
            catch (IOException) { /* The durable receipt remains available for recovery. */ }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (!_committed)
            {
                var partRetired = false;
                try
                {
                    if (string.Equals(ImportedOwnedRestage.GetIdentity(_part.SafeFileHandle), _identity, StringComparison.Ordinal))
                    { ImportedOwnedRestage.DeleteHandle(_part.SafeFileHandle); partRetired = true; }
                }
                catch (Exception error) when (error is IOException or ObjectDisposedException) { }
                if (partRetired)
                    try { RetireReceipt(); }
                    catch (Exception error) when (error is IOException or ObjectDisposedException) { }
            }
        }
        finally { try { _part.Dispose(); } finally { try { _receipt.Dispose(); } finally { _parents.Dispose(); } } }
    }

    private void RetireReceipt()
    {
        if (!string.Equals(ImportedOwnedRestage.GetIdentity(_receipt.SafeFileHandle), _receiptIdentity, StringComparison.Ordinal))
            throw new IOException("Capture part receipt changed.");
        ImportedOwnedRestage.DeleteHandle(_receipt.SafeFileHandle);
    }
}
