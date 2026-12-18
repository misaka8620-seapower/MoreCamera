using SeaPower;
using UnityEngine;

namespace DirectGroundMod
{
    /// <summary>直接操控的全局状态（单宿主）。</summary>
    internal static class DirectGroundState
    {
        internal const float MetersToUnit = 1f / 67.200066f; // 米 → 世界压缩单位
        internal const float UnitToMeters = 67.200066f;

        internal static bool IsActive;
        internal static LandUnit Host;

        // 进入前快照
        internal static bool OldPlayerOverride;
        internal static bool HadCommand;
        internal static GeoPosition OldCommand;
        internal static bool HadCourse;
        internal static ICourseCommand OldCourse;
        internal static ObjectBase OldAttack;
        internal static ObjectBase OldDestroy;
        internal static ObjectBase.WeaponStatus OldWeaponStatus;

        // AIM / 镜头
        internal static float AimYaw;
        internal static float AimPitch;
        // 炮镜平滑：鼠标只改目标角，AIM 以时间常数逼近，避免高倍率下每一下鼠标“瞬移”
        internal static float AimYawGoal;
        internal static float AimPitchGoal;
        internal static bool AimGoalValid;
        internal static bool ScopeOpen;
        internal static float ScopeZoom = 4f;
        internal static float ScopeZoomTarget = 4f;
        internal static bool FreeLook;
        internal static float FreeLookYaw;
        internal static float FreeLookPitch;
        internal static bool CameraOwnsFov;

        // 测距
        internal static float SightRangeMeters;      // 0 = 从未测到
        internal static bool HasSight;
        internal static bool SightOnAir;             // 本次测距对象是空中目标/弹药（炮管不抬，分划下降）
        internal static Vector3 AimPointWorld;
        internal static bool AimHit;

        // 测距读条
        internal static bool Ranging;
        internal static float RangeStart;
        internal static float RangeDuration = 0.8f;
        internal static float PendingRange;
        internal static bool PendingValid;
        internal static bool PendingHasHit;

        // 锁定（Z 武器传感器）
        internal enum LockPhase { Idle, Acquiring, Locked }
        internal static LockPhase Lock = LockPhase.Idle;
        internal static float LockTimer;
        internal static ObjectBase LockTarget;
        internal static bool LockAimFollow = true; // 锁定时 AIM 是否跟随目标（关闭雷达页后保留锁定但释放 AIM）
        internal static float LockAimOffsetYaw;   // 锁定瞬间 AIM 相对目标的角偏移
        internal static float LockAimOffsetPitch;

        // 雷达目标轮换（T）
        internal static int RadarTargetIndex = -1;
        internal static ObjectBase RadarTarget;

        // 雷达图视角（Alt+C 切换：放大居中显示，鼠标可双击目标线锁定）
        internal static bool RadarViewOpen;

        // 副武器组索引 / 当前导弹组
        internal static int SecondaryIndex;

        // 指令线导弹制导模式：false=全人工(跟随准星)；true=自动提前量(锁定目标后按目标轨迹拉提前量)
        internal static bool ManualLead;

        // UI
        internal static bool ShowPanel;
        internal static bool HudEnabled = true;
        internal static string LastMessage = "";
        internal static float LastMessageTime;

        internal static string CfgRebind; // 正在等待改键的动作名
        internal static bool RebindRequiresModifier;

        internal static bool DirectHost(ObjectBase o)
        {
            return IsActive && o != null && ReferenceEquals(o, Host);
        }

        internal static void Message(string text, float seconds = 2.5f)
        {
            LastMessage = text;
            LastMessageTime = Time.unscaledTime + seconds;
        }

        internal static string CurrentMessage
        {
            get { return Time.unscaledTime <= LastMessageTime ? LastMessage : ""; }
        }

        /// <summary>瞬间设置 AIM（开镜、锁定等），同时同步平滑目标角。</summary>
        internal static void SetAim(float yaw, float pitch)
        {
            AimYaw = Mathf.Repeat(yaw + 180f, 360f) - 180f;
            AimPitch = Mathf.Clamp(pitch, -80f, 70f);
            AimYawGoal = AimYaw;
            AimPitchGoal = AimPitch;
            AimGoalValid = true;
        }
    }
}
