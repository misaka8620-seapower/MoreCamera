using System;
using System.Collections.Generic;
using SeaPower;
using UnityEngine;

namespace DirectGroundMod
{
    /// <summary>
    /// 雷达目标显示/轮换（T，仅搜索雷达单位）与 Z 武器传感器锁定（25km、方形绿角标、1秒）。
    /// </summary>
    internal static class DirectGroundContacts
    {
        internal static readonly List<ObjectBase> RadarContacts = new List<ObjectBase>();
        private static float _nextRadarRefresh;
        private static readonly List<ObjectBase> LockCandidates = new List<ObjectBase>();

        // PPI 扫描绘制：接触只在雷达旋转线扫过其方位时更新位置（RPM 决定刷新率）
        private sealed class PaintState
        {
            public Vector3 Pos;
            public Vector3 Vel;       // 上两次更新的运动矢量（世界单位/秒）
            public bool Painted;
            public float LastPaint;
        }
        private static readonly Dictionary<ObjectBase, PaintState> Paint = new Dictionary<ObjectBase, PaintState>();
        private static readonly List<ObjectBase> PaintDead = new List<ObjectBase>();
        private static float _lastSweepYaw;
        private static bool _sweepInit;
        private static float _lastSweepMoveTime;
        private static float _nextPaintCheck;
        internal static bool SweepDriven { get; private set; }

        internal static bool HasSearchRadar
        {
            get
            {
                var h = DirectGroundState.Host;
                try
                {
                    return h != null && h._obp != null &&
                           ((h._obp._airSearchRadars != null && h._obp._airSearchRadars.Count > 0) ||
                            (h._obp._surfaceSearchRadars != null && h._obp._surfaceSearchRadars.Count > 0));
                }
                catch { return false; }
            }
        }

        /// <summary>是否有任意搜索雷达处于开机状态（雷达操控界面的按钮状态）。</summary>
        internal static bool AnySearchRadarOn
        {
            get
            {
                var host = DirectGroundState.Host;
                if (host == null || host._obp == null) return false;
                try
                {
                    if (AnyOn(host._obp._airSearchRadars)) return true;
                    if (AnyOn(host._obp._surfaceSearchRadars)) return true;
                }
                catch { }
                return false;
            }
        }

        private static bool AnyOn(List<SensorSystemRadar> radars)
        {
            if (radars == null) return false;
            foreach (var r in radars)
                if (r != null && r.IsOn.Value && !r.Inoperable.Value) return true;
            return false;
        }

        /// <summary>雷达界面当前射击目标 = Z 锁定目标（同一份 LockTarget，不另设雷达锁定）。</summary>
        internal static ObjectBase RadarSelectedTarget
        {
            get
            {
                var t = DirectGroundState.LockTarget;
                return t != null && !t.IsDestroyed ? t : null;
            }
        }

        /// <summary>雷达操控界面：开/关全部搜索雷达（Alt+R 或按钮）。</summary>
        internal static void ToggleSearchRadars()
        {
            var host = DirectGroundState.Host;
            if (host == null || host._obp == null) return;
            bool turnOff = AnySearchRadarOn;
            int n = 0;
            try
            {
                n += SwitchRadars(host._obp._airSearchRadars, !turnOff);
                n += SwitchRadars(host._obp._surfaceSearchRadars, !turnOff);
            }
            catch { }
            DirectGroundState.Message(DirectGroundUiText.T(turnOff ? "msg_search_radar_off" : "msg_search_radar_on",
                turnOff ? "搜索雷达关闭" : "搜索雷达开启") + " (" + n + ")");
        }

        private static int SwitchRadars(List<SensorSystemRadar> radars, bool on)
        {
            int n = 0;
            if (radars == null) return n;
            foreach (var r in radars)
            {
                if (r == null || r.Inoperable.Value) continue;
                try
                {
                    if (on) { if (!r.IsOn.Value) r.Enable(false); }
                    else { if (r.IsOn.Value) r.Disable(); }
                    n++;
                }
                catch { }
            }
            return n;
        }

        /// <summary>目标相对本车的世界方位（度，北=0，东=90）。</summary>
        internal static float BearingTo(ObjectBase o)
        {
            var host = DirectGroundState.Host;
            if (host == null || o == null) return 0f;
            Vector3 d = o.transform.position - host.transform.position;
            return Mathf.Repeat(Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg + 360f, 360f);
        }

        internal static float DistanceToMeters(ObjectBase o)
        {
            var host = DirectGroundState.Host;
            if (host == null || o == null) return 0f;
            return Vector3.Distance(host.transform.position, o.transform.position) * DirectGroundState.UnitToMeters;
        }

        internal static float AltitudeToMeters(ObjectBase o)
        {
            var host = DirectGroundState.Host;
            if (host == null || o == null) return 0f;
            return (o.transform.position.y - host.transform.position.y) * DirectGroundState.UnitToMeters;
        }

        internal static float SpeedKmhOf(ObjectBase o)
        {
            try { return Mathf.Abs(o != null ? o._velocityInKnots : 0f) * 1.852f; }
            catch { return 0f; }
        }

        internal static float HeadingOf(ObjectBase o)
        {
            try { return o != null ? Mathf.Repeat(o.transform.eulerAngles.y + 360f, 360f) : 0f; }
            catch { return 0f; }
        }

        /// <summary>敌我识别文字（目标列表“敌我”列）。</summary>
        internal static string RelationLabel(ObjectBase o)
        {
            try
            {
                var host = DirectGroundState.Host;
                if (host == null || o == null || host._taskforce == null || o._taskforce == null)
                    return DirectGroundUiText.T("rel_unknown", "?");
                var rel = host._taskforce.RelationshipTo(o._taskforce);
                if (rel == RelationsState.Hostile) return DirectGroundUiText.T("rel_enemy", "敌");
                if (rel == RelationsState.Friendly) return DirectGroundUiText.T("rel_friend", "友");
                if (rel == RelationsState.Neutral) return DirectGroundUiText.T("rel_neutral", "中立");
            }
            catch { }
            return DirectGroundUiText.T("rel_unknown", "?");
        }

        /// <summary>机载搜索雷达的最大作用距离（米）。雷达图外圈使用该距离。</summary>
        internal static float RadarRangeMeters
        {
            get
            {
                var host = DirectGroundState.Host;
                if (host == null || host._obp == null) return 0f;
                float maxU = 0f;
                try
                {
                    maxU = Mathf.Max(maxU, MaxRangeOf(host._obp._airSearchRadars));
                    maxU = Mathf.Max(maxU, MaxRangeOf(host._obp._surfaceSearchRadars));
                }
                catch { }
                return maxU > 0.001f ? maxU * DirectGroundState.UnitToMeters : 0f;
            }
        }

        private static float MaxRangeOf(List<SensorSystemRadar> radars)
        {
            float maxU = 0f;
            if (radars == null) return maxU;
            foreach (var r in radars)
            {
                if (r == null || r._radar == null || r._radar._rp == null) continue;
                float u = r._radar._rp._maxRange;
                if (u > maxU) maxU = u;
            }
            return maxU;
        }

        /// <summary>雷达天线当前世界朝向（度，北=0）。用于雷达图上的 RPM 扫描线。</summary>
        internal static bool TryGetSweepYaw(out float yawDeg)
        {
            yawDeg = 0f;
            var host = DirectGroundState.Host;
            if (host == null || host._obp == null) return false;
            try
            {
                if (TrySweepYaw(host._obp._airSearchRadars, out yawDeg)) return true;
                if (TrySweepYaw(host._obp._surfaceSearchRadars, out yawDeg)) return true;
            }
            catch { }
            return false;
        }

        private static bool TrySweepYaw(List<SensorSystemRadar> radars, out float yawDeg)
        {
            yawDeg = 0f;
            if (radars == null) return false;
            foreach (var r in radars)
            {
                if (r == null) continue;
                try
                {
                    var mo = r.getRadarMountObject();
                    if (mo != null)
                    {
                        yawDeg = mo.transform.eulerAngles.y;
                        return true;
                    }
                    if (r.ScanPeriodSeconds > 0.01f)
                    {
                        yawDeg = Mathf.Repeat(Time.unscaledTime * 360f / r.ScanPeriodSeconds, 360f);
                        return true;
                    }
                }
                catch { }
            }
            return false;
        }

        /// <summary>目标 RCS（m²），用于雷达图短横线长度。无数据时返回 1。</summary>
        internal static float RcsOf(ObjectBase o)
        {
            try
            {
                if (o == null || o._sensorData == null) return 1f;
                float rcs = o._sensorData._maxRCS;
                if (rcs <= 0f) rcs = o._sensorData._minRCS;
                return rcs > 0f ? rcs : 1f;
            }
            catch { return 1f; }
        }

        /// <summary>Alt+C：雷达图视角（放大居中）。</summary>
        internal static void ToggleRadarView()
        {
            if (!HasSearchRadar)
            {
                DirectGroundState.Message(DirectGroundUiText.T("msg_no_search_radar"));
                return;
            }
            DirectGroundState.RadarViewOpen = !DirectGroundState.RadarViewOpen;
            if (DirectGroundState.RadarViewOpen && DirectGroundState.ScopeOpen)
                DirectGroundCamera.CloseScope();
            else if (!DirectGroundState.RadarViewOpen)
            {
                // 关闭雷达页：保留锁定，但释放 AIM（不再跟随目标），AIM 回到炮管实际指向
                DirectGroundState.LockAimFollow = false;
                var host = DirectGroundState.Host;
                Vector3 dir = DirectGroundWeapons.Main != null
                    ? DirectGroundWeapons.ForwardOf(DirectGroundWeapons.Main)
                    : (host != null ? host.transform.forward : Vector3.forward);
                if (dir.sqrMagnitude > 1e-6f) DirectGroundCamera.SetAimFromDir(dir);
            }
            DirectGroundState.Message(DirectGroundUiText.T(
                DirectGroundState.RadarViewOpen ? "msg_radar_view_on" : "msg_radar_view_off",
                DirectGroundState.RadarViewOpen ? "雷达图（Alt+C 退出）" : "退出雷达图"));
        }

        /// <summary>
        /// 雷达图双击目标线/点击列表行：执行与 Z 锁相同的锁定（同一份 LockTarget），
        /// 同样受传感器距离与炮塔限界约束；成功后 AIM 跟随目标、锁定框/提前量显示都是 Z 锁那套。
        /// </summary>
        internal static void LockFromRadar(ObjectBase o)
        {
            if (o == null || o.IsDestroyed) return;
            if (!InLockRange(o) || !DirectGroundWeapons.InTurretLimits(o.transform.position))
            {
                DirectGroundState.Message(DirectGroundUiText.T("msg_lock_failed"));
                return;
            }
            DirectGroundState.LockTarget = o;
            DirectGroundState.Lock = DirectGroundState.LockPhase.Locked;
            DirectGroundState.LockAimFollow = true;
            CaptureLockAimOffset(o);
            DirectGroundState.RadarTarget = o;
            DirectGroundState.RadarTargetIndex = RadarContacts.IndexOf(o);
            DirectGroundState.Message(DirectGroundUiText.T("msg_locked") + " " + Name(o));
        }

        internal static void Tick(float dt)
        {
            var host = DirectGroundState.Host;
            if (host == null) return;
            if (Time.unscaledTime >= _nextRadarRefresh)
            {
                _nextRadarRefresh = Time.unscaledTime + 0.5f;
                RefreshRadarContacts(host);
            }
            TickLock(dt);
            UpdatePaint();
            UpdatePriorityPaint();
        }

        /// <summary>
        /// 锁定目标及其方位 ±30° 扇区内的接触：不走扫描延迟，每帧即时更新 PPI 位置。
        /// </summary>
        private static void UpdatePriorityPaint()
        {
            var locked = DirectGroundState.LockTarget;
            if (locked == null || locked.IsDestroyed) return;
            try
            {
                float lb = BearingTo(locked);
                float now = Time.unscaledTime;
                for (int i = 0; i < RadarContacts.Count; i++)
                {
                    var o = RadarContacts[i];
                    if (o == null || o.IsDestroyed) continue;
                    float b = BearingTo(o);
                    if (Mathf.Abs(Mathf.DeltaAngle(b, lb)) > 30f) continue;
                    PaintState st;
                    if (!Paint.TryGetValue(o, out st)) { st = new PaintState(); Paint[o] = st; }
                    // 即时扇区：位置每帧就是当前值，不参与运动矢量推算
                    st.Pos = o.transform.position;
                    st.Painted = true;
                    st.LastPaint = now;
                }
            }
            catch { }
        }

        /// <summary>
        /// 雷达 PPI 的“扫描绘制”：
        /// 每帧取雷达天线/扫描线角度，求出本帧扫过的方位弧；
        /// 接触的方位落在弧内时才把当前位置写入 PPI；否则保留上次扫到的位置。
        /// 这样整幅 PPI 的刷新率就是雷达 RPM。
        /// </summary>
        private static void UpdatePaint()
        {
            // 不要每帧算扫描弧：0.1s 一次足够（PPI 画面仍按扫描线扫到的方位更新）
            float now = Time.unscaledTime;
            if (now < _nextPaintCheck) return;
            _nextPaintCheck = now + 0.1f;

            SweepDriven = false;
            float yaw;
            if (!TryGetSweepYaw(out yaw))
            {
                _sweepInit = false;
                return;
            }
            SweepDriven = true;
            if (!_sweepInit)
            {
                _sweepInit = true;
                _lastSweepYaw = yaw;
                _lastSweepMoveTime = Time.unscaledTime;
                // 初始整幅先画一次，避免进游戏/开雷达页时 PPI 空白；之后只按扫描更新
                for (int i = 0; i < RadarContacts.Count; i++)
                {
                    var o = RadarContacts[i];
                    if (o == null || o.IsDestroyed) continue;
                    PaintState st;
                    if (!Paint.TryGetValue(o, out st)) { st = new PaintState(); Paint[o] = st; }
                    st.Pos = o.transform.position;
                    st.Painted = true;
                    st.LastPaint = Time.unscaledTime;
                }
                return;
            }

            float delta = Mathf.DeltaAngle(_lastSweepYaw, yaw);
            if (Mathf.Abs(delta) >= 0.02f) _lastSweepMoveTime = Time.unscaledTime;
            else if (Time.unscaledTime - _lastSweepMoveTime > 1.5f)
            {
                // 天线/扫描线不转（固定阵面等）：退回实时位置，避免画面永远不刷
                SweepDriven = false;
                _lastSweepYaw = yaw;
                return;
            }

            bool full = Mathf.Abs(delta) >= 179f; // 一帧跨了大半圈，按整圈处理
            bool ccw = delta < 0f;
            float span = Mathf.Abs(delta);
            float last = _lastSweepYaw;

            for (int i = 0; i < RadarContacts.Count; i++)
            {
                var o = RadarContacts[i];
                if (o == null || o.IsDestroyed) continue;
                PaintState st;
                if (!Paint.TryGetValue(o, out st)) { st = new PaintState(); Paint[o] = st; }
                bool swept;
                if (full) swept = true;
                else
                {
                    float bearing = BearingTo(o);
                    float rel = ccw ? Mathf.Repeat(last - bearing, 360f) : Mathf.Repeat(bearing - last, 360f);
                    swept = rel <= span;
                }
                if (swept)
                {
                    // 用上两次扫描到的位置算运动矢量，供两次扫描之间外推
                    float dt = st.Painted ? Time.unscaledTime - st.LastPaint : 0f;
                    Vector3 np = o.transform.position;
                    if (dt >= 0.05f) st.Vel = (np - st.Pos) / dt;
                    st.Pos = np;
                    st.Painted = true;
                    st.LastPaint = Time.unscaledTime;
                }
            }

            // 清理已销毁/已离开接触列表的绘制状态
            PaintDead.Clear();
            foreach (var kv in Paint)
            {
                var o = kv.Key;
                if (o == null || o.IsDestroyed || !RadarContacts.Contains(o)) PaintDead.Add(o);
            }
            for (int i = 0; i < PaintDead.Count; i++) Paint.Remove(PaintDead[i]);

            _lastSweepYaw = yaw;
        }

        /// <summary>PPI 绘制位置：扫描模式下返回上次扫到时的位置；未扫到返回 false。</summary>
        internal static bool TryGetPaint(ObjectBase o, out Vector3 worldPos)
        {
            worldPos = Vector3.zero;
            if (o == null || o.IsDestroyed || o.transform == null) return false;
            if (!SweepDriven)
            {
                worldPos = o.transform.position;
                return true;
            }
            PaintState st;
            if (!Paint.TryGetValue(o, out st) || !st.Painted) return false;
            // 下一次扫描更新前，按上两次算出的运动矢量继续移动（最多外推 6s）
            float dt = Time.unscaledTime - st.LastPaint;
            worldPos = dt > 0f ? st.Pos + st.Vel * Mathf.Min(dt, 6f) : st.Pos;
            return true;
        }

        private static float _nextLog;

        private static void RefreshRadarContacts(LandUnit host)
        {
            RadarContacts.Clear();
            if (!HasSearchRadar) { DirectGroundState.RadarTarget = null; DirectGroundState.RadarTargetIndex = -1; return; }
            try
            {
                AddRadarList(host._obp._airSearchRadars);
                AddRadarList(host._obp._surfaceSearchRadars);
                if (host._threats != null)
                    foreach (var t in host._threats) AddContact(host, t, force: true);
                // 去掉失效目标
                for (int i = RadarContacts.Count - 1; i >= 0; i--)
                    if (RadarContacts[i] == null || RadarContacts[i].IsDestroyed) RadarContacts.RemoveAt(i);
                if (DirectGroundState.RadarTarget != null && !RadarContacts.Contains(DirectGroundState.RadarTarget))
                {
                    DirectGroundState.RadarTarget = null;
                    DirectGroundState.RadarTargetIndex = -1;
                }
                if (Time.unscaledTime >= _nextLog)
                {
                    _nextLog = Time.unscaledTime + 3f;
                    int on = 0, total = 0;
                    if (host._obp._airSearchRadars != null) foreach (var r in host._obp._airSearchRadars) { total++; if (r != null && r.IsOn.Value) on++; }
                    if (host._obp._surfaceSearchRadars != null) foreach (var r in host._obp._surfaceSearchRadars) { total++; if (r != null && r.IsOn.Value) on++; }
                    DirectGroundDebug.Info("雷达接触: " + RadarContacts.Count + " 个, 搜索雷达开机 " + on + "/" + total);
                }
            }
            catch (Exception e) { DirectGroundDebug.Warn("雷达目标刷新异常: " + e.Message); }
        }

        private static void AddRadarList(List<SensorSystemRadar> radars)
        {
            if (radars == null) return;
            foreach (var r in radars)
            {
                if (r == null || r._detectedObjects == null) continue;
                foreach (var o in r._detectedObjects) AddContact(DirectGroundState.Host, o, force: false);
            }
        }

        private static void AddContact(LandUnit host, ObjectBase o, bool force)
        {
            if (o == null || o.IsDestroyed) return;
            if (o == host) return;
            if (RadarContacts.Contains(o)) return;
            RadarContacts.Add(o);
        }

        /// <summary>进入操控时自动打开对空/对海搜索雷达（默认它们是关的）。</summary>
        internal static void EnsureSearchRadarsOn()
        {
            var h = DirectGroundState.Host;
            if (h == null || h._obp == null) return;
            try
            {
                if (h._obp._airSearchRadars != null)
                    foreach (var r in h._obp._airSearchRadars)
                        if (r != null && !r.IsOn.Value) r.Enable(false);
                if (h._obp._surfaceSearchRadars != null)
                    foreach (var r in h._obp._surfaceSearchRadars)
                        if (r != null && !r.IsOn.Value) r.Enable(false);
            }
            catch (Exception e) { DirectGroundDebug.Warn("自动开搜索雷达异常: " + e.Message); }
        }

        internal static void CycleRadarTarget()
        {
            if (!HasSearchRadar) { DirectGroundState.Message(DirectGroundUiText.T("msg_no_search_radar")); return; }
            if (RadarContacts.Count == 0) { DirectGroundState.Message(DirectGroundUiText.T("msg_no_contacts")); return; }
            int n = RadarContacts.Count;
            DirectGroundState.RadarTargetIndex = (DirectGroundState.RadarTargetIndex + 1) % n;
            DirectGroundState.RadarTarget = RadarContacts[DirectGroundState.RadarTargetIndex];
            DirectGroundState.Message(DirectGroundUiText.T("msg_radar_target") + " " + Name(DirectGroundState.RadarTarget));
        }

        internal static void ClearRadarTarget()
        {
            DirectGroundState.RadarTarget = null;
            DirectGroundState.RadarTargetIndex = -1;
        }

        // ---------------- Z 锁定 ----------------

        /// <summary>光电 Z 锁定最大距离（米）：所有带 Gun/CIWS 的单位即使没有传感器也能锁定。</summary>
        internal const float EoLockMeters = 4000f;

        internal static void StartLock()
        {
            // 已锁定（含锁定残骸）：再按 Z = 取消锁定
            if (DirectGroundState.Lock == DirectGroundState.LockPhase.Locked &&
                DirectGroundState.LockTarget != null)
            {
                ClearLock();
                DirectGroundState.Message(DirectGroundUiText.T("msg_lock_cleared", "已取消锁定"));
                return;
            }
            // Gun/CIWS 单位开放光电锁定：没有绑定传感器也允许（最远 EoLockMeters）
            if (!DirectGroundWeapons.AnyBoundSensors() && !DirectGroundWeapons.HasGunOrCiws)
            {
                DirectGroundState.Message(DirectGroundUiText.T("msg_no_bound_sensor"));
                return;
            }
            DirectGroundState.Lock = DirectGroundState.LockPhase.Acquiring;
            DirectGroundState.LockTimer = 0f;
            DirectGroundState.LockTarget = null;
            DirectGroundState.Message(DirectGroundUiText.T("msg_locking"));
        }

        internal static void ClearLock()
        {
            DirectGroundState.Lock = DirectGroundState.LockPhase.Idle;
            DirectGroundState.LockTarget = null;
            DirectGroundState.LockAimFollow = true;
        }

        private static void TickLock(float dt)
        {
            
            if (DirectGroundState.Lock == DirectGroundState.LockPhase.Idle) return;

            if (DirectGroundState.Lock == DirectGroundState.LockPhase.Acquiring)
            {
                DirectGroundState.LockTimer += dt;
                // 1 秒内只要范围内有单位，立即锁最近的；没有则 1 秒后失败
                ObjectBase best = FindLockCandidate();
                if (best != null)
                {
                    DirectGroundState.LockTarget = best;
                    DirectGroundState.Lock = DirectGroundState.LockPhase.Locked;
                    DirectGroundState.LockAimFollow = true;
                    CaptureLockAimOffset(best);
                    DirectGroundState.Message(DirectGroundUiText.T("msg_locked") + " " + Name(best));
                    try
                    {
                        var host = DirectGroundState.Host;
                        float d = host != null ? Vector3.Distance(host.transform.position, best.transform.position) : 0f;
                        DirectGroundDebug.Info("[锁定] " + Name(best) +
                            " 距离=" + (d * DirectGroundState.UnitToMeters).ToString("0") + "m" +
                            " 上限=" + (LockRangeUnity(best) * DirectGroundState.UnitToMeters).ToString("0") + "m");
                    }
                    catch { }
                }
                else if (DirectGroundState.LockTimer >= DirectGroundConfig.Loaded.LockTime)
                {
                    DirectGroundState.Lock = DirectGroundState.LockPhase.Idle;
                    DirectGroundState.LockTarget = null;
                    DirectGroundState.Message(DirectGroundUiText.T("msg_lock_failed"));
                }
                return;
            }

            // Locked：锁定后 AIM 跟随目标，保持屏幕相对位置（C 自由视角时不动 AIM）
            // 目标被击落时原版置 IsDestroyed=true，但残骸仍是同一对象继续下坠（直到落地/入水才销毁），
            // 这里对残骸继续跟随，锁定保持到对象真正销毁为止。
            var t = DirectGroundState.LockTarget;
            // 雷达界面内 AIM 跟随炮管实际指向，不让锁定偏移去拉 AIM
            if (t != null && !DirectGroundState.FreeLook &&
                DirectGroundState.LockAimFollow && !DirectGroundState.RadarViewOpen)
                ApplyLockAimOffset(t);
            bool wreck = t != null && t.IsDestroyed;
            // 残骸不再做距离/炮塔限界判定：传感器对已摧毁目标测距会失效，残骸下坠也可能短暂出界
            bool ok = t != null && (wreck ||
                      (InLockRange(t) && DirectGroundWeapons.InTurretLimits(t.transform.position)));
            if (!ok)
            {
                DirectGroundState.LockTarget = null;
                DirectGroundState.Lock = DirectGroundState.LockPhase.Idle;
                DirectGroundState.Message(DirectGroundUiText.T("msg_lock_lost"));
            }
        }

        private static void CaptureLockAimOffset(ObjectBase t)
        {
            if (t == null) return;
            Vector3 origin = CameraOrigin();
            Vector3 to = t.transform.position - origin;
            if (to.sqrMagnitude < 1e-4f) { DirectGroundState.LockAimOffsetYaw = 0f; DirectGroundState.LockAimOffsetPitch = 0f; return; }
            float yawT = Mathf.Atan2(to.x, to.z) * Mathf.Rad2Deg;
            float pitchT = -Mathf.Asin(Mathf.Clamp(to.normalized.y, -1f, 1f)) * Mathf.Rad2Deg;
            DirectGroundState.LockAimOffsetYaw = Mathf.Repeat(DirectGroundState.AimYaw - yawT + 180f, 360f) - 180f;
            DirectGroundState.LockAimOffsetPitch = DirectGroundState.AimPitch - pitchT;
        }

        private static void ApplyLockAimOffset(ObjectBase t)
        {
            if (t == null) return;
            Vector3 origin = CameraOrigin();
            Vector3 to = t.transform.position - origin;
            if (to.sqrMagnitude < 1e-4f) return;
            float yawT = Mathf.Atan2(to.x, to.z) * Mathf.Rad2Deg;
            float pitchT = -Mathf.Asin(Mathf.Clamp(to.normalized.y, -1f, 1f)) * Mathf.Rad2Deg;
            DirectGroundState.AimYaw = Mathf.Repeat(yawT + DirectGroundState.LockAimOffsetYaw + 180f, 360f) - 180f;
            DirectGroundState.AimPitch = Mathf.Clamp(pitchT + DirectGroundState.LockAimOffsetPitch, -80f, 70f);
        }

        private static Vector3 CameraOrigin()
        {
            var cam = DirectGroundCamera.MainCam;
            if (cam != null) return cam.transform.position;
            return DirectGroundState.Host != null ? DirectGroundState.Host.transform.position : Vector3.zero;
        }

        private static bool InLockRange(ObjectBase o)
        {
            var host = DirectGroundState.Host;
            if (host == null || o == null) return false;
            float dist = Vector3.Distance(host.transform.position, o.transform.position);
            // Gun/CIWS 光电锁定：最远 4km，不依赖雷达/传感器
            if (DirectGroundWeapons.HasGunOrCiws &&
                dist <= EoLockMeters * DirectGroundState.MetersToUnit)
                return true;
            float maxU = LockRangeUnity(o);
            if (maxU <= 0.01f) return false;
            return dist <= maxU;
        }

        /// <summary>
        /// 锁定距离：同时绑定多个传感器时取最远的那个。
        /// 雷达 → 该雷达对目标的探测距离；光学/红外 → 10km；
        /// 没有绑定传感器 → 配置 LockRangeKm。
        /// </summary>
        private static float LockRangeUnity(ObjectBase target)
        {
            bool anySensor = false;
            float bestU = -1f;
            try
            {
                foreach (var g in DirectGroundWeapons.Groups)
                {
                    if (g == null) continue;
                    foreach (var ws in g.Members)
                    {
                        var vwp = ws != null ? ws._vwp : null;
                        if (vwp == null || vwp._associatedSensors == null) continue;
                        foreach (var s in vwp._associatedSensors)
                        {
                            if (s == null || s.Inoperable.Value) continue;
                            anySensor = true;
                            if (s is SensorSystemRadar)
                            {
                                try
                                {
                                    var d = s.GetRange(target);
                                    if (d.Distance > 0.01f && !float.IsInfinity(d.Distance) && d.Distance < float.MaxValue * 0.5f)
                                        bestU = Mathf.Max(bestU, d.Distance);
                                }
                                catch { }
                            }
                            else
                            {
                                bestU = Mathf.Max(bestU, 10000f * DirectGroundState.MetersToUnit);
                            }
                        }
                    }
                }
            }
            catch { }
            if (anySensor) return bestU > 0.01f ? bestU : 0f;
            return Mathf.Max(1f, DirectGroundConfig.Loaded.LockRangeKm) * 1000f * DirectGroundState.MetersToUnit;
        }

        private static bool IsAmmo(ObjectBase o)
        {
            if (o == null) return false;
            try
            {
                // 只认导弹/炸弹/火箭弹；炮弹(Projectile)与其它武器一律过滤
                if (o._type == ObjectBase.ObjectType.Projectile) return false;
                var wb = o as WeaponBase;
                if (wb == null || wb._ap == null) return false;
                var t = wb._ap._type;
                return t == Ammunition.Type.Missile || t == Ammunition.Type.Bomb || t == Ammunition.Type.AerialRocket;
            }
            catch { }
            return false;
        }

        private static ObjectBase FindLockCandidate()
        {
            LockCandidates.Clear();
            var host = DirectGroundState.Host;
            if (host == null) return null;
            float cx = Screen.width * 0.5f, cy = Screen.height * 0.5f;
            float half = DirectGroundConfig.Loaded.LockBoxSize * 0.5f;
            var list = AllObjects();
            float bestScore = float.MaxValue;
            ObjectBase best = null;
            foreach (var o in list)
            {
                if (o == null || o.IsDestroyed || o == host) continue;
                // Z 锁定默认只锁空中单位与弹药（不锁地面/水面单位）
                bool air = false;
                try { air = o.isAirTarget(); } catch { }
                if (!air && !IsAmmo(o)) continue;
                if (!InLockRange(o)) continue;
                if (!DirectGroundWeapons.InTurretLimits(o.transform.position)) continue;
                Vector2 sp;
                if (!DirectGroundAim.Project(o.transform.position, out sp)) continue;
                if (Mathf.Abs(sp.x - cx) > half || Mathf.Abs(sp.y - cy) > half) continue;
                // 范围内最近的单位
                float score = Vector3.Distance(host.transform.position, o.transform.position);
                if (score < bestScore) { bestScore = score; best = o; }
            }
            return best;
        }

        private static List<ObjectBase> AllObjects()
        {
            var res = new List<ObjectBase>();
            try
            {
                var om = Singleton<ObjectsManager>.Instance;
                if (om != null)
                {
                    if (om._listOfAllObjects != null) res.AddRange(om._listOfAllObjects);
                    if (om._listOfAllUnits != null)
                        foreach (var u in om._listOfAllUnits) if (!res.Contains(u)) res.Add(u);
                }
            }
            catch { }
            return res;
        }

        internal static bool IsHostileTo(ObjectBase a, ObjectBase b)
        {
            try
            {
                if (a == null || b == null || a._taskforce == null || b._taskforce == null) return false;
                return a._taskforce.RelationshipTo(b._taskforce) == RelationsState.Hostile;
            }
            catch { return false; }
        }

        internal static string Name(ObjectBase o)
        {
            try { return o != null ? o.DisplayNameShort : "?"; }
            catch { return "?"; }
        }

        /// <summary>
        /// 锁定框/雷达列表显示的“单位类型”：
        /// 直升机固定“直升机”；固定翼优先用游戏飞机名称表里的 Type（战斗机/攻击机/轰炸机…）；
        /// 箔条不显示名称；其余单位按 舰船/潜艇/地面单位/导弹/炸弹。
        /// </summary>
        internal static string UnitKindName(ObjectBase o)
        {
            if (o == null) return DirectGroundUiText.T("kind_unknown", "目标");
            try
            {
                if (o.IsDestroyed) return DirectGroundUiText.T("kind_wreck", "残骸");
                if (o is Helicopter) return DirectGroundUiText.T("kind_heli", "直升机");
                // 箔条（对抗器材）不显示名称
                try { if (o._type == ObjectBase.ObjectType.Chaff) return ""; } catch { }
                if (o is Bomb) return DirectGroundUiText.T("kind_bomb", "炸弹");
                if (o is WeaponBase) return DirectGroundUiText.T("kind_missile", "导弹");
                if (o is Aircraft)
                {
                    // 固定翼：用 aircraft_names.ini 里该机型的 Type 译文
                    try
                    {
                        string type = o.TypeAbbreviation;
                        if (!string.IsNullOrEmpty(type) && type != "MISSING") return type;
                    }
                    catch { }
                    // 后备：按 UnitRoles
                    var roles = o._obp != null ? o._obp._unitRoles : null;
                    if (roles != null)
                    {
                        if (roles.Contains(ObjectBaseParameters.UnitRoles.Fighter)) return DirectGroundUiText.T("kind_fighter", "战斗机");
                        if (roles.Contains(ObjectBaseParameters.UnitRoles.Attack)) return DirectGroundUiText.T("kind_attack", "攻击机");
                        if (roles.Contains(ObjectBaseParameters.UnitRoles.HeavyBomber)) return DirectGroundUiText.T("kind_hbomber", "重型轰炸机");
                        if (roles.Contains(ObjectBaseParameters.UnitRoles.Bomber)) return DirectGroundUiText.T("kind_bomber", "轰炸机");
                        if (roles.Contains(ObjectBaseParameters.UnitRoles.SEAD)) return DirectGroundUiText.T("kind_sead", "防空压制机");
                        if (roles.Contains(ObjectBaseParameters.UnitRoles.AEW)) return DirectGroundUiText.T("kind_aew", "预警机");
                        if (roles.Contains(ObjectBaseParameters.UnitRoles.EW)) return DirectGroundUiText.T("kind_ew", "电子战机");
                        if (roles.Contains(ObjectBaseParameters.UnitRoles.MPA)) return DirectGroundUiText.T("kind_mpa", "巡逻机");
                        if (roles.Contains(ObjectBaseParameters.UnitRoles.Recon)) return DirectGroundUiText.T("kind_recon", "侦察机");
                    }
                    return DirectGroundUiText.T("kind_aircraft", "飞机");
                }
                if (o is Submarine) return DirectGroundUiText.T("kind_sub", "潜艇");
                if (o is Vessel) return DirectGroundUiText.T("kind_vessel", "舰船");
                if (o is LandUnit) return DirectGroundUiText.T("kind_land", "地面单位");
            }
            catch { }
            return DirectGroundUiText.T("kind_unknown", "目标");
        }
    }
}
