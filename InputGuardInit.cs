using System;
using HarmonyLib;
using UnityEngine;

namespace InputGuard
{
    public class InputGuardInit : IPuckPlugin
    {
        private const string HarmonyId = "puckmods.inputguard";
        private const string LogPrefix = "[Input Guard]";

        private static readonly Harmony Harmony = new Harmony(HarmonyId);

        public bool OnEnable()
        {
            try
            {
                Debug.Log(LogPrefix + " Enabling.");
                InputGuardController.Create();
                Harmony.PatchAll();
                Debug.Log(LogPrefix + " Enabled.");
                return true;
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                Harmony.UnpatchSelf();
                InputGuardController.DestroyInstance();
                return false;
            }
        }

        public bool OnDisable()
        {
            try
            {
                Debug.Log(LogPrefix + " Disabling.");
                Harmony.UnpatchSelf();
                InputGuardController.DestroyInstance();
                Debug.Log(LogPrefix + " Disabled.");
                return true;
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                return false;
            }
        }
    }
}
