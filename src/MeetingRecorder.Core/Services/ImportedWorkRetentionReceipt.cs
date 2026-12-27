using MeetingRecorder.Core.Domain;

namespace MeetingRecorder.Core.Services;

/// <summary>
/// Binds reclaimed import staging to the original job and retained playback.
/// This is lexical validation only; callers must also hold verified filesystem,
/// source, transcript, worker and mutation leases.
/// </summary>
internal sealed record ImportedWorkRetentionReceipt(
    int Version, Guid Intent, Guid JobId, string SessionId, string SourceSessionId,
    string SourceManifest, string SourcePath, string StagePath, string SourceIdentity,
    string Sha256, long Length, long LastWriteUtcTicks,
    string? SourceSha256 = null, string? DeltaSha256 = null, long DeltaLength = 0)
{
    internal const string FileName = "imported-work-retention.json";
    internal const int MaximumBytes = 8192;
    internal const long MaximumAudioBytes = 128L * 1024 * 1024;

    internal bool IsValid(string workRoot, string sessionRoot, string audioRoot, Guid expectedJob,
        string expectedSession, string expectedSource, string expectedStage)
    {
        try
        {
            if (Version is not (1 or 2) || Intent == Guid.Empty || JobId == Guid.Empty || JobId != expectedJob ||
                string.IsNullOrWhiteSpace(SessionId) || SessionId.Length > 256 ||
                string.IsNullOrWhiteSpace(SourceSessionId) || SourceSessionId.Length > 256 ||
                !string.Equals(SessionId, expectedSession, StringComparison.Ordinal) ||
                string.Equals(SessionId, SourceSessionId, StringComparison.Ordinal) ||
                SourceIdentity is not { Length: 25 } || SourceIdentity[8] != ':' ||
                SourceIdentity.Where((_, i) => i != 8).Any(c => !Uri.IsHexDigit(c)) ||
                Sha256 is not { Length: 64 } || !Sha256.All(Uri.IsHexDigit) ||
                Length is <= 0 or > MaximumAudioBytes ||
                LastWriteUtcTicks < DateTime.FromFileTimeUtc(0).Ticks || LastWriteUtcTicks > DateTime.MaxValue.Ticks)
                return false;
            if (Version == 1 && (SourceSha256 is not null || DeltaSha256 is not null || DeltaLength != 0) ||
                Version == 2 && (SourceSha256 is not { Length: 64 } || !SourceSha256.All(Uri.IsHexDigit) ||
                    DeltaSha256 is not { Length: 64 } || !DeltaSha256.All(Uri.IsHexDigit) ||
                    DeltaLength <= 0 || DeltaLength >= Length)) return false;
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workRoot));
            var session = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sessionRoot));
            var audio = Path.TrimEndingDirectorySeparator(Path.GetFullPath(audioRoot));
            var source = Path.GetFullPath(SourcePath);
            var stage = Path.GetFullPath(StagePath);
            var sourceManifest = Path.GetFullPath(SourceManifest);
            var sourceSession = Path.GetDirectoryName(sourceManifest);
            return Path.IsPathFullyQualified(workRoot) && Path.IsPathFullyQualified(sessionRoot) &&
                Path.IsPathFullyQualified(audioRoot) && Path.IsPathFullyQualified(SourcePath) &&
                Path.IsPathFullyQualified(StagePath) && Path.IsPathFullyQualified(SourceManifest) &&
                string.Equals(Path.GetDirectoryName(session), root, StringComparison.OrdinalIgnoreCase) &&
                sourceSession is not null && string.Equals(Path.GetDirectoryName(sourceSession), root, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(sourceSession, session, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Path.GetFileName(sourceManifest), "manifest.json", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Path.GetDirectoryName(source), audio, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Path.GetExtension(source), ".wav", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(source, Path.GetFullPath(expectedSource), StringComparison.OrdinalIgnoreCase) &&
                string.Equals(stage, Path.Combine(session, "processing", "imported-source.wav"), StringComparison.OrdinalIgnoreCase) &&
                string.Equals(stage, Path.GetFullPath(expectedStage), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException)
        { return false; }
    }

    internal static bool Exists(string sessionRoot)
    {
        try { _ = File.GetAttributes(Path.Combine(sessionRoot, "processing", FileName)); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return true; }
    }
}
