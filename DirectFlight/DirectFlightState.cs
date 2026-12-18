using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// DirectFlight 内部运行状态（非跨 DLL 契约；契约见 DirectFlightStatus）。
    /// </summary>
    internal static class DirectFlightState
    {
        /// <summary>当前是否正在驾驶（已接管选中固定翼）。</summary>
        public static bool IsActive;

        /// <summary>被驾驶单位（选中切换/销毁/不可控时由 Pilot 负责退出并置 null）。</summary>
        public static ObjectBase Piloted;

        /// <summary>被驾驶单位的固定翼飞行动力学（Piloted 非空且为固定翼时缓存）。</summary>
        public static FixedWingFlightPhysics Fw;

        /// <summary>被驾驶的直升机（非空时走 DirectFlightHeli；Fw 为 null）。2026-12-06 用户计划。</summary>
        public static Helicopter Heli;

        /// <summary>当前被驾驶的是否是直升机。</summary>
        public static bool IsHeli { get { return Heli != null; } }

        /// <summary>鼠标自动飞控是否开启（仅驾驶中有效）。</summary>
        public static bool MouseFlightActive;

        /// <summary>鼠标飞控的目标指向（世界单位方向；第三人称相机经 DirectFlightStatus 读取）。</summary>
        public static Vector3 AimDir = Vector3.forward;

        /// <summary>鼠标虚拟摇杆偏航角（度，相对机体，累计积分）。</summary>
        public static float AimYawDeg;

        /// <summary>鼠标虚拟摇杆俯仰角（度，相对机体，累计积分）。</summary>
        public static float AimPitchDeg;

        /// <summary>是否请求隐藏机体（预留：本轮恒 false；未来座舱/第三人称需要时置 true）。</summary>
        public static bool HideBodyRequested;

        /// <summary>被驾驶本机剩余 HP（血量制，2026-09-08 用户）：归零才放行原版击毁；进驾驶/开皇牌空战重置为 8。
        /// 2026-09-11：改 **float** —— 机炮/CIWS 命中按 cfg.AceGunHitFraction（默认 0.5）折算，不再整点扣。</summary>
        public static float PilotHp;

        /// <summary>每帧由鼠标控制律算出的最终输入轴（pitch/yaw/roll，-1..1），由 OnUpdate postfix 写入 controlInput。</summary>
        public static Vector3 ActiveCommand;

        /// <summary>当前锁定目标（X 选方式 + Mouse3 锁定；绿框包X 显示，供后续武器锁定复用）。</summary>
        public static ObjectBase Locked;

        /// <summary>锁定方式：0=循环锁定（仅敌）/ 1=头瞄锁定（视线锥任意单位）/ 2=游标（小键盘移动吸附，X 切）。</summary>
        public static int LockMode;

        /// <summary>HUD 显示模式（txt#4）：0 无 / 1 HUD / 2 HUD+头瞄 / 3 HUD+头瞄+头显。</summary>
        public static int HudMode = 1;

        /// <summary>节流阀杆位 0..1.1（2026-09-06 用户：0-100%=怠速→最大干推力，100-110%=加力区）。
        /// 越 100 需"加力锁"解锁（在 100% 处再按一次调大）；写游戏前经 RawForThrottle 折算。
        /// 0 仍按住收 = 减速板（BrakeActive）。</summary>
        public static float ActiveThrottle = 0.6f;

        /// <summary>是否正展开减速板（0% 且仍按住收；HUD/面板显示用）。</summary>
        public static bool BrakeActive;
    }
}
