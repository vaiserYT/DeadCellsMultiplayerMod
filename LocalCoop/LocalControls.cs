namespace DeadCellsMultiplayerMod.LocalCoop;

internal enum Device { KeyboardLeft, KeyboardRight, Pad1, Pad2 }

// Normalize both seats in separate processes.
// Never forward physical events to both copies. Each bit represents one held action.
internal static class LocalControls
{
    internal const int SlotCount = 10;
    internal static bool ValidSlots(int host, int guest) =>
        host is >= 0 and < SlotCount && guest is >= 0 and < SlotCount && host != guest;

    // Left, right, up, down, jump, dodge, primary, secondary, skill 1, skill 2,
    // interact, heal, homunculus, map, menu, confirm, map camera L/R/U/D, swap, alt, ping, cooperate.
    internal static ReadOnlySpan<int> Output =>
        [65,68,87,83,32,16,49,50,81,69,82,70,86,9,27,13,74,76,73,75,88,89,113,114];
    internal static ReadOnlySpan<int> Left =>
        [65,68,87,83,32,160,74,75,81,69,82,70,86,9,27,84,90,88,67,66,71,72,113,114];
    internal static ReadOnlySpan<int> Right =>
        [37,39,38,40,96,99,97,98,100,101,102,103,104,105,8,13,111,106,109,107,110,161,117,118];

    internal static uint KeyboardFrame(uint down, uint taps, uint previous, bool wasFocused) =>
        down | (wasFocused ? taps & ~previous : 0u);

    // Physical report bit -> Dead Cells pad code. Menu actions reuse face
    // buttons (X/Y for swap/backpack), independently of weapon bindings.
    internal static ReadOnlySpan<int> PadCodes =>
        [17,18,21,20,0,1,2,3,8,9,7,6,11,4,5,0,23,24,27,26,10,3];
    internal static bool PadButton(uint mask, int code)
    {
        var codes = PadCodes;
        for (int i = 0; i < codes.Length; i++)
            if ((mask & (1u << i)) != 0 && codes[i] == code) return true;
        return false;
    }

    // Boot.update can run several times per combat tick. A down/up pair
    // within one tick is otherwise invisible to the weapon controller.
    // Only bridge the initial press. Never restart the interval on repeat.
    internal struct WeaponTaps
    {
        private long _primaryUntil, _secondaryUntil;

        internal uint Sample(uint raw, uint previous, long now)
        {
            const uint primary = 1u << 6, secondary = 1u << 7;
            var pressed = raw & ~previous;
            if ((pressed & primary) != 0) _primaryUntil = now + 20;
            if ((pressed & secondary) != 0) _secondaryUntil = now + 20;
            return raw | (now < _primaryUntil ? primary : 0) | (now < _secondaryUntil ? secondary : 0);
        }
    }

    internal static bool HasNumberAlias(ReadOnlySpan<int> keys, int i) =>
        keys[i] is >= 96 and <= 105 && keys[i] == Right[i] && !keys.Contains(keys[i] - 48);

    internal static uint Keyboard(Device device, Func<int, bool> down) =>
        Keyboard(device, device == Device.KeyboardLeft ? Left : Right, down);

    internal static uint Keyboard(Device device, ReadOnlySpan<int> keys, Func<int, bool> down)
    {
        uint bits = 0;
        for (int i = 0; i < keys.Length; i++)
        {
            int key = keys[i];
            // Allow a compact keyboard with no numeric keypad.
            if (down(key) || (device == Device.KeyboardRight && HasNumberAlias(keys, i) && down(key - 48)))
                bits |= 1u << i;
        }
        return bits;
    }

    // XInput bit masks. Left stick and d-pad both drive movement and menus.
    internal static uint Pad(ushort buttons, byte lt, byte rt, short lx, short ly, short rx, short ry)
    {
        const int threshold = 14000;
        ReadOnlySpan<int> masks = [4,8,1,2,0x1000,0x2000,0x4000,0x8000,0x100,0x200,
            0,0,0x80,0x20,0x10,0,0,0,0,0,0x40,0];
        uint bits = 0;
        for (int i = 0; i < masks.Length; i++)
            if ((buttons & masks[i]) != 0) bits |= 1u << i;
        // Left stick click plus a d-pad direction. Do not move or swap
        // equipment while the chord is held.
        if ((buttons & 0x40) != 0 && (buttons & 5) != 0)
        {
            bits &= ~((1u << 20) | 15u);
            bits |= (buttons & 1) != 0 ? 1u << 22 : 1u << 23;
        }
        if (lx < -threshold) bits |= 1;
        if (lx > threshold) bits |= 2;
        if (ly > threshold) bits |= 4;
        if (ly < -threshold) bits |= 8;
        if (rt > 40) bits |= 1u << 10;
        if (lt > 40) bits |= 1u << 11;
        if (rx < -threshold) bits |= 1u << 16;
        if (rx > threshold) bits |= 1u << 17;
        if (ry > threshold) bits |= 1u << 18;
        if (ry < -threshold) bits |= 1u << 19;
        return bits;
    }
}
