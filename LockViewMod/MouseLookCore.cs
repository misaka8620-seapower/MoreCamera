using System;
using SeaPower;
using UnityEngine;

namespace MoreCameraMod
{
    /// <summary>
    /// 鼠标旋转核心逻辑（独立功能，按 ToggleMouseLook（F7）或面板开关切换）：
    /// 鼠标移动控制头部旋转——第一人称开启时设置头部角度（相对宿主，FirstPersonCore 每帧重算成相机朝向，可自由偏航），
    /// 未开第一人称时直接叠加相机旋转 `cam.rotation = cam.rotation × Euler(Pitch,Yaw,0)`（任意模式）。
    /// 隐藏并锁定光标。若「线性摄像机」（旋转惯性）开启：旋转带惯性。
    /// 「平滑回中」（RecenterView 键 / 面板按钮）：把当前视角平滑带回正前方（Yaw/Pitch→0，偏航取最近 360° 倍数）。
    /// </summary>
    internal static class MouseLookCore
    {
        /// <summary>切换鼠标旋转开/关（按键与面板共用入口）。</summary>
        public static void Toggle()
        {
            // 锁定+第一人称同开时禁用（只能关不能开）
            if (!MouseLookState.Active && MoreCameraState.MouseOpsBlocked)
            {
                MoreCameraDebug.Info("MoreCamera: 鼠标旋转被禁用（锁定+第一人称同开）");
                return;
            }
            MouseLookState.Active = !MouseLookState.Active;
            if (MouseLookState.Active)
            {
                MouseLookState.YawVel = 0f;
                MouseLookState.PitchVel = 0f;
                // 非第一人称：开起点复位到正前方（独立加叠无稳定基线，带旧偏移重开会跳）。
                // 第一人称：Yaw/Pitch 每帧由 FirstPersonCore 重算成相机朝向，直接继承当前转头方向，
                // 不清零 → 开启瞬间不瞬移到正前方。
                if (!FirstPersonState.Active)
                {
                    MouseLookState.Yaw = 0f;
                    MouseLookState.Pitch = 0f;
                }
                MouseLookState.RecenterRequest = false;
                MoreCameraDebug.Info("MoreCamera: 鼠标旋转开启" + (FirstPersonState.Active ? "（第一人称，继承当前朝向）" : ""));
            }
            else
            {
                MouseLookState.RecenterRequest = false;
                RestoreCursor();
                MoreCameraDebug.Info("MoreCamera: 鼠标旋转关闭");
            }
        }

        /// <summary>
        /// 请求平滑回中（按键/面板调用）：把当前 Yaw/Pitch 平滑带回正前方；
        /// 第一人称中若 FOV 小于 FP 默认视野（处于放大状态，FOV 值小=放大）则同时平滑恢复到 cfg.FpsFov（默认 90），
        /// 大于等于默认（未放大/被拉宽）不动 FOV。视角已居中但 FOV 需要复位时仍触发（只复位 FOV）。
        /// 实际逐帧回中见 <see cref="StepRecenterIfRequested"/>（FP 由 FirstPersonCore 调、独立由 Apply 调）。
        /// </summary>
        public static void RequestRecenter()
        {
            if (!FirstPersonState.Active && !MouseLookState.Active)
            {
                MoreCameraDebug.Info("MoreCamera: 平滑回中需在鼠标旋转或第一人称中触发");
                return;
            }

            var cfg = MoreCameraConfig.Loaded;
            // FOV 复位仅第一人称（FOV 由本 mod 以 FpsFov 语义接管）；独立鼠标旋转不动原版 FOV
            bool fovReset = FirstPersonState.Active && ReadMainFov() < cfg.FpsFov - 0.05f;

            if (Mathf.Abs(MouseLookState.Yaw) < 0.5f && Mathf.Abs(MouseLookState.Pitch) < 0.5f && !fovReset)
                return; // 视角已居中且无需复位 FOV

            MouseLookState.RecenterRequest = true;
            if (fovReset)
            {
                var cm = MoreCameraCore.Camera();
                if (cm != null) MoreCameraCore.RequestFov(cm, cfg.FpsFov); // 平滑回 FP 默认视野
                MoreCameraDebug.Info($"MoreCamera: 请求平滑回中（附 FOV 复位 → {cfg.FpsFov}） yaw={MouseLookState.Yaw:F1} pitch={MouseLookState.Pitch:F1}");
            }
            else
            {
                MoreCameraDebug.Info($"MoreCamera: 请求平滑回中 yaw={MouseLookState.Yaw:F1} pitch={MouseLookState.Pitch:F1}");
            }
        }

        /// <summary>当前主相机实际 fieldOfView（读取失败返回大值 → 不触发 FOV 复位，安全）。</summary>
        private static float ReadMainFov()
        {
            try
            {
                var cm = MoreCameraCore.Camera();
                if (cm == null) return 999f;
                var cur = cm.getCurrentCamera();
                if (cur == null) return 999f;
                var cam = cur.getCamera();
                return cam != null ? cam.fieldOfView : cm.CameraFOV;
            }
            catch { return 999f; }
        }

        /// <summary>
        /// 每帧回中一步（有请求时）：指数收敛把 Yaw→最近的 360° 倍数、Pitch→0（避免白转整圈/长路径），
        /// 接近完成（约 1° 内）直接吸到正前方收尾并清请求。FP 下由 FirstPersonCore 消费 yaw/pitch 需在此改；
        /// 独立模式由本类 Apply 在叠加前改。
        /// </summary>
        public static void StepRecenterIfRequested()
        {
            if (!MouseLookState.RecenterRequest) return;
            var cfg = MoreCameraConfig.Loaded;
            float dt = Mathf.Max(0.0001f, Time.unscaledDeltaTime);
            float tau = Mathf.Max(0.1f, cfg.RecenterTime);
            float k = 1f - (float)Math.Exp(-dt / tau);
            float targetYaw = Mathf.Round(MouseLookState.Yaw / 360f) * 360f;
            MouseLookState.Yaw += (targetYaw - MouseLookState.Yaw) * k;
            MouseLookState.Pitch += (0f - MouseLookState.Pitch) * k;
            MouseLookState.Pitch = Mathf.Clamp(MouseLookState.Pitch, -85f, 85f);
            if (Mathf.Abs(MouseLookState.Yaw - targetYaw) < 1f && Mathf.Abs(MouseLookState.Pitch) < 1f)
            {
                MouseLookState.Yaw = targetYaw;
                MouseLookState.Pitch = 0f;
                MouseLookState.RecenterRequest = false;
                MoreCameraDebug.Info("MoreCamera: 平滑回中完成");
            }
        }

        /// <summary>每帧调用（CameraManager.OnLateUpdate Postfix，Priority.Low，在第一人称之后）。</summary>
        public static void Apply(CameraManager cm)
        {
            var cfg = MoreCameraConfig.Loaded;

            if (!MouseLookState.Active)
            {
                if (MouseLookState.CursorHidden) RestoreCursor();
                return;
            }

            var cur = cm.getCurrentCamera();
            var cam = cur != null ? cur.getCameraTransform() : null;
            if (cam == null)
            {
                RestoreCursor();
                return;
            }

            // 独立模式（非第一人称）的平滑回中在这里逐帧改 yaw/pitch（叠加用的就是这两个值）；
            // 第一人称下由 FirstPersonCore 调 StepRecenterIfRequested（避免一处回中跑两遍）。
            if (!FirstPersonState.Active)
                StepRecenterIfRequested();

            // 放大 FOV 时按比例减小鼠标灵敏度（2026-09-05 用户要求）：第一人称放大画面（滚轮/自动/右键把 FOV 缩小）时，
            // 同样的鼠标屏幕位移应转更小的视角——否则放大后扫视过快。乘子 = 当前FOV / 参考FOV(FpsFov)，FOV 越小乘子越小；
            // 仅在第一人称且本 mod 正接管 FOV（放大通道）时生效；未放大 / 独立模式（无接管）= 1（读失败也回 1，安全）。
            float sensScale = 1f;
            if (cfg.FovMouseComp && FirstPersonState.Active && MoreCameraCore.IsOwningFov)
                sensScale = Mathf.Clamp(ReadMainFov() / Mathf.Max(1f, cfg.FpsFov), 0.05f, 1f);

            float mx = Input.GetAxis("Mouse X") * cfg.MouseLookSensitivity * sensScale;
            float my = Input.GetAxis("Mouse Y") * cfg.MouseLookSensitivity * sensScale;
            float dt = Time.unscaledDeltaTime;

            if (LinearCameraState.Active)
            {
                // 旋转惯性：鼠标移动给角速度增量，阻尼衰减 → 鼠标停后漂移渐停
                // 灵敏度用 LinearCameraSensitivity（独立于普通鼠标转头 MouseLookSensitivity，面板可调）
                float sens = cfg.LinearCameraSensitivity * sensScale;
                float damp = Mathf.Pow(cfg.InertiaDamping, dt * 60f);
                float maxVel = sens * 0.5f;
                MouseLookState.YawVel = Mathf.Clamp(MouseLookState.YawVel + mx * 0.05f, -maxVel, maxVel);
                MouseLookState.PitchVel = Mathf.Clamp(MouseLookState.PitchVel + my * 0.05f, -maxVel, maxVel);
                MouseLookState.Yaw += MouseLookState.YawVel;
                MouseLookState.Pitch -= MouseLookState.PitchVel;
                MouseLookState.YawVel *= damp;
                MouseLookState.PitchVel *= damp;
            }
            else
            {
                MouseLookState.Yaw += mx;
                MouseLookState.Pitch -= my;
            }
            MouseLookState.Pitch = Mathf.Clamp(MouseLookState.Pitch, -85f, 85f);

            // 应用：第一人称开启时由 FirstPersonCore 注入相机（本功能只更新头部角度）；
            // 未开第一人称时直接叠加相机旋转（任意模式）。
            if (!FirstPersonState.Active)
            {
                cam.rotation = cam.rotation * Quaternion.Euler(MouseLookState.Pitch, MouseLookState.Yaw, 0f);
            }

            // 隐藏并锁定光标
            if (!MouseLookState.CursorHidden)
            {
                Cursor.lockState = CursorLockMode.Locked;
                Cursor.visible = false;
                MouseLookState.CursorHidden = true;
            }
        }

        private static void RestoreCursor()
        {
            if (MouseLookState.CursorHidden)
            {
                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
            }
            MouseLookState.CursorHidden = false;
        }
    }
}
