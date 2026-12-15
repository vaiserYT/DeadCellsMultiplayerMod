using System.Runtime.InteropServices;
using DeadCellsMultiplayerMod.Core.Models;
using ModCore.Utilities;
using dc.h3d.mat;
using dc.hxd;
using Math = System.Math;

namespace DeadCellsMultiplayerMod.Ghost.Rendering;

// Rasterize a whole name once. GDI handles kerning and Windows font fallback
// (including Cyrillic). Only a small Heaps texture survives the upload.
internal static class NicknameFont
{
    internal static GhostLabelState Create(dc.h2d.Object? parent, string name, int size, int color = 0xffffff,
        int[]? advances = null, int? maxWidth = null)
    {
        if (OperatingSystem.IsWindows())
        {
            Texture? texture = null;
            dc.h2d.Bitmap? bitmap = null;
            try
            {
                texture = Render(name, size, color, advances, maxWidth);
                bitmap = new dc.h2d.Bitmap(dc.h2d.Tile.Class.fromTexture(texture), parent) { smooth = false };
                return new GhostLabelState(bitmap, name, size, texture);
            }
            catch (Exception ex)
            {
                bitmap?.remove();
                texture?.dispose();
                Serilog.Log.Warning(ex, "[Nickname] Using fallback font");
            }
        }
        var text = dc.Assets.Class.makeText(name.AsHaxeString(), color, false, parent);
        text.dropShadow = new Hashlink.Virtuals.virtual_alpha_color_dx_dy_
            { alpha = 1, color = 0x090816, dx = 1, dy = 1 };
        return new GhostLabelState(text, name, size);
    }

    private static Texture Render(string name, int size, int color, int[]? advances, int? maxWidth)
    {
        int pad = 2, width = Math.Clamp(maxWidth ?? size * 10, size, 2048), height = size * 2;
        var info = new BitmapInfo { Size = 40, Width = width, Height = -height, Planes = 1, Bits = 32 };
        var context = CreateCompatibleDC(0);
        if (context == 0) throw new InvalidOperationException("Cannot create nickname surface");
        nint font = 0, bitmap = 0;
        try
        {
            font = CreateFontW(-size, 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 4, 0, "Segoe UI");
            bitmap = CreateDIBSection(context, ref info, 0, out var data, 0, 0);
            if (font == 0 || bitmap == 0 || data == 0 ||
                SelectObject(context, bitmap) == 0 || SelectObject(context, font) == 0)
                throw new InvalidOperationException("Cannot select nickname font");
            if (advances != null && (advances.Length != name.Length ||
                !GetTextExtentExPointW(context, name, name.Length, int.MaxValue, out _, advances, out _)))
                throw new InvalidOperationException("Cannot measure nickname caret positions");
            var mask = new int[width * height];
            Marshal.Copy(mask, 0, data, mask.Length);
            SetTextColor(context, 0xffffff);
            SetBkMode(context, 1);
            var rect = new Rect { Left = pad, Top = pad, Right = width - pad, Bottom = height - pad };
            // Single line, literal ampersands, ellipsis at the right edge.
            if (DrawTextW(context, name, name.Length, ref rect, 0x20 | 0x800 | 0x8000) == 0)
                throw new InvalidOperationException("Cannot measure nickname");
            GdiFlush();
            Marshal.Copy(data, mask, 0, mask.Length);
            return Upload(mask, width, height, color);
        }
        finally
        {
            DeleteDC(context);
            if (font != 0) DeleteObject(font);
            if (bitmap != 0) DeleteObject(bitmap);
        }
    }

    private static Texture Upload(int[] mask, int stride, int height, int color)
    {
        int left = stride, right = 0, top = height, bottom = 0;
        for (int i = 0; i < mask.Length; i++)
        {
            mask[i] &= 255;
            if (mask[i] == 0) continue;
            left = Math.Min(left, i % stride);
            right = Math.Max(right, i % stride);
            top = Math.Min(top, i / stride);
            bottom = Math.Max(bottom, i / stride);
        }
        if (left > right) throw new InvalidOperationException("No nickname glyphs");
        int w = right - left + 3, h = bottom - top + 3;
        var rgba = new int[w * h];
        var pixels = Pixels.Class.alloc(w, h, new PixelFormat.RGBA());
        try
        {
            // Premultiplied glyphs with a one-pixel dark outline.
            for (int y = top - 1; y <= bottom + 1; y++)
            for (int x = left - 1; x <= right + 1; x++)
            {
                int fill = 0, alpha = 0;
                for (int v = Math.Max(0, y - 1); v <= Math.Min(height - 1, y + 1); v++)
                for (int u = Math.Max(0, x - 1); u <= Math.Min(stride - 1, x + 1); u++)
                {
                    int coverage = mask[v * stride + u];
                    if (v == y && u == x) fill = coverage;
                    alpha = Math.Max(alpha, coverage);
                }
                int red = ((color >> 16) & 255) * fill / 255;
                int green = ((color >> 8) & 255) * fill / 255;
                int blue = (color & 255) * fill / 255;
                rgba[(y - top + 1) * w + x - left + 1] = (alpha << 24) | (blue << 16) | (green << 8) | red;
            }
            // One upload per string instead of crossing the VM boundary for every pixel.
            var bytes = pixels.bytes;
            var offset = pixels.offset;
            if (offset < 0 || bytes?.b is not { } data || data == 0 || bytes.length - offset < rgba.Length * 4)
                throw new InvalidOperationException("Invalid label buffer");
            Marshal.Copy(rgba, 0, data + offset, rgba.Length);
            return Texture.Class.fromPixels(pixels, null);
        }
        finally { pixels.dispose(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public int Size, Width, Height;
        public ushort Planes, Bits;
        public int Compression, ImageSize, XPels, YPels, ColorsUsed, Important;
    }

    [DllImport("gdi32")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32")] private static extern nint CreateDIBSection(nint dc, ref BitmapInfo info, uint mode, out nint data, nint section, uint offset);
    [DllImport("gdi32", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern nint CreateFontW(int height, int width, int angle, int orientation, int weight,
        uint italic, uint underline, uint strike, uint charset, uint precision, uint clip, uint quality, uint family, string name);
    [DllImport("gdi32")] private static extern int SetTextColor(nint dc, int color);
    [DllImport("gdi32")] private static extern int SetBkMode(nint dc, int mode);
    [DllImport("gdi32")] private static extern bool GdiFlush();
    [DllImport("gdi32", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool GetTextExtentExPointW(nint dc, string text, int count, int max, out int fit,
        [Out] int[] advances, out long size);
    [DllImport("user32", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int DrawTextW(nint dc, string text, int count, ref Rect rect, uint flags);
}
