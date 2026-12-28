namespace MeetingRecorder.Core.Services;

// Publishes or reuses a bounded, exactly matching staging file. A held lease
// prevents the matched file or its parent directories from being replaced.
internal static class CaptureRecoveryBinaryWriter
{
    internal static async Task<ImportedWorkReceiptLease> OpenOrWriteMatchingAsync(string sessionRoot, string destination,
        Stream expected, long maximumBytes, Guid generation, string sessionId, Action checkStorage, CancellationToken token,
        Action<string>? checkpoint = null)
    {
        if (!expected.CanRead || !expected.CanSeek || expected.Length <= 0 || expected.Length > maximumBytes ||
            generation == Guid.Empty || string.IsNullOrWhiteSpace(sessionId) || sessionId.Length > 128)
            throw new InvalidDataException("The staged recording is not bounded.");
        checkStorage();
        var expectedHash = await CaptureRecoveryStagingOwner.HashAsync(expected, token);
        using var parents = CloudProtectedDirectoryChain.Open(sessionRoot, Path.GetDirectoryName(destination)!);
        if (!ImportedOwnedRestage.ExistsOrThrow(destination))
        {
            var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var ownerPath = temporary + ".owner";
            var ownerTemporary = ownerPath + ".tmp";
            var committed = false;
            await using var output = ImportedOwnedRestage.CreatePinnedTemporary(temporary);
            FileStream? owner = null;
            try
            {
                owner = ImportedOwnedRestage.CreatePinnedTemporary(ownerTemporary);
                var record = new CaptureRecoveryStagingOwner.Record(1, generation, sessionId, Path.GetFileName(destination),
                    Path.GetFileName(temporary), ImportedOwnedRestage.GetIdentity(output.SafeFileHandle),
                    ImportedOwnedRestage.GetIdentity(owner.SafeFileHandle), expected.Length, expectedHash);
                var ownerBytes = CaptureRecoveryStagingOwner.Encode(record);
                if (ownerBytes.Length > 4096) throw new InvalidDataException("The staging ownership record is too large.");
                await owner.WriteAsync(ownerBytes, token);
                owner.Flush(true);
                checkStorage();
                ImportedOwnedRestage.RenameHandle(owner.SafeFileHandle, ownerPath);
                expected.Position = 0;
                var buffer = new byte[32768];
                int count;
                var notified = false;
                while ((count = await expected.ReadAsync(buffer, token)) > 0)
                {
                    checkStorage();
                    await output.WriteAsync(buffer.AsMemory(0, count), token);
                    if (!notified)
                    {
                        notified = true;
                        if (Path.GetExtension(destination).Equals(".wav", StringComparison.OrdinalIgnoreCase))
                            checkpoint?.Invoke("audio-staging-bytes-written");
                        else if (string.Equals(Path.GetFileName(Path.GetDirectoryName(destination)), "checkpoints", StringComparison.OrdinalIgnoreCase))
                            checkpoint?.Invoke("checkpoint-staging-bytes-written");
                    }
                }
                if (output.Length != expected.Length) throw new IOException("The staged recording length changed.");
                output.Flush(true);
                checkStorage();
                ImportedOwnedRestage.RenameHandle(output.SafeFileHandle, destination);
                committed = true;
            }
            finally
            {
                var retired = committed;
                if (!committed)
                    try { ImportedOwnedRestage.DeleteHandle(output.SafeFileHandle); retired = true; }
                    catch (IOException) { /* Preserve an unretired temporary. */ }
                if (owner is not null)
                {
                    if (retired)
                        try { ImportedOwnedRestage.DeleteHandle(owner.SafeFileHandle); }
                        catch (IOException) { /* Preserve ownership for later recovery. */ }
                    await owner.DisposeAsync();
                }
            }
        }
        var held = ImportedWorkReceiptLease.Open(destination, sessionRoot, distinguishUnsafe: true, canRetire: false);
        try
        {
            if (held.Content.Length != expected.Length)
                throw new IOException("The existing staged recording differs from the recovery output.");
            expected.Position = 0;
            var expectedBuffer = new byte[32768];
            var actualBuffer = new byte[32768];
            int count;
            while ((count = await expected.ReadAsync(expectedBuffer, token)) > 0)
            {
                checkStorage();
                await held.Content.ReadExactlyAsync(actualBuffer.AsMemory(0, count), token);
                if (!actualBuffer.AsSpan(0, count).SequenceEqual(expectedBuffer.AsSpan(0, count)))
                    throw new IOException("The existing staged recording differs from the recovery output.");
            }
            held.Content.Position = 0;
            await CaptureRecoveryStagingOwner.ReclaimAsync(sessionRoot, destination, generation, sessionId,
                expected, expectedHash, held, checkStorage, token);
            return held;
        }
        catch
        {
            await held.DisposeAsync();
            throw;
        }
    }
}
