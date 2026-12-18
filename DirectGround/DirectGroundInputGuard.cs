using System;
using HarmonyLib;
using SeaPower;

namespace DirectGroundMod
{
    /// <summary>操控期间屏蔽原版相机/鼠标输入，Esc 退出操控（吞掉暂停菜单）。</summary>
    internal static class DirectGroundInputGuard
    {
        internal static void ApplyAll(Harmony h)
        {
            Guard(h, "SeaPower.CameraBase", "handleRotation", "handleFOVZoomOverride");
            Guard(h, "SeaPower.FollowCamera", "handleZoom", "handleSecondaryTranslation");
            Guard(h, "SeaPower.FreeCamera", "handleZoom");
            Guard(h, "SeaPower.CameraManager", "panUp", "panDown", "panLeft", "panRight", "panNeutral");
            Guard(h, "SeaPower.InputHandler", "handleMouseInputs", "handleGameplayHotkeys");
            GuardEsc(h);
            DirectGroundDebug.Info("输入独占补丁挂载完成");
        }

        private static bool Block()
        {
            return !DirectGroundState.IsActive;
        }

        private static void Guard(Harmony h, string typeName, params string[] methods)
        {
            foreach (string m in methods)
            {
                try
                {
                    Type t = AccessTools.TypeByName(typeName);
                    if (t == null) { DirectGroundDebug.Warn("未找到类型 " + typeName); continue; }
                    var mi = AccessTools.Method(t, m);
                    if (mi == null) { DirectGroundDebug.Warn("未找到方法 " + typeName + "." + m); continue; }
                    h.Patch(mi, prefix: new HarmonyMethod(typeof(DirectGroundInputGuard), nameof(Block)));
                }
                catch (Exception e) { DirectGroundDebug.Warn("屏蔽 " + typeName + "." + m + " 失败: " + e.Message); }
            }
        }

        private static void GuardEsc(Harmony h)
        {
            try
            {
                Type t = AccessTools.TypeByName("SeaPower.CancelAction");
                if (t == null) return;
                var m = AccessTools.Method(t, "cancel");
                if (m == null) return;
                h.Patch(m, prefix: new HarmonyMethod(typeof(DirectGroundInputGuard), nameof(EscPrefix)));
            }
            catch (Exception e) { DirectGroundDebug.Warn("Esc 补丁失败: " + e.Message); }
        }

        private static bool EscPrefix()
        {
            if (!DirectGroundState.IsActive) return true;
            if (DirectGroundState.ShowPanel)
            {
                DirectGroundState.ShowPanel = false;
                return false;
            }
            DirectGroundPilot.Exit();
            return false;
        }
    }
}
