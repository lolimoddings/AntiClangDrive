using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Sandbox.Engine.Physics;
using Shared.AntiClang;
using VRageMath;

namespace Shared.Patches;

// Records what code does to a body's velocity, measured around the call
[HarmonyPatch]
internal static class BodyPatches
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(MyPhysicsBody), nameof(MyPhysicsBody.AddForceInternal));
        yield return AccessTools.Method(typeof(MyPhysicsBody), nameof(MyPhysicsBody.SetLinearVelocity));
        yield return AccessTools.Method(typeof(MyPhysicsBody), nameof(MyPhysicsBody.ClearSpeed));
    }

    private static void Prefix(MyPhysicsBody __instance, out Vector3? __state) =>
        __state = Ledger.Before(__instance);

    private static void Finalizer(MyPhysicsBody __instance, Vector3? __state) => Ledger.After(__instance, __state);
}
