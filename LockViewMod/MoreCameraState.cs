using SeaPower;

namespace MoreCameraMod
{
    /// <summary>
    /// 锁定视角功能的状态（叠加模式）：不切换游戏模式，叠加在原版 F1/F2 上——
    /// 摄像机位置由原版控制（F1 跟随单位、F2 自由），mod 只把视觉方向锁定到 A（管理面板选的视线目标）。
    /// </summary>
    internal static class MoreCameraState
    {
        /// <summary>锁定视角是否激活。</summary>
        public static bool IsActive;

        /// <summary>锁定视角 + 第一人称同时激活时，鼠标旋转/摇杆被禁用（不得开启）。</summary>
        public static bool MouseOpsBlocked;

        /// <summary>被"锁定+第一人称"强制关闭前，鼠标旋转是否开着（解锁后自动恢复用）。</summary>
        public static bool SavedMouseLook;

        /// <summary>被"锁定+第一人称"强制关闭前，鼠标摇杆是否开着（解锁后自动恢复用）。</summary>
        public static bool SavedMouseJoystick;

        /// <summary>视线锁定目标（任意 ObjectBase，管理面板「设 A」指定）。</summary>
        public static ObjectBase A;

        // ---- 自动 FOV（根据距离保持目标角大小）参考 ----
        /// <summary>是否已设置 FOV 参考。</summary>
        public static bool HasFovRef;

        /// <summary>参考距离（设参考时的相机到 A 距离，米）。</summary>
        public static float RefDistance;

        /// <summary>参考 FOV（设参考时的视野角）。</summary>
        public static float RefFov;

        // ---- 自动 FOV 局内开关（初始跟随 cfg 的 DynamicFov，面板可切） ----
        private static bool _autoFov;
        private static bool _autoFovInit;

        /// <summary>自动 FOV（按距离保持目标角大小）局内开关；首次读取以 cfg 的 DynamicFov 为默认。</summary>
        public static bool AutoFov
        {
            get
            {
                if (!_autoFovInit) { _autoFov = MoreCameraConfig.Loaded.DynamicFov; _autoFovInit = true; }
                return _autoFov;
            }
            set { _autoFov = value; _autoFovInit = true; }
        }

        // ---- 随机漂移局内开关（初始跟随 cfg 的 Drift，面板可切） ----
        private static bool _drift;
        private static bool _driftInit;

        /// <summary>随机漂移（锁定目标附近中心点漂移，仍锁定不丢目标）局内开关；首次读取以 cfg 的 Drift 为默认。</summary>
        public static bool Drift
        {
            get
            {
                if (!_driftInit) { _drift = MoreCameraConfig.Loaded.Drift; _driftInit = true; }
                return _drift;
            }
            set { _drift = value; _driftInit = true; }
        }
    }
}
