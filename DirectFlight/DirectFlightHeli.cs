using System;
using System.Reflection;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// 直升机直接操控 + **自定义简单气动**（2026-12-06 用户：原版直升机是拟态，俯仰/滚转不影响运动，必须重写）。
    ///
    /// 模型：
    ///   - 机体旋转：AIM（F8 鼠标）给出目标前向，P 控制机体俯仰/偏航角速度追 aim；
    ///     A/D 改变目标滚转角（目标保持，可手动改平）；W/S/Q/E 直接覆盖俯仰/偏航角速度。
    ///   - 运动：速度矢量惯性积分；旋翼推力沿**机体 up**（v*总距），加世界重力；
    ///     机体俯仰/滚转改变 up 方向 → 产生水平推力 → 俯仰/滚转真正影响运动。
    ///   - 水平/垂直分别空气阻力；速度上限；地表/海面钳制（不触发原版撞地自毁）。
    ///   - 跳过原版 Helicopter 的 applyCyclicForce/applyTorqueForce/applyLiftForce/
    ///     applyDirectionalForces/applyHoveringMovement（它们只做“拟态”位移/旋转）；
    ///     原版其余状态机/传感器/武器/旋翼动画/GeoPosition 更新照常。
    /// </summary>
    internal static class DirectFlightHeli
    {
        private static Vector3 _aim = Vector3.forward;
        private static Vector3 _vel;
        private static float _collective = 0.5f;
        private static float _pitchRate, _rollRate, _yawRate; // 实际角速度（一阶阻尼后）
        private static FieldInfo _velKnotsField;

        // 悬停模式（H）：自动俯仰/滚转刹车水平速度 + 起落百分比（带 0 点顿挫）
        internal static bool HoverMode;
        private static float _hoverClimb;     // -1..1
        private static bool _hoverDetent;     // 到 0 后等待松键
        internal static float HoverClimb { get { return _hoverClimb; } }

        // F 短按：设置/循环 Focus；长按：消除 Focus
        private static float _focusDownAt = -1f;
        private static bool _focusLongDone;

        // 喂给原版 FCS 的倾斜盘/尾桨杆量（原版自带倾斜盘动画，只需幅度）
        internal static float CycPitch, CycRoll, CycYaw, CollectiveNorm;

        /// <summary>总距 0..1（HUD 用）。</summary>
        internal static float Collective01 { get { return _collective; } }

        /// <summary>本机垂直速度 m/s（世界压缩单位 → 米）。</summary>
        internal static float VerticalSpeedMps { get { return _vel.y * DirectFlightGeo.MeterPerUnit; } }

        /// <summary>本机速度矢量（世界压缩单位/s；第三人称速度矢量指示用）。</summary>
        internal static Vector3 VelocityVec { get { return _vel; } }

        internal static void Enter(Helicopter h)
        {
            if (h == null || h.transform == null) return;
            var cfg = DirectFlightConfig.Loaded;
            _aim = h.transform.forward;
            _collective = cfg != null ? Mathf.Clamp01(cfg.HeliStartCollective) : 0.5f;
            CycPitch = CycRoll = CycYaw = 0f;
            CollectiveNorm = Mathf.Clamp((_collective - 0.5f) * 2f, -1f, 1f);
            _pitchRate = _rollRate = _yawRate = 0f;
            HoverMode = false;
            _hoverClimb = 0f;
            _hoverDetent = false;
            _focusDownAt = -1f;
            _focusLongDone = false;
            DirectFlightGroundSeeker.ResetOnSwitch();
            _vel = h.transform.forward * Mathf.Max(0f, h.getVelocityInUnity());

            try
            {
                h.GiveControl(h.getVelocityInKnots());
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 直升机 GiveControl 异常（回退直接置位）: " + e.Message);
                try { h.HasControl = true; h._hasControl = true; } catch { }
            }
            h._playerCommandOverride = true;
            h._hasControl = true;

            DirectFlightState.Heli = h;
            DirectFlightState.AimDir = _aim;
            DirectFlightState.ActiveThrottle = _collective;
            DirectFlightDebug.Info("DirectFlight: 进入直升机驾驶（自定义气动：AIM/WASDQE + 总距）");
        }

        internal static void Exit()
        {
            DirectFlightOpticalCamera.Close();
            DirectFlightFocus.SetOpticalActive(false);
            DirectFlightFocus.ClearPoint(); // 退出驾驶才删除 Focus
            DirectFlightFocus.OpticalCam = null;
            DirectFlightFocusMissiles.Reset();
            DirectFlightGroundSeeker.ResetOnSwitch();
            var h = DirectFlightState.Heli;
            if (h != null) DirectFlightWeapons.SetLaserOn(h, false);
            if (h != null)
            {
                // 不在这里把 HasControl 一律置 false：由 Pilot.Exit 恢复进入前的控制状态（AI 才能接管）
                try { h._playerCommandOverride = false; } catch { }
            }
            DirectFlightState.Heli = null;
            _vel = Vector3.zero;
            CycPitch = CycRoll = CycYaw = 0f;
            _pitchRate = _rollRate = _yawRate = 0f;
            HoverMode = false;
            _hoverClimb = 0f;
            _hoverDetent = false;
            _focusDownAt = -1f;
            _focusLongDone = false;
        }

        internal static void ToggleHover()
        {
            HoverMode = !HoverMode;
            _hoverClimb = 0f;
            _hoverDetent = false;
            DirectFlightDebug.Info("DirectFlight: 悬停模式 " + (HoverMode ? "开" : "关"));
        }

        /// <summary>每帧（Pilot.Tick 的直升机分支）：aim 积分 + 总距 + 目标滚转。</summary>
        internal static void Tick(Helicopter h)
        {
            try
            {
                var cfg = DirectFlightConfig.Loaded;
                if (cfg == null || h == null || h.transform == null) return;
                float dt = Mathf.Max(0.0001f, Time.unscaledDeltaTime);

                // ---- Focus 点：F 短按设置/循环；长按消除 ----
                if (cfg.FocusKey != KeyCode.None)
                {
                    if (Input.GetKeyDown(cfg.FocusKey))
                    {
                        _focusDownAt = Time.unscaledTime;
                        _focusLongDone = false;
                    }
                    if (Input.GetKey(cfg.FocusKey) && !_focusLongDone
                        && _focusDownAt >= 0f
                        && Time.unscaledTime - _focusDownAt >= cfg.FocusLongPressSec)
                    {
                        _focusLongDone = true;
                        DirectFlightFocus.ClearPoint();
                        DirectFlightDebug.Info("DirectFlight: 长按 Focus 键 → 消除 Focus");
                    }
                    if (Input.GetKeyUp(cfg.FocusKey))
                    {
                        if (!_focusLongDone && _focusDownAt >= 0f)
                        {
                            if (DirectFlightFocus.OpticalActive) DirectFlightFocus.CycleOpticalF(h);
                            else DirectFlightFocus.ThirdPersonF(h);
                        }
                        _focusDownAt = -1f;
                        _focusLongDone = false;
                    }
                }
                // 光学镜头：鼠标自由转视线（不碰机头 AIM/没有 AIM 点）+ 滚轮变倍
                // 先更新光学偏置，再让 Focus 稳定器判断“玩家是否在动光学”
                if (DirectFlightFocus.OpticalActive) DirectFlightOpticalCamera.TickInput(h);
                DirectFlightFocus.Tick(h);

                // ---- AIM：鼠标世界方向（F8 鼠标模式；F9 键盘模式不动 aim）----
                bool frozen = (cfg.LookFreezeKey != KeyCode.None && Input.GetKey(cfg.LookFreezeKey))
                              || DirectFlightCamera.OrbitHeld;
                // 光学视角：鼠标只动光学，不动机头（2026-12-06 用户）；机头由 WASDQE 手动控制
                if (DirectFlightState.MouseFlightActive && !frozen && !DirectFlightFocus.OpticalActive
                    && !DirectFlightMissileView.ViewActive)
                {
                    float mx = Input.GetAxis("Mouse X") * cfg.HeliAimSensitivity;
                    float my = Input.GetAxis("Mouse Y") * cfg.HeliAimSensitivity;
                    if (cfg.MouseFlightInvertY) my = -my;
                    Camera cam = DirectFlightHud.MainCam();
                    Vector3 upA = cam != null ? cam.transform.up : h.transform.up;
                    Vector3 rA = cam != null ? cam.transform.right : h.transform.right;
                    if (Mathf.Abs(mx) > 1e-5f) _aim = (Quaternion.AngleAxis(mx, upA) * _aim).normalized;
                    if (Mathf.Abs(my) > 1e-5f) _aim = (Quaternion.AngleAxis(-my, rA) * _aim).normalized;
                    float y = Mathf.Clamp(_aim.y, -0.9998f, 0.9998f);
                    Vector3 flat = new Vector3(_aim.x, 0f, _aim.z);
                    if (flat.sqrMagnitude < 1e-6f)
                    {
                        Vector3 f = h.transform.forward; flat = new Vector3(f.x, 0f, f.z);
                    }
                    if (flat.sqrMagnitude < 1e-6f) flat = Vector3.forward;
                    flat.Normalize();
                    _aim = (flat * Mathf.Sqrt(1f - y * y) + Vector3.up * y).normalized;
                }
                DirectFlightState.AimDir = _aim;

                // ---- 总距：普通模式 Shift 增 / Ctrl 减；悬停模式改为起落百分比 ----
                float up = (IsKey(cfg.ThrottleUp) || IsKey(cfg.ThrottleUpAlt)) ? 1f : 0f;
                float dn = (IsKey(cfg.ThrottleDown) || IsKey(cfg.ThrottleDownAlt)) ? 1f : 0f;
                if (HoverMode)
                {
                    if (_hoverDetent)
                    {
                        // 到 0 后必须先松开，再按下才能越过 0
                        if (up <= 0f && dn <= 0f) _hoverDetent = false;
                    }
                    else
                    {
                        float delta = (up - dn) * cfg.HeliHoverClimbRate * dt;
                        if (Mathf.Abs(delta) > 1e-6f)
                        {
                            float old = _hoverClimb;
                            float nw = Mathf.Clamp(old + delta, -1f, 1f);
                            if (old != 0f && (nw == 0f || (old > 0f && nw < 0f) || (old < 0f && nw > 0f)))
                            {
                                nw = 0f;
                                _hoverDetent = true; // 0 点顿挫：停止指令，等待重新按下
                            }
                            _hoverClimb = nw;
                        }
                    }
                    DirectFlightState.ActiveThrottle = _hoverClimb;
                }
                else
                {
                    _collective = Mathf.Clamp01(_collective + (up - dn) * cfg.HeliCollectiveRate * dt);
                    DirectFlightState.ActiveThrottle = _collective;
                }
                Vector3 aimLocal = h.transform.InverseTransformDirection(_aim);
                DirectFlightState.AimYawDeg = Mathf.Atan2(aimLocal.x, Mathf.Abs(aimLocal.z)) * Mathf.Rad2Deg;
                DirectFlightState.AimPitchDeg = Mathf.Asin(Mathf.Clamp(aimLocal.y, -1f, 1f)) * Mathf.Rad2Deg;

                // 每帧重申接管
                h._playerCommandOverride = true;
                h._hasControl = true;
                h.HasControl = true;
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 直升机 Tick 异常: " + e);
            }
        }

        /// <summary>固定帧（Harmony Prefix）：机体朝向 + 自定义速度/位置积分。</summary>
        internal static void FixedUpdate(Helicopter h)
        {
            try
            {
                var cfg = DirectFlightConfig.Loaded;
                if (cfg == null || h == null || h.transform == null) return;
                if (!DirectFlightState.IsActive || !ReferenceEquals(DirectFlightState.Heli, h)) return;
                float dt = Mathf.Max(0.0001f, GameTime.fixedDeltaTime);

                // ===== 姿态：普通模式全角度指向 AIM；悬停模式自动俯仰/滚转刹车水平速度 =====
                float maxRate = cfg.HeliRotateRateDeg;
                float pitchMax = Mathf.Min(maxRate, Mathf.Max(0.01f, cfg.HeliPitchRateCmdDeg));
                float yawMax = Mathf.Min(maxRate, Mathf.Max(0.01f, cfg.HeliYawRateCmdDeg));
                float rollIn = ((IsKey(cfg.RollLeft) ? 1f : 0f) - (IsKey(cfg.RollRight) ? 1f : 0f)) * cfg.HeliRollSign;

                float desPitch, desYaw, desRoll;
                if (HoverMode)
                {
                    Vector3 vloc = h.transform.InverseTransformDirection(_vel);
                    float pitchNow = Mathf.Asin(Mathf.Clamp(h.transform.forward.y, -1f, 1f)) * Mathf.Rad2Deg;
                    float bankNow = Mathf.Atan2(h.transform.right.y, h.transform.up.y) * Mathf.Rad2Deg;
                    float targetPitch = Mathf.Clamp(vloc.z * cfg.HeliHoverPitchPerSpeed,
                        -cfg.HeliHoverMaxAngle, cfg.HeliHoverMaxAngle);
                    float targetBank = Mathf.Clamp(vloc.x * cfg.HeliHoverRollPerSpeed,
                        -cfg.HeliHoverMaxAngle, cfg.HeliHoverMaxAngle);
                    // 抬头为正 → Unity +X 低头，所以取负；速度 0 时目标 0，自动回平
                    desPitch = Mathf.Clamp(-(targetPitch - pitchNow) * cfg.HeliHoverAttGain, -pitchMax, pitchMax);
                    desRoll = Mathf.Clamp((targetBank - bankNow) * cfg.HeliHoverAttGain, -maxRate, maxRate);
                    desYaw = 0f;
                    if (Mathf.Abs(rollIn) > 1e-4f) desRoll = rollIn * cfg.HeliRollRateCmdDeg; // A/D 超控
                }
                else
                {
                    Vector3 local = h.transform.InverseTransformDirection(DirectFlightState.AimDir);
                    float pitchErr = local.y; // 正弦
                    float latErr = Mathf.Atan2(local.x, Mathf.Max(Mathf.Abs(local.z), 0.001f)) * Mathf.Rad2Deg;
                    desPitch = Mathf.Clamp(-pitchErr * pitchMax, -pitchMax, pitchMax);
                    desYaw = Mathf.Clamp(latErr * (yawMax / 30f), -yawMax, yawMax);
                    float curRoll = Mathf.DeltaAngle(0f, h.transform.eulerAngles.z);
                    desRoll = Mathf.Abs(rollIn) > 1e-4f
                        ? rollIn * cfg.HeliRollRateCmdDeg
                        : -curRoll * cfg.HeliRollLevelGain;
                    desRoll = Mathf.Clamp(desRoll, -maxRate, maxRate);
                }

                // 键盘超控：W/S 俯仰、Q/E 偏航
                if (IsKey(cfg.PitchUp)) desPitch = -pitchMax;
                else if (IsKey(cfg.PitchDown)) desPitch = pitchMax;
                if (IsKey(cfg.YawLeft)) desYaw = -yawMax;
                else if (IsKey(cfg.YawRight)) desYaw = yawMax;
                desPitch *= cfg.HeliPitchSign;
                desYaw *= cfg.HeliYawSign;

                // 3) 一阶阻尼：实际角速度平滑跟随期望角速度，再转机体
                float k = Mathf.Clamp01(cfg.HeliRateResponse * dt);
                _pitchRate += (desPitch - _pitchRate) * k;
                _rollRate += (desRoll - _rollRate) * k;
                _yawRate += (desYaw - _yawRate) * k;
                h.transform.Rotate(new Vector3(_pitchRate, _yawRate, _rollRate) * dt, Space.Self);

                // 悬停：起落百分比 → 垂直速度目标 → 自动总距（0% 就是不升不降）
                if (HoverMode)
                {
                    float targetVv = _hoverClimb * cfg.HeliHoverClimbMps;
                    float vv = _vel.y * DirectFlightGeo.MeterPerUnit;
                    float err = targetVv - vv;
                    _collective = Mathf.Clamp01(_collective + err * cfg.HeliHoverClimbGain * dt);
                }

                // 4) 倾斜盘/尾桨杆量幅度（归一化，喂给原版 FCS 的倾斜盘/旋翼动画）
                CycPitch = Mathf.Clamp(desPitch / pitchMax, -1f, 1f);
                CycYaw = Mathf.Clamp(desYaw / yawMax, -1f, 1f);
                CycRoll = Mathf.Clamp(desRoll / Mathf.Max(1f, cfg.HeliRollRateCmdDeg), -1f, 1f);
                CollectiveNorm = Mathf.Clamp((_collective - 0.5f) * 2f, -1f, 1f);
                DirectFlightState.ActiveCommand = new Vector3(CycPitch, CycYaw, CycRoll);

                // ===== 运动：旋翼推力沿机体 up（总距） + 重力 + 惯性/阻力 =====
                float g = 9.81f / Mathf.Max(1f, DirectFlightGeo.MeterPerUnit); // 世界压缩单位/s²
                float thrustG = _collective * cfg.HeliThrustG;
                Vector3 accel = h.transform.up * (thrustG * g) + Vector3.down * g;
                _vel += accel * dt;

                float dh = Mathf.Clamp01(1f - cfg.HeliDragH * dt);
                float dv = Mathf.Clamp01(1f - cfg.HeliDragV * dt);
                _vel = new Vector3(_vel.x * dh, _vel.y * dv, _vel.z * dh);

                float maxU = cfg.HeliMaxSpeedKt * 0.0076554087f;
                if (_vel.magnitude > maxU) _vel = _vel.normalized * maxU;

                Vector3 pos = h.transform.position + _vel * dt;
                float surf = h.SurfaceHeightInUnity; // 海=0，陆地=地形高
                if (pos.y < surf + 0.01f)
                {
                    pos.y = surf + 0.01f;
                    if (_vel.y < 0f) _vel.y = 0f;
                }
                h.transform.position = pos;

                // 供武器/传感器/速度显示使用
                h._velocityInUnity = _vel.magnitude;
                h._velocityVecInUnity = _vel;
                try
                {
                    if (_velKnotsField == null) _velKnotsField = AccessTools.Field(typeof(Helicopter), "_velocityInKnots");
                    _velKnotsField?.SetValue(h, _vel.magnitude / 0.0076554087f);
                }
                catch { }
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 直升机 FixedUpdate 异常: " + e);
            }
        }

        /// <summary>V：开关光学视角（不控制机头；F 在光学视角里循环 Focus 稳定器模式）。</summary>
        internal static void ToggleOptical()
        {
            try
            {
                if (DirectFlightState.Heli == null) return;
                bool on = !DirectFlightFocus.OpticalActive;
                if (on)
                {
                    DirectFlightFocus.OpticalCam = DirectFlightHud.MainCam();
                    // 先初始化光学偏置（归零），再让 Focus 记录基准；否则 Focus.Tick 会拿旧偏置
                    // 差量去改 Focus 点，把已有 Focus 拉回机头方向。
                    DirectFlightOpticalCamera.Open(DirectFlightState.Heli);
                    DirectFlightFocus.SetOpticalActive(true);
                }
                else
                {
                    DirectFlightFocus.SetOpticalActive(false);
                    DirectFlightOpticalCamera.Close();
                    DirectFlightFocus.OpticalCam = null;
                }
                DirectFlightDebug.Info("DirectFlight: 直升机光学视角 " + (on ? "开" : "关"));
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 光学视角切换异常: " + e.Message); }
        }

        private static bool IsKey(KeyCode k)
        {
            return k != KeyCode.None && Input.GetKey(k);
        }
    }

    /// <summary>直升机 Harmony 挂载：跳过原版“拟态”移动方法，并在 OnFixedUpdate 前跑自定义气动。
    /// 全部手动挂载，任一方法缺失只打日志，不影响其它补丁。</summary>
    internal static class DirectFlightHeliControlsPatch
    {
        internal static void ApplyPatch(Harmony harmony)
        {
            try
            {
                var onFixed = AccessTools.Method(typeof(Helicopter), "OnFixedUpdate");
                if (onFixed != null)
                    harmony.Patch(onFixed, prefix: new HarmonyMethod(DirectFlightHeli_OnFixedPrefix.Method));
                else
                    DirectFlightDebug.Info("DirectFlight: 未找到 Helicopter.OnFixedUpdate，直升机自定义气动不会跑");

                string[] move =
                {
                    "applyCyclicForce", "applyTorqueForce", "applyLiftForce",
                    "applyDirectionalForces", "applyHoveringMovement"
                };
                int n = 0;
                foreach (string name in move)
                {
                    var m = AccessTools.Method(typeof(Helicopter), name);
                    if (m == null) { DirectFlightDebug.Info("DirectFlight: 未找到 Helicopter." + name); continue; }
                    harmony.Patch(m, prefix: new HarmonyMethod(DirectFlightHeli_SkipPrefix.Method));
                    n++;
                }

                // 原版 FCS：把倾斜盘/旋翼动画杆量设成我们的幅度（原版动画保留）
                var fcs = AccessTools.Method(typeof(HelicopterFlightControlSystem), "OnFixedUpdate");
                if (fcs != null)
                    harmony.Patch(fcs, prefix: new HarmonyMethod(DirectFlightHeliFcsPatch.Method));
                else
                    DirectFlightDebug.Info("DirectFlight: 未找到 HelicopterFlightControlSystem.OnFixedUpdate，倾斜盘动画不会跟随");

                DirectFlightDebug.Info("DirectFlight: 直升机自定义气动已挂载（OnFixedUpdate + 跳过原版移动 " + n + " 个 + FCS 倾斜盘幅度）");
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 直升机气动补丁异常: " + e.Message);
            }
        }
    }

    internal static class DirectFlightHeli_OnFixedPrefix
    {
        internal static readonly MethodInfo Method =
            typeof(DirectFlightHeli_OnFixedPrefix).GetMethod("Prefix", BindingFlags.NonPublic | BindingFlags.Static);

        private static void Prefix(Helicopter __instance)
        {
            if (DirectFlightState.IsActive && ReferenceEquals(DirectFlightState.Heli, __instance))
                DirectFlightHeli.FixedUpdate(__instance);
        }
    }

    internal static class DirectFlightHeli_SkipPrefix
    {
        internal static readonly MethodInfo Method =
            typeof(DirectFlightHeli_SkipPrefix).GetMethod("Prefix", BindingFlags.NonPublic | BindingFlags.Static);

        private static bool Prefix(Helicopter __instance)
        {
            // 被驾本机：跳过原版拟态移动；其它直升机照常
            return !(DirectFlightState.IsActive && ReferenceEquals(DirectFlightState.Heli, __instance));
        }
    }

    /// <summary>把我们的周期变距/总距幅度喂给原版 FCS（倾斜盘/旋翼动画是原版自带的），
    /// 只设 Target/Current，避免 FCS 再平滑回 AI 的目标值。</summary>
    internal static class DirectFlightHeliFcsPatch
    {
        internal static readonly MethodInfo Method =
            typeof(DirectFlightHeliFcsPatch).GetMethod("Prefix", BindingFlags.NonPublic | BindingFlags.Static);

        private static FieldInfo _cfbT, _cfbC, _clrT, _clrC, _torT, _torC, _pitT, _pitC;

        private static void Init()
        {
            var t = typeof(HelicopterFlightControlSystem);
            _cfbT = AccessTools.Field(t, "_normedCyclicFwdBackTarget");
            _cfbC = AccessTools.Field(t, "_normedCyclicFwdBackCurrent");
            _clrT = AccessTools.Field(t, "_normedCyclicLeftRightTarget");
            _clrC = AccessTools.Field(t, "_normedCyclicLeftRightCurrent");
            _torT = AccessTools.Field(t, "_normedTorqueTarget");
            _torC = AccessTools.Field(t, "_normedTorqueCurrent");
            _pitT = AccessTools.Field(t, "_normedPitchTarget");
            _pitC = AccessTools.Field(t, "_normedPitchCurrent");
        }

        private static void Prefix(HelicopterFlightControlSystem __instance)
        {
            try
            {
                if (!DirectFlightState.IsActive || !ReferenceEquals(DirectFlightState.Heli, __instance._baseObject)) return;
                if (_cfbT == null) Init();
                float cp = DirectFlightHeli.CycPitch;
                float cr = DirectFlightHeli.CycRoll;
                float cy = DirectFlightHeli.CycYaw;
                float co = DirectFlightHeli.CollectiveNorm;
                _cfbT?.SetValue(__instance, cp); _cfbC?.SetValue(__instance, cp);
                _clrT?.SetValue(__instance, cr); _clrC?.SetValue(__instance, cr);
                _torT?.SetValue(__instance, cy); _torC?.SetValue(__instance, cy);
                _pitT?.SetValue(__instance, co); _pitC?.SetValue(__instance, co);
            }
            catch { }
        }
    }
}
