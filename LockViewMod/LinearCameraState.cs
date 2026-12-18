namespace MoreCameraMod
{
    /// <summary>
    /// 线性摄像机功能的状态（管理面板开关）：给镜头旋转加惯性——
    /// 鼠标停下来后镜头随惯性继续漂移，随阻尼逐渐停止。
    /// 惯性作用于鼠标平滑旋转（MouseLookCore）。
    /// </summary>
    internal static class LinearCameraState
    {
        /// <summary>线性摄像机（旋转惯性）是否开启。</summary>
        public static bool Active;
    }
}
