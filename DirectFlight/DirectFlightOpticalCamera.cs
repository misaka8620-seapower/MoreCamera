using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// 直升机光学镜头（2026-12-06 用户）：
    ///   - 相机放在直升机**视觉传感器**位置（无传感器则机头附近）；
    ///   - 不渲染本机（隐藏本机所有 Renderer，退出恢复）；
    ///   - 满屏炮镜式，鼠标自由转动视线，不受机头 AIM 控制（没有 AIM 点）；
    ///   - 滚轮变倍；F 管 Focus 点/稳定器，飞机继续用 WASDQE 飞。
    /// </summary>
    internal static class DirectFlightOpticalCamera
    {
        private static bool _open;
        private static Helicopter _host;
        private static Vector3 _dir = Vector3.forward;
        private static float _yawDeg, _pitchDeg;       // 原始鼠标偏置
        private static float _yawSmooth, _pitchSmooth; // 平滑后偏置（Focus/PointLock 用）
        // 无 Focus 自由视角：目标方向 + 平滑方向
        private static Vector3 _targetDir = Vector3.forward;
        private static Vector3 _smoothDir = Vector3.forward;
        // 动目标相对偏置：目标 + 平滑（MovingOffset 存平滑值）
        private static float _moveYawTarget, _movePitchTarget;
        private static bool _wasFocusLocked, _wasMoving;
        // 焦点锁定鼠标扫视：固定射线原点，避免机体移动把焦点带着走
        private static bool _slewActive;
        private static Vector3 _slewOrigin;
        private static Vector3 _slewTargetDir = Vector3.forward;
        private static Vector3 _slewDir = Vector3.forward;
        private static float _lastSlewMouseT;
        // 无 Focus 时的自动地面稳定点：鼠标停下后锁住地面/海面那个点，机体怎么动都指回它
        private static Vector3 _stabPoint;
        private static bool _stabValid;
        // 相机实际朝向的平滑（防小鼠标输入直接让画面跳一步）
        private static Quaternion _camRot;
        private static bool _camRotInit;
        private static int _camRotFrame = -1;
        private static float _baseFov = 60f;
        private static float _zoom = 4f, _zoomTarget = 4f;

        private static readonly List<Renderer> _hidden = new List<Renderer>();
        private static readonly List<bool> _hiddenEnabled = new List<bool>();

        private static FieldInfo _obpField;
        private static FieldInfo _sensorListField;
        private static SensorSystem _sensor;
        private static Helicopter _sensorHost;

        // 光学模式：白光是原始彩色画面，不带任何滤镜；热像/夜视才套滤镜（2026-12-06 用户）
        internal enum OpticalFilterMode { White, Thermal, Night }
        private static OpticalFilterMode _filterMode = OpticalFilterMode.White;
        internal static OpticalFilterMode FilterMode { get { return _filterMode; } }

        private static FullscreenShaderToggleCycle _filter;
        private static Material _filterMat;
        private static string _filterName;
        private static bool _filterOwned; // 热像调暗克隆材质，切换/关闭时销毁

        // AmplifyColor LUT 后备（原版 camera_overlays 滤镜缺失时，复制地面 mod 的热像后备）
        private static Component _amp;
        private static FieldInfo _fLut, _fBlend, _fExposure, _fUseVolumes, _fUseDepthMask;
        private static object _oldLut, _oldBlend, _oldExposure, _oldUseVolumes, _oldUseDepthMask;
        private static bool _ampSaved, _ampActive;
        private static Texture2D _grayLut, _greenLut;

        internal static bool IsOpen { get { return _open; } }
        internal static Vector3 Dir { get { return _dir; } }

        /// <summary>当前准星下的实际瞄准点：光学开用自动稳定点，否则用主相机中心射线落点。</summary>
        internal static Vector3 CurrentAimPoint(Helicopter h)
        {
            if (_open && _stabValid) return _stabPoint;
            Camera cam = DirectFlightHud.MainCam();
            Vector3 pos = cam != null ? cam.transform.position
                       : (h != null ? SensorPosition(h) : Vector3.zero);
            Vector3 dir = cam != null ? cam.transform.forward
                       : (h != null ? h.transform.forward : Vector3.forward);
            return AimPoint(pos, dir, h);
        }
        internal static float OffsetYawDeg { get { return _yawSmooth; } }
        internal static float OffsetPitchDeg { get { return _pitchSmooth; } }

        /// <summary>光学视线航向（0..360，供光学 HUD 顶部航向带）。</summary>
        internal static float HeadingDeg
        {
            get
            {
                float a = Mathf.Atan2(_dir.x, _dir.z) * Mathf.Rad2Deg;
                a %= 360f;
                if (a < 0f) a += 360f;
                return a;
            }
        }

        /// <summary>像相机 mod 一样挂 CameraManager.OnLateUpdate Postfix，保证光学相机写在游戏相机之后。</summary>
        internal static void ApplyPatch(Harmony h)
        {
            try
            {
                var m = AccessTools.Method(typeof(CameraManager), "OnLateUpdate");
                if (m == null)
                {
                    DirectFlightDebug.Info("DirectFlight: 未找到 CameraManager.OnLateUpdate，光学相机只能靠 Driver.LateUpdate");
                    return;
                }
                h.Patch(m, postfix: new HarmonyMethod(
                    typeof(DirectFlightOpticalCamera).GetMethod("CameraLatePostfix",
                        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)));
                DirectFlightDebug.Info("DirectFlight: 光学相机已挂 CameraManager.OnLateUpdate Postfix");
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 光学相机 Postfix 异常: " + e.Message); }
        }

        [HarmonyPriority(Priority.Low)] // 尽量排在其它相机后处理之后
        // 注意：OnLateUpdate 无参，补丁方法不能声明 CameraManager 形参——HarmonyX 会把它当成
        // 原方法的命名参数去找 “cm”，找不到就整方法 IL Compile Error；而且坏补丁会留在
        // Harmony 按方法全局共享的补丁表里，连带其它 mod 后续对 OnLateUpdate 的 Patch 全部失败。
        private static void CameraLatePostfix()
        {
            try
            {
                if (DirectFlightFocus.OpticalActive && DirectFlightState.Heli != null)
                    Apply();
            }
            catch { }
        }

        internal static void Open(Helicopter h)
        {
            try
            {
                if (_open) return;
                if (h == null || h.transform == null) return;
                _host = h;
                var cfg = DirectFlightConfig.Loaded;
                Camera cam = DirectFlightHud.MainCam();
                // 机体稳定：初始视线 = 机体正前方；鼠标只给相对机体的偏置
                _yawDeg = 0f;
                _pitchDeg = 0f;
                _yawSmooth = 0f;
                _pitchSmooth = 0f;
                _targetDir = _smoothDir = h.transform.forward;
                _moveYawTarget = _movePitchTarget = 0f;
                _wasFocusLocked = false;
                _wasMoving = false;
                _slewActive = false;
                _camRotInit = false;
                _camRotFrame = -1;
                _dir = h.transform.forward;
                _baseFov = cam != null ? Mathf.Max(1f, cam.fieldOfView) : 60f;
                float min = Mathf.Max(1f, cfg != null ? cfg.HeliOpticalZoomMin : 1f);
                float max = Mathf.Max(min + 0.01f, cfg != null ? cfg.HeliOpticalZoomMax : 12f);
                float z = cfg != null ? cfg.HeliOpticalZoom : 4f;
                _zoom = _zoomTarget = Mathf.Clamp(z, min, max);
                _sensor = FindSensor(h);
                _sensorHost = h;
                // 没有 Focus 时，打开光学应从机头朝向开始（不是当前第三人称镜头方向）
                _stabPoint = AimPoint(SensorPosition(h), h.transform.forward, h);
                _stabValid = true;
                HideAircraft(true);
                _filterMode = OpticalFilterMode.White; // 默认白光：不套滤镜
                ClearFilter();
                DirectFlightThermalUnits.SetActive(false);
                _open = true;
                DirectFlightDebug.Info("DirectFlight: 光学镜头开（白光无滤镜，传感器位置，自由视角，×" + _zoom.ToString("0.0") + "）");
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 光学镜头开启异常: " + e.Message); }
        }

        /// <summary>N：白光（无滤镜）→ 热像（灰阶/黑白热）→ 夜视（LLLTV）→ 白光。</summary>
        internal static void CycleFilterMode()
        {
            if (!_open) return;
            _filterMode = _filterMode == OpticalFilterMode.White ? OpticalFilterMode.Thermal
                        : _filterMode == OpticalFilterMode.Thermal ? OpticalFilterMode.Night
                        : OpticalFilterMode.White;
            ApplyFilterForMode();
        }

        private static void ApplyFilterForMode()
        {
            if (_filterMode == OpticalFilterMode.White)
            {
                ClearFilter();
                DirectFlightThermalUnits.SetActive(false);
                DirectFlightDebug.Info("DirectFlight: 光学模式 白光（无滤镜）");
                return;
            }
            try
            {
                Camera cam = DirectFlightHud.MainCam();
                if (cam == null) return;
                RestoreAmplify();
                _filter = cam.GetComponent<FullscreenShaderToggleCycle>();
                if (_filter == null) _filter = cam.gameObject.AddComponent<FullscreenShaderToggleCycle>();
                string[] names = _filterMode == OpticalFilterMode.Thermal
                    ? new[] { "ROS - BHOT", "FLIR - BHOT", "ROS - WHOT", "FLIR - WHOT", "FLIR" }
                    : new[] { "LLLTV", "LLLTV-BW", "ROS - WHOT" };
                ReleaseOwnedMaterial();
                _filterMat = null; _filterName = null;
                for (int i = 0; i < names.Length; i++)
                {
                    Material m = LoadFilter(names[i]);
                    if (m != null) { _filterMat = m; _filterName = names[i]; break; }
                }
                // 热像：按地面 mod 同款调暗（克隆材质，不改游戏共享材质）
                if (_filterMat != null && _filterMode == OpticalFilterMode.Thermal)
                {
                    Material tuned = TuneGrayMaterial(_filterMat);
                    if (!ReferenceEquals(tuned, _filterMat))
                    {
                        _filterMat = tuned;
                        _filterOwned = true;
                    }
                }
                if (_filterMat != null)
                {
                    _filter.Configure(new[] { _filterMat }, new[] { _filterName }, 0, false, null);
                    DirectFlightThermalUnits.SetActive(_filterMode == OpticalFilterMode.Thermal);
                    DirectFlightDebug.Info("DirectFlight: 光学模式 " +
                        (_filterMode == OpticalFilterMode.Thermal ? "热像 " : "夜视 ") + _filterName);
                }
                else if (ApplyAmplify(cam, _filterMode == OpticalFilterMode.Night))
                {
                    // 原版滤镜缺失：用自制 AmplifyColor LUT（地面 mod 后备）
                    _filter = null;
                    _filterMat = null;
                    _filterName = null;
                    DirectFlightThermalUnits.SetActive(_filterMode == OpticalFilterMode.Thermal);
                    DirectFlightDebug.Info("DirectFlight: 光学模式 " +
                        (_filterMode == OpticalFilterMode.Thermal ? "热像（LUT 后备）" : "夜视（LUT 后备）"));
                }
                else
                {
                    _filterMode = OpticalFilterMode.White;
                    ClearFilter();
                    DirectFlightThermalUnits.SetActive(false);
                    DirectFlightDebug.Info("DirectFlight: 未找到光学滤镜材质，退回白光");
                }
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 光学滤镜异常: " + e.Message); }
        }

        internal static void Close()
        {
            if (!_open && _hidden.Count == 0) return;
            try
            {
                DirectFlightThermalUnits.SetActive(false);
                ClearFilter();
                HideAircraft(false);
                Camera cam = DirectFlightHud.MainCam();
                if (cam != null) cam.fieldOfView = Mathf.Clamp(_baseFov, 1f, 120f);
            }
            catch { }
            _open = false;
            _host = null;
            _sensor = null;
            DirectFlightDebug.Info("DirectFlight: 光学镜头关");
        }

        private static float SmoothK(DirectFlightConfig cfg)
        {
            float rate = cfg != null ? cfg.HeliOpticalSmoothRate : 18f;
            if (rate <= 0.01f) return 1f;
            return Mathf.Clamp01(1f - Mathf.Exp(-rate * Time.unscaledDeltaTime));
        }

        /// <summary>Driver.Update/直升机 Tick：鼠标自由转视线 + 滚轮变倍（不碰机头 AIM）。</summary>
        internal static void TickInput(Helicopter h)
        {
            try
            {
                if (!_open || h == null) return;
                var cfg = DirectFlightConfig.Loaded;
                if (cfg == null) return;
                bool frozen = cfg.LookFreezeKey != KeyCode.None && Input.GetKey(cfg.LookFreezeKey);
                bool focusLocked = DirectFlightFocus.Valid
                    && (DirectFlightFocus.Mode == FocusMode.PointLock
                        || DirectFlightFocus.Mode == FocusMode.MovingTarget);
                bool moving = DirectFlightFocus.Valid && DirectFlightFocus.Mode == FocusMode.MovingTarget;
                bool pointLock = DirectFlightFocus.Valid && DirectFlightFocus.Mode == FocusMode.PointLock;
                float k = SmoothK(cfg);
                bool mouseMoved = false;
                if (!frozen)
                {
                    // 放大后灵敏度按倍率缩小：36x 时只有 1x 的 1/36，便于精确瞄准
                    float sens = Mathf.Max(0.05f, cfg.HeliOpticalSensitivity)
                               / Mathf.Max(1f, _zoom);
                    float mx = Input.GetAxis("Mouse X") * sens;
                    float my = Input.GetAxis("Mouse Y") * sens;
                    mouseMoved = Mathf.Abs(mx) > 1e-4f || Mathf.Abs(my) > 1e-4f;
                    _yawDeg += mx;
                    _pitchDeg = Mathf.Clamp(_pitchDeg + my, -89f, 89f);

                    // 平滑后偏置：Focus/PointLock 用平滑值，画面不再一格一格跳
                    _yawSmooth = Mathf.LerpAngle(_yawSmooth, _yawDeg, k);
                    _pitchSmooth = Mathf.Lerp(_pitchSmooth, _pitchDeg, k);

                    // 动目标跟踪：Focus 粘在单位上；鼠标只改“相对单位的视角偏置”，同样平滑
                    if (moving)
                    {
                        if (!_wasMoving)
                        {
                            _moveYawTarget = DirectFlightFocus.MovingOffsetYaw;
                            _movePitchTarget = DirectFlightFocus.MovingOffsetPitch;
                        }
                        _moveYawTarget = Mathf.Repeat(_moveYawTarget + mx + 180f, 360f) - 180f;
                        _movePitchTarget = Mathf.Clamp(_movePitchTarget + my, -80f, 80f);
                        DirectFlightFocus.MovingOffsetYaw = Mathf.LerpAngle(
                            DirectFlightFocus.MovingOffsetYaw, _moveYawTarget, k);
                        DirectFlightFocus.MovingOffsetPitch = Mathf.Lerp(
                            DirectFlightFocus.MovingOffsetPitch, _movePitchTarget, k);
                    }
                    else if (pointLock)
                    {
                        // 点稳定：鼠标扫视期间用“按下鼠标那一刻的固定原点”求地面点，
                        // 机体移动不参与，因此瞄准点只跟鼠标走。
                        if (mouseMoved && !_slewActive)
                        {
                            _slewActive = true;
                            _slewOrigin = SensorPosition(_host);
                            Vector3 old = DirectFlightFocus.Pos;
                            Vector3 init = (old - _slewOrigin).sqrMagnitude > 1e-6f
                                ? (old - _slewOrigin).normalized
                                : (DirectFlightHud.MainCam() != null
                                    ? DirectFlightHud.MainCam().transform.forward : _dir);
                            _slewTargetDir = _slewDir = init;
                        }
                        if (mouseMoved)
                        {
                            Camera cam = DirectFlightHud.MainCam();
                            Vector3 t = _slewTargetDir;
                            if (cam != null)
                            {
                                t = Quaternion.AngleAxis(mx, cam.transform.up) * t;
                                t = Quaternion.AngleAxis(-my, cam.transform.right) * t;
                            }
                            _slewTargetDir = t.normalized;
                            _lastSlewMouseT = Time.unscaledTime;
                        }
                        if (_slewActive)
                        {
                            _slewDir = Vector3.Slerp(_slewDir, _slewTargetDir, k).normalized;
                            Vector3 p = AimPoint(_slewOrigin, _slewDir, _host);
                            DirectFlightFocus.Pos = p;
                            DirectFlightFocus.Unit = null;
                            if (!mouseMoved && Time.unscaledTime - _lastSlewMouseT > 0.15f)
                                _slewActive = false;
                        }
                    }
                }
                if (!pointLock) _slewActive = false;

                // 从 Focus 模式退到自由视角：用当前相机朝向接管，避免跳变
                if (!focusLocked && _wasFocusLocked)
                {
                    Camera cam0 = DirectFlightHud.MainCam();
                    Vector3 fwd = cam0 != null ? cam0.transform.forward : _dir;
                    _targetDir = _smoothDir = fwd.normalized;
                    Vector3 pos0 = SensorPosition(_host);
                    _stabPoint = AimPoint(pos0, _smoothDir, _host);
                    _stabValid = true;
                }

                // 无 Focus：目标方向由鼠标转，实际方向平滑逼近；平滑过程中重取地面稳定点
                if (!focusLocked)
                {
                    if (!frozen && mouseMoved)
                    {
                        Camera cam = DirectFlightHud.MainCam();
                        Vector3 t = _targetDir;
                        if (cam != null)
                        {
                            t = Quaternion.AngleAxis(Input.GetAxis("Mouse X") * Mathf.Max(0.05f, cfg.HeliOpticalSensitivity) / Mathf.Max(1f, _zoom), cam.transform.up) * t;
                            t = Quaternion.AngleAxis(-Input.GetAxis("Mouse Y") * Mathf.Max(0.05f, cfg.HeliOpticalSensitivity) / Mathf.Max(1f, _zoom), cam.transform.right) * t;
                        }
                        _targetDir = t.normalized;
                    }
                    float before = Vector3.Angle(_smoothDir, _targetDir);
                    _smoothDir = Vector3.Slerp(_smoothDir, _targetDir, k).normalized;
                    if (mouseMoved || before > 0.01f)
                    {
                        Vector3 pos = SensorPosition(_host);
                        _stabPoint = AimPoint(pos, _smoothDir, _host);
                        _stabValid = true;
                        _dir = _smoothDir;
                    }
                    else
                    {
                        // 空闲时让目标方向跟住当前相机，下一次鼠标从实际视线继续转，避免跳变
                        Camera camIdle = DirectFlightHud.MainCam();
                        if (camIdle != null) _targetDir = _smoothDir = camIdle.transform.forward;
                    }
                }
                _wasFocusLocked = focusLocked;
                _wasMoving = moving;

                if (focusLocked)
                {
                    // Focus 模式由 Focus.Tick 用偏移增量改点；此处只保持方向
                    _dir = (_host != null
                        ? (_host.transform.rotation * (Quaternion.Euler(-_pitchDeg, _yawDeg, 0f) * Vector3.forward))
                        : Vector3.forward).normalized;
                }
                float min = Mathf.Max(1f, cfg.HeliOpticalZoomMin);
                float max = Mathf.Max(min + 0.01f, cfg.HeliOpticalZoomMax);
                float wheel = Input.GetAxis("Mouse ScrollWheel");
                if (Mathf.Abs(wheel) > 0.001f)
                    _zoomTarget = Mathf.Clamp(_zoomTarget * Mathf.Pow(1.25f, wheel), min, max);
                // 右键：默认档 6x ⇄ 最大 36x（2026-12-06 用户）
                if (Input.GetMouseButtonDown(1))
                {
                    float low = Mathf.Clamp(cfg.HeliOpticalZoom, min, max);
                    _zoomTarget = _zoomTarget >= max * 0.95f ? low : max;
                }
                _zoom = Mathf.Lerp(_zoom, _zoomTarget, 1f - Mathf.Exp(-Time.unscaledDeltaTime * 10f));
            }
            catch { }
        }

        /// <summary>Driver.LateUpdate：写主相机位姿/倍率（帧尾，压过游戏相机）。</summary>
        internal static void Apply()
        {
            try
            {
                if (DirectFlightMissileView.ViewActive)
                {
                    DirectFlightMissileView.ApplyCamera();
                    return;
                }
                if (!_open) return;
                if (_host == null || _host.transform == null || _host.IsDestroyed)
                {
                    Close();
                    DirectFlightFocus.SetOpticalActive(false);
                    DirectFlightFocus.OpticalCam = null;
                    return;
                }
                Camera cam = DirectFlightHud.MainCam();
                if (cam == null) return;
                Vector3 pos = SensorPosition(_host);
                bool focusLock = DirectFlightFocus.Valid
                    && (DirectFlightFocus.Mode == FocusMode.PointLock
                        || DirectFlightFocus.Mode == FocusMode.MovingTarget);
                Quaternion pose;
                if (focusLock)
                {
                    Vector3 target = DirectFlightFocus.WorldPos;
                    if (DirectFlightFocus.Mode == FocusMode.MovingTarget)
                    {
                        // 动目标跟踪：相机 = 单位方向 + 鼠标相对偏置；Focus 仍粘在单位上
                        Vector3 toUnit = target - pos;
                        if (toUnit.sqrMagnitude > 1e-6f)
                        {
                            toUnit.Normalize();
                            Quaternion baseRot = _host.transform.rotation;
                            Quaternion off =
                                Quaternion.AngleAxis(DirectFlightFocus.MovingOffsetYaw, baseRot * Vector3.up)
                                * Quaternion.AngleAxis(-DirectFlightFocus.MovingOffsetPitch, baseRot * Vector3.right);
                            Vector3 viewDir = (off * toUnit).normalized;
                            pose = LockPose(pos + viewDir * 100f, pos, _host);
                            _stabPoint = AimPoint(pos, viewDir, _host);
                            _stabValid = true;
                        }
                        else pose = _host.transform.rotation;
                    }
                    else
                    {
                        // 焦点锁定：相机精确指向 Focus（Focus 点由鼠标扫视更新，已固定原点）
                        pose = LockPose(target, pos, _host);
                        _stabPoint = target;
                        _stabValid = true;
                    }
                }
                else
                {
                    if (!_stabValid)
                    {
                        // 首次进入：用当前相机视线在地面/海面取一个稳定点
                        Vector3 fwd = cam.transform.forward;
                        _stabPoint = AimPoint(pos, fwd, _host);
                        _stabValid = true;
                    }
                    // 无 Focus：锁定地面/海面稳定点，机体移动/爬升都指回该点
                    pose = LockPose(_stabPoint, pos, _host);
                }
                // 相机朝向再做一层平滑：鼠标轻动时画面是插值过去的，不会瞬间跳一步
                if (!_camRotInit)
                {
                    _camRot = pose;
                    _camRotInit = true;
                    _camRotFrame = Time.frameCount;
                }
                else if (Time.frameCount != _camRotFrame)
                {
                    float rate = DirectFlightConfig.Loaded != null
                        ? DirectFlightConfig.Loaded.HeliOpticalViewSmoothRate : 12f;
                    float vk = rate <= 0.01f ? 1f : Mathf.Clamp01(1f - Mathf.Exp(-rate * Time.unscaledDeltaTime));
                    _camRot = Quaternion.Slerp(_camRot, pose, vk);
                    _camRotFrame = Time.frameCount;
                }
                cam.transform.position = pos;
                cam.transform.rotation = _camRot;
                _dir = _camRot * Vector3.forward;
                cam.fieldOfView = Mathf.Clamp(_baseFov / Mathf.Max(1f, _zoom), 0.5f, 120f);
                MaintainHidden();
                MaintainFilter();
                DirectFlightThermalUnits.TickWhiteGlow(_filterMode == OpticalFilterMode.White);
                if (_filterMode == OpticalFilterMode.Thermal) DirectFlightThermalUnits.TickScan();
                var cm = Singleton<CameraManager>.Instance;
                if (cm != null) cm.OverrideFOV = true;
            }
            catch { }
        }

        // ================= 光学滤镜（灰阶 TV/热像） =================

        private static void ApplyFilter()
        {
            try
            {
                Camera cam = DirectFlightHud.MainCam();
                if (cam == null) return;
                _filter = cam.GetComponent<FullscreenShaderToggleCycle>();
                if (_filter == null) _filter = cam.gameObject.AddComponent<FullscreenShaderToggleCycle>();
                if (_filterMat == null)
                {
                    string[] names = { "FLIR - TV", "ROS - BHOT", "FLIR - BHOT", "ROS - WHOT", "FLIR" };
                    for (int i = 0; i < names.Length; i++)
                    {
                        Material m = LoadFilter(names[i]);
                        if (m != null) { _filterMat = m; _filterName = names[i]; break; }
                    }
                }
                if (_filterMat != null)
                {
                    _filter.Configure(new[] { _filterMat }, new[] { _filterName }, 0, false, null);
                    DirectFlightDebug.Info("DirectFlight: 光学滤镜 " + _filterName);
                }
                else DirectFlightDebug.Info("DirectFlight: 未找到光学滤镜材质，光学保持白光");
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 光学滤镜异常: " + e.Message); }
        }

        private static void MaintainFilter()
        {
            try
            {
                if (_ampActive) { ApplyAmplifyValues(); return; }
                if (_filter == null || _filterMat == null) return;
                var mats = _filter.fullscreenMaterials;
                if (mats == null || mats.Length != 1 || mats[0] != _filterMat)
                    _filter.Configure(new[] { _filterMat }, new[] { _filterName }, 0, false, null);
            }
            catch { }
        }

        private static void ClearFilter()
        {
            try { if (_filter != null) _filter.ClearOpticalConfiguration(); } catch { }
            RestoreAmplify();
            ReleaseOwnedMaterial();
            _filterMat = null;
            _filterName = null;
            _filter = null;
        }

        private static void ReleaseOwnedMaterial()
        {
            if (_filterOwned && _filterMat != null)
            {
                try { UnityEngine.Object.Destroy(_filterMat); } catch { }
            }
            _filterOwned = false;
        }

        /// <summary>地面 mod 同款热像调暗：克隆原版材质，Contrast×0.65、Brightness−0.10。</summary>
        private static Material TuneGrayMaterial(Material src)
        {
            if (src == null) return null;
            try
            {
                var m = new Material(src);
                m.name = src.name + " (DF dim)";
                bool tuned = false;
                if (m.HasProperty("_Contrast"))
                {
                    float c = m.GetFloat("_Contrast");
                    m.SetFloat("_Contrast", c * 0.65f);
                    tuned = true;
                }
                if (m.HasProperty("_Brightness"))
                {
                    float b = m.GetFloat("_Brightness");
                    m.SetFloat("_Brightness", b - 0.10f);
                    tuned = true;
                }
                if (!tuned)
                {
                    UnityEngine.Object.Destroy(m);
                    return src;
                }
                return m;
            }
            catch { return src; }
        }

        // ---------------- AmplifyColor LUT 后备（地面 mod 同款） ----------------

        private static bool ApplyAmplify(Camera cam, bool green)
        {
            try
            {
                Type t = FindType("AmplifyColorEffect") ?? FindType("AmplifyColorBase");
                if (t == null) return false;
                if (_amp == null) _amp = cam.GetComponent(t);
                if (_amp == null) return false;
                if (_fLut == null) _fLut = FindField(t, "LutTexture");
                if (_fBlend == null) _fBlend = FindField(t, "BlendAmount");
                if (_fExposure == null) _fExposure = FindField(t, "Exposure");
                if (_fUseVolumes == null) _fUseVolumes = FindField(t, "UseVolumes");
                if (_fUseDepthMask == null) _fUseDepthMask = FindField(t, "UseDepthMask");
                if (_fLut == null || _fBlend == null) return false;

                if (!_ampSaved)
                {
                    _oldLut = _fLut.GetValue(_amp);
                    _oldBlend = _fBlend.GetValue(_amp);
                    if (_fExposure != null) _oldExposure = _fExposure.GetValue(_amp);
                    if (_fUseVolumes != null) _oldUseVolumes = _fUseVolumes.GetValue(_amp);
                    if (_fUseDepthMask != null) _oldUseDepthMask = _fUseDepthMask.GetValue(_amp);
                    _ampSaved = true;
                }
                if (_grayLut == null) _grayLut = BuildLut(false);
                if (_greenLut == null) _greenLut = BuildLut(true);
                _fLut.SetValue(_amp, green ? (object)_greenLut : _grayLut);
                ApplyAmplifyValues();
                _ampActive = true;
                return true;
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: AmplifyColor LUT 应用失败: " + e.Message);
                return false;
            }
        }

        private static void ApplyAmplifyValues()
        {
            if (!_ampActive || _amp == null) return;
            try
            {
                if (_fBlend != null) _fBlend.SetValue(_amp, 1f);
                if (_fExposure != null) _fExposure.SetValue(_amp, 1f);
                if (_fUseVolumes != null) _fUseVolumes.SetValue(_amp, false);
                if (_fUseDepthMask != null) _fUseDepthMask.SetValue(_amp, false);
            }
            catch { }
        }

        private static void RestoreAmplify()
        {
            try
            {
                if (_ampActive && _amp != null && _ampSaved)
                {
                    if (_fLut != null) _fLut.SetValue(_amp, _oldLut);
                    if (_fBlend != null) _fBlend.SetValue(_amp, _oldBlend);
                    if (_fExposure != null) _fExposure.SetValue(_amp, _oldExposure);
                    if (_fUseVolumes != null) _fUseVolumes.SetValue(_amp, _oldUseVolumes);
                    if (_fUseDepthMask != null) _fUseDepthMask.SetValue(_amp, _oldUseDepthMask);
                }
            }
            catch { }
            _ampActive = false;
            _amp = null;
            _ampSaved = false;
        }

        private static Texture2D BuildLut(bool green)
        {
            var tex = new Texture2D(1024, 32, TextureFormat.RGBA32, false, false);
            tex.name = green ? "DF_ThermalGreenLut" : "DF_ThermalGrayLut";
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = UnityEngine.FilterMode.Bilinear;
            for (int b = 0; b < 32; b++)
                for (int g = 0; g < 32; g++)
                    for (int r = 0; r < 32; r++)
                    {
                        Color src = new Color(r / 31f, g / 31f, b / 31f, 1f);
                        float lum = 0.299f * src.r + 0.587f * src.g + 0.114f * src.b;
                        float v = 0.012f + 0.45f * Mathf.Pow(lum, 1.7f);
                        Color c = green
                            ? new Color(v * 0.12f, v, v * 0.16f, 1f)
                            : new Color(v, v, v, 1f);
                        tex.SetPixel(b * 32 + r, g, c);
                    }
            tex.Apply(false, false);
            return tex;
        }

        private static Type FindType(string name)
        {
            try
            {
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    var t = a.GetType(name, false);
                    if (t != null) return t;
                }
            }
            catch { }
            return null;
        }

        private static FieldInfo FindField(Type t, string name)
        {
            for (Type x = t; x != null; x = x.BaseType)
            {
                var f = x.GetField(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.NonPublic);
                if (f != null) return f;
            }
            return null;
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

        /// <summary>相机 mod 同款第一人称轴锁定姿态：forward 精确对目标，up/roll 跟随机体。</summary>
        private static Quaternion LockPose(Vector3 target, Vector3 pos, Helicopter h)
        {
            Quaternion baseRot = h != null ? h.transform.rotation : Quaternion.identity;
            Vector3 relWorld = target - pos;
            if (relWorld.sqrMagnitude < 1e-8f) return baseRot;
            Vector3 rel = Quaternion.Inverse(baseRot) * relWorld.normalized;
            float yaw = Mathf.Atan2(rel.x, rel.z) * Mathf.Rad2Deg;
            float pitch = Mathf.Clamp(-Mathf.Asin(Mathf.Clamp(rel.y, -1f, 1f)) * Mathf.Rad2Deg, -85f, 85f);
            Vector3 up = baseRot * Vector3.up;
            Vector3 right = baseRot * Vector3.right;
            Quaternion head = Quaternion.AngleAxis(yaw, up) * Quaternion.AngleAxis(pitch, right);
            return head * baseRot;
        }

        /// <summary>沿视线取地面/海面稳定点；没有命中就取 20km 远点。</summary>
        private static Vector3 AimPoint(Vector3 origin, Vector3 dir, Helicopter h)
        {
            float max = Mathf.Max(1f, DirectFlightFocus.MaxRangeUnity);
            try
            {
                Vector3 n = dir.sqrMagnitude > 1e-8f ? dir.normalized : Vector3.forward;
                var hits = Physics.RaycastAll(new Ray(origin, n), max, ~0, QueryTriggerInteraction.Ignore);
                if (hits != null && hits.Length > 0)
                {
                    Array.Sort(hits, (a, b) => a.distance.CompareTo(b.distance));
                    for (int i = 0; i < hits.Length; i++)
                    {
                        ObjectBase ob = hits[i].collider != null
                            ? hits[i].collider.GetComponentInParent<ObjectBase>() : null;
                        if (ob != null && ReferenceEquals(ob, h)) continue;
                        if (ob != null) continue; // 未开动目标跟踪：稳定点忽略单位
                        return hits[i].point;
                    }
                }
            }
            catch { }
            return origin + (dir.sqrMagnitude > 1e-8f ? dir.normalized : Vector3.forward) * max;
        }

        // ================= 传感器位置 =================

        private static SensorSystem FindSensor(Helicopter h)
        {
            try
            {
                if (_obpField == null) _obpField = AccessTools.Field(typeof(ObjectBase), "_obp");
                object obp = _obpField != null ? _obpField.GetValue(h) : null;
                if (obp == null) return null;
                if (_sensorListField == null) _sensorListField = AccessTools.Field(obp.GetType(), "_sensorSystems");
                var list = _sensorListField != null ? _sensorListField.GetValue(obp) as IEnumerable : null;
                if (list == null) return null;

                SensorSystem anyMount = null;
                foreach (object o in list)
                {
                    var s = o as SensorSystem;
                    if (s == null) continue;
                    bool visual = false;
                    try
                    {
                        string tn = s.GetType().Name;
                        visual = tn.IndexOf("Visual", StringComparison.OrdinalIgnoreCase) >= 0
                              || tn.IndexOf("Infrared", StringComparison.OrdinalIgnoreCase) >= 0
                              || tn.IndexOf("TV", StringComparison.OrdinalIgnoreCase) >= 0
                              || s._systemType == BaseSystem.SystemType.SensorVisual
                              || s._systemType == BaseSystem.SystemType.SensorPeriscope
                              || s._systemType == BaseSystem.SystemType.SensorInfrared;
                    }
                    catch { }
                    if (visual) return s;
                    if (anyMount == null && s._mountObject != null) anyMount = s;
                }
                return anyMount;
            }
            catch { return null; }
        }

        /// <summary>光学传感器世界位置（第三人称 Focus 的“虚拟光学镜头”起点）。</summary>
        internal static Vector3 SensorWorldPosition(Helicopter h)
        {
            if (h == null || h.transform == null) return Vector3.zero;
            try
            {
                if (_sensor == null || !ReferenceEquals(_sensorHost, h))
                {
                    _sensor = FindSensor(h);
                    _sensorHost = h;
                }
            }
            catch { }
            return SensorPosition(h);
        }

        private static Vector3 SensorPosition(Helicopter h)
        {
            try
            {
                if (_sensor != null)
                {
                    Vector3 p = _sensor.AimPointPosition;
                    if (p.sqrMagnitude > 1e-6f) return p;
                }
            }
            catch { }
            // 兜底：机头略前下方（视觉传感器大致位置）
            return h.transform.position
                 + h.transform.forward * (2f / 67.2f)
                 + h.transform.up * (0.6f / 67.2f);
        }

        // ================= 隐藏本机 =================

        /// <summary>光学隐藏本机时保留武器特效（粒子/拖尾），但旋翼/吹雪仍隐藏。</summary>
        private static bool KeepEffectRenderer(Renderer r)
        {
            if (r == null) return false;
            if (!(r is ParticleSystemRenderer || r is TrailRenderer)) return false;
            string n = r.gameObject != null ? r.gameObject.name.ToLowerInvariant() : "";
            if (n.Contains("rotor") || n.Contains("blur") || n.Contains("wash") || n.Contains("dust"))
                return false;
            return true;
        }

        /// <summary>游戏动画可能每帧把旋翼/挂架 Renderer 重新启用；光学期间持续压掉。</summary>
        private static void MaintainHidden()
        {
            for (int i = 0; i < _hidden.Count; i++)
            {
                Renderer r = _hidden[i];
                if (r != null && r.enabled) r.enabled = false;
            }
        }

        private static void HideAircraft(bool hide)
        {
            try
            {
                if (hide)
                {
                    _hidden.Clear();
                    _hiddenEnabled.Clear();
                    if (_host == null) return;
                    Renderer[] rs = _host.GetComponentsInChildren<Renderer>(true);
                    for (int i = 0; i < rs.Length; i++)
                    {
                        Renderer r = rs[i];
                        if (r == null) continue;
                        // 保留武器开火特效（枪口焰/曳光），否则光学视角里副武器开火看不到效果；
                        // 旋翼模糊/吹雪等仍隐藏。
                        if (KeepEffectRenderer(r)) continue;
                        _hidden.Add(r);
                        _hiddenEnabled.Add(r.enabled);
                        r.enabled = false;
                    }
                }
                else
                {
                    for (int i = 0; i < _hidden.Count; i++)
                    {
                        Renderer r = _hidden[i];
                        if (r == null) continue;
                        try { r.enabled = _hiddenEnabled[i]; } catch { }
                    }
                    _hidden.Clear();
                    _hiddenEnabled.Clear();
                }
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 光学隐藏本机异常: " + e.Message); }
        }
    }
}
