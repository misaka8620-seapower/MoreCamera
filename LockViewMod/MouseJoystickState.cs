namespace MoreCameraMod
{
    /// <summary>
    /// 鼠标模拟摇杆功能状态（独立功能，管理面板开关）：
    /// 鼠标偏离屏幕中心 → 镜头向该方向持续旋转，速度与偏移距离成线性关系，鼠标回中心停止。
    /// 类似飞行游戏的摇杆控制。
    /// </summary>
    internal static class MouseJoystickState
    {
        /// <summary>摇杆是否开启。</summary>
        public static bool Active;

        /// <summary>是否已切换光标为可见可移动（摇杆需要鼠标位置）。</summary>
        public static bool CursorSet;

        /// <summary>摇杆累积偏航。</summary>
        public static float Yaw;

        /// <summary>摇杆累积俯仰（限 ±85°）。</summary>
        public static float Pitch;
    }
}
