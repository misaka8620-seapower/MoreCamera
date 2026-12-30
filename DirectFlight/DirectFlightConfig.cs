using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// 读取 mod 目录下的 directflight.cfg 键位/参数配置。手动解析简单 key=value（同 MoreCameraConfig 模式）。
    /// </summary>
    internal sealed class DirectFlightConfig
    {
        /// <summary>全局已加载配置。</summary>
        public static DirectFlightConfig Loaded { get; private set; } = new DirectFlightConfig();

        // ---- 键位（[Keys]，directflight.cfg 可覆盖；None=未绑定） ----
        public KeyCode TogglePanel = KeyCode.F11;        // 管理面板开关
        public KeyCode HeliConsoleKey = KeyCode.F11;     // 直升机控制台开关（默认配合 Ctrl）
        public bool HeliConsoleCtrl = true;              // 直升机控制台需要按住 Ctrl
        public KeyCode EnterExitPilot = KeyCode.F9;      // 进/退驾驶
        public KeyCode MouseFlightToggle = KeyCode.F8;   // 鼠标自动飞控开关（仅驾驶中有效）
        // ⚠ 俯仰键按"反转 Y 轴"记（原版游戏约定：S 抬头、W 低头）——
        // PitchUp = 抬头方向的键（默认 S），PitchDown = 低头方向的键（默认 W）。
        // 代码里 PitchUp 写 −1（controlInput.x 负=抬头，权威符号），所以"按 S 就是抬头"。
        public KeyCode PitchUp = KeyCode.S;              // 抬头（反转Y轴约定）
        public KeyCode PitchDown = KeyCode.W;            // 低头
        public KeyCode RollLeft = KeyCode.A;             // 横滚 -
        public KeyCode RollRight = KeyCode.D;            // 横滚 +
        public KeyCode YawLeft = KeyCode.Q;              // 偏航 -
        public KeyCode YawRight = KeyCode.E;             // 偏航 +
        public KeyCode ThrottleUp = KeyCode.LeftShift;   // 油门 +（ThrottleUpAlt 同效）
        public KeyCode ThrottleDown = KeyCode.LeftControl; // 油门 -（ThrottleDownAlt 同效）
        public KeyCode ThrottleUpAlt = KeyCode.RightShift;   // 油门 + 备用键（与 ThrottleUp 同效；None=不启用）
        public KeyCode ThrottleDownAlt = KeyCode.RightControl; // 油门 - 备用键（与 ThrottleDown 同效）
        public KeyCode LookFreezeKey = KeyCode.LeftAlt;  // 冻结（鼠标飞控：按住=冻结指向积分；第三人称：交给相机扫视）
        public KeyCode RadarLockModeKey = KeyCode.Z;     // 切换锁定方式：循环 ⇄ 头瞄 ⇄ 游标（2026-09-08 用户：改 Z）
        public KeyCode RadarLockKey = KeyCode.Mouse3;    // 执行锁定：按当前锁定方式锁定（循环=锁敌方下一目标；头瞄=视线锥内任意单位）
        public KeyCode HudCycleKey = KeyCode.H;          // HUD 显示模式循环：无 → HUD → HUD+头瞄 → HUD+头瞄+头显
        public KeyCode FireKey = KeyCode.Mouse4;         // 开火（驾驶中按住=连射枪炮/单发挂架；参考 3PAC，默认改 Mouse4）
        public KeyCode WeaponCycleKey = KeyCode.V;       // 切当前武器（照 3PAC Cycle=V）
        public KeyCode IrLockKey = KeyCode.R;            // IR 空空弹发射前锁定（无锁→扫2.5°锥锁定热源；有锁→解除可重锁）
        public KeyCode CountermeasuresKey = KeyCode.X;   // 干扰弹（2026-12-06 用户：改成 X；原版 X 停火令驾驶时已屏蔽）
        public KeyCode CcrpKey = KeyCode.G;              // CCRP 炸弹自动投放模式开关（需选无导引炸弹+绿框敌地面/舰船，2026-09-08 用户）
        public KeyCode DatalinkKey = KeyCode.O;          // 数据链显示开关（显示友方/中立发现的目标，2026-09-08 用户）
        public KeyCode FlapsKey = KeyCode.F;             // 襟翼开关（2026-09-12 用户：按 F 放/收，动画 Flaps_Takeoff / Flaps_Takeoff_Retract）
        public KeyCode FocusKey = KeyCode.F;             // 直升机/光学 Focus 点（2026-12-06 用户；固定翼仍 F=襟翼）
        public float FocusLongPressSec = 0.5f;           // 长按 Focus 键消除 Focus 的阈值（秒）
        public KeyCode HeliSelectedFireKey = KeyCode.B;  // 直升机：底部弹药UI选中的武器开火（导弹按 B）
        public KeyCode HeliSecondaryFireKey = KeyCode.Mouse0; // 直升机：CIWS/Gun 副武器开火
        public KeyCode LaserToggleKey = KeyCode.RightShift;   // 直升机：激光照射开关（发射激光导弹后自动开）
        public KeyCode HeliOpticalKey = KeyCode.V;       // 直升机光学视角开关（2026-12-06 用户；直升机的 V=光学，固定翼 V=切武器）
        public KeyCode HeliOpticalModeKey = KeyCode.N;   // 光学模式：白光 → 白热(WHOT) → 夜视(LLLTV) → 白光（默认白光不带滤镜）
        public KeyCode ThirdPersonNightVisionKey = KeyCode.N; // 第三人称独立夜视（直升机/飞控固定翼）
        public KeyCode HeliMissileViewKey = KeyCode.M;       // 直升机 MITL 导弹导引头视角（人在回路）
        public KeyCode CinemaFilterKey = KeyCode.J;          // 飞控第三人称游戏画面滤镜（只调色，无颗粒/暗角）
        public float FocusMaxRangeKm = 20f;              // Focus 最远距离（km）
        public float FocusSlewStopSec = 0.15f;           // 焦点锁定：视线停稳多久后固定点
        public KeyCode RadarToggleKey = KeyCode.T;       // 本机雷达开关（2026-09-12 用户："T 开关雷达（原版有这个）"）
        // 驾驶中额外要屏蔽的原版热键（逗号分隔的 SeaPower.KeyAction 名）。
        // 本 mod 用到的键**自动**隔离；这里放"本 mod 不用、但驾驶时也不想让原版响应"的键（用户说的"等"）。
        // 默认 X = 原版停火令 CeaseFire（2026-09-12 用户把 X 列进了要隔离的键里）。
        public string IsolateExtraActions = "CeaseFire";
        // ---- 本机 HP 化（2026-09-08 用户：被判定击中不再一击即毁，改血量；仅驾驶本机有效；crash/落水仍即毁）----
        public bool AircraftHpEnabled = true;            // 开=受击按 HP 扣减、扣完才毁
        public int AircraftHpMax = 5;                    // 满血（每受击 -1）
        // ---- 皇牌空战模式（2026-09-08 用户彩蛋；面板开关）：HP8 / 关过载模拟 / 推力×3 / 转向增益 / 15s装填 ----
        public bool AceMode = false;
        // 本机受击扣血权重（2026-09-11 用户："本机的 CIWS 抗性也应该是导弹×2"）：
        // 血条以"发导弹"计价 —— 导弹/爆炸命中扣 1，机炮/CIWS 弹丸命中扣该值。
        // 0.5 = 两发机炮顶一发导弹（= CIWS 抗性 导弹×2）；0 = 机炮打不掉血条；1 = 机炮与导弹等价。
        // 与 AceCombat mod 的 GunHitFraction 同口径（那边管全场，这边管被驾本机）。
        public float AceGunHitFraction = 0.5f;
        // ---- 驾驶第三人称追尾（从 MoreCamera 完整移植，2026-09-07 用户；UseDfChase=true 时 DF 接管、MoreCamera 让位）----
        public bool UseDfChase = false;
        public KeyCode ChaseLookKey = KeyCode.C;
        public KeyCode ChaseRmbZoomKey = KeyCode.Mouse1;
        public float ChaseLookSensitivity = 3f;
        public float ChaseBack = 31.5f;
        public float ChaseHeight = 4.2f;
        // ---- 自动追尾距离（2026-12-30 用户：按飞机 mesh 大小自动判断摄像机距离）----
        public bool AutoChaseDistance = true;   // 开=按机体 mesh 包围盒自动算追尾后距/高度；关=用上面的 ChaseBack/ChaseHeight 固定值
        public float AutoChaseFill = 0.58f;     // 机体包围球角半径占半视场的比例（0.58≈原默认 31.5m 对典型战斗机）
        public float ChaseSmooth = 6f;
        public float FpsFov = 60f;

        // ---- 输入手感（[Settings]） ----
        public float RampUpTime = 0.7f;    // 轴按住从 0 线性增长到满（秒）——用户核心需求
        public float RampDownTime = 0.4f;  // 轴松开线性回中（秒）
        public float ThrottleRampTime = 1.2f; // 节流阀杆 0..110% 满行程时间（秒，推/收同速，2026-09-06 用户：灵敏度稍小）
                                              // 只影响节流阀，不影响俯仰/横滚/偏航的 RampUp/Down
        public float ControlSmoothing = 0.35f; // 鼠标控制律输出平滑（Lerp 系数 0~1，越大越跟手）

        // ---- 鼠标自动飞控（RC 式，2026-09-05 授权照搬 TickMouseFlight；数值=RC config 默认）----
        public float MouseStickGain = 8f;     // 鼠标 aim 灵敏度（度/鼠标单位，开源 MouseFlight mouseSensitivity；2026-09-07 用户"幅度太小不跟手" 3→8）
        // ---- 开源 MouseFlight (brihernandez/MouseFlight) 自动飞控参数（Demo Plane.RunAutopilot 默认值）----
        public float MouseFlightSensitivity = 5f;        // 目标点机体局部坐标 → 杆量增益（开源 sensitivity=5）
        public float MouseFlightAggressiveTurnDeg = 10f; // 机头-目标夹角 ≥ 该角 → 满幅滚向目标；正前 → 改平（开源 aggressiveTurnAngle=10）
        public float MouseAimMaxDeg = 75f;    // 虚拟摇杆最大角（度，RC 硬编码 75）
        public float MouseStickReturn = 8f;   // 虚拟摇杆自动回中速度（度/秒 ×dt；RC=8；0=不回中/战雷式）
        public bool MouseFlightInvertY = false; // 鼠标 Y 反转（RC 无 cfg 键，默认 false）
        public float MousePitchGain = 4f;     // 指向误差 → 俯仰命令增益（2026-09-07 用户"幅度太小" 2.2→4）
        // ⚠ 阻尼系数按**实测角速率**重新标定（2026-09-10）：当年是按原版"杆量×最大速率"（俯仰≤15°/s）标的，
        // 现在 PitchRate/BankRate 是实测值（俯仰可达 55°/s、滚转可达该机 MaxRollRate）→ 老系数会把阻尼顶到 ±1 以上，
        // 回中时阻尼反超 P 项、每帧翻号 → **抖动**。按比例缩小。
        // ⚠ 再降（2026-09-10 用户"速度高了还是很抖"）：气动模型自带 SAS 阻尼（ζ=0.4~0.95），
        // 律里这层是**冗余**的；高速时实测俯仰角速率可达 55°/s → 0.012×55=0.66 反超小误差下的 P 项(~0.15) → 自激。
        // 降到 0.003（55°/s 时 0.17，与 P 项同量级）；还是抖可以填 0。
        public float MousePitchDamp = 0.003f; // 俯仰角速率阻尼（原 0.05 → 0.012 → 0.003）
        // 接近 aim 时追加俯仰角速率阻尼：抑制对到 aim 后升降舵上下抖（世界系控制律更容易在小误差自激）
        public bool MousePitchDampNearAimEnabled = true;
        public float MousePitchDampNearAimDeg = 5f;   // offAng < 该角度开始追加，0 时加满
        public float MousePitchDampNearAimAdd = 0.01f; // 追加的阻尼系数
        public float MouseRollLateralDeg = 110f; // 横向误差→目标坡度增益（原 70；加大 → 小误差也能压出足够坡度、横向纠正更快）
        public float MouseBankHold = 0.09f;   // 坡度误差→滚转增益（原 0.06）
        public float MouseRollDamp = 0.0005f; // 滚转角速率阻尼（原 0.006 → 0.0015 → 0.0005，同理防自激）
        // ---- 接近 aim 的滚转阻尼增强（2026-11-11 用户："机头指向点附近会来回滚转好几下"）----
        // 日志实证：off≈0.3°、f45=0（纯小角度律）时 bank 仍在 -14°↔+7° 来回摆、R 在 ±1 反复。
        // 部署 cfg 的 MouseRollDamp=0.0005 是按"气动模拟开（自带 SAS）"调的；气动模拟关掉时原版滚转回路
        // 没有任何角速率阻尼 → P 项追上目标坡度后来回过冲。这里在 off 小于该角度时给 D 项**追加**一个系数，
        // 越接近 aim 加得越多，大角度机动完全不受影响。
        public bool MouseRollDampNearAimEnabled = true;
        public float MouseRollDampNearAimDeg = 12f;   // 作用角度（度）：off < 该值开始追加，off=0 时加满
        public float MouseRollDampNearAimAdd = 0.006f; // 追加的滚转角速率阻尼系数（与 MouseRollDamp 相加）
        public float MouseBankMaxDeg = 75f;   // 战雷 instructor：最大允许坡度（度）
        public float MouseBankSlewDeg = 160f; // 坡度目标限速 slew（度/秒，越大越跟手、越小越稳）
        public float MouseYawGain = 0.5f;     // 战雷式小误差"偏航咬住指针"增益（误差角→yaw 命令）
        public float MouseYawFullDeg = 15f;   // 偏航归一化：航向误差达到该角度时满偏航（0=旧的“度×MouseYawGain”）
        public float MouseYawCmd = 0f;        // 鼠标模式固定偏航命令（0=不用）
        // ---- 直升机（2026-12-06 用户计划：AIM/WASDQE 控机头 + 简单惯性/旋翼升力）----
        public float HeliAimSensitivity = 3f;   // 鼠标 aim 灵敏度（度/鼠标单位）
        public float HeliPitchGain = 2.2f;      // 旧（setFlightControls 覆盖）遗留，未用
        public float HeliYawGain = 1.2f;        // 旧（setFlightControls 覆盖）遗留，未用
        public float HeliCollectiveRate = 0.35f;// 总距杆变化率 /s（Shift 增 / Ctrl 减）
        public float HeliStartCollective = 0.5f;// 起始总距（0.5≈悬停）
        public float HeliPitchSign = 1f;        // 俯仰方向校准
        public float HeliRollSign = 1f;         // A/D 滚转方向校准
        public float HeliYawSign = 1f;          // 航向方向校准
        // ---- 直升机自定义简单气动（2026-12-06 重写：倾斜盘控制俯仰/滚转，机体力矩+惯性）----
        public float HeliRotateRateDeg = 120f;  // 机体最大旋转角速度（度/秒）
        public float HeliPitchRateCmdDeg = 30f; // AIM/键盘 俯仰角速度上限（度/秒；2026-12-06 用户要求慢2倍 60→30）
        public float HeliYawRateCmdDeg = 30f;   // AIM/键盘 偏航角速度上限（度/秒；慢2倍 60→30）
        public float HeliRollRateCmdDeg = 60f;  // A/D → 滚转角速度（度/秒）
        public float HeliRollLevelGain = 2f;    // 滚转自动调平：无 A/D 时 目标滚转速率 = -当前坡度 × 该值（1/秒）
        public float HeliRateResponse = 6f;     // 期望角速度 → 实际角速度的一阶阻尼响应（1/秒）
        public float HeliThrustG = 2f;          // 总距 1 时推力 = 该值×g（0.5=1g 悬停）
        public float HeliDragH = 0.2f;          // 水平空气阻力（1/秒）
        public float HeliDragV = 0.5f;          // 垂直空气阻力（1/秒）
        public float HeliMaxSpeedKt = 160f;     // 速度上限（节）
        // 直升机实体机炮/CIWS 弹丸对**地面移动单位（坦克等）**的伤害系数。
        // 原版对“空中平台发射的 Projectile 打移动 LandUnit”有特殊加成：穿透判定强制=1（无视装甲）+ 伤害×4（保底2），
        // 20mm 弹丸按 6000rpm 打 T-55 的控制系统（6 HP）几乎瞬间击毁。mod 这里再乘本系数，
        // 同时按每个系统自己的装甲类型重新做一次真实穿透判定（见 DirectFlightCiwsGroundDamage）。
        // 只对**有装甲**（ArmorType≠None）的移动地面单位生效；无装甲软目标（卡车等）保持原版。
        // 1 = 原版口径（不缩放，仅按装甲判定）；0.25 = 建议值（坦克需要持续射击）。
        public float HeliCiwsGroundDamageScale = 0.25f;
        public float HeliOpticalZoom = 6f;      // 光学镜头默认倍率
        public float HeliOpticalZoomMin = 1f;   // 光学镜头最小倍率
        public float HeliOpticalZoomMax = 36f;  // 光学镜头最大倍率
        public float HeliOpticalSensitivity = 2f; // 光学自由视角灵敏度（度/鼠标单位）
        public float HeliOpticalSmoothRate = 18f; // 光学鼠标输入平滑（1/s；0=不平滑）
        public float HeliOpticalViewSmoothRate = 12f; // 光学相机朝向平滑（1/s；0=瞬到）
        // 光学/第三人称 Focus 吸附范围（角标方框）全角（度）。**只作用于地面目标**。
        // 用户 2026-12-06 明确：不要把这个框整体调大；飞机/直升机用单独的更大吸附（见下）。
        public float FocusSnapDeg = 0.125f;
        // 飞机/直升机（空中目标）单独使用的吸附范围全角（度）。**只改飞行器的吸附，不动角标方框。**
        // 原 0.125° 的 20 倍 → 2.5°（半角 1.25°）；近距离指向机翼/旋翼等任意一部分也能吸住。
        public float FocusSnapAirDeg = 2.5f;
        public KeyCode HeliHoverKey = KeyCode.H; // 直升机悬停模式开关（H；直升机不再用 H 切 HUD）
        public float HeliHoverClimbRate = 0.5f;  // 悬停模式起落百分比变化率 /s（-100%~100%）
        public float HeliHoverClimbMps = 10f;    // 起落 100% 对应的垂直速度 m/s
        public float HeliHoverClimbGain = 0.02f; // 垂直速度误差 → 总距积分增益
        public float HeliHoverPitchPerSpeed = 20f; // 水平速度(世界单位/s) → 目标俯仰角(度)
        public float HeliHoverRollPerSpeed = 20f;  // 水平速度 → 目标坡度(度)
        public float HeliHoverMaxAngle = 20f;      // 悬停自动俯仰/坡度上限
        public float HeliHoverAttGain = 2f;        // 角度误差 → 角速度增益
        public float LaserSnapDeg = 0.3f;          // 激光照准容差：准星稍高时仍吸附到附近车辆（半角）
        public float MouseBankPitchComp = 1.2f; // 坡度升力损失补偿：(1/cosφ-1)×该值 加到抬头，保持机头水平；0=关
        public float MouseBankPitchCompFadeDeg = 10f; // offAng < 该值时补偿线性淡出（防准星附近俯仰抖）；0=不淡出
        // 大角度滚转朝向律的最小总偏角（度）：小于它走小角度 bank-to-turn。
        // 防止小横向 AIM（例如 2°）就触发“把机背滚到 aim 法向”的 90° 滚转 + 偏航 → 机头掉。
        public float MouseLargeAngleMinOffDeg = 15f;
        public float MouseLargeAngleMinOffBlendDeg = 10f; // 门限过渡宽度（度）
        // aim 低于机头超过该角度时也算“大角度意图”→ 启用滚转朝向律（机腹朝上/AIM 朝下，滚过来拉）
        public float MouseLargeDownDeg = 20f;
        public float MouseLargeDownBlendDeg = 15f;
        // 偏航（侧滑）**角度**上限：**独立于攻角限制器开关**（2026-09-11 用户："我需要的是偏航角度限制"
        // ——没开攻角限制器时可以一直带侧滑/绕圈）。速度越高允许的侧滑角越小；≤250kt 用 LowDeg、≥600kt 用 HighDeg。
        public bool YawAngleLimitEnabled = true;
        public float YawAngleLimitLowDeg = 25f;  // 250kt 处的侧滑角上限（度）
        public float YawAngleLimitHighDeg = 8f;  // 600kt 处的侧滑角上限（度）；100kt 处完全解除
        public float YawAngleLimitFadeWideDeg = 8f; // 接近上限时的过渡带（度，越大越不突然夹死）
        // 偏航咬指针的作用锥（2026-09-10 用户："由于偏航舵被限制，准星回正极慢"）：
        // 原来只在 aim 误差 <20° 内给偏航，超出=完全不给舵 → 回正慢。放宽到 30°。
        // 大角度分支（滚转朝向）的两个角度（2026-09-10 用户：机背对齐判定角改 5°）
        // ⚠ 2° 太紧（2026-09-10 日志实证）：align=1-clamp01(gap/该值)，2° 时机动中 gap 常在 60~176°，
        // align 恒为 0 → **永远只滚不拉**（日志里每条 MF 都是 P=0.00）→ 飞机一路滚进倒扣。
        // 25° = 机背大致朝目标就开始按比例拉杆。
        public float MouseLargeAlignGapDeg = 25f;
        // ⚠ 归一化除数（2026-09-10 日志实证）：50° 太小 → gap>50° 就恒满舵，回路变"bang-bang"
        // → 滚过头/反向/再滚回 = 坡度 ±150° 极限环（倒扣占 17%）。120° 让常用范围是比例响应。
        public float MouseLargeRollDivDeg = 120f;     // 滚转指令归一化除数（度）：gap/该值 = 滚转杆量
        // 滚转朝向律的"意图"横向阈值（|local.x|）：小于它=想改平 → 朝向律淡出。调回旧行为=基本不淡出。
        public float MouseLargeFaceLatX = 0.03f;
        // ⚠ 大角度(滚转朝向)分支：默认**关**（2026-09-10 战雷式重构）。它是"两套律硬切换"的来源，
        // 与大坡度改平互相矛盾 → 过渡区卡手。关掉后全角度统一走"横向误差→目标坡度 + 俯仰跟误差"，
        // 转弯由气动升力完成（我们模型里压坡度就会转弯）。要退回旧行为设 true。
        // ⚠ 2026-09-10 用户："调回我之前的，您的飞控不会倒扣" → **恢复默认开启**。
        // 关掉它就没有"滚转朝向"分支了 → 对下方/后方目标不能倒扣滚转再拉，只能正坡度转弯。
        public bool MouseLargeAngleEnable = true;
        public float MouseBankPerDeg = 0f;            // 横向误差(度，带绕回±180°)→目标坡度倍率；0=用旧的 local.x 正弦式（用户口径：调回旧的）
        // 大/小角度两套律的切换阈值（2026-09-10 用户："大角度和小角度的阈值设为 1 度"）
        public float MouseLargeAngleStartDeg = 1f;    // 大角度分支起始阈值（度）
        public float MouseLargeAngleBlendDeg = 1f;    // 过渡宽度（度）：到 起始+该值 时完全是大角度律
        // ==== 滚转朝向控制律（2026-09-10 用户定稿口径）====
        // 坡度 < 该值 且 |横向方位| > MouseFaceBellyLatDeg → 用机腹+推杆；否则用机背+拉杆。坡度 ≥ 该值 → 只机背。
        public float MouseFaceModeBankThresh = 5f;    // 坡度阈值（度）
        public float MouseFaceBellyLatDeg = 120f;     // 小坡度时改用"机腹+下俯"的横向方位门限（度）
        public float MouseLevelOnAimDeg = 0.5f;       // 机头与 aim 夹角 ≤ 该值 → 回正滚转轴（改平）
        public float MouseLevelBankGain = 0.06f;      // 改平的滚转增益（坡度误差 → 滚转杆量）
        public float MouseLevelPitchGain = 2f;        // 改平状态下的俯仰跟随增益
        // 滚转朝向律的滚转速率阻尼（damprate × 滚转角速率）：防"滚过头→反向→再过冲"的极限环。
        // 量级按实测滚转率（可达该机 MaxRollRate）标：0.01 × 120°/s = 1.2 满量程，取 0.008 左右为宜。
        public float MouseFaceRollDamp = 0.012f;
        // 升力方向的重力补偿（用户："不能机背完全指向 aim，要留角度平衡重力"）：
        // 目标升力方向按 sinθ = 要求g/n 抬高 θ，使其竖直分量正好抵消要求的重力（1g=不掉高）。
        // ⚠ 不依赖"算出来的升力/载荷"（2026-09-10 用户："不要算升力了"）→ 用**固定抬升角**，简单可预期。
        public bool MouseAimUpKeepEnabled = true;
        public float MouseAimUpKeepTiltDeg = 15f;     // 升力方向相对水平的固定抬升角（度）：竖直分量 = n·sinθ（θ=15°、n≈4 时正好 1g 平飞转弯）
        public float MouseYawConeDeg = 30f;   // 偏航咬指针的角度锥（度）
        public float MouseYawConeFadeWideDeg = 12f; // 锥内从满舵线性收到 0 的过渡宽度（度）
        // ---- 直接偏航通道（2026-11-11 用户："无法直接作用偏航方向，导致无法在偏航轴对齐 aim 点"）----
        // 0.8.7 原版 `FlyAerodynamics` 写死 YawRate=0：偏航杆量只能经私有 `_betaCmd` 变成侧滑角，
        // 而侧滑侧力只有 ~0.1G，机头几乎不转。这里把偏航杆量直接积分成**机体绕上轴的偏航角速度**
        // （与 B 键俯仰增强同一套"直接转 transform"思路），松杆角速度指数衰减回 0。
        // 气动模拟自己接管偏航力矩（AeroSimEnabled + AeroYawMomentEnabled）时不叠加。
        public bool DirectYawEnabled = true;     // 开=偏航杆量直接驱动航向角速度（关=回原版 _betaCmd 侧滑）
        public float DirectYawRateMaxDeg = 12f;  // 满舵偏航角速度（度/秒）
        public float DirectYawResponse = 8f;     // 偏航角速度响应带宽（1/秒，越大越跟手、越小越柔）
        public bool MouseAimSmooth = true;    // aim 惯性平滑（默认开：aim 随鼠标平滑移动、鼠标停后漂移渐停；仿 MoreCamera MouseLook+线性摄像机，2026-09-07 用户）
        public float MouseAimDamping = 0.9f;  // aim 平滑阻尼（每 60fps 角速度衰减系数，越大越滑；0.9≈线性摄像机默认）

        // ---- 油门 ----
        public float ThrottleStart = 0.6f;    // 进入驾驶时的初始油门（0~1，目标轴）
        public float ThrottleBrakeThreshold = -0.75f; // 油门轴低于该值触发原版减速板（写 throttleInput=-1）
        public bool AutoExitOnSelectChange = true;    // 选中切到其它单位 → 自动退驾驶

        // ---- 轴序/符号校准（实测用：按 W 若横滚等错轴时在 cfg 交换/取反）----
        public float AxisSignPitch = 1f;   // 键盘(非鼠标)通道 pitch 符号校准（RC 约定 W 上仰=+1；反了设 -1）
        public float AxisSignRoll = 1f;    // roll 符号校准（RC 约定 A 滚=+1）
        public float AxisSignYaw = 1f;     // yaw 符号校准（RC 约定 Q 左偏=-1 语义内建；反了设 -1）

        // ---- 雷达目标符号与锁定（2026-09-05，txt#2） ----
        public bool ShowTargetIcons = true;      // 驾驶时画雷达接触符号（敌空黄空心菱/敌水黄叉/友中立空绿圆/水绿叉）
        public bool ShowHud = true;              // 驾驶时画 HUD 读数（速度/高度/航向/俯仰坡度；鼠标飞控开时屏幕中心有准星）
        public int RwrMaxLabels = 6;             // RWR 单位代码标签同时显示的最大数量（告警优先；其余排队轮换）

        // ---- 39 机动（Notch）干扰 ----
        public bool NotchEnabled = true;         // 开启后：横切弹目线时可能让来袭导弹暂时丢失目标位置
        public float NotchSpeedMps = 100f;       // “去掉导弹速度后的相对接近率”低于该值（m/s）才判定
        public float NotchChance = 0.3f;         // 每 0.5s 判定一次的自动规避概率
        public float NotchDurationSec = 30f;     // 自动规避的强制直线持续时间（秒）
        // 手动 39+干扰弹：已改为满足条件直接指引到本次打出的箔条，不再有概率项
        public bool RadarOnlyTargetIcons = false; // 目标符号(黄菱形等)仅显示"雷达类传感器"探测到的（目视/红外等源不画）；头瞄/锁定不受影响（2026-09-07 用户）
        public float RadarLockRangeNm = 12f;     // 头瞄/循环锁定的敌目标距离上限（海里）
        public float RadarLockConeDeg = 4f;      // 头瞄锁定视线锥半角（度，屏幕中心）
        public float SurfLockConeDeg = 45f;      // 对海/对地制导弹"锁定状态(白框)"机头锥（度，相对机头）：目标须在 ±此角内才能进入/保持锁定（2026-09-09 用户）

        // ---- IR 空空弹发射前锁定（txt#3，2026-09-06） ----
        public float IrScanConeDeg = 2.5f;  // 扫描半角（度，屏中心圆）
        public float IrScanWindowSec = 2.5f; // 扫描窗口（秒；期间没锁到则需重按 R）
        public float IrLockRangeNm = 8f;    // IR 热源锁定距离上限（海里；且不超导弹 _maxLaunchRangeInMiles）
        public float IrPhaseTimeoutSec = 20f; // 未锁定/锁定待机超时（秒）→ 回"未启用"
        public float IrRangeMul = 1f;        // IR 锁定距离乘数（乘在导引头作用距离上）
        public float IrGimbalDeg = 0f;       // 导引头万向节角上限（度）：绿圈/搜索轴相对机头偏移 ≤ 此角，超则钳制（头瞄跟视线也不超）。0=用弹数据 _seekerGimbalFOV；弹数据无则不限
        public float IrWarmupSec = 0.5f;     // IR 弹预热/关闭延迟（秒）：未启用→未锁定 与 未锁定→未启用 两向各 0.5s 过渡

        // ---- 其它 ----
        public bool AutoExitIf3PacPiloting = true; // 3PAC 也在驾驶同一机（探测到 _3PAC.PilotController.PilotedObject）→ 自动退出，避免双写（预留；暂未实现探测）

        // ---- 第三人称鼠标飞控（类战雷）目标指示圈（2026-09-06 用户） ----
        public bool ShowTpAim = true;         // 鼠标飞控(F8)开启且非第一人称时，画 目标方向指示圈（屏心=回中基准）

        // ---- 撞地自毁（参考 3PAC：驾驶中碰到地面/海面即销毁本机并退出驾驶，2026-09-06 用户） ----
        public bool GroundCrash = true;       // 启用触地自毁（2026-09-07 双判据：停住"该动没动" + 贴地接触滑行）
        public float CrashStopMps = 5f;       // 判据1"该动没动"：地速 ≤ 该值（米/秒）视为基本停住（撞毁停住用）
        public float CrashStopSec = 0.3f;     // 判据1：连续停住超该秒数 → 判触地自毁
        public float CrashContactFt = 15f;    // 判据2"贴地滑行"：机头原点到表面净距 ≤ 该英尺即视为已触地（不看速度；原版只在原点<地表才毁，贴地滑行不会触发 → mod 补）
        public float CrashContactSec = 0.25f; // 判据2：净距达标累计（带衰减，容忍颠簸/弹跳）超该秒数 → 判触地自毁
        public float CrashImpactFt = 10f;     // 判据3"瞬时硬接触"：净距 ≤ 该英尺连续 CrashImpactSec(≈2帧)即毁——撞地瞬间被回弹顶高前抓住接触帧
        public float CrashImpactSec = 0.05f;  // 判据3：瞬时接触需持续的秒数（防单帧噪声）

        // ---- 俯仰机动增强·能量化（试验，2026-09-06 用户：把"改变的角度"折成"减去的速度"） ----
        // B 按住只是"解锁大幅俯仰响应"：机头每实际转过多少度，才按 PitchBoostSpeedLossPerDeg 扣掉相应速度；
        // 杆中立（不做机动）→ 不转、不扣速。不按 B = 原版 22°/s 无扣速。
        public KeyCode PitchBoostKey = KeyCode.B;     // （已废弃：B 键改为"解除攻角限制器"，见 AoaLimiterOffKey）
        public float PitchBoostRateDeg = 150f;        // 满杆时增强俯仰角速率（度/秒，原版约 22）
        public float PitchBoostSpeedLossPerDeg = 0.005f; // 每转过 1° 俯仰扣除的速度比例（能量税；转得多扣得多）
        public float PitchBoostFullKt = 300f;         // 增强俯仰满速率所需最低速度（节；≥此速度不受低速限制）
        public float PitchBoostMinKt = 120f;          // 增强俯仰完全失效速度（节；≤此速度不转）——300→120 线性减小转向率
        public bool GClamp = true;                    // 结构 G 钳制（按 ini MaxG 限满杆俯仰；false=关闭本 mod 的 G 钳，用于排查"G 到不了 MaxG"是否另一层限制）
        public float GClampSmoothPerSec = 6f;         // G 钳系数的低通速率（/秒）：越小越平滑、越防"高速上下抖"
        // 飞行姿态日志（2026-09-10 用户："记录飞行姿态 debug log，自查问题"）：
        // 需 mod 目录 debug.ini 里有 Enabled=1 才写（DirectFlight_debug.log），按 FlightLogHz 频率记一行。
        public bool FlightLog = true;
        public float FlightLogHz = 20f;               // 记录频率（Hz）
        // ---- 失速模拟（2026-09-10 用户：失速速度以下要能接着减速；低于失速速度后强制低头，速度越低幅度越大）----
        // 原版 FixedWingFlightPhysics.OnFixedUpdate 末句把 Velocity 硬钳在 _stallSpeed（下限），永远失速不了；
        // 本 mod 把这一钳解掉（Postfix 重算不钳的值），并在低于失速速度时接管俯仰命令强制低头。
        public bool StallEnabled = true;              // 启用失速模拟
        // ---- 攻角 / 推力矢量（2026-09-10 用户："为控制 mod 的飞机加上攻角机制"+"还要包括推力矢量"，先试试）----
        // 原版速度矢量恒等于机头（攻角恒 0）；本 mod 把"航迹方向"独立积分，再替换每帧位移 → 机头可以偏离航迹。
        // ★★ 气动模拟总开关（2026-09-10 用户）：整套气动模型（速度矢量/升力/失速/舵效等）
        //    默认**关** → 回到旧的直接操控（原版物理 + 本 mod 控制律直接写 controlInput）。
        //    面板 F11 里有《气动模拟》按钮。开 = 启用本 mod 的完整气动模型。
        public bool AeroSimEnabled = false;
        public bool AeroEnabled = true;               // 攻角/航迹细分开关（只在《气动模拟》开启时有效；关掉它=气动模型不接管）
        // 升力用归一化式 n = L/W = (ρ/ρ0)·(V/Vs)²·(α/α_crit)：只锚定游戏自带的失速速度
        // （游戏 `_wingArea`/`_wingSpan` 字段从不赋值，翼面积不可用；这个式子里常数全部约掉，最稳）
        // ==== 气动俯仰模型（2026-09-10 用户："制作气动模型，不直接杆量=偏转量"）====
        // 原版是运动学：杆量→角速度（机头想转多快转多快，跟攻角/动压无关，所以能拉出 90° 攻角）。
        // 这里改成**舵面-力矩**模型：
        //   杆量 → 升降舵偏转 δe；力矩 = 舵面(δe) + 静稳定恢复(−α) + 俯仰阻尼(−ω)，全部 ∝ 动压
        //   ω̇ = K·(q/q_ref)·(δe·α_满杆 − α − τ·ω)
        //   → 配平攻角 α = δe·α_满杆（与速度无关）；低速舵效差（响应慢）、高速舵效猛
        //   → "能拉出多大攻角"由**杆量上限**决定 → 攻角限制器夹杆量才有意义（按住 B 解除即可拉失速）
        public bool AeroPitchMomentEnabled = false;   // ⚠ 2026-09-10 用户："飞控强制作用于机身，气动跟随机身走" → 默认关（转动回到原版运动学：杆量→角速率），气动(速度矢量/升力/失速)照旧跟随
        public float AeroAlphaFullDeflectionDeg = 20f;// 满杆配平攻角（度）
        public float AeroPitchK = 130f;               // 俯仰刚度（1/秒²@参考动压）；固有频率 ≈ √(K·q比)。大=跟手
        public float AeroPitchDampTau = 0.15f;        // 俯仰阻尼时间常数（秒）
        public float AeroPitchRateMaxDeg = 55f;       // 机头俯仰角速率上限（度/秒，安全网；太大易过冲）
        // 阻尼稳定器（SAS）：松杆后自动抑制"机头弹跳/摆动"（自动抵消松杆残余力矩）。
        // 做法不写死阻尼值，而是按**阻尼比 ζ 目标**折算等效阻尼时间常数 τ = 2ζ/ω_n，
        // 所以任何速度下都不会过冲（ω_n 随动压变，τ 自动跟着变）。
        //   松杆（杆量≈0）→ ζ 大（过阻尼，稳、不弹跳）；拉杆 → ζ 小（保持响应跟手）
        public bool AeroSasEnabled = true;
        public float AeroSasZetaRelease = 0.95f;      // 松杆时的阻尼比目标（≈1 = 临界阻尼：不弹跳又不过分迟钝）
        public float AeroSasZetaStick = 0.4f;         // 满杆时的阻尼比目标（小 = 响应快；太小会过冲进失速）
        // 滚转/偏航 SAS（2026-09-10 用户："滚转/偏航舵面同样受气动影响，并且要有对应的 SAS"）：
        // 舵面权限本来就 ∝ 动压（气动）；这两项是**松杆时加强阻尼**的倍率——松杆 → 带宽×boost（不飘不摆、姿态保持），
        // 有杆量 → 回到 1（响应跟手）。跟俯仰的 ζ 目标同一思路，只是这两轴用"带宽倍率"表达。
        public float AeroSasRollBoost = 2.5f;         // 松杆时滚转阻尼倍率（1=关掉滚转 SAS）
        public float AeroSasYawBoost = 2f;            // 松杆时偏航阻尼倍率（1=关掉偏航 SAS）
        // 姿态保持（配平模拟）：杆量回中后锁住"松杆那一刻的机头仰角"，SAS 力矩把它维持住 ——
        // 否则静稳定力矩会把 α 拉回 0 → 升力消失 → 松杆就自行低头掉高（真机靠配平解决）。
        public bool AeroSasHoldPitch = true;
        public float AeroSasHoldStick = 0.08f;        // 杆量小于该值 → 进入姿态保持（0~1）
        // 保持权重在 holdStick→releaseStick 之间连续淡出（1→0），不是开关。band 越窄 = 小命令越容易推得动。
        public float AeroSasHoldReleaseStick = 0.12f; // 杆量到该值 → 保持权重归 0（2026-09-10：0.18→0.12，小修正也要能立刻生效）
        public float AeroSasHoldGain = 1.5f;          // 姿态保持力矩增益（×仰角误差弧度；1=与满杆同量级）
        // ==== 自动配平（2026-09-13 用户："完全不操作平飞时，机头会一直轻微往下俯"）====
        // 语义 = 真实飞机的 trim：**松杆后机头纹丝不动**，保持松杆那一刻的俯仰角。
        // 为什么必须有：当前默认走风标力矩路径（AeroPitchMomentEnabled=false），它把机头往速度矢量上
        // 掰(α→0)，而重力又持续下弯航迹，两者锁成一对**中性平衡**。日志实测（平飞、不动杆）：
        //   α 恒定 0.5°、n 恒定 0.73、pit 以 −0.5°/s **无限地**匀速下俯 —— 因为 θ̇ = γ̇ = (1−n)g/V 恒成立。
        //   不是发散，是永远不恢复。松杆后没有人管俯仰角，就是这个后果。
        // 做法：松杆记下 θ 当目标，并跳过风标力矩让配平独占俯仰。
        // 附带后果（几何必然，非 bug）：θ 锁住后航迹会继续下弯到 α 增到 n=1 为止，稳定在
        //   γ = θ − α_need（575kt 时 α_need≈0.7°，约 −0.7° 缓降 ≈ 690ft/min）。想连下沉也没有，
        //   要的是"保持航迹"而不是"保持俯仰角"，是另一套东西。
        public bool AutoTrimEnabled = true;
        public float AutoTrimStickThresh = 0.08f;     // 俯仰杆量小于该值视为"松杆"（0~1）
        public float AutoTrimReleaseStick = 0.12f;    // 杆量回到该值以上才退出配平（迟滞，防抖动）
        public float AutoTrimGain = 1.6f;             // 仰角误差（度）→ 配平角速率（度/秒）的增益
        public float AutoTrimRateMaxDeg = 25f;        // 配平角速率上限（度/秒；别抢杆）
        // 可选：把锁住的 θ 目标以该时间常数缓慢回平到 0°（秒）。**默认 0 = 不回平**，纯保持俯仰角。
        public float AutoTrimLevelTau = 0f;
        public float AutoTrimFadeVs = 1.15f;          // 空速低于该倍数（×1g 失速速度）时配平开始淡出
        public float AeroPitchRefMps = 150f;          // 参考空速（米/秒）：舵效按 (V/该值)² 缩放
        // ==== 滚转气动（2026-09-10 用户："滚转气动，偏航都做"）====
        // 副翼 → 滚转力矩：目标滚转率 = 杆量 × 满副翼滚转率；权限 ∝ 动压（低速滚得慢、高速滚得快）
        //   ω̇_roll = K_roll·(q/q_ref)·(目标滚转率 − 当前滚转率)  → 一阶逼近，时间常数 1/(K·动压比)
        public bool AeroRollMomentEnabled = false;    // 同上：关=滚转用原版运动学
        // ⚠ 满副翼滚转率默认取**飞机自己的 ini 数据**（`MaxRollRate`，即原版 turnSpeed.z）：
        // 鼠标控制律的阻尼项是按"杆量×MaxRollRate"这个量级标定的，用写死的大值会把阻尼顶满 → 滚不动。
        // ≤1 = 用飞机数据（推荐）；>1 = 用指定值覆盖。
        public float AeroRollRateMaxDeg = 0f;         // 0=用飞机 ini 的 MaxRollRate
        public float AeroRollK = 4f;                  // 滚转响应刚度（1/秒²@参考动压）
        // ==== 偏航气动（垂尾静稳定 + 方向舵）====
        // ω̇_yaw = K_yaw·(q/q_ref)·( δr·β_满舵 − β − τ_yaw·ω_yaw )
        //   松舵 → β 被垂尾自动掰回 0（真机风标效应）；这次不再靠"夹杆量"假装
        public bool AeroYawMomentEnabled = false;     // 同上：关=偏航用原版运动学（自动协调舵改由控制律发）
        // ⚠ 增益别开大（2026-09-10 用户"按 AD 似乎会偏航"）：机体滚转后，原来的攻角分量会在机体坐标里
        // 变成侧滑 β（β≈α·sin(坡度)），拉杆状态 α 有二三十度时一滚 β 就十几度 → 增益大了会产生巨大偏航力矩，
        // 看起来就是"按 A/D 在偏航"。所以静稳定/舵效都只给配平级的小量。
        public float AeroYawK = 3f;                   // 偏航响应刚度（1/秒²@参考动压；符号修对后可以给正常值）
        public float AeroYawRudderFullDeg = 8f;       // 满方向舵对应的配平侧滑角（度）
        public float AeroYawDampTau = 0.6f;           // 偏航阻尼时间常数（秒；静稳定调小后靠它压荷兰滚）
        public float AeroYawRateMaxDeg = 30f;         // 偏航角速率上限（度/秒，安全网）
        // 自动协调舵（auto-rudder）：玩家不踩舵时自动用方向舵把侧滑 β 压回 0，防"斜着飞"。
        public bool AeroAutoCoordEnabled = true;
        public float AeroAutoCoordGain = 0.15f;       // β(度) → 方向舵杆量（0.15≈5° 侧滑给 0.75 舵）
        public float AeroAutoCoordStickThresh = 0.05f;// |玩家 yaw 杆量| 小于它才算"没踩舵"
        // ==== 偏航转正（把速度矢量往机头方向掰，消除侧滑）====
        // 2026-09-12 用户："空速大于 220 节时，偏航的转正效应应该更强（现在会漂移）"；
        // 同日晚修正方向："F8 下 aim 直接操作机头，所以应该是偏航速度矢量往机头偏航矢量方向掰"；
        // 再修正幅度："这个修正幅度应该随着速度增加而增加，不是低速也直接摆正"
        //   → 低速端**从 0 起**（AeroYawAlignZeroKt 以下完全不修正，允许带侧滑飞/踩舵偏航），
        //     到 AeroYawAlignMaxKt 升到满增强；曲线取平方（近似动压 ∝ V²），低速更弱。
        // 转正速率 = K × (V/Ref)² × |β|(弧度) × 速度增强因子，再设上限当安全网。
        // 生效条件：**《气动模拟》开启 且 攻角限制器生效中**（2026-09-12 用户："这个限制在攻角限制器打开时才有效"
        //   —— 用 B 键解除限制器时不修正，自由飞让玩家自己握侧滑）。
        public bool AeroYawAlignEnabled = true;
        public float AeroYawAlignK = 0.6f;            // 转正刚度（1/秒 @参考动压；×|β|(rad) = 转正角速率）
        public float AeroYawAlignRefMps = 150f;       // 参考空速（米/秒）：转正权限按 (V/该值)² 缩放
        public float AeroYawAlignZeroKt = 90f;        // 起始空速（节）：**低于它完全不修正**（低速允许保持侧滑）
        public float AeroYawAlignMaxKt = 450f;        // 满增强空速（节）：到它升到 AeroYawAlignBoost（2026-09-12 用户："到 450 节才升满"）
        public float AeroYawAlignBoost = 2.5f;        // 满增强倍率（1=不额外增强，只靠动压自然缩放）
        public float AeroYawAlignMaxRateDeg = 15f;    // 转正角速率上限（度/秒，安全网）
        public float AeroYawAlignDeadbandDeg = 0.5f;  // β 死区（度）：小于它不动，免得追噪声抖
        // 运动学 + 气动舵效（三轴力矩模型全关时生效，2026-09-10 用户"鼠标直接操作机身更稳，气动决定舵效随速度"）：
        // 转动仍是"杆量→角速率"（稳），但速率上限 × 动压折算（=(V/AeroPitchRefMps)²，夹到 [Min,1]）。
        public bool AeroKinAuthEnabled = true;
        public float AeroKinAuthMin = 0.15f;          // 低速端舵效下限（0.15 = 最低保留 15%）
        // 运动学路径的**俯仰角速率倍率**（2026-09-12 用户："拉不出什么过载，开着攻角限制器格斗不过原版飞机"）。
        // 为什么需要：原版机型 `MaxPitchRate` 默认只有 15°/s，而我们的持续过载 = ω·V/g，于是过载被这个
        // "机头速率上限"卡死，而不是被升力/结构限制卡死——400 节只能拉 5.5G、300 节 3.4G、200 节 1.5G。
        // 放大它 → α 限制器（= 升力峰值 α_crit）成为真正的约束（物理上就该它限制瞬时过载），
        // 高过载再由 DirectFlightPilot 的 `ClampCommandToG`（机型 ini MaxG，默认 9G）兜底。
        // 1 = 原版速率（旧行为）；2 时 400 节可达 11G 速率权限 → 被 9G 钳住，300 节约 8.2G。
        public float AeroKinPitchRateMul = 2f;
        // 升力缩放（2026-09-10 用户："升力不足、瞬盘太小"）：模型把升力锚定在游戏失速速度上，
        // 给定 Vs 时最大过载就是 n_max=(V/Vs)²（344kt 只有 5.6G，真机同速能拉 7~9G）。
        // >1 = 提高有效 CLmax（等量于失速速度降低 √scale 倍）→ 瞬盘/稳盘一起变大。这是手感主旋钮。
        // 2026-09-12 用户："做 1：修失速锚点" —— 物理上 CLmax 与 1g 失速速度是同一件事的两面
        // （W = q·S·CLmax ⟺ Vs = √(2W/(ρ·S·CLmax))），不能一个变一个不变。所以这里把"有效 CLmax"
        // **一次性折算进有效失速速度**：vsEff = 机型失速速度 × FlapsStallSpeedFactor / √(AeroLiftScale × FlapsLiftFactor)，
        // 升力式随之退化成纯物理式 n = (V/vsEff)²·(α/α_stall)（不再叠 liftScale 乘子）。
        // 从此"升力峰值在哪、失速在哪"只有一个来源：失速模型 DirectFlightStall 与失速下限解锁
        // DirectFlightPatches 都改用同一个 vsEff —— 以前两处差 10%（干净）/ 35%（放襟翼）。
        // AeroLiftScale 现在的含义 = **机型失速速度修正系数**（>1 = 升力更强、失速更低速、瞬时过载更高）。
        // 想严格锚定机型标称失速速度，填 1.0。
        public float AeroLiftScale = 1.25f;
        public float AeroAlphaCritDeg = 18f;          // 失速攻角 α_stall（度）：升力峰值所在，也是失速门槛
        // ★ 2026-11-08 0.8.7：游戏自带完整 AoA 模型（StallAoANow / MaxAoA / EffectiveMaxG）。
        //   开启时气动模拟直接套用**该机自己的**迎角上限与结构过载，不再用下面写死的 18°。
        //   false = 回到旧的自定 AeroAlphaCritDeg / AoaLimiter 曲线。
        public bool AoaFromGame = true;
        // 2026-09-12 用户："做 2" —— 失速后升力改用 **Viterna 低展弦比外推**（公开工程拟合，见调研）：
        //   CL/CLmax = A1·sin2α + A2·cos²α/sinα,  A1 = CDmax/2,  CDmax = 1.11 + 0.018·AR
        // AR=3 → A1≈0.58；A2 由 α=α_stall 处 CL/CLmax=1 反解（随失速攻角变化）。
        // 形状约：20°→0.96、30°→0.84、45°→0.74、60°→0.57、90°→0（机头正上方升力归零，物理正确）。
        // 以前是"线性衰减到 35% 平台"：既偏低，又永远不会在 90° 归零。
        public float AeroAspectRatio = 3f;            // 展弦比 AR（Viterna 用；战斗机 2–4、运输机 7–10）
        public float AeroPostStallDropRangeDeg = 25f; // （形状已不用它，保留旧 cfg 兼容）
        public float AeroStallResidualLift = 0.5f;    // 失速后升力下限（占峰值；只在 α≤60° 段生效，
                                                      // 60° 以上交给 Viterna 自然衰减到 90° 归零）
        public float AeroStallMarginRatio = 0.3f;     // 失速严重度满值所需"攻角超出 α_crit"的比例
        public bool AeroGravityBend = true;           // 重力把航迹往下拉（dγ/dt = −g·cosγ/V）
        // 风标力矩（静稳定）：真机靠尾翼把机头掰回相对气流方向——没有它机头能一直横着飞。
        // 恢复角速率 ω = AeroWeathervaneRate × (动压/参考动压) × sin(攻角) × 失速因子
        public float AeroWeathervaneRate = 0.8f;      // 参考动压下的恢复角速率（1/秒；10° 攻角约 5~6°/s）
        public float AeroWeathervaneQRefKpa = 40f;    // 参考动压（kPa；250 m/s 海平面 ≈ 38 kPa）
        public float AeroStallStability = 0.6f;       // 失速后风标(恢复)力矩保留比例：机头跟着下坠的速度矢量走，0.6=还有些尾翼权限
        // 阻力：大攻角时 CD 从 ~0.03 涨到 1+ → 空速崩塌 → 重力接管（只加增量，不动原版基础阻力）
        // 诱导阻力系数（2026-09-12 用户："做 6"，6 只影响本机、不动原版 AI）。
        // 物理：D_i/W = k·CLmax·n²/动压比，k = 1/(π·AR·e)。AR=3、e=0.75 → k≈0.141；本模型 CLmax（归一化）≈1.27
        // → 系数 ≈ 0.18。以前填 0.08、又在算式里除以 liftScale²(1.5625) → 等效只有 0.051，**低约 3.5 倍**，
        // 后果是"边拉 9G 边加速"（400 节 9G 时诱导阻力只 5.3 m/s²，而满加力推力给 14.5 m/s²）。
        // 改到 0.18 后同一条件诱导阻力 ≈18 m/s² → 净减速 ≈ −4 m/s²，"瞬时盘旋 vs 持续盘旋"才真正存在。
        // ⚠ 原版 AI 不吃这套（原版阻力与迎角无关），所以这是**玩家单方面更真实**——格斗会变难，用户已知情。
        // 2026-09-13 用户："拉杆先出 11G 瞬时过载，然后大量掉速导致后面没有转弯速率 —— 建议调低一些诱导阻力"。
        // 尖峰的根因在攻角上限（见 AoaLimiterGMax，那个才是治本），这里只是把系数从物理标定值 0.18 往回收一档：
        // D_i ∝ n²，11G 尖峰时 n² 有 121 倍 → 收到 0.14 后再叠加 α 调度的削峰，拉杆掉速明显缓和，
        // 又不至于回到"边拉 9G 边加速"（那正是当初从 0.08 提到 0.18 要解决的问题）。
        public float AeroInducedDragK = 0.14f;
        // ★ 0.8.7 新版气动：直接调用游戏 AircraftPerformance.InducedDrag1g（用该机实测翼面/展弦比/
        //   InducedDragFactor），按当前过载 n² 放大。true 时下面的 AeroInducedDragK 只作回退。
        public bool AeroUseGameInducedDrag = true;
        public float AeroInducedDragScale = 1f;        // 原版诱导阻力倍率（1=原值；觉得掉速太狠可 0.8~0.9）
        public float AeroStallDragMps2 = 30f;         // 失速阻力（∝sin²α）在参考动压下的减速度（米/秒²；α=90° 时全量）
        public float AeroDragRefMps = 150f;           // 参考空速（米/秒）：阻力按 (V/该值)² 缩放
        // ==== 襟翼（2026-09-12 用户：按 F 开关；动画 Flaps_Takeoff / Flaps_Takeoff_Retract）====
        // 参考：3PAC 的 Flaps（_refs/3pac_src/3PAC.decompiled.cs:565-620）——失速速度 ×0.85、放襟翼限速 = 失速速度×1.6、
        // 超 ×1.8 自动收、额外减速 1.5 m/s²。本 mod 按用户要求做成气动量：
        //   ① 增升：有效 CLmax ×FlapsLiftScale，而升力 = CL·q → **速度越高，绝对增升越大**（用户要的"随速度提高升力"）；
        //   ② 降失速速度：Vs ∝ 1/√CLmax —— 现在**由 FlapsLiftScale 自动给出**（见上面 vsEff 的说明），
        //      FlapsStallSpeedFactor 只作额外微调；同时 α_stall 下调 FlapsAlphaDropDeg（真实 2–5°）；
        //   ③ 增诱导阻力：襟翼破坏展向流动、Oswald 效率 e 下降 → k=1/(π·AR·e) 变大 → ×FlapsInducedDragScale（"一点"）。
        public float FlapsLiftScale = 1.35f;          // 有效 CLmax 倍率（真实起飞襟翼 ΔCLmax ≈ +30%~40%）
        // 2026-09-12 用户："做 3"：真实里襟翼既增 CLmax、又**降低失速攻角 2~5°**（增弯度 + 前缘缝翼的
        // 效果是失速提前）。这里把失速攻角按该值下调（α_stall_有效 = AeroAlphaCritDeg − 该值），
        // 升力峰值与 Viterna 曲线起点一起跟着走。
        public float FlapsAlphaDropDeg = 3f;
        // ⚠ 2026-09-12：失速速度降低现在**由 FlapsLiftScale 自动给出**（vsEff 里 /√FlapsLiftScale），
        // 这个系数只作额外微调（1 = 不用额外，失速速度 ×1/√1.35 = 0.861）。
        // 以前它默认 0.85，与 FlapsLiftScale 是同一个物理效果算了两遍。
        public float FlapsStallSpeedFactor = 1f;
        public float FlapsInducedDragScale = 1.25f;   // 诱导阻力倍率（1=不额外加阻力）
        public float FlapsDeployMaxFactor = 1.6f;     // 放襟翼限速 = 1g 失速速度 × 该值（超过不许放，同 3PAC）
        public float FlapsAutoRetractFactor = 1.8f;   // 超速自动收襟翼 = 1g 失速速度 × 该值（同 3PAC）
        // 攻角限制器（FBW alpha limiter，2026-09-10 用户）：低速时限住能拉出的攻角，防止大攻角失速。
        // 超限时直接转机头回速度矢量（不写杆量），与操纵相抗；按住解除键可越过（做眼镜蛇那种）。
        public bool AoaLimiterEnabled = true;
        public KeyCode AoaLimiterOffKey = KeyCode.B;  // 按住=解除攻角限制器（原 PitchBoost 增强键改为本功能）
        public float AoaLimiterOffMaxKt = 530f;       // 解除只在**该空速以下**有效（超过则限制器照常生效，防高速大攻角超载）
        // 攻角限制器**生效的空速上限**（节）：超过它就不夹杆量（2026-09-10 定的 530）。
        // ⚠ 2026-09-12 用户："大于 480kt 拉杆会拉出非常大的攻角，速度掉下来才被限制器牵制" ——
        //   这条闸当时无害（机头速率只有 15°/s，α 涨不起来），但俯仰速率 ×AeroKinPitchRateMul 之后，
        //   530 节以上变成"没人管 α"的真空洞：只能靠结构 G 钳（低通 ~0.17s）兜，α 会大幅过冲。
        //   改成 **0 = 不限速（全程生效）**，需要旧的"高速放开"行为就填节数。
        public float AoaLimiterMaxSpeedKt = 0f;
        public float AoaLimiterMaxDeg = 18f;          // 高速端攻角上限（度）
        public float AoaLimiterMinDeg = 10f;          // 低速端攻角上限（度）——低速时限制更死
        public float AoaLimiterRefMps = 150f;         // 达到该空速（米/秒）用 MaxDeg
        public float AoaLimiterLowMps = 80f;          // 低于该空速用 MinDeg，中间线性
        // ★ 2026-09-13 用户："现在拉杆会先出一个 11G 的瞬时过载，然后大量掉速导致后面没有转弯速率——
        //   建议将攻角限制器改为速度高会略微变小"。上面那条曲线到 AoaLimiterRefMps 就**封顶在 MaxDeg**，
        //   但升力 n = qRatio·(α/α_stall)，qRatio=(V/vs)² —— 高速下同一个攻角产生的过载 ∝ V²。
        //   600kt 时 α=18° 对应 ~19G：限制器忠实地把 α 稳在 18°，结构 G 钳（反馈+低通）滞后半拍才缩杆
        //   → 先冒一个 11G 尖峰；那 1~2 秒里 n² 拖着的诱导阻力 + sin²α 的大攻角阻力把空速抽干
        //   → qRatio 掉下来 → 同样杆量再也拉不出过载 = "后面没有转弯速率"。
        //   这里改成**按过载反解攻角上限**（见 DirectFlightAero ⑫ 段的推导）：令稳态 n = AoaLimiterGMax，
        //   解出需要的 LimitDeg。低速 qRatio 小 → 反解值超过原曲线 → 不生效（保持上面那条）；
        //   速度越高收得越紧 = 用户要的"速度高略微变小"，而且多快都封在这个过载上。
        //   0 = 关闭（回到旧的固定 α 上限）。取略高于结构 G（ini MaxG，典型 9）→ G 钳只作最后兜底、不常介入。
        //   （反解已经把限制器渐进带的 ~0.8 折扣算进去了，所以填 9.5 实得就是 ~9.5G，不用自己乘系数。）
        public float AoaLimiterGMax = 9.5f;
        // 上面那条收紧后的**硬下限**（度）：极端高速（qRatio 极大）时别把杆量压到完全拉不动。
        public float AoaLimiterGFloorDeg = 4f;
        public float AoaLimiterRateDeg = 60f;         // （保留键，当前夹杆算法不用）
        public float AoaLimiterYawFactor = 0.75f;     // 偏航（侧滑）上限 = 攻角上限 × 该比例（2026-09-10 放宽 0.45→0.75：原太紧，准星回正被它拖慢）
        public float AoaLimiterYawMaxDeg = 0f;        // 直接指定偏航（侧滑）上限（度）；0 = 用上面的比例自动算
        public float AoaLimiterYawFadeWideDeg = 8f;   // 偏航限制的过渡带（度）：越大越"不突然夹死"
        // ⚠ 超前时间必须远小于俯仰回路周期（ω_n≈19rad/s → 周期 0.05s）。0.35s 相当于超大微分 → 放大 α̇ 噪声
        // → 限制器饱和时（大杆量）抖动（2026-09-10 用户"aim 角度一大就会抖"）。0.05s 是合适量级。
        public float AoaLimiterLeadSec = 0.05f;       // 攻角限制器的**超前时间**（秒）：按 α 变化率提前介入，防过冲（0=关掉动态限制）
        // 推力矢量（TVC）：推力作用在喷口方向（机头按杆量偏转），其垂直航迹分量把航迹掰过去
        public bool TvcEnabled = true;
        public float TvcMaxDeg = 20f;                 // 满杆时喷口偏转角（度）
        public float TvcPitchSign = 1f;               // 喷口俯仰偏转符号（实测反了就设 -1）
        public float TvcYawSign = 1f;                 // 喷口偏航偏转符号
        // 矢量**直接叠加给机体三轴**的权限，占**该机自己最大角速率**（ini MaxPitch/Yaw/RollRate）的比例。
        // 1 = 满推力+满杆时等价于全部舵面权限；低速舵面没权限时全靠它强行指向（2026-09-11 用户）。
        public float TvcAuthFactor = 0.5f;
        // 失速判据第二条：升力系数需求超 CLmax（= 经典 V < Vs·√n，自带速度/密度/重量/过载），与 3PAC 速度判据取较大者
        // 失速严重度（照 3PAC FixedWingStallModel）
        public float StallSeverityRangeKt = 40f;      // 严重度区间（节）：空速比"过载修正后的失速速度"低这么多 = 严重度 1（再乘机型 G 系数）
        public float StallGLoadSmooth = 6f;           // 过载平滑速率（/秒，3PAC StallGLoadSmoothingPerSec）
        // 失速物理效果（照 3PAC FixedWingStallPatch，全部不走杆量）
        // ⚠ 下面三项是"没有升力模型时"的土办法（3PAC 式）。现在失速由升力模型自然涌现
        // （升力<重力 → 速度矢量自己往下掉，机头被风标力矩跟着带下去），所以默认全关，留着只是给你手调。
        public float StallMaxSinkMps = 0f;            // 额外下沉速度（米/秒）；0=不用（靠升力亏损自然下坠）
        public float StallMaxDecelMps2 = 0f;          // 额外减速度（米/秒²）；0=不用（靠诱导+失速阻力）
        public float StallPitchRateDeg = 0f;          // 强制低头角速率（度/秒，直接转机体）；0=不用（靠风标力矩自然低头）
        // 失速时给相机/HUD 的"虚拟 aim 指正下方"（不参与飞控、不写杆量）
        public float StallPitchGain = 1f;             // 虚拟 aim 下压量（0~1：速度趋 0 时 aim 多接近正下方）
        public float StallPitchCurve = 1f;            // 虚拟 aim 下压曲线指数（1=线性）
        public float StallFloorMps = 0.5f;            // 解失速速度下限后的速度下限（米/秒，防归零/负值）
        public float TurnDecelCoef = 0.0058f;         // 转弯诱导阻力掉速系数 k：dv/dt = −k·v·(G−1)（0.0174 再减 1/3，2026-09-07 用户）
        // ---- 飞行员过载黑视（2026-09-07 用户：模拟大过载黑视 + 血条 + 画面变暗）----
        public bool PilotGBlackout = true;            // 启用飞行员过载黑视模拟
        public float PilotGStartG = 6f;               // G < 该值 不扣血（0）
        public float PilotGRefG = 9f;                 // 参考 G：线性扣血满速点（该 G 处速率=1/PilotGZeroSec；超该 G 同斜率外推更快）
        public float PilotGZeroSec = 15f;             // 线性扣血满速分母：9G(参考G) 满速 1/15 /s → 十五秒清空；6G=0、6~9G 线性（2026-09-07 用户定）；血条不冻结，清空后回落即回
        public float PilotGRecoverSec = 8f;           // 血条自然恢复：0→满约 8s（原 12s，2026-09-08 用户调快 1.5 倍；仅低G(<StartG)时恢复）
        public float PilotGBlackSec = 8f;             // 血条扣光后的黑视持续时间（秒；仅画面/操纵受限，血条不冻结可回升）
        public float PilotGControlFactor = 0.2f;      // 操纵能力下限（血条 0 时为 20%）；血条 <40% 线性降到该值
        public float PilotGControlAt = 0.4f;          // 血条低于该值开始线性失去操纵能力（到 0 时 PilotGControlFactor）
        public float PilotGMaxDark = 0.6f;            // 血条 ≤20% 时画面最暗透明度（不 100% 全黑；2026-09-09 用户 0.85→0.35→0.6）

        // ---- 驾驶音量衰减（进驾驶只压低本机"引擎声"，其它音不动；退出恢复，2026-09-06 用户） ----
        public bool CockpitVolumeAttenuate = true; // 驾驶中压低本机引擎音量
        public float CockpitVolumeLevel = 0.5f;    // 引擎声目标倍率（0.5=原音量的 50%）

        private readonly Dictionary<string, string> _kv =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public void Load()
        {
            try
            {
                string dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                string ini = Path.Combine(dir ?? "", "directflight.cfg");
                if (!File.Exists(ini)) return;

                foreach (string rawLine in File.ReadAllLines(ini))
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0 || line[0] == ';' || line[0] == '#') continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim();
                    string val = line.Substring(eq + 1).Trim();
                    int sem = val.IndexOf(';');
                    if (sem >= 0) val = val.Substring(0, sem).Trim();
                    _kv[key] = val;
                }

                TogglePanel = ReadKey("TogglePanel", TogglePanel);
                HeliConsoleKey = ReadKey("HeliConsoleKey", HeliConsoleKey);
                HeliConsoleCtrl = ReadBool("HeliConsoleCtrl", HeliConsoleCtrl);
                EnterExitPilot = ReadKey("EnterExitPilot", EnterExitPilot);
                MouseFlightToggle = ReadKey("MouseFlightToggle", MouseFlightToggle);
                PitchUp = ReadKey("PitchUp", PitchUp);
                PitchDown = ReadKey("PitchDown", PitchDown);
                RollLeft = ReadKey("RollLeft", RollLeft);
                RollRight = ReadKey("RollRight", RollRight);
                YawLeft = ReadKey("YawLeft", YawLeft);
                YawRight = ReadKey("YawRight", YawRight);
                ThrottleUp = ReadKey("ThrottleUp", ThrottleUp);
                ThrottleDown = ReadKey("ThrottleDown", ThrottleDown);
                ThrottleUpAlt = ReadKey("ThrottleUpAlt", ThrottleUpAlt);
                ThrottleDownAlt = ReadKey("ThrottleDownAlt", ThrottleDownAlt);
                LookFreezeKey = ReadKey("LookFreezeKey", LookFreezeKey);

                RampUpTime = ReadFloat("RampUpTime", RampUpTime);
                RampDownTime = ReadFloat("RampDownTime", RampDownTime);
                ThrottleRampTime = ReadFloat("ThrottleRampTime", ThrottleRampTime);
                ControlSmoothing = ReadFloat("ControlSmoothing", ControlSmoothing);
                MouseStickGain = ReadFloat("MouseStickGain", MouseStickGain);
                MouseFlightSensitivity = Mathf.Max(0.1f, ReadFloat("MouseFlightSensitivity", MouseFlightSensitivity));
                MouseFlightAggressiveTurnDeg = Mathf.Max(0.01f, ReadFloat("MouseFlightAggressiveTurnDeg", MouseFlightAggressiveTurnDeg));
                MouseAimMaxDeg = ReadFloat("MouseAimMaxDeg", MouseAimMaxDeg);
                MouseStickReturn = ReadFloat("MouseStickReturn", MouseStickReturn);
                MouseFlightInvertY = ReadBool("MouseFlightInvertY", MouseFlightInvertY);
                MousePitchGain = ReadFloat("MousePitchGain", MousePitchGain);
                MousePitchDamp = ReadFloat("MousePitchDamp", MousePitchDamp);
                MousePitchDampNearAimEnabled = ReadBool("MousePitchDampNearAimEnabled", MousePitchDampNearAimEnabled);
                MousePitchDampNearAimDeg = Mathf.Max(0f, ReadFloat("MousePitchDampNearAimDeg", MousePitchDampNearAimDeg));
                MousePitchDampNearAimAdd = Mathf.Max(0f, ReadFloat("MousePitchDampNearAimAdd", MousePitchDampNearAimAdd));
                MouseRollLateralDeg = ReadFloat("MouseRollLateralDeg", MouseRollLateralDeg);
                MouseBankHold = ReadFloat("MouseBankHold", MouseBankHold);
                MouseRollDamp = ReadFloat("MouseRollDamp", MouseRollDamp);
                MouseRollDampNearAimEnabled = ReadBool("MouseRollDampNearAimEnabled", MouseRollDampNearAimEnabled);
                MouseRollDampNearAimDeg = ReadFloat("MouseRollDampNearAimDeg", MouseRollDampNearAimDeg);
                MouseRollDampNearAimAdd = ReadFloat("MouseRollDampNearAimAdd", MouseRollDampNearAimAdd);
                MouseBankMaxDeg = ReadFloat("MouseBankMaxDeg", MouseBankMaxDeg);
                MouseBankSlewDeg = ReadFloat("MouseBankSlewDeg", MouseBankSlewDeg);
                MouseYawGain = ReadFloat("MouseYawGain", MouseYawGain);
                MouseYawFullDeg = Mathf.Max(0f, ReadFloat("MouseYawFullDeg", MouseYawFullDeg));
                MouseYawCmd = ReadFloat("MouseYawCmd", MouseYawCmd);
                HeliAimSensitivity = Mathf.Max(0.1f, ReadFloat("HeliAimSensitivity", HeliAimSensitivity));
                HeliPitchGain = ReadFloat("HeliPitchGain", HeliPitchGain);
                HeliYawGain = ReadFloat("HeliYawGain", HeliYawGain);
                HeliCollectiveRate = Mathf.Max(0.01f, ReadFloat("HeliCollectiveRate", HeliCollectiveRate));
                HeliStartCollective = Mathf.Clamp01(ReadFloat("HeliStartCollective", HeliStartCollective));
                HeliPitchSign = ReadFloat("HeliPitchSign", HeliPitchSign);
                HeliRollSign = ReadFloat("HeliRollSign", HeliRollSign);
                HeliYawSign = ReadFloat("HeliYawSign", HeliYawSign);
                HeliRotateRateDeg = Mathf.Max(1f, ReadFloat("HeliRotateRateDeg", HeliRotateRateDeg));
                HeliPitchRateCmdDeg = Mathf.Max(0f, ReadFloat("HeliPitchRateCmdDeg", HeliPitchRateCmdDeg));
                HeliYawRateCmdDeg = Mathf.Max(0f, ReadFloat("HeliYawRateCmdDeg", HeliYawRateCmdDeg));
                HeliRollRateCmdDeg = Mathf.Max(0f, ReadFloat("HeliRollRateCmdDeg", HeliRollRateCmdDeg));
                HeliRollLevelGain = Mathf.Max(0f, ReadFloat("HeliRollLevelGain", HeliRollLevelGain));
                HeliRateResponse = Mathf.Max(0.1f, ReadFloat("HeliRateResponse", HeliRateResponse));
                HeliThrustG = Mathf.Max(0f, ReadFloat("HeliThrustG", HeliThrustG));
                HeliDragH = Mathf.Max(0f, ReadFloat("HeliDragH", HeliDragH));
                HeliDragV = Mathf.Max(0f, ReadFloat("HeliDragV", HeliDragV));
                HeliMaxSpeedKt = Mathf.Max(1f, ReadFloat("HeliMaxSpeedKt", HeliMaxSpeedKt));
                HeliCiwsGroundDamageScale = Mathf.Max(0f, ReadFloat("HeliCiwsGroundDamageScale", HeliCiwsGroundDamageScale));
                HeliOpticalZoom = Mathf.Max(1f, ReadFloat("HeliOpticalZoom", HeliOpticalZoom));
                HeliOpticalZoomMin = Mathf.Max(1f, ReadFloat("HeliOpticalZoomMin", HeliOpticalZoomMin));
                HeliOpticalZoomMax = Mathf.Max(HeliOpticalZoomMin + 0.01f, ReadFloat("HeliOpticalZoomMax", HeliOpticalZoomMax));
                HeliOpticalSensitivity = Mathf.Max(0.05f, ReadFloat("HeliOpticalSensitivity", HeliOpticalSensitivity));
                HeliOpticalSmoothRate = Mathf.Max(0f, ReadFloat("HeliOpticalSmoothRate", HeliOpticalSmoothRate));
                HeliOpticalViewSmoothRate = Mathf.Max(0f, ReadFloat("HeliOpticalViewSmoothRate", HeliOpticalViewSmoothRate));
                FocusSnapDeg = Mathf.Clamp(ReadFloat("FocusSnapDeg", FocusSnapDeg), 0.05f, 15f);
                FocusSnapAirDeg = Mathf.Clamp(ReadFloat("FocusSnapAirDeg", FocusSnapAirDeg), FocusSnapDeg, 30f);
                HeliHoverKey = ReadKey("HeliHoverKey", HeliHoverKey);
                HeliHoverClimbRate = Mathf.Max(0.01f, ReadFloat("HeliHoverClimbRate", HeliHoverClimbRate));
                HeliHoverClimbMps = Mathf.Max(0.1f, ReadFloat("HeliHoverClimbMps", HeliHoverClimbMps));
                HeliHoverClimbGain = Mathf.Max(0f, ReadFloat("HeliHoverClimbGain", HeliHoverClimbGain));
                HeliHoverPitchPerSpeed = Mathf.Max(0f, ReadFloat("HeliHoverPitchPerSpeed", HeliHoverPitchPerSpeed));
                HeliHoverRollPerSpeed = Mathf.Max(0f, ReadFloat("HeliHoverRollPerSpeed", HeliHoverRollPerSpeed));
                HeliHoverMaxAngle = Mathf.Max(1f, ReadFloat("HeliHoverMaxAngle", HeliHoverMaxAngle));
                HeliHoverAttGain = Mathf.Max(0f, ReadFloat("HeliHoverAttGain", HeliHoverAttGain));
                LaserSnapDeg = Mathf.Clamp(ReadFloat("LaserSnapDeg", LaserSnapDeg), 0f, 10f);
                MouseBankPitchComp = Mathf.Max(0f, ReadFloat("MouseBankPitchComp", MouseBankPitchComp));
                MouseBankPitchCompFadeDeg = Mathf.Max(0f, ReadFloat("MouseBankPitchCompFadeDeg", MouseBankPitchCompFadeDeg));
                MouseLargeAngleMinOffDeg = Mathf.Max(0f, ReadFloat("MouseLargeAngleMinOffDeg", MouseLargeAngleMinOffDeg));
                MouseLargeAngleMinOffBlendDeg = Mathf.Max(0.05f, ReadFloat("MouseLargeAngleMinOffBlendDeg", MouseLargeAngleMinOffBlendDeg));
                MouseLargeDownDeg = Mathf.Max(0f, ReadFloat("MouseLargeDownDeg", MouseLargeDownDeg));
                MouseLargeDownBlendDeg = Mathf.Max(0.05f, ReadFloat("MouseLargeDownBlendDeg", MouseLargeDownBlendDeg));
                MouseLargeAlignGapDeg = ReadFloat("MouseLargeAlignGapDeg", MouseLargeAlignGapDeg);
                MouseLargeRollDivDeg = ReadFloat("MouseLargeRollDivDeg", MouseLargeRollDivDeg);
                MouseLargeFaceLatX = ReadFloat("MouseLargeFaceLatX", MouseLargeFaceLatX);
                MouseLargeAngleEnable = ReadBool("MouseLargeAngleEnable", MouseLargeAngleEnable);
                MouseBankPerDeg = ReadFloat("MouseBankPerDeg", MouseBankPerDeg);
                MouseLargeAngleStartDeg = ReadFloat("MouseLargeAngleStartDeg", MouseLargeAngleStartDeg);
                MouseFaceModeBankThresh = ReadFloat("MouseFaceModeBankThresh", MouseFaceModeBankThresh);
                MouseFaceBellyLatDeg = ReadFloat("MouseFaceBellyLatDeg", MouseFaceBellyLatDeg);
                MouseLevelOnAimDeg = ReadFloat("MouseLevelOnAimDeg", MouseLevelOnAimDeg);
                MouseLevelBankGain = ReadFloat("MouseLevelBankGain", MouseLevelBankGain);
                MouseLevelPitchGain = ReadFloat("MouseLevelPitchGain", MouseLevelPitchGain);
                MouseFaceRollDamp = ReadFloat("MouseFaceRollDamp", MouseFaceRollDamp);
                MouseAimUpKeepEnabled = ReadBool("MouseAimUpKeepEnabled", MouseAimUpKeepEnabled);
                MouseAimUpKeepTiltDeg = ReadFloat("MouseAimUpKeepTiltDeg", MouseAimUpKeepTiltDeg);
                MouseLargeAngleBlendDeg = ReadFloat("MouseLargeAngleBlendDeg", MouseLargeAngleBlendDeg);
                MouseYawConeDeg = ReadFloat("MouseYawConeDeg", MouseYawConeDeg);
                DirectYawEnabled = ReadBool("DirectYawEnabled", DirectYawEnabled);
                DirectYawRateMaxDeg = ReadFloat("DirectYawRateMaxDeg", DirectYawRateMaxDeg);
                DirectYawResponse = ReadFloat("DirectYawResponse", DirectYawResponse);
                YawAngleLimitEnabled = ReadBool("YawAngleLimitEnabled", YawAngleLimitEnabled);
                YawAngleLimitLowDeg = ReadFloat("YawAngleLimitLowDeg", YawAngleLimitLowDeg);
                YawAngleLimitHighDeg = ReadFloat("YawAngleLimitHighDeg", YawAngleLimitHighDeg);
                YawAngleLimitFadeWideDeg = ReadFloat("YawAngleLimitFadeWideDeg", YawAngleLimitFadeWideDeg);
                MouseYawConeFadeWideDeg = ReadFloat("MouseYawConeFadeWideDeg", MouseYawConeFadeWideDeg);
                MouseAimSmooth = ReadBool("MouseAimSmooth", MouseAimSmooth);
                MouseAimDamping = ReadFloat("MouseAimDamping", MouseAimDamping);
                ThrottleStart = ReadFloat("ThrottleStart", ThrottleStart);
                ThrottleBrakeThreshold = ReadFloat("ThrottleBrakeThreshold", ThrottleBrakeThreshold);
                AutoExitOnSelectChange = ReadBool("AutoExitOnSelectChange", AutoExitOnSelectChange);
                AxisSignPitch = ReadFloat("AxisSignPitch", AxisSignPitch);
                AxisSignRoll = ReadFloat("AxisSignRoll", AxisSignRoll);
                AxisSignYaw = ReadFloat("AxisSignYaw", AxisSignYaw);
                RadarLockModeKey = ReadKey("RadarLockModeKey", RadarLockModeKey);
                RadarLockKey = ReadKey("RadarLockKey", RadarLockKey);
                HudCycleKey = ReadKey("HudCycleKey", HudCycleKey);
                FireKey = ReadKey("FireKey", FireKey);
                WeaponCycleKey = ReadKey("WeaponCycleKey", WeaponCycleKey);
                IrLockKey = ReadKey("IrLockKey", IrLockKey);
                CountermeasuresKey = ReadKey("CountermeasuresKey", CountermeasuresKey);
                FlapsKey = ReadKey("FlapsKey", FlapsKey);
                FocusKey = ReadKey("FocusKey", FocusKey);
                FocusLongPressSec = Mathf.Clamp(ReadFloat("FocusLongPressSec", FocusLongPressSec), 0.2f, 3f);
                HeliSelectedFireKey = ReadKey("HeliSelectedFireKey", HeliSelectedFireKey);
                HeliSecondaryFireKey = ReadKey("HeliSecondaryFireKey", HeliSecondaryFireKey);
                LaserToggleKey = ReadKey("LaserToggleKey", LaserToggleKey);
                HeliOpticalKey = ReadKey("HeliOpticalKey", HeliOpticalKey);
                HeliOpticalModeKey = ReadKey("HeliOpticalModeKey", HeliOpticalModeKey);
                ThirdPersonNightVisionKey = ReadKey("ThirdPersonNightVisionKey", ThirdPersonNightVisionKey);
                HeliMissileViewKey = ReadKey("HeliMissileViewKey", HeliMissileViewKey);
                CinemaFilterKey = ReadKey("CinemaFilterKey", CinemaFilterKey);
                FocusMaxRangeKm = Mathf.Clamp(ReadFloat("FocusMaxRangeKm", FocusMaxRangeKm), 0.5f, 100f);
                FocusSlewStopSec = Mathf.Clamp(ReadFloat("FocusSlewStopSec", FocusSlewStopSec), 0.02f, 2f);
                RadarToggleKey = ReadKey("RadarToggleKey", RadarToggleKey);
                IsolateExtraActions = ReadString("IsolateExtraActions", IsolateExtraActions);
                FlapsLiftScale = ReadFloat("FlapsLiftScale", FlapsLiftScale);
                FlapsStallSpeedFactor = ReadFloat("FlapsStallSpeedFactor", FlapsStallSpeedFactor);
                FlapsAlphaDropDeg = ReadFloat("FlapsAlphaDropDeg", FlapsAlphaDropDeg);
                FlapsInducedDragScale = ReadFloat("FlapsInducedDragScale", FlapsInducedDragScale);
                FlapsDeployMaxFactor = ReadFloat("FlapsDeployMaxFactor", FlapsDeployMaxFactor);
                FlapsAutoRetractFactor = ReadFloat("FlapsAutoRetractFactor", FlapsAutoRetractFactor);
                AeroYawAlignEnabled = ReadBool("AeroYawAlignEnabled", AeroYawAlignEnabled);
                AeroYawAlignK = ReadFloat("AeroYawAlignK", AeroYawAlignK);
                AeroYawAlignRefMps = ReadFloat("AeroYawAlignRefMps", AeroYawAlignRefMps);
                AeroYawAlignZeroKt = ReadFloat("AeroYawAlignZeroKt", AeroYawAlignZeroKt);
                AeroYawAlignMaxKt = ReadFloat("AeroYawAlignMaxKt", AeroYawAlignMaxKt);
                AeroYawAlignBoost = ReadFloat("AeroYawAlignBoost", AeroYawAlignBoost);
                AeroYawAlignMaxRateDeg = ReadFloat("AeroYawAlignMaxRateDeg", AeroYawAlignMaxRateDeg);
                AeroYawAlignDeadbandDeg = ReadFloat("AeroYawAlignDeadbandDeg", AeroYawAlignDeadbandDeg);
                UseDfChase = ReadBool("UseDfChase", UseDfChase);
                ChaseLookKey = ReadKey("ChaseLookKey", ChaseLookKey);
                ChaseRmbZoomKey = ReadKey("ChaseRmbZoomKey", ChaseRmbZoomKey);
                ChaseLookSensitivity = ReadFloat("ChaseLookSensitivity", ChaseLookSensitivity);
                ChaseBack = ReadFloat("ChaseBack", ChaseBack);
                ChaseHeight = ReadFloat("ChaseHeight", ChaseHeight);
                AutoChaseDistance = ReadBool("AutoChaseDistance", AutoChaseDistance);
                AutoChaseFill = ReadFloat("AutoChaseFill", AutoChaseFill);
                ChaseSmooth = ReadFloat("ChaseSmooth", ChaseSmooth);
                FpsFov = ReadFloat("FpsFov", FpsFov);
                IrScanConeDeg = ReadFloat("IrScanConeDeg", IrScanConeDeg);
                IrScanWindowSec = ReadFloat("IrScanWindowSec", IrScanWindowSec);
                IrLockRangeNm = ReadFloat("IrLockRangeNm", IrLockRangeNm);
                IrPhaseTimeoutSec = ReadFloat("IrPhaseTimeoutSec", IrPhaseTimeoutSec);
                IrRangeMul = ReadFloat("IrRangeMul", IrRangeMul);
                IrGimbalDeg = ReadFloat("IrGimbalDeg", IrGimbalDeg);
                IrWarmupSec = ReadFloat("IrWarmupSec", IrWarmupSec);
                ShowTargetIcons = ReadBool("ShowTargetIcons", ShowTargetIcons);
                ShowHud = ReadBool("ShowHud", ShowHud);
                RwrMaxLabels = Mathf.Clamp((int)ReadFloat("RwrMaxLabels", RwrMaxLabels), 0, 32);
                NotchEnabled = ReadBool("NotchEnabled", NotchEnabled);
                NotchSpeedMps = Mathf.Max(0f, ReadFloat("NotchSpeedMps", NotchSpeedMps));
                NotchChance = Mathf.Clamp01(ReadFloat("NotchChance", NotchChance));
                NotchDurationSec = Mathf.Clamp(ReadFloat("NotchDurationSec", NotchDurationSec), 0.1f, 30f);
                RadarOnlyTargetIcons = ReadBool("RadarOnlyTargetIcons", RadarOnlyTargetIcons);
                ShowTpAim = ReadBool("ShowTpAim", ShowTpAim);
                RadarLockRangeNm = ReadFloat("RadarLockRangeNm", RadarLockRangeNm);
                RadarLockConeDeg = ReadFloat("RadarLockConeDeg", RadarLockConeDeg);
                SurfLockConeDeg = ReadFloat("SurfLockConeDeg", SurfLockConeDeg);
                AutoExitIf3PacPiloting = ReadBool("AutoExitIf3PacPiloting", AutoExitIf3PacPiloting);
                GroundCrash = ReadBool("GroundCrash", GroundCrash);
                CrashStopMps = ReadFloat("CrashStopMps", CrashStopMps);
                CrashStopSec = ReadFloat("CrashStopSec", CrashStopSec);
                CrashContactFt = ReadFloat("CrashContactFt", CrashContactFt);
                CrashContactSec = ReadFloat("CrashContactSec", CrashContactSec);
                CrashImpactFt = ReadFloat("CrashImpactFt", CrashImpactFt);
                CrashImpactSec = ReadFloat("CrashImpactSec", CrashImpactSec);
                PitchBoostKey = ReadKey("PitchBoostKey", PitchBoostKey);
                AoaLimiterEnabled = ReadBool("AoaLimiterEnabled", AoaLimiterEnabled);
                AoaLimiterOffKey = ReadKey("AoaLimiterOffKey", AoaLimiterOffKey);
                AoaLimiterMaxDeg = ReadFloat("AoaLimiterMaxDeg", AoaLimiterMaxDeg);
                AoaLimiterMinDeg = ReadFloat("AoaLimiterMinDeg", AoaLimiterMinDeg);
                AoaLimiterRefMps = ReadFloat("AoaLimiterRefMps", AoaLimiterRefMps);
                AoaLimiterLowMps = ReadFloat("AoaLimiterLowMps", AoaLimiterLowMps);
                AoaLimiterGMax = ReadFloat("AoaLimiterGMax", AoaLimiterGMax);
                AoaLimiterGFloorDeg = ReadFloat("AoaLimiterGFloorDeg", AoaLimiterGFloorDeg);
                AoaLimiterRateDeg = ReadFloat("AoaLimiterRateDeg", AoaLimiterRateDeg);
                AoaLimiterOffMaxKt = ReadFloat("AoaLimiterOffMaxKt", AoaLimiterOffMaxKt);
                AoaLimiterMaxSpeedKt = ReadFloat("AoaLimiterMaxSpeedKt", AoaLimiterMaxSpeedKt);
                AoaLimiterYawFactor = ReadFloat("AoaLimiterYawFactor", AoaLimiterYawFactor);
                AoaLimiterYawMaxDeg = ReadFloat("AoaLimiterYawMaxDeg", AoaLimiterYawMaxDeg);
                AoaLimiterYawFadeWideDeg = ReadFloat("AoaLimiterYawFadeWideDeg", AoaLimiterYawFadeWideDeg);
                AoaLimiterLeadSec = ReadFloat("AoaLimiterLeadSec", AoaLimiterLeadSec);
                PitchBoostRateDeg = ReadFloat("PitchBoostRateDeg", PitchBoostRateDeg);
                PitchBoostSpeedLossPerDeg = ReadFloat("PitchBoostSpeedLossPerDeg", PitchBoostSpeedLossPerDeg);
                PitchBoostFullKt = ReadFloat("PitchBoostFullKt", PitchBoostFullKt);
                PitchBoostMinKt = ReadFloat("PitchBoostMinKt", PitchBoostMinKt);

                // ---- 攻角 / 升力 / 推力矢量（2026-09-10）----
                AeroSimEnabled = ReadBool("AeroSimEnabled", AeroSimEnabled);
                AeroEnabled = ReadBool("AeroEnabled", AeroEnabled);
                AeroPitchMomentEnabled = ReadBool("AeroPitchMomentEnabled", AeroPitchMomentEnabled);
                AeroAlphaFullDeflectionDeg = ReadFloat("AeroAlphaFullDeflectionDeg", AeroAlphaFullDeflectionDeg);
                AeroPitchK = ReadFloat("AeroPitchK", AeroPitchK);
                AeroPitchDampTau = ReadFloat("AeroPitchDampTau", AeroPitchDampTau);
                AeroPitchRateMaxDeg = ReadFloat("AeroPitchRateMaxDeg", AeroPitchRateMaxDeg);
                AeroSasEnabled = ReadBool("AeroSasEnabled", AeroSasEnabled);
                AeroSasZetaRelease = ReadFloat("AeroSasZetaRelease", AeroSasZetaRelease);
                AeroSasZetaStick = ReadFloat("AeroSasZetaStick", AeroSasZetaStick);
                AeroSasRollBoost = ReadFloat("AeroSasRollBoost", AeroSasRollBoost);
                AeroSasYawBoost = ReadFloat("AeroSasYawBoost", AeroSasYawBoost);
                AeroSasHoldPitch = ReadBool("AeroSasHoldPitch", AeroSasHoldPitch);
                AeroSasHoldStick = ReadFloat("AeroSasHoldStick", AeroSasHoldStick);
                AeroSasHoldReleaseStick = ReadFloat("AeroSasHoldReleaseStick", AeroSasHoldReleaseStick);
                AeroSasHoldGain = ReadFloat("AeroSasHoldGain", AeroSasHoldGain);
                AutoTrimEnabled = ReadBool("AutoTrimEnabled", AutoTrimEnabled);
                AutoTrimStickThresh = ReadFloat("AutoTrimStickThresh", AutoTrimStickThresh);
                AutoTrimReleaseStick = ReadFloat("AutoTrimReleaseStick", AutoTrimReleaseStick);
                AutoTrimGain = ReadFloat("AutoTrimGain", AutoTrimGain);
                AutoTrimRateMaxDeg = ReadFloat("AutoTrimRateMaxDeg", AutoTrimRateMaxDeg);
                AutoTrimLevelTau = ReadFloat("AutoTrimLevelTau", AutoTrimLevelTau);
                AutoTrimFadeVs = ReadFloat("AutoTrimFadeVs", AutoTrimFadeVs);
                AeroPitchRefMps = ReadFloat("AeroPitchRefMps", AeroPitchRefMps);
                AeroRollMomentEnabled = ReadBool("AeroRollMomentEnabled", AeroRollMomentEnabled);
                AeroRollRateMaxDeg = ReadFloat("AeroRollRateMaxDeg", AeroRollRateMaxDeg);
                AeroRollK = ReadFloat("AeroRollK", AeroRollK);
                AeroYawMomentEnabled = ReadBool("AeroYawMomentEnabled", AeroYawMomentEnabled);
                AeroYawK = ReadFloat("AeroYawK", AeroYawK);
                AeroYawRudderFullDeg = ReadFloat("AeroYawRudderFullDeg", AeroYawRudderFullDeg);
                AeroYawDampTau = ReadFloat("AeroYawDampTau", AeroYawDampTau);
                AeroYawRateMaxDeg = ReadFloat("AeroYawRateMaxDeg", AeroYawRateMaxDeg);
                AeroAutoCoordEnabled = ReadBool("AeroAutoCoordEnabled", AeroAutoCoordEnabled);
                AeroAutoCoordGain = ReadFloat("AeroAutoCoordGain", AeroAutoCoordGain);
                AeroAutoCoordStickThresh = ReadFloat("AeroAutoCoordStickThresh", AeroAutoCoordStickThresh);
                AeroKinAuthEnabled = ReadBool("AeroKinAuthEnabled", AeroKinAuthEnabled);
                AeroKinAuthMin = ReadFloat("AeroKinAuthMin", AeroKinAuthMin);
                AeroKinPitchRateMul = ReadFloat("AeroKinPitchRateMul", AeroKinPitchRateMul);
                AeroLiftScale = ReadFloat("AeroLiftScale", AeroLiftScale);
                AeroAlphaCritDeg = ReadFloat("AeroAlphaCritDeg", AeroAlphaCritDeg);
                AoaFromGame = ReadBool("AoaFromGame", AoaFromGame);
                AeroAspectRatio = ReadFloat("AeroAspectRatio", AeroAspectRatio);
                AeroPostStallDropRangeDeg = ReadFloat("AeroPostStallDropRangeDeg", AeroPostStallDropRangeDeg);
                AeroStallResidualLift = ReadFloat("AeroStallResidualLift", AeroStallResidualLift);
                AeroStallMarginRatio = ReadFloat("AeroStallMarginRatio", AeroStallMarginRatio);
                AeroGravityBend = ReadBool("AeroGravityBend", AeroGravityBend);
                AeroWeathervaneRate = ReadFloat("AeroWeathervaneRate", AeroWeathervaneRate);
                AeroWeathervaneQRefKpa = ReadFloat("AeroWeathervaneQRefKpa", AeroWeathervaneQRefKpa);
                AeroStallStability = ReadFloat("AeroStallStability", AeroStallStability);
                AeroInducedDragK = ReadFloat("AeroInducedDragK", AeroInducedDragK);
                AeroUseGameInducedDrag = ReadBool("AeroUseGameInducedDrag", AeroUseGameInducedDrag);
                AeroInducedDragScale = ReadFloat("AeroInducedDragScale", AeroInducedDragScale);
                AeroStallDragMps2 = ReadFloat("AeroStallDragMps2", AeroStallDragMps2);
                AeroDragRefMps = ReadFloat("AeroDragRefMps", AeroDragRefMps);
                TvcEnabled = ReadBool("TvcEnabled", TvcEnabled);
                TvcMaxDeg = ReadFloat("TvcMaxDeg", TvcMaxDeg);
                TvcPitchSign = ReadFloat("TvcPitchSign", TvcPitchSign);
                TvcYawSign = ReadFloat("TvcYawSign", TvcYawSign);
                TvcAuthFactor = ReadFloat("TvcAuthFactor", TvcAuthFactor);
                // 失速（3PAC 式可选项 + 速度判据）
                StallEnabled = ReadBool("StallEnabled", StallEnabled);
                StallSeverityRangeKt = ReadFloat("StallSeverityRangeKt", StallSeverityRangeKt);
                StallGLoadSmooth = ReadFloat("StallGLoadSmooth", StallGLoadSmooth);
                StallMaxSinkMps = ReadFloat("StallMaxSinkMps", StallMaxSinkMps);
                StallMaxDecelMps2 = ReadFloat("StallMaxDecelMps2", StallMaxDecelMps2);
                StallPitchRateDeg = ReadFloat("StallPitchRateDeg", StallPitchRateDeg);
                GClamp = ReadBool("GClamp", GClamp);
                GClampSmoothPerSec = ReadFloat("GClampSmoothPerSec", GClampSmoothPerSec);
                FlightLog = ReadBool("FlightLog", FlightLog);
                FlightLogHz = ReadFloat("FlightLogHz", FlightLogHz);
                TurnDecelCoef = ReadFloat("TurnDecelCoef", TurnDecelCoef);
                PilotGBlackout = ReadBool("PilotGBlackout", PilotGBlackout);
                PilotGStartG = ReadFloat("PilotGStartG", PilotGStartG);
                PilotGRefG = ReadFloat("PilotGRefG", PilotGRefG);
                PilotGZeroSec = ReadFloat("PilotGZeroSec", PilotGZeroSec);
                PilotGRecoverSec = ReadFloat("PilotGRecoverSec", PilotGRecoverSec);
                PilotGBlackSec = ReadFloat("PilotGBlackSec", PilotGBlackSec);
                PilotGControlFactor = ReadFloat("PilotGControlFactor", PilotGControlFactor);
                PilotGControlAt = ReadFloat("PilotGControlAt", PilotGControlAt);
                PilotGMaxDark = ReadFloat("PilotGMaxDark", PilotGMaxDark);
                CockpitVolumeAttenuate = ReadBool("CockpitVolumeAttenuate", CockpitVolumeAttenuate);
                CockpitVolumeLevel = ReadFloat("CockpitVolumeLevel", CockpitVolumeLevel);
                // 皇牌空战：本机受击扣血权重（机炮/CIWS 一次 = 多少发导弹；0.5 = CIWS 抗性 导弹×2）
                AceGunHitFraction = ReadFloat("AceGunHitFraction", AceGunHitFraction);

                DirectFlightDebug.Info("DirectFlight: 配置已加载（" + ini + "）");
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 配置加载失败，用默认值: " + e);
            }
        }

        private KeyCode ReadKey(string key, KeyCode def)
        {
            return _kv.TryGetValue(key, out string s) && Enum.TryParse(s, true, out KeyCode k) ? k : def;
        }

        private string ReadString(string key, string def)
        {
            return _kv.TryGetValue(key, out string s) ? s : def;
        }

        private float ReadFloat(string key, float def)
        {
            return _kv.TryGetValue(key, out string s) && float.TryParse(s, out float f) ? f : def;
        }

        private bool ReadBool(string key, bool def)
        {
            if (!_kv.TryGetValue(key, out string s)) return def;
            return s.Equals("true", StringComparison.OrdinalIgnoreCase) || s.Equals("1");
        }

        // ---- 热键"单独按才生效"（用户 2026-12-11）----
        // 未配置修饰键的键只在**没有按住其它 Ctrl/Alt/Shift** 时触发：
        // 例如 F11 不会在按 Ctrl+F11 时一起响应（那是别的 mod/功能）。
        // 若热键本身就是修饰键（RightShift 激光等），它自己不算"其它修饰键"。
        public static bool NoOtherModifier(KeyCode k)
        {
            bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            bool alt = Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt);
            bool shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            if (k == KeyCode.LeftControl || k == KeyCode.RightControl) ctrl = false;
            if (k == KeyCode.LeftAlt || k == KeyCode.RightAlt) alt = false;
            if (k == KeyCode.LeftShift || k == KeyCode.RightShift) shift = false;
            return !ctrl && !alt && !shift;
        }

        /// <summary>该键被按下，且没有按着别的修饰键（热键单独按才生效）。</summary>
        public static bool KeyDownAlone(KeyCode k)
        {
            return k != KeyCode.None && Input.GetKeyDown(k) && NoOtherModifier(k);
        }
    }
}
