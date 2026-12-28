using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AgentReview.Core.AzureDevOps;

/// <summary>
/// A Windows job holding Azure CLI and everything it starts. Members can't break away, and closing the job's last
/// handle, including when the app itself dies, ends every process still in it.
/// </summary>
internal sealed class AzureCliJob : IDisposable
{
    private const int ExtendedLimitInformation = 9;
    private const uint KillOnJobClose = 0x2000;

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [DllImport("kernel32", SetLastError = true)]
    private static safe extern nint CreateJobObjectW(nint attributes, nint name);

    [DllImport("kernel32", SetLastError = true)]
    private static safe extern bool SetInformationJobObject(SafeFileHandle job, int informationClass, in ExtendedLimits information, int length);

    [DllImport("kernel32", SetLastError = true)]
    private static safe extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    [DllImport("kernel32", SetLastError = true)]
    private static safe extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);

    private readonly SafeFileHandle _job;

    private AzureCliJob(SafeFileHandle job) => _job = job;

    /// <summary>Puts a suspended process into a new job, or returns null if it can't be contained.</summary>
    public static AzureCliJob? TryContain(SafeProcessHandle process)
    {
        var handle = CreateJobObjectW(0, 0);
        if (handle == 0)
            return null;
        var job = new SafeFileHandle(handle, ownsHandle: true);
        var limits = new ExtendedLimits { LimitFlags = KillOnJobClose };
        if (SetInformationJobObject(job, ExtendedLimitInformation, limits, Marshal.SizeOf<ExtendedLimits>())
            && AssignProcessToJobObject(job, process))
        {
            return new(job);
        }

        job.Dispose();
        return null;
    }

    /// <summary>Ends every process in the job.</summary>
    public void Terminate() => TerminateJobObject(_job, 1);

    public void Dispose() => _job.Dispose();
}
