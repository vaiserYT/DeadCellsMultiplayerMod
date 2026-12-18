using System.Runtime.InteropServices;
using System.Text.Json;
using Serilog;

namespace DeadCellsMultiplayerMod.LocalCoop;

internal sealed class LocalBindings
{
    public int[] Keys { get; set; } = LocalControls.Right.ToArray();
    // 0 = XInput with legacy fallback, 1/2 = explicit PS2 adapter layouts.
    public int AdapterMode { get; set; }
    internal bool SquareFirst => AdapterMode == 2;
    private static string FileName => Path.Combine(LocalProfile.DefaultRoot, "controls.json");

    internal static bool Allowed(int key) =>
        (key is 8 or 13 or >= 33 and <= 40 or 45 or 46 or >= 48 and <= 57 or >= 65 and <= 90
            or >= 96 and <= 118 or 123 or >= 160 and <= 163 or >= 186 and <= 192 or >= 219 and <= 222)
        && !LocalControls.Left.Contains(key);

    internal void Assign(int index, int key)
    {
        if (!Allowed(key)) throw new ArgumentOutOfRangeException(nameof(key));
        int other = Array.IndexOf(Keys, key);
        if (other >= 0) Keys[other] = Keys[index];
        Keys[index] = key;
    }

    internal static LocalBindings Load()
    {
        try
        {
            if (File.Exists(FileName) && JsonSerializer.Deserialize<LocalBindings>(File.ReadAllText(FileName)) is { Keys: { } keys } value &&
                keys.Length == LocalControls.Right.Length && keys.All(Allowed) && keys.Distinct().Count() == keys.Length)
                return value;
        }
        catch (Exception ex) { Log.Warning(ex, "[LocalCoop] Cannot read bindings"); }
        return new();
    }

    internal bool Save()
    {
        try
        {
            Directory.CreateDirectory(LocalProfile.DefaultRoot);
            File.WriteAllText(FileName + ".tmp", JsonSerializer.Serialize(this));
            File.Move(FileName + ".tmp", FileName, true);
            return true;
        }
        catch (Exception ex) { Log.Warning(ex, "[LocalCoop] Cannot save bindings"); return false; }
    }
}

// Older USB adapters expose a Windows joystick without an XInput endpoint.
internal static class LegacyPad
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct State
    {
        internal uint Size, Flags, X, Y, Z, R, U, V, Buttons, Button, Pov, Reserved1, Reserved2;
    }

    [DllImport("winmm")] private static extern uint joyGetNumDevs();
    [DllImport("winmm")] private static extern uint joyGetPosEx(uint index, ref State state);

    internal delegate uint Poll(uint index, ref State state);

    internal static uint Read(int seat, bool squareFirst) =>
        Read(seat, squareFirst, Math.Min(16u, joyGetNumDevs()), joyGetPosEx);

    internal static uint Read(int seat, bool squareFirst, uint count, Poll poll)
    {
        for (uint i = 0; i < count; i++)
        {
            var state = new State { Size = (uint)Marshal.SizeOf<State>(), Flags = 0xff, X = 32768, Y = 32768, Pov = 65535 };
            if (poll(i, ref state) != 0 || seat-- != 0) continue;
            return Translate(state.Buttons, state.X, state.Y, state.Pov, squareFirst);
        }
        return 0;
    }

    internal static uint Translate(uint buttons, uint x, uint y, uint pov, bool squareFirst)
    {
        // Triangle/Circle/Cross/Square or Square/Cross/Circle/Triangle.
        ReadOnlySpan<int> masks = squareFirst
            ? [0x4000,0x1000,0x2000,0x8000,0x100,0x200,0,0,0x20,0x10,0x40,0x80]
            : [0x8000,0x2000,0x1000,0x4000,0,0,0x100,0x200,0x20,0x10,0x40,0x80];
        int mapped = 0;
        for (int i = 0; i < masks.Length; i++)
            if ((buttons & (1u << i)) != 0) mapped |= masks[i];
        if (pov < 36000)
        {
            ReadOnlySpan<int> directions = [1,9,8,10,2,6,4,5];
            mapped |= directions[(int)((pov + 2250) / 4500 % 8)];
        }
        int trigger = squareFirst ? 64 : 16;
        return LocalControls.Pad((ushort)mapped, (byte)((buttons & trigger) != 0 ? 255 : 0),
            (byte)((buttons & (trigger << 1)) != 0 ? 255 : 0), (short)(x-32768), (short)(32767-y), 0, 0);
    }
}
