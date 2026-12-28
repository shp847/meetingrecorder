using System.Text;
using MeetingRecorder.Core.Domain;

namespace MeetingRecorder.Core.Services;

// Caller holds the matching transcription producer and original capture lease.
// A checkpoint is usable only after the guarded writer has regenerated and
// compared its part. This class never modifies or deletes retained material.
internal static class CaptureCheckpointReuseGuard
{
    internal sealed class Lease : IAsyncDisposable
    {
        private readonly ImportedWorkReceiptLease _checkpoint;
        private readonly CaptureAudioInputLease _part;
        private readonly CaptureTranscriptCheckpoint.Payload _payload;
        private readonly TranscriptionProducerLease _producer;
        private readonly string _sessionRoot;
        private readonly string _partPath;
        private readonly string _partIdentity;
        private bool _disposed;

        internal Lease(ImportedWorkReceiptLease checkpoint, CaptureAudioInputLease part,
            CaptureTranscriptCheckpoint.Payload payload, TranscriptionProducerLease producer, string sessionRoot, string partPath, string partIdentity)
        { _checkpoint = checkpoint; _part = part; _payload = payload; _producer = producer; _sessionRoot = sessionRoot;
            _partPath = partPath; _partIdentity = partIdentity; }

        internal string FileIdentity => _partIdentity;
        internal string AudioSha256 => _payload.AudioSha256;

        internal TranscriptSegment[] Accept(BoundedCaptureAudioWriter.Part compared, CaptureAudioInputLease inputs)
        {
            if (_disposed || !_producer.IsHeld || !compared.ComparedToRetained || !ReferenceEquals(compared.ComparisonInputs, inputs) ||
                !_part.IsCurrent() || !inputs.IsCurrent() ||
                !string.Equals(inputs.SessionRoot, _sessionRoot, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(compared.Path, _partPath, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(compared.FileIdentity, _partIdentity, StringComparison.Ordinal) ||
                compared.Start.Ticks != _payload.StartTicks || compared.Duration.Ticks != _payload.DurationTicks)
                throw new InvalidDataException("The checkpoint has not been verified against the current recording.");
            return CaptureTranscriptCheckpoint.Restore(_payload);
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;
            try { _part.Dispose(); }
            finally { await _checkpoint.DisposeAsync(); }
        }
    }

    internal static async Task<Lease?> TryAcquireAsync(string sessionRoot, string checkpointPath, string partPath,
        string sessionId, int index, TimeSpan start, TimeSpan duration, TranscriptionProducerLease? producer,
        Action checkAdmission, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(checkAdmission);
        token.ThrowIfCancellationRequested();
        checkAdmission();
        if (producer is null || !producer.IsHeld) return null;
        if (!Path.IsPathFullyQualified(sessionRoot) || !Path.IsPathFullyQualified(checkpointPath) ||
            !Path.IsPathFullyQualified(partPath) || index is <= 0 or > 100000)
            throw new InvalidDataException("Checkpoint paths are invalid.");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sessionRoot));
        var checkpoint = Path.GetFullPath(checkpointPath);
        var part = Path.GetFullPath(partPath);
        var checkpointDirectory = Path.GetDirectoryName(checkpoint);
        var partDirectory = Path.GetDirectoryName(part);
        if (checkpointDirectory is null || partDirectory is null ||
            !string.Equals(checkpoint, checkpointPath, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(part, partPath, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFileName(checkpoint), $"part-{index:D4}.json", StringComparison.Ordinal) ||
            !string.Equals(Path.GetFileName(part), $"part-{index:D4}.wav", StringComparison.Ordinal) ||
            !string.Equals(Path.GetFileName(checkpointDirectory), "checkpoints", StringComparison.Ordinal) ||
            !string.Equals(Path.GetFileName(partDirectory), "parts", StringComparison.Ordinal) ||
            !string.Equals(Path.GetDirectoryName(checkpointDirectory), Path.GetDirectoryName(partDirectory), StringComparison.OrdinalIgnoreCase) ||
            !MeetingRecoverySourceInspector.InputsWithinRoots([checkpoint, part], [Path.Combine(root, "processing")]))
            throw new InvalidDataException("Checkpoint paths do not match this recording.");
        if (!ImportedOwnedRestage.ExistsOrThrow(checkpoint)) return null;
        ImportedWorkReceiptLease? checkpointLease = null;
        CaptureAudioInputLease? partLease = null;
        try
        {
            checkpointLease = ImportedWorkReceiptLease.Open(checkpoint, root, distinguishUnsafe: true);
            var stream = checkpointLease.Content;
            if (stream.Length is <= 3 or > CaptureRecoverySpaceBudget.MaximumTranscriptFileBytes)
                throw new InvalidDataException("Checkpoint size is invalid.");
            var bytes = new byte[checked((int)stream.Length)];
            stream.Position = 0;
            await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            if (!bytes.AsSpan(0, 3).SequenceEqual(new byte[] { 0xef, 0xbb, 0xbf }))
                throw new InvalidDataException("Checkpoint encoding is invalid.");
            var content = new UTF8Encoding(false, true).GetString(bytes, 3, bytes.Length - 3);
            var payload = CaptureTranscriptCheckpoint.Read(content) ?? throw new InvalidDataException("Checkpoint was changed or is invalid.");
            partLease = CaptureAudioInputLease.ObserveStagedPart(root, part, checkAdmission, token);
            if (!partLease.TryGetSnapshot(part, out var partSnapshot) || partSnapshot is null)
                throw new IOException("The retained recording part is unavailable.");
            var hash = partLease.HashHeldFile(part, checkAdmission, token);
            if (!producer.IsHeld || !CaptureTranscriptCheckpoint.CanReuseContent(payload, sessionId, index, start, duration, hash, producer.Identity))
                throw new InvalidDataException("Checkpoint does not match the recording or transcription model.");
            var result = new Lease(checkpointLease, partLease, payload, producer, root, part, partSnapshot.Identity);
            checkpointLease = null;
            partLease = null;
            return result;
        }
        catch (DecoderFallbackException error) { throw new InvalidDataException("Checkpoint encoding is invalid.", error); }
        finally
        {
            partLease?.Dispose();
            if (checkpointLease is not null) await checkpointLease.DisposeAsync().ConfigureAwait(false);
        }
    }
}
