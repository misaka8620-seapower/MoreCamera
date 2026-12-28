using System;
using System.Collections.Generic;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace DirectGroundMod
{
    /// <summary>
    /// 导弹：
    /// 1) WireGuided / RadioCommand → 人工指令线，发射后用主武器 AIM 线喂 AimPoint；
    /// 2) None / Datalink + IR / SARH / ARH → 移植飞控 DLL 的搜索-锁定-发射状态机。
    /// </summary>
    internal static class DirectGroundMissiles
    {
        internal enum Phase { Off, Warming, Searching, Locked }
        internal static Phase State { get; private set; }
        internal static ObjectBase Locked { get; private set; }
        internal static bool GroundPointLocked { get; private set; }
        internal static Vector3 GroundPoint { get; private set; }

        private static readonly Dictionary<Missile, Vector3> _pointTargets = new Dictionary<Missile, Vector3>();
        private static readonly HashSet<Missile> _originalGuidance = new HashSet<Missile>();
        private static readonly List<Missile> _deadGuidanceKeys = new List<Missile>();
        private static float _searchLogTime;
        private static float _warmTimer;
        private static bool _pendingGroundLock;
        private static readonly List<ObjectBase> Scratch = new List<ObjectBase>();

        private static bool IsIrTv(AmmunitionParameters ap)
        {
            return ap != null && (ap._guidanceType == AmmunitionParameters.GuidanceType.IRHoming ||
                                  ap._guidanceType == AmmunitionParameters.GuidanceType.TVHoming);
        }

        private static bool IsGroundSeeker(AmmunitionParameters ap)
        {
            return IsIrTv(ap) && ap._targetType != Ammunition.Target.AAW;
        }

        /// <summary>无制导火箭（MLRS / 航空火箭弹，GuidanceType=None 且非指令线）：不需要锁定，可直接发射。</summary>
        private static bool IsUnguidedRocket(AmmunitionParameters ap)
        {
            return ap != null &&
                   ap._guidanceType == AmmunitionParameters.GuidanceType.None &&
                   !IsManualLine(ap) &&
                   (ap._type == Ammunition.Type.MLRS || ap._type == Ammunition.Type.AerialRocket);
        }

        internal static bool IsAirIrCurrent
        {
            get
            {
                var a = ActiveAmmo;
                return a != null && IsIrTv(a._ap) && a._ap._targetType == Ammunition.Target.AAW;
            }
        }

        internal static bool IsGroundIrTvCurrent
        {
            get
            {
                var a = ActiveAmmo;
                return a != null && IsIrTv(a._ap) && a._ap._targetType != Ammunition.Target.AAW;
            }
        }

        internal static void Reset()
        {
            if (ViewMissile != null) ExitView();
            _designatedMissile = null; HasDesignation = false; DesignatedUnit = null; AimLocked = true;
            State = Phase.Off;
            Locked = null;
            GroundPointLocked = false;
            _pendingGroundLock = false;
            _warmTimer = 0f;
            _pointTargets.Clear();
            _originalGuidance.Clear();
            Scratch.Clear();
        }

        internal static Ammunition ActiveAmmo
        {
            get { return CurrentAmmo(MissileGroup()); }
        }

        internal static bool IsIrCurrent
        {
            get
            {
                var a = ActiveAmmo;
                return a != null && a._ap != null && a._ap._guidanceType == AmmunitionParameters.GuidanceType.IRHoming;
            }
        }

        internal static bool IsRadarCurrent
        {
            get
            {
                var a = ActiveAmmo;
                if (a == null || a._ap == null) return false;
                var g = a._ap._guidanceType;
                return g == AmmunitionParameters.GuidanceType.SemiActiveRadarHoming ||
                       g == AmmunitionParameters.GuidanceType.ActiveRadarHoming;
            }
        }

        internal static float SearchConeDeg
        {
            get
            {
                var a = ActiveAmmo;
                if (a == null || a._ap == null) return 30f;
                if (a._ap._seekerFOV > 0.1f) return a._ap._seekerFOV;
                if (a._ap._seekerGimbalFOV > 0.1f) return a._ap._seekerGimbalFOV;
                return 30f;
            }
        }

        internal static WeaponGroup MissileGroup()
        {
            foreach (var g in DirectGroundWeapons.Groups)
                if (g.Priority == 2 && Alive(g)) return g;
            return null;
        }

        private static bool Alive(WeaponGroup g)
        {
            if (g == null) return false;
            foreach (var m in g.Members)
                if (m != null && !m.Inoperable.Value) return true;
            return false;
        }

        private static Ammunition CurrentAmmo(WeaponGroup g)
        {
            if (g == null) return null;
            foreach (var m in g.Members)
            {
                if (m == null) continue;
                if (m._ammoForEngage != null) return m._ammoForEngage;
                if (m._ammunitionOnWeapon != null) return m._ammunitionOnWeapon;
                if (m._vwp != null && !string.IsNullOrEmpty(m._vwp._ammunitionFileName))
                {
                    var a = DirectGroundState.Host.getAmmunitionByName(m._vwp._ammunitionFileName);
                    if (a != null) return a;
                }
                if (m._vwp != null && m._vwp._associatedMagazine != null &&
                    m._vwp._associatedMagazine._ammunitionList != null &&
                    m._vwp._associatedMagazine._ammunitionList.Count > 0)
                    return m._vwp._associatedMagazine._ammunitionList[0];
            }
            return null;
        }

        internal static bool IsManualLine(AmmunitionParameters ap)
        {
            return ap != null && ap._midCourseCorrection != null &&
                   (ap._midCourseCorrection.IsWireGuided || ap._midCourseCorrection.IsRadioCommand);
        }

        // 人工指令线：直接把“操舵目标点”喂给游戏自己的转向函数，
        // 不再依赖 _currentKnownTargetPosition/航点/状态机——距离再远也跟准星。
        private const float LookaheadMeters = 150f;

        internal static void ApplyPatches(Harmony h)
        {
            try
            {
                var m = AccessTools.Method(typeof(WeaponBase), "setCourseTowardsPosition",
                    new[] { typeof(Vector3), typeof(bool), typeof(bool) });
                if (m == null) { DirectGroundDebug.Warn("未找到 WeaponBase.setCourseTowardsPosition"); return; }
                h.Patch(m, prefix: new HarmonyMethod(typeof(DirectGroundMissiles), nameof(ManualCoursePrefix)));
                DirectGroundDebug.Info("已挂载指令线导弹人工操舵补丁");
            }
            catch (Exception e) { DirectGroundDebug.Warn("指令线导弹补丁失败: " + e.Message); }
        }

        /// <summary>自动提前量：按目标当前速度迭代求导弹-目标交会点（锁定目标有效时）。</summary>
        internal static bool TryGetLeadPoint(Missile m, out Vector3 lead)
        {
            lead = Vector3.zero;
            try
            {
                var t = DirectGroundState.LockTarget;
                if (t == null || t.IsDestroyed) return false;
                lead = LeadPoint(m, t);
                return true;
            }
            catch { return false; }
        }

        /// <summary>对指定目标求交会点（导弹速度迭代）。</summary>
        internal static Vector3 LeadPoint(Missile m, ObjectBase t)
        {
            Vector3 tp = t.transform.position;
            Vector3 tv = t._velocityVecInUnity;
            Vector3 mp = m != null && m.transform != null ? m.transform.position : DirectGroundWeapons.MainMuzzle;
            float speed = 0f;
            if (m != null) speed = m._velocityInUnity;
            if (speed < 1f && m != null && m._ap != null) speed = m._ap._muzzleVelocityInUnity;
            if (speed < 1f) speed = 10f;
            float tt = Vector3.Distance(tp, mp) / speed;
            for (int i = 0; i < 6; i++)
            {
                Vector3 ip = tp + tv * tt;
                tt = Vector3.Distance(ip, mp) / speed;
            }
            return tp + tv * tt;
        }

        // ================= 导弹导引头视角（H） =================
        internal static Missile ViewMissile { get; private set; }
        internal static bool ViewActive { get { return ViewMissile != null && !ViewMissile.IsDestroyed; } }
        internal static bool AimLocked = true;                 // 默认锁定
        internal static ObjectBase DesignatedUnit { get; private set; }
        internal static Vector3 DesignatedPos { get; private set; }
        internal static bool HasDesignation { get; private set; }
        internal static float ViewYaw, ViewPitch;              // 球头角偏移（度，相对弹体）
        internal static float ViewZoom = 8f, ViewZoomTarget = 8f;
        internal static bool ViewThermal;
        private static DirectGroundThermal.Mode _savedThermal = DirectGroundThermal.Mode.Off;

        internal static bool ViewIsIr
        {
            get
            {
                return ViewMissile != null && ViewMissile._ap != null &&
                       ViewMissile._ap._guidanceType == AmmunitionParameters.GuidanceType.IRHoming;
            }
        }
        private static Missile _designatedMissile;
        private struct LaunchTarget { public ObjectBase Unit; public Vector3 Point; }
        private static readonly Dictionary<Missile, LaunchTarget> _launchTargets = new Dictionary<Missile, LaunchTarget>();
        private static readonly List<Missile> _deadLaunchKeys = new List<Missile>();
        private static readonly Dictionary<GameObject, int> HiddenMissileLayers = new Dictionary<GameObject, int>();
        private static int _oldMissileCullMask = -1;
        private static readonly RaycastHit[] DesignateHits = new RaycastHit[64];

        internal static float GimbalHalfAngle
        {
            get
            {
                var ap = ViewMissile != null && ViewMissile._ap != null ? ViewMissile._ap
                       : (ActiveAmmo != null ? ActiveAmmo._ap : null);
                float fov = ap != null
                    ? (ap._seekerGimbalFOV > 0.1f ? ap._seekerGimbalFOV : (ap._seekerFOV > 0.1f ? ap._seekerFOV : 60f))
                    : 60f;
                return Mathf.Clamp(fov * 0.5f, 5f, 89f);
            }
        }

        internal static Vector3 ViewDir
        {
            get
            {
                if (ViewMissile == null || ViewMissile.transform == null) return Vector3.forward;
                return (ViewMissile.transform.rotation * Quaternion.Euler(-ViewPitch, ViewYaw, 0f)) * Vector3.forward;
            }
        }

        internal static void ToggleView()
        {
            if (ViewActive) { ExitView(); return; }
            Missile candidate = FindViewCandidate();
            if (candidate == null)
            {
                DirectGroundState.Message(DirectGroundUiText.T("msg_mv_no_missile", "没有在飞的指令线导弹"));
                return;
            }
            ViewMissile = candidate;
            ViewZoom = 8f; ViewZoomTarget = 8f;
            AimLocked = true;
            // IR 导弹导引头：默认热像，可切 FLIR-TV；其余导引头默认 FLIR-TV（替代白光）
            _savedThermal = DirectGroundThermal.Current;
            ViewThermal = false;
            try
            {
                if (candidate._ap != null && candidate._ap._guidanceType == AmmunitionParameters.GuidanceType.IRHoming)
                {
                    ViewThermal = true;
                    DirectGroundThermal.SetMode(DirectGroundThermal.Mode.WhiteHot);
                }
                else
                {
                    DirectGroundThermal.SetTvFilter();
                }
            }
            catch { }
            if (_designatedMissile != candidate || !HasDesignation)
            {
                // 默认目标点 = 这发导弹自己的目标（发射时锁定的单位/瞄准点）
                ObjectBase t = null;
                Vector3 pt = Vector3.zero;
                bool have = false;
                LaunchTarget lt;
                if (_launchTargets.TryGetValue(candidate, out lt))
                {
                    if (lt.Unit != null && !lt.Unit.IsDestroyed) { t = lt.Unit; pt = lt.Unit.transform.position; have = true; }
                    else if (lt.Point.sqrMagnitude > 1e-6f) { pt = lt.Point; have = true; }
                }
                if (!have)
                {
                    t = candidate.CurrentIntendedTargetObject;
                    if (t != null && !t.IsDestroyed) { pt = t.transform.position; have = true; }
                    else { t = null; }
                }
                if (!have) { pt = candidate.AimPointGeoPosition.ToUnity(); have = true; }
                _designatedMissile = candidate;
                DesignatedUnit = t; DesignatedPos = pt; HasDesignation = have;
            }
            // 进入即对准目标点（球头限界内）
            UpdateLockedOffsets();
            try
            {
                Vector3 tgt = DesignatedUnit != null && !DesignatedUnit.IsDestroyed ? DesignatedUnit.transform.position : DesignatedPos;
                DirectGroundDebug.Info("导弹导引视角: 目标=" + (DesignatedUnit != null ? DirectGroundContacts.Name(DesignatedUnit) : "点") +
                    " pos=" + tgt.ToString("F2") + " 视角偏移=" + ViewYaw.ToString("0.0") + "/" + ViewPitch.ToString("0.0") +
                    " 限界=±" + GimbalHalfAngle.ToString("0"));
            }
            catch { }
            HideMissile(true);
            DirectGroundState.Message(DirectGroundUiText.T("msg_mv_enter", "进入导弹导引视角"));
        }

        internal static void ExitView()
        {
            if (ViewMissile == null) return;
            // 人在回路：锁定/指定后退出导引头视角 → 把目标喂给原版制导行为
            try
            {
                var dm = _designatedMissile;
                if (dm != null && !dm.IsDestroyed && HasDesignation)
                    HandOverToOriginal(dm, DesignatedUnit, DesignatedPos);
            }
            catch { }
            HideMissile(false);
            ViewMissile = null;
            ViewThermal = false;
            // 退出时恢复进入前的地面热成像状态
            try { DirectGroundThermal.SetMode(_savedThermal); } catch { }
            DirectGroundState.Message(DirectGroundUiText.T("msg_mv_exit", "退出导弹导引视角"));
        }

        /// <summary>IR 导弹导引头内：FLIR-TV ⇄ 热像。</summary>
        internal static void ToggleViewThermal()
        {
            if (!ViewActive || !ViewIsIr) return;
            ViewThermal = !ViewThermal;
            try
            {
                if (ViewThermal) DirectGroundThermal.SetMode(DirectGroundThermal.Mode.WhiteHot);
                else DirectGroundThermal.SetTvFilter();
            }
            catch { }
            DirectGroundState.Message(DirectGroundUiText.T(
                ViewThermal ? "msg_view_thermal_on" : "msg_view_thermal_off",
                ViewThermal ? "导引头热像" : "导引头 FLIR-TV"));
        }

        internal static void AdjustZoom(float wheel)
        {
            if (!ViewActive) return;
            ViewZoomTarget = Mathf.Clamp(ViewZoomTarget + wheel * 1.5f, 8f, 24f);
        }

        internal static void Pan(float mx, float my)
        {
            if (!ViewActive || AimLocked) return;
            float sens = DirectGroundConfig.Loaded.MouseSensitivity / Mathf.Max(1f, ViewZoom);
            float lim = GimbalHalfAngle;
            ViewYaw = Mathf.Clamp(ViewYaw + mx * sens, -lim, lim);
            // 鼠标上推 = 视角上抬（ViewPitch 为上正）
            ViewPitch = Mathf.Clamp(ViewPitch + my * sens, -lim, lim);
        }

        /// <summary>导引头视角右键：8x ⇄ 24x。</summary>
        internal static void ToggleViewZoom()
        {
            if (!ViewActive) return;
            ViewZoomTarget = ViewZoomTarget > 16f ? 8f : 24f;
        }

        internal static void OnClick()
        {
            if (!ViewActive) return;
            if (AimLocked) { AimLocked = false; return; }
            Designate();
        }

        private static void UpdateLockedOffsets()
        {
            if (ViewMissile == null) return;
            Vector3 target = DesignatedUnit != null && !DesignatedUnit.IsDestroyed
                ? DesignatedUnit.transform.position : DesignatedPos;
            Vector3 local = Quaternion.Inverse(ViewMissile.transform.rotation) * (target - ViewMissile.transform.position);
            if (local.sqrMagnitude < 1e-8f) return;
            local.Normalize();
            float lim = GimbalHalfAngle;
            ViewYaw = Mathf.Clamp(Mathf.Atan2(local.x, local.z) * Mathf.Rad2Deg, -lim, lim);
            ViewPitch = Mathf.Clamp(Mathf.Asin(Mathf.Clamp(local.y, -1f, 1f)) * Mathf.Rad2Deg, -lim, lim);
        }

        private static void Designate()
        {
            if (ViewMissile == null) return;
            Vector3 origin = ViewMissile.transform.position;
            Vector3 dir = ViewDir.normalized;
            float maxU = 40000f * DirectGroundState.MetersToUnit;
            ObjectBase unit = null; Vector3 point = Vector3.zero; bool hasPoint = false; float best = float.MaxValue;
            int n = 0;
            try { n = Physics.RaycastNonAlloc(origin, dir, DesignateHits, maxU, ~0, QueryTriggerInteraction.Ignore); } catch { n = 0; }
            for (int i = 0; i < n; i++)
            {
                var h = DesignateHits[i];
                if (h.collider == null) continue;
                if (ReferenceEquals(h.collider.transform.root, ViewMissile.transform.root)) continue;
                ObjectBase ob = null;
                try { ob = h.collider.transform.root.GetComponentInChildren<ObjectBase>(); } catch { }
                if (ob != null && DirectGroundState.DirectHost(ob)) continue;
                if (ob != null && ob is WeaponBase) { /* 导弹/炸弹也可作为目标 */ }
                if (h.distance < best) { best = h.distance; unit = ob; point = h.point; hasPoint = true; }
            }
            // 锁单位 FOV：直径缩到原来的 1/5（0.8° → 0.16°）
            if (unit == null) unit = FindUnitNearDir(origin, dir, 0.16f, 40000f);
            _designatedMissile = ViewMissile;
            if (unit != null)
            {
                DesignatedUnit = unit; DesignatedPos = unit.transform.position;
            }
            else if (hasPoint)
            {
                DesignatedUnit = null; DesignatedPos = point;
            }
            else
            {
                DesignatedUnit = null; DesignatedPos = origin + dir * (15000f * DirectGroundState.MetersToUnit);
            }
            HasDesignation = true;
            AimLocked = true;
            UpdateLockedOffsets();
            DirectGroundState.Message(DirectGroundUiText.T("msg_mv_designated", "目标已更新"));
        }

        private static ObjectBase FindUnitNearDir(Vector3 origin, Vector3 dir, float coneDeg, float maxMeters)
        {
            ObjectBase best = null; float bestAng = coneDeg;
            float maxU = maxMeters * DirectGroundState.MetersToUnit;
            try
            {
                var om = Singleton<ObjectsManager>.Instance;
                if (om == null || om._listOfAllObjects == null) return null;
                foreach (var o in om._listOfAllObjects)
                {
                    if (o == null || o.IsDestroyed || DirectGroundState.DirectHost(o)) continue;
                    Vector3 d = o.transform.position - origin;
                    float mag = d.magnitude;
                    if (mag < 1f || mag > maxU) continue;
                    float ang = Vector3.Angle(dir, d);
                    if (ang < bestAng) { bestAng = ang; best = o; }
                }
            }
            catch { }
            return best;
        }

        /// <summary>把锁定目标喂给导弹，交给原版制导行为（之后 mod 不再覆盖转向/目标）。</summary>
        private static void HandOverToOriginal(Missile ms, ObjectBase unit, Vector3 point)
        {
            if (ms == null) return;
            _originalGuidance.Add(ms);
            try
            {
                if (unit != null && !unit.IsDestroyed)
                {
                    ms.CurrentIntendedTargetObject = unit;
                    ms.InitialTargetGeoPosition = unit._geoPosition;
                    ms._currentKnownTargetPosition = unit.transform.position;
                    ms._lastKnownTargetVelocity = unit._velocityVecInUnity;
                }
                else
                {
                    var gp = new GeoPosition(point);
                    ms.CurrentIntendedTargetObject = null;
                    ms.InitialTargetGeoPosition = gp;
                    ms._currentKnownTargetPosition = point;
                    ms._lastKnownTargetVelocity = Vector3.zero;
                }
                ms.ConnectionLost.Value = false;
                ms.ConnectionLostForever.Value = false;
            }
            catch { }
        }

        /// <summary>本次交战是否为对空（决定指令线导弹是否开启近炸/空爆溅射）。</summary>
        private static bool IsAirEngagement(ObjectBase target)
        {
            if (IsAirObject(target)) return true;
            if (IsAirObject(DirectGroundState.LockTarget)) return true;
            if (IsAirObject(Locked)) return true;
            if (IsAirObject(DesignatedUnit)) return true;
            try
            {
                var a = DirectGroundAim.AimObject;
                if (a != null && !a.IsDestroyed && (a.isAirTarget() || a is WeaponBase)) return true;
            }
            catch { }
            return false;
        }

        private static bool IsAirObject(ObjectBase o)
        {
            try { return o != null && !o.IsDestroyed && o.isAirTarget(); }
            catch { return false; }
        }

        private static Missile NewestMissile(WeaponSystem ws)
        {
            if (ws == null || ws._launchedWeapons == null) return null;
            for (int i = ws._launchedWeapons.Count - 1; i >= 0; i--)
            {
                var ms = ws._launchedWeapons[i] as Missile;
                if (ms != null && !ms.IsDestroyed) return ms;
            }
            return null;
        }

        /// <summary>
        /// 收集本车发射、仍在飞行的导弹（雷达 PPI 上用很小的空心圆显示飞行位置）。
        /// 只收本平台发射的弹，不把雷达探测到的敌方弹药混进来。
        /// </summary>
        internal static void CollectHostMissiles(List<Missile> into)
        {
            if (into == null) return;
            into.Clear();
            var host = DirectGroundState.Host;
            if (host == null) return;
            try
            {
                foreach (var g in DirectGroundWeapons.Groups)
                {
                    if (g == null) continue;
                    foreach (var ws in g.Members)
                    {
                        if (ws == null || ws._launchedWeapons == null) continue;
                        for (int i = 0; i < ws._launchedWeapons.Count; i++)
                        {
                            var ms = ws._launchedWeapons[i] as Missile;
                            if (ms == null || ms.IsDestroyed) continue;
                            if (ms._launchPlatform != host) continue;
                            if (!into.Contains(ms)) into.Add(ms);
                        }
                    }
                }
            }
            catch { }
        }

        private static Missile FindViewCandidate()
        {
            var g = MissileGroup();
            var host = DirectGroundState.Host;
            if (g == null || host == null) return null;
            Missile best = null;
            double bestTime = double.MinValue;
            foreach (var m in g.Members)
            {
                if (m == null || m._launchedWeapons == null) continue;
                foreach (var wb in m._launchedWeapons)
                {
                    var ms = wb as Missile;
                    if (ms == null || ms.IsDestroyed || ms._launchPlatform != host) continue;
                    if (ms._ap == null || !IsManualLine(ms._ap)) continue;
                    double t = -1;
                    try { t = GameTime.missionElapsedTime - ms._launchTime; } catch { }
                    if (t < 0) t = 0;
                    if (best == null || t < bestTime) { best = ms; bestTime = t; }
                }
            }
            return best;
        }

        private static void HideMissile(bool hide)
        {
            try
            {
                Camera cam = DirectGroundCamera.MainCam;
                if (hide && ViewMissile != null)
                {
                    HiddenMissileLayers.Clear();
                    foreach (var r in ViewMissile.GetComponentsInChildren<Renderer>(true))
                    {
                        if (r == null || r.gameObject == null) continue;
                        GameObject go = r.gameObject;
                        if (HiddenMissileLayers.ContainsKey(go)) continue;
                        HiddenMissileLayers[go] = go.layer;
                        go.layer = 28;
                    }
                    if (cam != null) { _oldMissileCullMask = cam.cullingMask; cam.cullingMask &= ~(1 << 28); }
                }
                else
                {
                    foreach (var kv in HiddenMissileLayers) if (kv.Key != null) kv.Key.layer = kv.Value;
                    HiddenMissileLayers.Clear();
                    if (cam != null && _oldMissileCullMask != -1) cam.cullingMask = _oldMissileCullMask;
                    _oldMissileCullMask = -1;
                }
            }
            catch { }
        }

        /// <summary>当前导引头指定的制导点（若本弹被指定）。</summary>
        private static bool TryGetViewGuidancePoint(Missile m, out Vector3 p)
        {
            p = Vector3.zero;
            if (_designatedMissile == null || !ReferenceEquals(_designatedMissile, m) || !HasDesignation) return false;
            if (DesignatedUnit != null && !DesignatedUnit.IsDestroyed)
            {
                p = LeadPoint(m, DesignatedUnit);
                return true;
            }
            p = DesignatedPos;
            return true;
        }

        /// <summary>非指令线、但发射时锁定的是“地面点”的 IR/TV 弹：取出该点用于转向。</summary>
        private static bool TryGetPointTarget(Missile m, out Vector3 p)
        {
            p = Vector3.zero;
            LaunchTarget lt;
            if (m == null || !_launchTargets.TryGetValue(m, out lt)) return false;
            if (lt.Unit != null) return false;
            if (lt.Point.sqrMagnitude < 1e-6f) return false;
            p = lt.Point;
            return true;
        }

        private static bool ManualCoursePrefix(WeaponBase __instance, ref Vector3 targetPosition)
        {
            try
            {
                var missile = __instance as Missile;
                if (missile == null || !DirectGroundState.IsActive) return true;
                var host = DirectGroundState.Host;
                if (host == null || !ReferenceEquals(missile._launchPlatform, host)) return true;
                // 已交给原版制导的导弹不再覆盖转向
                if (_originalGuidance.Contains(missile)) return true;
                if (missile._ap == null) return true;
                if (!IsManualLine(missile._ap))
                {
                    // 对地 IR/TV 的“地面点”锁定：直接导向该点
                    if (IsGroundSeeker(missile._ap) && TryGetPointTarget(missile, out Vector3 gp))
                    {
                        targetPosition = gp;
                        return true;
                    }
                    return true;
                }

                // 线导/无线电+IR/TV“锁定后发射”：发射时锁定的单位 → 按交会点制导
                LaunchTarget lt;
                if (_launchTargets.TryGetValue(missile, out lt) && lt.Unit != null && !lt.Unit.IsDestroyed)
                {
                    targetPosition = LeadPoint(missile, lt.Unit);
                    return true;
                }

                // 导引头视角指定了目标：优先按指定点/目标交会点
                if (TryGetViewGuidancePoint(missile, out Vector3 vp))
                {
                    targetPosition = vp;
                    return true;
                }

                // 自动提前量：锁定目标后，直接按目标速度拉交会点，不再跟准星
                if (DirectGroundState.ManualLead && TryGetLeadPoint(missile, out Vector3 lead))
                {
                    targetPosition = lead;
                    return true;
                }

                Vector3 dir = DirectGroundCamera.AimLineDir;
                if (dir.sqrMagnitude < 1e-6f) return true;
                dir.Normalize();
                Vector3 muzzle = DirectGroundWeapons.MainMuzzle;
                float along = Vector3.Dot(missile.transform.position - muzzle, dir);
                if (along < 0f) along = 0f;
                targetPosition = muzzle + dir * (along + LookaheadMeters * DirectGroundState.MetersToUnit);
                return true;
            }
            catch { return true; }
        }

        internal static void ToggleLock()
        {
            var g = MissileGroup();
            var a = CurrentAmmo(g);
            if (g == null || a == null) { DirectGroundState.Message(DirectGroundUiText.T("msg_no_missile")); return; }
            var ap = a._ap;
            // 线导/无线电 + IR/TV 对地弹是特殊类别：允许开关导引头锁定，也允许直接发射
            if (IsManualLine(ap) && !IsIrTv(ap)) { DirectGroundState.Message(DirectGroundUiText.T("msg_manual_no_lock")); return; }
            if (ap._guidanceType != AmmunitionParameters.GuidanceType.IRHoming &&
                ap._guidanceType != AmmunitionParameters.GuidanceType.TVHoming &&
                ap._guidanceType != AmmunitionParameters.GuidanceType.SemiActiveRadarHoming &&
                ap._guidanceType != AmmunitionParameters.GuidanceType.ActiveRadarHoming)
            {
                DirectGroundState.Message(DirectGroundUiText.T("msg_missile_unsupported"));
                return;
            }
            GroundPointLocked = false;
            _pendingGroundLock = false;
            if (State == Phase.Off)
            {
                // Ctrl 开导引头：预热 0.5s → 搜索
                State = Phase.Warming; _warmTimer = 0f; Locked = null;
                DirectGroundState.Message(DirectGroundUiText.T("msg_seeker_warm", "导引头预热…"));
            }
            else
            {
                State = Phase.Off; Locked = null;
                DirectGroundState.Message(DirectGroundUiText.T("msg_missile_off"));
            }
        }

        internal static void Tick(float dt, Vector3 aimDir)
        {
            var host = DirectGroundState.Host;
            if (host == null) return;

            // 导引头视角：弹体存活校验 + 锁定状态下让球头跟随目标
            if (ViewMissile != null)
            {
                if (ViewMissile.IsDestroyed) ExitView();
                else if (AimLocked) UpdateLockedOffsets();
            }
            if (_designatedMissile != null && _designatedMissile.IsDestroyed)
            {
                _designatedMissile = null; HasDesignation = false; DesignatedUnit = null;
            }
            if (_launchTargets.Count > 0)
            {
                _deadLaunchKeys.Clear();
                foreach (var kv in _launchTargets)
                    if (kv.Key == null || kv.Key.IsDestroyed) _deadLaunchKeys.Add(kv.Key);
                for (int i = 0; i < _deadLaunchKeys.Count; i++) _launchTargets.Remove(_deadLaunchKeys[i]);
            }
            if (_originalGuidance.Count > 0)
            {
                _deadGuidanceKeys.Clear();
                foreach (var ms in _originalGuidance)
                {
                    if (ms == null || ms.IsDestroyed) { _deadGuidanceKeys.Add(ms); continue; }
                    try { ms.ConnectionLost.Value = false; ms.ConnectionLostForever.Value = false; } catch { }
                }
                for (int i = 0; i < _deadGuidanceKeys.Count; i++) _originalGuidance.Remove(_deadGuidanceKeys[i]);
            }

            var g = MissileGroup();
            if (g == null) return;

            // 人工线导：按 AIM 指向持续喂养在飞导弹
            FeedManualMissiles(g, aimDir);

            var a = CurrentAmmo(g);
            if (a == null) return;
            var ap = a._ap;

            if (State == Phase.Warming)
            {
                _warmTimer += dt;
                if (_warmTimer >= 0.5f)
                {
                    State = Phase.Searching;
                    if (_pendingGroundLock) AcquireGroundLock(aimDir);
                    else DirectGroundState.Message(DirectGroundUiText.T("msg_missile_search"));
                }
            }
            else if (State == Phase.Searching)
            {
                ObjectBase t = FindTarget(ap, aimDir);
                if (t != null)
                {
                    Locked = t;
                    GroundPointLocked = false;
                    State = Phase.Locked;
                    DirectGroundState.Message(DirectGroundUiText.T("msg_missile_locked") + " " + DirectGroundContacts.Name(t));
                }
                else if (Time.unscaledTime - _searchLogTime > 2f)
                {
                    _searchLogTime = Time.unscaledTime;
                    DirectGroundDebug.Info("导弹搜索中: 组=" + g.Name + " 弹=" + (ap != null ? ap._ammunitionFileName : "?") +
                        " 导引=" + (ap != null ? ap._guidanceType.ToString() : "?") +
                        " 导引头FOV=" + (ap != null ? ap._seekerFOV.ToString("0") : "?") +
                        " 被动距=" + (ap != null ? ap._seekerPassiveRange.ToString("0") : "?") +
                        " aim=" + aimDir.ToString("F2"));
                }
            }
            else if (State == Phase.Locked)
            {
                if (GroundPointLocked)
                {
                    // 地面点锁定保持，直到开火或重新搜索
                }
                else if (Locked == null || Locked.IsDestroyed || !InRange(ap, Locked))
                {
                    State = Phase.Searching;
                    Locked = null;
                }
            }
        }

        /// <summary>对地 IR/TV 锁定：优先锁准星下的地面单位，否则锁地面点。</summary>
        private static void AcquireGroundLock(Vector3 aimDir)
        {
            var g = MissileGroup();
            var a = CurrentAmmo(g);
            var ap = a != null ? a._ap : null;
            if (ap == null) return;
            ObjectBase unit = FindTarget(ap, aimDir);
            if (unit != null)
            {
                Locked = unit; GroundPointLocked = false; State = Phase.Locked;
                DirectGroundState.Message(DirectGroundUiText.T("msg_missile_locked") + " " + DirectGroundContacts.Name(unit));
                return;
            }
            Vector3 dir = DirectGroundCamera.AimLineDir.normalized;
            GroundPoint = DirectGroundState.AimHit
                ? DirectGroundState.AimPointWorld
                : DirectGroundWeapons.MainMuzzle + dir * (5000f * DirectGroundState.MetersToUnit);
            Locked = null; GroundPointLocked = true; State = Phase.Locked;
            DirectGroundState.Message(DirectGroundUiText.T("msg_ground_locked", "已锁定地面"));
        }

        internal static bool TryFire()
        {
            var host = DirectGroundState.Host;
            var g = MissileGroup();
            var a = CurrentAmmo(g);
            if (host == null || g == null || a == null)
            {
                DirectGroundState.Message(DirectGroundUiText.T("msg_no_missile"));
                return false;
            }
            // SharesReloadWith：与主炮/其它武器共用装填机构时，装填期间不能发射
            // DirectGroundLaunchers：打空后转装填角/关系统/装填动画期间也不能发射
            if (DirectGroundWeapons.IsGroupReloading(g) || DirectGroundLaunchers.IsGroupBusy(g))
            {
                DirectGroundState.Message(DirectGroundUiText.T("msg_reloading", "装填中…"));
                return false;
            }
            var ap = a._ap;
            bool manual = IsManualLine(ap);
            DirectGroundDebug.Info("R 发射: 组=" + g.Name + " 弹药=" + ap._ammunitionFileName +
                " 中段=" + (ap._midCourseCorrection != null ? ap._midCourseCorrection.ToString() : "?") +
                " 导引=" + ap._guidanceType + " manual=" + manual + " state=" + State);

            // 线导/无线电 + IR/TV 对地弹：锁定后发射 或 直接发射
            if (manual && IsIrTv(ap) && ap._targetType != Ammunition.Target.AAW)
            {
                bool lockedUnit = Locked != null && !Locked.IsDestroyed;
                if (State == Phase.Locked && (lockedUnit || GroundPointLocked))
                {
                    if (lockedUnit)
                    {
                        if (!Launch(g, a, Locked, Locked.transform.position, true))
                        {
                            ReportLaunchFailure();
                            return false;
                        }
                    }
                    else
                    {
                        if (!Launch(g, a, null, GroundPoint, true))
                        {
                            ReportLaunchFailure();
                            return false;
                        }
                    }
                    State = Phase.Off; Locked = null; GroundPointLocked = false;
                    _pendingGroundLock = false; _warmTimer = 0f;
                    return true;
                }
                // 未锁定：直接发射（人工指令线）
                if (ap._midCourseCorrection != null && ap._midCourseCorrection.IsRadioCommand) EnableSensors(g);
                if (!Launch(g, a, null, DirectGroundAim.AimPoint)) { ReportLaunchFailure(); return false; }
                return true;
            }

            if (manual)
            {
                // RadioCommand：自动打开对应传感器；不需要锁定目标
                if (ap._midCourseCorrection.IsRadioCommand)
                    EnableSensors(g);
                if (!Launch(g, a, null, DirectGroundAim.AimPoint)) { ReportLaunchFailure(); return false; }
                return true;
            }
            // 无制导火箭（MLRS/航空火箭弹）：没有导引头也没有指令线，不应要求锁定；
            // 直接按准星落点发射，由原版弹道飞过去。
            if (IsUnguidedRocket(ap))
            {
                if (!Launch(g, a, null, DirectGroundAim.AimPoint)) { ReportLaunchFailure(); return false; }
                return true;
            }
            // IR/TV：开火键兼顾“搜索/锁定”
            if (!IsIrTv(ap))
            {
                if (State != Phase.Locked || Locked == null || Locked.IsDestroyed)
                {
                    DirectGroundState.Message(DirectGroundUiText.T("msg_need_lock"));
                    return false;
                }
                if (!Launch(g, a, Locked, Locked.transform.position, true))
                {
                    ReportLaunchFailure();
                    return false;
                }
                State = Phase.Off;
                Locked = null;
                return true;
            }

            bool hasUnit = Locked != null && !Locked.IsDestroyed;
            if (State == Phase.Locked && (hasUnit || GroundPointLocked))
            {
                if (hasUnit)
                {
                    if (!Launch(g, a, Locked, Locked.transform.position, true))
                    {
                        ReportLaunchFailure();
                        return false;
                    }
                }
                else
                {
                    // 地面点锁定：同样交给原版制导（InitialTargetGeoPosition=该点）
                    if (!Launch(g, a, null, GroundPoint, true))
                    {
                        ReportLaunchFailure();
                        return false;
                    }
                }
                State = Phase.Off;
                Locked = null;
                GroundPointLocked = false;
                _pendingGroundLock = false;
                _warmTimer = 0f;
                return true;
            }

            if (IsGroundSeeker(ap))
            {
                // 对地 IR/TV：搜索中按开火 = 锁定指向的地面；未启用则先预热 0.5s
                if (State == Phase.Searching)
                {
                    AcquireGroundLock(DirectGroundCamera.AimLineDir);
                    return false;
                }
                _pendingGroundLock = true;
                if (State == Phase.Off)
                {
                    State = Phase.Warming; _warmTimer = 0f; Locked = null;
                    DirectGroundState.Message(DirectGroundUiText.T("msg_seeker_warm", "导引头预热…"));
                }
                else DirectGroundState.Message(DirectGroundUiText.T("msg_missile_search"));
                return false;
            }

            // 对空 IR：按开火键 = 开始搜索（未启用先预热 0.5s）
            if (State == Phase.Off)
            {
                State = Phase.Warming; _warmTimer = 0f; Locked = null; GroundPointLocked = false; _pendingGroundLock = false;
                DirectGroundState.Message(DirectGroundUiText.T("msg_seeker_warm", "导引头预热…"));
            }
            else DirectGroundState.Message(DirectGroundUiText.T("msg_missile_search"));
            return false;
        }

        /// <summary>
        /// 雷达界面发射：所有导弹都按雷达锁定目标 + 自动提前量射击。
        /// 人工指令线弹记录目标点后由 FeedManualMissiles 直接拉交会点；
        /// IR/雷达弹交给原版制导（原版自带提前量）。
        /// </summary>
        internal static bool TryFireRadar(ObjectBase target)
        {
            var host = DirectGroundState.Host;
            var g = MissileGroup();
            var a = CurrentAmmo(g);
            if (host == null || g == null || a == null || target == null || target.IsDestroyed)
                return TryFire();
            var ap = a._ap;
            if (ap == null) return TryFire();
            // SharesReloadWith：共享装填机构正在装填时禁止发射；发射器处于装填周期时同样禁止
            if (DirectGroundWeapons.IsGroupReloading(g) || DirectGroundLaunchers.IsGroupBusy(g))
            {
                DirectGroundState.Message(DirectGroundUiText.T("msg_reloading", "装填中…"));
                return false;
            }
            try
            {
                if (IsManualLine(ap))
                {
                    if (ap._midCourseCorrection != null && ap._midCourseCorrection.IsRadioCommand) EnableSensors(g);
                    // originalGuidance=false：仍由 mod 指令线制导，但 _launchTargets 记录目标 → 自动按交会点拉
                    if (!Launch(g, a, target, target.transform.position, false)) { ReportLaunchFailure(); return false; }
                    return true;
                }
                EnableSensors(g);
                // IR/SARH/ARH：交给原版制导，原版按目标运动自行提前量
                if (!Launch(g, a, target, target.transform.position, true)) { ReportLaunchFailure(); return false; }
                return true;
            }
            catch (Exception e)
            {
                DirectGroundDebug.Warn("雷达界面导弹发射异常: " + e.Message);
                return false;
            }
        }

        /// <summary>最近一次发射因“发射间隔”被挡时的剩余秒数（0 = 不是间隔原因）。</summary>
        internal static float LaunchIntervalRemaining;

        /// <summary>发射失败提示：优先显示发射间隔剩余秒数。</summary>
        private static void ReportLaunchFailure()
        {
            if (LaunchIntervalRemaining > 0.01f)
                DirectGroundState.Message(string.Format(
                    DirectGroundUiText.T("msg_launch_interval", "发射间隔 {0:0.0}s"), LaunchIntervalRemaining));
            else
                DirectGroundState.Message(DirectGroundUiText.T("msg_launch_failed"));
        }

        private static bool Launch(WeaponGroup g, Ammunition ammo, ObjectBase target, Vector3 targetWorld, bool originalGuidance = false)
        {
            LaunchIntervalRemaining = 0f;
            float bestInterval = float.MaxValue;
            bool anyCandidate = false;
            foreach (var m in g.Members)
            {
                var launcher = m as WeaponSystemLauncher;
                if (launcher == null) continue;
                // SharesReloadWith：该发射器（或其共享装填方）装填中则换下一个成员；
                // 处于本 mod 的装填周期（转装填角/关系统/装填动画）时同样跳过
                if (DirectGroundWeapons.IsReloadingShared(launcher) || DirectGroundLaunchers.IsBusy(launcher)) continue;
                // 打空的发射器不要再开系统/空拉一次
                if (launcher.getNumberOfAmmunitionInAllContainers() <= 0) continue;
                try
                {
                    launcher._ammoForEngage = ammo;
                    // 系统关着（初始/装填后）时先播开系统动画（不阻塞发射，动画期间仍可开火）
                    try { launcher.openSystem(); } catch { }
                    launcher.alignToTarget(targetWorld, false, 0, true);
                    // 统计该 WS 所有发射单元：找第一个装着当前弹种的容器再发（不再逐格空拉、避免日志报错）
                    int idx = -1;
                    if (launcher._containers != null)
                    {
                        string ammoFile = ammo._ap != null ? ammo._ap._ammunitionFileName : null;
                        for (int i = 0; i < launcher._containers.Count; i++)
                        {
                            var c = launcher._containers[i];
                            if (c != null && !string.IsNullOrEmpty(ammoFile) && c.HasAmmo(ammoFile)) { idx = i; break; }
                        }
                    }
                    if (idx < 0) continue;
                    anyCandidate = true;
                    // 发射间隔（原版 FirerateDelay + SharedLaunchInterval）：冷却中的发射器换下一个成员
                    float cd = DirectGroundWeapons.LaunchCooldownRemaining(launcher);
                    if (cd > 0.01f)
                    {
                        if (cd < bestInterval) bestInterval = cd;
                        continue;
                    }
                    {
                        if (launcher.launch(idx, target, targetWorld, Vector3.zero, 0f))
                        {
                            DirectGroundWeapons.NoteLauncherFired(launcher);
                            // 记录“这发导弹的目标点”（导引头视角默认锁定用）
                            Missile launched = NewestMissile(launcher);
                            if (launched != null)
                            {
                                // 人工指令线弹发射时 targetObject=null → 原版 _isTargetAirborne=false、
                                // _proximityFuse 永远不开。对空使用时补开近炸（含空爆溅射判定）。
                                try
                                {
                                    if (launched._ap != null && launched._ap.HasProximitySensing &&
                                        !launched._isTargetAirborne && IsAirEngagement(target))
                                    {
                                        launched._isTargetAirborne = true;
                                        launched._proximityFuse = true;
                                        DirectGroundDebug.Info("指令线导弹启用近炸: " + launched._ap._ammunitionFileName);
                                    }
                                }
                                catch { }
                                // 保留发射瞬间的平台移动速度（原版 CommonLaunchSettings 会带入；
                                // 这里兜底，避免部分载具/发射路径下初速为 0）
                                try
                                {
                                    var h = DirectGroundState.Host;
                                    if (h != null)
                                    {
                                        float kv = Mathf.Abs(h._velocityInKnots);
                                        if (kv > Mathf.Abs(launched._velocityInKnots))
                                            launched._velocityInKnots = kv;
                                    }
                                }
                                catch { }
                                _launchTargets[launched] = new LaunchTarget { Unit = target, Point = targetWorld };
                                // 锁定目标后发射：交给原版导弹行为（喂目标，不再用 mod 的转向覆盖）
                                if (originalGuidance) HandOverToOriginal(launched, target, targetWorld);
                            }
                            DirectGroundState.Message(DirectGroundUiText.T("msg_launched") + " " + DirectGroundWeapons.AmmoName(ammo));
                            DirectGroundDebug.Info("导弹发射: " + launcher._vwp._systemName + " ammo=" + ammo._ap._ammunitionFileName + " target=" + (target != null ? target.DisplayNameShort : "AIM"));
                            return true;
                        }
                    }
                }
                catch (Exception e) { DirectGroundDebug.Warn("导弹发射异常: " + e.Message); }
            }
            if (anyCandidate && bestInterval < float.MaxValue) LaunchIntervalRemaining = bestInterval;
            DirectGroundDebug.Warn("导弹发射失败: 组=" + g.Name + " 弹药=" + (ammo != null && ammo._ap != null ? ammo._ap._ammunitionFileName : "null") +
                " 成员数=" + g.Members.Count +
                " 载弹=" + (g.Rep != null ? g.Rep.getLoadedAmmoCount(ammo) : 0) +
                " 弹匣=" + (g.Rep != null ? g.Rep.getMagazineAmmoCount(ammo) : 0));
            return false;
        }

        private static void EnableSensors(WeaponGroup g)
        {
            foreach (var m in g.Members)
            {
                if (m == null || m._vwp == null) continue;
                EnableList(m._vwp._associatedSensors);
                EnableList(m._vwp._associatedSearchSensors);
            }
        }

        private static void EnableList(List<SensorSystem> list)
        {
            if (list == null) return;
            foreach (var s in list)
            {
                if (s == null) continue;
                try { if (!s.IsOn.Value) s.Enable(false); } catch { }
            }
        }

        private static void FeedManualMissiles(WeaponGroup g, Vector3 aimDir)
        {
            var host = DirectGroundState.Host;
            if (host == null) return;
            Vector3 muzzle = DirectGroundWeapons.MuzzleOf(g);
            Vector3 dir = aimDir.sqrMagnitude > 1e-6f ? aimDir.normalized : Vector3.forward;
            foreach (var m in g.Members)
            {
                if (m == null || m._launchedWeapons == null) continue;
                for (int i = m._launchedWeapons.Count - 1; i >= 0; i--)
                {
                    var wb = m._launchedWeapons[i];
                    if (wb == null || wb.IsDestroyed || wb._launchPlatform != host) continue;
                    if (wb._ap == null) continue;
                    var missile = wb as Missile;
                    if (missile == null) continue;
                    if (_originalGuidance.Contains(missile)) continue;
                    bool manual = IsManualLine(wb._ap);
                    Vector3 p;
                    if (manual)
                    {
                        // 指令点 = 炮口→AIM 射线上、导弹正前方 150m（光束制导式，远近手感一致）
                        float along = Mathf.Max(0f, Vector3.Dot(missile.transform.position - muzzle, dir));
                        p = muzzle + dir * (along + LookaheadMeters * DirectGroundState.MetersToUnit);
                        // 发射时锁定的单位优先（线导/无线电+IR/TV 锁定后发射）；否则导引头视角指定、自动提前量
                        LaunchTarget ltu;
                        if (_launchTargets.TryGetValue(missile, out ltu) && ltu.Unit != null && !ltu.Unit.IsDestroyed) p = LeadPoint(missile, ltu.Unit);
                        else if (TryGetViewGuidancePoint(missile, out Vector3 vp)) p = vp;
                        else if (DirectGroundState.ManualLead && TryGetLeadPoint(missile, out Vector3 lead)) p = lead;
                    }
                    else if (IsGroundSeeker(wb._ap) && TryGetPointTarget(missile, out Vector3 gp))
                    {
                        p = gp;
                    }
                    else continue;
                    try
                    {
                        var gp = new GeoPosition(p);
                        missile.AimPointGeoPosition = gp;
                        missile._targetInterceptPosition = gp;
                        missile.CommandPosition = gp;
                        // 关键：原版导弹的制导实际读 _currentKnownTargetPosition / InitialTargetGeoPosition；
                        // 只改 AimPoint 不会转向。这里把这三处都拉到 AIM 线上，才能真正“人工指令线”。
                        missile._currentKnownTargetPosition = p;
                        missile.InitialTargetGeoPosition = gp;
                        missile._lastKnownTargetVelocity = Vector3.zero;
                        // 不跟目标对象；无线电指令同理
                        missile.CurrentIntendedTargetObject = null;
                        // RadioCommand 没有目标对象时可能被判定连接丢失，人工线导下强制保持连接
                        missile.ConnectionLost.Value = false;
                        missile.ConnectionLostForever.Value = false;
                    }
                    catch { }
                }
            }
        }

        private static ObjectBase FindTarget(AmmunitionParameters ap, Vector3 aimDir)
        {
            var host = DirectGroundState.Host;
            if (host == null) return null;
            bool ir = ap._guidanceType == AmmunitionParameters.GuidanceType.IRHoming;
            bool ground = IsGroundSeeker(ap);
            float range = ir ? (ap._seekerPassiveRange > 0f ? ap._seekerPassiveRange : ap._maxLaunchRangeInMiles * 27.5595f)
                             : (ap._seekerActiveRange > 0f ? ap._seekerActiveRange : ap._maxLaunchRangeInMiles * 27.5595f);
            if (range <= 0.01f)
                range = ap._launchRangesInUnity.y > 1f ? ap._launchRangesInUnity.y : 8000f * DirectGroundState.MetersToUnit;
            float fov = ap._seekerFOV > 0f ? ap._seekerFOV : 60f;
            float cosCone = Mathf.Cos(fov * Mathf.Deg2Rad); // 全 FOV 作为锁定锥，便于对应屏幕上的 IR 圈
            Scratch.Clear();
            bool sensorSource = false;
            if (!ir && !ground)
            {
                // 雷达弹：优先用武器绑定传感器的接触（同飞控 DLL）
                var g = MissileGroup();
                if (g != null)
                {
                    foreach (var m in g.Members)
                    {
                        if (m == null || m._vwp == null || m._vwp._associatedSensors == null) continue;
                        foreach (var s in m._vwp._associatedSensors)
                        {
                            if (s == null || s._detectedObjects == null) continue;
                            foreach (var o in s._detectedObjects)
                                if (o != null && !Scratch.Contains(o)) Scratch.Add(o);
                        }
                    }
                    sensorSource = Scratch.Count > 0;
                }
            }
            if (!sensorSource)
            {
                var om = Singleton<ObjectsManager>.Instance;
                if (om != null)
                {
                    if (om._listOfAllObjects != null) Scratch.AddRange(om._listOfAllObjects);
                    if (om._listOfAllUnits != null) foreach (var u in om._listOfAllUnits) if (!Scratch.Contains(u)) Scratch.Add(u);
                }
            }
            ObjectBase best = null; float bestAng = float.MaxValue;
            foreach (var o in Scratch)
            {
                if (o == null || o.IsDestroyed || o == host) continue;
                if (ground) { if (!(o is LandUnit)) continue; }
                else if (!o.isAirTarget()) continue;
                // IR 不区分敌我（同飞控 DLL）；雷达弹仍只锁敌方
                if (!ir && !DirectGroundContacts.IsHostileTo(host, o)) continue;
                Vector3 d = o.transform.position - host.transform.position;
                float r = range;
                if (ir && !ground)
                {
                    try { r *= Mathf.Max(0.01f, SensorUtils.CalculateIRScalingFactor(o, host.transform.position)); }
                    catch { }
                }
                if (d.magnitude > r) continue;
                if (Vector3.Dot(aimDir.normalized, d.normalized) < cosCone) continue;
                float ang = Vector3.Angle(aimDir, d);
                if (ang < bestAng) { bestAng = ang; best = o; }
            }
            return best;
        }

        private static bool InRange(AmmunitionParameters ap, ObjectBase t)
        {
            if (t == null) return false;
            float range = ap._seekerActiveRange > 0f ? ap._seekerActiveRange
                        : ap._seekerPassiveRange > 0f ? ap._seekerPassiveRange
                        : ap._maxLaunchRangeInMiles * 27.5595f;
            return Vector3.Distance(DirectGroundState.Host.transform.position, t.transform.position) <= range;
        }
    }
}
