using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// 进/退驾驶 + 每帧采样键盘/油门，产出 ActiveCommand/ActiveThrottle（写入时机：DirectFlightInputPatch 的
    /// FixedWingFlightPhysics.OnUpdate Postfix——原版该 Update 内的键盘手操块每帧清 controlInput 再写原始键，
    /// 只有后置 postfix 再写回才能保证帧内终值是本 mod 的值）。任务2：键盘直写（未加 0.7s ramp，见任务3）。
    /// 仅固定翼（Aircraft 且 Motioncontroller 是 FixedWingFlightPhysics）；直升机/VTOL 暂 TODO。
    /// </summary>
    internal static class DirectFlightPilot
    {
        // ---- 进入时快照（退出逐项恢复） ----
        /// <summary>攻角限制器生效的速度上限（节）—— 已挪到 cfg `AoaLimiterMaxSpeedKt`（默认 0 = 全程生效）。
        /// 旧的硬编码 530kt 在俯仰速率 ×2 之后成了"高速没人管 α"的洞，见 cfg 里的说明。</summary>
        private static float AoaLimiterMaxSpeedKtCfg
        {
            get { var c = DirectFlightConfig.Loaded; return c != null ? c.AoaLimiterMaxSpeedKt : 0f; }
        }

        /// <summary>速度闸是否放行（上限 ≤0 视为不限速）。</summary>
        private static bool AoaLimiterSpeedGateOk(FixedWingFlightPhysics fw)
        {
            float cap = AoaLimiterMaxSpeedKtCfg;
            return cap <= 0.5f || ReadVelocity(fw) * 1.94384f < cap;
        }

        private static bool _prevControlOverride;
        private static bool _prevCmdPos;
        private static bool _prevPlayerCmd;
        private static bool _prevHeliHasControl;
        private static ObjectBase _savedAiAttack;
        private static ObjectBase _savedAiDestroy;
        // 进入驾驶设为“限制开火”（与地面 mod 同口径），退出恢复
        private static ObjectBase.WeaponStatus _prevWeaponStatus;
        private static bool _weaponStatusSaved;
        private static float _nextWeaponHold;

        // ---- 三轴 0.7s 线性 ramp（任务3）：按住线性涨到满、松开线性回中 ----
        private static AxisRamp _pitchRamp;
        private static AxisRamp _rollRamp;
        private static AxisRamp _yawRamp;

        // ---- 撞地自毁（2026-09-07：净距低于 CrashImpactFt=10ft 即自毁；取不到表面退化为"该动没动"停住兜底） ----
        private static float _stuckTime;              // 兜底：连续"该动没动"(地速≈0)累计
        private static Vector3 _crashLastPos;         // 上一帧位置（算地速）
        private static bool _crashHasLast;            // 是否已有上一帧位置
        private static float _crashDiagT = -99f;      // 贴地诊断日志节流
        private static bool _surfTried;
        private static System.Reflection.PropertyInfo _surfProp; // ObjectBase.SurfaceHeightInUnity
        // 撞地/撞水特效（2026-09-07）：读宿主 _obp 的 _hitGroundEffect/_hitWaterEffect 播
        private static System.Reflection.FieldInfo _crashObpF;
        private static System.Reflection.FieldInfo _fxGroundF;
        private static System.Reflection.FieldInfo _fxWaterF;
        private static GameObject _crashFxAnchor;      // 独立特效锚点（避免随自毁一起被删）
        private static MethodInfo _destroyMethod;     // ObjectBase.destroyObject(bool,bool,TCEvent)
        private static bool _tceTried;
        private static Type _tceType;                 // SeaPower.TacView+TCEvent

        // ---- 驾驶本机音量衰减（压低被控机引擎/加力声；退出恢复，2026-09-06 用户） ----
        private static AudioSource[] _duckSources;
        private static float[] _duckOrigVol;
        private static AudioSource _duckAbSource;
        private static float _duckAbVol;

        // ---- 节流阀加力锁（0-100% 干区顶锁；100% 处再按一次"调大"越门进 100-110% 加力区） ----
        private static bool _abUnlocked;

        // ---- 飞行员过载黑视（2026-09-07 用户）：血条/黑视/画面变暗 ----
        private static ObjectBase _pilotGLast;
        private static float _pilotBar = 1f;     // 0..1（1=满）
        private static bool _pilotBlack;         // 黑视中
        private static float _pilotBlackT;       // 黑视已持续

        internal static float PilotBar { get { return _pilotBar; } }
        internal static bool IsBlackedOut { get { return AceOn ? false : _pilotBlack; } }

        // ---- 皇牌空战模式（2026-09-08 用户彩蛋；面板开关）----
        private static bool _aceThrustApplied;
        private static AircraftParameters _aceAp;
        private static float _aceDry0, _aceWet0;
        // 仇恨放大：原版 AI 饱和攻击数（ObjectBase 属性读 _obp._missilesToSaturateValue/_torpedoesToSaturateValue）
        private static bool _aceSatApplied;
        private static object _aceSatObp;
        private static float _aceSatM0, _aceSatT0;
        private static FieldInfo _obpField2, _satMField, _satTField;
        // 皇牌空战期间的《气动模拟》暂存（2026-09-12 用户："开皇牌空战自动关气动模拟，记录当前状态，退出时复原"）
        private static bool _aceAeroSaved;      // 是否已记下进入皇牌前的气动开关
        private static bool _aceAeroSim0;       // 进入皇牌前的 AeroSimEnabled

        internal static bool AceOn
        {
            get { var c = DirectFlightConfig.Loaded; return c != null && c.AceMode; }
        }

        /// <summary>面板开关皇牌空战：开=回满 HP8/清过载残留/引擎推力×3；关=还原推力。</summary>
        internal static void ToggleAce()
        {
            var c = DirectFlightConfig.Loaded;
            if (c == null) return;
            c.AceMode = !c.AceMode;
            if (c.AceMode)
            {
                DirectFlightState.PilotHp = 8f;
                ResetPilotGState();
                ApplyAceThrust();
                ApplyAceAeroOff(c);
            }
            else
            {
                RestoreAceThrust();
                RestoreAceAero(c);
            }
            DirectFlightDebug.Info("DirectFlight: 皇牌空战模式 " + (c.AceMode ? "开（HP8/关过载/推力×3/转向增益/15s装填）" : "关"));
        }

        internal static void ApplyAceThrust()
        {
            try
            {
                if (!AceOn || _aceThrustApplied) return;
                var fw = DirectFlightState.Fw;
                if (fw == null) return;
                var ap = fw._ap as AircraftParameters;
                if (ap == null) return;
                _aceAp = ap;
                _aceDry0 = ap._maxDryThrust;
                _aceWet0 = ap._maxWetThrust;
                ap._maxDryThrust = _aceDry0 * 3f;
                ap._maxWetThrust = _aceWet0 * 3f; // idle 不动 → 全行程≈3×
                _aceThrustApplied = true;
                ApplyAceThreat(); // 皇牌空战 仇恨×3（2026-09-08 用户）
                DirectFlightDebug.Info("DirectFlight: 皇牌空战 引擎推力 ×3");
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 皇牌空战推力应用异常: " + e); }
        }

        internal static void RestoreAceThrust()
        {
            try
            {
                if (_aceThrustApplied && _aceAp != null)
                {
                    _aceAp._maxDryThrust = _aceDry0;
                    _aceAp._maxWetThrust = _aceWet0;
                    _aceThrustApplied = false;
                    _aceAp = null;
                }
                RestoreAceThreat(); // 仇恨放大还原（2026-09-08 用户：×3，仅皇牌空战）
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 皇牌空战推力还原异常: " + e); }
        }

        /// <summary>皇牌空战中强制关掉《气动模拟》（只记一次原状），退出时由 RestoreAceAero 复原。</summary>
        internal static void ApplyAceAeroOff(DirectFlightConfig c)
        {
            try
            {
                if (c == null) return;
                if (!_aceAeroSaved) { _aceAeroSim0 = c.AeroSimEnabled; _aceAeroSaved = true; }
                if (!c.AeroSimEnabled) return;
                c.AeroSimEnabled = false;
                DirectFlightAero.Reset(DirectFlightState.Piloted); // 同面板关掉时的处理：清掉航迹/攻角残留
                DirectFlightDebug.Info("DirectFlight: 皇牌空战 → 自动关闭气动模拟（退出后复原为"
                    + (_aceAeroSim0 ? "开" : "关") + "）");
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 皇牌空战关气动异常: " + e); }
        }

        /// <summary>退出皇牌空战：把《气动模拟》还原成进入前的状态（没记过就什么都不做）。</summary>
        internal static void RestoreAceAero(DirectFlightConfig c)
        {
            try
            {
                if (c == null || !_aceAeroSaved) return;
                c.AeroSimEnabled = _aceAeroSim0;
                _aceAeroSaved = false;
                if (!c.AeroSimEnabled) DirectFlightAero.Reset(DirectFlightState.Piloted);
                DirectFlightDebug.Info("DirectFlight: 皇牌空战退出 → 气动模拟复原为"
                    + (c.AeroSimEnabled ? "开" : "关"));
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 皇牌空战气动复原异常: " + e); }
        }

        /// <summary>皇牌空战：把被驾本机 AI 饱和攻击值 ×3（仇恨增大），原版在 ObjectBase._obp 上，退出/关模式还原。</summary>
        internal static void ApplyAceThreat()
        {
            try
            {
                if (!AceOn || _aceSatApplied) return;
                var host = DirectFlightState.Piloted;
                if (host == null || host.transform == null) return;
                if (_obpField2 == null) _obpField2 = AccessTools.Field(typeof(ObjectBase), "_obp");
                object obp = _obpField2 != null ? _obpField2.GetValue(host) : null;
                if (obp == null) return;
                if (_satMField == null) _satMField = AccessTools.Field(obp.GetType(), "_missilesToSaturateValue");
                if (_satTField == null) _satTField = AccessTools.Field(obp.GetType(), "_torpedoesToSaturateValue");
                if (_satMField == null || _satTField == null) return;
                _aceSatObp = obp;
                _aceSatM0 = System.Convert.ToSingle(_satMField.GetValue(obp));
                _aceSatT0 = System.Convert.ToSingle(_satTField.GetValue(obp));
                _satMField.SetValue(obp, _aceSatM0 * 3f);
                _satTField.SetValue(obp, _aceSatT0 * 3f);
                _aceSatApplied = true;
                DirectFlightDebug.Info("DirectFlight: 皇牌空战 本机仇恨 ×3（饱和攻击值）");
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 皇牌空战仇恨放大异常: " + e); }
        }

        internal static void RestoreAceThreat()
        {
            try
            {
                if (!_aceSatApplied || _aceSatObp == null) return;
                if (_satMField != null) _satMField.SetValue(_aceSatObp, _aceSatM0);
                if (_satTField != null) _satTField.SetValue(_aceSatObp, _aceSatT0);
                _aceSatApplied = false;
                _aceSatObp = null;
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 皇牌空战仇恨还原异常: " + e); }
        }

        /// <summary>
        /// 攻角限制器（FBW alpha limiter）：**夹俯仰杆量**而不是掰机头。
        /// 攻角上限由 DirectFlightAero 按空速插值给出（低速 10° / 高速 18°），
        /// 允许的抬头杆量上限 = clamp((上限−当前攻角)/渐进带, −1, 1)：
        ///   还有余量 → ≥1（不干预）；刚到上限 → 0（不许再拉）；超出 → 负值（自动推杆回收）。
        /// 按住解除键（默认 B）直接跳过。
        /// </summary>
        private static bool _aoaLimiterOff;      // 切换式解除标志（2026-09-10 用户：按住 → 切换）
        /// <summary>面板/HUD 用：攻角限制器当前是否**生效**（解除中 = false）。</summary>
        internal static bool AoaLimiterOn
        {
            get
            {
                var cfg = DirectFlightConfig.Loaded;
                if (cfg == null || !cfg.AoaLimiterEnabled) return false;
                return !_aoaLimiterOff;
            }
        }

        /// <summary>
        /// 攻角限制器是否被**解除**：切换键按过（存起来）**且** 空速不超过 AoaLimiterOffMaxKt（默认 530kt）。
        /// 超过该速度即使切到解除也不生效——高速大攻角会直接把机体拉过载，限制器必须留着。
        /// ⚠ 2026-09-11 用户："攻角限制器任何时候都能切换，只是超速不生效" —— 所以**切换键不再受空速闸限制**
        /// （TickAoaLimiterKey 里旧的"空速超了直接拒绝按"已删），只有这里的**生效**判据带速度闸。
        /// </summary>
        /// <summary>攻角限制器**这一刻真的在管事**吗（= ApplyAoaLimiter 里那道判据，逐字一致）：
        /// 开关打开 + 没被解除键放行（含 AoaLimiterOffMaxKt 速度闸）+ 没超 AoaLimiterMaxSpeedKt 硬上限。
        /// 供气动模型门控用：2026-09-12 用户："偏航转正这个限制在攻角限制器打开时才有效"
        /// （用 B 键解除时不修正，自由飞让玩家自己握侧滑）。
        /// 与上面那个给面板/HUD 用的 `AoaLimiterOn` 属性**不同**：那个只看开关+解除标志，不看速度闸。</summary>
        internal static bool AoaLimiterEffective(FixedWingFlightPhysics fw)
        {
            try
            {
                var cfg = DirectFlightConfig.Loaded;
                if (cfg == null || !cfg.AoaLimiterEnabled) return false;
                if (AoaLimiterOverrideActive(fw)) return false;
                return AoaLimiterSpeedGateOk(fw);
            }
            catch { return false; }
        }

        private static bool AoaLimiterOverrideActive(FixedWingFlightPhysics fw)
        {
            try
            {
                if (!_aoaLimiterOff) return false;
                float kt = ReadVelocity(fw) * 1.94384f; // 米/秒 → 节
                return kt <= DirectFlightConfig.Loaded.AoaLimiterOffMaxKt;
            }
            catch { return false; }
        }

        /// <summary>切换键处理（每帧一次，GetKeyDown）：按一下解除、再按一下恢复。
        /// 2026-09-11 用户："任何时候都能切换，只是超速不生效" —— 按键**不再看空速**
        /// （旧版 >AoaLimiterOffMaxKt 直接拒绝按，日志"不可解除"），超速只是让"解除"暂不生效
        /// （AoaLimiterOverrideActive 里那道速度闸），慢下来自动接管。</summary>
        private static void TickAoaLimiterKey(FixedWingFlightPhysics fw)
        {
            try
            {
                var cfg = DirectFlightConfig.Loaded;
                if (cfg == null || cfg.AoaLimiterOffKey == KeyCode.None) return;
                if (!Input.GetKeyDown(cfg.AoaLimiterOffKey)) return;
                _aoaLimiterOff = !_aoaLimiterOff;

                float kt = ReadVelocity(fw) * 1.94384f;
                bool effective = !_aoaLimiterOff
                    || !cfg.AoaLimiterEnabled
                    || kt <= cfg.AoaLimiterOffMaxKt;
                DirectFlightDebug.Info("DirectFlight: 攻角限制器 " + (_aoaLimiterOff ? "解除（OFF）" : "恢复（ON）")
                    + (effective ? "" : "，但空速 " + kt.ToString("0") + "kt > "
                        + cfg.AoaLimiterOffMaxKt.ToString("0") + "kt → 暂不生效（超速仍限制）"));
            }
            catch { }
        }

        private static void ApplyAoaLimiter(FixedWingFlightPhysics fw)
        {
            try
            {
                var cfg = DirectFlightConfig.Loaded;
                // 攻角/侧滑的测量都来自气动模型 → 气动模拟关掉时两者都做不了
                if (cfg == null || !cfg.AeroSimEnabled) return;
                TickAoaLimiterKey(fw);                       // 攻角限制器开关：**任意速度都能按**（2026-09-10 用户）
                DirectFlightAero.LimitActive = false;
                Vector3 c = DirectFlightState.ActiveCommand;
                bool clamped = false;

                // ---- 攻角（俯仰）限制：受攻角限制器开关 / 解除键 / 速度闸（cfg AoaLimiterMaxSpeedKt，默认不限速）----
                if (cfg.AoaLimiterEnabled && !AoaLimiterOverrideActive(fw)
                    && AoaLimiterSpeedGateOk(fw))
                {
                    float limit = DirectFlightAero.LimitDeg;
                    if (limit > 0.5f)
                    {
                        float margin = Mathf.Max(1f, limit * 0.5f);             // 渐进带（度）
                        // ⚠ 杆量符号（反编译 + 实测）：controlInput.x **负 = 抬头**、正 = 低头。
                        // 所以"允许的最大抬头量" upAllowed 对应的是 x 的**下界**：x ≥ −upAllowed。
                        // 攻角限制器·动态限制（2026-09-10 用户："拉杆到某个位置攻角先冲过目标值再被拉回"）：
                        // 纯比例限制只在 α 已越限后才夹杆，而 α 有惯性 → 必过冲。这里用 α 的**变化率超前补偿**
                        // （预测 α + α̇·LeadSec）→ 提前介入，α 峰值正好落在上限上。
                        float alphaLead = DirectFlightAero.AoADeg + DirectFlightAero.AoARateDegPerSec * cfg.AoaLimiterLeadSec;
                        float upAllowed = Mathf.Clamp((limit - alphaLead) / margin, -1f, 1f);
                        if (c.x < -upAllowed)
                        {
                            c.x = -upAllowed;
                            clamped = true;
                        }
                    }
                }

                // ---- 偏航（侧滑）**角度**限制：**独立于攻角限制器开关**，也不受解除键影响 ----
                // （2026-09-11 用户："我需要的是偏航角度限制" —— 之前没开攻角限制器时能一直带侧滑、
                //   把飞机偏航转一整圈）。上限由 DirectFlightAero.YawLimitDeg 给（随速度收紧）。
                // 偏航杆量 +1 = 右舵、-1 = 左舵；侧滑 β = 速度矢量偏在机头哪侧（右为正）。
                // 右舵会把机头转向速度矢量 → 减小 β；左舵 → 增大 β。所以只夹"加大 |β| 的那一侧"。
                float yawLimit = DirectFlightAero.YawLimitDeg;
                if (cfg.YawAngleLimitEnabled && yawLimit > 0.1f)
                {
                    float beta = DirectFlightAero.SideslipDeg;
                    float yawMargin = Mathf.Max(1f, cfg.YawAngleLimitFadeWideDeg); // 过渡带（独立的键，不借攻角限制器的）
                    float betaAllow = Mathf.Clamp((yawLimit - Mathf.Abs(beta)) / yawMargin, -1f, 1f);
                    float dir = beta >= 0f ? -1f : 1f;      // 这个方向是"继续加大侧滑"的方向
                    if (dir * c.y > betaAllow)
                    {
                        c.y = dir * betaAllow;
                        clamped = true;
                    }
                }
                // 任一处夹了才写回（写回会让 LimitActive 亮起，HUD 显示 LIM）
                if (clamped)
                {
                    DirectFlightState.ActiveCommand = c;
                    DirectFlightAero.LimitActive = true;
                }
            }
            catch { }
        }

        /// <summary>本机是否低于失速速度（失速状态）。</summary>
        internal static bool IsStalled(FixedWingFlightPhysics fw)
        {
            try
            {
                var cfg = DirectFlightConfig.Loaded;
                if (cfg == null || !cfg.StallEnabled) return false;
                var ap = fw != null ? fw._ap as AircraftParameters : null;
                if (ap == null) return false;
                float vStall = ap._stallSpeed * 0.514444f; // 节 → 米/秒
                if (vStall <= 0.1f) return false;
                return ReadVelocity(fw) < vStall;
            }
            catch { return false; }
        }

        /// <summary>
        /// 失速强度 0~1：0=刚到失速速度、1=速度归零（越慢越强，2026-09-10 用户）。
        /// 形状 = clamp01(StallPitchGain × deficit^StallPitchCurve)。
        /// </summary>
        internal static float StallAmount(FixedWingFlightPhysics fw)
        {
            try
            {
                var cfg = DirectFlightConfig.Loaded;
                if (cfg == null || !cfg.StallEnabled) return 0f;
                var ap = fw != null ? fw._ap as AircraftParameters : null;
                if (ap == null) return 0f;
                float vStall = ap._stallSpeed * 0.514444f;
                if (vStall <= 0.1f) return 0f;
                float v = ReadVelocity(fw);
                if (v >= vStall) return 0f;
                float deficit = Mathf.Clamp01((vStall - v) / vStall);
                float k = cfg.StallPitchCurve > 0.01f ? Mathf.Pow(deficit, cfg.StallPitchCurve) : deficit;
                float amt = Mathf.Clamp01(cfg.StallPitchGain * k);
                if (Time.unscaledTime - _stallDiagT >= 1f)
                {
                    _stallDiagT = Time.unscaledTime;
                    DirectFlightDebug.Info("DirectFlight: 失速 速度=" + (v * 1.94384f).ToString("0")
                        + "kt < 失速" + ap._stallSpeed.ToString("0") + "kt，虚拟aim下压量=" + amt.ToString("0.00"));
                }
                return amt;
            }
            catch { return 0f; }
        }

        private static float _stallDiagT = float.NegativeInfinity;

        /// <summary>
        /// 失速用的**虚拟 aim**：从机头方向往"世界正下方"插值，amt 越大越接近正下方（=1 就是正下方）。
        /// 交给同一套 aim→控制律（滚转朝向 + 拉杆）去飞，所以 F8 鼠标律/F9 键盘表现一致，
        /// 俯仰/滚转/偏航都由控制律自然产生，不是硬压俯仰杆。
        /// 末端的极点钳制沿用鼠标 aim 那套（离世界竖直 ≥1°），避免相机 LookRotation 万向锁抽搐。
        /// </summary>
        internal static Vector3 StallAimDir(Transform t, float amt)
        {
            try
            {
                if (t == null) return Vector3.down;
                Vector3 aim = Vector3.Slerp(t.forward, Vector3.down, Mathf.Clamp01(amt));
                if (aim.y < -0.9998f) { aim.y = -0.9998f; aim.Normalize(); }
                return aim;
            }
            catch { return Vector3.down; }
        }

        /// <summary>重置飞行员过载黑视/血条到全新状态（退出驾驶、进入驾驶时都调；2026-09-07 用户：
        /// 过载相关残留值一律清空，重进即全新）。</summary>
        internal static void ResetPilotGState()
        {
            _aoaLimiterOff = false; // 进/退驾驶都复位：新一次驾驶默认限制器生效
            _pilotGLast = null; _pilotBar = 1f; _pilotBlack = false; _pilotBlackT = 0f;
        }

        /// <summary>进/退驾驶开关（快捷键/面板共用）。</summary>
        public static void Toggle()
        {
            if (DirectFlightState.IsActive) Exit();
            else TryEnter();
        }

        /// <summary>直升机接管（2026-12-06 用户计划）：GiveControl + 状态/快照，控制律见 DirectFlightHeli。</summary>
        private static void TryEnterHeli(Helicopter heli)
        {
            if (heli == null || heli.transform == null || heli.IsDestroyed
                || !heli.AcceptsOrdersFromPlayer || !heli.IsControllable)
            {
                DirectFlightDebug.Info("DirectFlight: 直升机不可控/不可指挥，不接管" + SelInfo(heli));
                return;
            }
            _prevPlayerCmd = heli._playerCommandOverride;
            _prevHeliHasControl = heli.HasControl; // 保存进入前的 AI/控制状态，退出时交还
            if (heli._ai != null)
            {
                _savedAiAttack = heli._ai._objectToAttack;
                _savedAiDestroy = heli._ai._objectToDestroy;
            }
            _prevWeaponStatus = heli._weaponStatus;
            _weaponStatusSaved = true;
            try { heli.SetWeaponStatus(ObjectBase.WeaponStatus.Hold, false); } catch { }

            DirectFlightHeli.Enter(heli);

            DirectFlightState.IsActive = true;
            DirectFlightState.Piloted = heli;
            DirectFlightState.Fw = null;
            DirectFlightState.Heli = heli;
            DirectFlightState.Locked = null;
            DirectFlightState.AimDir = heli.transform.forward;
            DirectFlightState.AimYawDeg = 0f;
            DirectFlightState.AimPitchDeg = 0f;
            DirectFlightState.ActiveCommand = Vector3.zero;
            DirectFlightState.ActiveThrottle = DirectFlightConfig.Loaded.HeliStartCollective;
            DirectFlightState.BrakeActive = false;
            ResetPilotGState();
            DirectFlightState.PilotHp = AceOn ? 8f : 0f;
            try { CaptureCockpitAudio(); } catch { }
            try { DirectFlightPpi.ResetOnEnter(heli); } catch { }
            DirectFlightDebug.Info("DirectFlight: 进入驾驶（直升机） " + Describe(heli));
        }

        public static void TryEnter()
        {
            if (DirectFlightState.IsActive) return;

            // 插件加载时没读到游戏语言（单例未建好）→ 开始驾驶时再试一次
            try { DirectFlightUI.TryDetectLanguageOnce(); } catch { }

            var rp = Singleton<RenderPosition>.Instance;
            var obj = rp != null ? rp.getSelectedObject() : null;
            if (obj == null || obj.transform == null)
            {
                DirectFlightDebug.Info("DirectFlight: 进驾驶失败，无选中单位");
                return;
            }
            if (obj is Helicopter heli)
            {
                TryEnterHeli(heli);
                return;
            }
            if (!(obj is Aircraft ac) || ac.Motioncontroller == null)
            {
                DirectFlightDebug.Info("DirectFlight: 选中单位不是固定翼飞机（Aircraft），不接管" + SelInfo(obj));
                return;
            }
            if (obj.IsDestroyed || !obj.AcceptsOrdersFromPlayer || !obj.IsControllable)
            {
                DirectFlightDebug.Info("DirectFlight: 选中单位不可控/不可指挥，不接管" + SelInfo(obj));
                return;
            }
            // ---- 物理模型解析 ----
            // 巡航中已挂 FixedWingFlightPhysics 直接开；编队飞行(FormationFlightPhysics，internal 类故类型名判定)
            // → 先调原版 Aircraft.SetFlightPhysicsModel(true) 脱离编队切回巡航物理再接管。
            // 其余阶段（滑行/起飞/弹射/VTOL/坠毁/无油下坠）挂的是其它 MotionController 子类，不接管。
            var fw = ac.Motioncontroller as FixedWingFlightPhysics;
            if (fw == null && IsFormationPhysics(ac.Motioncontroller))
            {
                DirectFlightDebug.Info("DirectFlight: 编队飞行中(FormationFlightPhysics)，调 SetFlightPhysicsModel 脱离编队切巡航物理" + SelInfo(obj));
                try
                {
                    fw = ac.SetFlightPhysicsModel(true) as FixedWingFlightPhysics;
                }
                catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 切换巡航物理异常: " + e); }
            }
            if (fw == null)
            {
                DirectFlightDebug.Info("DirectFlight: 飞机物理模型不可驾驶（仅巡航 FixedWingFlightPhysics / 编队 FormationFlightPhysics 可接管），跳过" + SelInfo(obj));
                return;
            }

            // ---- 快照 ----
            _prevControlOverride = fw.controlOverride;
            _prevCmdPos = fw.commandPositionOverride;
            _prevPlayerCmd = obj._playerCommandOverride;
            if (obj._ai != null)
            {
                _savedAiAttack = obj._ai._objectToAttack;
                _savedAiDestroy = obj._ai._objectToDestroy;
            }

            // ---- 接管：置玩家指挥 + 关 AI（航点/自动攻击目标） ----
            _prevWeaponStatus = obj._weaponStatus;
            _weaponStatusSaved = true;
            try { obj.SetWeaponStatus(ObjectBase.WeaponStatus.Hold, false); } catch { } // 进入驾驶=限制开火
            obj._playerCommandOverride = true;   // 原版 FixedWingFlightPhysics.CalculateInput/Throttle 看到手操
            fw.controlOverride = true;           // CalculateInput 早退，AI 不再重算 controlInput
            fw.commandPositionOverride = false;  // 关掉位置/航向指令
            if (obj._ai != null) { obj._ai._objectToAttack = null; obj._ai._objectToDestroy = null; }

            DirectFlightState.IsActive = true;
            DirectFlightState.Piloted = obj;
            DirectFlightState.Fw = fw;
            DirectFlightState.Locked = null;
            DirectFlightState.MouseFlightActive = false;  // 进驾驶(F9)=键盘模式；F8 切鼠标操纵模式，两者互斥（不同时开）
            DirectFlightState.AimYawDeg = 0f;
            DirectFlightState.AimPitchDeg = 0f;
            DirectFlightState.AimDir = obj.transform.forward;
            DirectFlightState.ActiveCommand = Vector3.zero;
            DirectFlightState.ActiveThrottle = Mathf.Clamp(DirectFlightConfig.Loaded.ThrottleStart, 0f, 1.1f);
            DirectFlightState.BrakeActive = false;
            _abUnlocked = false;
            DirectFlightState.HideBodyRequested = false;
            _pitchRamp.Reset(); _rollRamp.Reset(); _yawRamp.Reset();
            ResetPilotGState();   // 全新驾驶：过载黑视/血条清零（2026-09-07 用户：任何残留都清）
            DirectFlightState.PilotHp = AceOn ? 8f : 0f; // 皇牌空战 HP8；普通模式原版无保护
            ApplyAceThrust();     // 皇牌空战：引擎推力×3（Ace 且已接管时）
            DirectFlightMouseFlight.ResetState();
            DirectFlightAero.Reset(obj);   // 攻角/航迹：进驾驶时航迹对齐当前机头
            DirectFlightDirectYaw.Reset(); // 直接偏航通道：清残留角速度
            DirectFlightStall.ResetState();
            DirectFlightFlaps.Reset(obj);  // 襟翼：进驾驶从收起开始（原版 UpdateFlaps 已被屏蔽）
            DirectFlightRadar.Reset();     // 雷达开关：换机重建 ViewModel 缓存
            WriteThrottle(fw, RawForThrottle(fw, DirectFlightState.ActiveThrottle, false));

            CaptureCockpitAudio();   // 压低本机引擎音量（进驾驶立即生效，Tick 每帧重申防游戏覆盖）
            // 重新进入驾驶：雷达关 / DL 关 / PPI 显示状态重置（2026-12-05 用户）
            try { DirectFlightPpi.ResetOnEnter(obj); } catch { }
            DirectFlightDebug.Info("DirectFlight: 进入驾驶 " + Describe(obj));
        }

        public static void Exit()
        {
            if (!DirectFlightState.IsActive) return;
            try { DirectFlightAudio.StopAll(); } catch { }
            bool wasHeli = DirectFlightState.Heli != null;
            if (wasHeli) { try { DirectFlightHeli.Exit(); } catch { } }
            var obj = DirectFlightState.Piloted;
            var fw = DirectFlightState.Fw;
            DirectFlightAero.Reset(null);      // 攻角/航迹：退驾驶停止接管
            DirectFlightDirectYaw.Reset();     // 直接偏航通道：清残留角速度
            DirectFlightStall.ResetState();
            DirectFlightFlaps.Reset(obj);      // 襟翼：退驾驶收起（原版 UpdateFlaps 随即按速度自己接管）
            DirectFlightRadar.Reset();
            RestoreAceThrust(); // 皇牌空战：还原引擎推力（幂等）
            if (fw != null)
            {
                fw.controlOverride = _prevControlOverride;
                fw.commandPositionOverride = _prevCmdPos;
                fw.controlInput = Vector3.zero;
                WriteThrottle(fw, 0f);
            }
            _abUnlocked = false;
            DirectFlightState.BrakeActive = false;
            if (obj != null)
            {
                obj._playerCommandOverride = _prevPlayerCmd;
                // 直升机交还：恢复进入前的 HasControl（AI 接管的关键）；不能一律置 false
                if (wasHeli && !obj.IsDestroyed)
                {
                    try { obj.HasControl = _prevHeliHasControl; } catch { }
                }
                if (_weaponStatusSaved) { try { obj.SetWeaponStatus(_prevWeaponStatus, false); } catch { } }
                if (obj._ai != null)
                {
                    obj._ai._objectToAttack = _savedAiAttack;
                    obj._ai._objectToDestroy = _savedAiDestroy;
                }
            }
            _weaponStatusSaved = false;
            DirectFlightState.IsActive = false;
            DirectFlightState.Piloted = null;
            DirectFlightState.Fw = null;
            DirectFlightState.Heli = null;
            DirectFlightState.Locked = null;
            DirectFlightState.MouseFlightActive = false;
            DirectFlightState.ActiveCommand = Vector3.zero;
            RestoreCockpitAudio();   // 恢复被控机自身音量
            ResetPilotGState();   // 退出即清飞行员过载全部状态（2026-09-07 用户：黑视中退出曾残留暗场/血条0，重进全新）
            DirectFlightDebug.Info("DirectFlight: 退出驾驶" + (obj != null ? " " + Describe(obj) : ""));
        }

        /// <summary>每帧（Driver.Update 调）：自动退检查 + 键盘/油门采样 → ActiveCommand/ActiveThrottle。</summary>
        public static void Tick()
        {
            if (!DirectFlightState.IsActive) return;
            var cfg = DirectFlightConfig.Loaded;
            var obj = DirectFlightState.Piloted;
            var fw = DirectFlightState.Fw;

            // ---- 直升机分支（2026-12-06 用户计划）：状态/接管维护 + DirectFlightHeli 控制律 ----
            var heli = DirectFlightState.Heli;
            if (heli != null)
            {
                if (obj == null || obj.transform == null || heli.IsDestroyed || !heli.IsControllable)
                {
                    DirectFlightDebug.Info("DirectFlight: 直升机驾驶宿主失效/不可控，自动退出");
                    Exit();
                    return;
                }
                if (cfg.AutoExitOnSelectChange)
                {
                    var rp = Singleton<RenderPosition>.Instance;
                    var cur = rp != null ? rp.getSelectedObject() : null;
                    if (!ReferenceEquals(cur, obj))
                    {
                        DirectFlightDebug.Info("DirectFlight: 选中切换，自动退出驾驶");
                        Exit();
                        return;
                    }
                }
                ApplyCockpitAudio();
                obj._playerCommandOverride = true;
                heli._hasControl = true;
                if (obj._ai != null) { obj._ai._objectToAttack = null; obj._ai._objectToDestroy = null; }
                if (Time.unscaledTime >= _nextWeaponHold)
                {
                    _nextWeaponHold = Time.unscaledTime + 0.5f;
                    if (obj._weaponStatus != ObjectBase.WeaponStatus.Hold)
                        try { obj.SetWeaponStatus(ObjectBase.WeaponStatus.Hold, false); } catch { }
                }
                DirectFlightHeli.Tick(heli);
                return;
            }

            // ---- 自动退出 ----
            if (obj == null || obj.transform == null || fw == null || obj.IsDestroyed || !obj.IsControllable)
            {
                DirectFlightDebug.Info("DirectFlight: 驾驶宿主失效/不可控，自动退出");
                Exit();
                return;
            }
            if (cfg.AutoExitOnSelectChange)
            {
                var rp = Singleton<RenderPosition>.Instance;
                var cur = rp != null ? rp.getSelectedObject() : null;
                if (!ReferenceEquals(cur, obj))
                {
                    DirectFlightDebug.Info("DirectFlight: 选中切换，自动退出驾驶");
                    Exit();
                    return;
                }
            }
            if (!ReferenceEquals(DirectFlightState.Piloted, obj) || DirectFlightState.Fw != fw)
            {
                DirectFlightState.Piloted = obj;
                DirectFlightState.Fw = fw; // 校正缓存（异常时自愈）
            }

            // 襟翼（F 键开关 + 限速/超速保护 + 代码动画，2026-09-12 用户）
            DirectFlightFlaps.Tick(fw, obj);

            // ---- 撞地自毁：净距低于阈值/该动没动 → 先按表面类型播特效（撞地/撞水），再退驾驶并自毁 ----
            if (cfg.GroundCrash && CrashDetect(obj))
            {
                DirectFlightDebug.Info("DirectFlight: 触地自毁 " + Describe(obj));
                SpawnCrashSurfaceEffect(obj); // _hitGroundEffect / _hitWaterEffect（先于销毁播）
                Exit();          // 先退驾驶（恢复接管/油门/音量）
                SelfDestroy(obj);
                return;
            }

            // ---- 本机音量压低（进驾驶捕获的音源，每帧重申防游戏按油门重设音量） ----
            ApplyCockpitAudio();

            // ---- 每帧重申接管（防原版/其它逻辑清掉） ----
            obj._playerCommandOverride = true;
            fw.controlOverride = true;
            fw.commandPositionOverride = false;
            if (obj._ai != null) { obj._ai._objectToAttack = null; obj._ai._objectToDestroy = null; }
            // 保持“限制开火”（防原版 AI/任务改回自由开火；0.5s 检查一次）
            if (Time.unscaledTime >= _nextWeaponHold)
            {
                _nextWeaponHold = Time.unscaledTime + 0.5f;
                if (obj._weaponStatus != ObjectBase.WeaponStatus.Hold)
                    try { obj.SetWeaponStatus(ObjectBase.WeaponStatus.Hold, false); } catch { }
            }

            float dt = Mathf.Max(0.0001f, Time.unscaledDeltaTime);

            bool mf = DirectFlightState.MouseFlightActive;
            bool stalled = IsStalled(fw); // 低于失速速度（2026-09-10 用户）
            if (mf)
            {
                // ===== 鼠标自动飞控（RC 式照搬：鼠标指向→俯仰/坡度律 + 键盘覆盖 + 0.35 平滑）=====
                // 失速**不**参与这里：杆量/鼠标 aim 完全不动，失速由 ApplyStallDynamics 直接作用在机体上
                DirectFlightMouseFlight.ComputeRc(fw, obj);
            }
            else
            {
                // ===== 键盘操纵（0.7s ramp/回中，txt#1）：controlInput=(pitch,yaw,roll)，符号同 RC（W 上仰=+1）=====
                float upT = Mathf.Max(0.02f, cfg.RampUpTime / (AceOn ? 1.5f : 1f));   // 皇牌空战：转向/响应增益 1.5x
                float downT = Mathf.Max(0.02f, cfg.RampDownTime / (AceOn ? 1.5f : 1f));
                // 俯仰：PitchUp 键（默认 S，"反转Y轴"约定）= 抬头 → 写 −1（controlInput.x 负=抬头，权威符号）
                float pT = IsKey(cfg.PitchUp) ? -1f : IsKey(cfg.PitchDown) ? 1f : 0f;
                float rT = IsKey(cfg.RollLeft) ? 1f : IsKey(cfg.RollRight) ? -1f : 0f;
                float yT = IsKey(cfg.YawRight) ? 1f : IsKey(cfg.YawLeft) ? -1f : 0f;
                float pitch = _pitchRamp.Tick(pT, dt, upT, downT);
                float roll = _rollRamp.Tick(rT, dt, upT, downT);
                float yaw = _yawRamp.Tick(yT, dt, upT, downT);
                // 符号校准（默认 1；个别轴反了可设 -1）
                pitch *= cfg.AxisSignPitch;
                yaw *= cfg.AxisSignYaw;
                roll *= cfg.AxisSignRoll;
                DirectFlightState.ActiveCommand = new Vector3(pitch, yaw, roll);
                DirectFlightState.AimDir = obj.transform.forward;
            }

            // ===== 攻角限制器（2026-09-10 用户：限制攻角，落实到**限制最大杆量**）=====
            // 超限就把抬头杆量夹小/夹成负值（不是掰机头），让攻角自己回落到上限内。F8/F9 都覆盖（在两条通道之后）。
            ApplyAoaLimiter(fw);

            // ===== 俯仰机动增强·能量化（B 键）=====
            // 2026-09-12 用户："之前的按 B，5 倍俯仰速率，仍然应该给未启用气动模拟使用"。
            // 分工：《气动模拟》**开** → B = 解除攻角限制器（AoaLimiterOffKey，切换式，见上）；
            //       《气动模拟》**关** → B = 旧的大幅俯仰增强（按住生效，本条）——那时没有气动模型，
            //       杆量走原版 15°/s 的角速率，只有这条能把机头拽起来。
            // 实现照旧版（v20260907 DirectFlightPilot.cs:252-283）：按住时按 PitchBoostRateDeg×杆量直接转机体，
            // 角速度再用"结构 G 上限（50G≈不限）×9.81/速度"封顶；转过的度数按 PitchBoostSpeedLossPerDeg 扣速度（能量税）；
            // 最后把本帧俯仰杆量清零，免得原版运动学再叠一次。
            bool boostHeld = !cfg.AeroSimEnabled && cfg.PitchBoostKey != KeyCode.None && Input.GetKey(cfg.PitchBoostKey);
            if (boostHeld)
            {
                float cx = DirectFlightState.ActiveCommand.x;
                float mag = Mathf.Abs(cx);
                if (mag > 0.02f && fw.transform != null)
                {
                    float vel = ReadVelocity(fw);
                    float omegaRad = mag * Mathf.Max(0f, cfg.PitchBoostRateDeg) * Mathf.Deg2Rad;
                    float omegaMax = vel > 1f ? (50f * 9.81f) / vel : float.PositiveInfinity;
                    float omega = Mathf.Min(omegaRad, omegaMax);
                    float deg = cx * omega * Mathf.Rad2Deg * dt; // 本帧实际转过的俯仰角（符号同 controlInput.x：负=抬头）
                    fw.transform.rotation = Quaternion.AngleAxis(deg, fw.transform.right) * fw.transform.rotation;
                    if (cfg.PitchBoostSpeedLossPerDeg > 0f)
                        SpeedLossForDeg(fw, cfg.PitchBoostSpeedLossPerDeg, Mathf.Abs(deg));
                }
                var c2 = DirectFlightState.ActiveCommand; // 关掉本帧原版俯仰杆，避免叠加打架
                c2.x = 0f;
                DirectFlightState.ActiveCommand = c2;
            }

            // ---- 结构 G 钳制（2026-09-06 用户：普通键盘也要按 G 数限制，660节满杆不再 13G）
            //      按住"解除攻角限制器"键同效放开（手动超控），普通模式按 ini MaxG/缺9G ----
            bool boosting = AoaLimiterOverrideActive(fw) || boostHeld; // 解除键 / 旧增强键：都放开 G 钳
            if (!stalled) // 失速：不做结构 G 钳（否则高速俯冲时 G 钳会把失速低头缩回去）
                ClampCommandToG(fw, (AceOn || boosting) ? 50f : StructMaxG(fw)); // 皇牌空战：放开 G 钳制

            // ---- 飞行员过载黑视：扣/回血条、黑视计时；仅血条清零(黑视)时才限操纵到 20%（2026-09-07 用户，去掉线性限制）----
            if (!AceOn) TickPilotG(obj, fw, dt); // 皇牌空战：关过载黑视模拟
            if (_pilotBlack && !stalled) // 失速时不施加黑视操纵限制（失速是气动结果，与飞行员状态无关）
            {
                var bc = DirectFlightState.ActiveCommand;
                DirectFlightState.ActiveCommand = new Vector3(
                    bc.x * cfg.PilotGControlFactor,
                    bc.y * cfg.PilotGControlFactor,
                    bc.z * cfg.PilotGControlFactor);
            }

            // ===== 节流阀（2026-09-06 用户：0~110% 油门表）=====
            // 0-100% = 怠速→最大干推力；100-110% = 加力区。100% 处"加力锁"：需在顶住时再按一次"调大"越门。
            // 松开保持当前值；0% 仍按住收 = 触发原版减速板（写负 throttleInput，Throttle 拉 0 → UpdateSpeedbrake）。
            bool thrUp = IsKey(cfg.ThrottleUp) || IsKey(cfg.ThrottleUpAlt);
            bool thrDown = IsKey(cfg.ThrottleDown) || IsKey(cfg.ThrottleDownAlt);
            bool thrUpEdge = (cfg.ThrottleUp != KeyCode.None && Input.GetKeyDown(cfg.ThrottleUp))
                             || (cfg.ThrottleUpAlt != KeyCode.None && Input.GetKeyDown(cfg.ThrottleUpAlt));
            float rod = DirectFlightState.ActiveThrottle;
            bool hasAb = HasAfterburner(fw);                      // 无加力机油门上限 100%（2026-09-08 用户）
            bool atTop = rod >= 0.999f; // 已到 100% 门
            if (rod < 1f) _abUnlocked = false;                    // 回落干区自动解除加力锁
            if (hasAb && atTop && thrUpEdge && !_abUnlocked) _abUnlocked = true; // 有加力：到 100 后再"调大"→ 越门进加力区
            float upRate = dt / Mathf.Max(0.1f, cfg.ThrottleRampTime);  // 节流阀独立行程速率（灵敏度）
            float downRate = upRate;
            if (thrUp)
            {
                if (hasAb)
                {
                    if (!(atTop && !_abUnlocked))                 // 干区顶锁时不越 100
                        rod = Mathf.MoveTowards(rod, 1.1f, upRate);
                }
                else
                {
                    rod = Mathf.MoveTowards(rod, 1f, upRate);     // 无加力：推到 100% 即顶，不进加力带
                }
            }
            else if (thrDown)
            {
                rod = Mathf.MoveTowards(rod, 0f, downRate);       // 减到 0 停住；继续按住 → 减速板
            }
            else
            {
                // 松开油门且杆位刚越过 100（100~101%）→ 吸回 100 干区，避免"显示 100 却仍加力"滞留（2026-09-07 用户）
                if (rod > 1f && rod <= 1.01f) rod = 1f;
            }
            DirectFlightState.ActiveThrottle = rod;
            bool brake = thrDown && rod <= 0.001f;                // 0% 仍按住收 = 减速板
            DirectFlightState.BrakeActive = brake;

            // 写油门（由 DirectFlightInputPatch.OnUpdate postfix 也写，这里兜底保证物理步读到最新）
            WriteThrottle(fw, RawForThrottle(fw, rod, brake));

            // 转弯诱导阻力掉速（230m/s,7G ≈ -48m/s²；cfg TurnDecelCoef）
            // 2026-11-09：气动模拟开启时 DirectFlightAero 已按原版 InducedDrag1g×n² 算过诱导阻力，
            // 这里再叠加一份独立的 TurnDecelCoef 会双算 → 转向掉速偏猛。仅旧直接操控路径保留。
            {
                var acfg = DirectFlightConfig.Loaded;
                bool aeroOwnsDrag = acfg != null && acfg.AeroSimEnabled && acfg.AeroEnabled;
                if (!AceOn && !aeroOwnsDrag) ApplyTurnDragLoss(fw); // 皇牌空战：去掉转弯诱导阻力掉速
            }

            DirectFlightDebug.Diag($"Pilot: cmd={DirectFlightState.ActiveCommand} rod={rod * 100f:0}% raw={RawForThrottle(fw, rod, brake):F2} ab={rod > 1.001f} aim={DirectFlightState.AimYawDeg:F0}/{DirectFlightState.AimPitchDeg:F0}");
        }

        /// <summary>本机是否带加力（湿推力 > 干推力）。无加力机油门上限 100%、没有加力带与加力锁（2026-09-08 用户）。</summary>
        private static bool HasAfterburner(FixedWingFlightPhysics fw)
        {
            try
            {
                var ap = fw != null ? fw._ap as AircraftParameters : null;
                if (ap == null) return true; // 读不到引擎参数：按有加力处理（保持原行为，不削权限）
                return ap._maxWetThrust > ap._maxDryThrust + 1f;
            }
            catch { return true; }
        }

        /// <summary>节流阀杆位(0..1.1) → 写入游戏的 throttleInput 原生值（-1..1）。
        /// 映射依据原版 IL：UpdateThrottle 设 ThrustForce=engineCount×Lerp(_idleThrust,_maxWetThrust,throttleInput)；
        /// ThrustPercent=ThrustForce/(_maxDryThrust×engineCount)，AircraftAnimation.updateAfterburner 在
        /// ThrustPercent&gt;1 时点亮原版 AB 火焰/音效。故：
        ///  - rod∈[0,1]（0-100%）：推力 怠速→最大干推力，rod=1 恰 ThrustPercent=1（AB 不亮）
        ///  - rod∈(1,1.1]（加力区）：推力 干推→湿推(加力)，ThrustPercent&gt;1 → 原版 AB 特效自动点亮
        /// brake=true 时写 -1（负 throttleInput，prefix 把 Throttle 拉 0 → UpdateSpeedbrake 展减速板）。</summary>
        internal static float RawForThrottle(FixedWingFlightPhysics fw, float rod, bool brake)
        {
            if (brake) return -1f;
            if (fw == null) return Mathf.Clamp01(rod);
            try
            {
                var ap = fw._ap as AircraftParameters;
                if (ap == null) return Mathf.Clamp01(rod);
                float idle = ap._idleThrust;
                if (ap._maxWetThrust <= ap._maxDryThrust + 1f && rod > 1f) rod = 1f; // 无加力兜底 clamp（2026-09-08 用户）
                float dry = Mathf.Clamp(ap._maxDryThrust, idle, Mathf.Max(idle, ap._maxWetThrust));
                float wet = ap._maxWetThrust;
                float span = wet - idle;
                if (span <= 0.0001f) return Mathf.Clamp01(rod); // 取不到分段参数 → 线性
                float r;
                if (rod <= 1f)
                    r = (dry - idle) / span * Mathf.Clamp01(rod);
                else
                {
                    float u = Mathf.Clamp01((rod - 1f) / 0.1f);  // 加力带进度 0..1
                    r = ((dry - idle) + (wet - dry) * u) / span;
                }
                return Mathf.Clamp01(r);
            }
            catch { return Mathf.Clamp01(rod); }
        }

        // ---- 俯仰机动增强·能量税/结构 G 限：读标量速度（MotionController.Velocity property，public）----
        private static PropertyInfo _velProp;

        private static float ReadVelocity(MotionController mc)
        {
            if (mc == null) return 0f;
            try
            {
                if (_velProp == null) _velProp = AccessTools.Property(typeof(MotionController), "Velocity");
                if (_velProp == null) return 0f;
                object v = _velProp.GetValue(mc);
                return v is float f ? f : 0f;
            }
            catch { return 0f; }
        }

        /// <summary>转弯诱导阻力掉速（2026-09-07 用户）：dv/dt = −TurnDecelCoef·v·(G−1)，仅 G&gt;1 生效。
        /// 锚点：230m/s 7G（忽略发动机）≈48m/s² → 默认 k=0.0348。cfg TurnDecelCoef 可调。</summary>
        private static void ApplyTurnDragLoss(MotionController mc)
        {
            try
            {
                var cfg = DirectFlightConfig.Loaded;
                float k = cfg.TurnDecelCoef;
                if (k <= 0f || mc == null) return;
                float g = Mathf.Abs(ReadG(mc));
                if (g <= 1.01f) return;
                float v = ReadVelocity(mc);
                if (v <= 1f) return;
                float dt = Mathf.Max(0.0001f, Time.unscaledDeltaTime);
                float nv = Mathf.Max(0f, v - k * v * (g - 1f) * dt);
                if (_velProp == null) _velProp = AccessTools.Property(typeof(MotionController), "Velocity");
                if (_velProp != null) _velProp.SetValue(mc, nv);
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 转弯掉速异常: " + e); }
        }

        // ---- 结构 G 钳制（2026-09-06 用户：660 节满杆拉到 13G=原版手操没走 GLimiter）----
        // 前馈：全杆俯仰≈MaxPitchRate(22°/s) 定速率 → 过载 ω×v/9.81；按速度限出"能用的杆量"，
        // 再加实测 GLoad 硬钳，双保险让 G 显示不超 ini MaxG（缺省 9G）。
        private static PropertyInfo _gProp;
        private static float _gDiagT = -99f;
        private static float _gClampScale = 1f; // G 钳的平滑系数（低通，防开关抖动）
        /// <summary>G 钳当前平滑系数（诊断日志用）。</summary>
        internal static float GClampScale { get { return _gClampScale; } }
        /// <summary>本机空速（米/秒，诊断日志用）。</summary>
        internal static float VelocityMps(FixedWingFlightPhysics fw) { return ReadVelocity(fw); }

        private static float ReadG(MotionController mc)
        {
            if (mc == null) return 0f;
            try
            {
                if (_gProp == null) _gProp = AccessTools.Property(typeof(MotionController), "GLoad");
                if (_gProp == null) return 0f;
                object v = _gProp.GetValue(mc);
                return v is float f ? f : 0f;
            }
            catch { return 0f; }
        }

        /// <summary>结构 G 上限：飞机 ini MaxG；取不到默认 9G（B 增强时由调用方传 50≈不限）。</summary>
        private static float StructMaxG(FixedWingFlightPhysics fw)
        {
            try { var ap = fw != null ? fw._ap as AircraftParameters : null; if (ap != null && ap._maxG > 0.5f) return ap._maxG; }
            catch { }
            return 9f;
        }

        private static void ClampCommandToG(FixedWingFlightPhysics fw, float gcap)
        {
            if (fw == null) return;
            if (!DirectFlightConfig.Loaded.GClamp) return; // cfg GClamp=false：关掉本 mod 的 G 钳（排查用）
            // 2026-09-07 改：去掉"前馈按 22°/s 预缩"(偏保守，600kt 被压到 6.6<9)，改**实测反馈钳**——
            // 实测 |G| ≤ gcap 就不缩（能拉多高拉多高，最多到 ini MaxG）；超过 gcap 才按 gcap/G 缩杆，收敛在上限。
            float g = Mathf.Abs(ReadG(fw));
            // ⚠ 钳制系数要**低通**（2026-09-10 用户"速度一高就开始上下抖"）：GLoad 现在是升力模型的 n，
            // 高速下 n 会贴着 gcap 来回穿 → 瞬时 gcap/g 让杆量每帧被缩放/放开 → 俯仰自激抖动。
            // 低通后等效"渐变收敛到上限"，保护不变但不抖。
            float target = (g > gcap && g > 0.05f) ? Mathf.Clamp(gcap / g, 0.05f, 1f) : 1f;
            float dtc = Mathf.Max(0.0001f, Time.unscaledDeltaTime);
            float kc = 1f - Mathf.Exp(-Mathf.Max(0.1f, DirectFlightConfig.Loaded.GClampSmoothPerSec) * dtc);
            _gClampScale = Mathf.Lerp(_gClampScale, target, kc);
            if (_gClampScale < 0.999f)
            {
                var c = DirectFlightState.ActiveCommand;
                c.x *= _gClampScale; // 只缩俯仰；不动偏航
                DirectFlightState.ActiveCommand = c;
            }
            if (g > 4f && Time.unscaledTime - _gDiagT >= 0.5f)
            {
                _gDiagT = Time.unscaledTime;
                DirectFlightDebug.Info("DirectFlight: G钳诊断 gcap=" + gcap.ToString("0.0")
                    + "G 实测G=" + g.ToString("0.0") + " vel=" + ReadVelocity(fw).ToString("0")
                    + "m/s(≈" + (ReadVelocity(fw) * 1.94384f).ToString("0") + "kt)");
            }
        }

        /// <summary>飞行员过载血条/黑视（2026-09-07 用户）：扣血改线性——G≤StartG(6)=0，G 升到参考 G(9) 时满速率
        /// =1/PilotGZeroSec（9G 十五秒清空），6~9G 间线性、超 9G 同斜率外推更快；血条扣光→黑视 PilotGBlackSec(8s)
        /// （仅操纵限 20%、画面随血条回升变亮），血条不冻结——清空后 G 落回不扣血范围即恢复
        /// （PilotGRecoverSec=8s，原 12s，2026-09-08 用户调快 1.5 倍）。
        /// 按增强键(B, PitchBoostKey)期间锁血：G≥StartG 的扣血段整体跳过（血条冻结不降），G&lt;StartG 仍照常恢复。</summary>
        private static void TickPilotG(ObjectBase host, MotionController mc, float dt)
        {
            var cfg = DirectFlightConfig.Loaded;
            if (!cfg.PilotGBlackout)
            {
                _pilotBar = 1f; _pilotBlack = false; _pilotBlackT = 0f;
                return;
            }
            if (!ReferenceEquals(_pilotGLast, host))
            {
                _pilotGLast = host;
                _pilotBar = 1f; _pilotBlack = false; _pilotBlackT = 0f;
            }
            float g = Mathf.Abs(ReadG(mc));
            bool boost = cfg.PitchBoostKey != KeyCode.None && Input.GetKey(cfg.PitchBoostKey); // B=增强，期间锁血
            if (_pilotBlack)
            {
                _pilotBlackT += dt;
                if (_pilotBlackT >= Mathf.Max(0.1f, cfg.PilotGBlackSec)) _pilotBlack = false;
                // 血条不冻结（2026-09-07 用户）：清空后只要 G 落到不扣血范围(<StartG)就放行下方恢复分支开始回血；
                // 仍扛着 ≥StartG 时走扣血分支，bar=0 触发黑视计时重置 → 黑视延续（持续高压持续昏）。
            }
            if (g >= cfg.PilotGStartG)
            {
                if (!boost) // 按 B 锁血：跳过扣血，血条冻结不降；松开 B 后继续按 G 扣
                {
                    // 线性扣血（2026-09-07 用户）：6G=0 → 9G(参考G) 满速 1/PilotGZeroSec；g>9G 同斜率线性外推更快
                    float zeroRate = 1f / Mathf.Max(0.01f, cfg.PilotGZeroSec);
                    float span = Mathf.Max(0.01f, cfg.PilotGRefG - cfg.PilotGStartG);
                    float rate = zeroRate * ((g - cfg.PilotGStartG) / span);
                    _pilotBar = Mathf.Max(0f, _pilotBar - rate * dt);
                    if (_pilotBar <= 0f) { _pilotBlack = true; _pilotBlackT = 0f; }
                }
            }
            else
            {
                float rate = 1f / Mathf.Max(0.01f, cfg.PilotGRecoverSec);
                _pilotBar = Mathf.Min(1f, _pilotBar + rate * dt);
            }
        }

        private static void SpeedLossForDeg(MotionController mc, float lossPerDeg, float deg)
        {
            if (mc == null || deg <= 0f || lossPerDeg <= 0f) return;
            try
            {
                if (_velProp == null) _velProp = AccessTools.Property(typeof(MotionController), "Velocity");
                if (_velProp == null) return;
                object cur = _velProp.GetValue(mc);
                if (cur is float f && f > 0.0001f)
                {
                    float factor = Mathf.Max(0.05f, 1f - lossPerDeg * deg); // 每帧扣 ≤95%，避免单帧归零跳变
                    _velProp.SetValue(mc, f * factor);
                }
            }
            catch { }
        }

        // ---- throttleInput 是 FixedWingFlightPhysics 私有字段，反射写 ----
        private static FieldInfo _throttleField;

        internal static void WriteThrottle(FixedWingFlightPhysics fw, float v)
        {
            if (fw == null) return;
            try
            {
                if (_throttleField == null)
                    _throttleField = AccessTools.Field(typeof(FixedWingFlightPhysics), "throttleInput");
                if (_throttleField != null) _throttleField.SetValue(fw, v);
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 写油门字段异常: " + e); }
        }

        // ============================ 撞地自毁（2026-09-07：停住 + 贴地滑行 双判据） ============================

        /// <summary>到地表/海面的净距（世界压缩单位）：pos.y − SurfaceHeightInUnity（海=0、陆地=地形高）。
        /// 原版也是靠它判"原点 < 表面"才毁（撞穿）。取不到表面则返 null（跳过判据2）。</summary>
        private static float? SurfaceGapUnity(ObjectBase o)
        {
            try
            {
                if (o == null || o.transform == null) return null;
                if (!_surfTried)
                {
                    _surfTried = true;
                    _surfProp = AccessTools.Property(o.GetType(), "SurfaceHeightInUnity");
                    if (_surfProp == null)
                        _surfProp = AccessTools.Property(typeof(ObjectBase), "SurfaceHeightInUnity");
                }
                if (_surfProp != null)
                {
                    object v = _surfProp.GetValue(o, null);
                    if (v is float s) return o.transform.position.y - s;
                }
                return null;
            }
            catch { return null; }
        }

        /// <summary>撞地判据（2026-09-07 用户定稿：**净距低于 CrashImpactFt(10ft) 即自毁**，不看速度/不看持续）。
        /// 原版只在原点陷到表面以下才毁；贴地滑行/回弹顶起不会触发 → mod 补：机头原点 − 表面净距 &lt; 10ft 即为触地。
        /// 取不到表面（SurfaceHeightInUnity 反射失败）时退化为"该动没动"停住判据兜底。
        /// 附加：净距 &lt; 80ft 时 ~1s 一条贴地诊断日志（gap/vy），便于校准。</summary>
        private static bool CrashDetect(ObjectBase obj)
        {
            try
            {
                if (obj == null || obj.transform == null) return false;
                var cfg = DirectFlightConfig.Loaded;
                float dt = Mathf.Max(0.0001f, Time.unscaledDeltaTime);
                Vector3 pos = obj.transform.position;

                float? gap = SurfaceGapUnity(obj);
                if (gap.HasValue)
                {
                    float gapFt = gap.Value * 67.2f * 3.28084f;
                    // 只要低于阈值即自毁（用户：低于 10ft 就毁）
                    if (gapFt < cfg.CrashImpactFt) return true;

                    // 贴地诊断（净距 <80ft 时 ~1s 一条）：校准阈值用
                    if (gapFt < 80f && Time.unscaledTime - _crashDiagT >= 1f)
                    {
                        _crashDiagT = Time.unscaledTime;
                        DirectFlightDebug.Info("DirectFlight: 贴地诊断 gap=" + gapFt.ToString("0") + "ft（未到阈值 "
                            + cfg.CrashImpactFt.ToString("0") + "ft）");
                    }
                    return false;
                }

                // 取不到表面高度：退化为"该动没动"停住判据
                float mps = 0f;
                if (_crashHasLast)
                {
                    float du = (pos - _crashLastPos).magnitude;
                    mps = (du / Mathf.Max(1e-5f, dt)) * 67.2f;
                }
                _crashLastPos = pos;
                _crashHasLast = true;
                if (mps <= Mathf.Max(0.5f, cfg.CrashStopMps)) _stuckTime += dt; else _stuckTime = 0f;
                return _stuckTime >= Mathf.Max(0.05f, cfg.CrashStopSec);
            }
            catch { return false; }
        }

        /// <summary>撞地/撞水特效（2026-09-07 用户）：按表面类型播原版 _hitGroundEffect(撞地) / _hitWaterEffect(撞水面)。
        /// 特效挂独立锚点(不会被自毁删掉)。判定水面=Sea surface≈0（SurfaceHeightInUnity 海面=0、陆地地形高&gt;0）。</summary>
        private static void SpawnCrashSurfaceEffect(ObjectBase o)
        {
            try
            {
                if (o == null || o.transform == null) return;

                bool water;
                float? gap = SurfaceGapUnity(o);
                if (gap.HasValue)
                {
                    float surfU = o.transform.position.y - gap.Value;
                    water = surfU <= 0.01f; // 海面≈0 → 撞水；陆地地形高>0 → 撞地
                }
                else water = o.transform.position.y < 0.1f; // 取不到表面：按接近海面 0 兜底

                if (_crashObpF == null) _crashObpF = AccessTools.Field(typeof(ObjectBase), "_obp");
                if (_crashObpF == null) return;
                object obp = _crashObpF.GetValue(o);
                if (obp == null) return;
                if (_fxGroundF == null) _fxGroundF = AccessTools.Field(obp.GetType(), "_hitGroundEffect");
                if (_fxWaterF == null) _fxWaterF = AccessTools.Field(obp.GetType(), "_hitWaterEffect");
                System.Reflection.FieldInfo f = water ? _fxWaterF : _fxGroundF;
                if (f == null) { DirectFlightDebug.Info("DirectFlight: 撞" + (water ? "水" : "地") + "特效字段缺失"); return; }
                object e = f.GetValue(obp);
                if (!(e is SeaPower.Effect eff) || eff == null)
                {
                    DirectFlightDebug.Info("DirectFlight: 撞" + (water ? "水" : "地") + "特效为空(null)");
                    return;
                }

                var mgr = Singleton<EffectsManager>.Instance;
                if (mgr == null) { DirectFlightDebug.Info("DirectFlight: EffectsManager 不可用"); return; }

                if (_crashFxAnchor != null) { try { UnityEngine.Object.Destroy(_crashFxAnchor); } catch { } }
                _crashFxAnchor = new GameObject("DirectFlightCrashFx");
                _crashFxAnchor.transform.position = o.transform.position;
                _crashFxAnchor.transform.rotation = Quaternion.identity;
                mgr.spawnEffect(new EffectParameters(eff, _crashFxAnchor.transform, true), -1f);
                DirectFlightDebug.Info("DirectFlight: 已播撞" + (water ? "水" : "地") + "特效 (" + (water ? "_hitWaterEffect" : "_hitGroundEffect") + ")");
            }
            catch (Exception ex)
            {
                DirectFlightDebug.Info("DirectFlight: 撞地特效异常: " + ex);
            }
        }

        /// <summary>销毁本机：优先原版 ObjectBase.destroyObject(false,true,TCEvent=5)（与地形撞毁同路径）；
        /// TCEvent 是 SeaPower.TacView 的嵌套枚举，TypeByName 必须用 '+' 拼名（`/` 解析为 null → 之前只退控制没销毁，
        /// 2026-09-07 修复）。调用后校验 IsDestroyed，未生效再回退调用 ObjectBase.SetAircraftOrHelicopterDestroyed()（置毁+火光）。</summary>
        private static void SelfDestroy(ObjectBase o)
        {
            try
            {
                if (o == null) return;
                if (!_tceTried)
                {
                    _tceTried = true;
                    _tceType = AccessTools.TypeByName("SeaPower.TacView+TCEvent"); // 嵌套枚举：'+'
                    if (_tceType == null)
                        _tceType = AccessTools.TypeByName("SeaPower.TacView/TCEvent"); // 兼容旧写法
                }
                if (_tceType == null)
                {
                    DirectFlightDebug.Info("DirectFlight: 找不到 TacView/TCEvent，无法自毁");
                    return;
                }
                if (_destroyMethod == null)
                {
                    // 精确匹配三参 destroyObject(bool,bool,SeaPower.TacView/TCEvent)，避免命中其它重载
                    _destroyMethod = AccessTools.Method(typeof(ObjectBase), "destroyObject",
                        new[] { typeof(bool), typeof(bool), _tceType });
                }
                if (_destroyMethod != null)
                {
                    object ev = System.Enum.ToObject(_tceType, 5); // TCEvent=5（原版地形撞毁同值）
                    _destroyMethod.Invoke(o, new object[] { false, true, ev });
                }
                else
                {
                    DirectFlightDebug.Info("DirectFlight: 找不到三参 destroyObject，尝试备选");
                }

                // 校验是否真的置毁（属性 IsDestroyed）；未生效 → 回退 SetAircraftOrHelicopterDestroyed()
                bool destroyed = false;
                try { destroyed = o.IsDestroyed; } catch { }
                if (!destroyed)
                {
                    try
                    {
                        AccessTools.Method(typeof(ObjectBase), "SetAircraftOrHelicopterDestroyed")
                            ?.Invoke(o, null);
                        DirectFlightDebug.Info("DirectFlight: 回退 SetAircraftOrHelicopterDestroyed() 已调用");
                    }
                    catch (Exception e2)
                    {
                        DirectFlightDebug.Info("DirectFlight: 回退自毁异常: " + e2);
                    }
                }
                DirectFlightDebug.Info("DirectFlight: 自毁完成 " + Describe(o));
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 自毁异常: " + e); }
        }

        // ============================ 本机引擎/加力音量衰减 ============================

        /// <summary>进驾驶：只收集本机"引擎声"（AircraftParameters._engineAudioSource/_exhaustAudioSource）
        /// 与"加力音"（_afterburnerAudioSource，用户 2026-09-06：包括加力）原音量/参数音量，退出恢复。
        /// 其它音源（告警/环境等）不动。驾驶每帧 ×CockpitVolumeLevel（默认 0.5=压到 50%）。</summary>
        private static void CaptureCockpitAudio()
        {
            _duckSources = null;
            _duckOrigVol = null;
            _duckAbSource = null;
            _duckAbVol = 0f;
            if (!DirectFlightConfig.Loaded.CockpitVolumeAttenuate) return;
            try
            {
                var ap = DirectFlightState.Fw != null ? DirectFlightState.Fw._ap as AircraftParameters : null;
                if (ap == null) return;
                var list = new List<AudioSource>(4);
                var vols = new List<float>(4);
                void AddSrc(AudioSource s) { if (s != null) { list.Add(s); vols.Add(s.volume); } }
                AddSrc(ap._engineAudioSource);
                AddSrc(ap._exhaustAudioSource);
                _duckAbSource = ap._afterburnerAudioSource;   // 加力音：游戏每帧按参数音量设回，需绝对压
                _duckAbVol = ap._afterburnerAudioVolume;
                if (list.Count == 0 && _duckAbSource == null) return;
                _duckSources = list.ToArray();
                _duckOrigVol = vols.ToArray();
            }
            catch { _duckSources = null; _duckOrigVol = null; _duckAbSource = null; }
        }

        /// <summary>驾驶每帧（含帧尾 LateUpdate 重申，防游戏按推力/AB 每帧重设音量）：把本机引擎/加力音量压到
        /// CockpitVolumeLevel（引擎=原音量×k；加力音=参数音量×k，因原版 AB 每帧把它设回 _afterburnerAudioVolume）。</summary>
        internal static void ApplyCockpitAudio()
        {
            if (!DirectFlightConfig.Loaded.CockpitVolumeAttenuate) return;
            float k = DirectFlightConfig.Loaded.CockpitVolumeLevel;
            try
            {
                if (_duckSources != null)
                {
                    for (int i = 0; i < _duckSources.Length; i++)
                    {
                        var s = _duckSources[i];
                        if (s != null) s.volume = _duckOrigVol[i] * k;
                    }
                }
                if (_duckAbSource != null) _duckAbSource.volume = _duckAbVol * k;
            }
            catch { }
        }

        /// <summary>退出驾驶：恢复本机引擎/加力音源原音量。</summary>
        private static void RestoreCockpitAudio()
        {
            try
            {
                if (_duckSources != null)
                {
                    for (int i = 0; i < _duckSources.Length; i++)
                    {
                        var s = _duckSources[i];
                        if (s != null) s.volume = _duckOrigVol[i];
                    }
                }
                if (_duckAbSource != null) _duckAbSource.volume = _duckAbVol;
            }
            catch { }
            _duckSources = null;
            _duckOrigVol = null;
            _duckAbSource = null;
            _duckAbVol = 0f;
        }

        private static float AxisKey(KeyCode neg, KeyCode pos)
        {
            bool n = IsKey(neg);
            bool p = IsKey(pos);
            if (n && !p) return -1f;
            if (p && !n) return 1f;
            return 0f;
        }

        private static bool IsKey(KeyCode k)
        {
            return k != KeyCode.None && Input.GetKey(k);
        }

        private static string Describe(ObjectBase o)
        {
            try { return o.DisplayNameShort; }
            catch { return "?"; }
        }

        // FormationFlightPhysics 是 internal 类（IL 显示 private），跨程序集不能编译期引用 → 类型名动态判定。
        private static Type _formationType;
        private static bool IsFormationPhysics(MotionController mc)
        {
            if (mc == null) return false;
            if (_formationType == null) _formationType = AccessTools.TypeByName("SeaPower.FormationFlightPhysics");
            return _formationType != null && _formationType.IsInstanceOfType(mc);
        }

        /// <summary>诊断：打印选中单位实际 CLR 类型 + MotionController 类型 + 可指挥状态（失败分支定位用）。</summary>
        private static string SelInfo(ObjectBase o)
        {
            try
            {
                var ac = o as Aircraft;
                var mc = ac != null ? ac.Motioncontroller : null;
                string name;
                try { name = o.DisplayNameShort + " / " + o.GetType().Name; }
                catch { name = o.GetType().Name; }
                return string.Format(" | sel={0} mc={1} destroyed={2} controllable={3} orders={4}",
                    name,
                    mc != null ? mc.GetType().Name : "(null)",
                    o.IsDestroyed,
                    o.IsControllable,
                    o.AcceptsOrdersFromPlayer);
            }
            catch (Exception e) { return " | selInfoErr=" + e.Message; }
        }

        /// <summary>线性 slew：向目标 t 以"每 upTime 秒走满 1"或"每 downTime 秒回中 1"的速率移动。</summary>
        private struct AxisRamp
        {
            public float Cur;

            public float Tick(float target, float dt, float upTime, float downTime)
            {
                if (Mathf.Abs(target) < 0.001f)
                {
                    // 松开回中：down 速率线性归零
                    Cur = Mathf.MoveTowards(Cur, 0f, dt / downTime);
                    return Cur;
                }
                // 走向非零目标：与当前同向且幅值更大 → 用 up 速率（涨满）；否则（回落/过零反向）用 down 速率
                bool sameSign = Mathf.Sign(target) == Mathf.Sign(Cur) || Mathf.Approximately(Cur, 0f);
                bool up = sameSign && Mathf.Abs(target) >= Mathf.Abs(Cur);
                float rate = up ? dt / upTime : dt / downTime;
                Cur = Mathf.MoveTowards(Cur, target, rate);
                return Cur;
            }

            public void Reset() { Cur = 0f; }
        }
    }
}
