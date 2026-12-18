using System;
using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// IR 空空弹发射前锁定（txt#3，2026-09-06，迭代：绿圈内取最近 / 距离=被动×敌方姿态乘数 / 仅尾后弹限尾锥 /
    /// 预热 WarmingUp=未启用↔未锁定 两向 cfg.IrWarmupSec(0.5s) 过渡）。
    /// 状态：未启用(Idle) →[预热]→ 未锁定/搜索(Searching) → 锁定(Locked)；未锁定 →[关闭]→ 未启用。
    ///   - 未启用：按开火键(Mouse4)/R → 预热 0.5s → 进入搜索（不发射）；R 无动作。
    ///   - 未锁定(搜索)：绿圈(半径=扫描半角)内、且距离 ≤ _seekerPassiveRange×姿态乘数(IrCanAcquire)
    ///     的目标取**最近**的一枚敌方空中单位锁定（绿圈搜索、角度限制就是绿圈本身）。
    ///     绿圈位置：头瞄(HUD 模式≥2)启用=屏中心跟视线；否则固定机头(飞机前方)。
    ///   - 锁定：开火键才发射；锁上的绿圈同尺寸变红、不闪烁、跟目标屏幕位置。
    ///   - R 退档：锁定 → 未锁定(搜索) 直接；未锁定 → 关闭 0.5s → 未启用。
    ///   - 未锁定/锁定待机超过 IrPhaseTimeoutSec(20s) → 回未启用（未锁定经 0.5s 关闭）。
    /// IR 锁与通用锁定目标 DirectFlightState.Locked 是两套独立状态。
    /// </summary>
    internal enum IrPhase { Idle, WarmingUp, Searching, Locked }

    internal static class DirectFlightIr
    {
        private static IrPhase _phase;
        private static ObjectBase _locked;
        private static float _phaseStart = -1f;
        private static bool _warmingToSearch; // WarmingUp 结束后去向：true=进搜索；false=回未启用

        internal static IrPhase Phase { get { return _phase; } }
        internal static ObjectBase Locked { get { return _locked; } }

        /// <summary>WarmingUp 期间显示方向（HUD 状态字用：true=预热中/进搜索，false=关闭中/回未启用）。</summary>
        internal static bool WarmingToSearch { get { return _warmingToSearch; } }

        private static float _lastNoLockDiag = -100f; // 未锁诊断节流

        /// <summary>搜索半角（度）：cfg.IrScanConeDeg>0 用 cfg；否则读弹导引头搜索 FOV（游戏数据）；再无兜底 2.5。</summary>
        internal static float ScanConeNow()
        {
            var cfg = DirectFlightConfig.Loaded;
            float c = cfg.IrScanConeDeg;
            if (c <= 0f)
            {
                c = DirectFlightWeapons.CurrentSeekerSearchFovDeg();
                if (c <= 0f) c = 2.5f;
            }
            return Mathf.Clamp(c, 0.2f, 30f);
        }

        /// <summary>有效搜索半角（度，供锁定判定与画圈共用）：第一人称=ScanConeNow；第三人称(非第一人称)=÷3
        /// （2026-09-07 用户：第三人称 IR 角度改小 3 倍，判定+显示同步）。</summary>
        internal static float EffectiveConeNow()
        {
            float c = ScanConeNow();
            if (!DirectFlightMoreCamera.IsFirstPerson()) c /= 3f;
            return Mathf.Clamp(c, 0.05f, 30f);
        }

        /// <summary>每帧调用（Driver.Update）。</summary>
        internal static void Tick()
        {
            try
            {
                if (!DirectFlightState.IsActive)
                {
                    EnterIdle("退出驾驶");
                    return;
                }
                ObjectBase host = DirectFlightState.Piloted;
                if (host == null || host.transform == null)
                {
                    EnterIdle("宿主失效");
                    return;
                }
                var cfg = DirectFlightConfig.Loaded;

                if (!DirectFlightWeapons.IsCurrentIrAmmo())
                {
                    EnterIdle("切到其它武器");
                    return;
                }

                // R：未启用→预热→未锁定；锁定→未锁定(直接)；未锁定→关闭→未启用；预热中忽略
                if (DirectFlightState.Heli == null && cfg.IrLockKey != KeyCode.None && Input.GetKeyDown(cfg.IrLockKey))
                {
                    if (_phase == IrPhase.Locked)
                        EnterSearch(host, "R：退到搜索");
                    else if (_phase == IrPhase.Searching)
                        StartCooldown("R：退到未启用");   // 未锁定→未启用：0.5s 关闭
                    else if (_phase == IrPhase.Idle)
                        StartWarmup("R：进入搜索");        // 未启用→未锁定：0.5s 预热
                }

                switch (_phase)
                {
                    case IrPhase.Idle:
                        break;
                    case IrPhase.WarmingUp:
                        if (WarmElapsed())
                        {
                            if (_warmingToSearch) EnterSearch(host, "预热完成");
                            else EnterIdle("关闭完成");
                        }
                        break;
                    case IrPhase.Searching:
                        if (TimeoutElapsed(cfg)) { StartCooldown("搜索超时"); break; }
                        TryLockNearest(host);
                        break;
                    case IrPhase.Locked:
                        if (TimeoutElapsed(cfg)) { EnterIdle("锁定待机超时"); break; }
                        if (!StillLockable(host, _locked, cfg))
                        {
                            DirectFlightDebug.Info("DirectFlight: IR 目标失效/超距/丢失，退到搜索");
                            EnterSearch(host, "目标丢失");
                        }
                        break;
                }
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: IR 状态机异常: " + e);
            }
        }

        /// <summary>开火键(Mouse4)（Weapons 发射前调用）：推进状态；返回是否允许发射。</summary>
        internal static bool FireRequest()
        {
            switch (_phase)
            {
                case IrPhase.Idle:
                    StartWarmup("开火键启动搜索"); // 未启用→预热 0.5s→搜索（不发射）
                    DirectFlightDebug.Info("DirectFlight: IR 预热中，0.5s 后开始搜索");
                    return false;
                case IrPhase.WarmingUp:
                    return false; // 预热/关闭中不可发射
                case IrPhase.Searching:
                    DirectFlightDebug.Info("DirectFlight: IR 仍在搜索中，不能发射");
                    _phaseStart = Time.unscaledTime; // 持续按键视为活动，顺延超时
                    return false;
                default: // Locked
                    if (_locked == null || _locked.transform == null || _locked.IsDestroyed)
                    {
                        DirectFlightDebug.Info("DirectFlight: IR 锁目标失效，不能发射");
                        return false;
                    }
                    return true;
            }
        }

        /// <summary>导弹已发射：回未启用（下一发按开火键重新搜索）。</summary>
        internal static void NotifyLaunched()
        {
            EnterIdle("发射完成");
        }

        /// <summary>切换武器时把状态回"未启用"（2026-09-07 用户：V 切换直接复位）。</summary>
        internal static void ResetOnSwitch()
        {
            EnterIdle("切换武器");
        }

        // ============================ 内部 ============================

        private static float WarmupSec()
        {
            float s = DirectFlightConfig.Loaded.IrWarmupSec;
            return s > 0.01f ? s : 0.5f;
        }

        private static bool WarmElapsed()
        {
            return _phaseStart >= 0f && Time.unscaledTime - _phaseStart >= WarmupSec();
        }

        /// <summary>未启用 → 预热 cfg.IrWarmupSec(0.5s) → 未锁定(搜索)。</summary>
        private static void StartWarmup(string why)
        {
            if (_phase == IrPhase.WarmingUp) return;
            DirectFlightDebug.Info("DirectFlight: IR 预热中…(" + why + ")");
            _phase = IrPhase.WarmingUp;
            _warmingToSearch = true;
            _locked = null;
            _phaseStart = Time.unscaledTime;
        }

        /// <summary>未锁定(搜索) → 关闭 0.5s → 未启用。</summary>
        private static void StartCooldown(string why)
        {
            if (_phase == IrPhase.WarmingUp || _phase == IrPhase.Idle) return;
            DirectFlightDebug.Info("DirectFlight: IR 关闭中…(" + why + ")");
            _phase = IrPhase.WarmingUp;
            _warmingToSearch = false;
            _locked = null;
            _phaseStart = Time.unscaledTime;
        }

        private static void EnterSearch(ObjectBase host, string why)
        {
            DirectFlightWeapons.LogCurrentIrAmmoFlags(why); // 打印当前弹识别标志（仅尾后？导引头参数）
            DirectFlightDebug.Info("DirectFlight: IR 搜索中…(" + why + ") 绿圈内最近目标即锁定");
            _phase = IrPhase.Searching;
            _locked = null;
            _phaseStart = Time.unscaledTime;
            if (host != null) TryLockNearest(host); // 立即尝试
        }

        private static void EnterIdle(string why)
        {
            if (_phase == IrPhase.Idle && _locked == null) return;
            if (why != null) DirectFlightDebug.Info("DirectFlight: IR 未启用(" + why + ")");
            _phase = IrPhase.Idle;
            _locked = null;
            _phaseStart = -1f;
        }

        /// <summary>IR 搜索轴（绿圈中心方向，世界单位）：头瞄(HUD 模式≥2)启用=跟视线(相机前向)——第一/第三人称规则一样
        /// （2026-09-07 用户）；否则固定机头(飞机前方)；并受导引头万向节角(gimbal)钳制——相对机头偏移不超 GimbalDeg。</summary>
        internal static Vector3 SearchAxis(ObjectBase host)
        {
            Vector3 nose = host != null && host.transform != null ? host.transform.forward : Vector3.forward;
            Camera cm = DirectFlightHud.MainCam();
            Vector3 axis = (cm != null && DirectFlightState.HudMode >= 2)
                ? cm.transform.forward
                : nose;
            float g = GimbalDeg();
            if (g <= 0.01f) return axis; // 取不到 gimbal：不限（保持视线）
            float ang = Vector3.Angle(axis, nose);
            if (ang <= g) return axis;
            Vector3 cross = Vector3.Cross(nose, axis);
            if (cross.sqrMagnitude < 1e-8f) return nose; // 视线≈±机头：直接回机头
            cross.Normalize();
            return (Quaternion.AngleAxis(g, cross) * nose).normalized; // 绕垂直轴钳到 gimbal 边缘
        }

        /// <summary>导引头万向节角（度）：cfg.IrGimbalDeg>0 覆盖；否则读弹 _seekerGimbalFOV；再无则 0=不限。</summary>
        internal static float GimbalDeg()
        {
            var cfg = DirectFlightConfig.Loaded;
            if (cfg.IrGimbalDeg > 0f) return cfg.IrGimbalDeg;
            return DirectFlightWeapons.CurrentSeekerGimbalDeg();
        }

        /// <summary>IR 锁定目标选择：**雷达锁定 > 头瞄**（2026-09-07 用户）。
        /// 搜索中若有通用雷达锁(DirectFlightState.Locked，循环/头瞄锁定的目标)且为空中 → 优先跟随它尝试 IR 锁定：
        /// 导引头能指到(gimbal)且 IR 可获取(range/姿态) → 直接锁它；暂不可获取 → 等待该目标进入 IR 包线，不误锁其它热源。
        /// 无有效雷达锁 → 回退头瞄绿圈内最近（候选=全对象表，不敌我识别；2026-09-06 用户放开"追尾无雷达点名就锁不上"+"不只敌方"）。</summary>
        private static void TryLockNearest(ObjectBase host)
        {
            try
            {
                float gimbal = GimbalDeg();

                // ---- 雷达锁定优先（跟随雷达锁定目标尝试锁定）----
                ObjectBase rt = DirectFlightState.Locked;
                if (rt != null && rt.transform != null && !ReferenceEquals(rt, host)
                    && !rt.IsDestroyed && IsAirCandidate(rt))
                {
                    bool inGimbal = gimbal <= 0.01f
                                    || Vector3.Angle(rt.transform.position - host.transform.position, host.transform.forward) <= gimbal;
                    if (inGimbal && DirectFlightWeapons.IrCanAcquire(host, rt))
                        SetLocked(rt, "雷达点名");
                    // 雷达目标尚不可获取（出gimbal/超距/姿态不够）：保持等待进入 IR 包线，不误锁他人
                    return;
                }

                Vector3 axis = SearchAxis(host);
                float cone = EffectiveConeNow(); // 锁定判定用视图有效锥角（第三人称 ÷3）

                var om = Singleton<ObjectsManager>.Instance;
                var all = om != null ? om.ListOfAllAIUnits : null;
                if (all == null) return;

                ObjectBase best = null;
                float bestDist = float.MaxValue;
                foreach (ObjectBase c in all)
                {
                    if (c == null || c.transform == null) continue;
                    if (ReferenceEquals(c, host) || c.IsDestroyed) continue;
                    if (!IsAirCandidate(c)) continue; // 任意空中（敌/友/中立皆可；IR 不敌我识别）
                    Vector3 d = c.transform.position - host.transform.position;
                    float dist = d.magnitude;
                    if (dist < 0.5f) continue; // 仅防除零（原 50 单位≈1.8nm 门槛会挡住贴脸追尾，2026-09-06 用户定位）
                    Vector3 dir = d / dist;
                    if (Vector3.Angle(dir, axis) > cone) continue; // 绿圈角度限制
                    if (gimbal > 0.01f && Vector3.Angle(dir, host.transform.forward) > gimbal) continue; // 不超导引头万向节角
                    if (!DirectFlightWeapons.IrCanAcquire(host, c)) continue; // 距离≤被动×敌方姿态乘数；仅尾后弹另限尾锥
                    if (dist < bestDist) { bestDist = dist; best = c; } // 最近
                }
                if (best != null) SetLocked(best, "绿圈最近");
                else DiagNoLock(host, axis, cone, gimbal); // 未锁诊断（节流）
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: IR 搜索异常: " + e);
            }
        }

        /// <summary>搜索中未锁到时的诊断（每 ~2s 一条）：最近空中目标相对搜索轴的 角度/距离/有效锁距/统计，
        /// 用于判断追尾等情形到底卡在 出锥 / 超姿态锁距 / 目标根本不在表。2026-09-06。</summary>
        private static void DiagNoLock(ObjectBase host, Vector3 axis, float cone, float gimbal)
        {
            try
            {
                if (Time.unscaledTime - _lastNoLockDiag < 2f) return;
                _lastNoLockDiag = Time.unscaledTime;

                var om = Singleton<ObjectsManager>.Instance;
                var all = om != null ? om.ListOfAllAIUnits : null;
                if (all == null) { DirectFlightDebug.Info("DirectFlight: IR 未锁诊断: 无对象表"); return; }

                ObjectBase near = null; float nearAng = 1e9f; float nearDist = 0f;
                int nAir = 0, nInCone = 0, nLockable = 0;
                ObjectBase coneFailRange = null; float bestAngFail = 1e9f;
                foreach (ObjectBase c in all)
                {
                    if (c == null || c.transform == null || c.IsDestroyed) continue;
                    if (ReferenceEquals(c, host)) continue;
                    if (!IsAirCandidate(c)) continue;
                    nAir++;
                    Vector3 d = c.transform.position - host.transform.position;
                    float dist = d.magnitude;
                    if (dist < 1f) continue;
                    Vector3 dir = d / dist;
                    float ang = Vector3.Angle(dir, axis);
                    if (ang < nearAng) { nearAng = ang; near = c; nearDist = dist; }
                    if (ang <= cone)
                    {
                        nInCone++;
                        bool inGimbal = gimbal <= 0.01f || Vector3.Angle(dir, host.transform.forward) <= gimbal;
                        if (inGimbal && DirectFlightWeapons.IrCanAcquire(host, c)) nLockable++;
                        else if (ang < bestAngFail) { bestAngFail = ang; coneFailRange = c; }
                    }
                }
                if (near == null)
                {
                    DirectFlightDebug.Info("DirectFlight: IR 未锁诊断: 无空中目标（表内空中 " + nAir + "）");
                    return;
                }
                string msg = "IR 未锁诊断: 最近空中[" + Describe(near) + "] 角 " + nearAng.ToString("0.0")
                    + "°(锥 " + cone.ToString("0.0") + "°) 距 " + DirectFlightGeo.UnityToNm(nearDist).ToString("0.1")
                    + "nm 有效 " + DirectFlightGeo.UnityToNm(DirectFlightWeapons.IrEffectiveRangeUnity(host, near)).ToString("0.1")
                    + "nm " + (nearAng <= cone ? "在锥内" : "出锥")
                    + " | 空中 " + nAir + " 锥内 " + nInCone + " 可锁 " + nLockable;
                if (coneFailRange != null)
                    msg += "（锥内但不可锁例:[" + Describe(coneFailRange) + "] 角 " + bestAngFail.ToString("0.0") + "°）";
                DirectFlightDebug.Info("DirectFlight: " + msg);
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: IR 诊断异常: " + e);
            }
        }

        private static void SetLocked(ObjectBase t, string why = "绿圈最近")
        {
            _phase = IrPhase.Locked;
            _locked = t;
            DirectFlightFocus.ClearPoint(); // 建立飞机侧锁定 → 删除 Focus（2026-12-06 用户）
            _phaseStart = Time.unscaledTime;
            string rangeTxt = "";
            try
            {
                ObjectBase host = DirectFlightState.Piloted;
                float dNm = DirectFlightGeo.UnityToNm((t.transform.position - host.transform.position).magnitude);
                float eNm = DirectFlightGeo.UnityToNm(DirectFlightWeapons.IrEffectiveRangeUnity(host, t));
                rangeTxt = "  距 " + dNm.ToString("0.0") + "nm / 该姿态有效锁距 " + eNm.ToString("0.0") + "nm";
            }
            catch { }
            DirectFlightDebug.Info("DirectFlight: IR 已锁定(" + why + ") " + Describe(t)
                + "  搜索锥 " + EffectiveConeNow().ToString("0.0") + "°" + rangeTxt);
        }

        /// <summary>锁定后仍可锁：目标仍被传感器探测、仍敌空、在锁定距离内，且相对机头不超导引头万向节角(gimbal)。</summary>
        private static bool StillLockable(ObjectBase host, ObjectBase t, DirectFlightConfig cfg)
        {
            // 2026-09-06：不再要求"仍被本机传感器探测/是敌方"（IR 自寻的只认热源，敌我皆可锁）
            if (t == null || host == null || t.transform == null || host.transform == null) return false;
            if (t.IsDestroyed) return false;
            if (!IsAirCandidate(t)) return false;
            if (!DirectFlightWeapons.IrCanAcquire(host, t)) return false; // 超 被动×敌方姿态乘数 / 出仅尾后尾锥：丢锁回搜索
            float g = GimbalDeg();
            if (g > 0.01f)
            {
                Vector3 toT = t.transform.position - host.transform.position;
                if (Vector3.Angle(toT, host.transform.forward) > g) return false; // 目标出 gimbal：丢锁
            }
            return true;
        }

        /// <summary>IR 候选 = 任意空中单位（敌/友/中立），不含敌我判断（2026-09-06 用户：不只敌方，包括所有）。</summary>
        private static bool IsAirCandidate(ObjectBase c)
        {
            try { return c != null && c.isAirTarget(); }
            catch { return false; }
        }

        private static bool TimeoutElapsed(DirectFlightConfig cfg)
        {
            if (cfg.IrPhaseTimeoutSec <= 0f || _phaseStart < 0f) return false;
            return Time.unscaledTime - _phaseStart >= cfg.IrPhaseTimeoutSec;
        }

        private static string Describe(ObjectBase o)
        {
            try { return o.DisplayNameShort; }
            catch { return "?"; }
        }
    }
}
