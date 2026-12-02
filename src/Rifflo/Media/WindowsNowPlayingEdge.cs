using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Rifflo.Audio;

namespace Rifflo.Media;

internal sealed class WindowsNowPlayingEdge
{
    private const int Playing = 5;

    // This private COM contract has changed without an IID change. Only use the
    // service build on which the layout and the Edge owner fields were verified.
    private static readonly Lazy<bool> Supported = new(IsSupported);
    private static readonly Guid ManagerClass = new("BCBB9860-C012-4AD7-A938-6E337AE6ABA5");
    private static readonly Guid ManagerInterface = typeof(INowPlayingManager).GUID;
    private static readonly PropertyKey TitleKey = new(new("F29F85E0-4FF9-1068-AB91-08002B27B3D9"), 2);
    private static readonly PropertyKey ArtistKey = new(new("56A3372E-CE9C-11D2-9F0E-006097C686F6"), 2);
    private readonly EdgeExecutableTrust trust = new();

    internal static bool IsAvailable => Supported.Value;
    internal string LastProbeStatus { get; private set; } = "";

    internal EdgeNowPlaying? Read(string source)
    {
        if (!IsAvailable)
            return Reject("UnsupportedNowPlayingVersion");

        try
        {
            if (CoCreateInstance(in ManagerClass, 0, 4 | 1024, in ManagerInterface, out var manager) != 0 || manager is null)
                return Reject("NowPlayingManagerUnavailable");
            try
            {
                var playback = ReadCurrent(manager, source);
                if (playback is not null)
                    LastProbeStatus = "NowPlayingOwnerVerified";
                return playback;
            }
            finally { Marshal.ReleaseComObject(manager); }
        }
        catch (Exception error) when (error is COMException or InvalidCastException or ArgumentException)
        {
            Debug.WriteLine(error);
            return Reject("NowPlayingInteropFailed");
        }
    }

    private EdgeNowPlaying? ReadCurrent(INowPlayingManager manager, string source)
    {
        if (manager.GetCurrentSession(out var current) != 0 || current is null)
            return Reject("NowPlayingCurrentSessionUnavailable");

        try
        {
            if (!ReadSource(current, out var currentSource))
                return Reject("NowPlayingCurrentSourceUnavailable");
            if (!MediaSelection.SourceEquals(currentSource, source))
                return Reject("NowPlayingCurrentSourceDiffers");
            if (current.GetInfo(out var currentInfo) != 0 || currentInfo is null)
                return Reject("NowPlayingCurrentInfoUnavailable");

            try { return ReadUnique(manager, source, currentInfo); }
            finally { Marshal.ReleaseComObject(currentInfo); }
        }
        finally { Marshal.ReleaseComObject(current); }
    }

    private EdgeNowPlaying? ReadUnique(INowPlayingManager manager, string source, INowPlayingSessionInfo currentInfo)
    {
        if (manager.GetCount(out var expectedCount) != 0 ||
            manager.GetSessions(out var count, out var sessions) != 0 || sessions == 0)
            return Reject("NowPlayingEnumerationUnavailable");

        try
        {
            if (count != expectedCount)
                return Reject("NowPlayingEnumerationChanged");

            EdgeNowPlaying? result = null;
            int matching = 0;
            for (var index = 0; index < count; index++)
            {
                var pointer = Marshal.ReadIntPtr(sessions, checked(index * IntPtr.Size));
                if (pointer == 0)
                    return Reject("NowPlayingEnumerationIncomplete");

                var session = (INowPlayingSession)Marshal.GetObjectForIUnknown(pointer);
                try
                {
                    if (!ReadSource(session, out var sessionSource))
                        return Reject("NowPlayingEnumerationIncomplete");
                    if (!MediaSelection.SourceEquals(sessionSource, source))
                        continue;
                    if (++matching != 1)
                        return Reject("MultipleNowPlayingSessions");

                    result = ReadOwner(session, currentInfo);
                }
                finally { Marshal.ReleaseComObject(session); }
            }

            if (matching == 0)
                return Reject("NowPlayingSourceUnavailable");
            if (result is null)
                return null;
            if (manager.GetCount(out var finalCount) != 0 || finalCount != count)
                return Reject("NowPlayingEnumerationChanged");
            return StillCurrent(manager, source, currentInfo) ? result : Reject("NowPlayingCurrentSessionChanged");
        }
        finally
        {
            for (var index = 0; index < count; index++)
            {
                var pointer = Marshal.ReadIntPtr(sessions, checked(index * IntPtr.Size));
                if (pointer != 0)
                    Marshal.Release(pointer);
            }
            Marshal.FreeCoTaskMem(sessions);
        }
    }

    private EdgeNowPlaying? ReadOwner(INowPlayingSession session, INowPlayingSessionInfo currentInfo)
    {
        if (session.GetInfo(out var info) != 0 || info is null)
            return Reject("NowPlayingSessionInfoUnavailable");
        try
        {
            if (info.IsEqual(currentInfo, out var same) != 0 || !same)
                return Reject("NowPlayingCurrentSessionDiffers");
            if (info.GetInfo(out var window, out var pid, out var device) != 0 ||
                ProcessSnapshot.ReadBrowserOwner(pid, window) is not { } process)
                return Reject("NowPlayingWindowOwnerUnverified");
            if (!trust.IsTrusted(process))
                return Reject("UntrustedEdgeExecutable");

            if (session.GetDataSource(out var playback) != 0 || playback is null)
                return Reject("NowPlayingDataUnavailable");
            try
            {
                if (playback.GetPlayback(out var state) != 0 || state.State != Playing)
                    return Reject("NowPlayingSessionNotPlaying");
                if (playback.GetMetadata(out var properties) != 0 || properties is null)
                    return Reject("NowPlayingMetadataUnavailable");

                try
                {
                    var title = ReadString(properties, TitleKey);
                    var artist = ReadString(properties, ArtistKey);
                    if (title.Length == 0)
                        return Reject("NowPlayingTitleUnavailable");
                    if (info.GetInfo(out var verifiedWindow, out var verifiedPid, out var verifiedDevice) != 0 ||
                        verifiedWindow != window || verifiedPid != pid || verifiedDevice != device ||
                        ProcessSnapshot.ReadBrowserOwner(pid, window) is not { } verified || verified.CreatedAt != process.CreatedAt ||
                        verified.Generation != process.Generation ||
                        !string.Equals(verified.ImagePath, process.ImagePath, StringComparison.OrdinalIgnoreCase) ||
                        playback.GetPlayback(out state) != 0 || state.State != Playing)
                        return Reject("NowPlayingOwnerChanged");

                    return new(title, artist, pid, process.CreatedAt, window, process.ImagePath, process.Generation);
                }
                finally { Marshal.ReleaseComObject(properties); }
            }
            finally { Marshal.ReleaseComObject(playback); }
        }
        finally { Marshal.ReleaseComObject(info); }
    }

    private static bool StillCurrent(INowPlayingManager manager, string source, INowPlayingSessionInfo previous)
    {
        if (manager.GetCurrentSession(out var current) != 0 || current is null)
            return false;
        try
        {
            if (!ReadSource(current, out var currentSource) || !MediaSelection.SourceEquals(currentSource, source) ||
                current.GetInfo(out var info) != 0 || info is null)
                return false;
            try { return info.IsEqual(previous, out var same) == 0 && same; }
            finally { Marshal.ReleaseComObject(info); }
        }
        finally { Marshal.ReleaseComObject(current); }
    }

    private static bool ReadSource(INowPlayingSession session, out string source)
    {
        int result = session.GetSource(out var raw);
        return MediaSelection.TryReadNowPlayingSource(result, raw, out source);
    }

    private EdgeNowPlaying? Reject(string reason)
    {
        LastProbeStatus = reason;
        return null;
    }

    private static bool IsSupported()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
            Environment.OSVersion.Version.Build != 26100)
            return false;
        try
        {
            var file = FileVersionInfo.GetVersionInfo(Path.Combine(Environment.SystemDirectory, "npsm.dll"));
            // The fixed binary version identifies the tested server. The localized
            // display string can instead show the version of the OS servicing package.
            return file.FileMajorPart == 10 && file.FileMinorPart == 0 && file.FileBuildPart == 26100 &&
                file.FilePrivatePart == 4484;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine(error);
            return false;
        }
    }

    private static string ReadString(IPropertyStore properties, in PropertyKey key)
    {
        var value = default(PropertyValue);
        try
        {
            return properties.GetValue(in key, out value) == 0 && value.Type == 31
                ? Marshal.PtrToStringUni(value.Pointer)?.Trim() ?? "" : "";
        }
        finally { PropVariantClear(ref value); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct PropertyKey(Guid Format, uint Id);

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropertyValue
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public nint Pointer;
    }

    [StructLayout(LayoutKind.Explicit, Size = 80)]
    private struct PlaybackData
    {
        [FieldOffset(8)] public int State;
    }

    // The read-only vtable prefixes were cross-checked against Playhead (MIT),
    // revision 790a2724fd2779deb03603448696734feeda35b0.
    [ComImport, Guid("3B6A7908-CE07-4BA9-878C-6E4A15DB5E5B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface INowPlayingManager
    {
        [PreserveSig] int GetCount(out ulong count);
        [PreserveSig] int GetCurrentSession(out INowPlayingSession? session);
        [PreserveSig] int ReservedAddSession();
        [PreserveSig] int ReservedRemoveSession();
        [PreserveSig] int GetSessions(out uint count, out nint sessions);
    }

    [ComImport, Guid("431268CF-7477-4285-950B-6F892A944712"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface INowPlayingSession
    {
        [PreserveSig] int ReservedSessionType();
        [PreserveSig] int GetSource([MarshalAs(UnmanagedType.LPWStr)] out string source);
        [PreserveSig] int ReservedSourceDevice();
        [PreserveSig] int ReservedRenderDevice();
        [PreserveSig] int ReservedWindow();
        [PreserveSig] int ReservedProcessId();
        [PreserveSig] int GetInfo(out INowPlayingSessionInfo? info);
        [PreserveSig] int ReservedConnection();
        [PreserveSig] int GetDataSource(out INowPlayingDataSource? source);
    }

    [ComImport, Guid("443DCF9D-CE15-408C-866E-E6D0C434548A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface INowPlayingSessionInfo
    {
        [PreserveSig] int GetInfo(out nint window, out uint pid, [MarshalAs(UnmanagedType.LPWStr)] out string device);
        [PreserveSig] int IsEqual([MarshalAs(UnmanagedType.IUnknown)] object other, [MarshalAs(UnmanagedType.Bool)] out bool equal);
    }

    [ComImport, Guid("C4F66B80-DF04-4F79-AFC2-BEE3FC7C46E3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface INowPlayingDataSource
    {
        [PreserveSig] int GetPlayback(out PlaybackData playback);
        [PreserveSig] int ReservedSendCommand();
        [PreserveSig] int GetMetadata(out IPropertyStore? properties);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(in PropertyKey key, out PropertyValue value);
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(in Guid clsid, nint outer, uint contexts, in Guid iid, out INowPlayingManager? manager);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int PropVariantClear(ref PropertyValue value);
}

internal sealed record EdgeNowPlaying(string Title, string Artist, uint ProcessId, long CreatedAt, nint WindowHandle, string ImagePath,
    ProcessGeneration Generation);
