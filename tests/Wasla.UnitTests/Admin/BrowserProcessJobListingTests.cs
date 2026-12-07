using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Wasla.UnitTests.Admin;

/// <summary>
/// How a browser start's job is asked for its process ids. Windows' answers are scripted as QueryInformationJobObject
/// gives them for JOBOBJECT_BASIC_PROCESS_ID_LIST: both counts on success and with ERROR_MORE_DATA, then as many ids as
/// fit. While a member exits, Windows still counts it but no longer lists it, so a successful answer can hold fewer ids
/// than the count. The cleanup's listing right after the kill met that, and asking again doubled the buffer until the
/// allocation threw OutOfMemoryException (dev CI run 47853797356).
/// </summary>
public sealed class BrowserProcessJobListingTests
{
    private const int MoreData = 234;

    /// <summary>Far more room than a browser's job needs; the scripted job stops a listing that asks for more.</summary>
    private const int RunawaySize = 1 << 20;

    [Fact]
    public void ACompleteListWithFewerIdsThanTheJobCounts_IsReturned_WithoutAskingAgain()
    {
        // Three members, and 103 is exiting: counted, no longer listed. The buffer had room for it.
        var job = new ScriptedJob { Count = 3, Listable = [101, 102] };

        var ids = BrowserProcessTree.ReadJobProcessIds(job.Query);

        Assert.Equal([101, 102], ids.Order());
        Assert.Single(job.Sizes);
    }

    [Fact]
    public void AJobThatOutgrewTheBuffer_IsAskedAgain_WithRoomForEveryMember()
    {
        int[] members = [.. Enumerable.Range(1_000, 40)];
        var job = new ScriptedJob { Count = members.Length, Listable = members };

        var ids = BrowserProcessTree.ReadJobProcessIds(job.Query);

        Assert.Equal(members, ids.Order());
        Assert.Equal(2, job.Sizes.Count);
    }

    [Fact]
    public void AJobThatKeepsOutgrowingTheBuffer_IsGivenUp_AsAJobWindowsCannotList()
    {
        // Every answer counts one member more than the buffer holds. The tree then follows parent ids for this pass.
        var job = new ScriptedJob { Outgrow = true };

        var error = Assert.Throws<Win32Exception>(() => BrowserProcessTree.ReadJobProcessIds(job.Query));

        Assert.Equal(MoreData, error.NativeErrorCode);
        Assert.Equal(8 + BrowserProcessTree.MaxJobProcessIds * IntPtr.Size, job.Sizes.Max());
    }

    /// <summary>
    /// Answers as Windows does: the count of members, then as many listable ids as fit, and ERROR_MORE_DATA when some did
    /// not fit. Records the size of every buffer it was given.
    /// </summary>
    private sealed class ScriptedJob
    {
        public int Count { get; init; }

        public int[] Listable { get; init; } = [];

        /// <summary>Every answer counts and lists one member more than the buffer holds.</summary>
        public bool Outgrow { get; init; }

        public List<int> Sizes { get; } = [];

        public int Query(IntPtr list, int size)
        {
            Sizes.Add(size);
            if (size > RunawaySize)
                throw new InvalidOperationException($"The job was asked {Sizes.Count} times, last with a buffer of {size} bytes.");
            var room = (size - 8) / IntPtr.Size;
            var listable = Outgrow ? [.. Enumerable.Range(1_000, room + 1)] : Listable;
            var returned = Math.Min(room, listable.Length);
            Marshal.WriteInt32(list, 0, Outgrow ? listable.Length : Count);
            Marshal.WriteInt32(list, 4, returned);
            for (var i = 0; i < returned; i++)
                Marshal.WriteIntPtr(list, 8 + i * IntPtr.Size, listable[i]);
            return returned < listable.Length ? MoreData : 0;
        }
    }
}
