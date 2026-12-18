using SeaPower;
using UnityEngine;

namespace MoreCameraMod
{
    /// <summary>
    /// 鼠标模拟摇杆核心逻辑（独立功能，管理面板开关）：
    /// 开启时光标可见可移动；每帧按鼠标相对屏幕中心的偏移（归一化 -1~1，线性）积分旋转，
    /// 鼠标回中心即停；`cam.rotation = cam.rotation × Euler(俯仰, 偏航, 0)`。
    /// 任意游戏模式可用，与锁定视角、第一人称、鼠标旋转、线性摄像机独立。
    /// </summary>
    internal static class MouseJoystickCore
    {
        /// <summary>切换摇杆开/关（面板调用）。</summary>
        public static void Toggle()
        {
            // 锁定+第一人称同开时禁用（只能关不能开）
            if (!MouseJoystickState.Active && MoreCameraState.MouseOpsBlocked)
            {
                MoreCameraDebug.Info("MoreCamera: 鼠标摇杆被禁用（锁定+第一人称同开）");
                return;
            }
            MouseJoystickState.Active = !MouseJoystickState.Active;
            if (!MouseJoystickState.Active)
            {
                if (MouseJoystickState.CursorSet)
                {
                    Cursor.lockState = CursorLockMode.None;
                    Cursor.visible = true;
                    MouseJoystickState.CursorSet = false;
                }
                MouseJoystickState.Yaw = 0f;
                MouseJoystickState.Pitch = 0f;
                MoreCameraDebug.Info("MoreCamera: 鼠标摇杆关闭");
            }
            else
            {
                MoreCameraDebug.Info("MoreCamera: 鼠标摇杆开启");
            }
        }

        /// <summary>每帧调用（CameraManager.OnLateUpdate Postfix，统一调度）。</summary>
        public static void Apply(CameraManager cm)
        {
            if (!MouseJoystickState.Active) return;

            var cur = cm.getCurrentCamera();
            var cam = cur != null ? cur.getCameraTransform() : null;
            if (cam == null) return;

            // 摇杆用鼠标位置，光标需可见可移动
            if (!MouseJoystickState.CursorSet)
            {
                Cursor.visible = true;
                Cursor.lockState = CursorLockMode.None;
                MouseJoystickState.CursorSet = true;
            }

            // 摇杆偏移：鼠标相对屏幕中心，线性映射 -1~1
            Vector2 center = new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);
            Vector2 off = (Vector2)Input.mousePosition - center;
            off.x = Mathf.Clamp(off.x / (Screen.width * 0.5f), -1f, 1f);
            off.y = Mathf.Clamp(off.y / (Screen.height * 0.5f), -1f, 1f);

            // 死区：中心附近偏移小于阈值时不响应（避免鼠标居中漂移）；死区外线性放大到 0~1
            float deadZone = MoreCameraConfig.Loaded.JoystickDeadZone;
            float mag = off.magnitude;
            if (mag < deadZone)
            {
                off = Vector2.zero;
            }
            else if (mag > 0.0001f)
            {
                off *= (mag - deadZone) / (1f - deadZone) / mag;
            }

            // 线性旋转：速度 ∝ 偏移
            float sens = MoreCameraConfig.Loaded.JoystickSensitivity;
            float dt = Time.unscaledDeltaTime;
            MouseJoystickState.Yaw += off.x * sens * dt;
            MouseJoystickState.Pitch -= off.y * sens * dt;
            MouseJoystickState.Pitch = Mathf.Clamp(MouseJoystickState.Pitch, -85f, 85f);

            cam.rotation = cam.rotation * Quaternion.Euler(MouseJoystickState.Pitch, MouseJoystickState.Yaw, 0f);

            MoreCameraDebug.Diag($"Joy: off={off.x:F2},{off.y:F2} yaw={MouseJoystickState.Yaw:F1} pitch={MouseJoystickState.Pitch:F1}");
        }
    }
}
