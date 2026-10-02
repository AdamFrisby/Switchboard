using System.Runtime.InteropServices;

namespace Switchboard;

/// <summary>
/// Publishes an already complete, closed, immutable private staging file at a new name in the
/// same directory. The caller owns staging cleanup. This is namespace atomicity, not directory
/// fsync or power-loss durability. Keep the directory outside untrusted writers' control.
/// </summary>
public static class NewFilePublication
{
    public static void Publish(string staging, string destination)
    {
        var source = Path.GetFullPath(staging); var target = Path.GetFullPath(destination);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(source, target, comparison) ||
            !string.Equals(Path.GetDirectoryName(source), Path.GetDirectoryName(target), comparison))
            throw new IOException("New-file publication requires distinct names in the same directory");
        if (OperatingSystem.IsWindows())
        {
            // Same-directory Windows MoveFileEx without replace is an atomic new-target move.
            File.Move(source, target, overwrite: false); return;
        }
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            throw new IOException("Atomic new-file publication is unsupported on this platform");
        // File.Move(overwrite:false) uses a check-then-rename fast path on Unix. link(2)
        // atomically creates the destination or returns EEXIST; never fall back to copy/rename.
        // The published inode is never subsequently written through the staging name.
        if (Link(source, target) != 0)
            throw new IOException($"Atomic new-file publication failed (OS error {Marshal.GetLastPInvokeError()})");
    }

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int Link([MarshalAs(UnmanagedType.LPUTF8Str)] string source,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string destination);
}
