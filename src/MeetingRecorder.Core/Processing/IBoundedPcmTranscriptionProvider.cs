namespace MeetingRecorder.Core.Processing;

// The caller holds a validated, bounded 16 kHz mono PCM part stable until
// transcription completes. Providers may avoid an additional temporary WAV.
internal interface IBoundedPcmTranscriptionProvider : ITranscriptionProvider
{
    Task<TranscriptionResult> TranscribePcmPartAsync(string audioPath, CancellationToken cancellationToken);
}
