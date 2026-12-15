using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DeadCellsMultiplayerMod.LocalCoop;

// A directory junction works without Developer Mode or symlink privileges.
// Connect only the multiplayer store and never recursively remove its contents.
internal sealed class LocalSaveLink : IDisposable
{
    private readonly string _path, _store;

    internal LocalSaveLink(string profile, string store)
    {
        _store = Path.TrimEndingDirectorySeparator(Path.GetFullPath(store));
        var name = Path.GetFileName(_store);
        if (name is not ("MSave" or "MSave-beta") || !Directory.Exists(_store) || _store.StartsWith(@"\\"))
            throw new IOException($"Invalid local multiplayer store {_store}");
        _path = Path.Combine(profile, "save", name);
        if (!Path.Exists(_path)) CreateJunction(_path, _store);
        if (!Matches()) throw new IOException($"Unexpected multiplayer directory {_path}");
    }

    private bool Matches() =>
        string.Equals(new DirectoryInfo(_path).LinkTarget, _store, StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        if (Matches()) Directory.Delete(_path, recursive: false);
    }

    // Mount-point reparse buffer. Offsets are byte offsets into the two
    // null-terminated UTF-16 paths and lengths exclude their terminators.
    private static void CreateJunction(string path, string target)
    {
        const uint mountPoint = 0xA0000003, setReparsePoint = 0x000900A4;
        const uint write = 0x40000000, openExisting = 3, openReparse = 0x00200000, backupSemantics = 0x02000000;
        string substitute = @"\??\" + target;
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data, Encoding.Unicode);
        writer.Write(mountPoint);
        writer.Write(checked((ushort)(12 + (substitute.Length + target.Length) * 2)));
        writer.Write((ushort)0);
        writer.Write((ushort)0);
        writer.Write((ushort)(substitute.Length * 2));
        writer.Write((ushort)(substitute.Length * 2 + 2));
        writer.Write((ushort)(target.Length * 2));
        writer.Write(Encoding.Unicode.GetBytes(substitute + "\0" + target + "\0"));

        if (!CreateDirectoryW(path, 0)) throw new Win32Exception();
        try
        {
            using var handle = CreateFileW(path, write, 0, 0, openExisting, openReparse | backupSemantics, 0);
            if (handle.IsInvalid || !DeviceIoControl(handle, setReparsePoint, data.ToArray(),
                    (uint)data.Length, 0, 0, out _, 0))
                throw new Win32Exception();
        }
        catch { Directory.Delete(path, recursive: false); throw; }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateDirectoryW(string path, nint security);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security,
        uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle file, uint code, byte[] input, uint size,
        nint output, uint length, out uint returned, nint overlapped);
}
