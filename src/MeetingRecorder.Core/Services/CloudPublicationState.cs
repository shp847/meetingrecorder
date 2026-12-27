using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MeetingRecorder.Core.Services;

// Synchronous metadata classification only. The caller must query attributes
// and the Cloud Files state from the same protected handle while placeholder
// visibility is enabled; this type does not open, hydrate, move, or unpin files.
internal static class CloudPublicationState
{
    internal enum Availability { Unavailable, Local, PendingSync, Synced }
    internal readonly record struct Decision(Availability Availability, bool PreservePin)
    {
        internal bool CanRead => Availability != Availability.Unavailable;
        internal bool CanReplaceOriginal => Availability is Availability.Local or Availability.Synced;
        internal bool PublicationReady => Availability is Availability.Local or Availability.Synced;
    }

    private const uint Placeholder = 0x1, InSync = 0x8, Partial = 0x10, PartiallyOnDisk = 0x20, Invalid = uint.MaxValue;
    private const uint Pinned = 0x00080000, RecallOnOpen = 0x00040000, RecallOnDataAccess = 0x00400000;

    internal static Decision Query(SafeFileHandle handle, bool inOneDrive)
    {
        if (!TryReadMetadata(handle, out var attributes, out var state)) return new(Availability.Unavailable, false);
        return Evaluate(attributes, state, inOneDrive);
    }

    internal static bool IsSafeDirectory(SafeFileHandle handle, bool inOneDrive)
    {
        return TryReadMetadata(handle, out var attributes, out var state) && EvaluateDirectory(attributes, state, inOneDrive);
    }

    internal static bool EvaluateDirectory(uint attributes, uint state, bool inOneDrive)
    {
        if ((attributes & (uint)FileAttributes.Directory) == 0 || state == Invalid) return false;
        var reparse = (attributes & (uint)FileAttributes.ReparsePoint) != 0;
        return reparse ? inOneDrive && (state & Placeholder) != 0 : (state & Placeholder) == 0;
    }

    private static bool TryReadMetadata(SafeFileHandle handle, out uint attributes, out uint state)
    {
        attributes = 0; state = Invalid;
        if (!OperatingSystem.IsWindows() || handle.IsInvalid || handle.IsClosed) return false;
        using var visibility = CloudPlaceholderVisibility.Enter();
        if (!visibility.Available) return false;
        try
        {
            if (!GetFileInformationByHandleEx(handle, 9, out var info, 8)) return false;
            attributes = info.Attributes;
            state = CfGetPlaceholderStateFromAttributeTag(info.Attributes, info.ReparseTag);
            return true;
        }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException or BadImageFormatException)
        { return false; }
    }

    internal static Decision Evaluate(uint attributes, uint placeholderState, bool inOneDrive)
    {
        var pinned = (attributes & Pinned) != 0;
        if ((attributes & ((uint)FileAttributes.Offline | RecallOnOpen | RecallOnDataAccess | (uint)FileAttributes.Directory)) != 0 ||
            placeholderState == Invalid)
            return new(Availability.Unavailable, pinned);
        var reparse = (attributes & (uint)FileAttributes.ReparsePoint) != 0;
        if (!reparse)
        {
            if ((placeholderState & Placeholder) != 0) return new(Availability.Unavailable, pinned);
            return new(inOneDrive ? Availability.PendingSync : Availability.Local, pinned);
        }
        if (!inOneDrive || (placeholderState & Placeholder) == 0 || (placeholderState & (Partial | PartiallyOnDisk)) != 0)
            return new(Availability.Unavailable, pinned);
        return new((placeholderState & InSync) != 0 ? Availability.Synced : Availability.PendingSync, pinned);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTagInfo { public uint Attributes; public uint ReparseTag; }
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out AttributeTagInfo info, uint size);
    [DllImport("cldapi.dll")]
    private static extern uint CfGetPlaceholderStateFromAttributeTag(uint attributes, uint reparseTag);
}
