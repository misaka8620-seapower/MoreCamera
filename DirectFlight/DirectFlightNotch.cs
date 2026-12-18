using System;
using System.Collections.Generic;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// 39 机动（Notch）干扰（2026-12-04 用户；2026-12-05 二改）：
    /// ① **自动规避**：来袭雷达弹在 5km 内、且“去掉导弹自身速度后的相对接近率”连续 1s
    ///    低于 NotchSpeedMps 时，每 0.5s 按 NotchChance（默认 0.3）判定；命中后让该弹
    ///    强制按当前航向直线飞 NotchDurationSec 秒（自造保底，不是箔条）。
    /// ② **手动干扰弹额外效果**：玩家按干扰弹键（默认 X）释放干扰弹时，若此刻满足 39 条件（同一 5km +
    ///    径向速度阈值），对每枚仍在追踪本机的雷达弹**直接**改追本次打出去的那发箔条（无概率判定），
    ///    写原版 `SeekerBase._lockedOnCountermeasure` / `Missile.CurrentIntendedTargetObject`
    ///    交给原版箔条制导。干扰弹本身不由本类自动释放。
    /// </summary>
    internal static class DirectFlightNotch
    {
        private sealed class State
        {
            public double LastCheck;
            public double Until;
            public double InSpeedSince;   // 径向速度连续低于阈值的起始时刻（保持 1s 以上才允许自动触发）
            public double LastLog;
        }

        private static readonly Dictionary<Missile, State> _states = new Dictionary<Missile, State>();
        private static readonly List<Missile> _dead = new List<Missile>();
        private static readonly List<ChaffCloud> _freshChaff = new List<ChaffCloud>();
        private const double CheckInterval = 0.5;
        private const float MaxRangeM = 5000f;

        /// <summary>每帧（驾驶中）：自动 39 规避判定（0.2 概率 → 强制直线 NotchDurationSec 秒）。</summary>
        internal static void Tick()
        {
            try
            {
                if (!DirectFlightState.IsActive) return;
                var host = DirectFlightState.Piloted;
                if (host == null || host.transform == null) return;
                var cfg = DirectFlightConfig.Loaded;
                if (!cfg.NotchEnabled) return;

                double now = GameTime.missionElapsedTime;

                if (_states.Count > 0)
                {
                    _dead.Clear();
                    foreach (var kv in _states)
                        if (kv.Key == null || kv.Key.IsDestroyed) _dead.Add(kv.Key);
                    for (int i = 0; i < _dead.Count; i++) _states.Remove(_dead[i]);
                }

                var incoming = host._incomingWeapons;
                if (incoming == null) return;
                Vector3 hp = host.transform.position;
                for (int i = 0; i < incoming.Count; i++)
                {
                    var m = incoming[i] as Missile;
                    if (m == null || m.IsDestroyed || m.transform == null) continue;
                    if (!ReferenceEquals(m.CurrentIntendedTargetObject, host)) continue; // 只处理在追踪本机的弹
                    if (!IsRadarGuided(m)) continue;                                    // 39 只影响雷达弹（IR/TV/线导不受影响）
                    // 只有导引头当前确实有本机回波时才“冻结”。
                    // 无回波时导弹本来就在按记忆/外推点飞，再触发只会把它按本机实时位置刷新（反而喂位置）。
                    if (m._seeker == null || !ReferenceEquals(m._seeker._lockedOnTarget, host)) continue;
                    if (m._seeker._lockedOnCountermeasure != null) continue;            // 已经在追箔条，不再强制直线

                    State st;
                    if (!_states.TryGetValue(m, out st)) { st = new State(); _states[m] = st; }
                    if (st.Until > now) continue;      // 已在干扰中

                    if (now - st.LastCheck < CheckInterval) continue;
                    st.LastCheck = now;

                    // 相对接近率：去掉导弹自身速度后，本机沿“导弹→本机”方向的径向速度
                    Vector3 los = hp - m.transform.position;
                    if (los.sqrMagnitude < 1e-6f) continue;
                    // 39 仅在 5km 内生效
                    float distM = los.magnitude * DirectFlightGeo.MeterPerUnit;
                    if (distM > MaxRangeM) { st.InSpeedSince = 0; continue; }
                    los.Normalize();
                    float radialMps = Mathf.Abs(Vector3.Dot(host._velocityVecInUnity, los)) * DirectFlightGeo.MeterPerUnit;
                    // 速度条件需连续保持 1s 以上才允许触发；任一次超阈值就重置计时
                    if (radialMps >= cfg.NotchSpeedMps) { st.InSpeedSince = 0; continue; }
                    if (st.InSpeedSince <= 0) st.InSpeedSince = now;
                    if (now - st.InSpeedSince < 1.0) continue;

                    if (Globals._rnd.NextDouble() >= cfg.NotchChance) continue;
                    st.Until = now + cfg.NotchDurationSec;
                    // 干扰期间：强制导弹直线飞行
                    try
                    {
                        DirectFlightDebug.Info("DirectFlight: 39 机动干扰 " + m.getUIDAndName() +
                            " 径向 " + radialMps.ToString("0") + " m/s，强制直线飞行" +
                            cfg.NotchDurationSec.ToString("0.#") + "s");
                    }
                    catch { }
                }
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 39 机动异常: " + e.Message);
            }
        }

        /// <summary>
        /// 玩家**手动**释放干扰弹后调用（干扰弹键，默认 X）：若此刻满足 39 条件，
        /// 直接把来袭雷达弹指引到本次打出去的那发箔条（不再掷概率）。
        /// </summary>
        internal static void OnManualChaff(ObjectBase host)
        {
            try
            {
                if (!DirectFlightState.IsActive || host == null || host.transform == null) return;
                var cfg = DirectFlightConfig.Loaded;
                if (!cfg.NotchEnabled) return;

                double now = GameTime.missionElapsedTime;
                DirectFlightCountermeasures.FreshChaff(host, now - 0.15, _freshChaff);
                if (_freshChaff.Count == 0)
                {
                    DirectFlightDebug.Info("DirectFlight: 39 手动干扰未找到刚释放的箔条（本机干扰弹是否就绪？）");
                    return;
                }

                var incoming = host._incomingWeapons;
                if (incoming == null) return;
                Vector3 hp = host.transform.position;
                int eligible = 0, spoofed = 0;

                for (int i = 0; i < incoming.Count; i++)
                {
                    var m = incoming[i] as Missile;
                    if (m == null || m.IsDestroyed || m.transform == null) continue;
                    if (!ReferenceEquals(m.CurrentIntendedTargetObject, host)) continue;
                    if (!IsRadarGuided(m)) continue;

                    SeekerBase sk = m._seeker;
                    if (sk == null || sk._lockedOnCountermeasure != null) continue;

                    // 已在自动 39 强制直线窗口内的弹不再改追箔条（避免两套机制互相覆盖）
                    State st;
                    if (_states.TryGetValue(m, out st) && st.Until > now) continue;

                    // 39 条件：5km 内 + 去掉导弹速度后的径向接近率低于阈值
                    Vector3 los = hp - m.transform.position;
                    if (los.sqrMagnitude < 1e-6f) continue;
                    float distM = los.magnitude * DirectFlightGeo.MeterPerUnit;
                    if (distM > MaxRangeM) continue;
                    los.Normalize();
                    float radialMps = Mathf.Abs(Vector3.Dot(host._velocityVecInUnity, los)) * DirectFlightGeo.MeterPerUnit;
                    if (radialMps >= cfg.NotchSpeedMps) continue;

                    eligible++;
                    // 无概率判定：直接指引到本次打出去的那发箔条（取最新释放的一发）
                    ChaffCloud chaff = LaunchedChaff(m.transform.position);
                    if (chaff == null) continue;
                    SpoofToChaff(m, sk, chaff);
                    spoofed++;
                }

                if (spoofed > 0)
                {
                    DirectFlightDebug.Info("DirectFlight: 39 条件手动干扰弹，直接指引 "
                        + spoofed + "/" + eligible + " 枚来袭弹追本次箔条");
                }
                else if (eligible > 0)
                {
                    DirectFlightDebug.Info("DirectFlight: 39 手动干扰弹 "
                        + eligible + " 枚满足条件但未找到可用箔条云");
                }
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 39 手动干扰弹异常: " + e.Message);
            }
        }

        /// <summary>
        /// 取“本次打出去的那发箔条”：优先释放时间最新的一发（同一次按键可能打出多枚，
        /// 则取离导弹最近的一枚）。不再从所有新鲜箔条里随机/按距离挑旧的。
        /// </summary>
        private static ChaffCloud LaunchedChaff(Vector3 from)
        {
            ChaffCloud best = null;
            double bestTime = double.MinValue;
            float bestSq = float.MaxValue;
            for (int i = 0; i < _freshChaff.Count; i++)
            {
                ChaffCloud c = _freshChaff[i];
                if (c == null || c.IsDestroyed || c.transform == null) continue;
                float sq = (c.transform.position - from).sqrMagnitude;
                if (c._launchTime > bestTime + 1e-6)
                {
                    best = c;
                    bestTime = c._launchTime;
                    bestSq = sq;
                }
                else if (Math.Abs(c._launchTime - bestTime) <= 1e-6 && sq < bestSq)
                {
                    best = c;
                    bestSq = sq;
                }
            }
            return best;
        }

        /// <summary>走原版箔条锁定路径：让该弹把诱饵当目标，后续制导由原版 `_lockedOnCountermeasure` 分支处理。</summary>
        private static void SpoofToChaff(Missile m, SeekerBase sk, ChaffCloud chaff)
        {
            try
            {
                sk._lockedOnCountermeasure = chaff;
                sk._keepTarget = false;
                sk._firstLockedOnTarget = null;
                try { sk._ignoredObjects.Remove(chaff); } catch { }
                try { sk.setCurrentTarget(chaff); } catch { }

                m._wasSpoofed = true;
                m.CurrentIntendedTargetObject = chaff;
                m._currentKnownTargetPosition = chaff.transform.position;
                m.InitialTargetGeoPosition = chaff._geoPosition;
                m.AimPointGeoPosition = chaff._geoPosition;
                m._lastKnownTargetVelocity = chaff.UnityVelocityVector;

                // 清掉自动 39 的强制直线窗口，避免两套制导互相覆盖
                State st;
                if (_states.TryGetValue(m, out st)) st.Until = 0;
            }
            catch { }
        }

        /// <summary>是否雷达制导导弹（39 只对这类弹生效）：半主动/主动雷达/反辐射，或无线电指令中段。</summary>
        private static bool IsRadarGuided(Missile m)
        {
            try
            {
                var ap = m != null ? m._ap : null;
                if (ap == null) return false;
                var g = ap._guidanceType;
                if (g == AmmunitionParameters.GuidanceType.SemiActiveRadarHoming ||
                    g == AmmunitionParameters.GuidanceType.ActiveRadarHoming ||
                    g == AmmunitionParameters.GuidanceType.AntiRadiationHoming) return true;
                var mc = ap._midCourseCorrection;
                return mc != null && mc.IsRadioCommand;   // 无线电指令（雷达指令）弹
            }
            catch { return false; }
        }

        /// <summary>该弹当前是否处于 39 强制直线飞行窗口内。</summary>
        internal static bool IsStraightForced(Missile m)
        {
            try
            {
                if (m == null) return false;
                State st;
                return _states.TryGetValue(m, out st) && st.Until > GameTime.missionElapsedTime;
            }
            catch { return false; }
        }

        /// <summary>游戏每次更新完导弹目标位置后：干扰中的弹强制按当前航向直线飞。</summary>
        internal static void OnTargetDataUpdated(Missile m)
        {
            try
            {
                if (m == null || m.transform == null) return;
                State st;
                if (!_states.TryGetValue(m, out st)) return;
                if (st.Until <= GameTime.missionElapsedTime) return;
                if (m._seeker != null && m._seeker._lockedOnCountermeasure != null) return; // 已改追箔条
                Vector3 p = m.transform.position + m.transform.forward * 5000f;
                var gp = new GeoPosition(p);
                m._currentKnownTargetPosition = p;
                m._lastKnownTargetVelocity = Vector3.zero;
                m.InitialTargetGeoPosition = gp;
                m.AimPointGeoPosition = gp;
                m._targetInterceptPosition = gp;
                if (GameTime.missionElapsedTime - st.LastLog >= 1.0)
                {
                    st.LastLog = GameTime.missionElapsedTime;
                    DirectFlightDebug.Info("[39直线] " + m.getUIDAndName() + " 生效中");
                }
            }
            catch { }
        }
    }

    [HarmonyPatch(typeof(Missile), "UpdateTargetData")]
    internal static class DirectFlightNotchPatch
    {
        private static void Postfix(Missile __instance)
        {
            DirectFlightNotch.OnTargetDataUpdated(__instance);
        }
    }

    /// <summary>
    /// 强制直线兜底：导弹的转向最终都走 setCourseTowardsPosition。
    /// 干扰窗口内把所有传入的导引点改成弹正前方，避免航点/末制导分支绕过目标数据覆盖。
    /// </summary>
    [HarmonyPatch(typeof(WeaponBase), "setCourseTowardsPosition",
        new[] { typeof(Vector3), typeof(bool), typeof(bool) })]
    internal static class DirectFlightNotchCoursePatch
    {
        private static void Prefix(WeaponBase __instance, ref Vector3 targetPosition)
        {
            try
            {
                var m = __instance as Missile;
                if (m == null || m.transform == null || !DirectFlightNotch.IsStraightForced(m)) return;
                targetPosition = m.transform.position + m.transform.forward * 5000f;
            }
            catch { }
        }
    }
}
