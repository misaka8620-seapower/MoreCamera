using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// 直接偏航通道（2026-11-11 用户："无法直接作用偏航方向，导致无法在偏航轴对齐 aim 点"）。
    ///
    /// 背景（0.8.7 反编译实证 `FixedWingFlightPhysics.FlyAerodynamics`）：
    ///   ① 方法里 **YawRate = 0f** —— 偏航角速度根本不参与旋转；
    ///   ② 机体转向唯一来源是 `Cross(fwd, 升力+侧力+重力投影)`；偏航杆量写的 `_betaCmd` 只让
    ///      `Sideslip` 产生 `num7 = 0.1×MaxLiftG×β/StallAoA` 的侧力（β 最大 3° 时约 0.1G），
    ///      在 250 m/s 下只有 ~0.4°/s —— 机头几乎不转，无法在偏航轴上把机头对到 aim。
    ///
    /// 做法：不碰原版物理，在 `OnFixedUpdate` Postfix（原版 `FixedUpdateBody` 已算完姿态、`_poseCached` 已复位）
    ///   把最终偏航杆量积分成**机体绕上轴的偏航角速度**，直接转 transform.rotation —— 与 B 键俯仰增强
    ///   （DirectFlightPilot.cs 里的 `PitchBoost`）同一套"直接转机体"思路。下一帧 `CachePose()` 会把新姿态
    ///   读回去，位置也按新机头方向平移，姿态/航迹保持自洽。
    ///
    /// 分工：
    ///   - `DirectYawEnabled=true`（默认）→ 本通道接管偏航，InputPatch 不再写 `_betaCmd`（避免侧滑+偏航双算）；
    ///   - 气动模拟自己接管偏航力矩（AeroSimEnabled + AeroYawMomentEnabled）→ 本通道让位；
    ///   - 关掉 DirectYawEnabled → 回到原来的 `_betaCmd` 侧滑路径。
    ///
    /// 符号：ActiveCommand.y 与 controlInput.y 一致（+1 = 右舵 E / -1 = 左舵 Q），
    ///   `Quaternion.AngleAxis(+角, up)` 把 forward 转向 right = 右偏。
    /// </summary>
    internal static class DirectFlightDirectYaw
    {
        private static float _rateDeg;   // 当前偏航角速度（度/秒，带响应平滑）

        /// <summary>0.8.7 独有的 `_betaCmd` 字段是否存在（0.9.0 已删除）。</summary>
        private static int _betaFieldState; // 0=未查 1=存在 2=不存在

        private static bool HasBetaCmdField()
        {
            if (_betaFieldState == 0)
                _betaFieldState = AccessTools.Field(typeof(FixedWingFlightPhysics), "_betaCmd") != null ? 1 : 2;
            return _betaFieldState == 1;
        }

        /// <summary>是否由本通道接管偏航（供 InputPatch 判断要不要写 _betaCmd）。</summary>
        internal static bool OwnsYaw(DirectFlightConfig cfg)
        {
            if (cfg == null || !cfg.DirectYawEnabled) return false;
            // 0.9.0：原版 `FlyControlRates` 已把 `controlInput.y` 直接绕机体上轴转（偏航恢复），
            // 再叠加本通道会双算 → 让位给原版。
            if (!HasBetaCmdField()) return false;
            // 气动模型自己会绕 up 施加偏航力矩 → 不叠加
            if (cfg.AeroSimEnabled && cfg.AeroYawMomentEnabled) return false;
            return true;
        }

        /// <summary>重置（进退驾驶/切模式时调用，避免残留角速度）。</summary>
        internal static void Reset()
        {
            _rateDeg = 0f;
        }

        /// <summary>每个物理步、原版 FixedUpdateBody 之后调用。</summary>
        internal static void Apply(FixedWingFlightPhysics fw)
        {
            var cfg = DirectFlightConfig.Loaded;
            if (!OwnsYaw(cfg) || fw == null || fw.transform == null
                || !DirectFlightState.IsActive
                || !ReferenceEquals(DirectFlightState.Fw, fw))
            {
                _rateDeg = 0f;
                return;
            }

            float dt = GameTime.fixedDeltaTime;
            if (dt <= 0f) return;

            // 杆量 → 目标角速度；响应带宽做指数平滑（松杆自动衰减回 0）
            float cmd = Mathf.Clamp(DirectFlightState.ActiveCommand.y, -1f, 1f);
            float target = cmd * cfg.DirectYawRateMaxDeg;
            float k = 1f - Mathf.Exp(-Mathf.Max(0.5f, cfg.DirectYawResponse) * dt);
            _rateDeg = Mathf.Lerp(_rateDeg, target, k);

            if (Mathf.Abs(_rateDeg) < 0.01f)
            {
                _rateDeg = 0f;
                return;
            }

            Transform t = fw.transform;
            t.rotation = Quaternion.AngleAxis(_rateDeg * dt, t.up) * t.rotation;
        }
    }
}
