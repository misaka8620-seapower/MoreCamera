using System;
using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    internal enum FocusMode
    {
        None,          // 无焦点
        NoStabilizer,  // 光学无稳定器（随飞机）
        PointLock,     // 焦点锁定（固定世界点；停稳后固定）
        MovingTarget   // 动目标锁定（跟随单位相对移动）
    }

    /// <summary>
    /// Focus 点（2026-12-06 用户）：
    ///   - 光学/武器的“实际瞄准方向”，不控制机头；最远 20km，对天就是 20km 外空中点。
    ///   - 第三人称 F：镜头中心射线；命中单位 → 绑定单位（动目标锁定）；否则固定命中点；
    ///     再按 F 重新指定。
    ///   - 光学视角 F 循环：无稳定器 → 焦点锁定（对准单位时再按 F 进动目标锁定；
    ///     对准地面/海面/空中非单位时再按 F 回无稳定器）→ 动目标锁定（再按 F 回焦点锁定）。
    ///   - 焦点锁定是稳定器模式：光学朝向可自由移动，停稳后固定点；动目标跟随单位相对移动，
    ///     直到按 F 退出。
    ///   - UI：红色 1:2 横向细框；动目标锁定时外框内十字 + 中心小同比例框。
    /// </summary>
    internal static class DirectFlightFocus
    {
        internal static FocusMode Mode = FocusMode.None;
        internal static bool Valid;
        internal static Vector3 Pos;          // PointLock 的固定世界点
        internal static ObjectBase Unit;      // MovingTarget 绑定的单位
        internal static bool OpticalActive;   // V 光学视角是否激活（V 实现后由它设置）
        internal static Camera OpticalCam;    // 光学视角相机（未设置则用主相机）

        // 光学稳定器：只看“鼠标偏置是否变化”，不看相机世界朝向。
        // 机体旋转会让相机跟着动，但焦点必须保持世界固定点（按 F 后稳定）。
        private static float _lastOptYaw, _lastOptPitch;

        // 动目标跟踪：Focus 粘在单位上，鼠标只改变“相对单位的视角偏置”
        internal static float MovingOffsetYaw, MovingOffsetPitch;
        // 焦点锁定：Focus 点固定，鼠标只改变“相对该点的视角偏置”（点稳定在移动鼠标时也生效）
        internal static float PointOffsetYaw, PointOffsetPitch;
        // 动目标：用“目标距离 + 准星偏移角”算出的平面差值（世界方向），
        // 武器最终瞄准点 = 目标位置 + 这个平面差值，再叠加提前量。
        // 第三人称必须按虚拟光学镜头（传感器→Focus）算，不能用会被玩家甩动的第三人称主镜头，
        // 否则副武器会跟着镜头走而不是跟锁定目标（2026-12-06 用户）。
        internal static Vector3 UnitAimOffsetWorld;
        internal static bool UnitAimValid;

        // ---- 第三人称“虚拟光学镜头连线”（用户选定保留）----
        internal static bool VirtualSightValid;
        internal static Vector3 VirtualSightOrigin;
        internal static Vector3 VirtualSightDir;
        internal static Vector3 UnitAimWorld
        {
            get
            {
                try
                {
                    if (Unit != null && Unit.transform != null && UnitAimValid)
                        return Unit.transform.position + UnitAimOffsetWorld;
                }
                catch { }
                return WorldPos;
            }
        }

        internal static Vector3 WorldPos
        {
            get
            {
                if (Mode == FocusMode.MovingTarget && Unit != null && Unit.transform != null)
                    return Unit.transform.position;
                return Pos;
            }
        }

        internal static float MaxRangeUnity
        {
            get
            {
                var cfg = DirectFlightConfig.Loaded;
                float km = cfg != null ? Mathf.Max(0.5f, cfg.FocusMaxRangeKm) : 20f;
                return km * 1000f / Mathf.Max(1f, DirectFlightGeo.MeterPerUnit);
            }
        }

        /// <summary>当前 Focus 对应的虚拟光学视线：传感器位置 → Focus 瞄准点（动目标用单位中心）。</summary>
        private static void UpdateVirtualSight(Helicopter h)
        {
            VirtualSightValid = false;
            if (!Valid || h == null || h.transform == null) return;
            try
            {
                Vector3 aim = WorldPos;
                Vector3 origin = DirectFlightOpticalCamera.SensorWorldPosition(h);
                Vector3 d = aim - origin;
                if (d.sqrMagnitude < 1e-6f) return;
                VirtualSightOrigin = origin;
                VirtualSightDir = d.normalized;
                VirtualSightValid = true;
            }
            catch { }
        }

        /// <summary>第三人称武器/激光使用的虚拟光学视线（光学开时不使用）。</summary>
        internal static bool TryGetVirtualSight(out Vector3 origin, out Vector3 dir)
        {
            origin = VirtualSightOrigin;
            dir = VirtualSightDir;
            if (!Valid || OpticalActive) return false;
            UpdateVirtualSight(DirectFlightState.Heli);
            if (!VirtualSightValid) return false;
            origin = VirtualSightOrigin;
            dir = VirtualSightDir;
            return true;
        }

        /// <summary>武器/激光的“光学视线”：光学开→真实光学相机；第三人称有 Focus→虚拟光学连线。</summary>
        internal static bool TryGetWeaponSight(out Vector3 origin, out Vector3 dir)
        {
            origin = Vector3.zero;
            dir = Vector3.zero;
            if (OpticalActive)
            {
                origin = DirectFlightOpticalCamera.SensorWorldPosition(DirectFlightState.Heli);
                dir = DirectFlightOpticalCamera.Dir;
                return dir.sqrMagnitude > 1e-6f;
            }
            return TryGetVirtualSight(out origin, out dir);
        }

        // 光学镜头限界：方位 ±80°（总 160°），上 35°，下 60°。
        internal const float OpticalYawDeg = 80f;
        internal const float OpticalUpDeg = 35f;
        internal const float OpticalDownDeg = 60f;
        // Focus 发射射界：内层，左右 ±13° 内允许发射（投影到光学镜头限界显示上）。
        internal const float FocusFireYawDeg = 13f;

        /// <summary>Focus 是否在 Focus 发射射界内（内层 ±13°，高低限用光学限界）；不在则禁止发射。</summary>
        internal static bool InLaunchLimits(ObjectBase host)
        {
            try
            {
                if (host == null || host.transform == null) return true;
                bool optical = DirectFlightOpticalCamera.IsOpen;
                if (!Valid && !optical) return true; // 没有 Focus 也不是光学：不限（激光导弹用视线直射）
                Vector3 dir = optical
                    ? DirectFlightOpticalCamera.Dir
                    : (WorldPos - host.transform.position);
                if (dir.sqrMagnitude < 1e-6f) return true;
                Vector3 loc = host.transform.InverseTransformDirection(dir.normalized);
                float yaw = Mathf.Atan2(loc.x, Mathf.Max(0.001f, loc.z)) * Mathf.Rad2Deg;
                float pitch = Mathf.Asin(Mathf.Clamp(loc.y, -1f, 1f)) * Mathf.Rad2Deg;
                return Mathf.Abs(yaw) <= FocusFireYawDeg
                    && pitch <= OpticalUpDeg && pitch >= -OpticalDownDeg;
            }
            catch { return true; }
        }

        private static Camera AimCam()
        {
            if (OpticalActive && OpticalCam != null) return OpticalCam;
            return DirectFlightHud.MainCam();
        }

        /// <summary>
        /// 第三人称 F：镜头中心射线设 Focus。
        /// 2026-12-06 用户：也要吸附动目标——先在镜头中心吸附锥（FocusSnapDeg 半角）内找最近单位，
        /// 找到就进动目标锁定；找不到才按原逻辑取射线落点做焦点锁定。
        /// </summary>
        internal static void ThirdPersonF(Helicopter h)
        {
            try
            {
                Camera cam = DirectFlightHud.MainCam();
                if (cam == null) return;

                var cfg = DirectFlightConfig.Loaded;
                float snapHalf = (cfg != null ? cfg.FocusSnapDeg : 0.5f) * 0.5f;
                float airHalf = (cfg != null ? cfg.FocusSnapAirDeg : 2.5f) * 0.5f;
                ObjectBase snapUnit = FindUnitInSnapCone(cam, h, snapHalf, airHalf);

                if (snapUnit != null && snapUnit.transform != null)
                {
                    Unit = snapUnit;
                    Pos = snapUnit.transform.position;
                    MovingOffsetYaw = MovingOffsetPitch = 0f;
                    PointOffsetYaw = PointOffsetPitch = 0f;
                    Valid = true;
                    Mode = FocusMode.MovingTarget;
                    UpdateVirtualSight(h);
                    ClearAircraftLock();
                    DirectFlightDebug.Info("DirectFlight: Focus 设置 → 动目标锁定（第三人称吸附，半角 "
                        + snapHalf.ToString("0.###") + "°） " + NameOf(snapUnit));
                    return;
                }

                ObjectBase unit;
                Vector3 pos = RayPoint(cam.transform.position, cam.transform.forward, h, out unit, true);
                Pos = pos;
                Unit = null;
                MovingOffsetYaw = MovingOffsetPitch = 0f;
                PointOffsetYaw = PointOffsetPitch = 0f;
                Valid = true;
                Mode = FocusMode.PointLock;
                UpdateVirtualSight(h);
                ClearAircraftLock(); // 创建 Focus → 解锁 Mouse4/飞机锁定（2026-12-06 用户）
                DirectFlightDebug.Info("DirectFlight: Focus 设置 → "
                    + (pos.y > 0.01f ? "地面/海面点" : "空中 20km 点") + "（第三人称，吸附锥内无单位）");
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: Focus 第三人称异常: " + e.Message); }
        }

        /// <summary>光学视角 F 循环。</summary>
        internal static void CycleOpticalF(Helicopter h)
        {
            try
            {
                switch (Mode)
                {
                    case FocusMode.None:
                    case FocusMode.NoStabilizer:
                        {
                            ObjectBase unit;
                            Pos = RayPoint(AimCam(), h, out unit, true); // 未开跟踪：忽略单位
                            Unit = null;
                            MovingOffsetYaw = MovingOffsetPitch = 0f;
                            PointOffsetYaw = PointOffsetPitch = 0f;
                            Valid = true;
                            Mode = FocusMode.PointLock;
                            _lastOptYaw = DirectFlightOpticalCamera.OffsetYawDeg;
                            _lastOptPitch = DirectFlightOpticalCamera.OffsetPitchDeg;
                            ClearAircraftLock(); // 创建 Focus → 解锁 Mouse4/飞机锁定（2026-12-06 用户）
                            DirectFlightDebug.Info("DirectFlight: Focus → 焦点锁定（固定点，忽略单位）");
                            break;
                        }
                    case FocusMode.PointLock:
                        {
                            // 打开动目标跟踪：吸附角标方框范围内最近的单位（不是鼠标再动去改）
                            Camera cam = AimCam();
                            ObjectBase unit = null;
                            if (cam != null)
                            {
                                var cfg0 = DirectFlightConfig.Loaded;
                                float snapHalf = (cfg0 != null ? cfg0.FocusSnapDeg : 0.5f) * 0.5f;
                                float airHalf = (cfg0 != null ? cfg0.FocusSnapAirDeg : 2.5f) * 0.5f;
                                unit = FindUnitInSnapCone(cam, h, snapHalf, airHalf);
                            }
                            if (unit != null)
                            {
                                Unit = unit;
                                Mode = FocusMode.MovingTarget;
                                Valid = true;
                                MovingOffsetYaw = MovingOffsetPitch = 0f;
                                PointOffsetYaw = PointOffsetPitch = 0f;
                                ClearAircraftLock(); // 创建 Focus → 解锁 Mouse4/飞机锁定（2026-12-06 用户）
                                DirectFlightDebug.Info("DirectFlight: Focus → 动目标锁定（方框内最近单位） " + NameOf(unit));
                            }
                            else
                            {
                                Unit = null;
                                Valid = false;
                                Mode = FocusMode.NoStabilizer;
                                DirectFlightDebug.Info("DirectFlight: Focus → 无稳定器");
                            }
                            break;
                        }
                    case FocusMode.MovingTarget:
                        {
                            // 退出动目标时不要跳回单位/原来的点：在当前光学视线落点上建立新的焦点
                            Unit = null;
                            MovingOffsetYaw = MovingOffsetPitch = 0f;
                            PointOffsetYaw = PointOffsetPitch = 0f;
                            Camera camNow = AimCam();
                            if (camNow != null)
                            {
                                ObjectBase u;
                                Pos = RayPoint(camNow.transform.position, camNow.transform.forward, h, out u, true);
                            }
                            Mode = FocusMode.PointLock;
                            Valid = true;
                            _lastOptYaw = DirectFlightOpticalCamera.OffsetYawDeg;
                            _lastOptPitch = DirectFlightOpticalCamera.OffsetPitchDeg;
                            ClearAircraftLock(); // Focus 仍是一个点 → 飞机锁定保持删除
                            DirectFlightDebug.Info("DirectFlight: Focus → 焦点锁定（退出动目标，保持当前视线）");
                            break;
                        }
                }
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: Focus 光学切换异常: " + e.Message); }
        }

        /// <summary>每帧：动目标跟随；焦点锁定在光学视角下按“停稳后固定”更新点。</summary>
        internal static void Tick(Helicopter h)
        {
            try
            {
                if (!Valid) { VirtualSightValid = false; return; }
                if (!OpticalActive) UpdateVirtualSight(h);
                if (Mode == FocusMode.MovingTarget)
                {
                    // 目标被摧毁也继续锁残骸（只要 transform 还在）；只有对象/transform 消失才转点锁定
                    if (Unit == null || Unit.transform == null)
                    {
                        if (Unit != null && Unit.transform != null) Pos = Unit.transform.position;
                        Unit = null;
                        Mode = FocusMode.PointLock;
                        DirectFlightDebug.Info("DirectFlight: 动目标对象消失 → 焦点固定在上次位置");
                    }
                    else UpdateUnitAimLocal();
                    return;
                }
                if (Mode == FocusMode.PointLock && OpticalActive)
                {
                    // 点稳定：Focus 世界点固定；鼠标只改相机相对该点的视角偏移
                    // （在 DirectFlightOpticalCamera.TickInput/Apply 中处理），不再重算 Pos。
                }
            }
            catch { }
        }

        /// <summary>删除 Focus 点（2026-12-06 用户：创建 Mouse4 锁定 → 删除 Focus）。
        /// 光学视角本身不关，只把 Focus 退回“无稳定器”。</summary>
        internal static void ClearPoint()
        {
            Valid = false;
            Unit = null;
            Pos = Vector3.zero;
            _lastOptYaw = 0f;
            _lastOptPitch = 0f;
            MovingOffsetYaw = MovingOffsetPitch = 0f;
            PointOffsetYaw = PointOffsetPitch = 0f;
            UnitAimValid = false;
            UnitAimOffsetWorld = Vector3.zero;
            VirtualSightValid = false;
            VirtualSightOrigin = Vector3.zero;
            VirtualSightDir = Vector3.zero;
            Mode = OpticalActive ? FocusMode.NoStabilizer : FocusMode.None;
        }

        /// <summary>创建 Focus 点后调用：解锁飞机侧的 Mouse4/绿框/IR/非IR 锁定。</summary>
        private static void ClearAircraftLock()
        {
            try { DirectFlightWeapons.ClearAircraftLock(); } catch { }
        }

        /// <summary>光学视角开关（V 实现后调用）。</summary>
        internal static void SetOpticalActive(bool on)
        {
            OpticalActive = on;
            if (on)
            {
                if (!Valid) Mode = FocusMode.NoStabilizer;
                _lastOptYaw = DirectFlightOpticalCamera.OffsetYawDeg;
                _lastOptPitch = DirectFlightOpticalCamera.OffsetPitchDeg;
                VirtualSightValid = false;
            }
            else
            {
                UpdateVirtualSight(DirectFlightState.Heli);
            }
            // 关闭光学镜头不删除 Focus 点（用户 2026-12-06）；只有退出驾驶/显式清点才删。
            // PointLock/MovingTarget 保留世界点/单位，第三人称仍可见、武器仍可用。
        }

        /// <summary>武器炮塔用：Focus 有效且在该武器射界内 → Focus 方向；否则镜头中心。</summary>
        internal static Vector3 TurretOrCameraDir(WeaponSystem ws, ObjectBase host, out bool fromFocus)
        {
            fromFocus = false;
            try
            {
                if (Valid && Mode != FocusMode.NoStabilizer)
                {
                    // 副武器基础方向用光学镜头焦点（动目标=单位中心+准星偏移 UnitAimWorld）
                    Vector3 fp = Mode == FocusMode.MovingTarget ? UnitAimWorld : WorldPos;
                    Vector3 to = fp - host.transform.position;
                    float dist = to.magnitude;
                    if (dist > 1e-4f)
                    {
                        // Focus 超出该副武器射程 → 不再跟 Focus，改跟镜头中心
                        float range = DirectFlightWeapons.WeaponMaxRangeUnity(ws);
                        bool inRange = range <= 1f || dist <= range;
                        Vector3 dir = to / dist;
                        if (inRange && InTurretLimits(ws, dir))
                        {
                            fromFocus = true;
                            return dir;
                        }
                    }
                }
            }
            catch { }
            Camera cam = DirectFlightHud.MainCam();
            return cam != null ? cam.transform.forward : host.transform.forward;
        }

        private static void UpdateUnitAimLocal()
        {
            UnitAimValid = false;
            UnitAimOffsetWorld = Vector3.zero;
            try
            {
                if (Unit == null || Unit.transform == null) return;
                // 视线源：光学开→真实光学相机；第三人称→虚拟光学镜头（传感器→Focus）。
                // 不能用 AimCam()（第三人称主镜头在机后且会随鼠标甩动），否则平面偏角跟着镜头变，
                // CIWS/Gun 就会“跟镜头走”而不是跟锁定目标（2026-12-06 用户）。
                if (!TryGetWeaponSight(out Vector3 sightOrigin, out Vector3 sightDir)) return;
                Vector3 tgt = Unit.transform.position;
                Vector3 toTgt = tgt - sightOrigin;
                float R = toTgt.magnitude;
                if (R < 1e-3f) return;
                Vector3 tgtDir = toTgt / R;
                // 准星方向在目标距离处的点，与目标中心求差，再投影到垂直视线的平面上
                Vector3 aimAtRange = sightOrigin + sightDir * R;
                Vector3 off = aimAtRange - tgt;
                off -= tgtDir * Vector3.Dot(off, tgtDir);
                UnitAimOffsetWorld = off;
                UnitAimValid = true;
            }
            catch { }
        }

        /// <summary>炮塔射界（参考地面 mod InTurretLimits）：_mountObject 局部方位/俯仰弧。无炮塔返回 false。</summary>
        internal static bool InTurretLimits(WeaponSystem ws, Vector3 worldDir)
        {
            try
            {
                var vwp = ws != null ? ws._vwp : null;
                if (vwp == null || vwp._mountObject == null) return false; // 没有炮塔 → 跟镜头中心
                Transform m = vwp._mountObject.transform;
                Vector3 local = m.InverseTransformDirection(worldDir);
                float horiz = Mathf.Sqrt(local.x * local.x + local.z * local.z);
                float bearing = Mathf.Atan2(local.x, local.z) * Mathf.Rad2Deg;
                float elev = Mathf.Atan2(local.y, Mathf.Max(0.0001f, horiz)) * Mathf.Rad2Deg;
                if (Mathf.Abs(vwp._arcBearingMax - vwp._arcBearingMin) > 1f
                    && (bearing < vwp._arcBearingMin || bearing > vwp._arcBearingMax)) return false;
                if (vwp._elevationArc != Vector2.zero
                    && (elev < vwp._elevationArc.x || elev > vwp._elevationArc.y)) return false;
                return true;
            }
            catch { return false; }
        }

        // ================= 射线 =================

        private static Vector3 RayPoint(Camera cam, Helicopter h, out ObjectBase unit, bool ignoreUnits = false)
        {
            unit = null;
            if (cam == null) return Vector3.zero;
            return RayPoint(cam.transform.position, cam.transform.forward, h, out unit, ignoreUnits);
        }

        private static Vector3 RayPoint(Vector3 origin, Vector3 dir, Helicopter h, out ObjectBase unit,
                                        bool ignoreUnits = false)
        {
            unit = null;
            float maxU = MaxRangeUnity;
            try
            {
                var hits = Physics.RaycastAll(new Ray(origin, dir), maxU, ~0, QueryTriggerInteraction.Ignore);
                if (hits != null && hits.Length > 0)
                {
                    Array.Sort(hits, (a, b) => a.distance.CompareTo(b.distance));
                    for (int i = 0; i < hits.Length; i++)
                    {
                        ObjectBase ob = UnitOf(hits[i].collider);
                        if (ob != null && ReferenceEquals(ob, h)) continue; // 跳过本机
                        if (ignoreUnits && ob != null) continue;            // 未开跟踪：忽略单位，继续打到地形
                        if (ob != null)
                        {
                            unit = ob;
                            return ob.transform.position;
                        }
                        return hits[i].point; // 地形/海面/建筑
                    }
                }
            }
            catch { }
            return origin + dir * maxU; // 天空/全被单位挡住：20km 外
        }

        private static ObjectBase RayUnit(Vector3 origin, Vector3 dir, Helicopter h)
        {
            ObjectBase unit;
            RayPoint(origin, dir, h, out unit);
            return unit;
        }

        /// <summary>
        /// 光学/第三人称吸附：在视线锥内找最靠近中心的单位。
        /// 2026-12-06 用户：飞机/直升机（空中目标）单独用更大的 `FocusSnapAirDeg` 锥；
        /// 地面仍用原来的 `FocusSnapDeg`。只改锥大小，不改角标框、不做碰撞体/模型计算。
        /// </summary>
        private static ObjectBase FindUnitInSnapCone(Camera cam, Helicopter h, float groundHalfDeg, float airHalfDeg)
        {
            try
            {
                if (cam == null) return null;
                var om = Singleton<ObjectsManager>.Instance;
                if (om == null) return null;
                float maxU = MaxRangeUnity;
                float gHalf = Mathf.Max(0.01f, groundHalfDeg);
                float aHalf = Mathf.Max(gHalf, airHalfDeg);
                ObjectBase best = null;
                float bestAng = Mathf.Max(gHalf, aHalf); // 地面/空中各自按自己的锥判，取角度最近者
                if (om.ListOfAllAIUnits != null)
                    ScanSnapCone(om.ListOfAllAIUnits, cam, h, maxU, gHalf, aHalf, ref best, ref bestAng);
                if (om.ListOfAllNonAIUnits != null)
                    ScanSnapCone(om.ListOfAllNonAIUnits, cam, h, maxU, gHalf, aHalf, ref best, ref bestAng);
                // 地面单位可能不在 AI/NonAI 表里（与 UnitNearOpticalSight 同款补扫）
                if (om._listOfAllObjects != null)
                    ScanSnapCone(om._listOfAllObjects, cam, h, maxU, gHalf, aHalf, ref best, ref bestAng);
                if (om._listOfAllUnits != null)
                    ScanSnapCone(om._listOfAllUnits, cam, h, maxU, gHalf, aHalf, ref best, ref bestAng);
                return best;
            }
            catch { return null; }
        }

        private static void ScanSnapCone(System.Collections.Generic.List<ObjectBase> list, Camera cam,
                                         Helicopter h, float maxU, float groundHalf, float airHalf,
                                         ref ObjectBase best, ref float bestAng)
        {
            try
            {
                Vector3 origin = cam.transform.position;
                Vector3 fwd = cam.transform.forward;
                for (int i = 0; i < list.Count; i++)
                {
                    ObjectBase t = list[i];
                    if (t == null || t.transform == null || t.IsDestroyed) continue;
                    if (ReferenceEquals(t, h)) continue;
                    Vector3 d = t.transform.position - origin;
                    float mag = d.magnitude;
                    if (mag < 1f || mag > maxU) continue;
                    float ang = Vector3.Angle(fwd, d);
                    bool air = false;
                    try { air = t.IsAirUnit; } catch { }
                    // 飞行器用更大的单独吸附锥；地面仍用原来的小锥。取角度最近者。
                    float half = air ? airHalf : groundHalf;
                    if (ang < half && ang < bestAng) { bestAng = ang; best = t; }
                }
            }
            catch { }
        }

        private static ObjectBase UnitOf(Collider c)
        {
            try
            {
                if (c == null) return null;
                var ob = c.GetComponentInParent<ObjectBase>();
                if (ob != null) return ob;
                Transform root = c.transform.root;
                return root != null ? root.GetComponentInChildren<ObjectBase>() : null;
            }
            catch { return null; }
        }

        private static string NameOf(ObjectBase o)
        {
            try { return o.DisplayNameShort; } catch { return "?"; }
        }
    }
}
