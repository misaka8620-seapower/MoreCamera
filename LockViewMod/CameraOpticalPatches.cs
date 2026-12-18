using System;
using System.Reflection;
using HarmonyLib;
using SeaPower;

namespace MoreCameraMod
{
    /// <summary>
    /// 光学视角任意模式可用（2026-09-03）：
    /// 原版光学视角（望远镜 Binoculars / 潜望镜 Periscope）有硬门槛——GetEligibleOpticalViewMode
    /// 要求 CurrentMode==Follow 才放行，且每帧位姿/FOV 只在 FollowCamera.lateUpdate 的
    /// IsOpticalViewActive 分支驱动。3PAC 驾驶等把模式切到 Free(3) 后光学视角就开不了。
    ///
    /// 做法：不改 GetEligibleOpticalViewMode（原版对象类型 / Cinematic / 潜望镜判定全部保留，版本稳健），
    /// 而是 patch 光学视角请求入口 UpdateOpticalViewRequest —— 开启请求且当前不是 Follow 时，
    /// 用 setCurrentMode(Follow, followObjectAlreadySelected:true, forceSwitch:false) 先安全切到 Follow：
    /// · followObjectAlreadySelected=true 跳过 setCurrentMode 里对飞机/船走 SwitchToNextPlayerAircraft/Vessel
    ///   的「切走选中目标」分支（否则会触发 3PAC SelectedObjectChanged → 退出驾驶）；
    /// · 落回 Follow 后原版门槛自然放行，FollowCamera 每帧驱动光学位姿/FOV，光学视角真正可用。
    /// 效果：任意 CurrentMode（含 3PAC 驾驶的 Free）都能开原版光学视角。
    /// cfg OpticalAnyMode=false 时前缀直接放行（回到原版行为，也不动 3PAC）。
    /// </summary>
    [HarmonyPatch(typeof(CameraManager), nameof(CameraManager.UpdateOpticalViewRequest))]
    internal static class CameraOpticalAnyMode
    {
        private static PropertyInfo _cinParamsProp;   // CameraManager.CinematicParameters
        private static MethodInfo _cinParamsMethod;   // 兜底：get_CinematicParameters()
        private static FieldInfo _cinEnabledField;    // CinematicCameraParameters._enabled
        private static PropertyInfo _isOpticalProp;   // CameraManager.IsOpticalViewActive

        /// <summary>光学视角请求前缀：开启请求且当前非 Follow 且非演出时，先安全切到 Follow 再让原方法跑。</summary>
        [HarmonyPrefix]
        static bool Prefix(CameraManager __instance, bool requested)
        {
            if (!requested) return true;                        // 关闭请求原样放行
            if (!MoreCameraConfig.Loaded.OpticalAnyMode) return true; // cfg 关 → 原版行为
            try
            {
                if (__instance.CurrentMode != CameraManager.Mode.Follow
                    && !IsCinematicActive(__instance))
                {
                    // 非 Follow 且非演出：安全切 Follow（不切走选中目标，避免 3PAC 退出驾驶）。
                    // 已 Follow 时 setCurrentMode 同模式直接 return，故每帧重复请求也幂等。
                    __instance.setCurrentMode(CameraManager.Mode.Follow, true, false);
                    MoreCameraDebug.Diag("MoreCamera: 光学视角请求 → 切 Follow（任意模式可用）");
                }
            }
            catch (Exception e)
            {
                MoreCameraDebug.Info("MoreCamera: 光学视角切 Follow 异常: " + e);
            }
            return true; // 继续原方法（GetEligible 判定 / BeginOpticalView）
        }

        /// <summary>光学视角激活？（反射读取，规避可见性不确定）。供 3PAC 光学暂停前缀判断。</summary>
        internal static bool IsOpticalActive(CameraManager cm)
        {
            try
            {
                if (_isOpticalProp == null)
                    _isOpticalProp = AccessTools.Property(typeof(CameraManager), "IsOpticalViewActive");
                return _isOpticalProp != null && (bool)_isOpticalProp.GetValue(cm, null);
            }
            catch { return false; }
        }

        /// <summary>演出（Cinematic）中不介入——原方法会因 GetEligible 的 Cinematic 门自行拒绝。</summary>
        private static bool IsCinematicActive(CameraManager cm)
        {
            try
            {
                object cp = null;
                if (_cinParamsProp == null)
                    _cinParamsProp = AccessTools.Property(typeof(CameraManager), "CinematicParameters");
                if (_cinParamsProp != null) cp = _cinParamsProp.GetValue(cm, null);
                if (cp == null)
                {
                    if (_cinParamsMethod == null)
                        _cinParamsMethod = AccessTools.Method(typeof(CameraManager), "get_CinematicParameters");
                    if (_cinParamsMethod != null) cp = _cinParamsMethod.Invoke(cm, null);
                }
                if (cp == null) return false;
                if (_cinEnabledField == null) _cinEnabledField = AccessTools.Field(cp.GetType(), "_enabled");
                return _cinEnabledField != null && (bool)_cinEnabledField.GetValue(cp);
            }
            catch { return false; }
        }
    }

    /// <summary>
    /// 3PAC 相机在光学视角激活时停手（动态挂到 _3PAC.PilotCamera.UpdateCamera 的 Prefix，
    /// 注册见 MoreCameraMod.TryHookPacOpticalGuard）：
    /// 3PAC 驾驶把模式设 Free 后，即使 MoreCamera 已把模式切回 Follow，3PAC 每帧 UpdateCamera
    /// 仍会把 FollowCamera 拉到 orbit 并直写 fieldOfView，覆盖原版光学驱动的相机。
    /// 光学视角激活期间让 3PAC 不写相机（只停相机，飞控/武器/锁定等其余逻辑不受影响）；
    /// 未激活或 cfg OpticalAnyMode=false 时原样放行 3PAC。
    /// </summary>
    internal static class PacCameraSuppressForOptical
    {
        internal static bool Prefix()
        {
            try
            {
                if (!MoreCameraConfig.Loaded.OpticalAnyMode) return true;
                var cm = Singleton<CameraManager>.Instance;
                if (cm != null && CameraOpticalAnyMode.IsOpticalActive(cm)) return false;
            }
            catch (Exception e)
            {
                MoreCameraDebug.Info("MoreCamera: 光学暂停 3PAC 相机异常: " + e);
            }
            return true;
        }
    }
}
