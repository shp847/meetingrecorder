using System.Text.Json.Serialization;

namespace MeetingRecorder.Core.Domain;

public sealed record ProcessingStageStatus(
    string StageName,
    StageExecutionState State,
    DateTimeOffset UpdatedAtUtc,
    string? Message)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OperationId { get; init; }
}
