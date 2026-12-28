using System.Text.Json.Nodes;
using MeetingRecorder.Core.Domain;
using MeetingRecorder.Core.Services;

namespace MeetingRecorder.Core.Tests;

public sealed class StorageRecoveryManifestGuardTests
{
    [Theory]
    [InlineData("unchanged", true)]
    [InlineData("unknown-root", false)]
    [InlineData("unknown-nested", false)]
    [InlineData("changed-title", false)]
    [InlineData("duplicate-property", false)]
    public async Task OnlyRoundTrippableUnchangedManifestsMayBeRewritten(string change, bool expected)
    {
        var root = Path.Combine(Path.GetTempPath(), "MeetingRecorderTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var app = AppDataPaths.PushTestAppRoot(Path.Combine(root, "app"));
        try
        {
            var path = Path.Combine(root, "manifest.json");
            var store = new SessionManifestStore(new ArtifactPathBuilder());
            var manifest = new MeetingSessionManifest { SessionId = "shape", DetectedTitle = "original",
                State = SessionState.Failed, ProcessingOverrides = new MeetingProcessingOverrides(null, null) };
            await store.SaveAsync(manifest, path);
            var observed = await store.LoadAsync(path);
            var original = await File.ReadAllTextAsync(path);
            if (change == "duplicate-property")
                await File.WriteAllTextAsync(path, original.Insert(original.IndexOf('{') + 1, "\"sessionId\":\"other\","));
            else if (change != "unchanged")
            {
                var json = JsonNode.Parse(original)!;
                if (change == "unknown-root") json["futureMetadata"] = new JsonObject { ["note"] = "keep" };
                if (change == "unknown-nested") json["processingOverrides"]!["futureFlag"] = true;
                if (change == "changed-title") json["detectedTitle"] = "user edit";
                await File.WriteAllTextAsync(path, json.ToJsonString());
            }
            var before = await File.ReadAllBytesAsync(path);
            Assert.Equal(expected, StorageRecoveryManifestGuard.IsSafeToRewrite(path, root, observed, CancellationToken.None));
            Assert.Equal(before, await File.ReadAllBytesAsync(path));
        }
        finally { Directory.Delete(root, true); }
    }
}
