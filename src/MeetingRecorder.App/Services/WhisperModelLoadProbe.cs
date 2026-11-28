using System.Diagnostics;

namespace MeetingRecorder.App.Services;

/// <summary>Loads the configured model in a short-lived worker before unattended recovery.</summary>
internal sealed class WhisperModelLoadProbe
{
    private readonly object _gate = new();
    private CancellationTokenSource? _current;
    private string? _cachedRevision;
    private DateTimeOffset _cacheUntil;
    private bool _cachedResult;

    public async Task<bool> IsReadyAsync(string modelPath, CancellationToken cancellationToken)
    {
        string revision;
        try
        {
            var info = new FileInfo(modelPath);
            if (!info.Exists || info.Length == 0) return false;
            revision = $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }

        lock (_gate)
            if (_cachedRevision == revision && DateTimeOffset.UtcNow < _cacheUntil) return _cachedResult;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        lock (_gate) _current = timeout;
        var ready = false;
        try
        {
            var launch = WorkerLocator.Resolve();
            var start = new ProcessStartInfo { FileName = launch.FileName, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true };
            if (!string.IsNullOrWhiteSpace(launch.ArgumentPrefix)) start.ArgumentList.Add(launch.ArgumentPrefix.Trim().Trim('"'));
            start.ArgumentList.Add("--probe-whisper-model");
            start.ArgumentList.Add("--model");
            start.ArgumentList.Add(modelPath);
            using var process = Process.Start(start) ?? throw new IOException("Unable to start model probe.");
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                throw;
            }
            await Task.WhenAll(output, error);
            ready = process.ExitCode == 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return false; }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            ready = false;
        }
        finally
        {
            lock (_gate) if (ReferenceEquals(_current, timeout)) _current = null;
        }

        try
        {
            var current = new FileInfo(modelPath);
            if (!current.Exists || $"{current.FullName}|{current.Length}|{current.LastWriteTimeUtc.Ticks}" != revision)
                return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }

        lock (_gate)
        {
            _cachedRevision = revision;
            _cachedResult = ready;
            _cacheUntil = DateTimeOffset.UtcNow + (ready ? TimeSpan.FromMinutes(10) : TimeSpan.FromMinutes(1));
        }
        return ready;
    }

    public void Cancel()
    {
        lock (_gate) _current?.Cancel();
    }
}
