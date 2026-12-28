using System;
using System.Collections.Generic;
using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// 人在回路（MITL）导弹导引头视角：复制 DirectGroundMissiles 的整套流程。
    /// M 进/出；视角里鼠标转球头、左键解锁/指定、滚轮变倍、右键 8x⇄24x、N 热像/FLIR-TV。
    /// 目前直升机没有这类弹，先预备；有指令线导弹在飞时就会自动可用。
    /// </summary>
    internal static class DirectFlightMissileView
    {
        internal static Missile ViewMissile { get; private set; }
        internal static bool ViewActive { get { return ViewMissile != null && !ViewMissile.IsDestroyed; } }
        internal static bool AimLocked = true;
        internal static ObjectBase DesignatedUnit { get; private set; }
        internal static Vector3 DesignatedPos { get; private set; }
        internal static bool HasDesignation { get; private set; }
        internal static float ViewYaw, ViewPitch;
        internal static float ViewZoom = 8f, ViewZoomTarget = 8f;
        internal static bool ViewThermal;

        private static Missile _designatedMissile;
        private static FullscreenShaderToggleCycle _filter;
        private static Material _filterMat;
        private static string _filterName;
        private static float _baseFov = 60f;
        private static readonly Dictionary<GameObject, int> HiddenLayers = new Dictionary<GameObject, int>();
        private static int _oldCullMask = -1;
        private static readonly RaycastHit[] Hits = new RaycastHit[64];
        private const float UnitPerMeter = 1f / 67.2f;

        internal static float GimbalHalfAngle
        {
            get
            {
                var ap = ViewMissile != null ? ViewMissile._ap : null;
                float fov = ap != null
                    ? (ap._seekerGimbalFOV > 0.1f ? ap._seekerGimbalFOV
                       : (ap._seekerFOV > 0.1f ? ap._seekerFOV : 60f))
                    : 60f;
                return Mathf.Clamp(fov * 0.5f, 5f, 89f);
            }
        }

        internal static bool ViewIsIr
        {
            get
            {
                return ViewMissile != null && ViewMissile._ap != null &&
                       ViewMissile._ap._guidanceType == AmmunitionParameters.GuidanceType.IRHoming;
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
            Missile candidate = DirectFlightFocusMissiles.FindViewMissile();
            if (candidate == null)
            {
                DirectFlightDebug.Info("DirectFlight: 没有在飞的指令线导弹（MITL 视角）");
                return;
            }
            // 光学镜头让位：MITL 用主相机独立视角
            try
            {
                if (DirectFlightFocus.OpticalActive)
                {
                    DirectFlightOpticalCamera.Close();
                    DirectFlightFocus.SetOpticalActive(false);
                    DirectFlightFocus.OpticalCam = null;
                }
            }
            catch { }

            ViewMissile = candidate;
            ViewZoom = ViewZoomTarget = 8f;
            AimLocked = true;
            ViewYaw = ViewPitch = 0f;
            try { _baseFov = Mathf.Max(20f, DirectFlightHud.MainCam() != null ? DirectFlightHud.MainCam().fieldOfView : 60f); }
            catch { _baseFov = 60f; }

            ViewThermal = ViewIsIr;
            ApplyViewFilter();

            // 默认指定 = 导弹发射时的目标（Focus 单位/点）
            ObjectBase unit = null;
            Vector3 point = Vector3.zero;
            bool have = false;
            if (DirectFlightFocusMissiles.TryGetShot(candidate, out unit, out point, out _))
            {
                if (unit != null && !unit.IsDestroyed) { point = unit.transform.position; have = true; }
                else if (point.sqrMagnitude > 1e-6f) { unit = null; have = true; }
            }
            if (!have)
            {
                unit = candidate.CurrentIntendedTargetObject;
                if (unit != null && !unit.IsDestroyed) { point = unit.transform.position; have = true; }
                else
                {
                    unit = null;
                    try { point = candidate.AimPointGeoPosition.ToUnity(); have = true; } catch { }
                }
            }
            _designatedMissile = candidate;
            DesignatedUnit = unit;
            DesignatedPos = point;
            HasDesignation = have;
            UpdateLockedOffsets();
            HideMissile(true);
            DirectFlightDebug.Info("DirectFlight: 进入 MITL 导引头视角");
        }

        internal static void ExitView()
        {
            if (ViewMissile == null) return;
            try
            {
                if (_designatedMissile != null && !_designatedMissile.IsDestroyed && HasDesignation)
                    DirectFlightFocusMissiles.HandOverFromView(_designatedMissile, DesignatedUnit, DesignatedPos);
            }
            catch { }
            HideMissile(false);
            ClearViewFilter();
            ViewMissile = null;
            ViewThermal = false;
            _designatedMissile = null;
            HasDesignation = false;
            DirectFlightDebug.Info("DirectFlight: 退出 MITL 导引头视角");
        }

        internal static void HandleInput()
        {
            if (!ViewActive) return;
            float mw = Input.GetAxis("Mouse ScrollWheel");
            if (Mathf.Abs(mw) > 0.001f) AdjustZoom(mw);
            if (Input.GetMouseButtonDown(1)) ViewZoomTarget = ViewZoomTarget > 16f ? 8f : 24f;
            if (Input.GetKeyDown(KeyCode.N)) ToggleViewThermal();
            if (Input.GetMouseButtonDown(0)) OnClick();
            if (!AimLocked) Pan(Input.GetAxis("Mouse X"), Input.GetAxis("Mouse Y"));
        }

        private static void ToggleViewThermal()
        {
            ViewThermal = !ViewThermal;
            ApplyViewFilter();
        }

        private static void AdjustZoom(float wheel)
        {
            ViewZoomTarget = Mathf.Clamp(ViewZoomTarget + wheel * 1.5f, 8f, 24f);
        }

        private static void Pan(float mx, float my)
        {
            float sens = 2f / Mathf.Max(1f, ViewZoom);
            float lim = GimbalHalfAngle;
            ViewYaw = Mathf.Clamp(ViewYaw + mx * sens, -lim, lim);
            ViewPitch = Mathf.Clamp(ViewPitch + my * sens, -lim, lim);
        }

        private static void OnClick()
        {
            if (AimLocked) { AimLocked = false; return; }
            Designate();
        }

        private static void UpdateLockedOffsets()
        {
            if (ViewMissile == null) return;
            Vector3 target = DesignatedUnit != null && !DesignatedUnit.IsDestroyed
                ? DesignatedUnit.transform.position : DesignatedPos;
            Vector3 local = Quaternion.Inverse(ViewMissile.transform.rotation)
                          * (target - ViewMissile.transform.position);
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
            float maxU = 40000f * UnitPerMeter;
            ObjectBase unit = null;
            Vector3 point = Vector3.zero;
            bool hasPoint = false;
            float best = float.MaxValue;
            int n = 0;
            try { n = Physics.RaycastNonAlloc(origin, dir, Hits, maxU, ~0, QueryTriggerInteraction.Ignore); }
            catch { n = 0; }
            for (int i = 0; i < n; i++)
            {
                var h = Hits[i];
                if (h.collider == null) continue;
                if (ReferenceEquals(h.collider.transform.root, ViewMissile.transform.root)) continue;
                ObjectBase ob = null;
                try { ob = h.collider.transform.root.GetComponentInChildren<ObjectBase>(); } catch { }
                if (ob != null && ReferenceEquals(ob, DirectFlightState.Piloted)) continue;
                if (h.distance < best)
                {
                    best = h.distance;
                    unit = ob;
                    point = h.point;
                    hasPoint = true;
                }
            }
            if (unit == null) unit = FindUnitNearDir(origin, dir, 0.16f, 40000f);
            _designatedMissile = ViewMissile;
            if (unit != null)
            {
                DesignatedUnit = unit;
                DesignatedPos = unit.transform.position;
            }
            else if (hasPoint)
            {
                DesignatedUnit = null;
                DesignatedPos = point;
            }
            else
            {
                DesignatedUnit = null;
                DesignatedPos = origin + dir * (15000f * UnitPerMeter);
            }
            HasDesignation = true;
            AimLocked = true;
            UpdateLockedOffsets();
            DirectFlightDebug.Info("DirectFlight: MITL 目标已更新");
        }

        private static ObjectBase FindUnitNearDir(Vector3 origin, Vector3 dir, float coneDeg, float maxMeters)
        {
            ObjectBase best = null;
            float bestAng = coneDeg;
            float maxU = maxMeters * UnitPerMeter;
            try
            {
                var om = Singleton<ObjectsManager>.Instance;
                if (om == null || om._listOfAllObjects == null) return null;
                foreach (var o in om._listOfAllObjects)
                {
                    if (o == null || o.IsDestroyed || ReferenceEquals(o, DirectFlightState.Piloted)) continue;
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

        /// <summary>当前 MITL 指定给这枚导弹的制导点（供 CoursePrefix 使用）。</summary>
        internal static bool TryGetGuidancePoint(Missile ms, out Vector3 p)
        {
            p = Vector3.zero;
            if (_designatedMissile == null || !ReferenceEquals(_designatedMissile, ms) || !HasDesignation)
                return false;
            if (DesignatedUnit != null && !DesignatedUnit.IsDestroyed)
                p = DesignatedUnit.transform.position;
            else
                p = DesignatedPos;
            return true;
        }

        internal static void ApplyCamera()
        {
            if (!ViewActive) return;
            try
            {
                Camera cam = DirectFlightHud.MainCam();
                if (cam == null) return;
                float kz = 1f - Mathf.Exp(-Time.unscaledDeltaTime * 12f);
                ViewZoom = Mathf.Lerp(ViewZoom, ViewZoomTarget, kz);
                Vector3 pos = ViewMissile.transform.position + ViewMissile.transform.forward * 0.02f;
                Vector3 dir = ViewDir;
                if (dir.sqrMagnitude < 1e-8f) dir = ViewMissile.transform.forward;
                dir.Normalize();
                Vector3 up = Mathf.Abs(Vector3.Dot(dir, ViewMissile.transform.up)) > 0.98f
                    ? Vector3.up : ViewMissile.transform.up;
                cam.transform.SetPositionAndRotation(pos, Quaternion.LookRotation(dir, up));
                cam.fieldOfView = Mathf.Clamp(_baseFov / Mathf.Max(1f, ViewZoom), 0.5f, 120f);
                try
                {
                    var cm = Singleton<CameraManager>.Instance;
                    if (cm != null) cm.OverrideFOV = true;
                }
                catch { }
                MaintainViewFilter();
            }
            catch { }
        }

        private static void ApplyViewFilter()
        {
            try
            {
                ClearViewFilter();
                Camera cam = DirectFlightHud.MainCam();
                if (cam == null) return;
                if (ViewThermal)
                {
                    // 热像档：FK-3000 同款白热(WHOT) LUT，不再用原版 BHOT overlay / 单位提亮
                    if (DirectFlightWhiteHot.Enable(cam))
                        DirectFlightDebug.Info("DirectFlight: 导引头视角 白热 WHOT（FK-3000 LUT）");
                    return;
                }
                string[] names = { "FLIR - TV", "LLLTV" };
                for (int i = 0; i < names.Length; i++)
                {
                    Material m = LoadFilter(names[i]);
                    if (m != null) { _filterMat = m; _filterName = names[i]; break; }
                }
                if (_filterMat == null) return;
                _filter = cam.GetComponent<FullscreenShaderToggleCycle>();
                if (_filter == null) _filter = cam.gameObject.AddComponent<FullscreenShaderToggleCycle>();
                _filter.Configure(new[] { _filterMat }, new[] { _filterName }, 0, false, null);
            }
            catch { }
        }

        private static void MaintainViewFilter()
        {
            try
            {
                if (ViewThermal)
                {
                    DirectFlightWhiteHot.Tick();
                    return;
                }
                if (_filter == null || _filterMat == null) return;
                var mats = _filter.fullscreenMaterials;
                if (mats == null || mats.Length != 1 || mats[0] != _filterMat)
                    _filter.Configure(new[] { _filterMat }, new[] { _filterName }, 0, false, null);
            }
            catch { }
        }

        private static void ClearViewFilter()
        {
            try { if (_filter != null) _filter.ClearOpticalConfiguration(); } catch { }
            DirectFlightWhiteHot.Disable();
            DirectFlightThermalUnits.SetActive(false);
            _filter = null;
            _filterMat = null;
            _filterName = null;
        }

        private static Material LoadFilter(string name)
        {
            try
            {
                string res = "camera_overlays/" + name;
                Material m = Singleton<ResourceLoader>.Instance.getMaterialResource(res, true);
                if (m != null) return m;
                Shader sh = Resources.Load<Shader>(res);
                if (sh != null) return new Material(sh) { name = name };
            }
            catch { }
            return null;
        }

        private static void HideMissile(bool hide)
        {
            try
            {
                Camera cam = DirectFlightHud.MainCam();
                if (hide && ViewMissile != null)
                {
                    HiddenLayers.Clear();
                    foreach (var r in ViewMissile.GetComponentsInChildren<Renderer>(true))
                    {
                        if (r == null || r.gameObject == null) continue;
                        GameObject go = r.gameObject;
                        if (HiddenLayers.ContainsKey(go)) continue;
                        HiddenLayers[go] = go.layer;
                        go.layer = 28;
                    }
                    if (cam != null)
                    {
                        _oldCullMask = cam.cullingMask;
                        cam.cullingMask &= ~(1 << 28);
                    }
                }
                else
                {
                    foreach (var kv in HiddenLayers) if (kv.Key != null) kv.Key.layer = kv.Value;
                    HiddenLayers.Clear();
                    if (cam != null && _oldCullMask != -1) cam.cullingMask = _oldCullMask;
                    _oldCullMask = -1;
                }
            }
            catch { }
        }
    }
}
