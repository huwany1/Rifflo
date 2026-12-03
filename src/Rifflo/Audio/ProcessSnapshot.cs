using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Rifflo.Media;

namespace Rifflo.Audio;

internal static class ProcessSnapshot
{
    private const uint QueryLimited = 0x1000;
    private const uint Synchronize = 0x00100000;
    private const uint WaitTimeout = 258;
    private const int NoMoreFiles = 18;
    private const int InsufficientBuffer = 122;
    private const int ProcessTelemetryIdInformation = 64;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
    private const int StatusBufferOverflow = unchecked((int)0x80000005);
    private const int StatusBufferTooSmall = unchecked((int)0xC0000023);
    private const int TelemetryPrefixSize = 48;
    private const int MaximumTelemetrySize = 256 * 1024;
    private static readonly Guid PropertyStoreId = new("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
    private static readonly PropertyKey AppIdKey = new(new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 5);

    public static ulong ReadIdentityBoundary()
    {
        QueryInterruptTime(out var current);
        return current;
    }

    public static Dictionary<uint, ProcessIdentity> Read(string source, IReadOnlyList<ActiveAudioSession> audio,
        IReadOnlyList<string>? competitors = null, ulong? sessionReadBoundary = null)
    {
        // A process created during the session or process read could have reused a
        // PID in that observation. Coarse clock ties can be verified on the next read.
        var identityBoundary = sessionReadBoundary ?? ReadIdentityBoundary();
        using var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot.IsInvalid)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());

        var entries = new Dictionary<uint, ProcessEntry>();
        var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
        if (!Process32First(snapshot, ref entry))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());

        do { entries[entry.ProcessId] = entry; }
        while (Process32Next(snapshot, ref entry));
        var enumerationError = Marshal.GetLastWin32Error();
        if (enumerationError != NoMoreFiles)
            throw new System.ComponentModel.Win32Exception(enumerationError);

        var windows = ReadWindowAppIds();
        var result = new Dictionary<uint, ProcessIdentity>();
        var visited = new HashSet<uint>();
        byte[] telemetry = [];
        var relevantSources = new HashSet<string>(competitors ?? [], StringComparer.OrdinalIgnoreCase) { source };
        var executables = relevantSources.Select(AudioSourceMatcher.ExecutableName).OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool includeEdgeInstances = relevantSources.Any(AudioSourceMatcher.IsGenericEdgeSource);

        foreach (var session in audio)
            AddAncestry(session.ProcessId);
        foreach (var (id, ids) in windows)
        {
            if (ids.Overlaps(relevantSources))
                AddAncestry(id);
        }
        if (executables.Count != 0 || includeEdgeInstances)
        {
            var haveSession = ProcessIdToSessionId((uint)Environment.ProcessId, out var currentSession);
            foreach (var process in entries.Values)
            {
                if (executables.Contains(process.Executable) ||
                    (includeEdgeInstances && string.Equals(process.Executable, AudioSourceMatcher.EdgeExecutable,
                        StringComparison.OrdinalIgnoreCase) &&
                    (!haveSession || !ProcessIdToSessionId(process.ProcessId, out var session) || session == currentSession)))
                    AddAncestry(process.ProcessId);
            }
        }

        return result;

        void AddAncestry(uint id)
        {
            while (entries.TryGetValue(id, out var process) && visited.Add(id))
            {
                IReadOnlyList<string> ids = windows.TryGetValue(id, out var foundIds) ? foundIds.ToArray() : [];
                var identity = new ProcessIdentity(id, process.ParentId, 0, "", "", "", ids, process.Executable);
                using var handle = OpenProcess(QueryLimited | Synchronize, false, id);
                if (!handle.IsInvalid && GetProcessTimes(handle, out var created, out _, out _, out _) && created > 0 &&
                    ReadGeneration(handle, id, ref telemetry) is var generation && generation.Predates(identityBoundary))
                {
                    var image = ReadImagePath(handle);
                    if (string.Equals(System.IO.Path.GetFileName(image), process.Executable, StringComparison.OrdinalIgnoreCase) &&
                        IsCurrent(handle, created))
                    {
                        identity = identity with
                        {
                            CreatedAt = created,
                            Generation = generation,
                            ImagePath = image,
                            PackageFamily = ReadAppModelString(handle, GetPackageFamilyName),
                            AppId = ReadAppModelString(handle, GetApplicationUserModelId)
                        };
                    }
                }

                result[id] = identity;
                id = process.ParentId;
            }
        }
    }

    public static SafeProcessHandle OpenVerified(ProcessIdentity identity)
    {
        var handle = OpenProcess(QueryLimited | Synchronize, false, identity.Id);
        if (IsCurrent(handle, identity) &&
            string.Equals(ReadImagePath(handle), identity.ImagePath, StringComparison.OrdinalIgnoreCase))
            return handle;

        handle.Dispose();
        return new SafeProcessHandle();
    }

    internal static ProcessIdentity? ReadBrowserOwner(uint pid, nint window)
    {
        if (pid == 0 || window == 0 || !ProcessIdToSessionId(pid, out var session) ||
            !ProcessIdToSessionId((uint)Environment.ProcessId, out var currentSession) || session != currentSession)
            return null;

        using var handle = OpenProcess(QueryLimited | Synchronize, false, pid);
        if (handle.IsInvalid || !GetProcessTimes(handle, out var created, out _, out _, out _) || created <= 0)
            return null;

        byte[] telemetry = [];
        var generation = ReadGeneration(handle, pid, ref telemetry);
        var image = ReadImagePath(handle);
        if (!generation.IsKnown || !string.Equals(System.IO.Path.GetFileName(image), AudioSourceMatcher.EdgeExecutable, StringComparison.OrdinalIgnoreCase) ||
            GetWindowThreadProcessId(window, out var windowProcess) == 0 || windowProcess != pid || !IsCurrent(handle, created))
            return null;

        return new(pid, 0, created, image, "", "", [], Generation: generation);
    }

    public static bool IsCurrent(SafeProcessHandle handle, long created) => !handle.IsInvalid && !handle.IsClosed &&
        WaitForSingleObject(handle, 0) == WaitTimeout &&
        GetProcessTimes(handle, out var actual, out _, out _, out _) && actual == created;

    public static bool IsCurrent(SafeProcessHandle handle, ProcessIdentity identity)
    {
        if (!identity.Generation.IsKnown || !IsCurrent(handle, identity.CreatedAt))
            return false;

        byte[] telemetry = [];
        return ReadGeneration(handle, identity.Id, ref telemetry) == identity.Generation && WaitForSingleObject(handle, 0) == WaitTimeout;
    }

    private static ProcessGeneration ReadGeneration(SafeProcessHandle handle, uint pid, ref byte[] buffer)
    {
        if (buffer.Length == 0)
            buffer = new byte[4096];

        int status;
        uint size;
        try
        {
            status = NtQueryInformationProcess(handle, ProcessTelemetryIdInformation, buffer, (uint)buffer.Length, out size);
            if ((status is StatusInfoLengthMismatch or StatusBufferOverflow or StatusBufferTooSmall) &&
                size > buffer.Length && size <= MaximumTelemetrySize)
            {
                buffer = new byte[size];
                status = NtQueryInformationProcess(handle, ProcessTelemetryIdInformation, buffer, (uint)buffer.Length, out size);
            }
        }
        catch (EntryPointNotFoundException) { return default; }
        if (status != 0 || size < TelemetryPrefixSize || size > buffer.Length)
            return default;

        // Use only the fixed prefix of PROCESS_TELEMETRY_ID_INFORMATION.
        var headerSize = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
        return headerSize >= TelemetryPrefixSize && headerSize <= size && BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(4)) == pid
            ? new(BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(24)), BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(40)))
            : default;
    }

    private static string ReadImagePath(SafeProcessHandle handle)
    {
        int capacity = 1024;
        var buffer = new StringBuilder(capacity);
        if (QueryFullProcessImageName(handle, 0, buffer, ref capacity))
            return buffer.ToString();

        if (Marshal.GetLastWin32Error() != InsufficientBuffer)
            return "";

        capacity = 32768;
        buffer.EnsureCapacity(capacity);
        return QueryFullProcessImageName(handle, 0, buffer, ref capacity) ? buffer.ToString() : "";
    }

    private delegate int AppModelQuery(SafeProcessHandle process, ref uint length, StringBuilder? buffer);

    private static string ReadAppModelString(SafeProcessHandle handle, AppModelQuery query)
    {
        uint length = 0;
        if (query(handle, ref length, null) != InsufficientBuffer || length is 0 or > 1024)
            return "";

        var buffer = new StringBuilder((int)length);
        return query(handle, ref length, buffer) == 0 ? buffer.ToString() : "";
    }

    private static Dictionary<uint, HashSet<string>> ReadWindowAppIds()
    {
        var identities = new Dictionary<uint, HashSet<string>>();
        EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out var id);
            if (id != 0 && ReadWindowAppId(window) is { Length: > 0 } appId)
            {
                if (!identities.TryGetValue(id, out var ids))
                    identities[id] = ids = new(StringComparer.OrdinalIgnoreCase);
                ids.Add(appId);
            }
            return true;
        }, 0);
        return identities;
    }

    private static string ReadWindowAppId(IntPtr window)
    {
        IPropertyStore? store = null;
        var value = default(PropertyValue);
        try
        {
            if (SHGetPropertyStoreForWindow(window, in PropertyStoreId, out store) < 0 || store is null ||
                store.GetValue(in AppIdKey, out value) < 0 || value.Type != 31)
                return "";

            return Marshal.PtrToStringUni(value.Pointer) ?? "";
        }
        catch (COMException) { return ""; }
        finally
        {
            PropVariantClear(ref value);
            if (store is not null)
                Marshal.ReleaseComObject(store);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public UIntPtr DefaultHeap;
        public uint ModuleId;
        public uint Threads;
        public uint ParentId;
        public int Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Executable;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct PropertyKey(Guid FormatId, uint PropertyId);

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropertyValue
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public IntPtr Pointer;
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(in PropertyKey key, out PropertyValue value);
    }

    private delegate bool EnumWindowsCallback(IntPtr window, IntPtr context);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("api-ms-win-core-realtime-l1-1-1.dll", ExactSpelling = true)]
    private static extern void QueryInterruptTime(out ulong interruptTime);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtQueryInformationProcess(SafeProcessHandle process, int informationClass, [Out] byte[] information,
        uint informationLength, out uint returnedLength);

    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", SetLastError = true)]
    private static extern bool Process32First(SafeFileHandle snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", SetLastError = true)]
    private static extern bool Process32Next(SafeFileHandle snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inheritHandle, uint processId);

    [DllImport("kernel32.dll")]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(SafeProcessHandle handle, out long created, out long exited, out long kernel, out long user);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle handle, uint flags, StringBuilder image, ref int length);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetApplicationUserModelId(SafeProcessHandle process, ref uint length, StringBuilder? appId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackageFamilyName(SafeProcessHandle process, ref uint length, StringBuilder? packageFamily);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsCallback callback, IntPtr context);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("shell32.dll")]
    private static extern int SHGetPropertyStoreForWindow(IntPtr window, in Guid iid, [MarshalAs(UnmanagedType.Interface)] out IPropertyStore? store);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropertyValue value);
}
