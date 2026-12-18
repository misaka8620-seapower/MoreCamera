using System;
using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// 失速模型（照 3PAC 的 `FixedWingStallModel` + `FixedWingStallPatch`，2026-09-10 用户要求参考）。
    ///
    /// 3PAC 的做法（反编译 `E:\deepspeek\_refs\3pac_src\3PAC.decompiled.cs` 4539-4682）：
    ///   severity = clamp01((失速速度×√平滑过载 − 当前空速kt) / (SeverityRangeKt × 机型G系数))，到失速速度以下才 >0；
    ///   物理效果全在 `FixedWingFlightPhysics.OnFixedUpdate` **Postfix** 里、**不碰杆量(controlInput)**：
    ///     ① 额外下沉：`transform.position += Vector3.down × severity×15m/s × dt × 0.0148809375`（航迹掉到机头下方 = 速度矢量相对机身下偏）
    ///     ② 额外减速：`Velocity -= severity×6m/s² × dt`
    ///   3PAC 另有两项走杆量通道的（操纵效率衰减到 25%、抖振 buffet），按用户"不作用于杆量"的要求**本 mod 不做**。
    ///
    /// 本 mod 额外加的 ③：**直接转机体低头**（目标机头朝正下方，角速率 ∝ 严重度）——这是用户要的"强制指向下"，
    /// 直接改 transform，不走 controlInput，所以玩家拉杆也压不住，只能等速度回来（severity 归 0 自然解除）。
    /// </summary>
    internal static class DirectFlightStall
    {
        private const float MeterPerUnit = 0.0148809375f; // 米 → Unity 单位（1 单位 = 67.2 m）

        public static float LastSeverity { get; private set; }

        private static float _smoothedG = 1f;
        private static AircraftParameters _cachedAp;
        private static float _gFactor = 1f;   // 机型系数：过载越大失速速度抬得越高、严重度区间越宽
        private static float _sinkFactor = 1f; // 越重下沉/减速越猛

        public static void ResetState()
        {
            _smoothedG = 1f;
            LastSeverity = 0f;
        }

        /// <summary>机型系数（照 3PAC AircraftStallProfile：空重/翼展/最大G 相对基准值折算），按参数对象缓存。</summary>
        private static void EnsureProfile(AircraftParameters ap)
        {
            if (ap == null || ReferenceEquals(ap, _cachedAp)) return;
            _cachedAp = ap;
            float mass = ap._emptyMass > 0f ? ap._emptyMass : 13000f;
            float maxG = ap._maxG > 0f ? ap._maxG : 8f;
            float massFactor = Mathf.Clamp(mass / 13000f, 0.3f, 6f);
            _gFactor = Mathf.Clamp(maxG / 8f, 0.3f, 1.5f);
            _sinkFactor = Mathf.Sqrt(massFactor);
        }

        /// <summary>失速严重度 0~1（0=没失速；1=速度比"过载修正后的失速速度"低一整个区间）。</summary>
        public static float ComputeSeverity(FixedWingFlightPhysics fw)
        {
            try
            {
                var cfg = DirectFlightConfig.Loaded;
                if (cfg == null || !cfg.StallEnabled) { LastSeverity = 0f; return 0f; }
                AircraftParameters ap = fw != null ? fw._ap as AircraftParameters : null;
                if (ap == null) { LastSeverity = 0f; return 0f; }
                EnsureProfile(ap);

                float kt = fw.Velocity * 1.94384f;
                float g = Mathf.Max(1f, Mathf.Abs(fw.GLoad));
                float k = 1f - Mathf.Exp(-Mathf.Max(0.1f, cfg.StallGLoadSmooth) * Time.deltaTime);
                _smoothedG = Mathf.Lerp(_smoothedG, g, k);

                // 3PAC：拉过载会抬高失速速度（vStall×√G）→ 低速拉杆就失速
                // ⚠ 用**全模型统一的有效失速速度**（2026-09-12 用户："做 1：修失速锚点"）：
                //   以前这里用 ap._stallSpeed（= 机型标称），而升力模型在 0.894×标称 就已经到升力峰值了，
                //   两个锚点打架（放襟翼时差 35%）。现在两边都用 DirectFlightAero.EffectiveStallKt。
                float vStallEff = DirectFlightAero.EffectiveStallKt(ap._stallSpeed) * Mathf.Sqrt(_smoothedG);
                if (kt >= vStallEff) { LastSeverity = 0f; return 0f; }

                float range = Mathf.Max(1f, cfg.StallSeverityRangeKt * _gFactor);
                float speedSev = Mathf.Clamp01((vStallEff - kt) / range);

                // 升力判据（攻角模型给的）：CL需求 > CLmax ⟺ V < Vs·√n —— 自带速度/密度/重量/过载，取较大者
                LastSeverity = Mathf.Max(speedSev, cfg.AeroSimEnabled ? DirectFlightAero.StallFromLift : 0f);
                return LastSeverity;
            }
            catch { LastSeverity = 0f; return 0f; }
        }

        /// <summary>
        /// 失速物理效果（每物理帧、在 OnFixedUpdate 之后调）：额外下沉 + 额外减速 + 直接转机体低头。
        /// 全程**不写 controlInput**，玩家的杆量/鼠标 aim 不受影响。
        /// </summary>
        public static void ApplyPhysics(FixedWingFlightPhysics fw)
        {
            try
            {
                float sev = LastSeverity;
                if (fw == null || sev <= 0.001f) return;
                var cfg = DirectFlightConfig.Loaded;
                if (cfg == null || !cfg.StallEnabled) return;

                float dt = Mathf.Max(0.0001f, GameTime.fixedDeltaTime);
                Transform t = fw.transform;
                if (t == null) return;

                // ① 速度矢量相对机身下偏：航迹额外下沉（升力没了 → 直接往下掉）
                float sink = sev * cfg.StallMaxSinkMps * _sinkFactor;
                if (sink > 0.001f) t.position += Vector3.down * (sink * dt * MeterPerUnit);

                // ② 额外减速
                float decel = sev * cfg.StallMaxDecelMps2 * _sinkFactor;
                if (decel > 0.001f) fw.Velocity = Mathf.Max(0f, fw.Velocity - decel * dt);

                // ③ 强制低头：直接转机体，机头朝世界正下方压（绕"机头×正下方"轴转，保滚转）
                float rate = cfg.StallPitchRateDeg * sev;
                if (rate > 0.01f)
                {
                    Vector3 fwd = t.forward;
                    Vector3 axis = Vector3.Cross(fwd, Vector3.down);
                    if (axis.sqrMagnitude > 1e-6f)
                        t.rotation = Quaternion.AngleAxis(rate * dt, axis.normalized) * t.rotation;
                }
            }
            catch { }
        }
    }
}
