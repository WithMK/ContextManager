using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ContextManager.Api;

/// <summary>A private Windows job closes the managed model if the API crashes.</summary>
internal sealed class ChildJob(SafeFileHandle handle) : IDisposable
{
    public static ChildJob Create()
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
            throw new PlatformNotSupportedException("Managed llama-server requires Windows x64.");
        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        const int extendedLimitInformation = 9;
        const uint killOnJobClose = 0x2000;
        var info = new Limits { LimitFlags = killOnJobClose };
        if (!SetInformationJobObject(job, extendedLimitInformation, ref info, Marshal.SizeOf<Limits>()))
        {
            var error = Marshal.GetLastWin32Error();
            job.Dispose();
            throw new Win32Exception(error);
        }
        return new ChildJob(job);
    }

    public void Attach(Process child)
    {
        if (!AssignProcessToJobObject(handle, child.SafeHandle))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    public void Dispose() => handle.Dispose();

    // Win64 JOBOBJECT_EXTENDED_LIMIT_INFORMATION. All other fields remain zero.
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct Limits
    {
        [FieldOffset(16)] public uint LimitFlags;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateJobObjectW(IntPtr security, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int type, ref Limits info, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
}
