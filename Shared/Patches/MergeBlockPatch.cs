using HarmonyLib;
using Sandbox.Game.Multiplayer;
using SpaceEngineers.Game.Entities.Blocks;
using VRageMath;

namespace Shared.Patches;

// A merge block pulls the two grids toward each other's velocity by changing both alike, whatever their masses. That
// makes momentum: a light part merging onto a heavy ship kicks the ship, the way a merge block drive works. Taking off
// what both gained alike leaves the pull between them and conserves momentum, as a constraint pulling them would.
//
// Toward a static grid the pull only brakes the ship, which is left alone.
[HarmonyPatch(typeof(MyShipMergeBlock), nameof(MyShipMergeBlock.UpdateBeforeSimulation))]
internal static class MergeBlockPatch
{
    private static void Prefix(MyShipMergeBlock __instance, out (Vector3 Own, Vector3 Other)? __state)
    {
        var own = __instance.CubeGrid.Physics;
        var other = __instance.m_other?.CubeGrid.Physics;
        __state =
            Sync.IsServer && own is { IsStatic: false } && other is { IsStatic: false }
                ? (own.LinearVelocity, other.LinearVelocity)
                : null;
    }

    private static void Postfix(MyShipMergeBlock __instance, (Vector3 Own, Vector3 Other)? __state)
    {
        if (__state is not { } before || __instance.m_other?.CubeGrid.Physics is not { } other)
            return;

        var own = __instance.CubeGrid.Physics;
        var made = own.Mass * (own.LinearVelocity - before.Own) + other.Mass * (other.LinearVelocity - before.Other);
        if (made == Vector3.Zero)
            return;

        var back = -made / (own.Mass + other.Mass);
        own.LinearVelocity += back;
        other.LinearVelocity += back;
    }
}
