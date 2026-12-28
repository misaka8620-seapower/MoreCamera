using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// 直升机 Focus 制导武器（2026-12-06 用户）：
    ///   - Focus 点存在时，除 AAM 外的制导武器按地面 mod 逻辑发射：目标=Focus 绑定的单位/点；
    ///   - 指令线（线导/无线电）与“地面点”锁定的 IR/TV 持续把 Focus 点喂给导弹；
    ///   - 单位目标交给原版制导；Focus 变化时（MITL）继续跟随当前 Focus。
    ///   - 发射时选择：Focus（本模块）/ Mouse4 飞机锁定（DirectFlightWeapons 原逻辑）；
    ///     AAM 永远走飞机逻辑。
    /// </summary>
    internal static class DirectFlightFocusMissiles
    {
        private struct Shot
        {
            public ObjectBase Unit;       // 发射时 Focus 绑定的单位（可空）
            public Vector3 Point;         // 发射时 Focus 点
            public bool Manual;           // 指令线（线导/无线电）
            public bool GroundSeeker;     // 对地 IR/TV
            public bool HandedOver;       // 已交给原版制导（不再覆盖）
        }

        private static readonly Dictionary<Missile, Shot> _shots = new Dictionary<Missile, Shot>();
        private static readonly List<Missile> _dead = new List<Missile>();

        // ===== 指令线导弹曳光（完全复制 DirectGroundMissileTrail 的设置） =====
        private sealed class TrailEntry
        {
            public GameObject Go;
            public TrailRenderer Trail;
            public float LastSeen;
            public float DestroyAt;
            public int Mode;
        }
        private static readonly Dictionary<Missile, TrailEntry> _trails = new Dictionary<Missile, TrailEntry>();
        private static Material _trailMat;
        private static bool _trailMatFailed;
        private const float TrailTime = 0.12f;

        // 指令线导弹：地面 mod 不是直接指向远处目标点，而是沿“视线”喂导弹前方 150m 的引导点。
        private const float LookaheadMeters = 150f;

        private static FieldInfo _obpField;
        private static FieldInfo _weaponSystemsField;

        internal static void ApplyPatch(Harmony h)
        {
            try
            {
                var m = AccessTools.Method(typeof(WeaponBase), "setCourseTowardsPosition",
                    new[] { typeof(Vector3), typeof(bool), typeof(bool) });
                if (m == null)
                {
                    DirectFlightDebug.Info("DirectFlight: 未找到 WeaponBase.setCourseTowardsPosition，Focus 指令线只靠位置喂目标");
                    return;
                }
                h.Patch(m, prefix: new HarmonyMethod(typeof(DirectFlightFocusMissiles), nameof(CoursePrefix)));
                DirectFlightDebug.Info("DirectFlight: Focus 指令线制导补丁已挂载");
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: Focus 制导补丁异常: " + e.Message);
            }
        }

        /// <summary>MITL 视角候选：本机发射、仍在飞、按指令线处理的导弹。</summary>
        internal static Missile FindViewMissile()
        {
            Missile best = null;
            double bestT = double.MaxValue;
            foreach (var kv in _shots)
            {
                var ms = kv.Key;
                if (ms == null || ms.IsDestroyed || !kv.Value.Manual || kv.Value.HandedOver) continue;
                double t = 0;
                try { t = ms._launchTime; } catch { }
                if (best == null || t < bestT) { best = ms; bestT = t; }
            }
            return best;
        }

        internal static bool TryGetShot(Missile ms, out ObjectBase unit, out Vector3 point, out bool manual)
        {
            unit = null; point = Vector3.zero; manual = false;
            if (ms == null) return false;
            if (!_shots.TryGetValue(ms, out Shot s)) return false;
            unit = s.Unit;
            point = s.Point;
            manual = s.Manual;
            return true;
        }

        /// <summary>MITL 退出：把指定目标交给原版制导，并不再覆盖转向。</summary>
        internal static void HandOverFromView(Missile ms, ObjectBase unit, Vector3 point)
        {
            if (ms == null || ms.IsDestroyed) return;
            HandOver(ms, unit, point);
            if (_shots.TryGetValue(ms, out Shot s))
            {
                s.HandedOver = true;
                _shots[ms] = s;
            }
        }

        internal static void Reset()
        {
            _shots.Clear();
            _dead.Clear();
            _laserFeedT = -1f;
            foreach (var kv in _trails)
                if (kv.Value != null && kv.Value.Go != null) UnityEngine.Object.Destroy(kv.Value.Go);
            _trails.Clear();
        }

        /// <summary>发射后登记：目标单位/点取发射瞬间的 Focus（之后 Focus 变化会继续跟随当前 Focus）。</summary>
        internal static void Register(ObjectBase host, WeaponSystem sys, WeaponBase launched,
                                      ObjectBase unit, Vector3 point, AmmunitionParameters ap)
        {
            try
            {
                if (host == null || ap == null) return;
                Missile ms = launched as Missile;
                if (ms == null || ms.IsDestroyed) ms = NewestMissile(sys, host);
                if (ms == null)
                {
                    DirectFlightDebug.Info("DirectFlight: Focus 发射后未找到新导弹，无法喂目标");
                    return;
                }
                // 激光制导导弹：有 Loft 高度 → 每 0.1s 把 Focus 点喂给所有在飞激光弹；
                // 没有 Loft 高度 → 当指令线导弹处理（人工/视线引导）。
                bool laser = ap._guidanceType == AmmunitionParameters.GuidanceType.LaserHoming;
                bool laserLoft = laser && ap._maxLoftAltUnity > 0.01f;
                // 只有“纯指令线”（无制导 + 线导/无线电）才是 manual。
                // AGM-114L/Brimstone 这类 MidCourseCorrection=1 但主动雷达末制导的弹，
                // 锁定单位后应交给原版制导，不能当指令弹继续用视线喂。
                bool homing = ap._guidanceType != AmmunitionParameters.GuidanceType.None;
                bool manual = (IsManualLine(ap) && !homing) || (laser && !laserLoft);
                bool groundSeeker = IsGroundSeeker(ap);
                Shot s = new Shot
                {
                    Unit = unit,
                    Point = point,
                    Manual = manual,
                    GroundSeeker = groundSeeker,
                };

                if (laserLoft)
                {
                    // 由 TickLaserLoft 每 0.1s 统一喂 Focus；这里不再走普通单发喂
                    s.HandedOver = true;
                }
                else if (unit != null && !unit.IsDestroyed && !manual)
                {
                    // 单位目标 + 非指令线：交给原版制导（原版自行跟踪目标运动）
                    HandOver(ms, unit, point);
                    s.HandedOver = true;
                }
                else
                {
                    FeedOne(ms, s);
                }
                _shots[ms] = s;
                if (manual) AddTracerTube(ms); // 指令线导弹加可见曳光
                DirectFlightDebug.Info("DirectFlight: Focus 导弹登记 " + ap._ammunitionFileName
                    + " target=" + (unit != null ? "单位" : "点")
                    + " manual=" + manual + " laserLoft=" + laserLoft
                    + " groundSeeker=" + groundSeeker
                    + " original=" + s.HandedOver);
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: Focus 导弹登记异常: " + e.Message);
            }
        }

        private static float _laserFeedT = -1f;

        /// <summary>激光制导 + Loft：每 0.1s 把当前 Focus 点写给本机所有在飞的激光制导导弹。</summary>
        internal static void TickLaserLoft()
        {
            try
            {
                if (!DirectFlightState.IsActive || DirectFlightState.Heli == null) return;
                if (Time.unscaledTime - _laserFeedT < 0.1f) return;
                _laserFeedT = Time.unscaledTime;
                ObjectBase host = DirectFlightState.Piloted;
                if (host == null) return;
                // 激光始终指光学镜头对准的位置；准星稍高时吸附到附近车体位置
                Vector3 p = DirectFlightWeapons.LaserAimPoint(host, out _);
                if (_obpField == null) _obpField = AccessTools.Field(typeof(ObjectBase), "_obp");
                object obp = _obpField != null ? _obpField.GetValue(host) : null;
                if (obp == null) return;
                if (_weaponSystemsField == null)
                    _weaponSystemsField = AccessTools.Field(obp.GetType(), "_weaponSystems");
                var list = _weaponSystemsField != null
                    ? _weaponSystemsField.GetValue(obp) as List<WeaponSystem> : null;
                if (list == null) return;
                for (int i = 0; i < list.Count; i++)
                {
                    WeaponSystem ws = list[i];
                    if (ws == null || ws._launchedWeapons == null) continue;
                    for (int j = 0; j < ws._launchedWeapons.Count; j++)
                    {
                        var ms = ws._launchedWeapons[j] as Missile;
                        if (ms == null || ms.IsDestroyed) continue;
                        if (ms._launchPlatform != host) continue;
                        var ap = ms._ap;
                        if (ap == null || ap._guidanceType != AmmunitionParameters.GuidanceType.LaserHoming) continue;
                        if (ap._maxLoftAltUnity <= 0.01f) continue;
                        FeedPoint(ms, p);
                    }
                }
            }
            catch { }
        }

        /// <summary>给指令线导弹加曳光（世界空间 TrailRenderer，设置完全复制地面 mod）。</summary>
        private static void AddTracerTube(Missile ms)
        {
            try
            {
                if (ms == null || ms.transform == null) return;
                if (_trails.ContainsKey(ms)) return;
                var mat = TrailMaterial();
                if (mat == null) return;
                var go = new GameObject("DF_MissileTrail");
                UnityEngine.Object.DontDestroyOnLoad(go);
                go.transform.position = ms.transform.position;
                var tr = go.AddComponent<TrailRenderer>();
                tr.time = TrailTime;
                tr.minVertexDistance = 0.0075f;
                tr.startWidth = 0.0024f;
                tr.endWidth = 0.000525f;
                tr.numCapVertices = 2;
                tr.numCornerVertices = 2;
                tr.alignment = LineAlignment.View;
                tr.textureMode = LineTextureMode.Stretch;
                tr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                tr.receiveShadows = false;
                tr.generateLightingData = false;
                tr.sharedMaterial = mat;
                int mode = TrailMode();
                tr.colorGradient = TrailGradient(mode);
                tr.emitting = true;
                _trails[ms] = new TrailEntry
                {
                    Go = go, Trail = tr, LastSeen = Time.unscaledTime, Mode = mode
                };
            }
            catch { }
        }

        private static void TickTrails()
        {
            if (_trails.Count == 0) return;
            float now = Time.unscaledTime;
            int mode = TrailMode();
            List<Missile> dead = null;
            foreach (var kv in _trails)
            {
                var ms = kv.Key;
                var e = kv.Value;
                if (e == null || e.Go == null)
                {
                    if (dead == null) dead = new List<Missile>();
                    dead.Add(ms);
                    continue;
                }
                if (ms != null && !ms.IsDestroyed && ms.transform != null)
                {
                    e.Go.transform.position = ms.transform.position;
                    e.LastSeen = now;
                    if (e.DestroyAt > 0f) { e.DestroyAt = 0f; if (e.Trail != null) e.Trail.emitting = true; }
                    if (e.Mode != mode && e.Trail != null)
                    {
                        e.Mode = mode;
                        e.Trail.colorGradient = TrailGradient(mode);
                    }
                    continue;
                }
                if (e.DestroyAt <= 0f)
                {
                    e.DestroyAt = now + TrailTime + 0.3f;
                    if (e.Trail != null) e.Trail.emitting = false;
                }
                else if (now >= e.DestroyAt)
                {
                    UnityEngine.Object.Destroy(e.Go);
                    if (dead == null) dead = new List<Missile>();
                    dead.Add(ms);
                }
            }
            if (dead != null) foreach (var k in dead) _trails.Remove(k);
        }

        /// <summary>0=白光(红) 1=白热(白) 2=夜视(绿)，与地面 mod 一致。</summary>
        private static int TrailMode()
        {
            if (!DirectFlightOpticalCamera.IsOpen) return 0;
            var m = DirectFlightOpticalCamera.FilterMode;
            return m == DirectFlightOpticalCamera.OpticalFilterMode.WhiteHot ? 1
                 : m == DirectFlightOpticalCamera.OpticalFilterMode.Night ? 2 : 0;
        }

        private static Material TrailMaterial()
        {
            if (_trailMat != null) return _trailMat;
            if (_trailMatFailed) return null;
            Shader sh = Shader.Find("Particles/Additive");
            if (sh == null) sh = Shader.Find("Legacy Shaders/Particles/Additive");
            if (sh == null) sh = Shader.Find("Sprites/Default");
            if (sh == null) sh = Shader.Find("Unlit/Color");
            if (sh == null) { _trailMatFailed = true; return null; }
            _trailMat = new Material(sh) { name = "DF_MissileTrailMat" };
            try
            {
                if (_trailMat.HasProperty("_TintColor")) _trailMat.SetColor("_TintColor", Color.white);
                if (_trailMat.HasProperty("_Color")) _trailMat.SetColor("_Color", Color.white);
                if (_trailMat.HasProperty("_MainTex")) _trailMat.SetTexture("_MainTex", Texture2D.whiteTexture);
            }
            catch { }
            return _trailMat;
        }

        private static Gradient TrailGradient(int mode)
        {
            Color c = mode == 1 ? new Color(1f, 1f, 1f, 1f)
                    : mode == 2 ? new Color(0.35f, 1f, 0.4f, 1f)
                    : new Color(1f, 0.13f, 0.06f, 1f);
            var g = new Gradient();
            g.SetKeys(
                new[]
                {
                    new GradientColorKey(c, 0f),
                    new GradientColorKey(c, 0.55f),
                    new GradientColorKey(c, 1f)
                },
                new[]
                {
                    new GradientAlphaKey(1f, 0f),
                    new GradientAlphaKey(0.85f, 0.25f),
                    new GradientAlphaKey(0f, 1f)
                });
            return g;
        }

        /// <summary>只把点写成导弹目标（激光 Loft 用，不绑定单位对象）。</summary>
        private static void FeedPoint(Missile ms, Vector3 p)
        {
            try
            {
                if (ms == null || p.sqrMagnitude < 1e-6f) return;
                var gp = new GeoPosition(p);
                ms.AimPointGeoPosition = gp;
                ms._targetInterceptPosition = gp;
                ms.CommandPosition = gp;
                ms._currentKnownTargetPosition = p;
                ms.InitialTargetGeoPosition = gp;
                ms._lastKnownTargetVelocity = Vector3.zero;
                ms.CurrentIntendedTargetObject = null;
                ms.ConnectionLost.Value = false;
                ms.ConnectionLostForever.Value = false;
            }
            catch { }
        }

        /// <summary>每帧：指令线/点目标持续喂当前 Focus；单位目标已交原版则跳过。</summary>
        internal static void Tick()
        {
            try
            {
                TickTrails();
                if (_shots.Count == 0) return;
                if (DirectFlightState.Heli == null) return;

                _dead.Clear();
                foreach (var kv in _shots)
                {
                    Missile ms = kv.Key;
                    if (ms == null || ms.IsDestroyed)
                    {
                        _dead.Add(ms);
                        continue;
                    }
                    Shot s = kv.Value;
                    if (s.HandedOver && !s.Manual) continue;

                    // 发射后 Focus 仍有效 → 跟随当前 Focus（人在回路）；Focus 已删除 → 保持发射时快照
                    if (DirectFlightFocus.Valid)
                    {
                        s.Unit = DirectFlightFocus.Unit;
                        s.Point = DirectFlightFocus.WorldPos;
                    }
                    FeedOne(ms, s);
                    _shots[ms] = s;
                }
                for (int i = 0; i < _dead.Count; i++) _shots.Remove(_dead[i]);
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: Focus 导弹 Tick 异常: " + e.Message);
            }
        }

        /// <summary>把目标位置写进原版导弹的制导字段（地面 mod 同款字段组合）。</summary>
        private static void FeedOne(Missile ms, Shot s)
        {
            try
            {
                ObjectBase unit = s.Unit;
                if (unit != null && unit.IsDestroyed) unit = null;
                Vector3 p;
                if (s.Manual)
                {
                    // 线导/无线电：地面 mod 同款——瞄视线前方 150m 的引导点（单位目标则按交会点）
                    p = ManualAimPoint(ms, s, out unit);
                }
                else
                {
                    p = unit != null ? unit.transform.position : s.Point;
                }
                if (p.sqrMagnitude < 1e-6f) return;

                var gp = new GeoPosition(p);
                ms.AimPointGeoPosition = gp;
                ms._targetInterceptPosition = gp;
                ms.CommandPosition = gp;
                ms._currentKnownTargetPosition = p;
                ms.InitialTargetGeoPosition = gp;
                // 地面 mod 的指令线：目标速度清零、目标对象置空，完全靠喂给它的引导点转向
                ms._lastKnownTargetVelocity = (s.Manual || unit == null) ? Vector3.zero : unit._velocityVecInUnity;
                ms.CurrentIntendedTargetObject = s.Manual ? null : unit;
                ms.ConnectionLost.Value = false;
                ms.ConnectionLostForever.Value = false;
            }
            catch { }
        }

        /// <summary>指令线引导点：单位目标取交会点；地面点取“光学位置→Focus”视线上、导弹前方 150m。</summary>
        private static Vector3 ManualAimPoint(Missile ms, Shot s, out ObjectBase unit)
        {
            unit = s.Unit;
            if (DirectFlightFocus.Valid) unit = DirectFlightFocus.Unit;
            if (unit != null && !unit.IsDestroyed) return LeadPoint(ms, unit);

            // 指令线跟“当前视线轴”。光学视角 → 真实光学相机；第三人称有 Focus → 虚拟光学连线。
            Vector3 origin, dir;
            if (!DirectFlightFocus.TryGetWeaponSight(out origin, out dir))
            {
                Camera cam = DirectFlightHud.MainCam();
                origin = cam != null ? cam.transform.position
                     : (ms != null && ms.transform != null ? ms.transform.position : Vector3.zero);
                dir = cam != null ? cam.transform.forward : Vector3.forward;
            }
            Vector3 mp = ms != null && ms.transform != null ? ms.transform.position : origin;
            float along = Mathf.Max(0f, Vector3.Dot(mp - origin, dir));
            float look = LookaheadMeters / Mathf.Max(1f, DirectFlightGeo.MeterPerUnit);
            return origin + dir * (along + look);
        }

        /// <summary>目标交会点（地面 mod LeadPoint 同款；导弹速度迭代 6 次）。</summary>
        private static Vector3 LeadPoint(Missile m, ObjectBase t)
        {
            Vector3 tp = t.transform.position;
            Vector3 tv = t._velocityVecInUnity;
            Vector3 mp = m != null && m.transform != null ? m.transform.position : tp;
            float speed = m != null ? m._velocityInUnity : 0f;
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

        private static void HandOver(Missile ms, ObjectBase unit, Vector3 point)
        {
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

        /// <summary>原版每次转向时：Focus 指令线/点目标覆盖目标位置（单位目标已交原版则不覆盖）。</summary>
        private static bool CoursePrefix(WeaponBase __instance, ref Vector3 targetPosition)
        {
            try
            {
                var ms = __instance as Missile;
                if (ms == null || !_shots.TryGetValue(ms, out Shot s)) return true;
                if (s.HandedOver && !s.Manual) return true;

                if (s.Manual)
                {
                    // 关键：不要直接把远处 Focus 点交给线导；沿视线喂前方 150m 引导点
                    ObjectBase u;
                    // MITL 导引头视角指定了目标/点：优先按指定目标喂弹
                    if (DirectFlightMissileView.ViewActive
                        && DirectFlightMissileView.TryGetGuidancePoint(ms, out Vector3 vp))
                    {
                        targetPosition = vp;
                        return true;
                    }
                    targetPosition = ManualAimPoint(ms, s, out u);
                }
                else
                {
                    ObjectBase unit = s.Unit;
                    if (DirectFlightFocus.Valid) unit = DirectFlightFocus.Unit;
                    if (unit != null && !unit.IsDestroyed)
                        targetPosition = unit.transform.position;
                    else
                        targetPosition = DirectFlightFocus.Valid ? DirectFlightFocus.WorldPos : s.Point;
                }
            }
            catch { }
            return true; // 继续走原版 setCourseTowardsPosition，使用覆盖后的目标点
        }

        // ================= 工具 =================

        private static bool IsManualLine(AmmunitionParameters ap)
        {
            try
            {
                return ap != null && ap._midCourseCorrection != null &&
                       (ap._midCourseCorrection.IsWireGuided || ap._midCourseCorrection.IsRadioCommand);
            }
            catch { return false; }
        }

        private static bool IsGroundSeeker(AmmunitionParameters ap)
        {
            try
            {
                if (ap == null) return false;
                bool irTv = ap._guidanceType == AmmunitionParameters.GuidanceType.IRHoming
                         || ap._guidanceType == AmmunitionParameters.GuidanceType.TVHoming;
                return irTv && ap._targetType != Ammunition.Target.AAW;
            }
            catch { return false; }
        }

        private static Missile NewestMissile(WeaponSystem sys, ObjectBase host)
        {
            try
            {
                if (sys != null && sys._launchedWeapons != null)
                {
                    for (int i = sys._launchedWeapons.Count - 1; i >= 0; i--)
                    {
                        var ms = sys._launchedWeapons[i] as Missile;
                        if (ms != null && !ms.IsDestroyed && ms._launchPlatform == host) return ms;
                    }
                }
                // 兜底：本机全部武器系统里找最近发射的导弹
                if (_obpField == null) _obpField = AccessTools.Field(typeof(ObjectBase), "_obp");
                object obp = _obpField != null ? _obpField.GetValue(host) : null;
                if (obp == null) return null;
                if (_weaponSystemsField == null)
                    _weaponSystemsField = AccessTools.Field(obp.GetType(), "_weaponSystems");
                var list = _weaponSystemsField != null ? _weaponSystemsField.GetValue(obp) as List<WeaponSystem> : null;
                if (list == null) return null;
                for (int i = 0; i < list.Count; i++)
                {
                    WeaponSystem ws = list[i];
                    if (ws == null || ws._launchedWeapons == null) continue;
                    for (int j = ws._launchedWeapons.Count - 1; j >= 0; j--)
                    {
                        var ms = ws._launchedWeapons[j] as Missile;
                        if (ms != null && !ms.IsDestroyed && ms._launchPlatform == host) return ms;
                    }
                }
            }
            catch { }
            return null;
        }
    }
}
