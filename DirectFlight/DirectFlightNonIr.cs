using System;
using System.Collections.Generic;
using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// 非 IR 制导导弹（雷达/主动/半主动等）发射前锁定（2026-09-07 用户：状态机与 IR 弹一样）。
    /// 状态：未启用(Idle) →[预热]→ 搜索(Searching) → 锁定(Locked)；搜索 →[关闭]→ 未启用。
    ///   - 未启用：按开火键(Mouse4)/R → 预热 0.5s → 进入搜索（不发射）。
    ///   - 搜索：雷达探测目标中取最近的一枚敌方空中单位锁定。
    ///   - 锁定：开火键才发射；发射后回未启用。
    ///   - R 退档：锁定 → 搜索 直接；搜索 → 关闭 0.5s → 未启用。
    ///   - 搜索/锁定待机超过 IrPhaseTimeoutSec(20s) → 回未启用（搜索经 0.5s 关闭）。
    /// 与 IR 弹(DirectFlightIr)唯一区别：锁定目标 = 雷达探测的最近敌方空中单位（IR 弹 = 绿圈内热源，不敌我识别）。
    /// 键位/参数复用 IR 弹的 cfg（IrLockKey / IrPhaseTimeoutSec / IrWarmupSec）。
    /// </summary>
    internal enum NonIrPhase { Idle, WarmingUp, Searching, Locked }

    internal static class DirectFlightNonIr
    {
        private static NonIrPhase _phase;
        private static ObjectBase _locked;
        private static float _phaseStart = -1f;
        private static bool _warmingToSearch; // WarmingUp 结束后去向：true=进搜索；false=回未启用

        internal static NonIrPhase Phase { get { return _phase; } }
        internal static ObjectBase Locked { get { return _locked; } }

        /// <summary>WarmingUp 期间显示方向（true=预热中/进搜索，false=关闭中/回未启用）。</summary>
        internal static bool WarmingToSearch { get { return _warmingToSearch; } }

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

                if (!DirectFlightWeapons.IsCurrentNonIrMissile())
                {
                    EnterIdle("切到其它武器");
                    return;
                }

                // R：两态（2026-09-07 用户）—— 未启用→锁定(尝试取绿框/最近)；锁定→未启用；搜索中 R → 未启用；预热中忽略
                if (DirectFlightState.Heli == null && cfg.IrLockKey != KeyCode.None && Input.GetKeyDown(cfg.IrLockKey))
                {
                    if (_phase == NonIrPhase.Locked)
                        EnterIdle("R：解除锁定");            // 锁定→未启用
                    else if (_phase == NonIrPhase.Searching)
                        EnterIdle("R：取消搜索");            // 搜索→未启用
                    else if (_phase == NonIrPhase.Idle)
                        StartWarmup("R：进入搜索");           // 未启用→搜索(自动锁定)
                }

                switch (_phase)
                {
                    case NonIrPhase.Idle:
                        break;
                    case NonIrPhase.WarmingUp:
                        if (WarmElapsed())
                        {
                            if (_warmingToSearch) EnterSearch(host, "预热完成");
                            else EnterIdle("关闭完成");
                        }
                        break;
                    case NonIrPhase.Searching:
                        if (TimeoutElapsed(cfg)) { StartCooldown("搜索超时"); break; }
                        TryLockNearest(host);
                        break;
                    case NonIrPhase.Locked:
                        if (TimeoutElapsed(cfg)) { EnterIdle("锁定待机超时"); break; }
                        if (!StillLockable(host, _locked))
                        {
                            DirectFlightDebug.Info("DirectFlight: 非IR导弹目标失效，退到搜索");
                            EnterSearch(host, "目标丢失");
                        }
                        break;
                }
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 非IR导弹状态机异常: " + e);
            }
        }

        /// <summary>开火键(Mouse4)（Weapons 发射前调用）：推进状态；返回是否允许发射。</summary>
        internal static bool FireRequest()
        {
            switch (_phase)
            {
                case NonIrPhase.Idle:
                    StartWarmup("开火键启动搜索"); // 未启用→预热 0.5s→搜索（不发射）
                    DirectFlightDebug.Info("DirectFlight: 非IR导弹预热中，0.5s 后开始搜索");
                    return false;
                case NonIrPhase.WarmingUp:
                    return false; // 预热/关闭中不可发射
                case NonIrPhase.Searching:
                    DirectFlightDebug.Info("DirectFlight: 非IR导弹仍在搜索中，不能发射");
                    _phaseStart = Time.unscaledTime; // 持续按键视为活动，顺延超时
                    return false;
                default: // Locked
                    if (_locked == null || _locked.transform == null || _locked.IsDestroyed)
                    {
                        DirectFlightDebug.Info("DirectFlight: 非IR导弹锁目标失效，不能发射");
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

        private static void StartWarmup(string why)
        {
            if (_phase == NonIrPhase.WarmingUp) return;
            DirectFlightDebug.Info("DirectFlight: 非IR导弹预热中…(" + why + ")");
            _phase = NonIrPhase.WarmingUp;
            _warmingToSearch = true;
            _locked = null;
            _phaseStart = Time.unscaledTime;
        }

        private static void StartCooldown(string why)
        {
            if (_phase == NonIrPhase.WarmingUp || _phase == NonIrPhase.Idle) return;
            DirectFlightDebug.Info("DirectFlight: 非IR导弹关闭中…(" + why + ")");
            _phase = NonIrPhase.WarmingUp;
            _warmingToSearch = false;
            _locked = null;
            _phaseStart = Time.unscaledTime;
        }

        private static void EnterSearch(ObjectBase host, string why)
        {
            DirectFlightDebug.Info("DirectFlight: 非IR导弹搜索中…(" + why + ") 雷达探测内最近敌机即锁定");
            _phase = NonIrPhase.Searching;
            _locked = null;
            _phaseStart = Time.unscaledTime;
            if (host != null) TryLockNearest(host); // 立即尝试
        }

        private static void EnterIdle(string why)
        {
            if (_phase == NonIrPhase.Idle && _locked == null) return;
            if (why != null) DirectFlightDebug.Info("DirectFlight: 非IR导弹未启用(" + why + ")");
            _phase = NonIrPhase.Idle;
            _locked = null;
            _phaseStart = -1f;
        }

        /// <summary>搜索：优先锁定"绿框目标"(DirectFlightState.Locked，若为空中)；否则雷达探测目标中取最近敌方空中单位。
        /// 2026-09-07 用户：两态机——按 R/开火从未启用进入锁定应跟当前指定的绿框目标。</summary>
        private static void TryLockNearest(ObjectBase host)
        {
            try
            {
                // 绿框优先：用户 T/头瞄锁定的空中目标
                ObjectBase gb = DirectFlightState.Locked;
                if (gb != null && gb.transform != null && !ReferenceEquals(gb, host)
                    && !gb.IsDestroyed && DirectFlightHud.IsAir(gb) && InRadarView(host, gb))
                {
                    SetLocked(gb); // 优先锁定当前绿框(空中)目标
                    return;
                }
                List<ObjectBase> contacts = DirectFlightHud.GetSensorContacts(host);
                if (contacts == null) return;

                ObjectBase best = null;
                float bestDist = float.MaxValue;
                foreach (ObjectBase c in contacts)
                {
                    if (c == null || c.transform == null) continue;
                    if (ReferenceEquals(c, host) || c.IsDestroyed) continue;
                    if (!DirectFlightHud.IsAir(c)) continue;          // 只锁空中目标
                    if (!DirectFlightHud.IsHostileTo(host, c)) continue; // 只锁敌方
                    if (!InRadarView(host, c)) continue;             // 半主动弹：限载机雷达范围内（2026-09-09 用户）
                    float d = (c.transform.position - host.transform.position).magnitude;
                    if (d < bestDist) { bestDist = d; best = c; }    // 最近
                }
                if (best != null) SetLocked(best);
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 非IR导弹搜索异常: " + e);
            }
        }

        private static void SetLocked(ObjectBase t)
        {
            _phase = NonIrPhase.Locked;
            _locked = t;
            DirectFlightFocus.ClearPoint(); // 建立飞机侧锁定 → 删除 Focus（2026-12-06 用户）
            _phaseStart = Time.unscaledTime;
            DirectFlightDebug.Info("DirectFlight: 非IR导弹已锁定(雷达最近) " + Describe(t));
        }

        /// <summary>半主动雷达弹(SARH)锁定角度门控（2026-09-09 用户）：锁定状态不得超出载机雷达视场角
        /// （SensorSystem._horizontalViewArc/_verticalViewArc，如 -45,45|-45,45）。
        /// 其他弹（主动雷达/IR 等）不受此限；无雷达数据时不限制。</summary>
        private static bool InRadarView(ObjectBase host, ObjectBase t)
        {
            if (DirectFlightPilot.AceOn) return true; // 皇牌空战：关闭雷达角度限制（2026-09-09 用户）
            if (!DirectFlightWeapons.IsCurrentSarhMissile()) return true;
            if (host == null || host.transform == null || t == null || t.transform == null) return false;
            return DirectFlightWeapons.RadarViewContains(host, t.transform.position - host.transform.position);
        }

        /// <summary>锁定后仍可锁：目标未毁、仍敌方空中单位、且（半主动弹）仍在雷达范围内。</summary>
        private static bool StillLockable(ObjectBase host, ObjectBase t)
        {
            if (t == null || host == null || t.transform == null || host.transform == null) return false;
            if (t.IsDestroyed) return false;
            if (!DirectFlightHud.IsAir(t)) return false;
            if (!DirectFlightHud.IsHostileTo(host, t)) return false;
            if (!InRadarView(host, t)) return false;
            return true;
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
