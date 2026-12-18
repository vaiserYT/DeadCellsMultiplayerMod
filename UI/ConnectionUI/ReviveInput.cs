using System.Runtime.InteropServices;
using dc.en;
using dc.hl.types;
using dc.hxd;
using dc.tool;

namespace DeadCellsMultiplayerMod;

internal static partial class LobbySession
{
    // The six binding arrays contain *all* actions. Testing every element
    // made holding a direction or attacking spend a flask at a nearby body.
    private const int InteractAction = 6;

    internal static bool IsReviveHoldInputDown(Hero? hero) => BodyInteract(hero?.controller, false);

    internal static bool BodyInteract(ControllerAccess? access, bool pressed)
    {
        if (access is not { manualLock: false } || access.parent is not { isLocked: false } controller ||
            (controller.exclusiveId != null && controller.exclusiveId != access.id)) return false;
        var bindings = controller.get_bindings();
        if (bindings == null) return false;
        bool Active(ArrayBytes_Int? bind, bool pad)
        {
            if (bind == null || bind.length <= InteractAction || bind.bytes == 0) return false;
            int code = Marshal.ReadInt32(bind.bytes, InteractAction * sizeof(int));
            if (code < 0) return false;
            if (pad) return pressed ? controller.padIsPressed(code) : controller.padIsDown(code);
            return pressed ? Key.Class.isPressed(code) : Key.Class.isDown(code);
        }
        return Active(bindings.primary, false) || Active(bindings.secondary, false) ||
               Active(bindings.third, false) || Active(bindings.padA, true) ||
               Active(bindings.padB, true) || Active(bindings.padC, true);
    }
}
