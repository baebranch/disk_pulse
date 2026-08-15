using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DiskPulse.Core;

internal sealed record BackupFileEntry(
    string Name, string FullPath, FileAttributes Attributes, long AllocationSize)
{
    public bool IsDirectory => Attributes.HasFlag(FileAttributes.Directory);
}

/// <summary>Uses Windows backup privilege and backup-intent handles so an elevated scan can
/// enumerate protected directories without changing their ACLs or taking ownership.</summary>
internal static class WindowsBackupEnumeration
{
    private const uint TokenAdjustPrivileges = 0x20;
    private const uint TokenQuery = 0x08;
    private const uint SePrivilegeEnabled = 0x02;
    private const uint FileListDirectory = 0x0001;
    private const uint FileReadAttributes = 0x0080;
    private const uint ShareAll = 0x00000001 | 0x00000002 | 0x00000004;
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000;
    private const uint OpenReparsePoint = 0x00200000;
    private const int FileStandardInfo = 1;
    private const int FileAttributeTagInfo = 9;
    private const int FileFullDirectoryInfo = 14;
    private const int FileFullDirectoryRestartInfo = 15;
    private const int ErrorNoMoreFiles = 18;
    private const int ErrorNotAllAssigned = 1300;
    private const int DirectoryBufferSize = 64 * 1024;

    public static bool TryEnableBackupPrivilege()
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (!OpenProcessToken(Process.GetCurrentProcess().Handle,
                TokenAdjustPrivileges | TokenQuery, out var token)) return false;
        using (token)
        {
            if (!LookupPrivilegeValue(null, "SeBackupPrivilege", out var luid)) return false;
            var privileges = new TokenPrivileges
            {
                PrivilegeCount = 1,
                Luid = luid,
                Attributes = SePrivilegeEnabled
            };
            return AdjustTokenPrivileges(token, false, ref privileges, 0, IntPtr.Zero, IntPtr.Zero)
                && Marshal.GetLastWin32Error() != ErrorNotAllAssigned;
        }
    }

    public static bool TryEnumerateDirectory(string directoryPath, out List<BackupFileEntry> entries)
    {
        entries = [];
        if (!OperatingSystem.IsWindows()) return false;

        using var handle = CreateFile(ToExtendedPath(directoryPath), FileListDirectory, ShareAll,
            IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid) return false;

        var buffer = Marshal.AllocHGlobal(DirectoryBufferSize);
        try
        {
            var informationClass = FileFullDirectoryRestartInfo;
            while (true)
            {
                if (!GetFileInformationByHandleEx(handle, informationClass, buffer, DirectoryBufferSize))
                    return Marshal.GetLastWin32Error() == ErrorNoMoreFiles;
                informationClass = FileFullDirectoryInfo;

                var offset = 0;
                while (true)
                {
                    var entryAddress = IntPtr.Add(buffer, offset);
                    var nextOffset = Marshal.ReadInt32(entryAddress, 0);
                    var allocationSize = Math.Max(0, Marshal.ReadInt64(entryAddress, 48));
                    var attributes = (FileAttributes)Marshal.ReadInt32(entryAddress, 56);
                    var nameLength = Marshal.ReadInt32(entryAddress, 60);
                    var name = Marshal.PtrToStringUni(IntPtr.Add(entryAddress, 68), nameLength / 2) ?? string.Empty;
                    if (name is not "." and not ".." && name.Length > 0)
                        entries.Add(new BackupFileEntry(name, Path.Combine(directoryPath, name),
                            attributes, allocationSize));

                    if (nextOffset == 0) break;
                    offset += nextOffset;
                    if (offset < 0 || offset >= DirectoryBufferSize) return false;
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public static bool TryGetAllocationSize(string filePath, out long allocationSize)
    {
        allocationSize = 0;
        if (!OperatingSystem.IsWindows()) return false;
        using var handle = CreateFile(ToExtendedPath(filePath), FileReadAttributes, ShareAll,
            IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
        FileStandardInfoData standardInfo;
        if (handle.IsInvalid || !GetFileInformationByHandleEx(handle, FileStandardInfo,
                out standardInfo, Marshal.SizeOf<FileStandardInfoData>())) return false;
        allocationSize = Math.Max(0, standardInfo.AllocationSize);
        return true;
    }

    public static bool ShouldSkipReparseDirectory(string path)
    {
        if (!OperatingSystem.IsWindows()) return true;
        using var handle = CreateFile(ToExtendedPath(path), FileReadAttributes, ShareAll,
            IntPtr.Zero, OpenExisting, BackupSemantics | OpenReparsePoint, IntPtr.Zero);
        FileAttributeTagInfoData tagInfo;
        if (handle.IsInvalid || !GetFileInformationByHandleEx(handle, FileAttributeTagInfo,
                out tagInfo, Marshal.SizeOf<FileAttributeTagInfoData>())) return true;

        // Mount points and symbolic links redirect to another namespace and can cause cycles or
        // double counting. Cloud and other non-name-surrogate reparse directories remain scannable.
        return (tagInfo.ReparseTag & 0x20000000) != 0;
    }

    private static string ToExtendedPath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (fullPath.StartsWith(@"\\?\", StringComparison.Ordinal)) return fullPath;
        return fullPath.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + fullPath[2..]
            : @"\\?\" + fullPath;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid { public uint LowPart; public int HighPart; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges
    {
        public uint PrivilegeCount;
        public Luid Luid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileStandardInfoData
    {
        public long AllocationSize;
        public long EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending;
        public byte Directory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileAttributeTagInfoData
    {
        public uint FileAttributes;
        public uint ReparseTag;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess,
        out SafeAccessTokenHandle tokenHandle);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LookupPrivilegeValue(string? systemName, string name, out Luid luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(SafeAccessTokenHandle tokenHandle,
        [MarshalAs(UnmanagedType.Bool)] bool disableAllPrivileges, ref TokenPrivileges newState,
        uint bufferLength, IntPtr previousState, IntPtr returnLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess,
        uint shareMode, IntPtr securityAttributes, uint creationDisposition,
        uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle fileHandle,
        int fileInformationClass, IntPtr fileInformation, int bufferSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle fileHandle,
        int fileInformationClass, out FileStandardInfoData fileInformation, int bufferSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle fileHandle,
        int fileInformationClass, out FileAttributeTagInfoData fileInformation, int bufferSize);
}
