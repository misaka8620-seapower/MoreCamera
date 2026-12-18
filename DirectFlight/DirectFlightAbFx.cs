using System;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// 加力特效/音效兜底（2026-12-05 用户）：
    /// 原版 `AircraftAnimation.updateAfterburner` 和加力音效都以
    /// `MotionController.ThrustPercent > 1` 为条件，而 ThrustPercent =
    /// ThrustForce / (干推力×引擎数)，ThrustForce 还乘了高度密度衰减 `ThrustLapse`。
    /// 高空时湿推力 × 衰减可能 ≤ 干推力 → 油门已经进加力区、推力也在加，
    /// 但 ThrustPercent 不到 1，火焰/音效不触发（“只有推力没有特效”）。
    ///
    /// 直控本机时：只要杆位在加力区（>100%）且该机有加力，就把 ThrustPercent 抬到 1.001，
    /// 让原版特效/音效判定成立。实际推力仍由原版油门曲线计算，不改物理。
    /// </summary>
    [HarmonyPatch(typeof(MotionController), "get_ThrustPercent")]
    internal static class DirectFlightAbFxPatch
    {
        private static void Postfix(MotionController __instance, ref float __result)
        {
            try
            {
                if (!DirectFlightState.IsActive) return;
                if (!ReferenceEquals(__instance, DirectFlightState.Fw)) return;
                if (DirectFlightState.ActiveThrottle <= 1.0005f) return;   // 不在加力区
                var ap = __instance._ap as AircraftParameters;
                if (ap == null || ap._maxWetThrust <= ap._maxDryThrust + 1f) return; // 该机无加力
                if (__result <= 1f) __result = 1.001f;
            }
            catch { }
        }
    }
}
