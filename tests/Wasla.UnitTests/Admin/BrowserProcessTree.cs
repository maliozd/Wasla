using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Wasla.UnitTests.Admin;

/// <summary>One process of a browser start, as cleanup sees it.</summary>
internal interface IBrowserProcess
{
    int Id { get; }

    string Name { get; }

    /// <summary>The process is gone: Windows has finished tearing it down and released its handles and files.</summary>
    bool HasExited { get; }

    /// <summary>
    /// The process runs no more code: it has an exit code, although Windows may still be tearing it down (under load
    /// this took longer than ten seconds). True whenever <see cref="HasExited"/> is.
    /// </summary>
    bool HasStopped { get; }

    /// <summary>Terminates this process only. A process that has already stopped is not an error.</summary>
    void Terminate();
}

/// <summary>
/// The processes one browser start owns: the process the driver started and its descendants. A process is never
/// chosen by its name or command line, so another browser, Edge window or WebView2 host is never part of it.
/// </summary>
internal interface IBrowserProcessTree : IDisposable
{
    /// <summary>Starts tracking descendants created since the last call and returns every tracked process, the started one first.</summary>
    IReadOnlyList<IBrowserProcess> Refresh();

    /// <summary>Kills the started process and its descendants in one call. Throws when a process refuses, for example while it is already exiting.</summary>
    void KillTree();
}

/// <summary>One row of a process snapshot.</summary>
internal readonly record struct ProcessEntry(int Id, int ParentId, string Name);

/// <summary>
/// The job object a browser start is placed in. Windows puts a process that a member creates in the job as well, so a
/// member stays known however the processes between it and the started one end. Membership belongs to the process
/// object, not to its id.
/// </summary>
internal interface IProcessJob : IDisposable
{
    /// <summary>
    /// The ids of the job's processes now. An id may pass to an unrelated process as soon as its process exits, and a
    /// process that is exiting may be left out. Throws <see cref="Win32Exception"/> when Windows refuses to list them, or
    /// they do not fit the bounded buffer.
    /// </summary>
    IReadOnlySet<int> ProcessIds();

    /// <summary>Whether the opened process is in the job. Its handle pins it, so its id cannot have passed to another process.</summary>
    bool Contains(BrowserProcessTree.TrackedProcess process);
}

/// <summary>
/// Tracks the processes a browser start created, from the started process down. A descendant is a process whose parent
/// is tracked and which was created no earlier than that parent, or a member of the job the started process was placed
/// in. An open handle is held to every tracked process, so its id cannot pass to an unrelated process while it is
/// tracked. A candidate is confirmed only after its handle is open: a process id from a snapshot or from the job may
/// already have been reused when it is opened, so the opened process itself must be in the job, or a second snapshot,
/// taken while the handle pins it, must still show the tracked parent.
/// <para>
/// The job is what finds a descendant whose parent exited before any snapshot listed that parent (WAS-105): its parent
/// id then names no tracked process, but Windows has put it in the job. The parent ids still decide for a process
/// outside the job: one the started process created before it was placed in the job (Process.Start returns a process
/// that already runs, so <see cref="Track"/> places it at once, which makes this unlikely but cannot rule it out), and
/// one created to break away from the job, which the job allows so the browser runs as it would outside it. Such a
/// process whose parent exits unseen is still missed. The job sets no other limit, and closing it ends no process. When
/// Windows refuses to list the job's members, the parent ids decide alone until a later pass can list them again.
/// </para>
/// On other platforms only the started process is tracked and <see cref="KillTree"/> reaches the rest.
/// </summary>
internal sealed class BrowserProcessTree : IBrowserProcessTree
{
    private static readonly IReadOnlySet<int> NoIds = new HashSet<int>();

    private readonly Action _killTree;
    private readonly Func<IReadOnlyList<ProcessEntry>> _snapshot;
    private readonly Func<int, string, TrackedProcess?> _open;
    private readonly IProcessJob? _job;
    private readonly List<TrackedProcess> _tracked = [];

    /// <summary>Tests substitute the snapshot, the way a process is opened and the job.</summary>
    internal BrowserProcessTree(
        TrackedProcess started, Action killTree, Func<IReadOnlyList<ProcessEntry>> snapshot, Func<int, string, TrackedProcess?> open,
        IProcessJob? job = null)
    {
        _killTree = killTree;
        _snapshot = snapshot;
        _open = open;
        _job = job;
        _tracked.Add(started);
    }

    /// <summary>Tracks <paramref name="started"/>, which the caller no longer disposes, and the processes it creates.</summary>
    public static BrowserProcessTree Track(Process started, string name)
    {
        // Elsewhere only the started process is tracked, so the runtime's own tree kill has to find the rest.
        if (!OperatingSystem.IsWindows())
            return new(new StartedProcess(started, name), () => started.Kill(entireProcessTree: true), () => [], (_, _) => null);

        // First, so the process has had as little time as possible to create a process outside the job.
        var job = ProcessJob.TryPlace(started);
        BrowserProcessTree? tree = null;
        tree = new(new StartedProcess(started, name), () => tree!.TerminateTracked(), Native.Snapshot, DescendantProcess.TryOpen, job);
        return tree;
    }

    public IReadOnlyList<IBrowserProcess> Refresh()
    {
        var snapshot = _snapshot();
        var rejected = new HashSet<int>();
        while (true)
        {
            // Read after the snapshot: a member the snapshot does not list yet is found by a later pass or refresh.
            var members = JobMembers();
            var candidates = new List<Candidate>();
            var added = false;
            try
            {
                foreach (var (id, parentId, name) in snapshot)
                {
                    if (rejected.Contains(id) || _tracked.Any(p => p.Id == id))
                        continue;
                    var parentCreated = _tracked.FirstOrDefault(p => p.Id == parentId)?.CreatedAt;
                    var listed = members.Contains(id);
                    if (parentCreated is null && !listed)
                        continue;
                    if (_open(id, name) is { } child)
                        candidates.Add(new Candidate(child, parentId, parentCreated, listed));
                }

                if (candidates.Count == 0)
                    return [.. _tracked];

                // The handles now pin the opened processes, so this snapshot shows their real parents. It also lists any
                // children of the processes added below, for the next pass.
                snapshot = _snapshot();
                var parents = snapshot.GroupBy(e => e.Id).ToDictionary(g => g.Key, g => g.First().ParentId);
                foreach (var candidate in candidates)
                {
                    if (!IsOurs(candidate, parents))
                    {
                        rejected.Add(candidate.Child.Id);
                        continue;
                    }

                    _tracked.Add(candidate.Child);
                    added = true;
                }
            }
            finally
            {
                // Only a handle the tree now tracks stays open: a rejected candidate's, and every candidate's when the
                // verification snapshot throws, is released here.
                foreach (var candidate in candidates)
                {
                    if (!_tracked.Contains(candidate.Child))
                        candidate.Child.Dispose();
                }
            }

            if (!added)
                return [.. _tracked];
        }
    }

    /// <summary>
    /// The job's member ids, or none when Windows refuses to list them: the parent ids then decide alone for this pass,
    /// as they do without a job, and the next pass asks the job again.
    /// </summary>
    private IReadOnlySet<int> JobMembers()
    {
        if (_job is null)
            return NoIds;
        try
        {
            return _job.ProcessIds();
        }
        catch (Win32Exception)
        {
            return NoIds;
        }
    }

    /// <summary>The most ids one listing of the job makes room for. A browser start has tens of processes.</summary>
    internal const int MaxJobProcessIds = 1024;

    /// <summary>
    /// Lists a job's process ids through <paramref name="query"/>, which fills a buffer of the given size the way
    /// QueryInformationJobObject fills JOBOBJECT_BASIC_PROCESS_ID_LIST and returns the Win32 error, 0 when the list fit.
    /// Tests substitute Windows' answers. Throws <see cref="Win32Exception"/> when Windows refuses, or still needs more
    /// room than <see cref="MaxJobProcessIds"/>.
    /// </summary>
    internal static IReadOnlySet<int> ReadJobProcessIds(Func<IntPtr, int, int> query)
    {
        // Two 32-bit counts (processes in the job, ids returned), then one pointer-sized id per process.
        var capacity = 16;
        while (true)
        {
            var size = 8 + capacity * IntPtr.Size;
            var list = Marshal.AllocHGlobal(size);
            try
            {
                var error = query(list, size);
                if (error == 0)
                {
                    // The whole list, even with fewer ids than the job's count: Windows still counts a member that is
                    // exiting after it stops listing it. Asking again cannot list that member: doubling the buffer for it
                    // on every answer ended in OutOfMemoryException.
                    var returned = Marshal.ReadInt32(list, 4);
                    var ids = new HashSet<int>(returned);
                    for (var i = 0; i < returned; i++)
                        ids.Add((int)Marshal.ReadIntPtr(list, 8 + i * IntPtr.Size));
                    return ids;
                }

                if (error != Native.MoreData)
                    throw new Win32Exception(error, "The processes of the browser's job could not be listed.");
                // The job gained processes since the size was chosen; Windows has written their count.
                if (capacity >= MaxJobProcessIds)
                    throw new Win32Exception(error, $"The browser's job still had more than {MaxJobProcessIds} processes to list.");
                var inJob = Marshal.ReadInt32(list, 0);
                capacity = Math.Min(Math.Max(capacity * 2, inJob + 16), MaxJobProcessIds);
            }
            finally
            {
                Marshal.FreeHGlobal(list);
            }
        }
    }

    /// <summary>
    /// A member of the job is ours whatever became of its parents, and needs no creation time: only the started process
    /// and the processes members created after it was placed in the job are members. Otherwise the process is ours only as
    /// the child of a tracked process. It is not when its id passed to another process before it was opened, or when it is
    /// older than its supposed parent, which means it got that parent id from an earlier, unrelated process; without a
    /// creation time that cannot be ruled out. Edge creates its first children within the same clock tick as itself, so an
    /// equal creation time is its own.
    /// </summary>
    private bool IsOurs(Candidate candidate, Dictionary<int, int> parents)
    {
        if (candidate.Listed && _job!.Contains(candidate.Child))
            return true;
        return candidate.ParentCreated is { } parentCreated
            && parents.TryGetValue(candidate.Child.Id, out var actualParent) && actualParent == candidate.ParentId
            && candidate.Child.CreatedAt is { } created && created >= parentCreated;
    }

    /// <summary>An opened process that may be the browser's: listed by the job, or a child of a tracked process.</summary>
    private readonly record struct Candidate(TrackedProcess Child, int ParentId, long? ParentCreated, bool Listed);

    public void KillTree() => _killTree();

    /// <summary>
    /// Terminates every tracked process through its own handle, the started one first so it creates no more children.
    /// Process.Kill(entireProcessTree) is not used: it opens and queries every process on the machine once per
    /// descendant, synchronously, which under load took longer than the whole cleanup may (about 20 s), and it would
    /// look for descendants a second time when this tree already knows them.
    /// </summary>
    internal void TerminateTracked()
    {
        List<Exception>? failures = null;
        foreach (var process in _tracked)
        {
            try
            {
                if (!process.HasStopped)
                    process.Terminate();
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                (failures ??= []).Add(ex);
            }
        }

        if (failures is not null)
            throw new AggregateException("Not every browser process could be terminated.", failures);
    }

    public void Dispose()
    {
        foreach (var process in _tracked)
            process.Dispose();
        _tracked.Clear();
        _job?.Dispose();
    }

    /// <summary>
    /// A handle that only observes whether a process has exited, opened while the process is tracked so its id still
    /// names it. Tests use it to check processes after the tree has been disposed.
    /// </summary>
    public static ProcessWatch Watch(IBrowserProcess process)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Process watches use Windows process handles.");
        var handle = Native.OpenProcess(Native.Synchronize | Native.QueryLimitedInformation, false, process.Id);
        if (handle.IsInvalid)
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Process {process.Id} ({process.Name}) could not be opened.");
        return new ProcessWatch(process.Id, process.Name, handle);
    }

    /// <summary>A process with the creation time that ties it to its parent, and the handle that keeps its id its own.</summary>
    internal abstract class TrackedProcess : IBrowserProcess, IDisposable
    {
        public abstract int Id { get; }

        public abstract string Name { get; }

        /// <summary>Creation time as a Windows file time; null when it could not be read.</summary>
        public abstract long? CreatedAt { get; }

        public abstract bool HasExited { get; }

        public abstract bool HasStopped { get; }

        public abstract void Terminate();

        public abstract void Dispose();
    }

    private sealed class StartedProcess(Process process, string name) : TrackedProcess
    {
        // Without it no descendant can be verified, and cleanup relies on KillTree alone; tracking itself must not fail.
        private readonly long? _createdAt = ReadCreationTime(process);

        public override int Id { get; } = process.Id;

        public override string Name => name;

        public override long? CreatedAt => _createdAt;

        // Process.HasExited is true once an exit code is set, while a terminated process may still be tearing down and
        // holding files; only a signaled handle means it is gone.
        public override bool HasExited
        {
            get
            {
                try { return OperatingSystem.IsWindows() ? Native.HasExited(process.SafeHandle) : process.HasExited; }
                catch (InvalidOperationException) { return true; }
            }
        }

        public override bool HasStopped
        {
            get
            {
                try { return OperatingSystem.IsWindows() ? Native.HasStopped(process.SafeHandle) : process.HasExited; }
                catch (InvalidOperationException) { return true; }
            }
        }

        // Process.Kill returns quietly once the process has exited and throws while it is still exiting.
        public override void Terminate() => process.Kill();

        public override void Dispose() => process.Dispose();

        private static long? ReadCreationTime(Process process)
        {
            if (!OperatingSystem.IsWindows())
                return null;
            try { return Native.CreationTime(process.SafeHandle); }
            catch (InvalidOperationException) { return null; }
        }
    }

    private sealed class DescendantProcess : TrackedProcess
    {
        private readonly SafeProcessHandle _handle;

        private DescendantProcess(int id, string name, SafeProcessHandle handle)
        {
            Id = id;
            Name = name;
            _handle = handle;
            CreatedAt = Native.CreationTime(handle);
        }

        public override int Id { get; }

        public override string Name { get; }

        public override long? CreatedAt { get; }

        public override bool HasExited => Native.HasExited(_handle);

        public override bool HasStopped => Native.HasStopped(_handle);

        public override void Terminate() => Native.Terminate(_handle, Id);

        public override void Dispose() => _handle.Dispose();

        public bool IsIn(SafeFileHandle job) => Native.IsInJob(_handle, job);

        /// <summary>Null when the process has already gone or cannot be opened, in which case it cannot be verified as ours.</summary>
        public static DescendantProcess? TryOpen(int id, string name)
        {
            var handle = Native.OpenProcess(Native.Synchronize | Native.QueryLimitedInformation | Native.TerminateAccess, false, id);
            if (handle.IsInvalid)
            {
                handle.Dispose();
                // Without terminate access the process can still be watched, and Terminate reports the refusal.
                handle = Native.OpenProcess(Native.Synchronize | Native.QueryLimitedInformation, false, id);
            }

            if (!handle.IsInvalid)
                return new DescendantProcess(id, name, handle);
            handle.Dispose();
            return null;
        }
    }

    /// <summary>
    /// A job of the started process's own. It allows breaking away and sets no other limit, so the browser runs as it would
    /// outside it, and closing it ends no process.
    /// </summary>
    private sealed class ProcessJob : IProcessJob
    {
        private readonly SafeFileHandle _handle;

        private ProcessJob(SafeFileHandle handle) => _handle = handle;

        /// <summary>
        /// Null when Windows refuses, for example because the process has already exited; the tree then follows parent
        /// ids alone, as tracking must not fail.
        /// </summary>
        public static ProcessJob? TryPlace(Process process)
        {
            var handle = Native.CreateJobObject(IntPtr.Zero, null);
            try
            {
                if (!handle.IsInvalid && Native.AllowBreakaway(handle) && Native.AssignProcessToJobObject(handle, process.SafeHandle))
                    return new ProcessJob(handle);
            }
            catch (InvalidOperationException)
            {
                // The process object no longer has a handle.
            }

            handle.Dispose();
            return null;
        }

        public IReadOnlySet<int> ProcessIds() => ReadJobProcessIds((list, size) => Native.QueryJobProcessIds(_handle, list, size));

        public bool Contains(TrackedProcess process) => process is DescendantProcess descendant && descendant.IsIn(_handle);

        public void Dispose() => _handle.Dispose();
    }

    internal sealed class ProcessWatch(int id, string name, SafeProcessHandle handle) : IDisposable
    {
        public int Id => id;

        public string Name => name;

        public bool HasExited => Native.HasExited(handle);

        /// <summary>Runs no more code, although Windows may still be tearing it down.</summary>
        public bool HasStopped => Native.HasStopped(handle);

        public void Dispose() => handle.Dispose();

        public override string ToString() => $"{name} {id}";
    }

    private static class Native
    {
        public const uint TerminateAccess = 0x0001;
        public const uint QueryLimitedInformation = 0x1000;
        public const uint Synchronize = 0x00100000;

        private const uint SnapProcess = 0x00000002;
        private const uint WaitObject0 = 0;
        private const int StillActive = 259;
        private const int JobObjectBasicProcessIdList = 3;
        private const int JobObjectExtendedLimitInformationClass = 9;
        private const uint JobLimitBreakawayOk = 0x00000800;
        public const int MoreData = 234;

        public static IReadOnlyList<ProcessEntry> Snapshot()
        {
            using var snapshot = CreateToolhelp32Snapshot(SnapProcess, 0);
            if (snapshot.IsInvalid)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "The process snapshot could not be taken.");
            var entries = new List<ProcessEntry>();
            var entry = new ProcessEntry32 { Size = (uint)Marshal.SizeOf<ProcessEntry32>() };
            for (var more = Process32First(snapshot, ref entry); more; more = Process32Next(snapshot, ref entry))
                entries.Add(new ProcessEntry((int)entry.ProcessId, (int)entry.ParentProcessId, entry.ExeFile));
            return entries;
        }

        public static long? CreationTime(SafeProcessHandle handle) =>
            GetProcessTimes(handle, out var created, out _, out _, out _) ? created : null;

        public static bool HasExited(SafeProcessHandle handle) => WaitForSingleObject(handle, 0) == WaitObject0;

        // An exit code other than STILL_ACTIVE is set when termination starts, before the process object is signaled.
        public static bool HasStopped(SafeProcessHandle handle) =>
            HasExited(handle) || (GetExitCodeProcess(handle, out var exitCode) && exitCode != StillActive);

        public static void Terminate(SafeProcessHandle handle, int id)
        {
            if (TerminateProcess(handle, 1))
                return;
            var error = Marshal.GetLastWin32Error();
            // Access is denied once the process has exited; that is the result cleanup wants.
            if (GetExitCodeProcess(handle, out var exitCode) && exitCode != StillActive)
                return;
            throw new Win32Exception(error, $"Process {id} could not be terminated.");
        }

        /// <summary>Lets a member create a process outside the job when it asks to, as it could outside it.</summary>
        public static bool AllowBreakaway(SafeFileHandle job)
        {
            var limits = new JobObjectExtendedLimitInformation();
            limits.BasicLimitInformation.LimitFlags = JobLimitBreakawayOk;
            return SetInformationJobObject(job, JobObjectExtendedLimitInformationClass, ref limits, Marshal.SizeOf<JobObjectExtendedLimitInformation>());
        }

        /// <summary>False also when membership cannot be read; the process is then not taken for a member.</summary>
        public static bool IsInJob(SafeProcessHandle process, SafeFileHandle job) =>
            IsProcessInJob(process, job, out var member) && member;

        /// <summary>Fills <paramref name="list"/> with the job's process id list; the Win32 error, or 0 when the list fit.</summary>
        public static int QueryJobProcessIds(SafeFileHandle job, IntPtr list, int size) =>
            QueryInformationJobObject(job, JobObjectBasicProcessIdList, list, size, IntPtr.Zero) ? 0 : Marshal.GetLastWin32Error();

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectBasicLimitInformation
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectExtendedLimitInformation
        {
            public JobObjectBasicLimitInformation BasicLimitInformation;
            public IoCounters IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ProcessEntry32
        {
            public uint Size;
            public uint Usage;
            public uint ProcessId;
            public IntPtr DefaultHeapId;
            public uint ModuleId;
            public uint Threads;
            public uint ParentProcessId;
            public int PriorityClassBase;
            public uint Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string ExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint processId);

        [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool Process32First(SafeFileHandle snapshot, ref ProcessEntry32 entry);

        [DllImport("kernel32.dll", EntryPoint = "Process32NextW", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool Process32Next(SafeFileHandle snapshot, ref ProcessEntry32 entry);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern SafeProcessHandle OpenProcess(uint access, bool inheritHandle, int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetExitCodeProcess(SafeProcessHandle process, out int exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);

        [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(
            SafeFileHandle job, int informationClass, ref JobObjectExtendedLimitInformation information, int length);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool QueryInformationJobObject(SafeFileHandle job, int informationClass, IntPtr information, int length, IntPtr returnLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool IsProcessInJob(SafeProcessHandle process, SafeFileHandle job, out bool result);
    }
}
