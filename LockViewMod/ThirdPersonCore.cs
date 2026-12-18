using System;
using SeaPower;
using UnityEngine;

namespace MoreCameraMod
{
    /// <summary>
    /// 驾驶第三人称追尾相机（2026-09-07 恢复重建）。只在 DirectFlight 驾驶且非第一人称时接管主相机。
    /// 多父级语义：按住 C 绕"基准自身轴(aim/机头)"做自由视角（偏航绕基准 up、俯仰绕正交轴）；
    /// F8 鼠标 pivot=世界（飞机滚转不影响镜头）；F9 键盘 pivot=机体，但按 C(及回弹)期间切 F8 式世界轴父级旋转。
    /// 滚轮/右键 FOV 走 MoreCameraCore.RequestFov（与第一人称同一套平滑缩放）。
    /// </summary>
    internal static class ThirdPersonCore
    {
        private static bool _dfOwningTried;
        private static System.Reflection.FieldInfo _dfOwningField;

        private static bool DfChaseOwning()
        {
            try
            {
                if (!_dfOwningTried)
                {
                    _dfOwningTried = true;
                    foreach (var asm in System.AppDomain.CurrentDomain.GetAssemblies())
                    {
                        if (asm.GetName().Name != "DirectFlightMod") continue;
                        var t = asm.GetType("DirectFlightMod.DirectFlightCamera", false);
                        if (t == null) return false;
                        _dfOwningField = t.GetField("Owning",
                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
                            | System.Reflection.BindingFlags.Static);
                        break;
                    }
                }
                return _dfOwningField != null && (bool)_dfOwningField.GetValue(null);
            }
            catch { return false; }
        }

        private static Quaternion _smRot;
        private static bool _inited;
        private static Vector3 _adj; // 相机本地偏移微调（米，Shift+WASDRF 沿 pivot 轴；退出/换宿主清零）

        private static bool _cvBaseSet;
        private static Vector3 _cvBase;
        private static bool _rmbZoomed;
        private static float _rmbRestoreFov = 60f;

        /// <summary>退出（兼容旧引用）。</summary>
        public static void Exit(bool manual)
        {
            ThirdPersonState.Active = false;
            ThirdPersonState.Host = null;
            _inited = false;
            _adj = Vector3.zero;
            _rmbZoomed = false;
        }

        /// <summary>每帧（Driver.Update）。驾驶追尾无需状态机，仅清 Active 残留。</summary>
        public static void TickAuto()
        {
            if (ThirdPersonState.Active)
            {
                ThirdPersonState.Active = false;
                _inited = false;
            }
        }

        /// <summary>读当前主相机实际 fieldOfView（右键放大基准）。</summary>
        private static float ReadMainFovLocal(CameraManager cm)
        {
            try
            {
                var cur = cm != null ? cm.getCurrentCamera() : null;
                var c = cur != null ? cur.getCamera() : null;
                if (c != null) return c.fieldOfView;
            }
            catch { }
            return MoreCameraConfig.Loaded.FpsFov;
        }

        /// <summary>调度链 Apply（CameraManager.OnLateUpdate postfix 内）：驾驶且非第一人称时接管相机追尾。</summary>
        public static void Apply(CameraManager cm)
        {
            if (DfChaseOwning()) return; // DirectFlight 自管追尾(UseDfChase)时让位
            bool piloted = PilotBridge.IsPiloting();
            bool mouseFlight = piloted && PilotBridge.MouseFlightActive();
            if (!piloted) return;
            if (FirstPersonState.Active) return; // 第一人称开 → 让位
            try
            {
                var cur = cm.getCurrentCamera();
                var camT = cur != null ? cur.getCameraTransform() : null;
                if (camT == null) return;
                if (CameraOpticalAnyMode.IsOpticalActive(cm)) return; // 光学镜头让位

                var host = PilotBridge.Piloted();
                if (host == null || host.transform == null) return;
                var cfg = MoreCameraConfig.Loaded;
                float dt = Mathf.Max(0.0001f, Time.unscaledDeltaTime);

                // 滚轮 FOV / 右键放大（第三人称，走 MoreCameraCore 接管体系）
                {
                    float wheel = Input.GetAxis("Mouse ScrollWheel");
                    if (Mathf.Abs(wheel) > 0.001f)
                    {
                        float fov = cm.CameraFOV * Mathf.Pow(MoreCameraConfig.Loaded.FovScrollSensitivity, -wheel);
                        MoreCameraCore.RequestFov(cm, Mathf.Clamp(fov, 0.1f, MoreCameraConfig.Loaded.LockFovMax));
                    }
                    if (cfg.FpsRmbZoom && cfg.FpsRmbZoomKey != KeyCode.None && Input.GetKey(cfg.FpsRmbZoomKey))
                    {
                        if (!_rmbZoomed) { _rmbZoomed = true; _rmbRestoreFov = ReadMainFovLocal(cm); }
                        MoreCameraCore.RequestFov(cm, Mathf.Clamp(_rmbRestoreFov / Mathf.Max(1.01f, cfg.FpsRmbZoomFactor), 0.1f, cfg.LockFovMax));
                    }
                    else if (_rmbZoomed)
                    {
                        _rmbZoomed = false;
                        MoreCameraCore.RequestFov(cm, Mathf.Clamp(_rmbRestoreFov, 0.1f, cfg.LockFovMax));
                    }
                }

                // 相机位置微调（Shift+WASDRF，沿 pivot 本地轴，米）
                {
                    if (cfg.CamMoveModifierHeld())
                    {
                        Vector3 loc = Vector3.zero;
                        if (cfg.FpsWalkForward != KeyCode.None && Input.GetKey(cfg.FpsWalkForward)) loc += Vector3.forward;
                        if (cfg.FpsWalkBack != KeyCode.None && Input.GetKey(cfg.FpsWalkBack)) loc -= Vector3.forward;
                        if (cfg.FpsWalkLeft != KeyCode.None && Input.GetKey(cfg.FpsWalkLeft)) loc -= Vector3.right;
                        if (cfg.FpsWalkRight != KeyCode.None && Input.GetKey(cfg.FpsWalkRight)) loc += Vector3.right;
                        if (cfg.FpsWalkUp != KeyCode.None && Input.GetKey(cfg.FpsWalkUp)) loc += Vector3.up;
                        if (cfg.FpsWalkDown != KeyCode.None && Input.GetKey(cfg.FpsWalkDown)) loc -= Vector3.up;
                        if (loc.sqrMagnitude > 0.0001f)
                            _adj += loc.normalized * (Mathf.Max(0.01f, cfg.ThirdPersonCamAdjustSpeed) * dt);
                    }
                }

                // ===== 按 C：临时自由转视线（多父级语义，绕 _cvBase 自身轴），松开快速平滑回中 =====
                bool lookKey = cfg.ThirdPersonLookAlt != KeyCode.None && Input.GetKey(cfg.ThirdPersonLookAlt);
                ThirdPersonState.OrbitHeld = lookKey;
                if (lookKey)
                {
                    // 不反转 Y（鼠标上推=视线抬）
                    ThirdPersonState.LookYaw += Input.GetAxis("Mouse X") * cfg.ThirdPersonLookSensitivity;
                    ThirdPersonState.LookPitch += Input.GetAxis("Mouse Y") * cfg.ThirdPersonLookSensitivity;
                    if (!_cvBaseSet)
                    {
                        // C 基准 = 按下 C 时的当前相机视轴（不是 aim/机头）。
                        // 按住 C 相机保持原方向；松开后才平滑转回 aim/机头。
                        _cvBase = camT != null ? camT.forward : host.transform.forward;
                        if (_cvBase.sqrMagnitude < 0.0001f) _cvBase = host.transform.forward;
                        _cvBase.Normalize();
                        _cvBaseSet = true;
                    }
                }
                else if (_cvBaseSet)
                {
                    // 2026-11-09 用户：松开 C 归位会绕好几圈 —— 累计偏航可能已转过 360° 的整数倍，
                    // 直接 MoveTowards(0) 会沿原路倒回好几圈。先折算到最近等效角（±180°）再回中，
                    // 视觉上方向不变（相差 360° 的整数倍 = 同一朝向），但只走最短路径。
                    ThirdPersonState.LookYaw = Mathf.Repeat(ThirdPersonState.LookYaw + 180f, 360f) - 180f;
                    ThirdPersonState.LookPitch = Mathf.Repeat(ThirdPersonState.LookPitch + 180f, 360f) - 180f;
                    float ret = 240f * Time.unscaledDeltaTime;
                    ThirdPersonState.LookYaw = Mathf.MoveTowards(ThirdPersonState.LookYaw, 0f, ret);
                    ThirdPersonState.LookPitch = Mathf.MoveTowards(ThirdPersonState.LookPitch, 0f, ret);
                    if (Mathf.Abs(ThirdPersonState.LookYaw) < 0.5f && Mathf.Abs(ThirdPersonState.LookPitch) < 0.5f)
                    {
                        ThirdPersonState.LookYaw = 0f;
                        ThirdPersonState.LookPitch = 0f;
                        _cvBaseSet = false;
                    }
                }

                Vector3 dir = host.transform.forward;
                if (_cvBaseSet)
                {
                    // 多父级：偏航/俯仰绕基准自身正交轴（轴随 aim/机头倾斜，不撞世界 up 万向锁）
                    Vector3 b = _cvBase;
                    Vector3 upP = Vector3.up - b * Mathf.Clamp(Vector3.Dot(Vector3.up, b), -1f, 1f);
                    if (upP.sqrMagnitude < 1e-6f)
                    {
                        Vector3 hu = host.transform.up - b * Mathf.Clamp(Vector3.Dot(host.transform.up, b), -1f, 1f);
                        if (hu.sqrMagnitude > 1e-6f) upP = hu;
                        else
                        {
                            Vector3 hr = host.transform.right - b * Mathf.Clamp(Vector3.Dot(host.transform.right, b), -1f, 1f);
                            upP = hr.sqrMagnitude > 1e-6f ? hr : Vector3.Cross(b, Vector3.forward);
                        }
                    }
                    upP.Normalize();
                    Vector3 rP = Vector3.Cross(b, upP).normalized;
                    Quaternion lr = Quaternion.AngleAxis(ThirdPersonState.LookYaw, upP)
                                  * Quaternion.AngleAxis(ThirdPersonState.LookPitch, rP);
                    dir = (lr * b).normalized;
                }

                const float m2unit = 1f / 67.2f;
                Vector3 targetPos;
                Quaternion targetRot;
                Vector3 aimD = PilotBridge.AimDir();
                if (aimD.sqrMagnitude < 0.0001f) aimD = dir;
                aimD.Normalize();
                Vector3 viewDir = _cvBaseSet ? dir : aimD;
                Quaternion pivotRot;
                if (mouseFlight)
                {
                    // F8 鼠标：pivot 世界旋转；视线近垂直 up 退回机体 up/right
                    Vector3 upW = Vector3.up;
                    if (Mathf.Abs(Vector3.Dot(viewDir, upW)) > 0.92f) upW = host.transform.up;
                    if (Mathf.Abs(Vector3.Dot(viewDir, upW)) > 0.92f) upW = host.transform.right;
                    pivotRot = Quaternion.LookRotation(viewDir, upW)
                             * Quaternion.AngleAxis(1.5f, Vector3.right);
                }
                else
                {
                    // F9 键盘：平时 pivot 机体（滚转带镜头）；按 C 期间切 F8 式世界轴父级
                    Vector3 upV = host.transform.up;
                    Vector3 rV = host.transform.right;
                    if (_cvBaseSet)
                    {
                        upV = Vector3.up; rV = Vector3.right;
                        if (Mathf.Abs(Vector3.Dot(viewDir, upV)) > 0.92f) upV = host.transform.up;
                        if (Mathf.Abs(Vector3.Dot(viewDir, upV)) > 0.92f) upV = host.transform.right;
                    }
                    pivotRot = Quaternion.LookRotation(viewDir, upV)
                             * Quaternion.AngleAxis(1.5f, rV);
                }
                Vector3 camLocal = new Vector3(0f,
                                               cfg.ThirdPersonMouseHeight * m2unit,
                                               -cfg.ThirdPersonMouseBack * m2unit);
                targetPos = host.transform.position + pivotRot * camLocal
                            + pivotRot * (_adj * m2unit);
                targetRot = pivotRot;

                // 旋转平滑（ChaseCamSmooth；0=刚性）
                if (!_inited)
                {
                    _smRot = targetRot;
                    _inited = true;
                }
                else if (cfg.ChaseCamSmooth > 0.001f)
                {
                    float alpha = 1f - Mathf.Exp(-dt * Mathf.Max(1f, cfg.ChaseCamSmooth));
                    _smRot = Quaternion.Slerp(_smRot, targetRot, alpha);
                }
                else
                {
                    _smRot = targetRot;
                }

                camT.position = targetPos;
                camT.rotation = _smRot;
            }
            catch (Exception e)
            {
                MoreCameraDebug.Info("MoreCamera: 第三人称 Apply 异常: " + e);
            }
        }
    }
}
