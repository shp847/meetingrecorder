using System.Runtime.InteropServices;

namespace MeetingRecorder.Core.Services;

/// <summary>Exposes cloud placeholders on the current thread for a synchronous metadata operation.</summary>
internal sealed class CloudPlaceholderVisibility : IDisposable
{
    private readonly Func<sbyte, sbyte>? _setMode;
    private readonly sbyte _previous;

    private CloudPlaceholderVisibility(bool available, Func<sbyte, sbyte>? setMode = null, sbyte previous = 0)
    {
        Available = available;
        _setMode = setMode;
        _previous = previous;
    }

    internal bool Available { get; }

    internal static CloudPlaceholderVisibility Enter(Func<sbyte, sbyte>? setMode = null, bool? isWindows = null)
    {
        if (!(isWindows ?? OperatingSystem.IsWindows())) return new(true);
        setMode ??= SetThreadMode;
        try
        {
            var previous = setMode(2); // PHCM_EXPOSE_PLACEHOLDERS
            return previous < 0 ? new(false) : new(true, setMode, previous);
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return new(false);
        }
    }

    public void Dispose() => _setMode?.Invoke(_previous);

    [DllImport("ntdll.dll", EntryPoint = "RtlSetThreadPlaceholderCompatibilityMode")]
    private static extern sbyte SetThreadMode(sbyte mode);
}
