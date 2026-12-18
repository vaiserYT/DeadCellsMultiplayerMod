#if DCMM_BETA
using System.Runtime.InteropServices;

namespace DeadCellsMultiplayerMod.Tools;

// Called after Boot.render on the game's GL thread. Never capture other windows.
internal static class TestShot
{
    [DllImport("opengl32.dll")] private static extern nint wglGetCurrentContext();
    [DllImport("opengl32.dll")] private static extern void glGetIntegerv(uint name, [Out] int[] value);
    [DllImport("opengl32.dll")]
    private static extern void glReadPixels(int x, int y, int width, int height,
        uint format, uint type, [Out] byte[] pixels);
    private static volatile string? _pending;
    private static volatile string? _status;
    private static long _next;
    internal static string? Status => _status;

    internal static object Request()
    {
        if (_pending != null || Environment.TickCount64 < _next) return "ERR busy";
        _next = Environment.TickCount64 + 1000;
        var file = Path.Combine(Path.GetTempPath(), "dcmm_test", $"shot-{Environment.ProcessId}-{_next}.bmp");
        _status = "pending";
        _pending = file;
        return new { file };
    }

    internal static void Render()
    {
        if (_pending is not { } file || _status != "pending") return;
        try
        {
            if (wglGetCurrentContext() == 0) throw new InvalidOperationException("No OpenGL context");
            var v = new int[4];
            glGetIntegerv(0x0BA2, v);
            int w = v[2], h = v[3];
            if (w <= 0 || h <= 0 || (long)w * h > 33554432) throw new InvalidOperationException("Invalid viewport");
            foreach (uint key in new uint[] { 0x0D02, 0x0D03, 0x0D04, 0x88ED, 0x0D05 })
            {
                var param = new int[1];
                glGetIntegerv(key, param);
                if (key == 0x0D05 ? param[0] > 4 : param[0] != 0) throw new InvalidOperationException("Unexpected GL packing");
            }
            var pixels = new byte[w * h * 4];
            glReadPixels(v[0], v[1], w, h, 0x80E1, 0x1401, pixels);
            _status = "writing";
            Task.Run(() =>
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    using (var b = new BinaryWriter(File.Open(file, FileMode.CreateNew, FileAccess.Write)))
                    {
                        b.Write((ushort)0x4d42);
                        foreach (int n in new[] { pixels.Length + 54, 0, 54, 40, w, h, 0x00200001, 0, pixels.Length, 0, 0, 0, 0 }) b.Write(n);
                        b.Write(pixels);
                    }
                    _status = file;
                }
                catch (Exception ex) { _status = ex.Message; }
                finally { _pending = null; }
            });
        }
        catch (Exception ex) { _status = ex.Message; _pending = null; }
    }
}
#endif
