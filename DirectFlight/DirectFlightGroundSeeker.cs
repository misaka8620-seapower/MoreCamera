using System;
using System.Collections.Generic;
using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// 直升机对地制导导弹（IR/TV/雷达）的“地面 mod 式”导引头：
    /// R 第一次：预热 0.5s → 搜索；搜索时 R：锁定视线锥内最近单位（没有单位就锁地面点）；
    /// 锁定后 R：发射。带锁定标识（HUD）。
    /// 激光/指令线导弹不走这里。
    /// </summary>
    internal static class DirectFlightGroundSeeker
    {
        internal enum Phase { Off, Warming, Searching, Locked }
        internal static Phase State { get; private set; }
        internal static ObjectBase LockedUnit { get; private set; }
        internal static Vector3 LockedPoint { get; private set; }
        internal static bool PointLocked { get; private set; }

        private const float WarmSec = 0.5f;
        private static float _phaseT;
        private static string _lastKey;

        internal static bool IsGroundSeekerWeapon(AmmunitionParameters ap)
        {
            try
            {
                if (ap == null || ap._type != Ammunition.Type.Missile) return false;
                if (ap._targetType == Ammunition.Target.AAW) return false;
                var g = ap._guidanceType;
                return g == AmmunitionParameters.GuidanceType.IRHoming
                    || g == AmmunitionParameters.GuidanceType.TVHoming
                    || g == AmmunitionParameters.GuidanceType.SemiActiveRadarHoming
                    || g == AmmunitionParameters.GuidanceType.ActiveRadarHoming
                    || g == AmmunitionParameters.GuidanceType.AntiRadiationHoming;
            }
            catch { return false; }
        }

        internal static bool IsRadarGroundMissile(AmmunitionParameters ap)
        {
            try
            {
                if (ap == null || ap._type != Ammunition.Type.Missile) return false;
                if (ap._targetType == Ammunition.Target.AAW) return false;
                var g = ap._guidanceType;
                return g == AmmunitionParameters.GuidanceType.SemiActiveRadarHoming
                    || g == AmmunitionParameters.GuidanceType.ActiveRadarHoming
                    || g == AmmunitionParameters.GuidanceType.AntiRadiationHoming;
            }
            catch { return false; }
        }

        internal static bool IsCurrentSelectedGroundSeeker
        {
            get
            {
                try
                {
                    if (!DirectFlightState.IsActive || DirectFlightState.Heli == null) return false;
                    return IsGroundSeekerWeapon(DirectFlightWeapons.CurrentSelAmmo());
                }
                catch { return false; }
            }
        }

        internal static void ResetOnSwitch()
        {
            State = Phase.Off;
            LockedUnit = null;
            PointLocked = false;
            LockedPoint = Vector3.zero;
            _phaseT = 0f;
            _lastKey = null;
        }

        internal static void Tick()
        {
            if (State == Phase.Warming && Time.unscaledTime - _phaseT >= WarmSec)
                State = Phase.Searching;
        }

        /// <summary>R：导引头开关/搜索/锁定（不发射）。</summary>
        internal static void HandleSeekerKey(ObjectBase host, AmmunitionParameters ap)
        {
            try
            {
                if (host == null || !IsGroundSeekerWeapon(ap)) return;
                string key = ap._ammunitionFileName;
                if (_lastKey != key) { ResetOnSwitch(); _lastKey = key; }
                switch (State)
                {
                    case Phase.Off:
                        State = Phase.Warming;
                        _phaseT = Time.unscaledTime;
                        LockedUnit = null;
                        PointLocked = false;
                        DirectFlightDebug.Info("DirectFlight: 对地导引头预热… (" + ap._ammunitionFileName + ")");
                        break;
                    case Phase.Warming:
                        break;
                    case Phase.Searching:
                        Acquire(host, ap);
                        break;
                    case Phase.Locked:
                        State = Phase.Off;
                        LockedUnit = null;
                        PointLocked = false;
                        DirectFlightDebug.Info("DirectFlight: 对地导引头解除锁定");
                        break;
                }
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 对地导引头按键异常: " + e.Message); }
        }

        /// <summary>B 发射前调用：已锁定则输出目标并清除锁定；未锁定返回 false。</summary>
        internal static bool TryGetLocked(out ObjectBase tgt, out Vector3 aim)
        {
            tgt = null;
            aim = Vector3.zero;
            try
            {
                if (State != Phase.Locked) return false;
                tgt = LockedUnit != null && !LockedUnit.IsDestroyed ? LockedUnit : null;
                aim = tgt != null ? tgt.transform.position : LockedPoint;
                State = Phase.Off;
                LockedUnit = null;
                PointLocked = false;
                return true;
            }
            catch { return false; }
        }

        private static void Acquire(ObjectBase host, AmmunitionParameters ap)
        {
            ObjectBase unit = FindTarget(host, ap);
            if (unit != null)
            {
                LockedUnit = unit;
                PointLocked = false;
                LockedPoint = unit.transform.position;
                State = Phase.Locked;
                DirectFlightDebug.Info("DirectFlight: 对地导引头锁定单位 " + NameOf(unit));
            }
            else if (IsRadarGroundMissile(ap))
            {
                // 雷达弹是对目标/单位的（AGM-114L 等），不能锁地面点当指令弹用
                LockedUnit = null;
                PointLocked = false;
                State = Phase.Searching;
                DirectFlightDebug.Info("DirectFlight: 雷达导引头视场内无单位，继续搜索");
            }
            else
            {
                LockedUnit = null;
                PointLocked = true;
                LockedPoint = DirectFlightOpticalCamera.CurrentAimPoint(DirectFlightState.Heli);
                State = Phase.Locked;
                DirectFlightDebug.Info("DirectFlight: 对地导引头锁定地面点");
            }
        }

        private static ObjectBase FindTarget(ObjectBase host, AmmunitionParameters ap)
        {
            try
            {
                Camera cam = DirectFlightHud.MainCam();
                if (cam == null) return null;
                float fov = ap._seekerFOV > 0.1f ? ap._seekerFOV
                          : (ap._seekerGimbalFOV > 0.1f ? ap._seekerGimbalFOV : 30f);
                float range = ap._seekerActiveRange > 0.1f ? ap._seekerActiveRange
                            : (ap._seekerPassiveRange > 0.1f ? ap._seekerPassiveRange
                            : ap._maxLaunchRangeInMiles * 27.559496f);
                if (range <= 0.1f) range = DirectFlightFocus.MaxRangeUnity;
                Vector3 origin = cam.transform.position;
                Vector3 fwd = cam.transform.forward;
                ObjectBase best = null;
                float bestAng = fov;
                var om = Singleton<ObjectsManager>.Instance;
                if (om == null) return null;
                if (om.ListOfAllAIUnits != null)
                    Scan(om.ListOfAllAIUnits, origin, fwd, range, host, ref best, ref bestAng);
                if (om.ListOfAllNonAIUnits != null)
                    Scan(om.ListOfAllNonAIUnits, origin, fwd, range, host, ref best, ref bestAng);
                if (om._listOfAllObjects != null)
                    Scan(om._listOfAllObjects, origin, fwd, range, host, ref best, ref bestAng);
                if (om._listOfAllUnits != null)
                    Scan(om._listOfAllUnits, origin, fwd, range, host, ref best, ref bestAng);
                return best;
            }
            catch { return null; }
        }

        private static void Scan(List<ObjectBase> list, Vector3 origin, Vector3 fwd, float range,
                                 ObjectBase host, ref ObjectBase best, ref float bestAng)
        {
            for (int i = 0; i < list.Count; i++)
            {
                ObjectBase o = list[i];
                if (o == null || o.transform == null || o.IsDestroyed || ReferenceEquals(o, host)) continue;
                bool unit = false;
                try { unit = o.isUnit(); } catch { }
                if (!unit) continue;
                Vector3 d = o.transform.position - origin;
                float mag = d.magnitude;
                if (mag < 1f || mag > range) continue;
                float ang = Vector3.Angle(fwd, d);
                if (ang < bestAng) { bestAng = ang; best = o; }
            }
        }

        private static string NameOf(ObjectBase o)
        {
            try { return o.DisplayNameShort; } catch { return "?"; }
        }
    }
}
