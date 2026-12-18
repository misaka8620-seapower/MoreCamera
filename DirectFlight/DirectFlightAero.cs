// ★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★
// ★★★ 本文件为「游戏测试版（beta 分支）」专用飞控 —— 2026-11-12 ★★★
// ★  使用测试版才有的完整气动 API：
// ★    FixedWingFlightPhysics.PerfNow / StallAoANow / MaxAoA / FlapsActive
// ★    AircraftPerformance.Drag / ParasiticDrag / StoreParasiticDrag
// ★  如果切回 0.9.0 正式版，这些成员不存在 → 运行时 MissingMethodException！
// ★  正式版请换回 backups/DirectFlightMod_pre-beta-aero.dll（或旧版 DLL）。
// ★  部署时必须提醒用户：这是「测试版新版飞控」。
// ★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★

using System;
using System.Reflection;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// 攻角 / 升力 / 推力矢量模型（2026-09-10）。
    ///
    /// 原版为什么没有攻角（IL 实证）：`FixedWingFlightPhysics.OnFixedUpdate` 沿机头平移、
    /// `Aircraft.OnUpdateEveryFrame` 里 `_velocityVecInUnity = 速度 × 机头` —— **速度矢量恒等机头，攻角恒 0**。
    ///
    /// 本 mod 自维护**速度矢量**（3DOF 质点模型），每物理帧：
    ///   ① 攻角 α = **带符号**的机头-速度矢量夹角（机头在速度矢量之上为正；用机体坐标算，不能用 Vector3.Angle）
    ///   ② 升力用**归一化式**（不需要翼面积/升力线斜率，只锚定游戏自带的失速速度）：
    ///        n = L/W = (ρ/ρ0)·(V/Vs)²·(α/α_crit)          —— 在 1g 失速点 L=W 且 α=α_crit，常数全部约掉
    ///        α 超过 α_crit 后升力按 AeroPostStallDropRangeDeg 衰减（失速）
    ///   ③ 推力（沿喷口方向，TVC 偏转）④ 阻力（沿速度反向）⑤ 重力（世界向下）→ 直接作用在**速度矢量**上
    ///   ⑥ 升力**垂直于速度、只转向不做功**：朝机背方向转 ω = g·n/V（n 为负 = 反着掰，推杆就是这样低头）
    ///   ⑦ 风标力矩（静稳定，机头被气流掰回速度矢量）⑧ 攻角/侧滑限制器的上限值
    ///
    /// 全程**不写 controlInput**（限制器也只夹我们的杆量，见 DirectFlightPilot）。
    /// </summary>
    internal static class DirectFlightAero
    {
        private const float MeterPerUnit = 0.0148809375f;
        private const float G0 = 9.81f;
        /// <summary>喷口单轴偏转硬上限（度）——机型 ini 只决定"绕哪些轴"，角度上限由这里卡死。</summary>
        private const float MaxTvcDeflectionDeg = 20f;
        /// <summary>推力矢量的速度上限（节）：高于此速度 TVC 不生效（2026-09-10 用户定 450kt）。</summary>
        private const float TvcMaxSpeedKt = 450f;
        /// <summary>矢量三轴权限给满的速度上限（节）：≤此速度矢量给满权限，往上线性衰减到 TvcMaxSpeedKt 归零
        /// ——速度越高气动舵面越有权限，不需要矢量补（2026-09-11 用户）。</summary>
        private const float TvcFullAuthSpeedKt = 250f;
        /// <summary>侧滑角上限的速度节点（节）：250kt = LowDeg（基准点）、600kt = HighDeg；100kt 以下**完全解除**。</summary>
        private const float YawAngleLimitFullKt = 250f;
        private const float YawAngleLimitZeroKt = 600f;
        private const float YawAngleLimitFreeKt = 100f;
        private const float KnotsToMps = 0.514444f;

        private static Vector3 _pathDir;   // 速度矢量方向（世界系单位矢量）
        private static ObjectBase _owner;
        private static Vector3 _posBefore;
        private static float _v0;          // 本帧起始标量空速（米/秒）
        private static Quaternion _rotBefore;   // 本帧起始姿态（用于撤销原版运动学俯仰）
        private static float _pitchRateRad;     // 气动俯仰角速率状态（弧度/秒，+ = 抬头）
        private static bool _holdActive;        // 姿态保持是否生效（松杆锁仰角）
        private static float _holdPitchDeg;     // 锁住的机头仰角（度）
        // ---- 自动配平（2026-09-13 用户："F9 控制下机头一直往下坠，没有自动配平"）----
        private static bool _trimActive;        // 配平是否生效（= 松杆）
        private static float _trimThetaDeg;     // 锁住的**机头俯仰角**（度，上仰为正）
        private static float _trimWeight;       // 本帧配平权重（低速淡出用，0~1）
        /// <summary>自动配平权重（诊断/HUD 用，0~1）。</summary>
        public static float AutoTrimWeight { get { return _trimWeight; } }
        /// <summary>本帧自动配平角速率（度/秒，+ = 抬头），诊断用。</summary>
        public static float TrimPitchRateDeg { get; private set; }
        private static float _rollRateDeg;      // 滚转角速率状态（度/秒，+ = 左滚，与 controlInput.z 同号）
        private static float _prevBankAngle;    // 上一帧坡度（诊断：实测滚转率）
        public static float MeasuredRollRateDeg { get; private set; } // 由坡度差分实测的滚转率（诊断）
        public static float RollCmd { get; private set; }             // 本帧滚转杆量（诊断）
        private static float _yawRateRad;       // 偏航角速率状态（弧度/秒，+ = 右偏）
        public static float PitchRateDeg { get { return _pitchRateRad * Mathf.Rad2Deg; } }
        public static float RollRateDeg { get { return _rollRateDeg; } }
        public static float YawRateDeg { get { return _yawRateRad * Mathf.Rad2Deg; } }

        public static float AoADeg { get; private set; }        // 带符号攻角（+ = 机头在速度矢量之上）
        private static float _prevAlphaDeg;                     // 上一物理帧攻角（算变化率）
        /// <summary>攻角变化率（度/秒）：供攻角限制器做**超前补偿**（动态限制），防过冲。</summary>
        public static float AoARateDegPerSec { get; private set; }
        public static float PathPitchDeg { get; private set; }
        public static float LoadFactorN { get; private set; } = 1f;
        public static float StallFromLift { get; private set; }
        public static float TvcPitchDeg { get; private set; }
        public static float TvcYawDeg { get; private set; }
        /// <summary>TVC 直接叠加给机体的三轴转动权限（度/秒，∝ 推力，低速强行指向用）：
        /// 俯仰 + = 抬头（与 PitchRateDeg 同号）、偏航 + = 右偏、滚转 + = 左滚（与 controlInput 一致）。</summary>
        public static float TvcPitchRateDeg { get; private set; }
        public static float TvcYawRateDeg { get; private set; }
        public static float TvcRollRateDeg { get; private set; }
        public static float LastExtraDragMps2 { get; private set; }
        public static float LimitDeg { get; private set; }
        /// <summary>当前空速下的侧滑角上限（度）= 攻角上限 × AoaLimiterYawFactor（更小）。</summary>
        public static float YawLimitDeg { get; private set; }
        /// <summary>当前侧滑角（度，速度矢量偏右为正）。</summary>
        public static float SideslipDeg { get; private set; }
        public static bool LimitActive { get; internal set; }
        /// <summary>姿态保持是否生效（诊断日志用）。</summary>
        public static bool HoldActive { get { return _holdActive; } }
        public static bool Active { get; private set; }

        private static float _alphaCritRad = 18f * Mathf.Deg2Rad;
        private static AircraftParameters _cachedAp;
        private static FixedWingFlightPhysics _cachedFw;   // 0.8.7：读游戏自己的 StallAoANow/MaxAoA/EffectiveMaxG

        // ---- 襟翼的气动增量（开关/动画在 DirectFlightFlaps，气动效果在这里算）----
        /// <summary>襟翼：有效升力系数倍率（放下 = cfg.FlapsLiftScale，收起 = 1）。
        /// 升力 = CL·q，所以这一项同样放大**绝对**升力 → 空速越高增升越大（用户要的"随速度提高升力"）。</summary>
        public static float FlapsLiftFactor
        {
            get
            {
                var c = DirectFlightConfig.Loaded;
                if (c == null || !DirectFlightFlaps.Deployed) return 1f;
                return Mathf.Clamp(c.FlapsLiftScale, 0.2f, 3f);
            }
        }

        /// <summary>襟翼：失速速度倍率（放下 = cfg.FlapsStallSpeedFactor &lt;1 → 失速速度降低；收起 = 1）。</summary>
        public static float FlapsStallFactor
        {
            get
            {
                var c = DirectFlightConfig.Loaded;
                if (c == null || !DirectFlightFlaps.Deployed) return 1f;
                return Mathf.Clamp(c.FlapsStallSpeedFactor, 0.3f, 1f);
            }
        }

        /// <summary>襟翼：诱导阻力倍率（襟翼破坏展向流动 → 效率 e 下降 → k 变大；收起 = 1）。</summary>
        public static float FlapsInducedDragFactor
        {
            get
            {
                var c = DirectFlightConfig.Loaded;
                if (c == null || !DirectFlightFlaps.Deployed) return 1f;
                return Mathf.Clamp(c.FlapsInducedDragScale, 1f, 4f);
            }
        }

        /// <summary>**有效 1g 失速速度（节）** —— 全模型唯一的失速锚点（2026-09-12 统一）：
        /// `Vs × FlapsStallSpeedFactor / √(AeroLiftScale × FlapsLiftFactor)`。
        /// 物理：CLmax 与失速速度是一件事的两面，增升必然降低失速速度，所以把"有效 CLmax"一次性折进来，
        /// 升力式里不再叠乘子 → 升力峰值、失速判据、失速下限解锁三处天然一致。
        /// 升力模型（DirectFlightAero）、失速模型（DirectFlightStall）、失速下限解锁（DirectFlightPatches）都用它。</summary>
        public static float EffectiveStallKt(float stallSpeedKt)
        {
            var c = DirectFlightConfig.Loaded;
            float vs = Mathf.Max(1f, stallSpeedKt);
            if (c == null) return vs;
            float lift = Mathf.Clamp(c.AeroLiftScale, 0.2f, 3f) * FlapsLiftFactor;
            return vs * Mathf.Clamp(c.FlapsStallSpeedFactor, 0.3f, 1.5f) / Mathf.Sqrt(Mathf.Max(0.05f, lift));
        }

        /// <summary>当前有效失速攻角 α_stall（弧度）：放襟翼时下调 FlapsAlphaDropDeg（真实 2–5°）。</summary>
        private static float AlphaStallRad()
        {
            var c = DirectFlightConfig.Loaded;
            float deg = c != null ? c.AeroAlphaCritDeg : 18f;
            // 0.9.2 正式版已删除 `FixedWingFlightPhysics.StallAoANow`（测试版才有），
            // 统一用 cfg 的 AeroAlphaCritDeg，不再从游戏借 CLmax 迎角。
            if (c != null && DirectFlightFlaps.Deployed) deg -= Mathf.Max(0f, c.FlapsAlphaDropDeg);
            return Mathf.Clamp(deg, 2f, 80f) * Mathf.Deg2Rad;
        }

        /// <summary>Viterna 低展弦比失速后外推的系数 A1/A2（CL/CLmax = A1·sin2α + A2·cos²α/sinα）。
        /// A1 = CDmax/2，CDmax = 1.11+0.018·AR；A2 由 α=α_stall 处 CL/CLmax=1 反解。</summary>
        private static void ViternaCoeffs(float alphaStallRad, out float a1, out float a2)
        {
            var c = DirectFlightConfig.Loaded;
            float ar = c != null ? Mathf.Clamp(c.AeroAspectRatio, 0.5f, 20f) : 3f;
            float cdMax = 1.11f + 0.018f * ar;
            a1 = cdMax * 0.5f;
            float s = Mathf.Max(0.05f, Mathf.Sin(alphaStallRad));
            float cs = Mathf.Cos(alphaStallRad);
            a2 = (1f - a1 * Mathf.Sin(2f * alphaStallRad)) * s / Mathf.Max(0.01f, cs * cs);
        }

        /// <summary>偏航转正的速度增强因子（2026-09-12 用户："修正幅度应该随速度增加而增加，不是低速也直接摆正"）：
        /// ≤AeroYawAlignZeroKt（默认 90 节）= **0**（完全不修正，低速允许带侧滑飞）；到 AeroYawAlignMaxKt 升到
        /// AeroYawAlignBoost。曲线取**平方**（近似动压 ∝ V²），低速端更弱、高速端才明显。</summary>
        public static float YawAlignSpeedFactor(float kt)
        {
            var c = DirectFlightConfig.Loaded;
            if (c == null) return 0f;
            float kt0 = c.AeroYawAlignZeroKt;
            float kt1 = Mathf.Max(kt0 + 1f, c.AeroYawAlignMaxKt);
            float f = Mathf.Clamp01((kt - kt0) / (kt1 - kt0));
            return Mathf.Max(1f, c.AeroYawAlignBoost) * f * f;
        }

        public static void Reset(ObjectBase owner)
        {
            _owner = owner;
            _pathDir = owner != null && owner.transform != null ? owner.transform.forward : Vector3.zero;
            AoADeg = 0f; PathPitchDeg = 0f; LoadFactorN = 1f; StallFromLift = 0f;
            TvcPitchDeg = 0f; TvcYawDeg = 0f; LastExtraDragMps2 = 0f;
            TvcPitchRateDeg = 0f; TvcYawRateDeg = 0f; TvcRollRateDeg = 0f;
            LimitDeg = 0f; LimitActive = false;
            _pitchRateRad = 0f;
            _prevAlphaDeg = 0f; AoARateDegPerSec = 0f;
            _rollRateDeg = 0f; _yawRateRad = 0f;
            _holdActive = false; _holdPitchDeg = 0f;
            _trimActive = false; _trimThetaDeg = 0f; _trimWeight = 0f;
            TrimPitchRateDeg = 0f;
            _cachedAp = null;
            _cachedFw = null;
            Active = false;
        }

        public static void Capture(FixedWingFlightPhysics fw)
        {
            try
            {
                if (fw == null || fw.transform == null) return;
                _posBefore = fw.transform.position;
                _rotBefore = fw.transform.rotation;
                _v0 = fw.Velocity;
            }
            catch { }
        }

        private static FieldInfo _turnSpeedField;

        /// <summary>飞机自己的滚转权限（原版 `turnSpeed.z` = ini `MaxRollRate` × 机组效率）。
        /// 控制律的阻尼项就是按这个量级标定的，所以滚转模型必须跟它对齐，不能另用一套写死的值。</summary>
        private static float IniRollRate(FixedWingFlightPhysics fw)
        {
            Vector3 ts = IniTurnRates(fw);
            return ts.z > 5f ? ts.z : 150f;
        }

        /// <summary>该机原版三轴最大角速率 (x=俯仰 y=偏航 z=滚转，度/秒，含机组效率)。</summary>
        /// <summary>该机 ini 的最大偏航角速率（度/秒，含机组效率）——控制律做"速度相关的偏航率限制"时当基准。</summary>
        public static float MaxYawRateDeg(FixedWingFlightPhysics fw)
        {
            return IniTurnRates(fw).y;
        }

        private static Vector3 IniTurnRates(FixedWingFlightPhysics fw)
        {
            try
            {
                if (_turnSpeedField == null)
                    _turnSpeedField = AccessTools.Field(typeof(FixedWingFlightPhysics), "turnSpeed");
                if (_turnSpeedField != null)
                {
                    object v = _turnSpeedField.GetValue(fw);
                    if (v is Vector3 ts) return ts;
                }
            }
            catch { }
            return new Vector3(15f, 15f, 150f); // 取不到就退一组常规值
        }

        /// <summary>原版寄生阻力系数。0.9.2 用 `AircraftParameters.ComputeDragPower()`
        /// （`AircraftPerformance`/`PerfNow` 已在正式版删除）。</summary>
        private static float DragPowerOf(FixedWingFlightPhysics fw)
        {
            try { return (fw != null ? fw._ap as AircraftParameters : null)?.ComputeDragPower() ?? 0f; }
            catch { return 0f; }
        }

        public static void Apply(FixedWingFlightPhysics fw)
        {
            Active = false;
            try
            {
                var cfg = DirectFlightConfig.Loaded;
                // ★ 总开关：AeroSimEnabled（面板《气动模拟》，默认关）关掉时整套气动模型不参与，
                //   回到旧直接操控（原版物理 + 本 mod 控制律写杆量）；AeroEnabled 是其下的"攻角/航迹"细分开关。
                if (cfg == null || !cfg.AeroSimEnabled || !cfg.AeroEnabled || fw == null || fw.transform == null) return;
                AircraftParameters ap = fw._ap as AircraftParameters;
                if (ap == null) return;

                Transform t = fw.transform;
                if (!ReferenceEquals(_owner, fw._aircraft) || _pathDir.sqrMagnitude < 0.5f)
                    _pathDir = t.forward;
                _cachedAp = ap;
                _cachedFw = fw;

                float dt = Mathf.Max(0.0001f, GameTime.fixedDeltaTime);
                Vector3 nose = t.forward;
                Vector3 up = t.up;
                float m = Mathf.Max(100f, ap.Mass);
                // 有效 1g 失速速度（米/秒）——唯一锚点，见 EffectiveStallKt 说明
                float vs = EffectiveStallKt(ap._stallSpeed) * KnotsToMps;
                float alphaStall = AlphaStallRad();   // 有效失速攻角（放襟翼 → 下调）
                _alphaCritRad = alphaStall;           // 供失速判据/诊断读

                // ---- ① 速度矢量：本帧起始 = 上一帧方向 × 上一帧空速 ----
                Vector3 vel = _pathDir * Mathf.Max(0f, _v0);

                // ---- ② 带符号攻角：速度矢量在机体坐标下的俯仰面分量（机头在速度矢量之上 = 正）----
                // 不能用 Vector3.Angle（无符号）——那样推杆（机头在下方）会被当成正攻角，升力反而把航迹掰上去。
                Vector3 localPath = t.InverseTransformDirection(_pathDir);
                float alphaRad = Mathf.Atan2(-localPath.y, localPath.z); // 机头之上为正；±90° 以上也能分辨
                AoADeg = alphaRad * Mathf.Rad2Deg;
                // α 变化率（限制器超前补偿用）：带低通+钳制，防单帧跳变/噪声把超前量放大
                float aRate = (AoADeg - _prevAlphaDeg) / dt;
                _prevAlphaDeg = AoADeg;
                aRate = Mathf.Clamp(aRate, -200f, 200f);
                AoARateDegPerSec = Mathf.Lerp(AoARateDegPerSec, aRate, Mathf.Clamp01(dt / 0.1f));
                // 侧滑角 β（速度矢量偏在机头哪一侧；右为正）——偏航限制器用
                SideslipDeg = Mathf.Atan2(localPath.x, Mathf.Abs(localPath.z) > 0.02f ? localPath.z : 0.02f) * Mathf.Rad2Deg;
                float absAlpha = Mathf.Abs(alphaRad);
                float sgn = alphaRad >= 0f ? 1f : -1f;

                // ---- ③ 升力（归一化，锚点 = 有效失速速度）：n = L/W = (ρ/ρ0)(V/vsEff)²·(α/α_stall) ----
                // 2026-09-12 统一锚点：增升（AeroLiftScale / 襟翼）已折算进 vsEff，这里不再有额外乘子，
                // 于是 V=vsEff 且 α=α_stall 时 n 恰好 = 1（1g 失速点）。
                float alt = t.position.y * 67.200066f;
                float rho = Mathf.Max(0.01f, Atmosphere.Density(alt));
                float rho0 = Mathf.Max(0.01f, Atmosphere.Density(0f));
                float speedNow = Mathf.Max(0.5f, vel.magnitude);
                float qRatio = (rho / rho0) * (speedNow / vs) * (speedNow / vs); // = q / q(1g失速)

                float liftMag;
                if (absAlpha <= alphaStall)
                {
                    liftMag = qRatio * (absAlpha / alphaStall);
                }
                else if (absAlpha < 1.569f)   // < 89.9°
                {
                    // 失速后：Viterna 低展弦比外推（2026-09-12 用户："做 2"，见 AeroAspectRatio 说明）。
                    // 形状天然是"失速后仍留 6~8 成升力、随攻角增大慢慢掉、90° 归零"，比原来的线性衰减+平台物理得多。
                    ViternaCoeffs(alphaStall, out float vA1, out float vA2);
                    float s = Mathf.Abs(Mathf.Sin(absAlpha));
                    float cs = Mathf.Cos(absAlpha);
                    float f = vA1 * Mathf.Sin(2f * absAlpha) + vA2 * cs * cs / Mathf.Max(0.03f, s);
                    // 下限只在机动攻角段（≤60°）兜底；再往上放给 Viterna 自己衰减到 90° 归零
                    if (absAlpha <= 60f * Mathf.Deg2Rad) f = Mathf.Max(f, Mathf.Clamp01(cfg.AeroStallResidualLift));
                    liftMag = qRatio * Mathf.Clamp01(f);
                }
                else liftMag = 0f;   // |α|→90°：机头正对来流，机翼升力归零
                LoadFactorN = sgn * liftMag;                       // 负攻角 → 负升力（把航迹往机背反方向掰 = 推杆下俯）
                StallFromLift = Mathf.Clamp01((absAlpha / alphaStall - 1f) / Mathf.Max(0.05f, cfg.AeroStallMarginRatio));

                // ---- ④ 推力方向：喷口 = 机头经 TVC 偏转 ----
                // 机型 ini（[MoreCamera] HaveTVC / TVCAxis，见 DirectFlightAircraftIni）决定**这架飞机**有没有
                // 推力矢量、喷口能绕哪些轴偏转：没配 ini 的机型 = 没有 TVC；TVCAxis 缺省 = X。
                TvcPitchDeg = 0f; TvcYawDeg = 0f;
                TvcPitchRateDeg = 0f; TvcYawRateDeg = 0f; TvcRollRateDeg = 0f;
                Vector3 thrustDir = nose;
                DirectFlightAircraftIni.TvcSpec tvc = DirectFlightAircraftIni.TvcOf(fw._aircraft);
                // 速度闸：**低于 450kt 才生效**（2026-09-10 用户）——高速时喷口回到零偏转、不参与推力方向
                if (cfg.TvcEnabled && tvc.HaveTvc && cfg.TvcMaxDeg > 0.01f
                    && speedNow * 1.94384f < TvcMaxSpeedKt)
                {
                    float maxDeg = Mathf.Min(cfg.TvcMaxDeg, MaxTvcDeflectionDeg); // 单轴偏转硬上限 20°
                    Vector3 cmd = DirectFlightState.ActiveCommand;                // (pitch,yaw,roll)
                    if (tvc.AxisX) TvcPitchDeg = cmd.x * maxDeg * cfg.TvcPitchSign;
                    if (tvc.AxisY) TvcYawDeg = cmd.y * maxDeg * cfg.TvcYawSign;
                    thrustDir = (Quaternion.AngleAxis(TvcYawDeg, up)
                               * Quaternion.AngleAxis(-TvcPitchDeg, t.right) * nose).normalized;

                    // ---- 矢量**同步叠加给三轴操控**（2026-09-11 用户："这个矢量应该同步叠加给三轴的操控
                    //      （低速情况下有矢量能强行指向）"）：喷口偏转同时给机体一个直接转动权限。
                    //      低速舵面没效时（气动权限 ∝ 动压 → 趋于 0）全靠它把机头强行掰过去。
                    //   权限 = 该机自己的最大角速率 ×(偏转角/20°) ×(当前推力/最大推力) × TvcAuthFactor
                    //   （用飞机自己的数据，量级与 ini 一致，勿写死 —— 见 G 数/滚转权限两次踩坑）
                    float defl = maxDeg / MaxTvcDeflectionDeg;
                    float thrustRatio = ap._maxWetThrust > 1f
                        ? Mathf.Clamp01(fw.ThrustForce / ap._maxWetThrust) : 0f;
                    // 速度因子：**速度越高矢量权限越低**（2026-09-11 用户："气动转正会增加"）——
                    // 低速舵面没权限 → 全靠矢量；≤TvcFullAuthSpeedKt 全给，到 TvcMaxSpeedKt 线性收到 0。
                    float kt = speedNow * 1.94384f;
                    float speedFactor = Mathf.Clamp01((TvcMaxSpeedKt - kt)
                        / Mathf.Max(1f, TvcMaxSpeedKt - TvcFullAuthSpeedKt));
                    float auth = defl * thrustRatio * speedFactor * Mathf.Clamp01(cfg.TvcAuthFactor);
                    Vector3 ts = IniTurnRates(fw);              // (x=俯仰 y=偏航 z=滚转) 该机最大角速率（度/秒）
                    // 符号：与 controlInput 一致（x 负 = 抬头、y 正 = 右偏、z 正 = 左滚）
                    if (tvc.AxisX) TvcPitchRateDeg = -cmd.x * ts.x * auth;  // + = 抬头（与 PitchRateDeg 同号）
                    if (tvc.AxisY) TvcYawRateDeg = cmd.y * ts.y * auth;     // + = 右偏
                    if (tvc.AxisZ) TvcRollRateDeg = cmd.z * ts.z * auth;    // + = 左滚（差动喷口滚转力矩）

                    // 诊断行（排查"矢量给多少增益"）：所有因子都打出来，一眼看出哪个是 0
                    if (DirectFlightDebug.Enabled && Time.unscaledTime - _tvcDiagT >= 0.5f)
                    {
                        _tvcDiagT = Time.unscaledTime;
                        DirectFlightDebug.Diag("TVC: kt=" + kt.ToString("0") + " 推力比=" + thrustRatio.ToString("0.00")
                            + " 偏转=" + defl.ToString("0.00") + " 速度因子=" + speedFactor.ToString("0.00")
                            + " ts=" + ts.x.ToString("0.#") + "/" + ts.y.ToString("0.#") + "/" + ts.z.ToString("0.#")
                            + " auth=" + auth.ToString("0.00")
                            + " → 俯/偏/滚=" + TvcPitchRateDeg.ToString("0.0") + "/" + TvcYawRateDeg.ToString("0.0")
                            + "/" + TvcRollRateDeg.ToString("0.0") + "°/s");
                    }
                }

                // ---- ⑤ 三股力作用在速度矢量上：推力(沿喷口) + 阻力(沿速度反向) + 重力(世界向下) ----
                // 0.9.2 原版阻力 = 寄生(`ComputeDragPower` × ρ/ρ0 × V²) + 诱导(`InducedDrag`) + 减速板
                // （`AircraftPerformance.Drag` / `PerfNow` 已在正式版删除）。
                float dragPowerNow = DragPowerOf(fw);
                float parasiticNow = dragPowerNow * (rho / rho0) * speedNow * speedNow;
                float drag = parasiticNow + ap.InducedDrag(speedNow, alt)
                           + (fw.CommandSpeedbrakeFraction > 0f ? 2f * ap._maxWetThrust : 0f);
                Vector3 acc = (thrustDir * fw.ThrustForce - vel.normalized * drag) / m;
                if (cfg.AeroGravityBend) acc += Vector3.down * G0;
                vel += acc * dt;

                // ---- ⑥ 升力：垂直于速度、只转向不做功（带符号 → 负升力反向掰）----
                speedNow = Mathf.Max(0.5f, vel.magnitude);
                Vector3 liftDir = Vector3.ProjectOnPlane(up, vel); // 升力沿机背（n<0 时等效反向）
                if (liftDir.sqrMagnitude > 1e-6f && Mathf.Abs(LoadFactorN) > 0.001f)
                {
                    liftDir.Normalize();
                    float w = G0 * LoadFactorN / speedNow;         // 弧度/秒（带符号）
                    Vector3 ax = Vector3.Cross(vel, liftDir);
                    if (ax.sqrMagnitude > 1e-6f)
                    {
                        float mag = vel.magnitude;
                        vel = Quaternion.AngleAxis(w * Mathf.Rad2Deg * dt, ax.normalized) * vel;
                        vel = vel.normalized * mag;                // 不做功：大小不变
                    }
                }

                // ---- ⑦ 诱导/失速阻力已并入上面的总阻力，这里不再额外扣速度 ----
                // HUD 的 DRG+ 读数：总阻力里扣除寄生后的部分（≈ 诱导阻力）/m。
                try { LastExtraDragMps2 = Mathf.Max(0f, (drag - parasiticNow) / m); }
                catch { LastExtraDragMps2 = 0f; }

                // ---- ⑦b 偏航转正：把**速度矢量**往机头方向掰（2026-09-12 用户："F8 下 aim 直接操作机头，
                //      所以应该是偏航速度矢量往机头偏航矢量方向掰"；"修正幅度随速度增加，不是低速也直接摆正"）----
                // 为什么掰速度矢量而不是掰机头：本 mod 里机头是玩家控制回路（鼠标 aim / 键盘轴）的输出、
                // 是被"握"住的一端；把机头往速度矢量上掰会跟玩家的 aim 抢方向（准星被气动拖走）。
                // 真实里这两件事是同一个风标力偶的两面（垂尾把机头往相对风掰 + 侧滑侧力把航迹往机头推），
                // 游戏里握住机头 → 就让航迹去对机头。
                // 只修**侧滑（偏航）分量**：把速度矢量投影到机体俯仰面（去掉机体横向分量）当目标方向，
                // 俯仰分量的对齐照旧由升力负责，这里不抢。
                // 门控：2026-09-12 用户："这个限制在**攻角限制器打开时**才有效"——解除键（B）放开的自由飞
                // （或限制器整体关掉）时不修正，让玩家自己握着侧滑飞。
                if (cfg.AeroYawAlignEnabled && DirectFlightPilot.AoaLimiterEffective(fw))
                {
                    float betaAlign = SideslipDeg;
                    float dead = Mathf.Max(0f, cfg.AeroYawAlignDeadbandDeg);
                    if (Mathf.Abs(betaAlign) > dead)
                    {
                        Vector3 alignTarget = Vector3.ProjectOnPlane(vel, t.right);
                        // β 接近 ±90°（刀锋飞行）时投影退化 → 跳过，免得方向乱跳
                        if (alignTarget.sqrMagnitude > 0.01f && vel.sqrMagnitude > 1e-6f)
                        {
                            float ktA = speedNow * 1.94384f;
                            float qAlign = (rho / rho0) * Mathf.Pow(speedNow / Mathf.Max(10f, cfg.AeroYawAlignRefMps), 2f);
                            float rateRad = cfg.AeroYawAlignK * qAlign * YawAlignSpeedFactor(ktA)
                                            * Mathf.Abs(betaAlign) * Mathf.Deg2Rad;
                            float maxRate = Mathf.Max(0f, cfg.AeroYawAlignMaxRateDeg) * Mathf.Deg2Rad;
                            rateRad = Mathf.Min(rateRad, maxRate);
                            float magAlign = vel.magnitude;
                            // RotateTowards 只转方向（maxMagnitudeDelta=0）→ 不改变空速，等价"只转向不做功"
                            vel = Vector3.RotateTowards(vel, alignTarget.normalized, rateRad * dt, 0f);
                            if (vel.sqrMagnitude > 1e-6f) vel = vel.normalized * magAlign;
                        }
                    }
                }

                // ---- ⑧ 马赫上限（复刻原版 clamp 上限；失速下限由失速补丁解掉）----
                float machCap = float.MaxValue;
                if (ap._machLimitCurve != null)
                    machCap = ap._machLimitCurve.Evaluate(alt * 3.28084f) * Atmosphere.SpeedOfSound(alt);

                // ---- ⑨ 写回：标量空速 + 速度矢量方向 ----
                float vOut = Mathf.Clamp(vel.magnitude, 0f, Mathf.Max(0.5f, machCap));
                if (vel.sqrMagnitude > 1e-6f) _pathDir = vel.normalized;
                fw.Velocity = vOut;

                // ---- ⑩ 位移替换：本帧原本"沿机头"，改成"沿速度矢量"；其它来源的位移差量原样保留 ----
                float stepPrev = Mathf.Max(0f, _v0) * dt * MeterPerUnit;
                Vector3 vanillaDelta = t.position - _posBefore;
                Vector3 extraPos = vanillaDelta - nose * stepPrev;
                t.position = _posBefore + _pathDir * (vOut * dt * MeterPerUnit) + extraPos;

                // ---- ⑪ 操纵面力矩（俯仰/滚转/偏航三轴气动）：撤销原版运动学旋转，改用气动力矩模型 ----
                // 原版杆量直接给角速度；这里三轴都改成"舵面偏转 → 力矩 → 角加速度"，权限全部 ∝ 动压。
                //   俯仰：δe·α_满杆 − α − τω   （配平攻角 = δe·α_满杆）
                //   滚转：ω̇ = K·(q/q_ref)·(δa·滚转率_满舵 − ω_roll)     （一阶逼近目标滚转率）
                //   偏航：δr·β_满舵 − β − τ·ω_yaw                        （垂尾静稳定：松舵 β 自动回 0）
                float qPitch = (rho / rho0) * Mathf.Pow(speedNow / Mathf.Max(10f, cfg.AeroPitchRefMps), 2f);

                // ---- ⑪-a 自动配平·锁机头俯仰角（2026-09-13 用户："我是想自动保持俯仰角"）----
                // 语义 = 真实飞机的 trim：松杆后**机头纹丝不动**，保持松杆那一刻的俯仰角 θ。
                // 为什么必须有：当前默认走风标力矩路径，它把机头往速度矢量上掰(α→0)，而重力又持续下弯航迹，
                // 两者锁成一对**中性平衡**——日志实测（t=533.8 平飞松杆、不动杆）：α 恒定 0.5°、n 恒定 0.73、
                // 而 pit 以 −0.5°/s **无限地**匀速下俯，因为 θ̇ = γ̇ = (1−n)·g/V 恒成立。松杆后没人管俯仰角，
                // 就是这个后果（不是发散，是永远不恢复）。
                // 做法：松杆记下 θ 当目标，并**跳过风标力矩**（见 ⑪ 的 else 分支）让配平独占俯仰——
                // 机头不再被拽向速度矢量，θ 自然稳住。
                // 附带的物理后果（几何上必然，不是 bug）：θ 锁住后航迹会继续下弯，直到 α 增大到 n=1 为止，
                // 稳定在 γ = θ − α_need（575kt 时 α_need≈0.7°，即约 −0.7° 的缓慢下沉 ≈ 690ft/min）。
                // 想连这个下沉也没有，那要的是"保持航迹"而不是"保持俯仰角"，是另一套东西。
                _trimWeight = 0f;
                {
                    float stickTrim = Mathf.Abs(DirectFlightState.ActiveCommand.x);
                    float trimOn = Mathf.Max(0.01f, cfg.AutoTrimStickThresh);
                    float trimOff = Mathf.Max(trimOn + 0.01f, cfg.AutoTrimReleaseStick);
                    if (!_trimActive && stickTrim < trimOn && !DirectFlightState.MouseFlightActive)
                    {
                        _trimActive = true;
                        // 锁松杆那一刻的**机头仰角**（上仰为正）。自己算：游戏的 PitchAngle 是爬升为负，
                        // 拿来做目标会变成正反馈（越偏越推）。
                        _trimThetaDeg = Mathf.Asin(Mathf.Clamp(t.forward.y, -1f, 1f)) * Mathf.Rad2Deg;
                    }
                    // 退出：杆量回来，或切到鼠标飞控（F8 的题目是"指哪飞哪"，机头该由 aim 管，不由配平管）
                    if (_trimActive && (stickTrim > trimOff || DirectFlightState.MouseFlightActive)) _trimActive = false;
                    if (_trimActive)
                    {
                        // 可选：θ 目标以 LevelTau 缓慢回平到 0°（默认 0 = 不回平，纯保持俯仰角）。
                        float lvTau = cfg.AutoTrimLevelTau;
                        if (lvTau > 0.05f) _trimThetaDeg *= Mathf.Exp(-dt / lvTau);
                        // 低速淡出：空速掉到 (FadeVs ~ FadeVs+0.2) 倍 1g 失速速度之间线性收到 0，
                        // 让飞机在能量耗尽时自然低头，而不是被配平硬撑着往失速里推。
                        float fadeLo = Mathf.Max(1f, cfg.AutoTrimFadeVs);
                        float frac = speedNow / Mathf.Max(1f, vs);
                        _trimWeight = Mathf.Clamp01((frac - fadeLo) / 0.2f);
                    }
                }
                if (!cfg.AutoTrimEnabled) _trimWeight = 0f;
                float trimThetaDeg = _trimThetaDeg;

                bool usePitch = cfg.AeroPitchMomentEnabled, useRoll = cfg.AeroRollMomentEnabled, useYaw = cfg.AeroYawMomentEnabled;
                // ==== 运动学 + 气动舵效（2026-09-10 用户："鼠标直接操作机身更稳，但气动决定舵效随速度"）====
                // 三轴力矩模型全关时走这条：撤销原版转动，改用自己的**运动学**转动，
                // 但角速率上限 = 该机 ini 最大速率 × 动压折算（速度越低舵效越差），这才是"气动决定舵效"。
                if (!usePitch && !useRoll && !useYaw && cfg.AeroKinAuthEnabled)
                {
                    Quaternion nowK = t.rotation;
                    Quaternion rK = nowK * Quaternion.Inverse(_rotBefore);
                    rK.ToAngleAxis(out float vK, out Vector3 axK);
                    if (vK > 180f) { vK = 360f - vK; axK = -axK; }
                    if (vK > 0.0001f && axK.sqrMagnitude > 1e-6f)
                    {
                        Vector3 axN = axK.normalized;
                        Vector3 bR = _rotBefore * Vector3.right, bU = _rotBefore * Vector3.up, bF = _rotBefore * Vector3.forward;
                        t.rotation = Quaternion.AngleAxis(-vK * Vector3.Dot(axN, bR), bR) * t.rotation;
                        t.rotation = Quaternion.AngleAxis(-vK * Vector3.Dot(axN, bF), bF) * t.rotation;
                        t.rotation = Quaternion.AngleAxis(-vK * Vector3.Dot(axN, bU), bU) * t.rotation;
                    }
                    Vector3 ts = IniTurnRates(fw); // (x=俯仰 y=偏航 z=滚转) 度/秒，已含机组效率
                    // ⚠ 俯仰轴速率倍率（2026-09-12 用户："拉不出什么过载，格斗不过原版飞机"）：
                    // 持续过载 n = ω·V/g，ω 被原版 MaxPitchRate（默认 15°/s）卡住 → 过载被"机头速率"限制，
                    // 而不是被升力/结构限制。放大俯仰轴 → α 限制器（升力峰值）成为真约束，
                    // 更高的过载再由 DirectFlightPilot.ClampCommandToG（机型 MaxG，默认 9G）兜底。
                    float tsPitch = ts.x * Mathf.Clamp(cfg.AeroKinPitchRateMul, 0.1f, 5f);
                    float auth = Mathf.Clamp(qPitch, Mathf.Clamp01(cfg.AeroKinAuthMin), 1f); // 舵效 ∝ 动压
                    _diagPitchRateDeg = tsPitch * auth;   // 诊断：本帧俯仰速率权限（上限处）
                    Vector3 cmd = DirectFlightState.ActiveCommand;
                    t.rotation = t.rotation
                        * Quaternion.AngleAxis(cmd.z * ts.z * auth * dt, Vector3.forward)
                        * Quaternion.AngleAxis(cmd.y * ts.y * auth * dt, Vector3.up)
                        * Quaternion.AngleAxis(cmd.x * tsPitch * auth * dt, Vector3.right);
                }
                if (usePitch || useRoll || useYaw)
                {
                    // (a) 撤销原版这一帧转出来的对应分量（按机轴分解姿态增量；每帧增量很小，分解足够准）
                    Quaternion now0 = t.rotation;
                    Quaternion rdelta0 = now0 * Quaternion.Inverse(_rotBefore);
                    rdelta0.ToAngleAxis(out float vAng0, out Vector3 vAxis0);
                    if (vAng0 > 180f) { vAng0 = 360f - vAng0; vAxis0 = -vAxis0; }
                    if (vAng0 > 0.0001f && vAxis0.sqrMagnitude > 1e-6f)
                    {
                        Vector3 axN = vAxis0.normalized;
                        Vector3 bR = _rotBefore * Vector3.right, bU = _rotBefore * Vector3.up, bF = _rotBefore * Vector3.forward;
                        if (usePitch) { float c = vAng0 * Vector3.Dot(axN, bR); if (Mathf.Abs(c) > 0.0001f) t.rotation = Quaternion.AngleAxis(-c, bR) * t.rotation; }
                        if (useRoll) { float c = vAng0 * Vector3.Dot(axN, bF); if (Mathf.Abs(c) > 0.0001f) t.rotation = Quaternion.AngleAxis(-c, bF) * t.rotation; }
                        if (useYaw) { float c = vAng0 * Vector3.Dot(axN, bU); if (Mathf.Abs(c) > 0.0001f) t.rotation = Quaternion.AngleAxis(-c, bU) * t.rotation; }
                    }
                }
                if (useRoll)
                {
                    // 滚转：目标滚转率 = 杆量 × 满副翼滚转率（控制Input.z：+1=左滚A / −1=右滚D；+机头轴转 = 左滚）
                    RollCmd = DirectFlightState.ActiveCommand.z;
                    // 诊断：用坡度差分实测"实际滚转率"（区分"指令没给到"还是"转了但没生效"）
                    float bankNow2 = fw.BankAngle;
                    MeasuredRollRateDeg = (Mathf.DeltaAngle(_prevBankAngle, bankNow2)) / dt;
                    _prevBankAngle = bankNow2;
                    float rMax = cfg.AeroRollRateMaxDeg > 1f ? cfg.AeroRollRateMaxDeg : IniRollRate(fw);
                    float target = DirectFlightState.ActiveCommand.z * rMax;
                    // 舵面权限 ∝ 动压（气动）；SAS：松杆时带宽 ×AeroSasRollBoost（阻尼更强、姿态稳），有杆量回到 1
                    float kr = Mathf.Max(0.05f, cfg.AeroRollK) * qPitch;
                    if (cfg.AeroSasEnabled)
                        kr *= Mathf.Lerp(Mathf.Max(1f, cfg.AeroSasRollBoost), 1f, Mathf.Clamp01(Mathf.Abs(RollCmd)));
                    // ⚠ 指数(半隐式)积分：显式欧拉在高速下 kr·dt 会 >1 → 角速率每帧翻号 → 抖。
                    // 写成解析解形式，任何 kr·dt 都无条件稳定。
                    _rollRateDeg = target + (_rollRateDeg - target) * Mathf.Exp(-kr * dt);
                    _rollRateDeg = Mathf.Clamp(_rollRateDeg, -rMax, rMax);
                    // ⚠ Quaternion.AngleAxis 的角度参数是**度**：_rollRateDeg 本来就是度/秒，不要再乘 Deg2Rad（曾多乘 → 滚转慢 57 倍）
                    t.rotation = Quaternion.AngleAxis(_rollRateDeg * dt, t.forward) * t.rotation;
                }
                if (useYaw)
                {
                    // 偏航：方向舵 + 垂尾静稳定（+β）+ 阻尼（控制Input.y：+1=右舵E / −1=左舵Q；+机背轴转 = 右偏）
                    float deltaR = DirectFlightState.ActiveCommand.y;
                    // 自动协调舵（2026-09-10 用户："偏航轴的转正效应太小，飞机经常斜着飞"）：
                    // 滚转本身会造出 β（把原攻角分量转成侧滑），垂尾静稳定跟不上 → 一直带侧滑飞。
                    // 玩家不踩舵（|yaw 杆量| 很小）时，自动用方向舵把 β 打回 0（战雷教师的 auto-rudder）。
                    // β>0 = 速度矢量在机头右侧 → 要右舵（正）把它消掉。
                    if (cfg.AeroAutoCoordEnabled && Mathf.Abs(deltaR) < Mathf.Max(0.01f, cfg.AeroAutoCoordStickThresh))
                        deltaR = Mathf.Clamp(SideslipDeg * cfg.AeroAutoCoordGain, -1f, 1f);
                    float betaRad = SideslipDeg * Mathf.Deg2Rad;
                    float mRud = deltaR * Mathf.Max(1f, cfg.AeroYawRudderFullDeg) * Mathf.Deg2Rad;
                    // 垂尾静稳定：β>0 = 速度矢量在机头右侧 → 机头要**往右**掰才对齐（正力矩）。
                    // ⚠ 曾经写成 −β（往左掰）→ 正反馈 → 一滚（滚转会把攻角分量变成 β）就开始偏航/转圈。
                    float mYawStab = betaRad;
                    float mYawDamp = -_yawRateRad * Mathf.Max(0.01f, cfg.AeroYawDampTau);
                    // 舵面/静稳定权限 ∝ 动压（气动）；SAS：松舵时阻尼带宽 ×AeroSasYawBoost（偏航阻尼器效果）
                    float kyaw = Mathf.Max(0.05f, cfg.AeroYawK) * qPitch;
                    if (cfg.AeroSasEnabled)
                        kyaw *= Mathf.Lerp(Mathf.Max(1f, cfg.AeroSasYawBoost), 1f, Mathf.Clamp01(Mathf.Abs(deltaR)));
                    // 同样用指数(半隐式)积分：阻尼项按解析衰减、其余力矩显式积分（高速下也稳定）
                    float yawDampF = Mathf.Exp(-kyaw * Mathf.Max(0.01f, cfg.AeroYawDampTau) * dt);
                    _yawRateRad = _yawRateRad * yawDampF + kyaw * (mRud + mYawStab) * dt;
                    float yMax = Mathf.Max(5f, cfg.AeroYawRateMaxDeg) * Mathf.Deg2Rad;
                    _yawRateRad = Mathf.Clamp(_yawRateRad, -yMax, yMax);
                    t.rotation = Quaternion.AngleAxis(_yawRateRad * Mathf.Rad2Deg * dt, t.up) * t.rotation;
                }
                if (usePitch)
                {
                    // (b) 力矩积分（控制Input.x：负=抬头、正=低头 → δe 取反，使 δe>0 = 抬头方向）
                    float deltaE = -DirectFlightState.ActiveCommand.x;
                    float alphaFull = Mathf.Max(1f, cfg.AeroAlphaFullDeflectionDeg) * Mathf.Deg2Rad;
                    float mSurf = deltaE * alphaFull;                       // 舵面力矩
                    // 静稳定恢复（尾翼）；失速后尾翼被分离气流淹没 → 恢复力矩按 AeroStallStability 削弱
                    float stab = absAlpha > _alphaCritRad ? Mathf.Clamp01(cfg.AeroStallStability) : 1f;
                    float mStab = -alphaRad * stab;
                    float wn = Mathf.Sqrt(Mathf.Max(0.01f, cfg.AeroPitchK * qPitch)); // 固有频率 ω_n = √(K·动压比)
                    // 阻尼稳定器（SAS）：按阻尼比目标 ζ 折算等效阻尼 τ = 2ζ/ω_n →
                    // 松杆时 ζ 大（过阻尼，机头不弹跳/不摆动）；拉杆时 ζ 小（保持响应）
                    float tau = Mathf.Max(0.01f, cfg.AeroPitchDampTau);
                    if (cfg.AeroSasEnabled)
                    {
                        float stickFrac = Mathf.Clamp01(Mathf.Abs(deltaE));
                        float zeta = Mathf.Lerp(cfg.AeroSasZetaRelease, cfg.AeroSasZetaStick, stickFrac);
                        tau = Mathf.Max(tau, zeta * 2f / Mathf.Max(0.5f, wn)); // ζ 目标即实际阻尼比
                    }
                    // （俯仰阻尼不再写进力矩，改由下面的指数积分直接作用在角速率状态上）
                    // 姿态保持（配平模拟）：松杆 → 锁住松杆那一刻的机头仰角，SAS 力矩维持它。
                    // 没这一项时，静稳定力矩会把 α 拉回 0 → 升力没了 → 松杆就自行低头掉高。
                    float mHold = 0f;
                    // ★ 2026-09-13 配平生效时让位：mHold 锁的是"机头仰角"、配平锁的是"航迹倾角"，
                    //   两者目标不同，同时开会互相拉扯。松杆时由 ⑪-c 的配平独占俯仰。
                    if (cfg.AeroSasHoldPitch && _trimWeight <= 0.001f)
                    {
                        // ⚠ 机头仰角自己算：游戏 `PitchAngle = asin(−forward.y)` 是**爬升为负**，
                        // 直接拿来当仰角用会让保持力矩变成正反馈（越偏越推）。
                        float pitchDeg = Mathf.Asin(Mathf.Clamp(t.forward.y, -1f, 1f)) * Mathf.Rad2Deg; // 上仰为正
                        // 迟滞：进入用 AeroSasHoldStick、退出用更大的 AeroSasHoldReleaseStick，
                        // 否则回中时杆量在阈值附近来回晃 → 保持每帧开/关 → 姿态抖动（2026-09-10 用户报）
                        float stickAbs = Mathf.Abs(deltaE);
                        float holdOn = Mathf.Max(0.01f, cfg.AeroSasHoldStick);
                        float holdOff = Mathf.Max(holdOn + 0.01f, cfg.AeroSasHoldReleaseStick);
                        // ⚠ 改成**连续淡出**（2026-09-10 用户："接近 aim 还是回正极慢""aim 向下完全不会处理"）：
                        // 旧的开/关式：杆量 <0.08 进入保持、>0.18 才退出 → 0.08~0.18 之间的小修正被保持力矩(增益1.5)
                        // 盖过舵面力矩(0.1 量级) → 小命令推不动飞机。现在保持权重随杆量连续衰减到 0，小命令也能立刻生效。
                        if (!_holdActive && stickAbs < holdOn) { _holdActive = true; _holdPitchDeg = pitchDeg; }
                        if (_holdActive)
                        {
                            float w = 1f - Mathf.Clamp01((stickAbs - holdOn) / (holdOff - holdOn)); // 1→0 连续淡出
                            float errRad = (_holdPitchDeg - pitchDeg) * Mathf.Deg2Rad;
                            mHold = Mathf.Clamp(cfg.AeroSasHoldGain * errRad, -0.6f, 0.6f) * w;
                        }
                    }
                    else _holdActive = false;
                    // ⚠ 指数(半隐式)积分：阻尼项（mDamp 已从力矩里去掉）按解析衰减，
                    // 舵面/静稳定/保持三项显式积分。显式欧拉下 K·q·τ·dt 在高速会 >1（700kt≈2.3）→ 每帧翻号抖动。
                    float kq = cfg.AeroPitchK * qPitch;
                    float pitchDampF = Mathf.Exp(-kq * tau * dt);
                    _pitchRateRad = _pitchRateRad * pitchDampF + kq * (mSurf + mStab + mHold) * dt;
                    float rateMax = Mathf.Max(5f, cfg.AeroPitchRateMaxDeg) * Mathf.Deg2Rad;
                    _pitchRateRad = Mathf.Clamp(_pitchRateRad, -rateMax, rateMax);

                    // (c) 应用：绕机右轴转（+右轴 = 低头，所以取负号让"抬头速率>0"真的是抬头）
                    t.rotation = Quaternion.AngleAxis(-_pitchRateRad * Mathf.Rad2Deg * dt, t.right) * t.rotation;

                }
                else
                {
                    // ---- 旧方案：风标力矩（静稳定）直接转机头回速度矢量 ----
                    // ★ 2026-09-13 配平生效（松杆）时**整段跳过**：风标力矩的目标是"机头 = 速度矢量"(α→0)，
                    //   与配平的"保持航迹"正好对着干；它跟重力下弯航迹还构成把机头拽向垂直下坠的正反馈。
                    //   松杆时俯仰完全交给 ⑪-c 的配平接管。
                    if (_trimWeight <= 0.001f)
                    {
                        float stability = absAlpha > _alphaCritRad ? cfg.AeroStallStability : 1f;
                        float qwRef = Mathf.Max(1000f, cfg.AeroWeathervaneQRefKpa * 1000f);
                        float wvRate = cfg.AeroWeathervaneRate * (0.5f * rho * speedNow * speedNow / qwRef) * Mathf.Sin(absAlpha) * stability;
                        if (wvRate > 1e-4f)
                        {
                            Vector3 ax = Vector3.Cross(nose, _pathDir);
                            if (ax.sqrMagnitude > 1e-6f)
                                t.rotation = Quaternion.AngleAxis(wvRate * Mathf.Rad2Deg * dt, ax.normalized) * t.rotation;
                        }
                    }
                }

                // ---- ⑪-b TVC 直接叠加给三轴（与上面走哪套转动方案无关）：低速舵面没权限时靠矢量强行指向 ----
                // 符号同 controlInput：+机右轴 = 低头、+机上轴 = 右偏、+机头轴 = 左滚
                if (Mathf.Abs(TvcPitchRateDeg) > 0.0001f)
                    t.rotation = Quaternion.AngleAxis(-TvcPitchRateDeg * dt, t.right) * t.rotation;
                if (Mathf.Abs(TvcYawRateDeg) > 0.0001f)
                    t.rotation = Quaternion.AngleAxis(TvcYawRateDeg * dt, t.up) * t.rotation;
                if (Mathf.Abs(TvcRollRateDeg) > 0.0001f)
                    t.rotation = Quaternion.AngleAxis(TvcRollRateDeg * dt, t.forward) * t.rotation;

                // ---- ⑪-c 自动配平·执行：把机头导向 ⑪-b 算出的目标仰角 ----
                // 放在三轴之后，所以**对哪条俯仰路径都生效**（风标 / 运动学 / 俯仰力矩），
                // 不用在每个分支里各写一遍。比例控制 + 角速率上限，松杆时缓慢把机头托住，不抢杆。
                if (_trimWeight > 0.001f)
                {
                    float thetaNowDeg = Mathf.Asin(Mathf.Clamp(t.forward.y, -1f, 1f)) * Mathf.Rad2Deg;
                    float errDeg = trimThetaDeg - thetaNowDeg;
                    float wTrim = Mathf.Clamp(errDeg * cfg.AutoTrimGain,
                        -Mathf.Abs(cfg.AutoTrimRateMaxDeg), Mathf.Abs(cfg.AutoTrimRateMaxDeg));
                    if (Mathf.Abs(wTrim) > 0.0001f)
                        // 符号同俯仰速率：+右轴 = 低头，所以抬头取负号
                        t.rotation = Quaternion.AngleAxis(-wTrim * _trimWeight * dt, t.right) * t.rotation;
                    TrimPitchRateDeg = wTrim * _trimWeight;
                }
                else TrimPitchRateDeg = 0f;

                // ---- ⑫ 攻角/侧滑的上限值（限制动作在 DirectFlightPilot.ApplyAoaLimiter：夹杆量）----
                LimitDeg = 0f; YawLimitDeg = 0f;
                if (cfg.AoaLimiterEnabled)
                {
                    float lo = cfg.AoaLimiterLowMps, hi = cfg.AoaLimiterRefMps;
                    float f = hi > lo + 0.1f ? Mathf.Clamp01((speedNow - lo) / (hi - lo)) : 1f;
                    float curveLimit = Mathf.Lerp(cfg.AoaLimiterMinDeg, cfg.AoaLimiterMaxDeg, f);
                    // 0.9.2 正式版已删除 `StallAoANow`/`MaxAoA`，限制器统一按 cfg 曲线。
                    LimitDeg = Mathf.Max(1f, curveLimit);
                    // 放襟翼 → 失速攻角下调（FlapsAlphaDropDeg）→ 限制器跟着收，别让它放到升力峰值之外
                    // （真实 FBW 也是这样：着陆构型 α 限制更低。2026-09-12 第 3 项）
                    LimitDeg = Mathf.Min(LimitDeg, _alphaCritRad * Mathf.Rad2Deg);
                    // ★ 2026-09-13 高速收紧（用户："拉杆先出 11G 瞬时过载，然后大量掉速导致后面没有转弯速率
                    //   —— 建议将攻角限制器改为速度高会略微变小"）。上面那条曲线到 RefMps 就封顶在 MaxDeg，
                    //   但升力 n = qRatio·(α/α_stall)（qRatio=(V/vs)²）——**同样攻角产生的过载 ∝ V²**：
                    //   600kt 的 18° 就是 ~27G，限制器却一直把 α 顶在老上限，结构 G 钳（反馈+低通）滞后半拍
                    //   才缩杆 → 先冒一个 11G 尖峰；那一两秒里 n² 的诱导阻力加上 sin²α 的大攻角阻力把空速抽干
                    //   → qRatio 掉下来 → 同样杆量再也拉不出过载（"后面没有转弯速率"）。
                    //   正解不是等 G 超了再反馈，而是**按过载反解攻角上限**：
                    //     ① 先解"刚好 n=GMax"的攻角：α_G = α_stall·GMax/qRatio；
                    //     ② 再换算成**限制器的上限** LimitDeg —— 限制器带"渐进带"（见 DirectFlightPilot.ApplyAoaLimiter：
                    //        margin = LimitDeg/2，满杆时稳态 α 只停在 LimitDeg 的 ~0.8 倍，不是 LimitDeg 本身），
                    //        所以反解 limit 使**稳态 α 正好落在 α_G**：α_G = αFull·limit/(αFull + limit/2)
                    //        → limit = α_G·αFull/(αFull − α_G/2)。
                    //   低速 α_G 大（动压比小）→ 反解出的 limit 超过原曲线 → Min 后不生效，退化成旧行为；
                    //   速度越高 limit 越小 = 用户要的"速度高略微变小"，而且**多快都封在 ~GMax**（这才是治本）。
                    float gLimit = (cfg.AoaFromGame && _cachedFw != null)
                        ? Mathf.Max(1f, _cachedFw.EffectiveMaxG)
                        : cfg.AoaLimiterGMax;
                    if (gLimit > 0.5f)
                    {
                        float alphaStallDeg = _alphaCritRad * Mathf.Rad2Deg;
                        float alphaG = alphaStallDeg * gLimit / Mathf.Max(0.05f, qRatio);
                        float alphaFullDeg = Mathf.Max(1f, cfg.AeroAlphaFullDeflectionDeg);
                        // 分母 ≤0 时（α_G 大到"要的 limit 已远超原曲线"）会发散 → 夹住，Min 之后自然不生效
                        float denom = Mathf.Max(1f, alphaFullDeg - alphaG * 0.5f);
                        float limitG = alphaG * alphaFullDeg / denom;
                        LimitDeg = Mathf.Min(LimitDeg, Mathf.Max(cfg.AoaLimiterGFloorDeg, limitG));
                    }
                    // 偏航（侧滑）上限：要么直接指定（AoaLimiterYawMaxDeg>0），要么 = 攻角上限 × 比例
                    YawLimitDeg = cfg.AoaLimiterYawMaxDeg > 0.1f
                        ? cfg.AoaLimiterYawMaxDeg
                        : Mathf.Max(0.5f, LimitDeg * Mathf.Clamp(cfg.AoaLimiterYawFactor, 0.05f, 2f));
                }
                // ---- 偏航（侧滑）**角度**上限：**独立于攻角限制器**（2026-09-11 用户："我需要的是偏航角度限制"
                //      —— 之前没开攻角限制器时能一直带侧滑/把飞机偏航转一整圈）----
                // 曲线（用户 2026-09-11 定）：
                //   ≥250kt ：速度越高越紧 —— 250kt = YawAngleLimitLowDeg，600kt = YawAngleLimitHighDeg
                //   100~250kt：速度越低越宽（1/β 线性），到 100kt 发散 = 不限（低速要能掰机头/压侧滑）
                //   ≤100kt ：**完全解除**（YawLimitDeg=0，Pilot 那边 `>0.1f` 才夹杆量）
                // 开启时**取代**攻角限制器自带的偏航上限（关掉它才回退到 AoaLimiterYawFactor 那套）。
                if (cfg.YawAngleLimitEnabled)
                {
                    float kt = speedNow * 1.94384f;
                    if (kt <= YawAngleLimitFreeKt)
                        YawLimitDeg = 0f;                                       // ≤100kt：不限
                    else if (kt < YawAngleLimitFullKt)
                        YawLimitDeg = cfg.YawAngleLimitLowDeg * (YawAngleLimitFullKt - YawAngleLimitFreeKt)
                                    / (kt - YawAngleLimitFreeKt);
                    else
                        YawLimitDeg = Mathf.Lerp(cfg.YawAngleLimitLowDeg, cfg.YawAngleLimitHighDeg,
                            Mathf.Clamp01((kt - YawAngleLimitFullKt)
                                / Mathf.Max(1f, YawAngleLimitZeroKt - YawAngleLimitFullKt)));
                }

                // ---- ⑭ 诊断 + 同步游戏自己的速度矢量 / 过载 ----
                PathPitchDeg = Mathf.Asin(Mathf.Clamp(_pathDir.y, -1f, 1f)) * Mathf.Rad2Deg;
                Active = true;
                if (_owner != null) _owner._velocityVecInUnity = _pathDir * _owner._velocityInUnity;
                // G 数按本模型算：原版 `CalculateGForce` 用"速度×机头"（现在机头已不等于速度矢量，
                // 还会被我们撤销旋转），所以直接写成本模型的载荷系数 n = 升力/重力，
                // 让 HUD 的 G、结构 G 钳、黑瞳/过载模拟、3PAC 式失速判据全部用同一套数。
                try
                {
                    fw.GLoad = LoadFactorN;
                    fw.LastVelocityVector = _pathDir * vOut; // 顺带把"上一帧速度矢量"写成真实航迹（供原版/其它系统读）
                    // 真实角速率写回游戏属性：鼠标控制律的阻尼项读的就是 PitchRate/BankRate
                    // （原版那俩是"杆量×最大速率"算出来的运动学值，我们撤销了原版旋转后就不再代表实际角速率，
                    //   不写回去 → 阻尼项失真 → 滚转环失稳：稍微一转就进螺旋/转圈）
                    fw.PitchRate = -_pitchRateRad * Mathf.Rad2Deg - TvcPitchRateDeg; // 符号随原版约定（正 = 低头方向）
                    fw.BankRate = _rollRateDeg + TvcRollRateDeg;                     // 符号随 controlInput.z（正 = 左滚方向）；含 TVC 滚转增益
                }
                catch { }
                if (DirectFlightDebug.Enabled && Time.unscaledTime - _diagT >= 0.5f)
                {
                    _diagT = Time.unscaledTime;
                    // 三个"过载天花板"一起打出来（2026-09-12 用户："500kt 拉不到 9G"）——
                    // 一眼看出这一刻到底是被谁卡住：升力（α 峰值）/ 机头速率 / 结构 G 钳。
                    float gLift = qRatio;                                            // 升力峰值处 n = q比
                    float gRate = _diagPitchRateDeg * Mathf.Deg2Rad * speedNow / G0; // n = ω·V/g
                    DirectFlightDebug.Diag("Aero: α=" + AoADeg.ToString("0.0") + "° n=" + LoadFactorN.ToString("0.00")
                        + " q/q_s=" + qRatio.ToString("0.00") + " stall=" + StallFromLift.ToString("0.00")
                        + " V=" + (speedNow * 1.94384f).ToString("0") + "kt"
                        + " | 上限: 升力" + gLift.ToString("0.0") + "G"
                        + " 速率" + gRate.ToString("0.0") + "G(ω=" + _diagPitchRateDeg.ToString("0.0") + "°/s)"
                        + " G钳×" + DirectFlightPilot.GClampScale.ToString("0.00")
                        + " α限=" + LimitDeg.ToString("0.0") + "°");
                }
            }
            catch { Active = false; }
        }

        private static float _diagT = float.NegativeInfinity;
        /// <summary>本帧实际生效的俯仰角速率（度/秒，含 AeroKinPitchRateMul 与 auth）——诊断"过载天花板"用。</summary>
        private static float _diagPitchRateDeg;
        private static float _tvcDiagT = float.NegativeInfinity;

        /// <summary>帧末再同步速度矢量（Aircraft.OnUpdateEveryFrame 会按机头重算覆盖）。</summary>
        public static void LateSync()
        {
            try
            {
                if (!Active || _owner == null || _owner.transform == null) return;
                _owner._velocityVecInUnity = _pathDir * _owner._velocityInUnity;
            }
            catch { }
        }
    }
}
