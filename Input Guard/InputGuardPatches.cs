using System;
using HarmonyLib;

namespace InputGuard
{
    [HarmonyPatch(typeof(PlayerInput), "ClientTick")]
    internal static class PlayerInputClientTickPatch
    {
        private static void Postfix(PlayerInput __instance)
        {
            InputGuardController.Instance?.OnClientTick(__instance);
        }
    }

    [HarmonyPatch(typeof(PlayerInput), nameof(PlayerInput.Server_MoveInputRpc))]
    internal static class PlayerInputServerMoveInputRpcPatch
    {
        private static void Postfix(PlayerInput __instance, short x, short y)
        {
            InputGuardController.Instance?.RecordServerMoveInput(__instance, x, y);
        }
    }

    [HarmonyPatch(typeof(PlayerInput), nameof(PlayerInput.Client_BladeAngleInputRpc))]
    internal static class PlayerInputClientBladeAngleInputRpcPatch
    {
        private static bool Prefix(PlayerInput __instance, sbyte value)
        {
            return !(InputGuardController.Instance?.TryHandleClientBladeInput(__instance, value) ?? false);
        }
    }

    [HarmonyPatch(typeof(PlayerInput), nameof(PlayerInput.Server_BladeAngleInputRpc))]
    internal static class PlayerInputServerBladeAngleInputRpcPatch
    {
        private static bool Prefix(PlayerInput __instance)
        {
            return !(InputGuardController.Instance?.ShouldSuppressVanillaBladeRpc(__instance) ?? false);
        }
    }

    [HarmonyPatch(typeof(PlayerBody), "FixedUpdate")]
    internal static class PlayerBodyFixedUpdatePatch
    {
        private static void Prefix(PlayerBody __instance, out MoveInputOverrideState __state)
        {
            __state = default(MoveInputOverrideState);
            InputGuardController.Instance?.TryApplyStaleMoveOverride(__instance, out __state);
        }

        private static Exception Finalizer(MoveInputOverrideState __state, Exception __exception)
        {
            InputGuardController.Instance?.RestoreStaleMoveOverride(__state);
            return __exception;
        }
    }
}
