using MeetingRecorder.Core.Domain;

namespace MeetingRecorder.Core.Services;

// Conservative admission and live reserve for automatic split recovery. The
// writer must use the live check, and publication must enforce the documented
// text-size cap before this estimate can authorize production work.
internal sealed class CaptureRecoverySpaceBudget(string workPath, string audioPath, string transcriptPath,
    Func<string, long> availableBytes)
{
    internal const long ReserveBytes = 20L * 1024 * 1024 * 1024;
    internal const long SafetyBytes = 1024L * 1024 * 1024;
    internal const long MaximumTranscriptFileBytes = 64L * 1024 * 1024;

    internal static long UpperOutputBytes(MeetingSessionManifest manifest, int inputCount)
    {
        if (inputCount is <= 0 or > 8192 || manifest.StartedAtUtc == default ||
            manifest.EndedAtUtc is not { } end || end <= manifest.StartedAtUtc)
            throw new InvalidDataException("A bounded capture duration and input count are required.");
        var ticks = (end - manifest.StartedAtUtc).Ticks;
        var rate = (long)TranscriptionAudioPreparer.WhisperSampleRate;
        var wholeSeconds = ticks / TimeSpan.TicksPerSecond;
        var remainder = ticks % TimeSpan.TicksPerSecond;
        var samples = checked(wholeSeconds * rate + (remainder * rate + TimeSpan.TicksPerSecond - 1) / TimeSpan.TicksPerSecond + 1);
        var samplesPerPart = checked(rate * 30 * 60);
        var maximumParts = checked(inputCount + 1 + (samples - 1) / samplesPerPart);
        return checked(samples * sizeof(short) + maximumParts * 4096L);
    }

    internal static long RequiredAdmissionBytes(MeetingSessionManifest manifest, int inputCount) =>
        checked(ReserveBytes + SafetyBytes + 6 * UpperOutputBytes(manifest, inputCount));

    internal bool CanAdmit(MeetingSessionManifest manifest, int inputCount)
    {
        var required = RequiredAdmissionBytes(manifest, inputCount);
        return availableBytes(workPath) >= required && availableBytes(audioPath) >= required &&
            availableBytes(transcriptPath) >= required;
    }

    // Publication already has verified staging, so reserve only the maximum
    // remaining destination copies, plus the same free-space margin.
    internal bool CanResumePublication(long stagedBytes)
    {
        if (stagedBytes < 0) return false;
        var required = checked(ReserveBytes + SafetyBytes + stagedBytes);
        return availableBytes(workPath) >= required && availableBytes(audioPath) >= required &&
            availableBytes(transcriptPath) >= required;
    }

    internal void CheckLive()
    {
        var minimum = ReserveBytes + SafetyBytes;
        if (availableBytes(workPath) < minimum || availableBytes(audioPath) < minimum || availableBytes(transcriptPath) < minimum)
            throw new IOException("Split recovery paused to preserve free disk space.");
    }
}
