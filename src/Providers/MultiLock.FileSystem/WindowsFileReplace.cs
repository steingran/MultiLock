using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace MultiLock.FileSystem;

/// <summary>
/// Replaces a file on Windows in one step, also while other handles have the replaced file open.
/// </summary>
/// <remarks>
/// <see cref="File.Move(string, string, bool)"/> fails on Windows with "Access is denied" while any
/// other handle has the destination file open, even if that handle shares the file for deletion.
/// Participants read the leader file all the time, so the leader cannot depend on a moment when
/// no one has it open. A rename with POSIX semantics (Windows 10 version 1607 and later, NTFS)
/// does not have this limit: readers that have the old file open continue to read the old
/// content, and all later opens get the new file.
/// </remarks>
[SupportedOSPlatform("windows")]
[ExcludeFromCodeCoverage(Justification = "Runs only on Windows. The coverage report comes from Linux.")]
internal static class WindowsFileReplace
{
    private const uint DeleteAccess = 0x00010000;
    private const uint OpenExisting = 3;
    private const int FileRenameInfoEx = 22;
    private const uint FileRenameFlagReplaceIfExists = 0x1;
    private const uint FileRenameFlagPosixSemantics = 0x2;

    /// <summary>
    /// Moves <paramref name="sourcePath"/> over <paramref name="destinationPath"/>.
    /// </summary>
    /// <returns>
    /// <c>true</c> if the file was replaced; <c>false</c> if the rename is not available (an older
    /// Windows version or a file system that does not support it) or failed. The source file is
    /// then not changed, and the caller can use <see cref="File.Move(string, string, bool)"/>.
    /// </returns>
    public static bool TryReplace(string sourcePath, string destinationPath)
    {
        using SafeFileHandle source = CreateFileW(
            Path.GetFullPath(sourcePath),
            DeleteAccess,
            FileShare.ReadWrite | FileShare.Delete,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero);

        if (source.IsInvalid)
            return false;

        // FILE_RENAME_INFO: DWORD Flags; HANDLE RootDirectory; DWORD FileNameLength; WCHAR FileName[1].
        // RootDirectory is aligned to the pointer size, so its offset is the pointer size on 32 bit and 64 bit.
        string destination = Path.GetFullPath(destinationPath);
        int fileNameBytes = destination.Length * sizeof(char);
        int rootDirectoryOffset = IntPtr.Size;
        int fileNameLengthOffset = rootDirectoryOffset + IntPtr.Size;
        int fileNameOffset = fileNameLengthOffset + sizeof(uint);
        int bufferSize = fileNameOffset + fileNameBytes + sizeof(char);

        IntPtr buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            Marshal.WriteInt32(buffer, 0, (int)(FileRenameFlagReplaceIfExists | FileRenameFlagPosixSemantics));
            Marshal.WriteIntPtr(buffer, rootDirectoryOffset, IntPtr.Zero);
            Marshal.WriteInt32(buffer, fileNameLengthOffset, fileNameBytes);
            Marshal.Copy(destination.ToCharArray(), 0, buffer + fileNameOffset, destination.Length);
            Marshal.WriteInt16(buffer, fileNameOffset + fileNameBytes, 0);

            return SetFileInformationByHandle(source, FileRenameInfoEx, buffer, (uint)bufferSize);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        FileShare dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(
        SafeFileHandle hFile,
        int fileInformationClass,
        IntPtr lpFileInformation,
        uint dwBufferSize);
}
