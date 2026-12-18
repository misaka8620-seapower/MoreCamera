using SeaPower;

namespace MoreCameraMod
{
    /// <summary>
    /// 第三人称追尾状态（驾驶联动，2026-09-07 恢复重建）。Active 仅兼容旧引用；驾驶追尾不依赖它。
    /// </summary>
    internal static class ThirdPersonState
    {
        /// <summary>第三人称追尾是否激活（旧语义；驾驶追尾不再置 true）。</summary>
        public static bool Active;

        /// <summary>当前跟随宿主（兼容字段）。</summary>
        public static ObjectBase Host;

        /// <summary>扫视角（度，按住 C 累计；松开衰减回中）。</summary>
        public static float LookYaw;

        /// <summary>扫视角俯仰（度）。</summary>
        public static float LookPitch;

        /// <summary>当前是否按住 C 在绕机观察（鼠标只转视角、不计入飞控 aim；供 DirectFlight 冻结鼠标输入）。</summary>
        public static bool OrbitHeld;
    }
}
