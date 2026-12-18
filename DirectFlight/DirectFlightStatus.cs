using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// ★ 跨 DLL 契约（public static，供 MoreCameraMod 反射读取，勿重命名成员/类/程序集名 DirectFlightMod）。
    /// MoreCamera 的"第三人称相机"靠这里取 驾驶状态 + 鼠标指向 AimDir。
    /// 依赖方向单向：本 dll 不引用 MoreCamera；MoreCamera 反射本类 get-only 属性（避免被写坏）。
    /// </summary>
    public static class DirectFlightStatus
    {
        /// <summary>是否正在驾驶（DirectFlight 已接管）。</summary>
        public static bool IsPiloting => DirectFlightState.IsActive;

        /// <summary>被驾驶单位（未驾驶为 null）。</summary>
        public static ObjectBase Piloted => DirectFlightState.Piloted;

        /// <summary>鼠标自动飞控是否开启（未驾驶恒 false）。</summary>
        public static bool MouseFlightActive => DirectFlightState.IsActive && DirectFlightState.MouseFlightActive;

        /// <summary>鼠标指向（世界方向；未激活时为机体正前由驱动更新）。第三人称追尾相机跟随方向。</summary>
        public static Vector3 AimDir => DirectFlightState.AimDir;

        /// <summary>鼠标虚拟摇杆偏航角（度）。</summary>
        public static float AimYawDeg => DirectFlightState.AimYawDeg;

        /// <summary>鼠标虚拟摇杆俯仰角（度）。</summary>
        public static float AimPitchDeg => DirectFlightState.AimPitchDeg;

        /// <summary>是否请求隐藏机体（预留，本轮恒 false）。</summary>
        public static bool HideBodyRequested => DirectFlightState.HideBodyRequested;
    }
}
