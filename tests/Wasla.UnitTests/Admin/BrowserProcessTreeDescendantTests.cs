using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Wasla.UnitTests.Admin;

/// <summary>
/// What a browser cleanup stops when a process between the started one and a descendant is gone before the tree first
/// looks (WAS-105). The processes are real and their ancestry is set exactly: a process created on behalf of another one
/// (PROC_THREAD_ATTRIBUTE_PARENT_PROCESS) has that parent's id and inherits that parent's job, as if the parent had
/// started it. The intermediate process is ended, and waited for, before the first discovery, so nothing depends on
/// timing. Every process here is the test's own and is ended through its own handle.
/// </summary>
public sealed class BrowserProcessTreeDescendantTests
{
    private static readonly TimeSpan ExitWait = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task AGrandchildWhoseParentExitedBeforeTheFirstDiscovery_IsStopped_AndUnrelatedProcessesAreNot()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Skip("Process ancestry and process handles are Windows APIs here.");
        var owned = new List<IDisposable>();
        var profile = BrowserProfile.Create();
        BrowserProcessTree? tree = null;
        try
        {
            var started = StartStandIn(owned, out var root);
            tree = BrowserProcessTree.Track(started, "PING.EXE");
            // The started process creates a child, which creates a grandchild and exits before the tree first looks.
            var child = CreateOnBehalfOf(started.SafeHandle, owned);
            var grandchild = CreateOnBehalfOf(child.Handle, owned);
            child.EndAndWait();
            // Not the browser's: a process started beside it, and the child of another process that has exited too.
            StartStandIn(owned, out var sibling);
            var otherParent = StartStandIn(owned, out var otherParentWatch);
            var orphan = CreateOnBehalfOf(otherParent.SafeHandle, owned);
            otherParentWatch.EndAndWait();

            var cleanup = new HeadlessBrowserCleanup(tree, profile);
            tree = null;
            await cleanup.RunAsync();

            Assert.False(root.IsRunning, $"The started process {root} is still running after cleanup.");
            Assert.False(grandchild.IsRunning, $"{grandchild}, whose parent exited before the tree first looked, is still running after cleanup.");
            Assert.True(sibling.IsRunning, $"{sibling}, started beside the browser, was terminated.");
            Assert.True(orphan.IsRunning, $"{orphan}, whose unrelated parent had exited, was terminated.");
            Assert.False(Directory.Exists(profile.Path), "The profile directory was not deleted.");
        }
        finally
        {
            tree?.Dispose();
            for (var i = owned.Count - 1; i >= 0; i--)
                owned[i].Dispose();
            if (Directory.Exists(profile.Path))
                Directory.Delete(profile.Path, recursive: true);
        }
    }

    /// <summary>A long-running stand-in started like the browser, and a handle of the test's own that ends it.</summary>
    private static Process StartStandIn(List<IDisposable> owned, out OwnedProcess watch)
    {
        var start = new ProcessStartInfo(Ping) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var argument in PingArguments)
            start.ArgumentList.Add(argument);
        var process = Process.Start(start)!;
        owned.Add(process);
        // The started process's own handle still pins its id here.
        watch = OwnedProcess.Open(process.Id);
        owned.Add(watch);
        return process;
    }

    /// <summary>Creates a stand-in whose parent is <paramref name="parent"/>, which it inherits its job from.</summary>
    private static OwnedProcess CreateOnBehalfOf(SafeProcessHandle parent, List<IDisposable> owned)
    {
        var process = OwnedProcess.Create(parent, $"\"{Ping}\" {string.Join(' ', PingArguments)}");
        owned.Add(process);
        return process;
    }

    private static string Ping => Path.Combine(Environment.SystemDirectory, "PING.EXE");

    private static readonly string[] PingArguments = ["-n", "120", "127.0.0.1"];

    private sealed class OwnedProcess : IDisposable
    {
        private const uint Terminate = 0x0001;
        private const uint QueryLimitedInformation = 0x1000;
        private const uint Synchronize = 0x00100000;
        private const uint WaitObject0 = 0;
        private const int StillActive = 259;
        private const uint ExtendedStartupInfoPresent = 0x00080000;
        private const uint CreateNoWindow = 0x08000000;
        private static readonly IntPtr ParentProcessAttribute = 0x00020000;

        private OwnedProcess(int id, SafeProcessHandle handle)
        {
            Id = id;
            Handle = handle;
        }

        public int Id { get; }

        public SafeProcessHandle Handle { get; }

        public bool IsRunning =>
            WaitForSingleObject(Handle, 0) != WaitObject0 && GetExitCodeProcess(Handle, out var code) && code == StillActive;

        public static OwnedProcess Open(int id)
        {
            var handle = OpenProcess(Synchronize | QueryLimitedInformation | Terminate, false, id);
            if (handle.IsInvalid)
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"Process {id} could not be opened.");
            return new OwnedProcess(id, handle);
        }

        public static OwnedProcess Create(SafeProcessHandle parent, string commandLine)
        {
            var size = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            var attributes = Marshal.AllocHGlobal(size);
            var parentValue = Marshal.AllocHGlobal(IntPtr.Size);
            var added = false;
            try
            {
                parent.DangerousAddRef(ref added);
                Marshal.WriteIntPtr(parentValue, parent.DangerousGetHandle());
                if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref size))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "The attribute list could not be initialized.");
                try
                {
                    if (!UpdateProcThreadAttribute(attributes, 0, ParentProcessAttribute, parentValue, IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "The parent process attribute could not be set.");
                    var startup = new StartupInfoEx { AttributeList = attributes };
                    startup.StartupInfo.Size = Marshal.SizeOf<StartupInfoEx>();
                    if (!CreateProcessW(
                            null, new StringBuilder(commandLine), IntPtr.Zero, IntPtr.Zero, false,
                            ExtendedStartupInfoPresent | CreateNoWindow, IntPtr.Zero, null, ref startup, out var created))
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "The stand-in could not be created.");
                    CloseHandle(created.Thread);
                    return new OwnedProcess(created.ProcessId, new SafeProcessHandle(created.Process, ownsHandle: true));
                }
                finally
                {
                    DeleteProcThreadAttributeList(attributes);
                }
            }
            finally
            {
                if (added)
                    parent.DangerousRelease();
                Marshal.FreeHGlobal(parentValue);
                Marshal.FreeHGlobal(attributes);
            }
        }

        /// <summary>Ends the process and waits until Windows has torn it down; fails at once when it does not.</summary>
        public void EndAndWait()
        {
            End();
            if (WaitForSingleObject(Handle, (uint)ExitWait.TotalMilliseconds) != WaitObject0)
                throw new TimeoutException($"{this} did not exit within {ExitWait.TotalSeconds} s.");
        }

        public void Dispose()
        {
            try
            {
                End();
            }
            finally
            {
                Handle.Dispose();
            }
        }

        public override string ToString() => $"PING.EXE {Id}";

        private void End()
        {
            if (IsRunning && !TerminateProcess(Handle, 1) && IsRunning)
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"{this} could not be terminated.");
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct StartupInfo
        {
            public int Size;
            public IntPtr Reserved;
            public IntPtr Desktop;
            public IntPtr Title;
            public int X;
            public int Y;
            public int XSize;
            public int YSize;
            public int XCountChars;
            public int YCountChars;
            public int FillAttribute;
            public int Flags;
            public short ShowWindow;
            public short Reserved2Size;
            public IntPtr Reserved2;
            public IntPtr StdInput;
            public IntPtr StdOutput;
            public IntPtr StdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct StartupInfoEx
        {
            public StartupInfo StartupInfo;
            public IntPtr AttributeList;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInformation
        {
            public IntPtr Process;
            public IntPtr Thread;
            public int ProcessId;
            public int ThreadId;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool InitializeProcThreadAttributeList(IntPtr attributeList, int attributeCount, int flags, ref IntPtr size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool UpdateProcThreadAttribute(
            IntPtr attributeList, uint flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previousValue, IntPtr returnSize);

        [DllImport("kernel32.dll")]
        private static extern void DeleteProcThreadAttributeList(IntPtr attributeList);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CreateProcessW(
            string? applicationName, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes,
            bool inheritHandles, uint creationFlags, IntPtr environment, string? currentDirectory,
            ref StartupInfoEx startupInfo, out ProcessInformation processInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeProcessHandle OpenProcess(uint access, bool inheritHandle, int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetExitCodeProcess(SafeProcessHandle process, out int exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);
    }
}
