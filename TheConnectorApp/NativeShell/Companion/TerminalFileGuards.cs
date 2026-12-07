using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;

namespace TheConnectorApp.NativeShell.Companion;

internal sealed class TerminalFileGuards : IDisposable
{
    private readonly List<IDisposable> guards = [];
    private readonly HashSet<string> directories = new(StringComparer.OrdinalIgnoreCase);
    internal FileStream Open(string path)
    {
        path = Path.GetFullPath(path);
        if (path.StartsWith("\\\\", StringComparison.Ordinal)) throw new SecurityException("Terminal inputs must be local files.");
        var ancestors = new Stack<string>();
        for (var directory = Path.GetDirectoryName(path); directory != null; directory = Path.GetDirectoryName(directory))
            ancestors.Push(directory);
        while (ancestors.TryPop(out var directory))
        {
            if (directories.Contains(directory)) continue;
            // Directory handles deny rename/deletion of every path component. File contents
            // remain writable unless specifically inventoried below; no deployment mutation.
            var handle = OpenPlain(directory, 0x80, 3, 0x02200000);
            guards.Add(handle);
            directories.Add(directory);
        }
        var file = OpenPlain(path, 0x80000000, 1, 0x00200000);
        var stream = new FileStream(file, FileAccess.Read);
        guards.Add(stream);
        return stream;
    }

    private static SafeFileHandle OpenPlain(string path, uint access, uint share, uint flags)
    {
        var handle = CreateFileW(path, access, share, IntPtr.Zero, 3, flags, IntPtr.Zero);
        if (handle.IsInvalid) { handle.Dispose(); throw new IOException("Unable to lock terminal input.", new Win32Exception(Marshal.GetLastWin32Error())); }
        try
        {
            if (!GetFileInformationByHandleEx(handle, 9, out var info, 8)) throw new Win32Exception(Marshal.GetLastWin32Error());
            if ((info.Attributes & 0x400) != 0) throw new SecurityException("Terminal reparse input rejected.");
            var actual = new StringBuilder(32768);
            var size = GetFinalPathNameByHandleW(handle, actual, (uint)actual.Capacity, 0);
            if (size == 0 || size >= actual.Capacity || !actual.ToString().TrimEnd('\\').Equals("\\\\?\\" + path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                throw new SecurityException("Terminal input path changed while locking.");
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    public void Dispose()
    {
        for (int i = guards.Count - 1; i >= 0; i--) guards[i].Dispose();
        guards.Clear(); directories.Clear();
    }
    [StructLayout(LayoutKind.Sequential)] private struct AttributeTag { internal uint Attributes, Tag; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out AttributeTag info, uint size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint size, uint flags);
}
