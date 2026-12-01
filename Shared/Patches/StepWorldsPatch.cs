using HarmonyLib;
using Sandbox.Engine.Physics;
using Shared.AntiClang;

namespace Shared.Patches;

// Right after Havok moved the bodies
[HarmonyPatch(typeof(MyPhysics), nameof(MyPhysics.StepWorlds))]
internal static class StepWorldsPatch
{
    private static void Postfix() => Ledger.AfterStep();
}
