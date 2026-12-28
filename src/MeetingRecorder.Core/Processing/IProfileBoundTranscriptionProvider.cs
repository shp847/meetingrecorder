namespace MeetingRecorder.Core.Processing;

/// <summary>Provider-owned identity for a pinned, local transcription path.</summary>
internal interface IProfileBoundTranscriptionProvider : ITranscriptionProvider
{
    string ProviderId { get; }
    string ModelPath { get; }
    string WorkerAssemblyPath { get; }
    string LanguagePolicy { get; }
}
