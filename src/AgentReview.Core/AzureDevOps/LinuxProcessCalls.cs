using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AgentReview.Core.AzureDevOps;

/// <summary>
/// The Linux calls the Azure CLI helper uses to contain everything Azure CLI starts. Processes are only ever signaled
/// through an open <c>/proc/&lt;pid&gt;</c> directory, which stays bound to the process it was opened for, so a
/// recycled process ID can never redirect a signal to an unrelated process.
/// </summary>
internal class LinuxProcessCalls
{
    internal static readonly LinuxProcessCalls Instance = new();

    internal const int Interrupted = 4, NoChildren = 10, NoSuchProcess = 3, NotPermitted = 1, AccessDenied = 13, BadDescriptor = 9;
    internal const int Kill = 9;
    private const int ChildSignal = 17, SetChildSubreaper = 36, GetChildSubreaper = 37, PidfdSendSignal = 424;
    private const int ReadOnlyCloseOnExec = 0x80000, DuplicateCloseOnExec = 1030, GetDescriptorFlags = 1, SetDescriptorFlags = 2, CloseOnExec = 1;
    private const int AllChildren = 0, Exited = 4, NoHang = 1, SpawnSetSignalMask = 8;

    [DllImport("libc", SetLastError = true)]
    private static safe extern nint signal(int signal, nint handler);

    [DllImport("libc", SetLastError = true)]
    private static safe extern int prctl(int option, nuint argument, nuint unused3, nuint unused4, nuint unused5);

    [DllImport("libc", EntryPoint = "prctl", SetLastError = true)]
    private static safe extern int prctl_get(int option, out int value, nuint unused3, nuint unused4, nuint unused5);

    [DllImport("libc", SetLastError = true)]
    private static safe extern nint syscall(nint number, SafeFileHandle descriptor, nint signal, nint info, nint flags);

    [DllImport("libc", SetLastError = true)]
    private static safe extern int open(string path, int flags, int mode);

    [DllImport("libc", SetLastError = true)]
    private static safe extern int openat(SafeFileHandle directory, string path, int flags, int mode);

    [DllImport("libc", SetLastError = true)]
    private static safe extern nint read(int descriptor, byte[] buffer, nint count);

    [DllImport("libc", SetLastError = true)]
    private static safe extern nint write(int descriptor, byte[] buffer, nint count);

    [DllImport("libc", SetLastError = true)]
    private static safe extern int close(int descriptor);

    [DllImport("libc", SetLastError = true)]
    private static safe extern int fcntl(int descriptor, int command, int argument);

    [DllImport("libc", SetLastError = true)]
    private static safe extern int pipe2([Out] int[] descriptors, int flags);

    [DllImport("libc", SetLastError = true)]
    private static safe extern int poll([In, Out] PollDescriptor[] descriptors, nuint count, int timeout);

    [DllImport("libc", SetLastError = true)]
    private static safe extern int waitid(int type, int id, [Out] byte[] info, int options);

    [DllImport("libc", SetLastError = true)]
    private static safe extern int access(string path, int mode);

    [DllImport("libc")]
    private static safe extern int getpid();

    [DllImport("libc")]
    private static safe extern int posix_spawn(out int pid, string path, byte[] fileActions, byte[] attributes,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPStr)] string?[] arguments,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPStr)] string?[] environment);

    [DllImport("libc")]
    private static safe extern int posix_spawn_file_actions_init(byte[] fileActions);

    [DllImport("libc")]
    private static safe extern int posix_spawn_file_actions_destroy(byte[] fileActions);

    [DllImport("libc")]
    private static safe extern int posix_spawn_file_actions_addopen(byte[] fileActions, int descriptor, string path, int flags, int mode);

    [DllImport("libc")]
    private static safe extern int posix_spawn_file_actions_adddup2(byte[] fileActions, int descriptor, int target);

    [DllImport("libc")]
    private static safe extern int posix_spawnattr_init(byte[] attributes);

    [DllImport("libc")]
    private static safe extern int posix_spawnattr_destroy(byte[] attributes);

    [DllImport("libc")]
    private static safe extern int posix_spawnattr_setflags(byte[] attributes, short flags);

    [DllImport("libc")]
    private static safe extern int posix_spawnattr_setsigmask(byte[] attributes, byte[] mask);

    [DllImport("libc")]
    private static safe extern int sigemptyset(byte[] set);

    [StructLayout(LayoutKind.Sequential)]
    internal struct PollDescriptor
    {
        public int Descriptor;
        public short Events;
        public short ReturnedEvents;
    }

    internal static int Error => Marshal.GetLastPInvokeError();

    internal virtual int CurrentProcessId => getpid();

    /// <summary>Whether <paramref name="path"/> is a file the current user may execute.</summary>
    internal static bool IsExecutable(string path) => File.Exists(path) && access(path, 1) == 0;

    /// <summary>Restores the default SIGCHLD action, without which exited children would never be waitable.</summary>
    internal virtual bool ResetChildSignal() => signal(ChildSignal, 0) != -1 && signal(ChildSignal, 0) == 0;

    /// <summary>Makes this process inherit every orphaned descendant, so none can escape by detaching.</summary>
    internal virtual bool BecomeSubreaper() =>
        prctl(SetChildSubreaper, 1, 0, 0, 0) == 0 && prctl_get(GetChildSubreaper, out var value, 0, 0, 0) == 0 && value == 1;

    /// <summary>What <c>/proc/self</c> names, which is this process's ID only if /proc belongs to its PID namespace.</summary>
    internal virtual string? ProcessDirectoryTarget() => new FileInfo("/proc/self").LinkTarget;

    /// <summary>Opens a process's <c>/proc</c> directory, or returns null with the error if it can't be.</summary>
    internal virtual SafeFileHandle? OpenProcess(int pid, out int error)
    {
        var descriptor = open($"/proc/{pid.ToString(System.Globalization.CultureInfo.InvariantCulture)}", ReadOnlyCloseOnExec, 0);
        error = descriptor < 0 ? Error : 0;
        return descriptor < 0 ? null : new SafeFileHandle(descriptor, ownsHandle: true);
    }

    /// <summary>Sends <paramref name="signal"/> to the process <paramref name="process"/> was opened for, returning 0 or the error.</summary>
    internal virtual int Signal(SafeFileHandle process, int signal) => syscall(PidfdSendSignal, process, signal, 0, 0) == 0 ? 0 : Error;

    /// <summary>The parent process ID of the process <paramref name="process"/> was opened for, or null if it's gone.</summary>
    internal virtual int? ParentOf(SafeFileHandle process)
    {
        var descriptor = openat(process, "stat", ReadOnlyCloseOnExec, 0);
        if (descriptor < 0)
            return null;
        try
        {
            var buffer = new byte[1024];
            var length = read(descriptor, buffer, buffer.Length);
            if (length <= 0)
                return null;
            // The command name can contain spaces and parentheses, so fields are counted from the last ')'.
            var fields = Encoding.ASCII.GetString(buffer, 0, (int)length);
            var rest = fields[(fields.LastIndexOf(')') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return rest.Length > 1 && int.TryParse(rest[1], System.Globalization.CultureInfo.InvariantCulture, out var parent) ? parent : null;
        }
        finally
        {
            close(descriptor);
        }
    }

    /// <summary>
    /// Starts <paramref name="arguments"/>[0] with standard input from /dev/null, the given output descriptors as its
    /// standard output and error, <paramref name="status"/> as descriptor 3, and no blocked signals. Returns 0 or the error.
    /// </summary>
    internal virtual int Spawn(string path, IReadOnlyList<string> arguments, int output, int errors, int status)
    {
        var fileActions = new byte[1024];
        var attributes = new byte[1024];
        var mask = new byte[256];
        if (posix_spawn_file_actions_init(fileActions) is not 0 and var initError)
            return initError;
        try
        {
            if (posix_spawnattr_init(attributes) is not 0 and var attributeError)
                return attributeError;
            try
            {
                int result;
                if ((result = posix_spawn_file_actions_addopen(fileActions, 0, "/dev/null", 0, 0)) != 0
                    || (result = posix_spawn_file_actions_adddup2(fileActions, output, 1)) != 0
                    || (result = posix_spawn_file_actions_adddup2(fileActions, errors, 2)) != 0
                    || (result = posix_spawn_file_actions_adddup2(fileActions, status, 3)) != 0
                    || (result = sigemptyset(mask)) != 0
                    || (result = posix_spawnattr_setsigmask(attributes, mask)) != 0
                    || (result = posix_spawnattr_setflags(attributes, SpawnSetSignalMask)) != 0)
                {
                    return result == -1 ? Error : result;
                }

                string?[] environment = [.. Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                    .Select(entry => $"{entry.Key}={entry.Value}"), null];
                return posix_spawn(out _, path, fileActions, attributes, [.. arguments, null], environment);
            }
            finally
            {
                posix_spawnattr_destroy(attributes);
            }
        }
        finally
        {
            posix_spawn_file_actions_destroy(fileActions);
        }
    }
    /// <summary>Creates a close-on-exec pipe whose descriptors are above 3, so neither can collide with a spawned process's descriptor 3.</summary>
    internal static (int Read, int Write) Pipe()
    {
        var descriptors = new int[2];
        if (pipe2(descriptors, ReadOnlyCloseOnExec) != 0)
            throw new IOException("A pipe couldn't be created.");
        return (Raise(descriptors[0]), Raise(descriptors[1]));
    }

    private static int Raise(int descriptor)
    {
        var raised = fcntl(descriptor, DuplicateCloseOnExec, 10);
        close(descriptor);
        return raised >= 0 ? raised : throw new IOException("A pipe couldn't be created.");
    }

    /// <summary>
    /// Makes sure no descriptor above standard error can be inherited by a spawned process: with <paramref name="mark"/>
    /// it sets close-on-exec on each, otherwise it only checks. Returns 0, or nonzero if the descriptors couldn't be
    /// listed, one couldn't be marked, or (when checking) one isn't marked. A descriptor that closed meanwhile is skipped.
    /// </summary>
    internal virtual int SealAboveStandardError(bool mark)
    {
        string[] entries;
        try
        {
            // Every entry is a symbolic link; listing by file type would follow them and skip descriptors open on directories.
            entries = [.. Directory.EnumerateFileSystemEntries("/proc/self/fd")];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return -1;
        }

        foreach (var entry in entries)
        {
            if (!int.TryParse(Path.GetFileName(entry), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var descriptor))
                return -1;
            if (descriptor <= 2)
                continue;
            var flags = fcntl(descriptor, GetDescriptorFlags, 0);
            if (flags < 0)
            {
                if (Error is var error and not BadDescriptor)
                    return error;
                continue;
            }

            if ((flags & CloseOnExec) != 0)
                continue;
            if (!mark)
                return -1;
            if (fcntl(descriptor, SetDescriptorFlags, flags | CloseOnExec) != 0 && Error is var markError and not BadDescriptor)
                return markError;
        }

        return 0;
    }

    internal static void Close(int descriptor) => close(descriptor);

    /// <summary>Reads into <paramref name="buffer"/>, returning the byte count, 0 at end of file, or -1 on an error other than an interruption.</summary>
    internal static int Read(int descriptor, byte[] buffer)
    {
        while (true)
        {
            var length = read(descriptor, buffer, buffer.Length);
            if (length >= 0 || Error != Interrupted)
                return (int)length;
        }
    }

    internal static bool WriteAll(int descriptor, byte[] data)
    {
        var written = 0;
        while (written < data.Length)
        {
            var length = write(descriptor, data[written..], data.Length - written);
            if (length < 0 && Error == Interrupted)
                continue;
            if (length <= 0)
                return false;
            written += (int)length;
        }

        return true;
    }

    internal static int Poll(PollDescriptor[] descriptors, int timeoutMilliseconds)
    {
        var result = poll(descriptors, (nuint)descriptors.Length, timeoutMilliseconds);
        if (result >= 0)
            return result;
        return Error == Interrupted ? 0 : throw new IOException("Descriptors couldn't be polled.");
    }

    /// <summary>
    /// Reaps every exited child without blocking. Returns true once no children remain at all; false while some are
    /// still running.
    /// </summary>
    internal virtual bool ReapExited()
    {
        var info = new byte[128];
        while (true)
        {
            Array.Clear(info);
            if (waitid(AllChildren, 0, info, Exited | NoHang) != 0)
            {
                var error = Error;
                if (error == Interrupted)
                    continue;
                return error == NoChildren ? true : throw new IOException("Children couldn't be reaped.");
            }

            // With WNOHANG, a zero si_pid means children exist but none has exited.
            if (BitConverter.ToInt32(info, 16) == 0)
                return false;
        }
    }
}
