using System;
using System.Reflection;

namespace DirectFlightMod
{
    /// <summary>
    /// 反射读取 MoreCamera 的 MoreCameraStatus（程序集 MoreCameraMod），判断当前相机是 FP/第三人称/普通，
    /// 供驾驶 HUD 分开布局。未装 MoreCamera 时各判定返回 false / fov 回 60。
    /// </summary>
    internal static class DirectFlightMoreCamera
    {
        private static bool _tried;
        private static Type _type;
        private static PropertyInfo _pFp;
        private static PropertyInfo _pFov;

        private static void Ensure()
        {
            if (_tried) return;
            _tried = true;
            try
            {
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (asm.GetName().Name != "MoreCameraMod") continue;
                    _type = asm.GetType("MoreCameraMod.MoreCameraStatus", false);
                    if (_type == null) return;
                    _pFp = _type.GetProperty("FirstPersonActive", BindingFlags.Public | BindingFlags.Static);
                    _pFov = _type.GetProperty("MainFov", BindingFlags.Public | BindingFlags.Static);
                    return;
                }
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 解析 MoreCameraStatus 异常: " + e);
            }
        }

        internal static bool IsFirstPerson()
        {
            Ensure();
            try { return _pFp != null && (bool)_pFp.GetValue(null); } catch { return false; }
        }

        internal static float MainFov()
        {
            Ensure();
            try { return _pFov != null ? (float)_pFov.GetValue(null) : 60f; } catch { return 60f; }
        }
    }
}
