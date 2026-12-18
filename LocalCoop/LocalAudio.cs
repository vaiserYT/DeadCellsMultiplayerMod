using System.IO.MemoryMappedFiles;
using System.Text;
using ModCore.Utilities;
using Serilog;
using Sound = dc.hxd.res.Sound;

namespace DeadCellsMultiplayerMod.LocalCoop;

// One producer (guest) and one consumer (host). Never wait for a paused renderer.
internal sealed class LocalAudioQueue(MemoryMappedViewAccessor page)
{
    internal readonly record struct Cue(long Time, int X, int Y, double Volume, double Pitch, string Level, string Path);
    private const int Count = 32, Stride = 320, Read = SharedWindow.AudioOffset, Write = Read + 4;
    internal const int Size = 8 + Count * Stride;
    private readonly byte[] _bytes = new byte[Stride-40];

    internal static bool Allowed(string path) =>
        (path.StartsWith("sfx/weapon/", StringComparison.Ordinal) ||
         path.StartsWith("sfx/hero/", StringComparison.Ordinal) ||
         path.StartsWith("sfx/active/", StringComparison.Ordinal)) &&
        !path.Contains("..") && !path.Contains('\\') && path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase);

    internal void Push(Cue cue)
    {
        int write = page.ReadInt32(Write), next = (write+1)%Count;
        if (next == page.ReadInt32(Read)) return;
        int offset = Read + 8 + write * Stride;
        var text = cue.Level + "\n" + cue.Path;
        if (Encoding.UTF8.GetByteCount(text) > _bytes.Length) return;
        int length = Encoding.UTF8.GetBytes(text, _bytes);
        page.Write(offset, cue.Time);
        page.Write(offset+8, cue.X);
        page.Write(offset+12, cue.Y);
        page.Write(offset+16, cue.Volume);
        page.Write(offset+24, cue.Pitch);
        page.Write(offset+32, length);
        page.WriteArray(offset+40, _bytes, 0, length);
        Thread.MemoryBarrier();
        page.Write(Write, next);
    }

    internal bool Pop(out Cue cue)
    {
        cue = default;
        int read = page.ReadInt32(Read);
        if (read == page.ReadInt32(Write)) return false;
        Thread.MemoryBarrier();
        int offset = Read + 8 + read * Stride;
        int length = page.ReadInt32(offset+32);
        if (length > 0 && length <= _bytes.Length)
        {
            page.ReadArray(offset+40, _bytes, 0, length);
            var data = Encoding.UTF8.GetString(_bytes, 0, length);
            int split = data.IndexOf('\n');
            if (split > 0)
                cue = new(page.ReadInt64(offset), page.ReadInt32(offset+8), page.ReadInt32(offset+12),
                    page.ReadDouble(offset+16), page.ReadDouble(offset+24), data[..split], data[(split+1)..]);
        }
        Thread.MemoryBarrier();
        page.Write(Read, (read+1)%Count);
        return true;
    }

    internal static double Gain(Cue cue, long now, string level, int x, int y)
    {
        if (cue.Level != level || now - cue.Time is < 0 or > 220 || !Allowed(cue.Path)) return 0;
        double dx = cue.X - (double)x, dy = cue.Y - (double)y;
        return Math.Clamp((18 - Math.Sqrt(dx*dx + dy*dy))/10, 0, 1);
    }
}

internal sealed partial class LocalSeat
{
    private LocalAudioQueue? _audio;
    private bool _audioWarning;

    internal void SyncAudio(dc.level.LevelAudio audio)
    {
        try
        {
            if (ModEntry.me is not { destroyed: false } hero || hero._level is not { } level ||
                level.lAudio?.HashlinkPointer != audio.HashlinkPointer || level.game.curCine != null) return;
            _audio ??= new(_view);
            long now = Environment.TickCount64;
            if (Seat == 1)
            {
                for (var e = audio.newEvents; e != null; e = e.next)
                {
                    if (e.loop || e.volume <= 0 || e.target != null && e.target.HashlinkPointer != hero.HashlinkPointer) continue;
                    var path = e.snd?.entry?.get_path()?.ToString();
                    if (path == null || !LocalAudioQueue.Allowed(path)) continue;
                    _audio.Push(new(now, hero.cx, hero.cy, e.volume, e.pitch, level.map.id.ToString(), path));
                }
                return;
            }
            for (int i = 0; i < 32 && _audio.Pop(out var cue); i++)
            {
                double gain = LocalAudioQueue.Gain(cue, now, level.map.id.ToString(), hero.cx, hero.cy);
                if (gain <= 0 || Queued(audio, cue.Path)) continue;
                var loader = dc.hxd.Res.Class.get_loader.Invoke();
                var sound = (Sound)loader.loadCache(cue.Path.AsHaxeString(), Sound.Class);
                audio.playEventAt(sound, (cue.X + 0.5)*24, cue.Y*24, cue.Volume*gain, cue.Pitch, null);
            }
        }
        catch (Exception ex)
        {
            if (!_audioWarning) Log.Warning(ex, "[LocalCoop] Cannot mirror nearby action sound");
            _audioWarning = true;
        }
    }

    private static bool Queued(dc.level.LevelAudio audio, string path)
    {
        for (var e = audio.newEvents; e != null; e = e.next)
            if (e.snd?.entry?.get_path()?.ToString() == path) return true;
        return false;
    }
}
