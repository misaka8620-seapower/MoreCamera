namespace MoreCameraMod
{
    /// <summary>
    /// 线性摄像机（旋转惯性）核心逻辑：由管理面板开关，不绑按键。
    /// 无每帧逻辑——惯性在 MouseLookCore 里实现（LinearCameraState.Active 决定是否走惯性积分）。
    /// 与锁定视角、第一人称、鼠标平滑旋转完全独立。
    /// </summary>
    internal static class LinearCameraCore
    {
        /// <summary>切换线性摄像机开/关（面板调用）。</summary>
        public static void Toggle()
        {
            LinearCameraState.Active = !LinearCameraState.Active;
            MoreCameraDebug.Info("MoreCamera: 线性摄像机" + (LinearCameraState.Active ? "开启" : "关闭"));
        }
    }
}
