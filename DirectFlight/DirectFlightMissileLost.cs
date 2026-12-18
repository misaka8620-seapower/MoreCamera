using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// 断链 + 无回波的雷达弹不再“跟着目标转”（2026-12-05 用户）：
    ///
    /// 原版 `CalcEstimatedTargetPosition` 在 `TargetMemory=True` 时，即使导弹
    /// `ConnectionLost`（末端 LocalTerminalOnly 断链）且导引头没有回波，也会继续
    /// 按 `InitialTargetGeoPosition + 最后已知速度×时间` 算导引点，导弹就一直朝
    /// 那个记忆点拐。诊断日志里表现为 `断链=True/True、锁定=-、最强回波=-`，但
    /// 导引点误差持续增长、弹一直围绕目标区域机动。
    ///
    /// 这里在目标数据更新后检查：对本机发射的来袭弹，若已断链且导引头没有回波，
    /// 就把导引点放到弹正前方（保持当前航向飞离）；一旦重新捕获回波则立即恢复原版制导。
    /// </summary>
    internal static class DirectFlightMissileLost
    {
        internal static void Apply(Missile m)
        {
            try
            {
                if (m == null || m.transform == null) return;
                var host = DirectFlightState.Piloted;
                if (host == null) return;
                if (!ReferenceEquals(m.CurrentIntendedTargetObject, host)) return;  // 只处理冲着本机来的弹
                if (!m.ConnectionLost.Value) return;                                 // 链路还在：正常中段更新
                var sk = m._seeker;
                if (sk != null && sk._lockedOnTarget != null) return;                // 导引头仍有回波：正常跟踪

                m._currentKnownTargetPosition = m.transform.position + m.transform.forward * 5000f;
                m._lastKnownTargetVelocity = Vector3.zero;
            }
            catch { }
        }
    }

    [HarmonyPatch(typeof(Missile), "UpdateTargetData")]
    internal static class DirectFlightMissileLostPatch
    {
        private static void Postfix(Missile __instance)
        {
            DirectFlightMissileLost.Apply(__instance);
        }
    }
}
