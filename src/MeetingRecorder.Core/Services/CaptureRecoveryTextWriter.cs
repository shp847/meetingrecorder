using System.Text;

namespace MeetingRecorder.Core.Services;

// Writes a bounded transcript without replacing another file. The caller must
// hold the session's worker/mutation locks and check available disk space.
internal static class CaptureRecoveryTextWriter
{
    // Reuse only the exact regenerated text, while holding its file and parent
    // directories against replacement through the subsequent publication.
    internal static async Task<ImportedWorkReceiptLease> OpenOrWriteMatchingAsync(string sessionRoot, string destination,
        string content, Guid generation, string sessionId, Action checkStorage, CancellationToken token, bool emitBom = true,
        long maximumBytes = CaptureRecoverySpaceBudget.MaximumTranscriptFileBytes, Action<string>? checkpoint = null)
    {
        var encoding = new UTF8Encoding(emitBom, true);
        var length = checked((long)encoding.GetByteCount(content) + encoding.GetPreamble().Length);
        if (length <= 0 || length > maximumBytes || maximumBytes > CaptureRecoverySpaceBudget.MaximumTranscriptFileBytes)
            throw new InvalidDataException("The recovered transcript exceeds its storage limit.");
        using var expected = new MemoryStream(checked((int)length));
        expected.Write(encoding.GetPreamble());
        using (var writer = new StreamWriter(expected, new UTF8Encoding(false, true), 32768, leaveOpen: true))
        {
            await writer.WriteAsync(content.AsMemory(), token);
            await writer.FlushAsync(token);
        }
        return await CaptureRecoveryBinaryWriter.OpenOrWriteMatchingAsync(sessionRoot, destination, expected,
            maximumBytes, generation, sessionId, checkStorage, token, checkpoint);
    }

    internal static async Task WriteAsync(string destination, string content, Action checkStorage,
        CancellationToken token, long maximumBytes = CaptureRecoverySpaceBudget.MaximumTranscriptFileBytes, bool emitBom = true)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(checkStorage);
        token.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(destination) || maximumBytes <= 0)
            throw new ArgumentException("A bounded transcript destination is required.", nameof(destination));

        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: emitBom, throwOnInvalidBytes: true);
        var size = checked((long)encoding.GetByteCount(content) + encoding.GetPreamble().Length);
        if (size > maximumBytes) throw new InvalidDataException("The recovered transcript exceeds its storage limit.");
        checkStorage();
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        FileStream? output = null;
        var committed = false;
        try
        {
            output = ImportedOwnedRestage.CreatePinnedTemporary(temporary);
            await using (var writer = new StreamWriter(output, encoding, 32768, leaveOpen: true))
            {
                const int chunkSize = 32768;
                for (var offset = 0; offset < content.Length; offset += chunkSize)
                {
                    token.ThrowIfCancellationRequested();
                    checkStorage();
                    await writer.WriteAsync(content.AsMemory(offset, Math.Min(chunkSize, content.Length - offset)), token);
                }
                await writer.FlushAsync(token);
            }
            if (output.Length != size) throw new InvalidDataException("The recovered transcript size changed while writing.");
            output.Flush(true);
            token.ThrowIfCancellationRequested();
            checkStorage();
            ImportedOwnedRestage.RenameHandle(output.SafeFileHandle, destination);
            committed = true;
        }
        finally
        {
            if (output is not null)
            {
                if (!committed)
                    try { ImportedOwnedRestage.DeleteHandle(output.SafeFileHandle); }
                    catch (IOException) { /* Preserve a temporary that could not be retired. */ }
                await output.DisposeAsync();
            }
        }
    }
}
