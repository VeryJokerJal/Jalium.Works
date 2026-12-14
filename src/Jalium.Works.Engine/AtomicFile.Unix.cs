using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Jalium.Works.Engine;

public static partial class AtomicFile
{
    private const int LinuxAtFdcwd = -100;
    private const uint LinuxRenameNoReplace = 1;
    private const uint MacRenameExclusive = 4;

    // A successful hard link leaves the temporary name for the caller to remove.
    private static bool PublishNewUnixFile(string temporary, string destination)
    {
        if (TryRenameNewUnixFile(temporary, destination)) return false;
        if (Link(temporary, destination) != 0)
            throw UnixPublishError(destination, Marshal.GetLastPInvokeError());
        return true;
    }

    private static bool TryRenameNewUnixFile(string temporary, string destination)
    {
        bool linux = OperatingSystem.IsLinux();
        int result;
        try
        {
            result = linux
                ? RenameAt2(LinuxAtFdcwd, temporary, LinuxAtFdcwd, destination, LinuxRenameNoReplace)
                : RenameExclusive(temporary, destination, MacRenameExclusive);
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
        if (result == 0) return true;

        int error = Marshal.GetLastPInvokeError();
        // The kernel or volume can reject the exclusive rename operation.
        if (error == 22 || (linux ? error is 38 or 95 : error is 45 or 78 or 102)) return false;
        throw UnixPublishError(destination, error);
    }

    private static Exception UnixPublishError(string destination, int error)
    {
        var native = new Win32Exception(error);
        string message = $"无法发布文件“{destination}”。{native.Message}";
        return error is 1 or 13 ? new UnauthorizedAccessException(message, native) : new IOException(message, native);
    }

    [DllImport("libc", EntryPoint = "renameat2", ExactSpelling = true, SetLastError = true)]
    private static extern int RenameAt2(int sourceDirectory, [MarshalAs(UnmanagedType.LPUTF8Str)] string source,
        int destinationDirectory, [MarshalAs(UnmanagedType.LPUTF8Str)] string destination, uint flags);

    [DllImport("libc", EntryPoint = "renamex_np", ExactSpelling = true, SetLastError = true)]
    private static extern int RenameExclusive([MarshalAs(UnmanagedType.LPUTF8Str)] string source,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string destination, uint flags);

    [DllImport("libc", EntryPoint = "link", ExactSpelling = true, SetLastError = true)]
    private static extern int Link([MarshalAs(UnmanagedType.LPUTF8Str)] string source,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string destination);
}
