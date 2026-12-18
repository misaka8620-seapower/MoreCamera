using System;
using System.Reflection;
using SeaPower;
using UnityEngine;

namespace MoreCameraMod
{
    /// <summary>
    /// 反射读取 DirectFlight 驾驶契约（DirectFlightMod.DirectFlightStatus 静态只读属性），
    /// 供第三人称相机取"驾驶状态 + 鼠标指向 AimDir"。依赖单向：本工程不知道 DirectFlight，只按程序集名反射。
    /// 惰性一次性探测（照 PacVisualLock.EnsureResolved）：DirectFlight 未装 / 版本不匹配 → Ready=false 永久静默。
    /// </summary>
    internal static class PilotBridge
    {
        private static bool _tried;
        private static Type _statusType;
        private static PropertyInfo _pIsPiloting;
        private static PropertyInfo _pPiloted;
        private static PropertyInfo _pAimDir;
        private static PropertyInfo _pMouseFlight;

        /// <summary>DirectFlight 契约是否解析成功（成功才可能驾驶联动）。</summary>
        internal static bool Ready
        {
            get { EnsureResolved(); return _statusType != null && _pIsPiloting != null && _pPiloted != null && _pAimDir != null && _pMouseFlight != null; }
        }

        internal static void EnsureResolved()
        {
            if (_tried) return;
            _tried = true;
            try
            {
                _statusType = DirectType("DirectFlightMod.DirectFlightStatus");
                if (_statusType == null)
                {
                    MoreCameraDebug.Info("MoreCamera: 未检测到 DirectFlight（直接驾驶模块），第三人称不联动驾驶（仍可看选中单位）");
                    return;
                }
                _pIsPiloting = AccessToolsHelperProperty(_statusType, "IsPiloting");
                _pPiloted = AccessToolsHelperProperty(_statusType, "Piloted");
                _pAimDir = AccessToolsHelperProperty(_statusType, "AimDir");
                _pMouseFlight = AccessToolsHelperProperty(_statusType, "MouseFlightActive");
                if (_pIsPiloting == null || _pPiloted == null || _pAimDir == null || _pMouseFlight == null)
                {
                    MoreCameraDebug.Info("MoreCamera: DirectFlightStatus 契约属性缺失（版本不匹配），驾驶联动已禁用");
                    return;
                }
                MoreCameraDebug.Info("MoreCamera: 已连接 DirectFlight 驾驶契约（第三人称随驾驶联动）");
            }
            catch (Exception e)
            {
                MoreCameraDebug.Info("MoreCamera: 解析 DirectFlight 契约异常: " + e);
            }
        }

        private static PropertyInfo AccessToolsHelperProperty(Type t, string name)
        {
            try { return t.GetProperty(name, BindingFlags.Public | BindingFlags.Static); }
            catch { return null; }
        }

        internal static bool IsPiloting()
        {
            if (!Ready) return false;
            try { return (bool)_pIsPiloting.GetValue(null, null); }
            catch { return false; }
        }

        internal static ObjectBase Piloted()
        {
            if (!Ready) return null;
            try { return _pPiloted.GetValue(null, null) as ObjectBase; }
            catch { return null; }
        }

        internal static Vector3 AimDir()
        {
            if (!Ready) return Vector3.zero;
            try { return (Vector3)_pAimDir.GetValue(null, null); }
            catch { return Vector3.zero; }
        }

        /// <summary>DirectFlight 鼠标自动飞控(F8)是否开启（开 → 第三人称相机跟随 aim，而不是跟随飞机）。</summary>
        internal static bool MouseFlightActive()
        {
            if (!Ready) return false;
            try { return (bool)_pMouseFlight.GetValue(null, null); }
            catch { return false; }
        }

        private static Type DirectType(string fullName)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                if (asm.GetName().Name == "DirectFlightMod")
                    return asm.GetType(fullName, false);
            return null;
        }
    }
}
