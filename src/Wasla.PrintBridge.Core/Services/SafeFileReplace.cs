using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Wasla.PrintBridge.Services;

/// <summary>
/// Puts a finished file in the place of an old one, so that a process that ends at any moment leaves the old or the new
/// content to be found at the next start.
/// <para>
/// First Windows' rename with POSIX semantics: one step, also while other programs that allow deleting have the old file
/// open. <c>File.Replace</c> takes two steps and leaves no file in between, and <c>File.Move</c> is refused when somebody
/// only looks at the file. Now and then Windows refuses the one step too, and goes on refusing it (seen about once in
/// a thousand quick saves, access denied with nobody holding the file; the cause is not known). Only then is
/// <c>File.Replace</c> used, with the old file kept beside it until the new one is in place (<see cref="PreviousPath"/>).
/// </para>
/// </summary>
internal static class SafeFileReplace
{
    private const uint DeleteAccess = 0x00010000;
    private const uint Synchronize = 0x00100000;
    private const uint ShareAll = 0x7;
    private const uint OpenExisting = 3;
    private const int FileRenameInfoEx = 22;
    private const int ReplaceIfExistsWithPosixSemantics = 0x1 | 0x2;

    private const int ErrorAccessDenied = 5;
    private const int ErrorSharingViolation = 32;

    /// <summary>How often, and how long apart, the rename is tried while a program that does not allow it holds a file.</summary>
    private const int Attempts = 3;

    private static readonly TimeSpan Retry = TimeSpan.FromMilliseconds(20);

    /// <summary>For tests: replaces the one-step rename (source, target → Windows error code, 0 for success).</summary>
    internal static Func<string, string, int>? RenameForTests { get; set; }

    /// <summary>Counts the saves that needed <c>File.Replace</c>, for tests that watch the one-step rename.</summary>
    internal static int TwoStepCount { get; private set; }

    /// <summary>Where the old content is while <c>File.Replace</c> runs; it exists only then, or after an interruption.</summary>
    public static string PreviousPath(string target) => target + ".previous";

    /// <summary>
    /// Replaces <paramref name="target"/> with <paramref name="source"/> (or creates it). Throws an
    /// <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/> when it cannot; the old file is then unchanged.
    /// </summary>
    public static void MoveOver(string source, string target)
    {
        for (var attempt = 1; ; attempt++)
        {
            var error = (RenameForTests ?? TryRename)(source, target);
            if (error == 0)
                return;

            if (error is ErrorSharingViolation or ErrorAccessDenied && attempt < Attempts)
            {
                Thread.Sleep(Retry);
                continue;
            }

            // Refused, or a file system or an old Windows 10 without this rename.
            if (File.Exists(target))
                ReplaceInTwoSteps(source, target);
            else
                File.Move(source, target);
            return;
        }
    }

    /// <summary>
    /// Call before reading <paramref name="target"/> at a start: puts back the old content when an interruption left no
    /// file. With the file in place, a copy that was left behind is deleted (it holds the same secrets as the file).
    /// </summary>
    public static void RecoverInterrupted(string target)
    {
        var previous = PreviousPath(target);
        if (!File.Exists(previous))
            return;

        if (File.Exists(target))
            TryDelete(previous);
        else
            File.Move(previous, target);
    }

    private static void ReplaceInTwoSteps(string source, string target)
    {
        TwoStepCount++;
        var previous = PreviousPath(target);
        TryDelete(previous);
        try
        {
            File.Replace(source, target, previous);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Windows may stop after the first step; the old file then goes back.
            if (!File.Exists(target) && File.Exists(previous))
                File.Move(previous, target);
            throw;
        }

        TryDelete(previous);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Tried again at the next two-step save and at the next start.
        }
    }

    private static int TryRename(string source, string target)
    {
        using var file = CreateFileW(source, DeleteAccess | Synchronize, ShareAll, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (file.IsInvalid)
            return Marshal.GetLastWin32Error();

        // FILE_RENAME_INFO: flags, root directory (none), the name's length in bytes, the name.
        var name = Encoding.Unicode.GetBytes(Path.GetFullPath(target));
        var lengthOffset = IntPtr.Size * 2;
        var nameOffset = lengthOffset + sizeof(int);
        var info = new byte[nameOffset + name.Length + sizeof(char)];
        BitConverter.TryWriteBytes(info, ReplaceIfExistsWithPosixSemantics);
        BitConverter.TryWriteBytes(info.AsSpan(lengthOffset), name.Length);
        name.CopyTo(info, nameOffset);
        return SetFileInformationByHandle(file, FileRenameInfoEx, info, info.Length) ? 0 : Marshal.GetLastWin32Error();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass, byte[] information, int size);
}
