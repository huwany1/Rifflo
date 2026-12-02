using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

internal static class ProcessIntegrity
{
    private const uint QueryLimitedInformation = 0x1000;
    private const uint QueryToken = 0x0008;

    public static object Read(int pid)
    {
        using var process = Process.GetProcessById(pid);
        using var handle = OpenProcess(QueryLimitedInformation, false, pid);
        if (handle.IsInvalid)
            throw new Win32Exception(Marshal.GetLastWin32Error());

        var path = new StringBuilder(32768);
        var pathLength = path.Capacity;
        if (!QueryFullProcessImageName(handle, 0, path, ref pathLength) || !OpenProcessToken(handle, QueryToken, out var token))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        using (token)
        {
            var userSid = ReadToken(token, 1, pointer => new SecurityIdentifier(Marshal.ReadIntPtr(pointer)).Value);
            var elevation = ReadToken(token, 20, pointer => Marshal.ReadInt32(pointer) != 0);
            var integrityRid = ReadToken(token, 25, pointer =>
            {
                var sid = Marshal.ReadIntPtr(pointer);
                var count = Marshal.ReadByte(sid, 1);
                return Marshal.ReadInt32(sid, 8 + (count - 1) * sizeof(int));
            });
            return new { pid, process.SessionId, userSid, elevated = elevation, integrityRid, integritySid = $"S-1-16-{integrityRid}", imagePath = path.ToString() };
        }
    }

    private static T ReadToken<T>(SafeAccessTokenHandle token, int tokenClass, Func<nint, T> read)
    {
        GetTokenInformation(token, tokenClass, 0, 0, out int size);
        if (size == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error());

        nint buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!GetTokenInformation(token, tokenClass, buffer, size, out _))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return read(buffer);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inheritHandle, int pid);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle handle, uint flags, StringBuilder path, ref int length);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int tokenClass, nint buffer,
        int size, out int requiredSize);
}
