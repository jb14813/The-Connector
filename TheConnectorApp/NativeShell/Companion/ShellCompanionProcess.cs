using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;

namespace TheConnectorApp.NativeShell.Companion;

internal sealed class ShellCompanionProcess : IAsyncDisposable
{
    private readonly TrustedCompanionInputs inputs;
    private readonly SafeProcessHandle parent;
    private readonly SafeProcessHandle child;
    private readonly SafeFileHandle job;
    private readonly Task exited;
    private readonly object stopLock = new();
    private Task? stopped;
    internal int ChildId { get; }
    internal long ChildCreationTime { get; }
    internal long ParentCreationTime { get; }
    internal ShellPipe Pipe { get; }

    private ShellCompanionProcess(TrustedCompanionInputs inputs, SafeProcessHandle parent, SafeProcessHandle child,
        SafeFileHandle job, ShellPipe pipe, SafeFileHandle thread)
    {
        this.inputs = inputs; this.parent = parent; this.child = child; this.job = job; Pipe = pipe;
        ChildId = checked((int)Native.GetProcessId(child));
        ChildCreationTime = Native.CreationTime(child); ParentCreationTime = Native.CreationTime(parent);
        // Capture retained identity before resume, but do not start a waiter
        // whose safe handle might be disposed by a failed resume cleanup.
        if (Native.ResumeThread(thread) == uint.MaxValue) throw Native.Error();
        exited = Task.Run(() => Native.WaitForSingleObject(child, uint.MaxValue));
    }

    internal static async Task<ShellCompanionProcess> StartAsync(TrustedCompanionInputs inputs, Guid contextId, Guid launchId, string displayToken, CancellationToken cancellationToken)
    {
        if (displayToken.Length is 0 or > 620 || displayToken.Length % 4 != 0 ||
            displayToken.Any(c => c is not (>= '0' and <= '9' or >= 'A' and <= 'F')))
            throw new ArgumentException("Invalid terminal display token.");
        var process = await Task.Run(() => CreateSuspendedAndResume(inputs, launchId, displayToken, cancellationToken), cancellationToken).ConfigureAwait(false);
        try
        {
            var authentication = process.Pipe.AuthenticateAsync(process.child, process.ChildCreationTime, contextId, cancellationToken);
            if (await Task.WhenAny(authentication, process.exited).ConfigureAwait(false) == process.exited) process.Pipe.Dispose();
            await authentication.ConfigureAwait(false);
            _ = process.WatchLifetimeAsync();
            return process;
        }
        catch { await process.StopAsync(null, Task.CompletedTask).ConfigureAwait(false); throw; }
    }

    private static ShellCompanionProcess CreateSuspendedAndResume(TrustedCompanionInputs inputs, Guid launchId, string displayToken, CancellationToken cancellationToken)
    {
        ShellPipe? pipe = null; SafeFileHandle? job = null; SafeProcessHandle? parent = null; SafeProcessHandle? child = null;
        SafeFileHandle? thread = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            pipe = ShellPipe.Create(launchId);
            job = Native.CreateJobObjectW(IntPtr.Zero, null);
            if (job.IsInvalid) throw Native.Error();
            var limits = new Native.JobLimits(); limits.Basic.LimitFlags = 0x2000; // KILL_ON_JOB_CLOSE, never broad process termination
            if (!Native.SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<Native.JobLimits>())) throw Native.Error();
            parent = Native.OpenProcess(0x101000, true, (uint)Environment.ProcessId); // query limited + synchronize only
            if (parent.IsInvalid) throw Native.Error();
            using var attributes = new Native.HandleAllowlist(parent);
            var startup = new Native.StartupInfoEx();
            startup.Info.Size = Marshal.SizeOf<Native.StartupInfoEx>(); startup.Attributes = attributes.Pointer;
            var command = new StringBuilder($"\"{inputs.ImagePath}\" --connector {pipe.Name} {launchId:D} {parent.DangerousGetHandle().ToInt64()} {displayToken}");
            if (!Native.CreateProcessW(inputs.ImagePath, command, IntPtr.Zero, IntPtr.Zero, true,
                0x00080004 | 0x08000000, IntPtr.Zero, Path.GetDirectoryName(inputs.ImagePath), ref startup, out var info)) throw Native.Error();
            child = new SafeProcessHandle(info.Process, true); thread = new SafeFileHandle(info.Thread, true);
            // The returned handle is authority. A failed assignment never resumes this child.
            if (!Native.AssignProcessToJobObject(job, child)) throw Native.Error();
            cancellationToken.ThrowIfCancellationRequested();
            return new ShellCompanionProcess(inputs, parent, child, job, pipe, thread);
        }
        catch
        {
            if (child is { IsInvalid: false }) { Native.TerminateProcess(child, 1); Native.WaitForSingleObject(child, uint.MaxValue); }
            pipe?.Dispose(); job?.Dispose(); child?.Dispose(); parent?.Dispose();
            throw;
        }
        finally { thread?.Dispose(); }
    }

    private async Task WatchLifetimeAsync()
    {
        await Task.WhenAny(exited, Pipe.Completion).ConfigureAwait(false);
        await StopAsync(null, Task.CompletedTask).ConfigureAwait(false);
    }

    internal Task StopAsync(ShellCompanionStopReason? reason, Task writerQuiesced)
    {
        ArgumentNullException.ThrowIfNull(writerQuiesced);
        lock (stopLock) return stopped ??= StopCoreAsync(reason, writerQuiesced);
    }

    private async Task StopCoreAsync(ShellCompanionStopReason? reason, Task writerQuiesced)
    {
        try
        {
            if (reason is not null && Pipe.IsAuthenticated && !exited.IsCompleted)
            {
                using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    // Quiescence shares this grace. Timeout cancels a blocked
                    // broker writer in finally; there is no preceding write wait.
                    await writerQuiesced.WaitAsync(grace.Token).ConfigureAwait(false);
                    var payload = new byte[4];
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(payload, (uint)reason.Value);
                    await Pipe.WriteAsync(new ShellFrameHeader(ShellFrameKind.CloseCompanion, 4, Pipe.LaunchId, Guid.Empty, 0, 0, 0, 0),
                        payload, grace.Token).ConfigureAwait(false);
                    await exited.WaitAsync(grace.Token).ConfigureAwait(false);
                }
                catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or SecurityException) { }
            }
        }
        finally
        {
            Pipe.Dispose(); // cancel blocked I/O; no dispatcher or UI callback
            job.Dispose(); // force only the owned job after the grace
            await exited.ConfigureAwait(false);
            child.Dispose(); parent.Dispose(); inputs.Dispose();
        }
    }

    public ValueTask DisposeAsync() => new(StopAsync(ShellCompanionStopReason.ApplicationExit, Task.CompletedTask));

    internal static class Native
    {
        internal static Win32Exception Error() => new(Marshal.GetLastWin32Error());
        internal static long CreationTime(SafeProcessHandle process)
        {
            if (!GetProcessTimes(process, out var creation, out _, out _, out _)) throw Error();
            return creation;
        }
        internal static void RequireLiveIdentity(SafeProcessHandle process, long creation, uint peer)
        {
            if (process.IsClosed || process.IsInvalid || peer == 0 || GetProcessId(process) != peer ||
                CreationTime(process) != creation || WaitForSingleObject(process, 0) != 258)
                throw new SecurityException("Terminal OS process identity mismatch.");
        }
        internal sealed class HandleAllowlist : IDisposable
        {
            internal IntPtr Pointer { get; private set; }
            private IntPtr values;
            private bool initialized;
            internal HandleAllowlist(SafeProcessHandle parent)
            {
                nuint size = 0; InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
                Pointer = Marshal.AllocHGlobal(checked((int)size));
                try
                {
                    if (!InitializeProcThreadAttributeList(Pointer, 1, 0, ref size)) throw Error();
                    initialized = true;
                    values = Marshal.AllocHGlobal(IntPtr.Size); Marshal.WriteIntPtr(values, parent.DangerousGetHandle());
                    if (!UpdateProcThreadAttribute(Pointer, 0, (IntPtr)0x20002, values, (nuint)IntPtr.Size, IntPtr.Zero, IntPtr.Zero)) throw Error();
                }
                catch { Dispose(); throw; }
            }
            public void Dispose()
            {
                if (Pointer != IntPtr.Zero)
                {
                    if (initialized) DeleteProcThreadAttributeList(Pointer);
                    Marshal.FreeHGlobal(Pointer); Pointer = IntPtr.Zero; initialized = false;
                }
                if (values != IntPtr.Zero) { Marshal.FreeHGlobal(values); values = IntPtr.Zero; }
            }
        }
        [StructLayout(LayoutKind.Sequential)] internal struct BasicLimits { internal long ProcessTime, JobTime; internal uint LimitFlags; internal nuint MinimumWorkingSet, MaximumWorkingSet; internal uint ActiveProcessLimit; internal nuint Affinity; internal uint PriorityClass, SchedulingClass; }
        [StructLayout(LayoutKind.Sequential)] internal struct IoCounters { internal ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes; }
        [StructLayout(LayoutKind.Sequential)] internal struct JobLimits { internal BasicLimits Basic; internal IoCounters Io; internal nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] internal struct StartupInfo { internal int Size; internal IntPtr Reserved, Desktop, Title; internal uint X, Y, XSize, YSize, XChars, YChars, Fill, Flags; internal ushort Show, ReservedSize; internal IntPtr ReservedBytes, StdInput, StdOutput, StdError; }
        [StructLayout(LayoutKind.Sequential)] internal struct StartupInfoEx { internal StartupInfo Info; internal IntPtr Attributes; }
        [StructLayout(LayoutKind.Sequential)] internal struct ProcessInfo { internal IntPtr Process, Thread; internal uint ProcessId, ThreadId; }
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint id);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern uint GetProcessId(SafeProcessHandle process);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool TerminateProcess(SafeProcessHandle process, uint code);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] internal static extern SafeFileHandle CreateJobObjectW(IntPtr security, string? name);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref JobLimits limits, uint size);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, uint flags, ref nuint size);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, nuint size, IntPtr previous, IntPtr returned);
        [DllImport("kernel32.dll")] private static extern void DeleteProcThreadAttributeList(IntPtr list);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] internal static extern bool CreateProcessW(string image, StringBuilder command, IntPtr processSecurity, IntPtr threadSecurity, bool inherit, uint flags, IntPtr environment, string? directory, ref StartupInfoEx startup, out ProcessInfo info);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern uint ResumeThread(SafeFileHandle thread);
    }
}
