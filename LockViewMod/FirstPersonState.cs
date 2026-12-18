using UnityEngine;

namespace MoreCameraMod
{
    /// <summary>
    /// 第一人称功能状态（管理面板开关）：复制原版锁定旋转逻辑——每帧 yRot = 宿主三轴朝向
    /// （相机跟随宿主俯仰/偏航/横滚），通过 mod 新建旋转节点（yRot→xRot→mod节点→相机）承载头部旋转。
    /// 头部旋转由「鼠标旋转」独立功能控制（MouseLookCore）；第一人称只负责跟随宿主与层级。
    /// </summary>
    internal static class FirstPersonState
    {
        /// <summary>第一人称是否开启。</summary>
        public static bool Active;

        /// <summary>第一人称观察点相对眼位的附加偏移（飞机本地坐标，米），LeftShift+WASDRF 控制移动。</summary>
        public static Vector3 WalkOffset = Vector3.zero;

        // ---- 第一人称隐藏飞行员子模型局内开关（初始跟随 cfg 的 FpsHidePilot，面板可切）----
        private static bool _hidePilot;
        private static bool _hidePilotInit;

        /// <summary>第一人称隐藏飞行员子模型局内开关；首次读取以 cfg 的 FpsHidePilot 为默认。</summary>
        public static bool HidePilot
        {
            get
            {
                if (!_hidePilotInit) { _hidePilot = MoreCameraConfig.Loaded.FpsHidePilot; _hidePilotInit = true; }
                return _hidePilot;
            }
            set { _hidePilot = value; _hidePilotInit = true; }
        }
    }
}
