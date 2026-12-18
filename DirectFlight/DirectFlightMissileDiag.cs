using System;
using System.Collections.Generic;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// 诊断（2026-12-05，仅日志，不改行为）：
    /// 追踪本机的来袭弹，每 0.5s 打一行它实际使用的制导状态，用来判断
    /// “断链/无回波后为什么还在跟”——是导引头仍有回波（_lockedOnTarget/最强回波），
    /// 还是 TargetMemory 在按旧速度外推，还是链路其实没断（ConnectionLost=false）。
    /// </summary>
    internal static class DirectFlightMissileDiag
    {
        private sealed class State { public float Next; }
        private static readonly Dictionary<Missile, State> _states = new Dictionary<Missile, State>();
        private static readonly List<Missile> _dead = new List<Missile>();

        internal static void Log(Missile m)
        {
            try
            {
                if (m == null || m._ap == null) return;
                var host = DirectFlightState.Piloted;
                if (host == null) return;

                bool targetsHost = ReferenceEquals(m.CurrentIntendedTargetObject, host) ||
                                   ReferenceEquals(m.CurrentTarget, host) ||
                                   ReferenceEquals(m._seeker != null ? m._seeker._lockedOnTarget : null, host);
                if (!targetsHost) return;

                if (_states.Count > 128)
                {
                    _dead.Clear();
                    foreach (var kv in _states) if (kv.Key == null || kv.Key.IsDestroyed) _dead.Add(kv.Key);
                    for (int i = 0; i < _dead.Count; i++) _states.Remove(_dead[i]);
                }
                State st;
                if (!_states.TryGetValue(m, out st)) { st = new State(); _states[m] = st; }
                float now = Time.unscaledTime;
                if (now < st.Next) return;
                st.Next = now + 0.5f;

                var sk = m._seeker;
                double num = GameTime.missionElapsedTime - m._lostGuidanceTime;
                Vector3 tp = host.transform.position;
                float errM = Vector3.Distance(m._currentKnownTargetPosition, tp) * DirectFlightGeo.MeterPerUnit;
                float distNm = Vector3.Distance(m.transform.position, tp) * DirectFlightGeo.MeterPerUnit / 1852f;
                string locked = sk != null && sk._lockedOnTarget != null ? NameOf(sk._lockedOnTarget) : "-";
                string echo = sk != null && sk._strongestSensorEcho != null && sk._strongestSensorEcho._objectBase != null
                    ? NameOf(sk._strongestSensorEcho._objectBase) : "-";
                string counter = sk != null && sk._lockedOnCountermeasure != null ? NameOf(sk._lockedOnCountermeasure) : "-";

                DirectFlightDebug.Info(string.Format(
                    "[导弹诊断] {0} 距离={1:F1}nm 阶段={2} 外导={3} 断链={4}/{5} 导引头on={6} keepTarget={7} 锁定={8} 最强回波={9} 干扰源={10} 目标={11} num={12:F1}s 已知点误差={13:F0}m 弹速={14:F0}kn 目标速={15:F0}kn",
                    NameOf(m), distNm, m._flightStage, m._requiresExternalGuidance,
                    m.ConnectionLost.Value, m.ConnectionLostForever.Value,
                    sk != null && sk.isActive(), sk != null && sk._keepTarget,
                    locked, echo, counter, NameOf(m.CurrentTarget),
                    num, errM, m._velocityInKnots, host._velocityInKnots));
            }
            catch { }
        }

        private static string NameOf(ObjectBase o)
        {
            try { return o != null ? o.getUIDAndName() : "null"; }
            catch { return "?"; }
        }
    }

    [HarmonyPatch(typeof(Missile), "CalcEstimatedTargetPosition")]
    internal static class DirectFlightMissileDiagPatch
    {
        private static void Postfix(Missile __instance)
        {
            DirectFlightMissileDiag.Log(__instance);
        }
    }
}
