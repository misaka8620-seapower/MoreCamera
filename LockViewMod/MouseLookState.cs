namespace MoreCameraMod
{
    /// <summary>
    /// 鼠标旋转功能状态（独立功能，管理面板/F7 开关）：
    /// 控制第一人称 mod 节点的头部旋转（配合第一人称时，相对宿主转头）；未开第一人称时直接叠加相机旋转。
    /// </summary>
    internal static class MouseLookState
    {
        /// <summary>鼠标旋转是否开启。</summary>
        public static bool Active;

        /// <summary>光标当前是否隐藏。</summary>
        public static bool CursorHidden;

        /// <summary>头部偏航（相对宿主/相机）。</summary>
        public static float Yaw;

        /// <summary>头部俯仰（限 ±85°）。</summary>
        public static float Pitch;

        /// <summary>线性摄像机（惯性）角速度。</summary>
        public static float YawVel;

        /// <summary>线性摄像机（惯性）角速度。</summary>
        public static float PitchVel;

        /// <summary>有平滑回中请求（RecenterView 键/面板按钮触发；FP 下由 FirstPersonCore 消费、独立模式由本类消费）。</summary>
        public static bool RecenterRequest;
    }
}
