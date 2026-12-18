using System;
using BepInEx.Logging;

namespace DirectGroundMod
{
    /// <summary>统一日志（关键字 [地面操控]）。</summary>
    internal static class DirectGroundDebug
    {
        private static ManualLogSource _log;

        internal static void Init()
        {
            try { _log = BepInEx.Logging.Logger.CreateLogSource("DirectGround"); }
            catch { _log = null; }
        }

        internal static void Info(string msg)
        {
            try
            {
                if (_log != null) _log.LogInfo("[地面操控] " + msg);
                else UnityEngine.Debug.Log("[地面操控] " + msg);
            }
            catch { }
        }

        internal static void Warn(string msg)
        {
            try
            {
                if (_log != null) _log.LogWarning("[地面操控] " + msg);
                else UnityEngine.Debug.LogWarning("[地面操控] " + msg);
            }
            catch { }
        }

        internal static void Error(string msg)
        {
            try
            {
                if (_log != null) _log.LogError("[地面操控] " + msg);
                else UnityEngine.Debug.LogError("[地面操控] " + msg);
            }
            catch { }
        }
    }
}
