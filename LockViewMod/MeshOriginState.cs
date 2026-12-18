namespace MoreCameraMod
{
    /// <summary>
    /// 动态 mesh 原点功能状态（管理面板开关）：把当前飞机的 mesh 复制到世界原点渲染。
    /// 验证"整机浮动原点"：副本坐标恒在原点附近，float32 精度极限，机身/旋翼/挂架不抖。
    /// </summary>
    internal static class MeshOriginState
    {
        /// <summary>动态 mesh 原点是否开启。</summary>
        public static bool Active;
    }
}
