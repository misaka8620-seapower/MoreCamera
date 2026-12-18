using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// 驾驶开火 + 弹道计算机（2026-09-06，参考 3PAC WeaponFireControl 与记忆 #22 PacCiwsAssist，自写）。
    /// 进驾驶后枚举宿主 _obp._weaponSystems（同 3PAC）：
    ///   - WeaponSystemGun / WeaponSystemCIWS：每系统一项（飞机机炮在原版就是 CIWS）。
    ///       Gun：弹 = 真实 Projectile 沿 WeaponSystemGun._solutionVector 飞行 → 每帧写弹道方向再 fire()；
    ///       CIWS：命中靠原版自动接战概率 roll → 按下 StartFire()、把锁定目标注入 _currentClosestTarget + _autoEngageTask，
    ///             松开 StopFire() 并清注入（照记忆 #22，光 StartFire 只冒烟不结算）。
    ///   - WeaponSystemHardpoint / WeaponSystemLauncher：按“弹药类型”每项（按下沿经 WeaponBase.Container_Launch 单发一发）。
    ///       Launcher（飞机导弹发射箱，如 F-22 侧弹舱 usn_aim-9m）= 物理装弹在各 WeaponContainer._weapons
    ///       （原版容器结构；3PAC 用 FindReadyContainer 找待发容器，本 mod 自写 LoadedWeaponsOf 读同源）。
    /// 弹道计算机（txt#5）：有锁定目标时用原版 Utils.CalculateInterceptPosition（炮口、弹丸初速、目标位/速）解提前点，
    /// 炮口/解算指向提前点；无锁定则沿机头正前方 3km 目标点直射。
    /// 键：cfg FireKey=Mouse4（开火）、WeaponCycleKey=V（切当前武器，照 3PAC Cycle）。
    /// </summary>
    internal static class DirectFlightWeapons
    {
        private struct Sel
        {
            public WeaponSystem System; // Gun/CIWS、Hardpoint 或 Launcher
            public bool Hardpoint;      // true=按弹药文件（挂架或导弹发射箱内物理装弹）
            public string AmmoFile;     // 挂架：目标弹药文件名
            public string Name;         // 日志/显示名
            public bool Aam;            // 是否对空导弹（AAM）——决定弹舱开关时机（2026-12-05 用户）
        }

        // ---- 弹舱/发射箱开关状态机（2026-12-05 用户定稿）----
        // 根因（IL 实证）：原版**只有 AI 交战流程**才会调 openSystem()——
        //   WeaponSystemHardpoint.OnUpdate → if (_executingEngageTask) → CheckMaxRange() → 进射程就 openSystem()，
        //   再由 updateAnimations() 推进 Open_Main_Bay/Close_Main_Bay 这类 ObjectCodeAnimation（F-22 内置弹舱就是它）。
        // 本 mod 直接 Container_Launch 发射、并且清空了 AI 目标/接管了操纵，整条交战流程不跑 → 舱门永远不开。
        //
        // 规则（用户 2026-12-05 定稿）：
        //   · 每个 WS 记录自己的开关状态，状态切换时播对应动画；**开舱动画播完之前不发射**。
        //   · AAM：有开火指令 → 开舱 → 动画完 → 发射 → 待机 3s（期间同一 WS 再开火则重新计时）→ 关舱。
        //   · 非 AAM：切换到该武器 → 开舱；再切换到别的 WS 时关舱（切到同一 WS 的其它弹保持开）。
        private enum BayPhase { Closed, Opening, Open, Closing }

        private sealed class BayState
        {
            public WeaponSystem Sys;
            public bool AamMode;                 // true=AAM 开火驱动（3s 自动关）；false=选中驱动（切走关）
            public float LastFireAt = float.NegativeInfinity;
            public bool WantOpen;                // 关舱动画播完后要重开
            public bool WantClose;               // 开舱动画播完后要关
            public bool Pending;                 // 等待开舱动画完成后再发射
            public Action PendingLaunch;
            public WeaponContainer PendingContainer;
            public string PendingAmmoFile;
            public ObjectBase PendingHost;
            public BayPhase LoggedPhase;
            public bool WasLocked;               // AAM：上一帧是否处于锁定（锁定上升沿开舱）
            public float LockLostAt;             // AAM：丢锁时刻（1s 后关舱）
            public float EmptyAt;                // WS 打空时刻（1s 后关舱）
        }

        private static readonly Dictionary<WeaponSystem, BayState> _bays = new Dictionary<WeaponSystem, BayState>();
        private static WeaponSystem _lastSelSys;
        private static ObjectBase _bayHost;
        internal const float BayAamIdleCloseSec = 3f; // AAM 发射后待机多久关舱（用户定稿 3s）

        private static BayPhase PhaseOf(WeaponSystem sys)
        {
            if (sys == null) return BayPhase.Closed;
            switch (sys._systemState)
            {
                case WeaponSystem.SystemState.OpeningSystem: return BayPhase.Opening;
                case WeaponSystem.SystemState.ClosingSystem: return BayPhase.Closing;
                case WeaponSystem.SystemState.SystemOpen: return BayPhase.Open;
                default: return BayPhase.Closed;
            }
        }

        private static BayState BayOf(WeaponSystem sys)
        {
            if (sys == null) return null;
            if (!_bays.TryGetValue(sys, out BayState st))
            {
                st = new BayState { Sys = sys, LoggedPhase = PhaseOf(sys) };
                _bays[sys] = st;
            }
            return st;
        }

        /// <summary>该物理弹是否 AAM（对空导弹）——AAM 走"开火才开舱 + 3s 待机关舱"，其它武器走"选中开舱"。</summary>
        private static bool IsAamWeapon(WeaponBase w, AmmunitionParameters ap)
        {
            try
            {
                if (w == null || ap == null || w is Bomb) return false;
                if (ap._type != Ammunition.Type.Missile) return false;
                // 只按主目标类型判 AAM。AGM-114B 这类主 ASuW、副 AAW 的激光对地弹
                // 不能算 AAM，否则会被“AAM 除外”规则踢出 Focus 分支，变成必须绿框。
                return ap._targetType == Ammunition.Target.AAW;
            }
            catch { return false; }
        }

        /// <summary>直升机 Focus 发射：该弹是否制导武器（含指令线/IR/TV/激光/雷达）。
        /// 无制导炸弹/火箭仍走飞机侧 CCIP/弹道逻辑；AAM 由调用方排除（一直走飞机）。</summary>
        private static bool IsFocusGuided(AmmunitionParameters ap, bool isBomb, bool isRocket)
        {
            if (ap == null || isRocket) return false;
            try
            {
                if (ap._guidanceType != AmmunitionParameters.GuidanceType.None) return true;
                var mc = ap._midCourseCorrection;
                if (mc != null && (mc.IsWireGuided || mc.IsRadioCommand)) return true;
            }
            catch { }
            return false;
        }

        /// <summary>该 WS 是否是有实际装弹的挂架/发射箱（机炮/CIWS 不算，避免空弹规则把它们也关了）。</summary>
        private static bool HasWeaponStore(WeaponSystem sys)
        {
            return sys is WeaponSystemHardpoint || sys is WeaponSystemLauncher;
        }

        /// <summary>有弹（或不是挂架/发射箱）。用于防止“WS 空了还被选中驱动反复开舱”。</summary>
        private static bool HasLoadedWeapons(WeaponSystem sys)
        {
            return !HasWeaponStore(sys) || CountLoaded(sys) > 0;
        }

        /// <summary>当前选中的 AAM 是否已锁定：只看导弹自己的锁定状态机
        /// （IR = IrPhase.Locked；非 IR = NonIrPhase.Locked），**不把通用绿框当作 AAM 锁定**。</summary>
        private static bool AamLocked(Sel sel)
        {
            try
            {
                if (!sel.Hardpoint || !sel.Aam) return false;
                AmmunitionParameters ap = CurrentSelAmmo();
                if (ap == null) return false;
                if (IsAirToAirIrAmmo(ap))
                    return DirectFlightIr.Phase == IrPhase.Locked;
                return DirectFlightNonIr.Phase == NonIrPhase.Locked;
            }
            catch { return false; }
        }

        /// <summary>系统级舱门 + 本次要用的容器舱门是否都已完全打开（无动画的视为立即打开）。</summary>
        private static bool BayReady(WeaponSystem sys, WeaponContainer c)
        {
            if (sys == null) return true;
            if (sys._openSystemAnimation != null
                && sys._systemState != WeaponSystem.SystemState.SystemOpen) return false;
            if (c != null)
            {
                if (c._playOpenAnimation || c._playCloseAnimation) return false;
                if (!c._areHatchesOpen) return false;
            }
            return true;
        }

        /// <summary>请求开舱。关舱动画正在播时记下 WantOpen，等它播完再由 Tick 重开。</summary>
        private static void RequestOpenBay(WeaponSystem sys, bool aamMode)
        {
            if (sys == null) return;
            BayState st = BayOf(sys);
            st.AamMode = aamMode;
            st.WantClose = false;
            if (PhaseOf(sys) == BayPhase.Closing)
            {
                st.WantOpen = true;
                return;
            }
            st.WantOpen = false;
            OpenBay(sys);
        }

        /// <summary>请求关舱。开舱动画正在播时记下 WantClose，等它播完再关。</summary>
        private static void RequestCloseBay(WeaponSystem sys)
        {
            if (sys == null) return;
            BayState st = BayOf(sys);
            st.WantOpen = false;
            st.WantClose = false;
            if (st.Pending)
            {
                st.Pending = false;
                st.PendingLaunch = null;
                st.PendingContainer = null;
                st.PendingAmmoFile = null;
                st.PendingHost = null;
                DirectFlightDebug.Info("DirectFlight: 弹舱关闭，取消未发射的待发弹");
            }
            if (PhaseOf(sys) == BayPhase.Opening)
            {
                st.WantClose = true;
                return;
            }
            CloseBay(sys, 0f);
        }

        private static void CloseAllBays()
        {
            _lastSelSys = null;
            if (_bays.Count == 0) return;
            var list = new List<BayState>(_bays.Values);
            _bays.Clear();
            foreach (BayState st in list)
            {
                try { CloseBay(st.Sys, 0f); } catch { }
            }
        }

        private static bool HasPendingForAmmo(string ammoFile)
        {
            if (string.IsNullOrEmpty(ammoFile)) return false;
            foreach (BayState st in _bays.Values)
                if (st.Pending && st.PendingAmmoFile == ammoFile) return true;
            return false;
        }

        private static bool HasPendingForSys(WeaponSystem sys)
        {
            return sys != null && _bays.TryGetValue(sys, out BayState st) && st.Pending;
        }

        private static void QueuePendingLaunch(WeaponSystem sys, WeaponContainer c, string ammoFile,
                                               ObjectBase host, Action launch)
        {
            if (sys == null || launch == null) return;
            BayState st = BayOf(sys);
            if (st.Pending) return;
            st.Pending = true;
            st.PendingLaunch = launch;
            st.PendingContainer = c;
            st.PendingAmmoFile = ammoFile;
            st.PendingHost = host;
        }

        /// <summary>每帧推进所有 WS 的开关状态：选中驱动的开关、AAM 待机关舱、等待动画完成后发射。</summary>
        private static void TickBayStates(ObjectBase host)
        {
            if (!ReferenceEquals(_bayHost, host))
            {
                CloseAllBays();
                _bayHost = host;
            }

            WeaponSystem selSys = null;
            bool selIsAam = false;
            Sel curSel = default(Sel);
            if (_sels.Count > 0)
            {
                Sel sel = _sels[Mathf.Clamp(_idx, 0, _sels.Count - 1)];
                curSel = sel;
                selSys = sel.System;
                selIsAam = sel.Hardpoint && sel.Aam;
                // 合并弹药可能跨多个 WS（如 F-22 左右侧弹舱同装 AIM-9M）：非 AAM 的开关以
                // “下一发实际从哪个 WS 打出去”为准，打完一侧自动切到另一侧继续开舱。
                if (sel.Hardpoint && !selIsAam && !string.IsNullOrEmpty(sel.AmmoFile))
                {
                    FirstLoadedForFile(sel.AmmoFile, out WeaponSystem owner, out _);
                    if (owner != null) selSys = owner;
                }
            }

            if (!ReferenceEquals(selSys, _lastSelSys))
            {
                // 非 AAM 由“选中”驱动：切到别的 WS 就关掉上一个（同一 WS 的其它弹保持开）。
                // AAM 若已因锁定开舱但还没发射，切走也关掉；发射后的 3s 待机不在此处打断。
                if (_lastSelSys != null && _bays.TryGetValue(_lastSelSys, out BayState old))
                {
                    if (!old.AamMode || old.LastFireAt <= 0f) RequestCloseBay(_lastSelSys);
                    old.WasLocked = false;
                }
                _lastSelSys = selSys;
                if (selSys != null && !selIsAam && HasLoadedWeapons(selSys)) RequestOpenBay(selSys, false);
            }
            else if (selSys != null && !selIsAam)
            {
                BayState st = BayOf(selSys);
                st.AamMode = false; // 非 AAM 选中 = 选中驱动，不自动关
                if (HasLoadedWeapons(selSys)) RequestOpenBay(selSys, false); // 空 WS 等 1s 关舱，不要反复开
            }

            // AAM：锁定就提前开舱（2026-12-05 用户）。开火时动画已跑完 → 直接发射。
            if (selSys != null && selIsAam)
            {
                BayState st = BayOf(selSys);
                bool locked = AamLocked(curSel);
                float now = Time.unscaledTime;
                if (locked)
                {
                    // 只在“新锁定上升沿”且不在发射后待机时开舱；3s 待机关舱后保持锁定不自动重开
                    if (!st.WasLocked && st.LastFireAt <= 0f && HasLoadedWeapons(selSys))
                        RequestOpenBay(selSys, true);
                    st.WasLocked = true;
                    st.LockLostAt = 0f;
                }
                else
                {
                    if (st.WasLocked)
                    {
                        st.WasLocked = false;
                        st.LockLostAt = now;
                    }
                    // 因锁定开舱但还没发射：丢锁 1s 后关舱（发射后的 3s 待机由下方 AAM 计时处理）
                    if (st.AamMode && st.LastFireAt <= 0f && st.LockLostAt > 0f
                        && now - st.LockLostAt >= 1f)
                    {
                        st.LockLostAt = 0f;
                        RequestCloseBay(selSys);
                    }
                }
            }

            if (_bays.Count == 0) return;
            var keys = new List<WeaponSystem>(_bays.Keys);
            foreach (WeaponSystem key in keys)
            {
                if (!_bays.TryGetValue(key, out BayState st)) continue;
                WeaponSystem sys = st.Sys;
                if (sys == null)
                {
                    _bays.Remove(key);
                    continue;
                }
                BayPhase ph = PhaseOf(sys);
                float now = Time.unscaledTime;

                // WS 打空：等待 1s 后关舱（只对挂架/发射箱，机炮/CIWS 不算）。
                // 选中驱动/锁定驱动都已用 HasLoadedWeapons 挡住，不会空 WS 反复重开。
                if (HasWeaponStore(sys) && CountLoaded(sys) <= 0)
                {
                    if (ph == BayPhase.Open || ph == BayPhase.Opening)
                    {
                        if (st.EmptyAt <= 0f) st.EmptyAt = now;
                        else if (now - st.EmptyAt >= 1f)
                        {
                            st.EmptyAt = 0f;
                            DirectFlightDebug.Info("DirectFlight: 弹舱 " + SystemName(sys) + " 空弹 1s → 关舱");
                            RequestCloseBay(sys);
                            ph = PhaseOf(sys);
                        }
                    }
                    else st.EmptyAt = 0f;
                }
                else st.EmptyAt = 0f;

                if (st.WantOpen && ph != BayPhase.Opening && ph != BayPhase.Closing)
                {
                    st.WantOpen = false;
                    OpenBay(sys);
                    ph = PhaseOf(sys);
                }
                if (st.WantClose && ph == BayPhase.Open)
                {
                    st.WantClose = false;
                    CloseBay(sys, 0f);
                }

                if (st.Pending)
                {
                    if (st.PendingHost != null && !ReferenceEquals(st.PendingHost, host))
                    {
                        st.Pending = false;
                        st.PendingLaunch = null;
                        st.PendingContainer = null;
                        st.PendingAmmoFile = null;
                        st.PendingHost = null;
                    }
                    else if (BayReady(sys, st.PendingContainer))
                    {
                        Action act = st.PendingLaunch;
                        st.Pending = false;
                        st.PendingLaunch = null;
                        st.PendingContainer = null;
                        st.PendingAmmoFile = null;
                        st.PendingHost = null;
                        try { act?.Invoke(); }
                        catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 待发弹发射异常: " + e.Message); }
                        ph = PhaseOf(sys);
                    }
                    else
                    {
                        OpenBay(sys); // 仍在开舱 / 刚巧在关舱：持续重试，直到舱门完全打开
                    }
                }

                // AAM：最后一次发射后待机 3s 再关舱；期间同 WS 再开火会刷新 LastFireAt
                if (st.AamMode && ph == BayPhase.Open && st.LastFireAt > 0f
                    && Time.unscaledTime - st.LastFireAt >= BayAamIdleCloseSec)
                {
                    st.LastFireAt = float.NegativeInfinity; // 只请求一次
                    DirectFlightDebug.Info("DirectFlight: AAM 待机 " + BayAamIdleCloseSec.ToString("0") + "s → 关舱");
                    RequestCloseBay(sys);
                    ph = PhaseOf(sys);
                }

                if (ph != st.LoggedPhase)
                {
                    st.LoggedPhase = ph;
                    DirectFlightDebug.Info("DirectFlight: 弹舱 " + SystemName(sys) + " = " + ph);
                }
            }
        }

        /// <summary>让某武器系统播放"开舱/展开"动画（无动画的系统即时置为已开，无副作用）。
        /// Launcher（侧弹仓这类容器）另外还要逐容器开舱门：openHatches 才是舱门动画，openSystem 只是系统级展开。</summary>
        internal static void OpenBay(WeaponSystem sys)
        {
            try
            {
                if (sys == null) return;
                // 注意：openSystem 在 Hardpoint/Launcher 里是 new 隐藏基类版本，必须按具体类型调
                if (sys is WeaponSystemHardpoint hp) hp.openSystem();
                else if (sys is WeaponSystemLauncher lc)
                {
                    lc.openSystem();
                    if (lc._containers != null)
                        for (int i = 0; i < lc._containers.Count; i++) lc.openHatches(i);
                }
                else sys.openSystem();
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 开舱动画异常: " + e.Message); }
        }

        /// <summary>播放"关舱/收起"动画（delay 秒后开始）。</summary>
        internal static void CloseBay(WeaponSystem sys, float delay = 1f)
        {
            try
            {
                if (sys == null) return;
                if (sys is WeaponSystemHardpoint hp) hp.closeSystem(delay);
                else if (sys is WeaponSystemLauncher lc)
                {
                    lc.closeSystem(delay);
                    if (lc._containers != null)
                        for (int i = 0; i < lc._containers.Count; i++) lc.closeHatches(i, delay);
                }
                else sys.closeSystem(delay);
            }
            catch { }
        }

        private static readonly List<Sel> _sels = new List<Sel>();
        private static readonly List<WeaponSystem> _ammoOwners = new List<WeaponSystem>(); // 装弹来源系统（Hardpoint+Launcher），供同弹药合并后跨系统找弹
        private static int _idx;
        private static ObjectBase _host;
        private static bool _loggedNone;
        // ---- CCIP 显示落点平滑（2026-09-08 用户：防止速度/姿态/地形采样收敛轮次变化使十字抖动） ----
        private static Vector3 _ccipSm;
        private static float _ccipSmTime; // 平滑后预计落弹时间（秒）
        private static float _ccipSmT = float.NegativeInfinity;
        private const float CcipSmoothRate = 8f; // 收敛带宽 /s（同弹道环 8/s 量级）

        // ---- 当前激活的 CIWS（松开开火/退出时需停火清注入） ----
        private static WeaponSystemCIWS _activeCiws;
        private static float _nextSecDiag;   // [副武器诊断] 节流
        private static float _nextCiwsFireLog; // CIWS 开火日志节流
        private static float _nextTraceDiag;   // [曳光诊断] 节流

        // ---- 反射字段缓存 ----
        private static FieldInfo _obpField;
        private static FieldInfo _weaponSystemsField;
        private static FieldInfo _apField;            // Ammunition 上的 AmmunitionParameters 字段（CurrentAmmo 用）
        private static FieldInfo _weaponApField;      // WeaponBase._ap（挂架实弹读取用，必须和上面分开缓存）
        private static FieldInfo _movePlatformField;   // _moveOfLaunchPlatform
        private static FieldInfo _ammoForEngageField;  // WeaponSystem._ammoForEngage（读弹初速用）
        private static FieldInfo _ciwsField;           // WeaponSystemCIWS._ciws
        private static FieldInfo _gunObjField;         // WeaponAttacher(CIWS)._gunObject
        private static FieldInfo _closestField;        // WeaponSystemCIWS._currentClosestTarget（须一直置 null → 原版交战链休眠）
        private static FieldInfo _autoEngageField;     // WeaponSystemCIWS._autoEngageTask（同上，置 false）
        private static FieldInfo _burstField;          // WeaponSystemCIWS._burstTarget（新版弹道结算"打谁"）
        private static FieldInfo _trackedField;        // WeaponSystemCIWS._trackedTarget（决定 _initialTrackAge 解算成熟度）
        private static FieldInfo _trackStartField;     // WeaponSystemCIWS._trackStartTime
        private static FieldInfo _cycleRoundsField;    // WeaponSystemCIWS._cycleRoundsFired（压制新版 volley 强制冷却）
        private static FieldInfo _sigmaFcsField;       // WeaponSystemCIWS._sigmaFcsMissileMrad（仅诊断）
        private static FieldInfo _sigmaAirField;       // WeaponSystemCIWS._sigmaFcsAircraftMrad（仅诊断）
        private static FieldInfo _ammoEngageField;     // WeaponSystemCIWS._ammoForEngage（仅诊断）
        private static FieldInfo _maxRangeSqField;     // WeaponSystemCIWS._maxRangeSq（仅诊断）

        // ---- 直升机实体弹丸：引信立即解锁 + 原版曳光“空爆”静音 ----
        private static FieldInfo _projAimReachedF;       // Projectile._aimPositionReached
        private static FieldInfo _projAimReachedTimeF;   // Projectile._aimPositionReachedTime
        private static FieldInfo _projVelAtAimF;         // Projectile._velocityAtAimPosition
        private static FieldInfo _projPathVelF;          // Projectile._pathVelocity
        private static FieldInfo _projCreateBlastF;      // Projectile._createBlastzone
        private static FieldInfo _ciwsTracerListF;       // CIWS._tracerPositions
        private static FieldInfo _ciwsSubProbF;          // CIWS._tracerSubEmitterProb
        private static FieldInfo _ciwsLastActiveF;       // CIWS._lastActiveFireTime（续声音）
        private static readonly HashSet<CIWS> _ciwsPuffsQuiet = new HashSet<CIWS>();
        // 炮口特效：每轮连射只 startFire 一次（否则每发都重播 burst，看起来像炮口连续爆炸）
        private static readonly HashSet<CIWS> _ciwsMuzzleOn = new HashSet<CIWS>();
        private static readonly Dictionary<CIWS, ParticleSystem[]> _ciwsMuzzlePs = new Dictionary<CIWS, ParticleSystem[]>();
        private static readonly Dictionary<CIWS, float> _ciwsMuzzleNext = new Dictionary<CIWS, float>();
        // 原版 CIWS 路径（飞机机炮）：单发 burst 特效按射速重播；循环特效只启动一次
        private static readonly HashSet<CIWS> _ciwsVanillaMuzzleOn = new HashSet<CIWS>();
        private static readonly Collider[] _selfOverlapBuf = new Collider[16];
        private static readonly HashSet<int> _shellCollidersOff = new HashSet<int>(); // 已关碰撞体的弹丸实例
        private static FieldInfo _vwpField;            // WeaponSystem._vwp
        private static FieldInfo _systemNameField;     // WeaponParameters._systemName
        // ---- 激光制导自动照射（2026-09-07 桥接原版激光逻辑） ----
        private static FieldInfo _laserSensorF;        // obp._sensorSystems
        private static System.Reflection.MethodInfo _canLaserHitM; // SensorSystemLaserDesignator.CanLaserHitTarget
        private static System.Reflection.MethodInfo _tryAddTargetM; // SensorSystemLaserDesignator.TryToAddTarget（登记"激光正照射的目标"）
        private static ObjectBase _laserPaintTarget;
        private static float _laserPaintT = -99f;
        // ---- 弹药对空/对海分类（ammo._targetType：UNKNOWN0/AAW1/ASuW2/ASW3） ----
        private static FieldInfo _ammoTargetTypeF;
        private static bool _surfArmed; // 对海制导弹"启用"状态（R 切换）：启用后才可开火锁定绿框面目标（2026-09-07 用户）
        private static bool _surfLocked; // 对海制导弹已"锁定"当前目标（开火第一下进入；再按开火才发射）
        private static float _surfLockT = float.NegativeInfinity; // 对地锁定请求时刻——0.5s 锁定延迟内白框闪烁（2026-09-08 用户）
        internal const float SurfLockDelaySec = 0.5f;              // 对地锁定延迟（请求→真正可发射）
        // ---- 空射火箭连射（2026-09-08 用户：按住开火连发；火箭不进锁定状态机，走火箭弹道计算机） ----
        private static float _rocketNext = float.NegativeInfinity;
        internal const float RocketSalvoInterval = 0.1f; // 火箭连发间隔（秒）
        // ---- CCRP 炸弹连续计算投放（2026-09-08 用户：G 启用；绿柱标记目标方向；落点重合目标即自动投，切弹/切目标/投弹后关闭） ----
        internal static bool CcrpActive;
        private static ObjectBase _ccrpTgt;
        private const float CcrpDropTolUnity = 0.35f; // 投放水平容差（≈23m）
        // 漏斗（HUD 大小圈：投弹前 15s 小圈自下而上接近大圈，重合=投弹时机，2026-09-08 用户）
        internal static float CcrpTTs = float.PositiveInfinity; // 距投弹剩余秒（<15 显示漏斗）
        private static float _ccrpPrevD, _ccrpV = 1.5f, _ccrpPrevT = -1f;
        // ---- 皇牌空战 15s 装填（2026-09-08 用户：每发弹药打出即计时，15s 后在原 hardpoint 站补回一发）----
        private struct AceReload
        {
            public float fire;
            public WeaponSystemHardpoint hp;
            public string file;
            public GameObject parent;
            public Vector3 localPos;
            public Vector3 localEul;
            public ObjectBase host;
        }
        private static readonly List<AceReload> _aceReloads = new List<AceReload>();

        // 发射箱/侧弹仓容器的 15s 补弹（2026-09-10 用户）：容器有自己的挂位与初始弹种，
        // 补弹走原版 `WeaponContainer.LoadAmmo(n)`（它会用 _initialAmmunition 找空位补，并同步弹药计数）。
        private struct AceContainerReload
        {
            public float fire;
            public WeaponContainer container;
            public ObjectBase host;
        }
        private static readonly List<AceContainerReload> _aceContainerReloads = new List<AceContainerReload>();
        private static MethodInfo _aceCreateM;
        // 皇牌空战 命中/威胁提示：击毁(brief)与来袭导弹
        private static readonly List<(ObjectBase target, float t)> _aceKillWatch = new List<(ObjectBase, float)>();
        private static float _aceKillShowT = -99f;
        private const float AceKillCueSec = 2f;

        internal static bool AceKillCueActive
        {
            get
            {
                if (!DirectFlightConfig.Loaded.AceMode) return false;
                return Time.unscaledTime - _aceKillShowT < AceKillCueSec;
            }
        }
        // 机炮"空弹才重装"（2026-09-08 用户：皇牌空战，机炮打空 15s 后弹药库回满）
        private struct AceGunReload
        {
            public float fire;
            public WeaponSystem sys;
            public string file;
            public int refill;
        }
        private static readonly List<AceGunReload> _aceGunReloads = new List<AceGunReload>();
        private static readonly Dictionary<(WeaponSystem, string), int> _gunFull = new Dictionary<(WeaponSystem, string), int>();

        // ---- 锁定目标速度估计缓存（逐帧差分平滑） ----
        private static ObjectBase _velObj;
        private static Vector3 _velLast;
        private static float _velT = -1f;
        private static Vector3 _velOut;

        private static bool IsKey(KeyCode k) { return k != KeyCode.None && Input.GetKey(k); }

        // ---- CCIP 炸弹投放参数（照 3PAC WeaponFireControl TryPredictFreefall） ----
        private const float BombDropRatio = 0.1458332f;    // 炸弹自由落体预测参数（3PAC 同值）
        private const float EjectKtToUnity = 0.0076554087f; // _ejectVelocity 单位换算系数（3PAC 同值）

        /// <summary>每帧调用（Driver.Update，驾驶中）：开火键按住/松开处理。</summary>
        internal static void UpdateFire()
        {
            try
            {
                if (!DirectFlightState.IsActive)
                {
                    StopActiveCiws();
                    CloseAllBays(); // 退驾驶：把开着的弹舱收回去
                    _loggedNone = false;
                    return;
                }
                if (DirectFlightMissileView.ViewActive) { StopActiveCiws(); return; }
                ObjectBase host = DirectFlightState.Piloted;
                if (host == null || host.transform == null) return;
                TickAceKills();   // 皇牌空战：命中/击毁提示追踪
                TickAceReloads(); // 皇牌空战 15s 装填计时（2026-09-08 用户）
                EnsureSelections(host);
                TickBayStates(host); // 弹舱开关状态机：动画播完才发射 / AAM 3s 待机关舱（2026-12-05 用户）
                if (DirectFlightPilot.IsBlackedOut) // 黑视期间无法发射武器（2026-09-07 用户）
                {
                    StopActiveCiws();
                    return;
                }

                if (_sels.Count == 0)
                {
                    if (!_loggedNone)
                    {
                        _loggedNone = true;
                        DirectFlightDebug.Info("DirectFlight: 本机无可用机炮/机炮类/挂架武器");
                    }
                    StopActiveCiws();
                    return;
                }
                _idx = Mathf.Clamp(_idx, 0, _sels.Count - 1);
                Sel sel = _sels[_idx];
                WeaponSystem sys = sel.System;
                if (sys == null) { StopActiveCiws(); CloseAllBays(); return; }
                bool heliFire = DirectFlightState.Heli != null;

                // 对海/对地制导弹：每帧校验"锁定状态(白框)"目标是否仍在机头 ±SurfLockConeDeg 内，出了就解除（2026-09-09 用户）
                if (sel.Hardpoint && IsCurrentAntiSurfaceGuided())
                    EnforceNoseCone();

                // 激光制导武器：每帧让主机激光持续照射锁定目标（原版激光制导搭桥，2026-09-07）；
                // 无 Loft 的激光制导导弹按指令线处理，不用激光照射。
                if (sel.Hardpoint && IsCurrentLaserGuided() && !IsCurrentLaserNoLoftMissile())
                    AutoPaintLaser(host);

                // 对海/对地制导弹(AGM)：两态（2026-09-07 用户）——R：未启用→锁定(当前绿框面目标) / 锁定→未启用；
                // 开火：未启用→锁定（在 FireHardpoint 处理），锁定→发射。
                if (sel.Hardpoint && IsCurrentAntiSurfaceGuided() && !heliFire) // 直升机 R 是开火键，不再做 R 锁定切换
                {
                    if (DirectFlightConfig.Loaded.IrLockKey != KeyCode.None
                        && Input.GetKeyDown(DirectFlightConfig.Loaded.IrLockKey))
                    {
                        ObjectBase lg = DirectFlightState.Locked;
                        bool boxTarget = lg != null && lg.transform != null && !lg.IsDestroyed
                                       && !DirectFlightHud.IsAir(lg);
                        bool validBox = boxTarget && NoseConeAllows(lg); // 锁定状态(白框)限机头 ±SurfLockConeDeg（2026-09-09 用户）
                        if (_surfLocked)
                        {
                            _surfLocked = false;
                            DirectFlightDebug.Info("DirectFlight: 对海制导弹 未启用（R 解除锁定）");
                        }
                        else if (validBox)
                        {
                            _surfLocked = true; // 进入 0.5s 锁定延迟（白框闪烁），期满后才可发射
                            _surfLockT = Time.unscaledTime;
                            DirectFlightDebug.Info("DirectFlight: 对海制导弹 锁定目标中…(0.5s)（R）");
                        }
                        else if (boxTarget)
                        {
                            DirectFlightDebug.Info("DirectFlight: 目标出机头 ±"
                                + DirectFlightConfig.Loaded.SurfLockConeDeg.ToString("0") + "° → 不能进入对海/对地锁定");
                        }
                        else
                        {
                            DirectFlightDebug.Info("DirectFlight: 对海制导弹需先用绿框锁定水面/地面目标");
                        }
                    }
                }

                var cfgFire = DirectFlightConfig.Loaded;
                KeyCode primaryKey = heliFire && cfgFire.HeliSelectedFireKey != KeyCode.None
                    ? cfgFire.HeliSelectedFireKey : cfgFire.FireKey;
                bool held = IsKey(primaryKey);
                bool down = Input.GetKeyDown(primaryKey);
                // 副武器（CIWS/Gun）：Mouse0；鼠标在底部弹药条上时不算开火。
                // 直升机：所有 Gun/CIWS 副武器；固定翼：CIWS 类（飞机机炮多为 Type=CIWS）列为副武器。
                // 按住视角冻结键（默认 Alt）时 Mouse0 只管 UI/视角，不触发副武器（2026-12-13 用户）
                bool lookFrozen = LookFreezeHeld();
                bool secHeld = cfgFire.HeliSecondaryFireKey != KeyCode.None
                    && Input.GetKey(cfgFire.HeliSecondaryFireKey) && !AmmoBarHover && !lookFrozen;
                bool secDown = cfgFire.HeliSecondaryFireKey != KeyCode.None
                    && Input.GetKeyDown(cfgFire.HeliSecondaryFireKey) && !AmmoBarHover && !lookFrozen;
                // 选中的本身就是机炮/CIWS 时，Mouse0 也是它的扳机（直升机全部；固定翼仅 CIWS）
                if (!sel.Hardpoint && (heliFire || sel.System is WeaponSystemCIWS)) { held |= secHeld; down |= secDown; }

                if (held && !sel.Hardpoint) DiagFireDirect(host); // 机炮诊断（每 ~2s）

                if (sel.Hardpoint)
                {
                    if (!secHeld) StopActiveCiws(); // 切到挂架时停掉还在打的机炮；Mouse0 副武器按住时保持
                    // ---- CCRP 炸弹自动投放（2026-09-08 用户）----
                    bool ccrpAllowed = CcrpCanEnable(sel);
                    // 切弹/丢锁/切换目标 → 自动关闭
                    if (CcrpActive && (!ccrpAllowed || !ReferenceEquals(DirectFlightState.Locked, _ccrpTgt)))
                    {
                        CcrpActive = false;
                        _ccrpTgt = null;
                        DirectFlightDebug.Info("DirectFlight: CCRP 关闭（切换弹药/目标或丢锁）");
                    }
                    if (DirectFlightConfig.Loaded.CcrpKey != KeyCode.None
                        && Input.GetKeyDown(DirectFlightConfig.Loaded.CcrpKey))
                    {
                        if (ccrpAllowed && !CcrpActive)
                        {
                            CcrpActive = true;
                            _ccrpTgt = DirectFlightState.Locked;
                            DirectFlightDebug.Info("DirectFlight: CCRP 启用（平飞对目标；落点与目标重合即自动投，投弹/切弹/切目标后关闭）");
                        }
                        else if (CcrpActive)
                        {
                            CcrpActive = false;
                            _ccrpTgt = null;
                            DirectFlightDebug.Info("DirectFlight: CCRP 关闭（G）");
                        }
                    }
                    if (CcrpActive)
                    {
                        // 每帧刷新漏斗数据（即使未按住）；按住开火且落点与目标重合 → 自动投弹一次，投后自动关闭
                        bool ready = CcrpPoll(sel, host);
                        if (held && ready)
                        {
                            FireHardpoint(sel, host);
                            CcrpActive = false;
                            _ccrpTgt = null;
                            CcrpTTs = float.PositiveInfinity;
                            DirectFlightDebug.Info("DirectFlight: CCRP 自动投弹，模式关闭");
                        }
                        return; // CCRP 期间不响应普通点按（避免提前空投）
                    }
                    if (down)
                    {
                        FireHardpoint(sel, host);
                        _rocketNext = Time.unscaledTime + RocketSalvoInterval;
                    }
                    else if (held && IsRocketSel(sel) && Time.unscaledTime >= _rocketNext
                             && FirstLoadedForFile(sel.AmmoFile, out _, out _) != null)
                    {
                        // 空射火箭：按住开火按射速连射（2026-09-08 用户）
                        FireHardpoint(sel, host);
                        _rocketNext = Time.unscaledTime + RocketSalvoInterval;
                    }
                    return;
                }

                if (sys is WeaponSystemGun gun)
                {
                    FireGunSel(gun, host, held, down);
                    return;
                }

                if (sys is WeaponSystemCIWS ciws)
                {
                    FireCiwsSel(ciws, host, held, down);
                    return;
                }

                StopActiveCiws();
                DirectFlightDebug.Info("DirectFlight: 当前武器类型暂不支持驾驶开火：" + sel.Name);
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 开火处理异常: " + e);
            }
        }

        /// <summary>副武器：Mouse0 开火（选中的武器码在 UpdateFire 已处理）。
        /// 直升机 = Gun + CIWS；固定翼 = CIWS 类（飞机机炮多为 Type=CIWS）。</summary>
        internal static void UpdateSecondaryFire()
        {
            try
            {
                if (!DirectFlightState.IsActive) return;
                if (DirectFlightState.Heli == null && DirectFlightState.Piloted == null) return;
                if (DirectFlightMissileView.ViewActive) return;
                var cfg = DirectFlightConfig.Loaded;
                if (cfg == null || cfg.HeliSecondaryFireKey == KeyCode.None) return;
                // 按住视角冻结键（默认 Alt）时 Mouse0 只用于 UI/视角：不开火，且在打的一并停掉（2026-12-13 用户）
                if (LookFreezeHeld())
                {
                    StopActiveCiws();
                    return;
                }
                bool held = Input.GetKey(cfg.HeliSecondaryFireKey);
                bool down = Input.GetKeyDown(cfg.HeliSecondaryFireKey);
                // 诊断（2026-12-09）：左键按下时打印一次状态，定位“机炮不开火”
                if (down && Time.unscaledTime >= _nextSecDiag)
                {
                    _nextSecDiag = Time.unscaledTime + 0.5f;
                    int ciwsN = 0;
                    for (int i = 0; i < _sels.Count; i++)
                        if (_sels[i].System is WeaponSystemCIWS) ciwsN++;
                    DirectFlightDebug.Info("[副武器诊断] Mouse0 down hover=" + AmmoBarHover +
                        " cursor=" + Cursor.visible + "/" + Cursor.lockState +
                        " sels=" + _sels.Count + " idx=" + _idx + " ciws=" + ciwsN +
                        " heli=" + (DirectFlightState.Heli != null));
                }
                if (AmmoBarHover) return; // 点在弹药条上不触发副武器
                if (!held && !down)
                {
                    // 松开副武器：物理 CIWS 的 startFire 特效/声音不会自己停，必须显式 stop
                    StopActiveCiws();
                    return;
                }
                ObjectBase host = DirectFlightState.Piloted;
                if (host == null) return;
                bool heli = DirectFlightState.Heli != null;
                EnsureSelections(host);
                if (_sels.Count == 0) return;
                int cur = Mathf.Clamp(_idx, 0, _sels.Count - 1);
                for (int i = 0; i < _sels.Count; i++)
                {
                    // 当前选中武器已由 UpdateFire 处理；若当前选中的正是 CIWS，UpdateFire 也已用 Mouse0 当扳机
                    if (i == cur) continue;
                    Sel s = _sels[i];
                    if (s.System is WeaponSystemCIWS ciws) FireCiwsSel(ciws, host, held, down);
                    else if (heli && s.System is WeaponSystemGun gun) FireGunSel(gun, host, held, down);
                }
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 副武器开火异常: " + e); }
        }

        /// <summary>视角冻结键（默认 LeftAlt）是否按住：冻结期间 Mouse0 不触发副武器。</summary>
        private static bool LookFreezeHeld()
        {
            var cfg = DirectFlightConfig.Loaded;
            return cfg != null && cfg.LookFreezeKey != KeyCode.None && Input.GetKey(cfg.LookFreezeKey);
        }

        private static void FireGunSel(WeaponSystemGun gun, ObjectBase host, bool held, bool down)
        {
            if (gun == null || !held) return;
            CheckAceGunReload(gun); // 皇牌空战：机炮打空 15s 自动回满
            // 辅助瞄准（2026-11-09 用户要求加回）：目标在 3° 齿轮容错圆内 → 沿拦截解算提前方向打；
            // 圈外仍沿机头正前。命中/伤害由弹丸的实体碰撞结算（原版 Projectile）。
            Vector3 dir;
            if (DirectFlightState.Heli != null)
            {
                // 直升机：炮塔跟 Focus/镜头中心；自动取准星单位加提前量（第三人称无 Focus 也生效）
                dir = DirectFlightFocus.TurretOrCameraDir(gun, host, out _);
                dir = LeadDirToFocusUnit(gun, host, dir);
                AimGunVisual(gun, dir);
            }
            else
            {
                // 固定翼：按 2026-11-09 口径——锁定目标在齿轮容错圆（TargetInRing）内才沿拦截
                // 提前方向打；圈外仍沿机头直射（2026-12-10 用户：瞄准行为按 11-09 版）。
                dir = host.transform.forward;
                if (TargetInRing(host) && TryDirectFireAim(host, out Vector3 d)) dir = d;
            }
            gun._solutionVector = dir; // 弹=真实 Projectile 沿此方向飞
            gun.fire();
        }

        private static void FireCiwsSel(WeaponSystemCIWS ciws, ObjectBase host, bool held, bool down)
        {
            if (ciws == null) return;
            // 直升机副武器：用地面单位同款实体弹丸（Projectile），不走 CIWS 概率/曳光结算
            if (DirectFlightState.Heli != null)
            {
                FireCiwsPhysical(ciws, host, held, down);
                return;
            }
            if (held)
            {
                // 没弹药：按扳机也不能播炮口焰/声音（2026-12-09 用户）
                if (!CiwsHasAmmo(ciws))
                {
                    ciws._isFiring = false;
                    StopCiwsMuzzle(ciws._ciws);
                    StopActiveCiws();
                    return;
                }
                CheckAceGunReload(ciws); // 皇牌空战：机炮打空 15s 自动回满
                // **无锁也能打**：CIWS 不要求玩家先锁定；下面只是给诊断算一下锁定目标相对机头的角度。
                ObjectBase tgt = DirectFlightState.Locked;
                if (tgt == null || tgt.transform == null || tgt.IsDestroyed) tgt = null;
                bool inRing = false;
                Vector3 dir = host.transform.forward;
                float ringAng = -1f;
                if (tgt != null && tgt.transform != null)
                {
                    Vector3 dv = tgt.transform.position - host.transform.position;
                    ringAng = Vector3.Angle(host.transform.forward, dv);
                }
                // 2026-11-09 口径（2026-12-10 用户要求恢复）：只有目标在齿轮容错圆内
                // （TargetInRing：锁定 + ≤4km + 机头与提前点夹角 ≤3°）才沿拦截提前方向打；
                // 圈外仍沿机头直射。不再用 20° 的“大致指向”门限自动转炮。
                inRing = TargetInRing(host);
                if (inRing) dir = TryDirectFireAim(host, out Vector3 d) ? d : dir;
                AimCiwsMount(ciws, host, dir);
                // 连射（原版 burst 抑制 + 自行扣弹）
                if (down)
                {
                    if (Time.unscaledTime >= _nextCiwsFireLog)
                    {
                        _nextCiwsFireLog = Time.unscaledTime + 1f;
                        string an = ciws._ammoForEngage != null && ciws._ammoForEngage._ap != null
                            ? ciws._ammoForEngage._ap._ammunitionFileName : "?";
                        int left = -1;
                        try { left = ciws.getLoadedAmmoCount(an); } catch { }
                        DirectFlightDebug.Info("[副武器] CIWS 开火 " +
                            (ciws._vwp != null ? ciws._vwp._systemName : "?") +
                            " ammo=" + an + " left=" + left +
                            " inoperable=" + (ciws.Inoperable != null ? ciws.Inoperable.Value.ToString() : "?"));
                    }
                }
                // 炮口特效：首次按住启动一次；单发 burst 特效按射速重播（打空时不播）
                TickCiwsMuzzle(ciws, down);
                if (ciws._isFiring)
                {
                    // 首发立即扣 1 发（2026-12-10 用户：N-37 等低射速炮出现“特效先出、弹药后减”）。
                    // 低射速炮按速率累计要 1/FireRate 秒才够 1 发，炮口焰却是按下的瞬间就播；
                    // 这里在按下沿先把不足 1 发的余量补到 1，同一帧由 TickOwnCiwsAmmo 扣掉首弹。
                    if (down) _ciwsAmmoCarry = Mathf.Max(_ciwsAmmoCarry, 1f);
                    ciws._fireStartTime = GameTime.missionElapsedTime;
                    SuppressVanillaCiwsAmmoTick(ciws);
                    TickOwnCiwsAmmo(ciws);
                }
                SleepVanillaCiwsTargeting(ciws);
                CiwsDiag(ciws, null, inRing, tgt, ringAng);
                _activeCiws = ciws;
            }
            else
            {
                StopActiveCiws();
            }
        }

        /// <summary>游戏 CIWS/曳光弹的放大重力（不是 ammo 的弹表重力；30mm 表重力约 254，
        /// 用它会把下方目标解成高抛弹道）。地面 mod 对 CIWS 也是用这个。</summary>
        private static float CiwsTracerGravity(ObjectBase host)
        {
            try
            {
                // 原版：空中平台的 CIWS 曳光重力=0（直射）；地面/海面=2 倍系数。
                if (host != null && host.IsAirUnit) return 0f;
                float scale = CiwsBallistics.TracerGravityScaleFor(host);
                if (scale <= 0.001f) scale = 2f;
                return 0.145982f * scale;
            }
            catch { return 0f; }
        }

        // ===== 直接移植地面 mod（DirectGroundWeapons.SolveWithGravity / TryGetAimSolution）=====
        // DirectGroundMod 是独立 DLL，不能直接引用其 internal 方法；这里按原样移植同一套
        // “目标速度迭代交会点 + 弹道解算”算法，避免再自创一套提前量。
        private static bool SolveGroundBallistic(Vector3 origin, Vector3 target, float v, float g,
                                                 out Vector3 dir, out float tof)
        {
            dir = Vector3.zero;
            tof = 0f;
            Vector3 d = target - origin;
            if (v <= 0.01f) return false;
            // 直升机是空中平台：原版 tracer 重力 = 0，走直线交会（与地面 mod 的零重力退化一致）
            if (g <= 0.0001f)
            {
                float len = d.magnitude;
                if (len < 1e-4f) return false;
                dir = d / len;
                tof = len / v;
                return true;
            }
            Vector3 flat = new Vector3(d.x, 0f, d.z);
            float L = flat.magnitude;
            if (L < 0.01f) return false;
            float v2 = v * v;
            float disc = v2 * v2 - g * (g * L * L + 2f * d.y * v2);
            if (disc < 0f) return false;
            float angle = Mathf.Atan2(v2 - Mathf.Sqrt(disc), g * L);
            dir = (flat.normalized * Mathf.Cos(angle) + Vector3.up * Mathf.Sin(angle)).normalized;
            tof = L / (Mathf.Cos(angle) * v);
            return true;
        }

        /// <summary>地面 mod TryGetAimSolution 的直升机版：按目标速度迭代 6 次交会点并解算发射方向。</summary>
        private static bool TryGetGroundAimSolution(WeaponSystem ws, ObjectBase host, Vector3 origin,
            ObjectBase target, out Vector3 dir, out Vector3 intercept, out float tof)
        {
            dir = Vector3.zero;
            intercept = Vector3.zero;
            tof = 0f;
            if (ws == null || host == null || target == null || target.transform == null || target.IsDestroyed)
                return false;
            var am = ws._ammoForEngage;
            var ap = am != null ? am._ap : null;
            if (ap == null) return false;
            float v = ap._muzzleVelocityInUnity;
            if (v <= 0.01f) v = 800f;
            float g = CiwsTracerGravity(host);
            // 提前量按地面 mod 原算法：以**单位中心**为基点迭代交会（不能拿准星偏移点当基点，
            // 否则玩家追瞄时准星滞后产生的偏移会把提前量抵消）。
            Vector3 tp = target.transform.position;
            Vector3 tv = target._velocityVecInUnity;
            Vector3 aim = tp;
            for (int i = 0; i < 6; i++)
            {
                if (!SolveGroundBallistic(origin, aim, v, g, out dir, out tof)) return false;
                Vector3 next = tp + tv * Mathf.Max(0f, tof);
                if ((next - aim).sqrMagnitude < 0.0001f) { aim = next; break; }
                aim = next;
            }
            if (!SolveGroundBallistic(origin, aim, v, g, out dir, out tof)) return false;
            // 交会点算完后再叠加“光学焦点偏移”（只给副武器）：镜头指目标下方 5m → 落点相对交会点向下 5m
            if (DirectFlightFocus.Valid && ReferenceEquals(DirectFlightFocus.Unit, target)
                && DirectFlightFocus.UnitAimValid)
            {
                aim += DirectFlightFocus.UnitAimOffsetWorld;
                if (!SolveGroundBallistic(origin, aim, v, g, out dir, out tof)) return false;
            }
            intercept = aim;
            return true;
        }

        /// <summary>用指定重力解低伸弹道（取低弧解），不碰 ammo 的 _gravity。</summary>
        private static bool SolveTracerArc(Vector3 spawn, Vector3 aim, float v, float g,
                                           out Vector3 dir, out float tof)
        {
            dir = (aim - spawn).normalized;
            tof = -1f;
            try
            {
                if (v <= 0.01f) return false;
                int n = Ballistics.solveBallisticArc(spawn, v, aim, g, out Vector3 s0, out Vector3 s1);
                if (n <= 0) return false;
                Vector3 hv = new Vector3(s0.x, 0f, s0.z);
                float hs = hv.magnitude;
                Vector3 flat = new Vector3(aim.x - spawn.x, 0f, aim.z - spawn.z);
                if (hs <= 0.01f) return false;
                tof = flat.magnitude / hs;
                dir = s0.normalized;
                return tof > 0f;
            }
            catch { return false; }
        }

        /// <summary>计算 CIWS 实体弹丸的炮口、瞄准点、发射向量、飞行时间和重力（Tick 与开火共用）。</summary>
        private static bool ComputeCiwsShot(WeaponSystemCIWS ciws, ObjectBase host,
            out Vector3 spawn, out Vector3 aimPoint, out Vector3 launch, out float tof, out float gravity,
            out ObjectBase targetUnit)
        {
            spawn = aimPoint = launch = Vector3.zero;
            tof = -1f;
            gravity = 9.81f;
            targetUnit = null;
            try
            {
                if (ciws == null || host == null || ciws._ciws == null || ciws._ciws._gunObject == null)
                    return false;
                var am = ciws._ammoForEngage;
                if (am == null || am._ap == null) return false;
                Transform gun = ciws._ciws._gunObject.transform;
                spawn = gun.TransformPoint(ciws._ciws._effectPosition);
                float v = Mathf.Max(1f, am._ap._muzzleVelocityInUnity);
                gravity = CiwsTracerGravity(host);

                Vector3 dir = DirectFlightFocus.TurretOrCameraDir(ciws, host, out bool fromFocus);
                targetUnit = fromFocus && DirectFlightFocus.Valid ? DirectFlightFocus.Unit : null;
                // 副武器瞄准点用光学镜头焦点（动目标=UnitAimWorld：单位中心+准星偏移）
                aimPoint = fromFocus && DirectFlightFocus.Valid
                    ? (DirectFlightFocus.Mode == FocusMode.MovingTarget
                        ? DirectFlightFocus.UnitAimWorld
                        : DirectFlightFocus.WorldPos)
                    : DirectFlightOpticalCamera.CurrentAimPoint(DirectFlightState.Heli);

                // 提前量只给 Focus 锁定的单位；Focus 是点/无 Focus 时没有目标速度，直射
                if (targetUnit != null && (targetUnit.IsDestroyed || targetUnit.transform == null))
                    targetUnit = null;

                bool airHost = false;
                try { airHost = host.IsAirUnit; } catch { }
                if (airHost || gravity <= 0.001f)
                {
                    // 空中 CIWS 零重力直射；提前量直接复用地面 mod 的
                    // SolveWithGravity/TryGetAimSolution 同一套算法（这里移植，零重力走直线交会）。
                    float tAir = Vector3.Distance(spawn, aimPoint) / v;
                    if (targetUnit != null && !targetUnit.IsDestroyed && targetUnit.transform != null
                        && TryGetGroundAimSolution(ciws, host, spawn, targetUnit,
                            out Vector3 sdir, out Vector3 sint, out float stof))
                    {
                        launch = sdir;
                        aimPoint = sint;
                        tof = stof;
                    }
                    else
                    {
                        launch = (aimPoint - spawn).sqrMagnitude > 1e-8f
                            ? (aimPoint - spawn).normalized : dir.normalized;
                        tof = tAir;
                    }
                    gravity = 0.001f; // 给 Projectile 一个极小正值，避免回退到 30mm 弹表重力
                }
                else if (targetUnit != null && !targetUnit.IsDestroyed)
                {
                    if (SolveTracerArc(spawn, aimPoint, v, gravity, out launch, out tof))
                    {
                        Vector3 lead = aimPoint + targetUnit._velocityVecInUnity * tof;
                        if (SolveTracerArc(spawn, lead, v, gravity, out Vector3 l2, out float t2))
                        {
                            launch = l2;
                            tof = t2;
                            aimPoint = lead;
                        }
                    }
                    else
                    {
                        launch = (aimPoint - spawn).normalized;
                        tof = Vector3.Distance(spawn, aimPoint) / v;
                    }
                }
                else
                {
                    if (!SolveTracerArc(spawn, aimPoint, v, gravity, out launch, out tof))
                    {
                        launch = (aimPoint - spawn).normalized;
                        tof = Vector3.Distance(spawn, aimPoint) / v;
                    }
                }
                if (launch.sqrMagnitude < 1e-6f) launch = dir.normalized;
                launch.Normalize();

                // AH-64 M230 的 EffectPosition=0,0,-0.037（炮架原点后 ≈2.5m，实际落在机腹内），
                // 实体弹丸出生点必须沿发射方向前移，否则会立刻判撞自己。AH-1T 位置本来就在外面，也一并适用。
                // 目标很近时按 40% 距离收短，避免出生点越过目标/钻进地面或海面。
                float spawnForward = 0.22f; // Unity 单位：0.22 ≈ 14.8m
                float aimDist = Vector3.Distance(spawn, aimPoint);
                if (aimDist > 1e-4f) spawnForward = Mathf.Min(spawnForward, aimDist * 0.4f);
                if (launch.y < -1e-4f && spawn.y + launch.y * spawnForward < 0.02f)
                {
                    // 别把出生点推进海里/地下（保留至少 0.02 单位 ≈1.3m）
                    spawnForward = Mathf.Max(0.02f, (spawn.y - 0.02f) / -launch.y);
                }
                spawn += launch * spawnForward;
                // 再用物理重叠确认出生点已离开本机碰撞体（模型炮口点偶尔在机腹/旋翼下）。
                // 每次只做一次小球检测；只有真的重叠才沿发射方向继续前移（最多 0.8 单位 ≈54m）。
                spawn = EnsureCiwsSpawnClear(host, spawn, launch);

                if (Time.unscaledTime >= _spawnDiagNext)
                {
                    _spawnDiagNext = Time.unscaledTime + 0.5f;
                    float dHost = host != null && host.transform != null
                        ? Vector3.Distance(spawn, host.transform.position) : -1f;
                    DirectFlightDebug.Info("[弹丸诊断] 出生点 spawn=" + spawn
                        + " launch=" + launch
                        + " 距本机=" + dHost.ToString("0.00") + "u(" + (dHost * 67.2f).ToString("0") + "m)"
                        + " 仍重叠本机=" + (host != null && OverlapsOwnCollider(host, spawn))
                        + " 有目标=" + (targetUnit != null)
                        + " 瞄准=" + aimPoint);
                }

                // 诊断：记录实际发射向量/炮塔朝向/目标高差，定位“炮管向下弹向上”
                if (Time.unscaledTime >= _physDiagNext)
                {
                    _physDiagNext = Time.unscaledTime + 0.5f;
                    float mountPitch = 0f, gunPitch = 0f;
                    try
                    {
                        Transform mt = ciws._vwp != null && ciws._vwp._mountObject != null
                            ? ciws._vwp._mountObject.transform : null;
                        if (mt != null) mountPitch = Mathf.Asin(Mathf.Clamp(mt.forward.y, -1f, 1f)) * Mathf.Rad2Deg;
                    }
                    catch { }
                    try
                    {
                        if (ciws._ciws != null && ciws._ciws._gunObject != null)
                            gunPitch = Mathf.Asin(Mathf.Clamp(ciws._ciws._gunObject.transform.forward.y, -1f, 1f)) * Mathf.Rad2Deg;
                    }
                    catch { }
                    Vector3 flat = new Vector3(aimPoint.x - spawn.x, 0f, aimPoint.z - spawn.z);
                    float launchPitch = Mathf.Asin(Mathf.Clamp(launch.y, -1f, 1f)) * Mathf.Rad2Deg;
                    string tname = "-";
                    try { if (targetUnit != null) tname = targetUnit.DisplayNameShort; } catch { }
                    DirectFlightDebug.Info("DirectFlight: CIWS diag air=" + airHost
                        + " tgt=" + tname
                        + " dy=" + (aimPoint.y - spawn.y).ToString("0.0")
                        + " flat=" + flat.magnitude.ToString("0.0")
                        + " v=" + v.ToString("0") + " g=" + gravity.ToString("0.0000")
                        + " launchPitch=" + launchPitch.ToString("0.0")
                        + " tof=" + tof.ToString("0.00")
                        + " mountPitch=" + mountPitch.ToString("0.0")
                        + " gunPitch=" + gunPitch.ToString("0.0")
                        + " fromFocus=" + fromFocus
                        + " tgtVel=" + (targetUnit != null
                            ? targetUnit._velocityVecInUnity.magnitude.ToString("0.00") : "-")
                        + " leadAng=" + Vector3.Angle(dir, launch).ToString("0.0"));
                }
                return true;
            }
            catch { return false; }
        }

        private static Vector3 CiwsLaunchDir(WeaponSystemCIWS ciws, ObjectBase host)
        {
            if (ComputeCiwsShot(ciws, host, out _, out _, out Vector3 launch, out _, out _, out _))
                return launch;
            return DirectFlightFocus.TurretOrCameraDir(ciws, host, out _).normalized;
        }

        private static readonly Dictionary<WeaponSystem, float> _physNext = new Dictionary<WeaponSystem, float>();
        private static float _physDiagNext;
        private static float _spawnDiagNext;

        /// <summary>直升机 CIWS：按射速生成真实 Projectile（地面单位同款实体弹丸）。</summary>
        private static void FireCiwsPhysical(WeaponSystemCIWS ciws, ObjectBase host, bool held, bool down)
        {
            try
            {
                // 关掉原版概率/曳光结算与自动交战
                try { ciws._isFiring = false; } catch { }
                if (!held)
                {
                    StopCiwsMuzzle(ciws._ciws);
                    return;
                }
                SleepVanillaCiwsTargeting(ciws);

                var am = ciws._ammoForEngage;
                if (am == null || am._ap == null) return;
                string file = am._ap._ammunitionFileName;
                if (ciws.getLoadedAmmoCount(file) <= 0) return;

                float now = Time.unscaledTime;
                float next;
                _physNext.TryGetValue(ciws, out next);
                if (now < next) return;
                float interval = 60f / Mathf.Max(1f, ciws._fireRatePerMinute);
                _physNext[ciws] = now + interval;

                // 和地面单位 CIWS 一样的 tracer 重力弹道（不是 ammo 的 30mm 弹表重力）
                if (!ComputeCiwsShot(ciws, host, out Vector3 spawn, out Vector3 aimPoint,
                        out Vector3 launch, out float tof, out float shotGravity, out ObjectBase targetUnit))
                    return;

                // 炮管没转到位之前不开火（AH-1T 之前会先打出去，视觉上炮管还没跟上）
                float gunAngle = 180f;
                try { gunAngle = Vector3.Angle(ciws._ciws._gunObject.transform.forward, launch); }
                catch { }
                if (gunAngle > 2.5f) return;

                Projectile p = Singleton<ProjectileManager>.Instance.createPooledProjectile(am._ap, ciws._vwp);
                if (p == null) return;
                // ★ 诊断确认（2026-12-06）：弹丸一出生就撞到自己的可视模型 "Shell(Clone)" 碰撞体
                //   （root=Scene Manager，距本机 15m、存活 0.00s）→ 立即爆炸。可视弹体不需要碰撞体
                //   （原版命中用射线），这里把该 Projectile 实例下所有 Collider 关掉，只保留射线判定。
                DisableShellColliders(p);
                p._launchPlatform = host;
                p._ws = ciws;
                p._taskforce = host._taskforce;
                p._isAirTarget = targetUnit != null && targetUnit.isAirTarget();
                p._proximityFuse = p._isAirTarget && p._pp.HasProximitySensing;
                p._isFuseActive = false;
                p._isProximityFuseActive = false;
                p._targetObject = targetUnit;
                // 地面 mod 同款：真实 tof/瞄准点会让原版 Projectile 走“到达即空爆”分支。
                // 强制自由抛体：toTargetTime 取极小值，落点=炮口，关闭原版近炸。
                // 0.0001（而不是 0.005）：ArmProjectileNow 会把 _aimPositionReached 置 true，
                // 必须保证第一帧 num/_toTargetTime >= 1 才会走“自由飞行”分支；否则首帧零位移，
                // 原版会沿世界 +Z 乱扫 1 单位（67m）→ 随机空爆。
                p._toTargetTime = 0.0001f;
                p._effectiveGravity = shotGravity;
                p._projectileAimGeoPosition = new GeoPosition(spawn);
                p._toTargetDistSq = float.MaxValue;
                p._pp._damageMultiplier = ciws._vwp._damageMultiplier;
                p._isFuseActive = false;
                p._isProximityFuseActive = false;
                p._proximityFuse = false;
                p._isLaserGuided = false;
                p._laserDesignator = null;
                p.fire(spawn, launch);
                // 原版 Projectile 的引信要等出生 0.05s 才做碰撞检测（≈40m@805m/s）。
                // 近距离目标会在解锁前被弹丸飞过 → 打不中，最后在空中自毁（“近距离空爆”）。
                // 这里对 mod 自己的弹丸立刻解锁，并把首帧运动状态设成正确方向（避免首帧零位移的 1 单位乱扫）。
                ArmProjectileNow(p, launch, am._ap._muzzleVelocityInUnity);
                // 用户要求隐藏 AH-64 的白色兜底弹体（没有 [Models] 的弹药会被原版生成白色球体 "Shell"）；
                // fire() 会把 _mainMesh 重新 SetActive(true)，所以必须在 fire 之后再关。
                HideFallbackShell(p);
                ciws.decreaseLoadedAmmoCount(file, 1);
                // 炮口特效/声音：startFire 会同时打开原版模拟曳光（会打水/到最大距离时刷空爆），
                // 所以只借它播炮口焰+声音，随即关掉模拟曳光并清掉已生成的曳光对象。
                PlayCiwsMuzzle(ciws._ciws, down);
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 副武器实体弹丸异常: " + e.Message); }
        }

        /// <summary>
        /// 隐藏原版“没有 [Models] 的弹药”兜底生成的白色球体弹体（GameObject 名 "Shell"）。
        /// 有真实模型的弹药不动；白球只隐藏视觉，命中/曳光/伤害完全不变。
        /// 注意 fire() 会把 _mainMesh 重新激活，所以必须在 fire 之后调用。
        /// </summary>
        private static void HideFallbackShell(Projectile p)
        {
            try
            {
                var inst = p != null ? p._projectileInstance : null;
                if (inst == null || inst._mainMesh == null) return;
                if (inst._mainMesh.name.IndexOf("Shell", StringComparison.OrdinalIgnoreCase) >= 0)
                    inst._mainMesh.SetActive(false);
            }
            catch { }
        }

        /// <summary>
        /// 关掉弹丸可视模型自带的 Collider。诊断实测：AH-64 30mm 弹丸出生 0.00s 就命中
        /// "Shell(Clone)"（root=Scene Manager，距本机 15m）= 打中自己的弹体模型 → 空中爆炸。
        /// 原版命中走射线（Projectile.MoveProjectile），不需要可视碰撞体；关掉不影响实际命中。
        /// </summary>
        private static void DisableShellColliders(Projectile p)
        {
            try
            {
                var inst = p != null ? p._projectileInstance : null;
                if (inst == null || inst._object == null) return;
                int id = inst._object.GetInstanceID();
                if (!_shellCollidersOff.Add(id)) return;
                Collider[] cols = inst._object.GetComponentsInChildren<Collider>(true);
                for (int i = 0; i < cols.Length; i++)
                    if (cols[i] != null) cols[i].enabled = false;
            }
            catch { }
        }

        /// <summary>mod 实体弹丸：立刻启用引信/碰撞，并把首帧运动状态对齐成“已到瞄准点、沿发射方向飞”。</summary>
        private static void ArmProjectileNow(Projectile p, Vector3 dir, float speed)
        {
            try
            {
                if (p == null) return;
                p._isFuseActive = true;
                p._isProximityFuseActive = true;

                if (_projAimReachedF == null) _projAimReachedF = AccessTools.Field(typeof(Projectile), "_aimPositionReached");
                if (_projAimReachedTimeF == null) _projAimReachedTimeF = AccessTools.Field(typeof(Projectile), "_aimPositionReachedTime");
                if (_projVelAtAimF == null) _projVelAtAimF = AccessTools.Field(typeof(Projectile), "_velocityAtAimPosition");
                if (_projPathVelF == null) _projPathVelF = AccessTools.Field(typeof(Projectile), "_pathVelocity");
                if (_projCreateBlastF == null) _projCreateBlastF = AccessTools.Field(typeof(Projectile), "_createBlastzone");

                _projAimReachedF?.SetValue(p, true);
                // 回溯一个固定步：第一帧 MoveProjectile 就有非零位移，扫掠从炮口沿发射方向开始；
                // 若设成当前时刻，首帧位移为 0，原版会沿世界 +Z 乱扫 1 单位（67m）→ 随机空爆。
                float step = Mathf.Max(0.001f, GameTime.fixedDeltaTime);
                _projAimReachedTimeF?.SetValue(p, Projectile.FlightClock - step);
                Vector3 v = dir.normalized * Mathf.Max(1f, speed);
                _projVelAtAimF?.SetValue(p, v);
                _projPathVelF?.SetValue(p, v);
                _projCreateBlastF?.SetValue(p, true);
            }
            catch { }
        }

        /// <summary>
        /// 炮口特效/声音/视觉曳光流：**每轮连射只 startFire 一次**。
        /// 原版 startFire() 会 Play 一次性 burst 特效；旧代码每发都调用它（M230 10 发/s、M61 60 发/s），
        /// burst 被反复从头播放，看起来就是“打出去马上在炮口爆炸”。
        /// 后续每发只做两件事：续开火声音（反射写 _lastActiveFireTime）+ 粒子停了才补播（0.1s 节流）。
        /// 同时立刻把 CIWS._isFiring 关掉，避免原版模拟曳光在落水/最大射程处刷空爆。
        /// </summary>
        private static void PlayCiwsMuzzle(CIWS c, bool restart)
        {
            if (c == null) return;
            try
            {
                QuietCiwsTracerPuffs(c); // 先把子发射器概率清成 0（startFire 会按缓存的概率数组重新写）

                bool start = restart || !_ciwsMuzzleOn.Contains(c);
                if (start)
                {
                    c.startFire();          // 炮口焰 + 声音 + 曳光流粒子
                    c._isFiring = false;    // 立刻关掉原版模拟曳光（只留视觉）
                    _ciwsMuzzleOn.Add(c);
                    if (_ciwsTracerListF == null) _ciwsTracerListF = AccessTools.Field(typeof(CIWS), "_tracerPositions");
                    if (_ciwsTracerListF?.GetValue(c) is IList<CIWS.Tracer> list && list.Count > 0)
                        list.Clear();       // 已在飞的模拟曳光也清掉，防止它们继续刷落水/空爆特效
                }
                else
                {
                    // 续开火声音：CIWS.update→updateSound 用这个时间判断 0.3s 内是否还在开火
                    if (_ciwsLastActiveF == null) _ciwsLastActiveF = AccessTools.Field(typeof(CIWS), "_lastActiveFireTime");
                    _ciwsLastActiveF?.SetValue(c, GameTime.missionElapsedTime);
                }

                // 炮口粒子播完才补播（不要每发/每帧重播）
                float now = Time.unscaledTime;
                if (!_ciwsMuzzleNext.TryGetValue(c, out float next) || now >= next)
                {
                    _ciwsMuzzleNext[c] = now + 0.1f;
                    if (!_ciwsMuzzlePs.TryGetValue(c, out ParticleSystem[] pss) || pss == null)
                    {
                        pss = c._tracers != null ? c._tracers.GetComponentsInChildren<ParticleSystem>(true) : null;
                        _ciwsMuzzlePs[c] = pss;
                    }
                    if (pss != null)
                    {
                        for (int i = 0; i < pss.Length; i++)
                            if (pss[i] != null && !pss[i].isPlaying) pss[i].Play();
                    }
                }
            }
            catch { }
        }

        /// <summary>松开扳机：停粒子/声音，并清掉“本轮连射已 startFire”的状态。</summary>
        private static void StopCiwsMuzzle(CIWS c)
        {
            try
            {
                if (c == null) return;
                c.stopFire();
                _ciwsMuzzleOn.Remove(c);
                _ciwsMuzzleNext.Remove(c);
                _ciwsMuzzlePs.Remove(c);
                _ciwsVanillaMuzzleOn.Remove(c);
            }
            catch { }
        }

        /// <summary>
        /// 飞机机炮（原版 CIWS 结算）的炮口特效：
        /// - 没有弹药时绝不再播放（打空后按扳机不能有炮口焰）；
        /// - 开火开始时 startFire 一次（炮口焰/声音/曳光流），之后由 CIWS.update 维持；
        /// - 曳光流每秒发射粒子数对齐 FireRate/60（一次开火 = 一根曳光），
        ///   不再额外重播根 burst（会与曳光流叠加，导致曳光比打出的炮弹多）。
        /// </summary>
        private static void TickCiwsMuzzle(WeaponSystemCIWS ws, bool down)
        {
            try
            {
                CIWS c = ws != null ? ws._ciws : null;
                if (c == null) return;
                if (!CiwsHasAmmo(ws))
                {
                    StopCiwsMuzzle(c);
                    return;
                }
                // 曳光流视觉发射率：原版 setMuzzleVelocity 写成 rate/60/5；这里 1:1（=FireRate/60）
                SyncCiwsTracerRate(ws, c);
                // 本轮首次按住，或原版自己结束了 burst（_isFiring 被清）→ 重新启动一次
                if (!_ciwsVanillaMuzzleOn.Contains(c) || !ws._isFiring)
                {
                    if (!ws._isFiring)
                    {
                        try { ws.StartFire(); } catch { }
                    }
                    _ciwsVanillaMuzzleOn.Add(c);
                }
                else
                {
                    // 持续射击中视觉粒子停掉的问题（2026-12-10 用户：按久了没有曳光/炮口特效）。
                    // N-37 等炮的炮口/曳光粒子是一次性 duration，播完就停，但 WeaponSystemCIWS 仍认为在开火；
                    // 此时不再重复 StartFire（武器系统侧），只按射速间隔重播 CIWS 视觉一次，恢复曳光/炮口焰。
                    ParticleSystem root = c._tracers != null ? c._tracers.GetComponent<ParticleSystem>() : null;
                    ParticleSystem stream = TracerStreamPs(c);
                    bool visualStopped = (root != null && !root.isPlaying) || (stream != null && !stream.isPlaying);
                    if (visualStopped)
                    {
                        float now = Time.unscaledTime;
                        float gap = Mathf.Clamp(60f / Mathf.Max(1, ws._fireRatePerMinute), 0.05f, 0.5f);
                        if (!_ciwsMuzzleNext.TryGetValue(c, out float next) || now >= next)
                        {
                            _ciwsMuzzleNext[c] = now + gap;
                            try { c.startFire(); } catch { }
                        }
                    }
                }
                // 诊断（1s 节流）：曳光粒子发射率/在飞数量 vs 弹药剩余，确认 1:1
                if (Time.unscaledTime >= _nextTraceDiag)
                {
                    _nextTraceDiag = Time.unscaledTime + 1f;
                    ParticleSystem trp = TracerStreamPs(c);
                    string an = ws._ammoForEngage != null && ws._ammoForEngage._ap != null
                        ? ws._ammoForEngage._ap._ammunitionFileName : "?";
                    int left = -1;
                    try { left = ws.getLoadedAmmoCount(an); } catch { }
                    DirectFlightDebug.Info("[曳光诊断] " + (ws._vwp != null ? ws._vwp._systemName : "?") +
                        " fireRate=" + ws._fireRatePerMinute +
                        " emit=" + (trp != null ? trp.emission.rateOverTime.constant.ToString("0.##") : "-") +
                        " tracers=" + (trp != null ? trp.particleCount.ToString() : "-") +
                        " ammo=" + left + " firing=" + ws._isFiring);
                }
            }
            catch { }
        }

        private static ParticleSystem TracerStreamPs(CIWS c)
        {
            try
            {
                if (c == null || c._tracers == null) return null;
                Transform tr = c._tracers.transform.Find("Tracers");
                return tr != null ? tr.GetComponent<ParticleSystem>() : null;
            }
            catch { return null; }
        }

        /// <summary>
        /// 2026-12-10 用户：曳光改为 mod 按“口径 + RPM 分级”自己 Emit（几发一根），
        /// 原版 Tracers 流不再自动发射（否则会和 mod 的 Emit 叠加）。
        /// </summary>
        private static void SyncCiwsTracerRate(WeaponSystemCIWS ws, CIWS c)
        {
            try
            {
                if (ws == null || c == null || c._tracers == null) return;
                Transform tr = c._tracers.transform.Find("Tracers");
                ParticleSystem ps = tr != null ? tr.GetComponent<ParticleSystem>() : null;
                if (ps == null) return;
                ParticleSystem.EmissionModule em = ps.emission;
                if (Mathf.Abs(em.rateOverTime.constant) > 0.01f)
                    em.rateOverTime = 0f;
            }
            catch { }
        }

        /// <summary>用物理重叠确认出生点已离开本机碰撞体；只有重叠才继续沿发射方向前移。</summary>
        private static Vector3 EnsureCiwsSpawnClear(ObjectBase host, Vector3 spawn, Vector3 launch)
        {
            try
            {
                if (host == null) return spawn;
                // 先测当前点（绝大多数情况一次就过）
                if (!OverlapsOwnCollider(host, spawn)) return spawn;

                const float step = 0.02f; // ≈1.34m
                for (int i = 1; i <= 40; i++) // 最多再前移 0.8 单位 ≈53.8m
                {
                    Vector3 p = spawn + launch * (step * i);
                    if (!OverlapsOwnCollider(host, p)) return p;
                }
                return spawn + launch * 0.8f;
            }
            catch { return spawn; }
        }

        private static bool OverlapsOwnCollider(ObjectBase host, Vector3 pos)
        {
            try
            {
                int n = Physics.OverlapSphereNonAlloc(pos, 0.02f, _selfOverlapBuf, -131073,
                    QueryTriggerInteraction.Ignore);
                for (int i = 0; i < n; i++)
                {
                    Collider col = _selfOverlapBuf[i];
                    if (col == null) continue;
                    ObjectBase ob = col.transform.GetComponentInParent<ObjectBase>();
                    if (ob == null) ob = col.transform.root.GetComponentInChildren<ObjectBase>();
                    if (ReferenceEquals(ob, host)) return true;
                }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// 视觉曳光的**死亡/碰撞**子发射器是空爆特效（cram_airburst 等）；每门炮只清一次，曳光线本身保留。
        /// 注意只清 Death/Collision 两类，不能把 Birth/Emit 也清掉——曳光流本身可能就是主发射器的子发射器。
        /// </summary>
        private static void QuietCiwsTracerPuffs(CIWS c)
        {
            try
            {
                if (c == null) return;
                if (!_ciwsPuffsQuiet.Add(c)) return;

                // 关键：startFire() 每次都会用这个缓存数组把子发射器概率写回去。
                // 只清现场不够，必须把源数组里 Death/Collision 项清零，后续每发才会一直保持 0。
                if (_ciwsSubProbF == null) _ciwsSubProbF = AccessTools.Field(typeof(CIWS), "_tracerSubEmitterProb");
                if (_ciwsSubProbF?.GetValue(c) is float[] probs && c._tracers != null)
                {
                    ParticleSystem stream = null;
                    Transform tr = c._tracers.transform.Find("Tracers");
                    if (tr != null) stream = tr.GetComponent<ParticleSystem>();
                    if (stream == null) stream = c._tracers.GetComponent<ParticleSystem>();
                    if (stream != null)
                    {
                        var ssub = stream.subEmitters;
                        int n = Mathf.Min(ssub.subEmittersCount, probs.Length);
                        for (int i = 0; i < n; i++)
                        {
                            var type = ssub.GetSubEmitterType(i);
                            if (type == ParticleSystemSubEmitterType.Death || type == ParticleSystemSubEmitterType.Collision)
                                probs[i] = 0f;
                        }
                    }
                }

                if (c._tracers == null) return;
                ParticleSystem[] psList = c._tracers.GetComponentsInChildren<ParticleSystem>(true);
                for (int i = 0; i < psList.Length; i++)
                {
                    ParticleSystem ps = psList[i];
                    if (ps == null) continue;
                    var sub = ps.subEmitters;
                    int n = sub.subEmittersCount;
                    for (int j = 0; j < n; j++)
                    {
                        var type = sub.GetSubEmitterType(j);
                        if (type == ParticleSystemSubEmitterType.Death || type == ParticleSystemSubEmitterType.Collision)
                            sub.SetSubEmitterEmitProbability(j, 0f);
                    }
                }
            }
            catch { }
        }

        // ---- 机炮弹道诊断（弹速未读到→无前置→环粘目标，2026-09-06 排查用）----
        private static float _fireDiagT = -10f;

        private static void DiagFireDirect(ObjectBase host)
        {
            try
            {
                if (Time.unscaledTime - _fireDiagT < 2f) return;
                _fireDiagT = Time.unscaledTime;
                ObjectBase t = DirectFlightState.Locked;
                if (t == null || t.transform == null) return;
                float spd = CurrentRoundSpeed();
                string ammoNull = CurrentAmmo() == null ? "NULL" : "ok";
                if (!TryDirectFireAim(host, out Vector3 aim)) aim = host.transform.forward;
                Vector3 toT = t.transform.position - host.transform.position;
                if (toT.sqrMagnitude < 1e-6f) return;
                toT.Normalize();
                bool solve = false;
                if (spd > 1f)
                {
                    try
                    {
                        var r = SeaPower.Utils.CalculateInterceptPosition(
                            host.transform.position, spd, t.transform.position, SampleTargetVelocity(t),
                            false, -1f, float.NegativeInfinity);
                        solve = r.Item2;
                    }
                    catch { }
                }
                DirectFlightDebug.Info("DirectFlight: 炮诊断 弹速=" + spd.ToString("0.0")
                    + " ammo=" + ammoNull
                    + " aim-LOS=" + Vector3.Angle(toT, aim).ToString("0.0") + "°"
                    + " aim-机头=" + Vector3.Angle(host.transform.forward, aim).ToString("0.0") + "°"
                    + " 拦截解得=" + solve);
                if (spd <= 1f) DumpGunFields(host); // 弹速读不到 → 扫描机炮实际弹药字段（找真实弹速来源）
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 炮诊断异常: " + e); }
        }

        /// <summary>扫描当前机炮系统里的弹药/弹速字段（诊断用；打印候选字段名+值，找 AmmoParameters/初速真正来源）。</summary>
        private static void DumpGunFields(ObjectBase host)
        {
            try
            {
                if (_sels == null || _sels.Count == 0) return;
                WeaponSystem sys = _sels[Mathf.Clamp(_idx, 0, _sels.Count - 1)].System;
                if (sys == null) return;
                DirectFlightDebug.Info("DirectFlight: 炮字段扫描 " + sys.GetType().Name);
                for (Type t = sys.GetType(); t != null && t != typeof(object); t = t.BaseType)
                {
                    foreach (FieldInfo f in t.GetFields(BindingFlags.Instance | BindingFlags.Public
                        | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    {
                        string n = f.Name.ToLowerInvariant();
                        string ft = f.FieldType.Name;
                        if (n.IndexOf("ammo") < 0 && n.IndexOf("ap") < 0 && n.IndexOf("veloc") < 0
                            && n.IndexOf("muzzle") < 0 && n.IndexOf("bullet") < 0 && n.IndexOf("projectile") < 0
                            && ft.IndexOf("AmmunitionParameters") < 0 && ft.IndexOf("Projectile") < 0
                            && ft.IndexOf("WeaponBase") < 0) continue;
                        object v = null;
                        try { v = f.GetValue(sys); } catch { }
                        string vs;
                        if (v == null) vs = "null";
                        else if (v is AmmunitionParameters ap) vs = "AP[" + (ap._ammunitionFileName ?? "?")
                            + " muzz=" + ap._muzzleVelocityInUnity + "]";
                        else vs = v.GetType().Name;
                        DirectFlightDebug.Info("DirectFlight:   " + t.Name + "." + f.Name + " : " + ft + " = " + vs);
                    }
                }
                // 拆弹药对象：_ammoForEngage(Ammunition) → 找 AmmoParameters 字段（_ap）值
                FieldInfo fe = FindFieldHierarchy(sys.GetType(), "_ammoForEngage");
                object ammo = fe != null ? fe.GetValue(sys) : null;
                DirectFlightDebug.Info("DirectFlight:   ammoForEngage=" + (ammo == null ? "null" : ammo.GetType().Name));
                if (ammo != null)
                {
                    FieldInfo apf = FindTypedField(ammo.GetType(), typeof(AmmunitionParameters));
                    DirectFlightDebug.Info("DirectFlight:   弹药AP字段=" + (apf == null ? "null" : apf.Name));
                    if (apf != null && apf.GetValue(ammo) is AmmunitionParameters ap2)
                        DirectFlightDebug.Info("DirectFlight:   AP file=" + (ap2._ammunitionFileName ?? "?")
                            + " muzz=" + ap2._muzzleVelocityInUnity);
                }
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 炮字段扫描异常: " + e); }
        }

        /// <summary>创建 Focus 点时调用（2026-12-06 用户）：清掉飞机侧 Mouse4/绿框/IR/非IR/对海锁定，
        /// 此后制导武器走 Focus（地面 mod 式）逻辑，直到玩家重新建立 Mouse4 锁定。</summary>
        internal static void ClearAircraftLock()
        {
            try
            {
                DirectFlightState.Locked = null;
                DirectFlightIr.ResetOnSwitch();
                DirectFlightNonIr.ResetOnSwitch();
                _surfArmed = false;
                _surfLocked = false;
                _surfLockT = float.NegativeInfinity;
                DirectFlightDebug.Info("DirectFlight: 创建 Focus → 已清除飞机侧锁定");
            }
            catch { }
        }

        /// <summary>切到下一个武器（cfg WeaponCycleKey，照 3PAC cycle）。</summary>
        internal static void CycleWeapon()
        {
            try
            {
                if (!DirectFlightState.IsActive) return;
                ObjectBase host = DirectFlightState.Piloted;
                if (host == null) return;
                EnsureSelections(host);
                if (_sels.Count == 0)
                {
                    DirectFlightDebug.Info("DirectFlight: 无武器可切");
                    return;
                }
                StopActiveCiws();
                // 按 V 切换弹药 → 直接把上一个弹药的状态回退"未启用"（2026-09-07 用户：不做每帧检测）
                DirectFlightIr.ResetOnSwitch();
                DirectFlightNonIr.ResetOnSwitch();
                DirectFlightGroundSeeker.ResetOnSwitch();
                _surfArmed = false;
                _surfLocked = false;
                // 跳过 CIWS（副武器，只走 Mouse0），避免 V 把它选成主武器
                int start = _idx;
                for (int k = 1; k <= _sels.Count; k++)
                {
                    int ni = (start + k) % _sels.Count;
                    if (_sels[ni].System is WeaponSystemCIWS) continue;
                    _idx = ni;
                    break;
                }
                DirectFlightDebug.Info("DirectFlight: 武器 " + (_idx + 1) + "/" + _sels.Count + " = " + _sels[_idx].Name);
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 切弹异常: " + e);
            }
        }

        /// <summary>当前所选弹药剩余数（发；挂架=未发射物理弹数，枪炮/CIWS=读弹药库计数；取不到返 -1）。</summary>
        internal static int CurrentAmmoRemaining()
        {
            try
            {
                if (!DirectFlightState.IsActive || _sels.Count == 0) return -1;
                ObjectBase host = DirectFlightState.Piloted;
                if (host != null) EnsureSelections(host);
                if (_sels.Count == 0) return -1;
                _idx = Mathf.Clamp(_idx, 0, _sels.Count - 1);
                Sel sel = _sels[_idx];
                if (sel.Hardpoint)
                {
                    int c = 0;
                    foreach (WeaponBase w in LoadedWeaponsForFile(sel.AmmoFile)) c++;
                    return c;
                }
                var sys = sel.System;
                if (sys == null) return -1;
                var am = sys._ammoForEngage;
                if (am == null || am._ap == null) return -1;
                string file = am._ap._ammunitionFileName;
                // 枪炮/CIWS 的 HUD 显示**总剩余** = 已上膛 + 弹匣库存。
                // 之前只读 getLoadedAmmoCount：弹匣里还有几千发时 HUD 也只显示 200（一次装填量）。
                int loaded = sys.getLoadedAmmoCount(file);
                int magazine = sys.getMagazineAmmoCount(file);
                long total = (long)loaded + magazine;
                return total > int.MaxValue ? int.MaxValue : (int)total;
            }
            catch { return -1; }
        }

        /// <summary>当前所选弹药的显示名 + 剩余数（"Name ×N"；无则空串，供第一/第三人称与 HMD 显示，2026-09-08 用户）。</summary>
        internal static string CurrentAmmoDisplay()
        {
            try
            {
                if (!DirectFlightState.IsActive || _sels.Count == 0) return "";
                ObjectBase host = DirectFlightState.Piloted;
                if (host != null) EnsureSelections(host);
                if (_sels.Count == 0) return "";
                _idx = Mathf.Clamp(_idx, 0, _sels.Count - 1);
                string n = _sels[_idx].Name;
                if (string.IsNullOrEmpty(n)) return "";
                int rem = CurrentAmmoRemaining();
                return rem >= 0 ? (n + " ×" + rem) : n;
            }
            catch { return ""; }
        }

        // ================= 底部方形弹药条（直升机，地面 mod 同款） =================
        internal static bool AmmoBarHover; // 鼠标在弹药条上：抑制 Mouse0 副武器开火

        internal static int BarSlotCount()
        {
            try
            {
                if (!DirectFlightState.IsActive) return 0;
                ObjectBase host = DirectFlightState.Piloted;
                if (host == null) return 0;
                EnsureSelections(host);
                return _sels.Count;
            }
            catch { return 0; }
        }

        internal static string BarSlotName(int i)
        {
            try
            {
                if (i < 0 || i >= _sels.Count) return "";
                string n = _sels[i].Name;
                return string.IsNullOrEmpty(n) ? "?" : n;
            }
            catch { return ""; }
        }

        internal static int BarSlotAmmo(int i)
        {
            try
            {
                if (i < 0 || i >= _sels.Count) return -1;
                return AmmoRemainingOf(_sels[i]);
            }
            catch { return -1; }
        }

        internal static bool BarSlotSelected(int i)
        {
            return i >= 0 && i < _sels.Count && i == _idx;
        }

        internal static bool BarSlotIsSecondary(int i)
        {
            try
            {
                if (i < 0 || i >= _sels.Count) return false;
                WeaponSystem sys = _sels[i].System;
                return sys is WeaponSystemGun || sys is WeaponSystemCIWS;
            }
            catch { return false; }
        }

        /// <summary>CIWS 不参与手动选择（底部格常黑），只作为 Mouse0 副武器。</summary>
        internal static bool BarSlotIsCiws(int i)
        {
            try
            {
                if (i < 0 || i >= _sels.Count) return false;
                return _sels[i].System is WeaponSystemCIWS;
            }
            catch { return false; }
        }

        /// <summary>每帧让所有副武器炮塔跟着 Focus/镜头，而不是开火瞬间才转。</summary>
        /// <summary>机炮自动提前量：**只有 Focus 锁定了单位才用**，直接调用移植的地面 mod TryGetAimSolution。</summary>
        private static Vector3 LeadDirToFocusUnit(WeaponSystem ws, ObjectBase host, Vector3 fallback)
        {
            try
            {
                if (!DirectFlightFocus.Valid || host == null || host.transform == null) return fallback;
                ObjectBase unit = DirectFlightFocus.Unit;
                if (unit == null || unit.transform == null || unit.IsDestroyed) return fallback;
                Vector3 origin = host.transform.position;
                // 用炮口而不是机体中心（与地面 mod MuzzleOf 一致；取不到就回退机体中心）
                try
                {
                    if (ws is WeaponSystemGun g && g._barrels != null && g._barrels.Count > 0
                        && g._barrels[0] != null && g._barrels[0]._gunObject != null)
                        origin = g._barrels[0]._gunObject.transform.position;
                }
                catch { }
                if (TryGetGroundAimSolution(ws, host, origin, unit,
                        out Vector3 dir, out _, out _))
                    return dir;
                return fallback;
            }
            catch { return fallback; }
        }

        internal static void TickSecondaryAim(ObjectBase host)
        {
            try
            {
                if (!DirectFlightState.IsActive || DirectFlightState.Heli == null || host == null) return;
                EnsureSelections(host);
                for (int i = 0; i < _sels.Count; i++)
                {
                    WeaponSystem sys = _sels[i].System;
                    if (sys is WeaponSystemGun gun)
                    {
                        Vector3 dir = DirectFlightFocus.TurretOrCameraDir(gun, host, out _);
                        dir = LeadDirToFocusUnit(gun, host, dir); // 第三人称无 Focus 也会自动取准星单位
                        AimGunVisual(gun, dir);
                        gun._solutionVector = dir;
                    }
                    else if (sys is WeaponSystemCIWS ciws)
                    {
                        // 炮管必须指向“弹道解算后的发射向量”，否则远处/下方目标会出现
                        // 炮管朝下、弹却向上飞（直接指向目标 vs 需要抬角的抛物线）。
                        // 仍用原版 alignToTarget 转底座+炮管，只是把目标点放到发射向量上。
                        Vector3 launch = CiwsLaunchDir(ciws, host);
                        Transform mount = ciws._vwp != null && ciws._vwp._mountObject != null
                            ? ciws._vwp._mountObject.transform : host.transform;
                        Vector3 alignPoint = mount.position + launch.normalized * 1000f;
                        ciws.alignToTarget(alignPoint, false, 0);
                    }
                }
            }
            catch { }
        }

        internal static void SelectBarSlot(int i)
        {
            try
            {
                if (!DirectFlightState.IsActive) return;
                ObjectBase host = DirectFlightState.Piloted;
                if (host == null) return;
                EnsureSelections(host);
                if (i < 0 || i >= _sels.Count || i == _idx) return;
                if (_sels[i].System is WeaponSystemCIWS) return; // CIWS 不可手动选
                StopActiveCiws();
                DirectFlightIr.ResetOnSwitch();
                DirectFlightNonIr.ResetOnSwitch();
                DirectFlightGroundSeeker.ResetOnSwitch();
                _surfArmed = false;
                _surfLocked = false;
                _idx = i;
                DirectFlightDebug.Info("DirectFlight: 弹药条选择 " + _sels[_idx].Name);
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 弹药条选择异常: " + e.Message); }
        }

        private static int AmmoRemainingOf(Sel sel)
        {
            try
            {
                if (sel.Hardpoint)
                {
                    int c = 0;
                    foreach (WeaponBase w in LoadedWeaponsForFile(sel.AmmoFile)) c++;
                    return c;
                }
                WeaponSystem sys = sel.System;
                if (sys == null) return -1;
                var am = sys._ammoForEngage;
                if (am == null || am._ap == null) return -1;
                string file = am._ap._ammunitionFileName;
                int loaded = sys.getLoadedAmmoCount(file);
                int magazine = sys.getMagazineAmmoCount(file);
                long total = (long)loaded + magazine;
                return total > int.MaxValue ? int.MaxValue : (int)total;
            }
            catch { return -1; }
        }

        /// <summary>飞机左上角 HUD：机炮名称 + 剩余弹药（多门时取第一门；2026-12-09 用户）。</summary>
        internal static string GunStatusLine()
        {
            try
            {
                if (!DirectFlightState.IsActive) return "";
                ObjectBase host = DirectFlightState.Piloted;
                if (host == null) return "";
                EnsureSelections(host);
                for (int i = 0; i < _sels.Count; i++)
                {
                    if (!(_sels[i].System is WeaponSystemCIWS ciws)) continue;
                    string name = ciws._vwp != null ? ciws._vwp._systemName : "GUN";
                    int left = -1;
                    try
                    {
                        var am = ciws._ammoForEngage;
                        if (am != null && am._ap != null)
                            left = ciws.getLoadedAmmoCount(am._ap._ammunitionFileName);
                    }
                    catch { }
                    return "GUN  " + (left >= 0 ? left.ToString() : "-") + "  " + name;
                }
            }
            catch { }
            return "";
        }

        /// <summary>当前所选武器显示名（不含序号/数量；直升机 HUD 用）。</summary>
        internal static string CurrentWeaponName()
        {
            try
            {
                if (!DirectFlightState.IsActive || _sels.Count == 0) return "-";
                ObjectBase host = DirectFlightState.Piloted;
                if (host != null) EnsureSelections(host);
                if (_sels.Count == 0) return "-";
                _idx = Mathf.Clamp(_idx, 0, _sels.Count - 1);
                return string.IsNullOrEmpty(_sels[_idx].Name) ? "-" : _sels[_idx].Name;
            }
            catch { return "-"; }
        }

        /// <summary>全部对空弹（AAM）剩余发数：按弹药文件去重后累加未发射物理弹。</summary>
        internal static int AirToAirRemaining()
        {
            try
            {
                if (!DirectFlightState.IsActive) return 0;
                ObjectBase host = DirectFlightState.Piloted;
                if (host == null) return 0;
                EnsureSelections(host);
                var seen = new System.Collections.Generic.HashSet<string>();
                int n = 0;
                for (int i = 0; i < _sels.Count; i++)
                {
                    Sel s = _sels[i];
                    if (!s.Hardpoint || !s.Aam || string.IsNullOrEmpty(s.AmmoFile)) continue;
                    if (!seen.Add(s.AmmoFile)) continue;
                    foreach (WeaponBase w in LoadedWeaponsForFile(s.AmmoFile)) n++;
                }
                return n;
            }
            catch { return 0; }
        }

        /// <summary>第一种对空弹名称（HUD 右侧 AAM 行用）。</summary>
        internal static string AirToAirName()
        {
            try
            {
                if (!DirectFlightState.IsActive) return "";
                ObjectBase host = DirectFlightState.Piloted;
                if (host == null) return "";
                EnsureSelections(host);
                for (int i = 0; i < _sels.Count; i++)
                    if (_sels[i].Hardpoint && _sels[i].Aam && !string.IsNullOrEmpty(_sels[i].Name))
                        return _sels[i].Name;
                return "";
            }
            catch { return ""; }
        }

        /// <summary>本机干扰弹（箔条/红外诱饵）剩余总数：_obp._chaffWeapons 各系统已装填+弹匣。</summary>
        internal static int ChaffRemaining(ObjectBase host)
        {
            try
            {
                if (host == null) return 0;
                if (_obpField == null) _obpField = AccessTools.Field(typeof(ObjectBase), "_obp");
                object obp = _obpField != null ? _obpField.GetValue(host) : null;
                if (obp == null) return 0;
                FieldInfo f = AccessTools.Field(obp.GetType(), "_chaffWeapons");
                var list = f != null ? f.GetValue(obp) as System.Collections.IEnumerable : null;
                if (list == null) return 0;
                int n = 0;
                foreach (object o in list)
                {
                    var cw = o as WeaponSystemChaff;
                    if (cw == null || cw._ammoInUse == null || cw._ammoInUse._ap == null) continue;
                    string file = cw._ammoInUse._ap._ammunitionFileName;
                    if (string.IsNullOrEmpty(file)) continue;
                    n += Mathf.Max(0, cw.getLoadedAmmoCount(file)) + Mathf.Max(0, cw.getMagazineAmmoCount(file));
                }
                return n;
            }
            catch { return 0; }
        }

        /// <summary>面板显示用：当前武器标签。</summary>
        internal static string CurrentLabel()
        {
            if (!DirectFlightState.IsActive || _sels.Count == 0) return "-";
            _idx = Mathf.Clamp(_idx, 0, _sels.Count - 1);
            return (_idx + 1) + "/" + _sels.Count + " " + _sels[_idx].Name;
        }

        /// <summary>当前选择是否为“直瞄开火”（枪炮/机炮 CIWS，非挂架）——弹道计算机/结算圆只对该类生效。</summary>
        internal static bool IsCurrentDirectFire()
        {
            if (!DirectFlightState.IsActive || _sels.Count == 0) return false;
            _idx = Mathf.Clamp(_idx, 0, _sels.Count - 1);
            return _sels[_idx].System is WeaponSystemGun || _sels[_idx].System is WeaponSystemCIWS;
        }

        /// <summary>可用的直瞄武器：优先当前选中（Gun/CIWS），否则退到第一门 CIWS（副武器，鼠标左键随时可开火）。
        /// 用于瞄准辅助/结算圆——CIWS 改为副武器后不再参与选择，但瞄准线必须仍然可用。</summary>
        internal static WeaponSystem DirectFireSystem()
        {
            try
            {
                if (_sels.Count == 0) return null;
                _idx = Mathf.Clamp(_idx, 0, _sels.Count - 1);
                WeaponSystem sel = _sels[_idx].System;
                if (sel is WeaponSystemGun || sel is WeaponSystemCIWS) return sel;
                for (int i = 0; i < _sels.Count; i++)
                    if (_sels[i].System is WeaponSystemCIWS) return _sels[i].System;
                for (int i = 0; i < _sels.Count; i++)
                    if (_sels[i].System is WeaponSystemGun) return _sels[i].System;
            }
            catch { }
            return null;
        }

        internal static bool HasDirectFireWeapon()
        {
            return DirectFlightState.IsActive && DirectFireSystem() != null;
        }

        /// <summary>有锁定 + 当前直瞄武器时给出弹道瞄准方向（HUD 结算圆用；无锁返回 false → 屏幕不画圈）。</summary>
        internal static bool TryBallisticAim(ObjectBase host, out Vector3 aimDir)
        {
            aimDir = Vector3.forward;
            if (!DirectFlightState.IsActive || host == null || host.transform == null) return false;
            ObjectBase tgt = DirectFlightState.Locked;
            if (tgt == null || tgt.transform == null || tgt.IsDestroyed) return false;
            EnsureSelections(host);
            if (!HasDirectFireWeapon()) return false;
            aimDir = BallisticDir(host); // 锁定：原版拦截公式提前点方向（失败回目标方向）
            return aimDir.sqrMagnitude > 0.0001f;
        }

        // ============================ 弹道计算机（txt#5） ============================

        /// <summary>当前开火方向（兼容旧调用）：拦截解出=提前点；否则兜底目标方向/机头（solved=false）。</summary>
        private static Vector3 BallisticDir(ObjectBase host)
        {
            return BallisticDirEx(host, out _);
        }

        /// <summary>拦截方向核心：solved=true 表示解出提前点（可靠瞄准），false=解算失败走了兜底（目标直线/机头）。
        /// 弹道环跳动根因（2026-09-06）：解算失败帧若跳去"目标直线"，目标近机头时视觉就是"往中心跳"，且 0.2s
        /// 采样成败交替 → 周期闪跳。因此调用方在失败时应保留上次成功提前点，而非直接用兜底方向。</summary>
        private static Vector3 BallisticDirEx(ObjectBase host, out bool solved)
        {
            return BallisticCore(host, out solved, out _);
        }

        /// <summary>拦截核心：solved=true 时返回提前方向并把 hitDist 置为"本机→拦截点(瞄准点)"距离（世界单位）；
        /// solved=false 返回兜底目标线方向、hitDist=0。Caller 用它驱动环心与射程判定。</summary>
        private static Vector3 BallisticCore(ObjectBase host, out bool solved, out float hitDist)
        {
            solved = false;
            hitDist = 0f;
            ObjectBase tgt = DirectFlightState.Locked;
            if (tgt == null || tgt.transform == null || tgt.IsDestroyed)
                return host.transform.forward;

            Vector3 muzzle = host.transform.position; // 近似炮口（机头）
            float roundSpeed = CurrentRoundSpeed();
            Vector3 tVel = SampleTargetVelocity(tgt);
            if (roundSpeed > 1f)
            {
                try
                {
                    var res = SeaPower.Utils.CalculateInterceptPosition(
                        muzzle, roundSpeed, tgt.transform.position, tVel,
                        false, -1f, float.NegativeInfinity);
                    if (res.Item2)
                    {
                        Vector3 d = res.Item1 - muzzle;
                        float dm = d.magnitude;
                        if (dm > 0.01f) { solved = true; hitDist = dm; return d / dm; }
                    }
                }
                catch { }
            }
            Vector3 dd = tgt.transform.position - muzzle;
            return dd.sqrMagnitude > 0.0001f ? dd.normalized : host.transform.forward;
        }

        // aim 0.2s 缓存（弹道解算抖动来自逐帧重算；2026-09-06 用户：0.2s 采样一次再平滑）
        private static float _cAimT = -10f;
        private static ObjectBase _cAimHost;
        private static ObjectBase _cAimLock;
        private static Vector3 _cAim;           // 0.2s 采样目标值
        private static bool _cAimSolved;        // 当前 _cAim 是否来自真实拦截解（false=兜底目标线）
        private static float _cAimSolveT = -10f; // 最近一次真实解出时刻（用于兜底超时，避免永久冻结旧提前点）
        private static Vector3 _cAimOut;        // 对外低通输出（消除 0.2s 阶跃→环/判定平滑）
        private static bool _aimOutOk;
        private static float _cAimDist;         // 本机→拦截点(瞄准点) 距离（世界单位；真实解出时更新，失败归 0）

        /// <summary>直瞄武器（机炮/CIWS）的"应指方向"：拦截解算 BallisticDirEx，**每 0.2s 采样缓存**。
        /// 解算环 / 自动瞄准判定 / 诊断共用同一 aim。
        /// 防跳（2026-09-06 用户"每 0.2s 往中心跳"根因）：拦截解算偶发失败若跳去"直指目标"兜底，目标近机头时视觉
        /// 就是回中心闪跳。故：解出→刷新提前点；解不出且有成功历史→**保留上次提前点**；无历史/久未解出(>0.7s)
        /// →才用兜底目标线跟随。对外再低通输出（Slerp k=6），消除刷新阶跃。</summary>
        internal static bool TryDirectFireAim(ObjectBase host, out Vector3 aimDir)
        {
            aimDir = host != null && host.transform != null ? host.transform.forward : Vector3.forward;
            try
            {
                if (!DirectFlightState.IsActive || host == null || host.transform == null) return false;
                ObjectBase tgt = DirectFlightState.Locked;
                if (tgt == null || tgt.transform == null || tgt.IsDestroyed) return false;
                float now = Time.unscaledTime;
                bool changed = !ReferenceEquals(_cAimHost, host) || !ReferenceEquals(_cAimLock, tgt);
                if (changed || now - _cAimT >= 0.2f)
                {
                    _cAimHost = host;
                    _cAimLock = tgt;
                    _cAimT = now;
                    EnsureSelections(host);
                    if (HasDirectFireWeapon())
                    {
                        Vector3 raw = BallisticCore(host, out bool solved, out float hitDist);
                        if (solved) { _cAim = raw; _cAimSolved = true; _cAimSolveT = now; _cAimDist = hitDist; }
                        else if (changed || !_cAimSolved || now - _cAimSolveT > 0.7f)
                        { _cAim = raw; _cAimSolved = false; _cAimDist = 0f; } // 换目标/无成功/久未解出 → 兜底目标线
                        // 否则：解算偶发失败 → 保留上次成功提前点（不跳中心）
                    }
                    else { _cAim = Vector3.zero; _cAimSolved = false; _cAimDist = 0f; }
                    if (_cAim.sqrMagnitude < 0.0001f) return false;
                }
                // 低通输出：换目标/首次直接取采样值（避免从旧角度长距离旋转），之后 Slerp 平滑收敛
                if (!_aimOutOk || changed)
                {
                    _cAimOut = _cAim;
                    _aimOutOk = true;
                }
                else
                {
                    float k = 1f - Mathf.Exp(-6f * Time.unscaledDeltaTime);
                    _cAimOut = Vector3.Slerp(_cAimOut, _cAim, k);
                }
                aimDir = _cAimOut;
                return aimDir.sqrMagnitude > 0.0001f;
            }
            catch { return false; }
        }

        /// <summary>当前直瞄是否处于真实拦截解（Lead 有效），及本机→瞄准点距离（世界单位；无解=0）。
        /// 2026-09-06 用户：CIWS/机炮锁定框"可射性"同导弹——量"本机→瞄准点"，用真实 CIWS 射程判定。</summary>
        internal static bool AimLeadValid() => _cAimSolved && _cAimDist > 0.001f;
        internal static float AimPointDistUnity() => _cAimDist;

        /// <summary>直瞄武器（CIWS/机炮）最大射程（世界单位）：优先当前弹药 _launchRangesInUnity.y
        /// （与导弹发射包线同一基准）；弹药无包线数据时反射 WeaponSystemCIWS._maxRangeSq/_maxAirGunRangeSq 兜底。
        /// 取不到返回 0（调用方视为不限制）。</summary>
        private static bool _ciwsMaxTried;
        private static FieldInfo _ciwsMaxSq;
        private static FieldInfo _ciwsAirSq;

        internal static float CurrentDirectFireMaxRangeUnity()
        {
            try
            {
                WeaponSystem sys = DirectFireSystem();
                AmmunitionParameters ap = AmmoOfSystem(sys);
                if (ap != null)
                {
                    float u = ap._launchRangesInUnity.y;
                    if (u > 1f) return u;
                }
                if (sys is WeaponSystemCIWS ciws)
                {
                    if (!_ciwsMaxTried)
                    {
                        _ciwsMaxTried = true;
                        Type t = ciws.GetType();
                        _ciwsMaxSq = AccessTools.Field(t, "_maxRangeSq");
                        _ciwsAirSq = AccessTools.Field(t, "_maxAirGunRangeSq");
                    }
                    float a = 0f, b = 0f;
                    object va = _ciwsMaxSq != null ? _ciwsMaxSq.GetValue(ciws) : null;
                    if (va is float fa) a = fa;
                    object vb = _ciwsAirSq != null ? _ciwsAirSq.GetValue(ciws) : null;
                    if (vb is float fb) b = fb;
                    float m = Mathf.Max(a, b);
                    if (m > 0.0001f) return Mathf.Sqrt(m);
                }
            }
            catch { }
            return 0f;
        }

        /// <summary>解算圆半径（度）：第一人称 1.5°、第三人称 0.75°（2026-12-10 直径减半）。
        /// 画圆与“圈内自动瞄准”的门限必须用同一个值，否则圈外也会吸附。</summary>
        internal static float DirectFireRingDeg()
        {
            try { return DirectFlightMoreCamera.IsFirstPerson() ? 1.5f : 0.75f; }
            catch { return 1.5f; }
        }

        /// <summary>目标是否落在齿轮容错圆内（2026-09-06 用户：圈内按住开火=自动打 AIM；圈外=直线射击）。
        /// 判定：机头与 aim 夹角 ≤ 当前解算圆半径（2026-12-10 与画圆同口径）。</summary>
        private static bool TargetInRing(ObjectBase host)
        {
            try
            {
                if (host == null || host.transform == null) return false;
                ObjectBase t = DirectFlightState.Locked;
                if (t == null || t.transform == null) return false;
                if ((t.transform.position - host.transform.position).magnitude
                    >= DirectFlightGeo.GunAimMaxUnity()) return false; // >4km 不自动 AIM，直线（2026-09-06）
                if (!TryDirectFireAim(host, out Vector3 aim)) return false;
                return Vector3.Angle(host.transform.forward, aim) <= DirectFireRingDeg();
            }
            catch { return false; }
        }

        /// <summary>某武器系统的最大射程（世界压缩单位）；取不到返 0=不限制。</summary>
        internal static float WeaponMaxRangeUnity(WeaponSystem ws)
        {
            try
            {
                if (ws == null) return 0f;
                var am = ws._ammoForEngage;
                if (am != null && am._ap != null)
                {
                    float u = am._ap._launchRangesInUnity.y;
                    if (u > 1f) return u;
                }
                if (ws is WeaponSystemCIWS ciws)
                {
                    var f1 = AccessTools.Field(typeof(WeaponSystemCIWS), "_maxRangeSq");
                    var f2 = AccessTools.Field(typeof(WeaponSystemCIWS), "_maxAirGunRangeSq");
                    float a = 0f, b = 0f;
                    object va = f1 != null ? f1.GetValue(ciws) : null;
                    if (va is float fa) a = fa;
                    object vb = f2 != null ? f2.GetValue(ciws) : null;
                    if (vb is float fb) b = fb;
                    float m = Mathf.Max(a, b);
                    if (m > 0.0001f) return Mathf.Sqrt(m);
                }
            }
            catch { }
            return 0f;
        }

        /// <summary>当前枪炮/机炮弹药初速（Unity 单位/秒）：先 AmmoParameters；机炮=CIWS 读 **CIWS._muzzleVelocityInUnity**
        /// （原版真实弹速，2026-09-06 修——不在 _ammoForEngage 上）。取不到 0。</summary>
        private static float CurrentRoundSpeed()
        {
            try
            {
                // 直瞄辅助始终按“实际可开机炮”取弹速：当前选中若是导弹/挂架，退到副武器 CIWS
                WeaponSystem sys = DirectFireSystem();
                AmmunitionParameters ap = AmmoOfSystem(sys);
                float v = ap != null ? ap._muzzleVelocityInUnity : 0f;
                if (v > 0.01f && v < 99999f) return v;
                if (sys is WeaponSystemCIWS ciws)
                {
                    if (_ciwsField == null) _ciwsField = FindFieldHierarchy(typeof(WeaponSystemCIWS), "_ciws");
                    object cs = _ciwsField == null ? null : _ciwsField.GetValue(ciws);
                    if (cs != null)
                    {
                        FieldInfo mf = FindFieldHierarchy(cs.GetType(), "_muzzleVelocityInUnity");
                        object mv = mf == null ? null : mf.GetValue(cs);
                        if (mv is float f && f > 0.01f && f < 99999f) return f;
                    }
                }
                return 0f;
            }
            catch { return 0f; }
        }

        /// <summary>当前选择(非挂架)武器弹药的 AmmunitionParameters：从 sys._ammoForEngage(Ammunition) 里
        /// 按“类型=AmmunitionParameters 的字段”取（机炮=CIWS 的参数不是 _ap，2026-09-06 修）。</summary>
        private static AmmunitionParameters CurrentAmmo()
        {
            if (_idx < 0 || _idx >= _sels.Count) return null;
            return AmmoOfSystem(_sels[_idx].System);
        }

        /// <summary>取某个武器系统当前装填弹药的参数（_ammoForEngage 在 WeaponSystem 基类；CIWS 的弹药参数不在 _ap 上）。</summary>
        private static AmmunitionParameters AmmoOfSystem(WeaponSystem sys)
        {
            if (sys == null) return null;
            try
            {
                // 沿基类找 _ammoForEngage（声明在 WeaponSystem 基类；FindField 不往上查，2026-09-06 修）
                if (_ammoForEngageField == null)
                    _ammoForEngageField = FindFieldHierarchy(sys.GetType(), "_ammoForEngage");
                object ammo = _ammoForEngageField == null ? null : _ammoForEngageField.GetValue(sys);
                if (ammo == null) return null;
                if (_apField == null) _apField = FindTypedField(ammo.GetType(), typeof(AmmunitionParameters));
                if (_apField != null)
                {
                    object v = _apField.GetValue(ammo);
                    if (v is AmmunitionParameters ap) return ap;
                }
                // 兜底：仍按 _ap 找
                FieldInfo f2 = FindFieldHierarchy(ammo.GetType(), "_ap");
                return f2 == null ? null : f2.GetValue(ammo) as AmmunitionParameters;
            }
            catch { return null; }
        }

        /// <summary>沿类型+基类查找字段（含 private；基类字段也能取到）。</summary>
        private static FieldInfo FindFieldHierarchy(Type t, string name)
        {
            for (Type tt = t; tt != null && tt != typeof(object); tt = tt.BaseType)
            {
                FieldInfo f = tt.GetField(name, BindingFlags.Instance | BindingFlags.Public
                    | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (f != null) return f;
            }
            return null;
        }

        /// <summary>在类型（含基类）里找第一个指定类型的实例字段（机炮参数字段名不固定）。</summary>
        private static FieldInfo FindTypedField(Type t, Type fieldType)
        {
            for (Type tt = t; tt != null && tt != typeof(object); tt = tt.BaseType)
            {
                foreach (FieldInfo f in tt.GetFields(BindingFlags.Instance | BindingFlags.Public
                    | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (f.FieldType == fieldType || fieldType.IsAssignableFrom(f.FieldType)) return f;
                }
            }
            return null;
        }

        /// <summary>锁定目标世界速度估计（位置差分 + 指数平滑；换目标重置）。</summary>
        private static Vector3 SampleTargetVelocity(ObjectBase t)
        {
            float now = Time.unscaledTime;
            if (!ReferenceEquals(_velObj, t))
            {
                _velObj = t; _velLast = t.transform.position; _velT = now; _velOut = Vector3.zero;
                return Vector3.zero;
            }
            float dt = now - _velT;
            if (dt < 0.06f || t.transform == null) return _velOut; // 采样窗加大，减少帧抖动
            Vector3 v = dt > 1e-5f ? (t.transform.position - _velLast) / dt : _velOut;
            if (v.sqrMagnitude > 2000f * 2000f) v = Vector3.zero; // 传送/换场景丢弃
            _velLast = t.transform.position;
            _velT = now;
            float a = 1f - Mathf.Exp(-5f * dt); // 时间基平滑（与帧率无关）
            _velOut = Vector3.Lerp(_velOut, v, a);
            return _velOut;
        }

        // ============================ 锁定后可射击性（原版拦截解算，每秒采样） ============================

        private static float _lockFireT = -10f;
        private static ObjectBase _lockFireTgt;
        private static bool _lockFire;

        /// <summary>雷达锁定目标当前可否射击：**原版拦截弹道解算**（弹丸速度×目标速度，能解得提前点=可射中），
        /// 每秒采样一次缓存。供锁定框样式（可射=闪烁框 / 不可=框+X）。导弹/挂架（导引武器无固定弹速）回退原版发射包线 min/max。</summary>
        internal static bool LockCanFire(ObjectBase host)
        {
            try
            {
                if (!DirectFlightState.IsActive || host == null || host.transform == null) return false;
                ObjectBase tgt = DirectFlightState.Locked;
                if (tgt == null || tgt.transform == null || tgt.IsDestroyed) return false;
                float now = Time.unscaledTime;
                if (ReferenceEquals(_lockFireTgt, tgt) && now - _lockFireT < 1f) return _lockFire;
                _lockFireT = now;
                _lockFireTgt = tgt;
                _lockFire = ComputeCanFire(host, tgt);
                return _lockFire;
            }
            catch { return false; }
        }

        private static bool ComputeCanFire(ObjectBase host, ObjectBase tgt)
        {
            try
            {
                EnsureSelections(host);
                if (tgt == null || tgt.transform == null) return false;

                // 直瞄（机炮 / CIWS —— 飞机机炮在游戏里是 CIWS）锁定框"可/不可射"同导弹：
                // 导弹按发射包线 min/max 距离判，机炮照这套只用"射程上限"，且距离取"本机→瞄准点(拦截点)"
                // （2026-09-06 用户口径）。取不到弹速/射程数据 → 默认可射（同导弹无包线时默认）。
                if (IsCurrentDirectFire())
                {
                    float spd = CurrentRoundSpeed();
                    if (spd <= 1f) return true; // 取不到弹速：交给原版随动开火，默认可射
                    float aimD = TryDirectFireAim(host, out _) ? AimPointDistUnity() : 0f;
                    float gunMax = CurrentDirectFireMaxRangeUnity();
                    if (gunMax <= 0.01f) return true; // 无射程数据：默认可射
                    if (aimD <= 0.001f) return false; // 暂无瞄准点距离：视为射程外
                    return aimD <= gunMax;            // 本机→瞄准点 在射程内 → 可射
                }

                // 挂架/导弹（导引武器无固定弹速，拦截解算不适配）：射程用**原版动态计算** MaxRangeRough
                // （=运动学结算，含本机速度/目标速度/规避目标假设；与 WeaponSystemLauncher/GetKinematicRange 同源）。
                // 2026-09-10 用户：射程不要静态 max range，要原版动态计算。最小射程仍用静态下限。
                AmmunitionParameters ap = CurrentSelAmmo();
                if (ap == null) return false;
                float minU = ap._launchRangesInUnity.x;
                float dist = (tgt.transform.position - host.transform.position).magnitude;
                if (dist < minU) return false;
                float maxU = ap.MaxRangeRough(host, tgt.transform.position, tgt._velocityVecInUnity, ap.AssumeEvasiveTarget(tgt));
                if (maxU <= 0.01f) return true; // 取不到动态射程：默认可射
                return dist <= maxU;
            }
            catch { return false; }
        }

        // ============================ CIWS / 机炮随动 ============================

        // ---- 0.8.7 直控 CIWS 自己扣弹（原版 0.2s tick 在直控下不可靠）----
        private static float _ciwsAmmoCarry;                 // 不足 1 发的余量（按射速累计）
        private static FieldInfo _ciwsRoundsTimerField;      // WeaponSystemCIWS._decreaseRoundsTimer（私有）
        // 曳光分级（2026-12-10 用户：按 RPM 与口径决定几发一根，由 mod 自己 Emit）：
        // 每门炮独立累计“已打出的发数”，够 N 发就 Emit 一颗曳光粒子。
        private static readonly Dictionary<WeaponSystemCIWS, float> _ciwsTracerCarry
            = new Dictionary<WeaponSystemCIWS, float>();
        private static readonly Dictionary<string, int> _ciwsTracerEveryCache
            = new Dictionary<string, int>();

        /// <summary>把原版 0.2s 扣弹 tick 的计时器推到现在，压住原版扣弹（本 mod 自己扣）。</summary>
        private static void SuppressVanillaCiwsAmmoTick(WeaponSystemCIWS ciws)
        {
            try
            {
                if (_ciwsRoundsTimerField == null)
                    _ciwsRoundsTimerField = AccessTools.Field(typeof(WeaponSystemCIWS), "_decreaseRoundsTimer");
                if (_ciwsRoundsTimerField != null)
                    _ciwsRoundsTimerField.SetValue(ciws, GameTime.missionElapsedTime);
            }
            catch { }
        }

        /// <summary>按 `_fireRatePerMinute` 连续扣弹（含不足 1 发的余量累计）。</summary>
        private static void TickOwnCiwsAmmo(WeaponSystemCIWS ciws)
        {
            try
            {
                if (ciws == null || ciws._ammoForEngage?._ap == null) return;
                int rate = ciws._fireRatePerMinute;
                if (rate <= 0) return;
                // 高时间压缩下限制单帧步长，避免一帧打空一整个弹箱
                float dt = Mathf.Clamp(GameTime.deltaTime, 0f, 0.1f);
                if (dt <= 0f) return;
                _ciwsAmmoCarry += (float)rate / 60f * dt;
                int rounds = (int)_ciwsAmmoCarry;
                if (rounds < 1) return;
                _ciwsAmmoCarry -= rounds;
                string file = ciws._ammoForEngage._ap._ammunitionFileName;
                int have = ciws.getLoadedAmmoCount(file);
                if (rounds > have) rounds = have;
                if (rounds <= 0) return;
                ciws.decreaseLoadedAmmoCount(file, rounds);

                // 曳光分级（2026-12-10 用户）：按口径 + RPM 决定“几发一根”，由 mod 自己 Emit。
                int every = CiwsTracerEvery(ciws);
                _ciwsTracerCarry.TryGetValue(ciws, out float carry);
                carry += rounds;
                int emit = 0;
                while (carry >= every) { carry -= every; emit++; }
                _ciwsTracerCarry[ciws] = carry;
                if (emit > 0) EmitCiwsTracers(ciws, emit);
            }
            catch { }
        }

        /// <summary>该炮几发一根曳光：口径定基础发数，RPM 修正；结果 clamp 1~10。</summary>
        private static int CiwsTracerEvery(WeaponSystemCIWS ws)
        {
            try
            {
                var ap = ws != null && ws._ammoForEngage != null ? ws._ammoForEngage._ap : null;
                if (ap == null) return 1;
                int rpm = ws._fireRatePerMinute > 0 ? ws._fireRatePerMinute : 600;
                string key = (ap._ammunitionFileName ?? "?") + "|" + rpm;
                if (_ciwsTracerEveryCache.TryGetValue(key, out int cached)) return cached;

                float cal = ParseCaliberMm(ap._ammunitionFileName);
                if (cal <= 0f) cal = EstimateCaliberMm(ap._massInKg);

                float baseN = cal >= 30f ? 2f
                            : cal >= 23f ? 3f
                            : cal >= 20f ? 4f
                            : cal >= 12.7f ? 5f
                            : 6f;
                float factor = rpm < 800 ? 0.6f
                             : rpm <= 1500 ? 1f
                             : rpm <= 3000 ? 1.25f
                             : 1.5f;
                int n = Mathf.Clamp(Mathf.RoundToInt(baseN * factor), 1, 10);
                _ciwsTracerEveryCache[key] = n;
                return n;
            }
            catch { return 1; }
        }

        private static float ParseCaliberMm(string name)
        {
            try
            {
                if (string.IsNullOrEmpty(name)) return 0f;
                var m = System.Text.RegularExpressions.Regex.Match(
                    name, @"(\d+(?:\.\d+)?)\s*mm", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (m.Success)
                {
                    float v;
                    if (float.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out v))
                        return v;
                }
            }
            catch { }
            return 0f;
        }

        /// <summary>文件名没写口径时的兜底：按弹重粗分档（kg）。</summary>
        private static float EstimateCaliberMm(float massKg)
        {
            if (massKg <= 0f) return 20f;
            if (massKg < 0.05f) return 12.7f;
            if (massKg < 0.2f) return 20f;
            if (massKg < 0.6f) return 25f;
            if (massKg < 1.2f) return 30f;
            return 37f;
        }

        /// <summary>标准正态 N(0,1)：`Utils.sampleGauss` 内部已 /3，这里乘 3 还原。</summary>
        private static float StdGauss()
        {
            return 3f * Utils.sampleGauss(Globals._rnd);
        }

        /// <summary>由 mod 往原版 "Tracers" 粒子流里 Emit 指定颗数的曳光粒子（位置/速度/寿命按本炮当前弹药）。</summary>
        private static void EmitCiwsTracers(WeaponSystemCIWS ws, int count)
        {
            try
            {
                if (ws == null || count <= 0) return;
                CIWS c = ws._ciws;
                var ap = ws._ammoForEngage != null ? ws._ammoForEngage._ap : null;
                if (c == null || c._gunObject == null || ap == null) return;
                ParticleSystem ps = TracerStreamPs(c);
                if (ps == null) return;
                if (!ps.isPlaying) ps.Play();

                Transform gun = c._gunObject.transform;
                Vector3 worldPos = gun.TransformPoint(c._effectPosition);
                float v = Mathf.Max(1f, ap._muzzleVelocityInUnity);

                // 2026-12-10 用户：按 CEP 给正态分布随机偏转角。
                // CEP（米，在最大射程处）→ 每轴 1σ 角 = CEP/R/1.1774；与游戏 CIWS 标定同口径，
                // 夹 0.3~10 mrad。视觉曳光只做散布，不改变实际伤害结算。
                float rangeM = ap._launchRangesInUnity.y * 67.200066f;
                if (ap._roundMaxDistance > 0f) rangeM = ap._roundMaxDistance * 67.200066f;
                rangeM = Mathf.Max(rangeM, 100f);
                float sigmaMrad = Mathf.Clamp(
                    ap._circularErrorProbable * 67.200066f / rangeM * 1000f / 1.1774f, 0.3f, 10f);
                float sigmaRad = sigmaMrad * 0.001f;
                // 2026-12-10 用户：偏转方向用高斯分布、偏转角度用正态分布。
                // 方向 = 横/纵两个标准高斯组成的方向向量（投影到炮口垂直面）；
                // 角度大小 = 单独一个标准正态 × σ，±3σ 截断。
                Vector2 d2 = new Vector2(StdGauss(), StdGauss());
                if (d2.sqrMagnitude < 1e-6f) d2 = Vector2.right;
                d2.Normalize();
                Vector3 perp = gun.right * d2.x + gun.up * d2.y;
                float angle = Mathf.Abs(StdGauss()) * sigmaRad;
                // 2026-12-10 用户：最大偏转角取小一半（3σ → 1.5σ）
                angle = Mathf.Min(angle, 1.5f * sigmaRad);
                Vector3 axis = Vector3.Cross(gun.forward, perp);
                Vector3 dir = axis.sqrMagnitude > 1e-8f
                    ? Quaternion.AngleAxis(angle * Mathf.Rad2Deg, axis.normalized) * gun.forward
                    : gun.forward;
                Vector3 worldVel = dir.normalized * v
                    + (ws._baseObject != null ? ws._baseObject._velocityVecInUnity : Vector3.zero);

                var main = ps.main;
                float life = ap._roundMaxDistance > 0f ? ap._roundMaxDistance / v : 12f;
                float size = main.startSize.constant;
                if (size <= 0f) size = main.startSize.constantMax;
                if (size <= 0f) size = 0.01f;
                Color32 col = main.startColor.color;
                bool world = main.simulationSpace == ParticleSystemSimulationSpace.World;

                ParticleSystem.EmitParams ep = default;
                ep.position = world ? worldPos : ps.transform.InverseTransformPoint(worldPos);
                ep.velocity = world ? worldVel : ps.transform.InverseTransformVector(worldVel);
                ep.startLifetime = life;
                ep.startSize = size;
                ep.startColor = col;
                ep.applyShapeToPosition = false;
                ps.Emit(ep, count);
            }
            catch { }
        }

        /// <summary>直升机机炮有炮塔时，转动炮管朝向 Focus/镜头中心（命中仍由弹丸结算）。</summary>
        private static void AimGunVisual(WeaponSystemGun gun, Vector3 dir)
        {
            try
            {
                if (gun == null || gun._barrels == null || dir.sqrMagnitude < 1e-6f) return;
                Quaternion q = Quaternion.LookRotation(dir.normalized, Vector3.up);
                foreach (var b in gun._barrels)
                    if (b != null && b._gunObject != null) b._gunObject.transform.rotation = q;
            }
            catch { }
        }

        private static void AimCiwsMount(WeaponSystemCIWS ciws, ObjectBase host, Vector3 dir)
        {
            try
            {
                if (_ciwsField == null) _ciwsField = FindField(typeof(WeaponSystemCIWS), "_ciws");
                object cs = _ciwsField == null ? null : _ciwsField.GetValue(ciws);
                if (cs == null) return;
                if (_gunObjField == null) _gunObjField = FindField(cs.GetType(), "_gunObject");
                if (!(_gunObjField != null && _gunObjField.GetValue(cs) is GameObject go)) return;
                Vector3 up = host != null && host.transform != null ? host.transform.up : Vector3.up;
                if (dir.sqrMagnitude > 0.0001f)
                    go.transform.rotation = Quaternion.LookRotation(dir, up);
            }
            catch { }
        }

        /// <summary>CIWS 弹药库是否还有弹（打空后不再抑制 burst，让原版自然停火；取不到返 true=不干预）。</summary>
        private static bool CiwsHasAmmo(WeaponSystemCIWS ciws)
        {
            try
            {
                var am = ciws._ammoForEngage;
                if (am == null || am._ap == null) return true;
                return ciws.getLoadedAmmoCount(am._ap._ammunitionFileName) > 0;
            }
            catch { return true; }
        }

        /// <summary>
        /// 喂新版 CIWS 弹道结算（2026-10-10；游戏 0.8.x 炮兵大改后 CiwsBallistics 模型）。
        ///
        /// 新版命中由原版 `OnFixedUpdate → ResolveFireTick()` 结算，只认两样：
        ///   `_isFiring`（本 mod 自己 StartFire）与 `_burstTarget`（要打谁）。炮口朝向、系统开合都不参与 →
        ///   本 mod 可以完全自己控制瞄准与扳机。
        ///
        /// **但 `_currentClosestTarget` 必须一直保持 null**：一置成目标，原版整条交战链就醒了 ——
        ///   `CheckTarget()` 会拿**原版自己的**射界判据（`targetIsInFiringArc`）复核目标，而本 mod 是硬转
        ///   炮口 + 自算拦截点，过不了原版判据 → `StopEngage()` → `StopFire()` + 清目标，每帧一次；
        ///   `FireAtTarget()` 也会提前 return / StopFire。
        /// 症状正是"解算圆套上目标后按开火没反应"（圈外注入 null 反而正常）。所以这里改成：
        ///   ① `_currentClosestTarget = null`、`_autoEngageTask = false`（原版交战链休眠）；
        ///   ② 直接填 `_burstTarget`（每帧补，防 StopFire 清空）；
        ///   ③ 填 `_trackedTarget`/`_trackStartTime` —— 新版用 `_initialTrackAge = now - _trackStartTime`
        ///      作解算成熟度，不喂则 sigma 永不收敛、几乎打不中；
        ///   ④ 按住期间清零 `_cycleRoundsFired` —— 新版有 volley 纪律，打满 `_volleyMaxRounds` 会强制
        ///      `StopFire()+StartVolleyCooldown()`（"barrels cooling"），与本 mod"按住即持续打"相冲。
        /// </summary>
        private static void FeedCiwsBallistics(WeaponSystemCIWS ciws, ObjectBase tgt, bool inRing, ObjectBase ringTgt, float ringAng)
        {
            try
            {
                if (_closestField == null)
                    _closestField = FindField(typeof(WeaponSystemCIWS), "_currentClosestTarget");
                if (_closestField != null) _closestField.SetValue(ciws, null);       // 关键：原版交战链休眠
                if (_autoEngageField == null)
                    _autoEngageField = FindField(typeof(WeaponSystemCIWS), "_autoEngageTask");
                if (_autoEngageField != null) _autoEngageField.SetValue(ciws, false); // 同上

                if (tgt == null) { CiwsDiag(ciws, null, inRing, ringTgt, ringAng); return; }

                if (_trackedField == null) _trackedField = FindField(typeof(WeaponSystemCIWS), "_trackedTarget");
                if (_trackStartField == null) _trackStartField = FindField(typeof(WeaponSystemCIWS), "_trackStartTime");
                if (_trackedField != null && !ReferenceEquals(_trackedField.GetValue(ciws), tgt))
                {
                    _trackedField.SetValue(ciws, tgt);                               // 换目标 → 跟踪计时从头
                    if (_trackStartField != null) _trackStartField.SetValue(ciws, GameTime.missionElapsedTime);
                }

                if (_burstField == null) _burstField = FindField(typeof(WeaponSystemCIWS), "_burstTarget");
                if (_burstField != null) _burstField.SetValue(ciws, tgt);            // 每帧补，防 StopFire 清空

                if (_cycleRoundsField == null) _cycleRoundsField = FindField(typeof(WeaponSystemCIWS), "_cycleRoundsFired");
                if (_cycleRoundsField != null) _cycleRoundsField.SetValue(ciws, 0f); // 压制 volley 强制冷却

                CiwsDiag(ciws, tgt, inRing, ringTgt, ringAng);
            }
            catch { }
        }

        /// <summary>
        /// 2026-11-09 用户：机炮改用实体弹丸碰撞后，原版 CIWS 只保留“扳机 + 曳光发射器”作用。
        /// 每帧清空目标注入，使 ResolveFireTick 因 `_burstTarget == null` 直接 return，概率命中模型不结算；
        /// 同时保持交战链休眠、压制 volley 冷却，连发手感不变。
        /// 实际命中/伤害见 DirectFlightPatches.cs → CIWS.ProcessCollision Prefix。
        /// </summary>
        private static void SleepVanillaCiwsTargeting(WeaponSystemCIWS ciws)
        {
            try
            {
                if (_closestField == null)
                    _closestField = FindField(typeof(WeaponSystemCIWS), "_currentClosestTarget");
                if (_closestField != null) _closestField.SetValue(ciws, null);
                if (_autoEngageField == null)
                    _autoEngageField = FindField(typeof(WeaponSystemCIWS), "_autoEngageTask");
                if (_autoEngageField != null) _autoEngageField.SetValue(ciws, false);
                if (_burstField == null)
                    _burstField = FindField(typeof(WeaponSystemCIWS), "_burstTarget");
                if (_burstField != null) _burstField.SetValue(ciws, null);
                if (_trackedField == null)
                    _trackedField = FindField(typeof(WeaponSystemCIWS), "_trackedTarget");
                if (_trackedField != null) _trackedField.SetValue(ciws, null);
                if (_cycleRoundsField == null)
                    _cycleRoundsField = FindField(typeof(WeaponSystemCIWS), "_cycleRoundsFired");
                if (_cycleRoundsField != null) _cycleRoundsField.SetValue(ciws, 0f);
            }
            catch { }
        }

        // ---- 直控期间放宽原版 CIWS 转速门 ----
        // 原版 `_canTrack = (视线角速度 + 目标规避度) <= max(10, _vwp._horizontalDegreesPerSecond)`，
        // 不满足 → ResolveFireTick 直接 return，**一颗子弹的伤害都不结算**（只记 untracked 日志）。
        // 飞机机炮 slew 常只有 30~60°/s（甚至 ini 缺省 30），高速交汇时视线角速度动辄超 30°/s →
        // 玩家自己把机头套准了，游戏仍判"打不中"。_vwp 是每武器实例独有（Explore 已核实非共享），
        // 所以这里直接在直控开火期间把该实例的转速抬到 180°/s，松手/退出驾驶立刻还原。
        private static WeaponSystemCIWS _ciwsSlewSys;
        private static float _ciwsSlewOrig;
        private const float DirectCiwsSlewDegS = 180f;
        /// <summary>圈外仍把目标喂给原版结算的锥角（机头 ±该角度内 = "大致瞄准"）。
        /// 结算圆的出现条件也用它：目标出锥就不显示。</summary>
        internal const float DirectFireConeDeg = 20f;

        private static void ForceCiwsSlew(WeaponSystemCIWS ciws)
        {
            try
            {
                if (ciws == null || ciws._vwp == null) return;
                if (_ciwsSlewSys != ciws)
                {
                    RestoreCiwsSlew();
                    _ciwsSlewSys = ciws;
                    _ciwsSlewOrig = ciws._vwp._horizontalDegreesPerSecond;
                }
                ciws._vwp._horizontalDegreesPerSecond = DirectCiwsSlewDegS;
            }
            catch { }
        }

        private static void RestoreCiwsSlew()
        {
            try
            {
                if (_ciwsSlewSys != null && _ciwsSlewSys._vwp != null)
                    _ciwsSlewSys._vwp._horizontalDegreesPerSecond = _ciwsSlewOrig;
            }
            catch { }
            _ciwsSlewSys = null;
        }

        // ---- 直控期间把 CIWS 拦截概率 ×2（2026-10-11 用户："问题在于概率结算 → 把接管的 ciws 概率 ×1.7 倍"，后改 ×2）----
        // 概率的落点是 ini 的 `MissileInterceptChance` / `AircraftInterceptChance`：新版把这两个值换算成
        // 火力控制 sigma（`CiwsBallistics.CalibrateSigmaFcs(authoredPct)`，`EnsureCalibrated` 里做一次、结果
        // 缓存在 `_sigmaFcsMissileMrad` / `_sigmaFcsAircraftMrad`，之后只在 <0 时重算）。所以改概率后必须
        // **把 sigma 重置成 -1** 才会重新标定。负值（=-1 = "不适用"，如机炮不反导）不乘。
        private const float DirectCiwsChanceMult = 2f;
        private static WeaponSystemCIWS _ciwsChanceSys;
        private static float _ciwsChanceMissileOrig;
        private static float _ciwsChanceAircraftOrig;

        private static void BoostCiwsChance(WeaponSystemCIWS ciws)
        {
            try
            {
                if (ciws == null || _ciwsChanceSys == ciws) return;   // 同一门炮只做一次（别每帧重置 sigma → 日志刷屏）
                RestoreCiwsChance();
                _ciwsChanceSys = ciws;
                _ciwsChanceMissileOrig = ciws._missileInterceptChance;
                _ciwsChanceAircraftOrig = ciws._aircraftInterceptChance;
                ciws._missileInterceptChance = _ciwsChanceMissileOrig > 0f
                    ? _ciwsChanceMissileOrig * DirectCiwsChanceMult : _ciwsChanceMissileOrig;
                ciws._aircraftInterceptChance = _ciwsChanceAircraftOrig > 0f
                    ? _ciwsChanceAircraftOrig * DirectCiwsChanceMult : _ciwsChanceAircraftOrig;
                ResetCiwsCalibration(ciws);
                DirectFlightDebug.Info(string.Format(
                    "DirectFlight: CIWS 拦截概率 ×{0}（导弹 {1}→{2}%，飞机 {3}→{4}%），重新标定",
                    DirectCiwsChanceMult, _ciwsChanceMissileOrig, ciws._missileInterceptChance,
                    _ciwsChanceAircraftOrig, ciws._aircraftInterceptChance));
            }
            catch { }
        }

        private static void RestoreCiwsChance()
        {
            try
            {
                if (_ciwsChanceSys != null)
                {
                    _ciwsChanceSys._missileInterceptChance = _ciwsChanceMissileOrig;
                    _ciwsChanceSys._aircraftInterceptChance = _ciwsChanceAircraftOrig;
                    ResetCiwsCalibration(_ciwsChanceSys);
                }
            }
            catch { }
            _ciwsChanceSys = null;
        }

        /// <summary>把标定结果清空（`-1`）→ 下一物理帧 `EnsureCalibrated` 按当前概率重算 sigma。</summary>
        private static void ResetCiwsCalibration(WeaponSystemCIWS ciws)
        {
            try
            {
                if (_sigmaFcsField == null) _sigmaFcsField = FindField(typeof(WeaponSystemCIWS), "_sigmaFcsMissileMrad");
                if (_sigmaFcsField != null) _sigmaFcsField.SetValue(ciws, -1f);
            }
            catch { }
        }

        /// <summary>诊断：按住开火时每秒打一行关键状态（debug.ini Enabled=1 才写）。
        /// 圈外（tgt==null）也打 —— 那时原版 ResolveFireTick 因 `_burstTarget==null` 直接 return，一颗子弹都不结算。</summary>
        private static double _ciwsDiagNext;
        private static void CiwsDiag(WeaponSystemCIWS ciws, ObjectBase tgt, bool inRing, ObjectBase ringTgt, float ringAng)
        {
            if (!DirectFlightDebug.Enabled) return;
            if (GameTime.missionElapsedTime < _ciwsDiagNext) return;
            _ciwsDiagNext = GameTime.missionElapsedTime + 1f;
            try
            {
                if (_sigmaFcsField == null) _sigmaFcsField = FindField(typeof(WeaponSystemCIWS), "_sigmaFcsMissileMrad");
                if (_sigmaAirField == null) _sigmaAirField = FindField(typeof(WeaponSystemCIWS), "_sigmaFcsAircraftMrad");
                if (_ammoEngageField == null) _ammoEngageField = FindField(typeof(WeaponSystemCIWS), "_ammoForEngage");
                if (_maxRangeSqField == null) _maxRangeSqField = FindField(typeof(WeaponSystemCIWS), "_maxRangeSq");
                if (_burstField == null) _burstField = FindField(typeof(WeaponSystemCIWS), "_burstTarget");
                if (_trackedField == null) _trackedField = FindField(typeof(WeaponSystemCIWS), "_trackedTarget");
                if (_cycleRoundsField == null) _cycleRoundsField = FindField(typeof(WeaponSystemCIWS), "_cycleRoundsFired");
                object burst = _burstField?.GetValue(ciws);
                object tracked = _trackedField?.GetValue(ciws);
                object cycle = _cycleRoundsField?.GetValue(ciws);
                Vector3 mp = ciws._mountObject != null ? ciws._mountObject.transform.position : Vector3.zero;
                float angRate = -1f;
                float ev = -1f;
                ObjectBase rt = ringTgt;
                if (rt != null && rt.transform != null)
                {
                    angRate = CiwsBallistics.AngularRateDegS(mp, ciws._baseObject._velocityVecInUnity,
                        rt.transform.position, rt._velocityVecInUnity);
                    try { ev = CiwsBallistics.GetDurability(rt)._evasiveness; } catch { }
                }
                float slew = ciws._vwp != null ? ciws._vwp._horizontalDegreesPerSecond : 0f;
                float slewMax = Mathf.Max(10f, slew);
                DirectFlightDebug.Diag(string.Format(
                    "CIWS diag: inRing={0} ringAng={1:0.#}° lock={2} firing={3} ammo={4} fed={5} tracked={6} cycle={7} "
                    + "angRate={8:0.#}°/s evade={9:0.#}° slew={10:0.#}°/s slewMax={11:0.#}° canTrack={12} "
                    + "sigmaM={13} sigmaA={14} ammoRef={15} maxRangeSq={16} chanceA={17}",
                    inRing, ringAng, rt != null, ciws._isFiring, CiwsHasAmmo(ciws),
                    burst != null, tracked != null, cycle,
                    angRate, ev, slew, slewMax, (angRate >= 0f && angRate + Mathf.Max(0f, ev) <= slewMax),
                    _sigmaFcsField?.GetValue(ciws), _sigmaAirField?.GetValue(ciws),
                    _ammoEngageField?.GetValue(ciws) != null, _maxRangeSqField?.GetValue(ciws),
                    ciws._aircraftInterceptChance));
            }
            catch { }
        }

        /// <summary>停当前激活 CIWS：StopFire + 清注入（目标/弹道喂料）。</summary>
        private static void StopActiveCiws()
        {
            RestoreCiwsSlew();   // 直控放宽的转速先还原（即使 _activeCiws 已空）
            RestoreCiwsChance(); // 直控 ×1.7 的拦截概率同样还原（并重标定回原 sigma）
            _ciwsAmmoCarry = 0f;
            _ciwsTracerCarry.Clear(); // 新一轮连射，曳光“几发一根”计数从头
            // 物理 CIWS 不走 StartFire/_activeCiws，松开时也要逐个 stopFire
            try
            {
                if (_sels != null)
                    for (int i = 0; i < _sels.Count; i++)
                    {
                        if (!(_sels[i].System is WeaponSystemCIWS pc)) continue;
                        StopCiwsMuzzle(pc._ciws);
                        try { pc._isFiring = false; } catch { }
                    }
            }
            catch { }
            if (_activeCiws == null) return;
            try { _activeCiws.StopFire(); } catch { }
            try
            {
                if (_closestField == null)
                    _closestField = FindField(typeof(WeaponSystemCIWS), "_currentClosestTarget");
                if (_closestField != null) _closestField.SetValue(_activeCiws, null);
                if (_autoEngageField == null)
                    _autoEngageField = FindField(typeof(WeaponSystemCIWS), "_autoEngageTask");
                if (_autoEngageField != null) _autoEngageField.SetValue(_activeCiws, false);
                if (_burstField == null)
                    _burstField = FindField(typeof(WeaponSystemCIWS), "_burstTarget");
                if (_burstField != null) _burstField.SetValue(_activeCiws, null);
                if (_trackedField == null)
                    _trackedField = FindField(typeof(WeaponSystemCIWS), "_trackedTarget");
                if (_trackedField != null) _trackedField.SetValue(_activeCiws, null);
            }
            catch { }
            _activeCiws = null;
        }

        // ============================ 选择列表 ============================

        /// <summary>枚举宿主武器系统建选择列表（每架机建一次；发射后挂架武器已从列表移除）。</summary>
        // 进驾驶 2s 后再重建 1 次（等挂架/发射箱装好弹；用户 2026-12-05）
        private static int _rebuildLeft;
        private static float _nextRebuildAt;

        private static void EnsureSelections(ObjectBase host)
        {
            if (host == null) return;
            bool same = _host == host && _sels.Count > 0;
            if (same)
            {
                if (_rebuildLeft <= 0 || Time.unscaledTime < _nextRebuildAt) return;
            }
            else
            {
                if (_host != host) StopActiveCiws();
                _rebuildLeft = 1;
                _nextRebuildAt = Time.unscaledTime + 2f;
            }
            int keepIdx = _idx;
            _host = host;
            _sels.Clear();
            _ammoOwners.Clear();
            _loggedNone = false;
            try
            {
                if (_obpField == null) _obpField = AccessTools.Field(typeof(ObjectBase), "_obp");
                if (_obpField == null) return;
                object obp = _obpField.GetValue(host);
                if (obp == null) return;
                if (_weaponSystemsField == null)
                    _weaponSystemsField = AccessTools.Field(obp.GetType(), "_weaponSystems");
                if (_weaponSystemsField == null) return;
                if (!(_weaponSystemsField.GetValue(obp) is List<WeaponSystem> list)) return;

                var detail = new System.Text.StringBuilder();
                foreach (WeaponSystem sys in list)
                {
                    if (sys == null) continue;
                    if (sys is WeaponSystemHardpoint || sys is WeaponSystemLauncher)
                    {
                        _ammoOwners.Add(sys);
                        AddSystemWeaponSelections(sys); // 同弹药跨系统去重合并
                        detail.Append(sys.GetType().Name).Append('(').Append(SystemName(sys)).Append(":w=")
                              .Append(CountLoaded(sys)).Append(") ");
                    }
                    else if (sys is WeaponSystemGun || sys is WeaponSystemCIWS)
                    {
                        _sels.Add(new Sel { System = sys, Hardpoint = false, AmmoFile = null, Name = SystemName(sys) });
                        detail.Append(sys.GetType().Name).Append('(').Append(SystemName(sys)).Append(") ");
                    }
                    // Launcher（飞机导弹发射箱，如 F-22 侧弹舱 AIM-9M）：已被上方装弹来源分支读入
                }
                _idx = same && _sels.Count > 0 ? Mathf.Clamp(keepIdx, 0, _sels.Count - 1) : 0;
                // 初始/重建时不要把 CIWS 选为主武器（CIWS 只作 Mouse0 副武器）
                if (_sels.Count > 0 && _sels[_idx].System is WeaponSystemCIWS)
                {
                    for (int k = 0; k < _sels.Count; k++)
                        if (!(_sels[k].System is WeaponSystemCIWS)) { _idx = k; break; }
                }
                DirectFlightDebug.Info("DirectFlight: 武器收集 系统=" + list.Count + " 选项=" + _sels.Count + " | " + detail);
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 收集武器异常: " + e);
            }
            _rebuildLeft--;
            _nextRebuildAt = Time.unscaledTime + 2f;
        }

        private static int CountLoaded(WeaponSystem sys)
        {
            int n = 0;
            try
            {
                if (sys is WeaponSystemHardpoint hp && hp._weapons != null)
                    foreach (var w in hp._weapons) if (w != null && !w.isLaunched()) n++;
                else if (sys is WeaponSystemLauncher l && l._containers != null)
                    foreach (var c in l._containers)
                        if (c != null && c._weapons != null)
                            foreach (var x in c._weapons) if (x != null && !x.isLaunched()) n++;
            }
            catch { }
            return n;
        }

        /// <summary>按“弹药文件”加一项并跨所有装弹来源系统(Hardpoint/Launcher)去重合并：
        /// 如 F-22 左右侧弹舱同装 usn_aim-9m → 只出现一项 AIM-9M（发完一侧自动找另一侧）。</summary>
        private static void AddSystemWeaponSelections(WeaponSystem sys)
        {
            foreach (WeaponBase w in LoadedWeaponsOf(sys))
            {
                if (w == null || w.isLaunched()) continue;
                AmmunitionParameters ap = Ammo(w);
                if (ap == null) continue;
                string file = ap._ammunitionFileName;
                if (string.IsNullOrEmpty(file)) continue;
                string disp = ap._displayedName;
                if (string.IsNullOrEmpty(disp)) disp = file;
                bool dup = false;
                for (int i = 0; i < _sels.Count; i++)
                {
                    Sel s = _sels[i];
                    if (s.Hardpoint && s.AmmoFile == file) { dup = true; break; } // 同弹药全局合并（不按 ReferenceEquals 系统）
                }
                if (dup) continue;
                _sels.Add(new Sel { System = sys, Hardpoint = true, AmmoFile = file, Name = disp,
                                    Aam = IsAamWeapon(w, ap) });
            }
        }

        /// <summary>遍历 WeaponSystem 内的物理装弹（未打光与否由调用方判）：
        /// 挂架=hp._weapons；导弹发射箱(WeaponSystemLauncher)=各 WeaponContainer._weapons。</summary>
        private static IEnumerable<WeaponBase> LoadedWeaponsOf(WeaponSystem sys)
        {
            if (sys is WeaponSystemHardpoint hp)
            {
                if (hp._weapons != null)
                    foreach (WeaponBase w in hp._weapons) yield return w;
            }
            else if (sys is WeaponSystemLauncher)
            {
                if (sys._containers != null)
                    foreach (WeaponContainer c in sys._containers)
                    {
                        if (c == null || c._weapons == null) continue;
                        foreach (WeaponBase w in c._weapons) yield return w;
                    }
            }
        }

        /// <summary>跨所有装弹来源系统(Hardpoint/Launcher)枚举某弹药的未发射物理弹（合并弹药后找弹用）。</summary>
        private static IEnumerable<WeaponBase> LoadedWeaponsForFile(string file)
        {
            if (string.IsNullOrEmpty(file)) yield break;
            foreach (WeaponSystem sys in _ammoOwners)
            {
                if (sys == null) continue;
                foreach (WeaponBase w in LoadedWeaponsOf(sys))
                {
                    if (w == null || w.isLaunched()) continue;
                    AmmunitionParameters ap = Ammo(w);
                    if (ap != null && ap._ammunitionFileName == file) yield return w;
                }
            }
        }

        /// <summary>在全部装弹来源里找某弹药第一颗未发射物理弹，带出来源系统/所在容器（发完一个来源自动找下一个）。</summary>
        private static WeaponBase FirstLoadedForFile(string file, out WeaponSystem ownerSys, out WeaponContainer container)
        {
            ownerSys = null;
            container = null;
            if (string.IsNullOrEmpty(file)) return null;
            foreach (WeaponSystem sys in _ammoOwners)
            {
                if (sys == null) continue;
                if (sys is WeaponSystemLauncher)
                {
                    WeaponBase w = FindLoadedInLauncher(sys, file, out WeaponContainer c);
                    if (w != null) { ownerSys = sys; container = c; return w; }
                }
                else
                {
                    WeaponBase w = FindLoaded(sys, file);
                    if (w != null) { ownerSys = sys; return w; }
                }
            }
            return null;
        }

        /// <summary>对当前弹药（挂架/发射箱合并项）发射一发（照 3PAC FireHardpoint 低层路径，不依赖原版 AI 命令）。</summary>
        private static void FireHardpoint(Sel sel, ObjectBase host)
        {
            if (string.IsNullOrEmpty(sel.AmmoFile)) return;
            // 合并弹药：同一弹药可装在多个来源系统（如 F-22 左右侧舱同装 AIM-9M），从仍有装弹的系统取一颗发
            WeaponBase w = FirstLoadedForFile(sel.AmmoFile, out WeaponSystem ownerSys, out WeaponContainer laContainer);
            if (w == null)
            {
                DirectFlightDebug.Info("DirectFlight: " + sel.Name + " 无装弹（已打光？）");
                return;
            }
            if (w.isLaunched()) return;
            WeaponSystem sys = ownerSys;              // 本次实际发射来源（合并后可能不是 sel.System）
            WeaponSystemHardpoint hp = sys as WeaponSystemHardpoint; // 挂架：走 _weapons+计数；发射箱：走容器

            // 上一次开火指令的弹还在等开舱动画：忽略重复按压，避免一次按压排队两发
            if (HasPendingForAmmo(sel.AmmoFile) || HasPendingForSys(sys)) return;

            // 移动平台初速（照 3PAC）：设 w._moveOfLaunchPlatform = 平台速度沿机头
            try
            {
                if (_movePlatformField == null)
                    _movePlatformField = FindField(w.GetType(), "_moveOfLaunchPlatform");
                if (_movePlatformField != null)
                {
                    float vel = host.getVelocityInUnity(); // 返回速率（标量），乘机头方向得初速向量
                    Vector3 fwd = host.getRootGameObject().transform.forward;
                    _movePlatformField.SetValue(w, fwd * vel);
                }
            }
            catch { }

            ObjectBase tgt;
            Vector3 aim;
            bool isBomb = w is Bomb;
            bool isIr = false;
            AmmunitionParameters ap0 = Ammo(w);
            // 副油箱：原版 DropFueltanks 的投放落点就是本机位置；mod 不能再喂 CCIP 远点，
            // 否则 Bomb.Container_Launch 会按“本机→远点”距离放大随机偏差速度，油箱会乱飞（2026-12-10 用户）。
            bool isFuelTank = ap0 != null
                && (ap0._type == Ammunition.Type.Fueltank || ap0._subType == Ammunition.Type.Fueltank);
            bool isRocket = !isBomb && ap0 != null && ap0._type == Ammunition.Type.AerialRocket; // 空射火箭：不进锁定状态机（2026-09-08 用户）
            bool isLaser = ap0 != null && ap0._guidanceType == AmmunitionParameters.GuidanceType.LaserHoming;
            bool isAam = IsAamWeapon(w, ap0);
            bool unlockAam = false; // 非IR雷达弹无锁定开火（机头正前方 5km 目标点），2026-09-07 用户
            bool focusGuided = false; // 直升机：发射时用 Focus（地面 mod 式）还是 Mouse4/飞机锁定（2026-12-06 用户）

            // Focus 存在 → 非 AAM 的制导武器走地面 mod 式：目标=Focus 单位/点。
            // AAM 永远走飞机逻辑（用户：AAM 除外，一直使用飞机）。
            // 制导导弹：没有 Focus 也允许直接发射，目标取当前准星视线点；
            // 激光类始终用光学镜头对准的位置（不是 Focus 点）。都要过发射角度门控。
            bool guidedFocus = IsFocusGuided(ap0, isBomb, isRocket);
            bool guidedMissile = ap0 != null && ap0._type == Ammunition.Type.Missile && guidedFocus;
            bool focusSource = DirectFlightFocus.Valid || guidedMissile;
            bool isLaserWeapon = ap0 != null
                && ap0._guidanceType == AmmunitionParameters.GuidanceType.LaserHoming;
            // 直升机对地 IR/TV/雷达弹：先用地面 mod 式导引头锁定，R 再发射
            bool groundSeekerWeapon = DirectFlightState.Heli != null
                && DirectFlightGroundSeeker.IsGroundSeekerWeapon(ap0);
            if (groundSeekerWeapon)
            {
                ObjectBase gsTgt;
                Vector3 gsAim;
                if (!DirectFlightGroundSeeker.TryGetLocked(out gsTgt, out gsAim))
                {
                    DirectFlightDebug.Info("DirectFlight: 对地导弹需先按 R 搜索/锁定导引头，再按 B 发射");
                    return;
                }
                focusGuided = true;
                tgt = gsTgt;
                aim = gsAim;
                DirectFlightDebug.Info("DirectFlight: 对地导引头发射 " + sel.Name);
            }
            else if (DirectFlightState.Heli != null && !isAam && focusSource && guidedFocus)
            {
                // 发射射界：内层 ±13°（投影在光学限界显示上）；超出禁止发射
                if (!DirectFlightFocus.InLaunchLimits(host))
                {
                    DirectFlightDebug.Info("DirectFlight: 超出 Focus 发射射界（内层 ±13°），禁止发射");
                    return;
                }
                focusGuided = true;
                if (isLaserWeapon)
                {
                    // 激光：瞄光学准星；准星稍高时按容差吸附附近车体（车体位置，而不是后面地面点）
                    ObjectBase lu;
                    aim = LaserAimPoint(host, out lu);
                    tgt = isBomb ? lu : null;
                }
                else if (DirectFlightFocus.Valid)
                {
                    tgt = DirectFlightFocus.Unit;
                    aim = DirectFlightFocus.WorldPos;
                }
                else
                {
                    tgt = null;
                    aim = DirectFlightOpticalCamera.CurrentAimPoint(DirectFlightState.Heli);
                }
                DirectFlightDebug.Info("DirectFlight: Focus 制导发射 " + sel.Name
                    + "（" + (tgt != null ? "单位" : (isLaserWeapon ? "光学视点" : "视线点")) + "）");
            }
            else if (isFuelTank)
            {
                // 副油箱：不瞄准、不 CCIP，落点=本机位置（与原版 DropFueltanks 一致）。
                // Bomb 对 Fueltank 不做制导，释放后按自身重力和平台初速自由落体。
                tgt = null;
                aim = host.transform.position;
                DirectFlightDebug.Info("DirectFlight: 副油箱投放（自由落体） " + sel.Name);
            }
            else if (isBomb && isLaser)
            {
                // 激光制导炸弹（2026-09-07 桥接原版激光逻辑）：需通用锁定目标；AutoPaintLaser 每帧用主机激光照射该目标
                ObjectBase lt = DirectFlightState.Locked;
                if (lt == null || lt.transform == null || lt.IsDestroyed)
                {
                    DirectFlightDebug.Info("DirectFlight: 激光制导炸弹需先锁定目标（T 循环 / 头瞄）才能投");
                    return;
                }
                tgt = lt;
                aim = lt.transform.position;
            }
            else if (isBomb)
            {
                if (ap0 != null && ap0._guidanceType == AmmunitionParameters.GuidanceType.TVHoming)
                {
                    // 电视制导炸弹（2026-09-08 用户：CCRP 对所有炸弹生效，含需锁定的 TV）：按绿框目标投放
                    ObjectBase lt = DirectFlightState.Locked;
                    if (lt == null || lt.transform == null || lt.IsDestroyed)
                    {
                        DirectFlightDebug.Info("DirectFlight: 电视制导炸弹需先锁定目标（T 循环 / 头瞄）才能投");
                        return;
                    }
                    tgt = lt;
                    aim = lt.transform.position;
                }
                else
                {
                    // 炸弹：3PAC CCIP —— 连续计算自由落体落点投放（不依赖锁定，瞄准靠驾驶使落点对上目标）
                    if (TryPredictBombImpact(host, Ammo(w), out aim))
                        DirectFlightDebug.Info("DirectFlight: CCIP 投放 " + sel.Name);
                    else
                        aim = host.transform.position + host.transform.forward * 3000f; // 预测失败兜底：机头正前方
                    tgt = null;
                }
            }
            else if (isRocket)
            {
                // 空射火箭：不进锁定状态机；火箭弹道计算机算出目标点并**写给这发火箭**（UnguidedRocket 直飞该拦截点），2026-09-08 用户
                if (TryPredictRocketImpactTimed(host, ap0, out aim, out _))
                    DirectFlightDebug.Info("DirectFlight: 火箭·按弹道目标点发射 " + sel.Name);
                else
                    aim = host.transform.position + host.transform.forward * 3000f; // 无解兜底：机头正前方
                tgt = null;
            }
            else
            {
                AmmunitionParameters ap = Ammo(w);
                isIr = IsAirToAirIrAmmo(ap); // 仅对空 IR 走空空三态；对海/对地 IRHoming 落下方 catSurf，与 AGM 同逻辑（2026-09-08 用户）
                if (isIr)
                {
                    // IR 三态：未启用→开火键进入搜索；未锁定(搜索)→不能发射；锁定→本次发射
                    if (!DirectFlightIr.FireRequest()) return; // 推进状态/提示，不发射不消耗
                    tgt = DirectFlightIr.Locked;
                    aim = tgt != null
                        ? tgt.transform.position
                        : host.transform.position + host.transform.forward * 3000f;
                }
                else
                {
                    // 非 IR 制导导弹：按弹药对空/对海分类限制锁定目标（2026-09-07 用户）
                    int tc = AmmoTargetCode(ap);
                    bool catSurf = tc == 2 || tc == 3; // ASuW/ASW（对海/对地/对潜）
                    ObjectBase gb = DirectFlightState.Locked;
                    bool hasBox = gb != null && gb.transform != null && !gb.IsDestroyed;
                    if (catSurf)
                    {
                        // 对海/对地制导弹(如 AGM-84) 两态（2026-09-07 用户）：未启用按开火→锁定当前绿框面目标；
                        // 锁定按开火→发射并回未启用。只能锁/射非空中目标。
                        if (hasBox && DirectFlightHud.IsAir(gb))
                        {
                            DirectFlightDebug.Info("DirectFlight: 对海/对地弹药不能锁空中目标");
                            return;
                        }
                        if (!hasBox)
                        {
                            DirectFlightDebug.Info("DirectFlight: 对海/对地弹药需先用绿框锁定目标（水面/地面）");
                            return;
                        }
                        if (!NoseConeAllows(gb)) // 锁定状态(白框)限机头 ±SurfLockConeDeg（2026-09-09 用户）
                        {
                            DirectFlightDebug.Info("DirectFlight: 目标出机头 ±"
                                + DirectFlightConfig.Loaded.SurfLockConeDeg.ToString("0") + "° → 不能进入对海/对地锁定");
                            return;
                        }
                        if (!_surfLocked)
                        {
                            _surfLocked = true; // 开火第一下：进入 0.5s 锁定延迟（白框闪烁），期满后才能发射
                            _surfLockT = Time.unscaledTime;
                            DirectFlightFocus.ClearPoint(); // 建立飞机侧锁定 → 删除 Focus（2026-12-06 用户）
                            DirectFlightDebug.Info("DirectFlight: 对海制导弹 锁定目标中…(0.5s)，再按开火发射");
                            return;
                        }
                        if (IsSurfGuidedLocking())
                        {
                            DirectFlightDebug.Info("DirectFlight: 对海制导弹 仍在锁定中(0.5s)，稍后再按开火");
                            return; // 0.5s 锁定延迟未到：不发射
                        }
                        // 已锁定(延迟结束)按开火：发射并回"未启用"
                        tgt = gb;
                        aim = gb.transform.position;
                        _surfLocked = false;
                        _surfLockT = float.NegativeInfinity;
                        _surfArmed = false;
                    }
                    else
                    {
                        // 对空(AAW 雷达弹)（2026-09-07 用户）：疯狗判定 = **绿框不是空中目标时**。
                        // 已锁定空中目标 → 随锁定发射；未锁定但绿框=空中 → 开火先进锁定(不发射)；
                        // 绿框不是空中（含锁了船/地）或没有绿框 → 疯狗 5km 直射（不拦，不能用于对空制导的绿框直接无视）。
                        ObjectBase nl = DirectFlightNonIr.Locked;
                        bool lockedAir = nl != null && nl.transform != null && !nl.IsDestroyed
                                         && DirectFlightHud.IsAir(nl);
                        if (lockedAir)
                        {
                            if (!DirectFlightNonIr.FireRequest()) return;
                            tgt = nl;
                            aim = nl.transform.position;
                        }
                        else if (hasBox && DirectFlightHud.IsAir(gb))
                        {
                            if (!DirectFlightNonIr.FireRequest()) return; // 进入/推进锁定（未锁定不发射，等下一按）
                            tgt = DirectFlightNonIr.Locked;
                            aim = tgt != null ? tgt.transform.position
                                              : host.transform.position + host.transform.forward * 3000f;
                        }
                        else
                        {
                            // 疯狗直射仅限主动雷达弹(ARH)——自寻的离架后可独立截获；半主动(SARH)/其它制导需载机持续照射，
                            // 无锁直射打不中 → 拒绝（2026-09-08 用户）。
                            if (ap._guidanceType != AmmunitionParameters.GuidanceType.ActiveRadarHoming)
                            {
                                DirectFlightDebug.Info("DirectFlight: 非主动雷达弹需锁定（半主动需载机照射），不能无锁疯狗直射");
                                return;
                            }
                            unlockAam = true;
                            DirectFlightDebug.Info("DirectFlight: 主动雷达弹 绿框非空中/无目标，疯狗 5km 直射");
                            tgt = null;
                            aim = host.transform.position + host.transform.forward * (5000f / DirectFlightGeo.MeterPerUnit);
                        }
                    }
                }
            }

            // ---- 开舱门控（2026-12-05 用户）：开舱动画播完之前不发射；AAM 由开火指令触发开舱 ----

            void LaunchNow()
            {
                if (w == null || w.isLaunched() || host == null || host.IsDestroyed) return;

                // 皇牌空战 15s 装填：每发(挂架炸弹/导弹/火箭)打出即登记，到点原位补回（2026-09-08 用户）
                if (hp != null && DirectFlightConfig.Loaded.AceMode)
                {
                    try
                    {
                        Transform p = w.transform != null ? w.transform.parent : null;
                        AceReload ar = new AceReload
                        {
                            fire = Time.unscaledTime + 15f,
                            hp = hp,
                            file = sel.AmmoFile,
                            host = host,
                            parent = p != null ? p.gameObject : null,
                            localPos = w.transform.localPosition,
                            localEul = w.transform.localEulerAngles
                        };
                        _aceReloads.Add(ar);
                        AceConsumeMagRecord(hp, sel.AmmoFile); // 同步扣原版每发弹药表(否则补弹+1 而发射未扣 → 下栏越积越多)
                        if (tgt != null) TrackAceMissileKill(tgt); // 盯目标，毁→Destroyed 提示
                    }
                    catch { }
                }

                // 移除已发射装弹：挂架走 _weapons + 原版计数；导弹发射箱走其容器 _weapons（低层 Container_Launch 同 3PAC 思路）
                w.Container_Launch(tgt, aim, Vector3.zero, sys);
                // 发射激光制导导弹后自动打开激光照射（用户 2026-12-06）
                if (ap0 != null && ap0._guidanceType == AmmunitionParameters.GuidanceType.LaserHoming)
                    SetLaserOn(host, true);
                // Focus 发射：把刚发射的导弹登记进 Focus 制导（点/单位、指令线持续喂目标）；
                // 炸弹不走导弹登记（激光/TV 炸弹由原版制导 + AutoPaintLaser 处理）
                if (focusGuided && w is Missile)
                {
                    try { DirectFlightFocusMissiles.Register(host, sys, w, tgt, aim, ap0); }
                    catch (Exception ex) { DirectFlightDebug.Info("DirectFlight: Focus 导弹登记异常: " + ex.Message); }
                }
                if (hp != null)
                {
                    hp._weapons.Remove(w);
                    try { hp.decreaseLoadedAmmoCount(sel.AmmoFile); } catch { }
                }
                else if (laContainer != null)
                {
                    // 皇牌空战 15s 装填（发射箱/侧弹仓版，2026-09-10 用户）：原版 `WeaponContainer.LoadAmmo`
                    // 会按 `_initialAmmunition` + `_attachmentPositions` 空位补弹并同步 increaseLoadedAmmoCount，
                    // 所以这里只需登记"15s 后往这个容器补一发"（挂架那套的 createAmmunitionObjectInstance 不适用容器）。
                    if (DirectFlightConfig.Loaded.AceMode)
                    {
                        try
                        {
                            _aceContainerReloads.Add(new AceContainerReload
                            {
                                fire = Time.unscaledTime + 15f,
                                container = laContainer,
                                host = host
                            });
                        }
                        catch { }
                    }
                    laContainer._weapons.Remove(w);
                }
                if (isIr) DirectFlightIr.NotifyLaunched(); // IR 弹一发后回"未启用"
                else if (!isBomb && !isRocket) DirectFlightNonIr.NotifyLaunched(); // 非 IR 导弹一发后回"未启用"（火箭无状态机）
                if (isAam)
                {
                    // AAM 3s 待机计时：同 WS 内再开火会刷新（用户定稿）
                    BayState bst = BayOf(sys);
                    bst.AamMode = true;
                    bst.LastFireAt = Time.unscaledTime;
                }
                DirectFlightDebug.Info("DirectFlight: 发射 " + sel.Name
                    + ((isBomb && isLaser) ? "（激光制导投放）"
                       : isBomb ? "（CCIP落点）"
                       : isRocket ? "（火箭·弹道目标点）"
                       : (tgt != null ? "（锁定发射）"
                          : (unlockAam ? "（无锁定·机头前方5km）" : "（前方3km）"))));
            }

            if (!BayReady(sys, laContainer))
            {
                RequestOpenBay(sys, isAam);
                QueuePendingLaunch(sys, laContainer, sel.AmmoFile, host, LaunchNow);
                DirectFlightDebug.Info("DirectFlight: " + sel.Name + " 开舱中…动画完成后再发射");
                return;
            }
            RequestOpenBay(sys, isAam); // 记录本 WS 状态（无动画系统即时置为已开）
            LaunchNow();
        }

        private static System.Reflection.PropertyInfo _surfHeightProp; // ObjectBase.SurfaceHeightInUnity（本机正下方地表世界高）
        private static Type _geoType;                                  // SeaPower.GeoPosition
        private static System.Reflection.ConstructorInfo _geoCtor;     // GeoPosition(Vector3)
        private static System.Reflection.MethodInfo _getHeightM;       // TerrainUtils.GetHeightAt(GeoPosition,bool,bool)

        /// <summary>本机正下方地表高度（unity 世界 y；海上=0）。炸弹撞地表即止 → 作为 CCIP 预测的起始终止平面。</summary>
        private static float SurfaceUnderHost(ObjectBase host)
        {
            try
            {
                if (host == null) return 0f;
                if (_surfHeightProp == null)
                    _surfHeightProp = AccessTools.Property(typeof(ObjectBase), "SurfaceHeightInUnity");
                if (_surfHeightProp == null) return 0f;
                object v = _surfHeightProp.GetValue(host, null);
                return v is float f ? Mathf.Max(0f, f) : 0f;
            }
            catch { return 0f; }
        }

        /// <summary>任意世界点地表高度（unity 世界 y，**原始值**，负=水面下）：原版 TerrainUtils.GetHeightAt(GeoPosition(world))——
        /// GeoPosition(Vector3) 公开构造只取 x/z 转经纬。返回 -10000 表示地形关/越界/DEM 缺失（=采样失败哨兵），
        /// 反射失败/异常返回 -5000；由调用方按 ≤-1000 判"采样失败，保持上一结果"（2026-09-08 用户）。</summary>
        private static float SurfaceAltitudeAtWorld(Vector3 p)
        {
            try
            {
                if (_geoType == null) _geoType = AccessTools.TypeByName("SeaPower.GeoPosition");
                if (_geoType == null) return -1f;
                if (_geoCtor == null)
                    _geoCtor = AccessTools.Constructor(_geoType, new[] { typeof(Vector3) });
                if (_getHeightM == null)
                {
                    var tu = AccessTools.TypeByName("SeaPower.TerrainUtils");
                    if (tu != null)
                        _getHeightM = AccessTools.Method(tu, "GetHeightAt",
                            new[] { _geoType, typeof(bool), typeof(bool) });
                }
                if (_geoCtor == null || _getHeightM == null) return -1f;
                object gp = _geoCtor.Invoke(new object[] { p });
                object r = _getHeightM.Invoke(null, new[] { gp, false, false });
                return r is float f ? f : -5000f; // 原始 DEM 高；-10000(地形关/越界/缺失)或 -5000(异常) 由调用方判失败
            }
            catch { return -5000f; }
        }

        /// <summary>自由落体落点预测（原版 Bomb 无阻力、只受重力，撞地表/水面即止）。
        ///
        /// ⚠ 2026-11-09：**不再逐帧调用 `TerrainUtils.GetHeightAt`**。0.8.7 新地图/地形系统里
        /// `GetHeightAt` 会拿静态锁并可能触发 DEM/LCC 地形块加载；切到炸弹后 HUD 的 CCIP 每帧调用
        /// （旧代码还迭代 5 次），会把主线程卡死在地形锁上。现在统一用本机正下方的
        /// `SurfaceHeightInUnity`（游戏已缓存的机身下地表高）作为落点平面，零地形采样、零锁。
        /// 山地/越山脊时落点高度会按"机下地面"近似，不再精确，但不会卡住。
        /// 解析式重力=0.1458332 与炸弹每帧 _gravityVec 一致。</summary>
        private static bool TryPredictBombImpactTimed(ObjectBase host, AmmunitionParameters ap, out Vector3 impact, out float tti)
        {
            impact = Vector3.zero;
            tti = 0f;
            try
            {
                if (host == null || host.transform == null || ap == null) return false;
                Vector3 fwd = host.getRootGameObject().transform.forward;
                Vector3 vel = fwd * host.getVelocityInUnity() + fwd * (ap._ejectVelocity * EjectKtToUnity);
                float alt = SurfaceUnderHost(host); // 起始终止平面=本机正下方地表（海上 0）
                if (!SeaPower.Ballistics.GetEstimatedBombImpactPoint(
                        host.transform.position, vel, BombDropRatio, alt, out impact, out tti))
                    return false;
                impact.y = alt;
                return true;
            }
            catch { return false; }
        }

        /// <summary>自由落体落点预测（不取时间路径：投放 aim 用，当帧直算不经平滑）。</summary>
        private static bool TryPredictBombImpact(ObjectBase host, AmmunitionParameters ap, out Vector3 impact)
        {
            float t;
            return TryPredictBombImpactTimed(host, ap, out impact, out t);
        }

        /// <summary>当前选择为炸弹挂架且有装弹时给 CCIP 落点（HUD 标记用，含预计落弹时间 tti 秒；落点/时间经平滑）。</summary>
        internal static bool TryGetCcipImpact(out Vector3 impact, out float tti)
        {
            impact = Vector3.zero;
            tti = 0f;
            try
            {
                if (!DirectFlightState.IsActive) return false;
                ObjectBase host = DirectFlightState.Piloted;
                if (host == null || host.transform == null) return false;
                EnsureSelections(host);
                if (_sels.Count == 0) return false;
                _idx = Mathf.Clamp(_idx, 0, _sels.Count - 1);
                Sel sel = _sels[_idx];
                if (!sel.Hardpoint) return false;
                // 空射火箭：走火箭弹道计算机（沿机头视线推进到地表即目标点），复用同一套落点平滑
                if (IsRocketSel(sel))
                {
                    WeaponBase rw = FirstLoadedForFile(sel.AmmoFile, out _, out _);
                    AmmunitionParameters rap = rw != null ? Ammo(rw) : null;
                    if (rap == null) return false;
                    if (!TryPredictRocketImpactTimed(host, rap, out Vector3 raw, out float rawT)) return false;
                    SmoothCcipImpact(raw, rawT, out impact, out tti);
                    return true;
                }
                foreach (WeaponBase w in LoadedWeaponsForFile(sel.AmmoFile)) // 合并弹药跨系统找弹
                {
                    if (!(w is Bomb)) continue;
                    AmmunitionParameters ap = Ammo(w);
                    if (ap == null || ap._ammunitionFileName != sel.AmmoFile) continue;
                    if (!TryPredictBombImpactTimed(host, ap, out Vector3 raw, out float rawT)) return false;
                    SmoothCcipImpact(raw, rawT, out impact, out tti); // 平滑只作用于显示标记；投放(不走此函数)用当帧直算
                    return true;
                }
                return false;
            }
            catch { return false; }
        }

        /// <summary>对 CCIP 世界落点+预计落弹时间做平滑：停顿&gt;0.5s（切弹/切宿主/暂停）或落点跳变&gt;40单位（≈2.7km，换目标/大状态跃迁）直接跟随，否则指数收敛。</summary>
        private static void SmoothCcipImpact(Vector3 raw, float rawT, out Vector3 outV, out float outT)
        {
            float now = Time.unscaledTime;
            if (_ccipSmT < 0f || now - _ccipSmT > 0.5f)
            {
                _ccipSm = raw;
                _ccipSmTime = rawT;
                _ccipSmT = now;
                outV = raw;
                outT = rawT;
                return;
            }
            float dt = Mathf.Clamp(now - _ccipSmT, 0.001f, 0.2f);
            float a = 1f - Mathf.Exp(-CcipSmoothRate * dt);
            if ((raw - _ccipSm).sqrMagnitude > 40f * 40f)
            {
                _ccipSm = raw;
                _ccipSmTime = rawT; // 跳变过大：直接跟，避免长拖尾
            }
            else
            {
                _ccipSm = Vector3.Lerp(_ccipSm, raw, a);
                _ccipSmTime = Mathf.Lerp(_ccipSmTime, rawT, a);
            }
            _ccipSmT = now;
            outV = _ccipSm;
            outT = _ccipSmTime;
        }

        /// <summary>空射火箭落点预测（2026-09-08 用户）：UnguidedRocket 发射后以巡航速度**直飞所设拦截点**（射程内不坠落、
        /// Launch 段仅 ≤2°/s 向瞄准点转向）。故把"沿机头视线直线推进到地表/水面的点"当作目标点写给这发火箭
        /// （=Container_Launch 的 bearingOnlyTargetPosition）。射程内未触地（如平飞对海面）或地表采样失败 → 无解 false。</summary>
        private static bool TryPredictRocketImpactTimed(ObjectBase host, AmmunitionParameters ap, out Vector3 impact, out float tti)
        {
            impact = Vector3.zero;
            tti = 0f;
            try
            {
                if (host == null || host.transform == null || ap == null) return false;
                Vector3 dir = host.getRootGameObject().transform.forward;
                Vector3 o = host.transform.position + dir * 1.5f; // 弹离挂点前移少许
                float spd = ap._maxVelocityInKnots * 0.0076554087f;
                float range = ap._launchRangesInUnity.y;
                if (range <= 0f)
                    range = DirectFlightGeo.NmToUnity(ap._maxLaunchRangeInMiles > 0f ? ap._maxLaunchRangeInMiles : 6f);
                if (spd <= 0.001f) spd = range / 12f; // 读不到速度兜底
                // 与"本机正下方地表平面"求交（不再逐帧采样 160 次地形；0.8.7 新地图的
                // TerrainUtils.GetHeightAt 会拿锁/触发 DEM 加载，旧写法会把主线程卡死）。
                float groundY = SurfaceUnderHost(host);
                if (dir.y >= -0.0001f) return false;             // 不下沉：直线不会触地
                float t = (groundY - o.y) / dir.y;
                if (t <= 0f || t > range) return false;          // 交点不在射程内
                impact = o + dir * t;
                impact.y = groundY;
                tti = t / spd;
                return true;
            }
            catch { return false; }
        }

        // ============================ 皇牌空战 15s 装填（2026-09-08 用户） ============================

        internal static void TickAceReloads()
        {
            try
            {
                if (_aceReloads.Count == 0 && _aceContainerReloads.Count == 0) return;
                if (!DirectFlightState.IsActive) return;
                var cfg = DirectFlightConfig.Loaded;
                if (cfg == null || !cfg.AceMode) return; // 关模式不再补
                float now = Time.unscaledTime;
                for (int i = _aceReloads.Count - 1; i >= 0; i--)
                {
                    var r = _aceReloads[i];
                    if (r.host == null || !ReferenceEquals(r.host, DirectFlightState.Piloted)
                        || r.hp == null || r.parent == null)
                    {
                        _aceReloads.RemoveAt(i);
                        continue;
                    }
                    if (now < r.fire) continue;
                    _aceReloads.RemoveAt(i);
                    SpawnAceRound(r);
                }
                // 发射箱/侧弹仓容器补弹
                for (int ci = _aceContainerReloads.Count - 1; ci >= 0; ci--)
                {
                    var cr = _aceContainerReloads[ci];
                    if (cr.container == null || cr.host == null || !ReferenceEquals(cr.host, DirectFlightState.Piloted))
                    {
                        _aceContainerReloads.RemoveAt(ci);
                        continue;
                    }
                    if (now < cr.fire) continue;
                    _aceContainerReloads.RemoveAt(ci);
                    try
                    {
                        int n = cr.container.LoadAmmo(1);
                        DirectFlightDebug.Info("DirectFlight: 皇牌空战 15s 装填完成，发射箱容器补回 " + n
                            + " 发（容器 " + cr.container._containerIndex + "，共 " + cr.container._weapons.Count + " 发）");
                    }
                    catch (Exception ex) { DirectFlightDebug.Info("DirectFlight: Ace 发射箱补弹异常: " + ex.Message); }
                }

                for (int gi = _aceGunReloads.Count - 1; gi >= 0; gi--)
                {
                    var g = _aceGunReloads[gi];
                    if (g.sys == null) { _aceGunReloads.RemoveAt(gi); continue; }
                    if (now < g.fire) continue;
                    _aceGunReloads.RemoveAt(gi);
                    try
                    {
                        g.sys.changeLoadedAmmoCount(g.file, g.refill);
                        DirectFlightDebug.Info("DirectFlight: 皇牌空战 机炮重装满 " + g.file);
                    }
                    catch (Exception ex) { DirectFlightDebug.Info("DirectFlight: Ace 机炮重装异常: " + ex); }
                }
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: Ace 装填计时异常: " + e); }
        }

        /// <summary>皇牌空战机炮：Ace 时按住射击把弹药打空 → 登记 15s 后弹药库回满（首次记录满弹量）。</summary>
        private static void CheckAceGunReload(WeaponSystem sys)
        {
            try
            {
                var cfg = DirectFlightConfig.Loaded;
                if (cfg == null || !cfg.AceMode) return;
                if (sys == null) return;
                var ammo = sys._ammoForEngage;
                if (ammo == null || ammo._ap == null) return;
                string file = ammo._ap._ammunitionFileName;
                int cur = sys.getLoadedAmmoCount(file);
                if (cur > 0)
                {
                    if (!_gunFull.ContainsKey((sys, file))) _gunFull[(sys, file)] = cur;
                    return;
                }
                for (int i = 0; i < _aceGunReloads.Count; i++)
                    if (ReferenceEquals(_aceGunReloads[i].sys, sys) && _aceGunReloads[i].file == file) return;
                int full = _gunFull.TryGetValue((sys, file), out int f) ? f : 240;
                _aceGunReloads.Add(new AceGunReload { fire = Time.unscaledTime + 15f, sys = sys, file = file, refill = full });
                DirectFlightDebug.Info("DirectFlight: 皇牌空战 机炮弹药打空，15s 后回满(" + full + ")");
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: Ace 机炮检测异常: " + e); }
        }

        /// <summary>皇牌空战：扫本机发射盯过的目标，一旦被毁 → 记 Destroyed 提示时刻（2s 内 HUD 显示）。</summary>
        private static void TickAceKills()
        {
            try
            {
                float now = Time.unscaledTime;
                for (int i = _aceKillWatch.Count - 1; i >= 0; i--)
                {
                    var e = _aceKillWatch[i];
                    if (e.target == null || now - e.t > 12f)
                    {
                        _aceKillWatch.RemoveAt(i);
                        continue;
                    }
                    if (e.target.IsDestroyed)
                    {
                        _aceKillWatch.RemoveAt(i);
                        _aceKillShowT = now;
                        DirectFlightDebug.Info("DirectFlight: 皇牌空战 Destroyed");
                    }
                }
            }
            catch { }
        }

        internal static void TrackAceMissileKill(ObjectBase tgt)
        {
            if (tgt == null) return;
            _aceKillWatch.Add((tgt, Time.unscaledTime));
            if (_aceKillWatch.Count > 40) _aceKillWatch.RemoveAt(0);
        }

        private static FieldInfo _aceMagField;

        /// <summary>原版每发弹药表(_loadedAmmunition, Dictionary&lt;Ammunition,int&gt;)同步扣 1 发——
        /// 使"发射-1 / 15s 补弹 create +1"账目平衡，下边栏数量不再越积越多（2026-09-08 用户）。</summary>
        private static void AceConsumeMagRecord(WeaponSystemHardpoint hp, string file)
        {
            try
            {
                if (string.IsNullOrEmpty(file) || hp == null) return;
                if (_aceMagField == null)
                    _aceMagField = AccessTools.Field(typeof(WeaponSystemHardpoint), "_loadedAmmunition");
                if (_aceMagField == null) return;
                object d = _aceMagField.GetValue(hp);
                if (!(d is System.Collections.IDictionary dict)) return;
                var keys = new List<object>();
                foreach (object kk in dict.Keys) keys.Add(kk);
                foreach (object k in keys)
                {
                    try
                    {
                        object ap = AccessTools.Field(k.GetType(), "_ap").GetValue(k);
                        if (ap == null) continue;
                        string f = (string)AccessTools.Field(ap.GetType(), "_ammunitionFileName").GetValue(ap);
                        if (f != file) continue;
                        int v = (int)dict[k];
                        if (v > 1) dict[k] = v - 1;
                        else dict.Remove(k);
                        return;
                    }
                    catch { }
                }
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: Ace 弹药表同步扣减异常: " + e); }
        }

        private static void SpawnAceRound(AceReload r)
        {
            try
            {
                if (string.IsNullOrEmpty(r.file)) return;
                if (_aceCreateM == null)
                    _aceCreateM = AccessTools.Method(typeof(WeaponSystemHardpoint), "createAmmunitionObjectInstance");
                if (_aceCreateM == null)
                {
                    DirectFlightDebug.Info("DirectFlight: Ace 装填无 createAmmunitionObjectInstance");
                    return;
                }
                if (_obpField == null) _obpField = AccessTools.Field(typeof(ObjectBase), "_obp");
                object obp = _obpField != null ? _obpField.GetValue(r.host) : null;
                if (obp == null) return;
                Vector3 zero = r.parent.transform.position - r.host.transform.position;
                Vector3 spawn = r.localPos + zero;
                _aceCreateM.Invoke(r.hp, new object[] { r.file, spawn, r.localEul, r.parent, obp });
                // 与原发射成对：发射用 decreaseLoadedAmmoCount(弹药库字典+总数 -1)，补弹用 increaseLoadedAmmoCount(+1)
                // （统一由它改 _loadedAmmunitionCount 与 changeAmmunitionAmount，避免 UI 计数错乱，2026-09-08 用户反馈）
                r.hp.increaseLoadedAmmoCount(r.file);
                DirectFlightDebug.Info("DirectFlight: 皇牌空战 15s 装填完成，原位补回 " + r.file);
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: Ace 装填补回异常: " + e); }
        }

        // ============================ CCRP 炸弹自动投放（2026-09-08 用户） ============================

        /// <summary>当前是否可用 CCRP：选"无导引炸弹"(CCIP 类，非激光)且绿框为敌对非空(地面/舰船)单位。</summary>
        private static bool CcrpCanEnable(Sel sel)
        {
            try
            {
                if (FirstCcrpBombAmmo(sel) == null) return false;
                ObjectBase t = DirectFlightState.Locked;
                if (t == null || t.transform == null || t.IsDestroyed) return false;
                if (DirectFlightHud.IsAir(t)) return false;
                ObjectBase host = DirectFlightState.Piloted;
                return host != null && DirectFlightHud.IsHostileTo(host, t);
            }
            catch { return false; }
        }

        /// <summary>当前选择弹药的第一颗炸弹参数（CCRP 用，**含需锁定的炸弹**如 LGB/电视制导；CCRP 对全部炸弹生效，2026-09-08 用户）。</summary>
        private static AmmunitionParameters FirstCcrpBombAmmo(Sel sel)
        {
            try
            {
                foreach (WeaponBase w in LoadedWeaponsForFile(sel.AmmoFile))
                {
                    if (!(w is Bomb)) continue;
                    AmmunitionParameters ap = Ammo(w);
                    if (ap == null || ap._ammunitionFileName != sel.AmmoFile) continue;
                    return ap;
                }
            }
            catch { }
            return null;
        }

        /// <summary>CCRP 逐帧刷新（每帧激活时调用；刷新漏斗剩余秒 CcrpTTs；返回是否已到投弹时机）。
        /// 落点距目标(按预计落弹时间前推)的水平距 d 收敛速率≈接近速度 → 剩余秒=d/v；d≤容差即 ready。</summary>
        private static bool CcrpPoll(Sel sel, ObjectBase host)
        {
            try
            {
                if (host == null || host.transform == null) return false;
                ObjectBase t = DirectFlightState.Locked;
                if (t == null || t.transform == null || t.IsDestroyed) return false;
                AmmunitionParameters ap = FirstCcrpBombAmmo(sel);
                if (ap == null) return false;
                Vector3 impact;
                float tti;
                if (!TryPredictBombImpactTimed(host, ap, out impact, out tti)) return false;
                Vector3 tf = t.transform.position;
                if (tti > 0.01f)
                {
                    try { tf += t.UnityVelocityVector * tti; } catch { }
                }
                float dx = impact.x - tf.x;
                float dz = impact.z - tf.z;
                float d = Mathf.Sqrt(dx * dx + dz * dz);
                float now = Time.unscaledTime;
                bool stale = _ccrpPrevT < 0f || now - _ccrpPrevT > 0.5f;
                if (stale || d >= _ccrpPrevD)
                {
                    // 种子 / 正在远离（已飞过或转向）：用水平地速作接近速率估计
                    float spd = 1f;
                    try { spd = host.getVelocityInUnity(); } catch { }
                    float horiz = new Vector2(host.transform.forward.x, host.transform.forward.z).magnitude;
                    _ccrpV = Mathf.Max(0.5f, spd * horiz);
                }
                else
                {
                    float v = (_ccrpPrevD - d) / (now - _ccrpPrevT);
                    if (v > 0.05f && v < 40f) _ccrpV = v;
                }
                float rawT = d / Mathf.Max(_ccrpV, 0.2f);
                float frameDt = stale ? 0.05f : Mathf.Max(0.02f, now - _ccrpPrevT);
                float al = 1f - Mathf.Exp(-8f * frameDt);
                // 平滑 + "没有读取就保留上一个"：预测失败路径不更新，此处也只在有值时平滑（防跳动，2026-09-08 用户）
                CcrpTTs = float.IsInfinity(CcrpTTs) ? rawT : Mathf.Lerp(CcrpTTs, rawT, al);
                _ccrpPrevD = d;
                _ccrpPrevT = now;
                return d <= CcrpDropTolUnity;
            }
            catch { return false; }
        }

        // ============================ IR 空空弹识别（txt#3） ============================

        /// <summary>当前选择武器的 AmmunitionParameters：挂架取首枚装弹；枪炮类取 _ammoForEngage 弹药。</summary>
        internal static AmmunitionParameters CurrentSelAmmo()
        {
            if (!DirectFlightState.IsActive || _sels.Count == 0) return null;
            _idx = Mathf.Clamp(_idx, 0, _sels.Count - 1);
            Sel sel = _sels[_idx];
            if (!sel.Hardpoint) return CurrentAmmo();
            foreach (WeaponBase w in LoadedWeaponsForFile(sel.AmmoFile))
            {
                AmmunitionParameters ap = Ammo(w);
                if (ap != null) return ap;
            }
            return null;
        }

        /// <summary>某弹药是否"对空 IR 弹"：IRHoming 且 _targetType 非 ASuW/ASW(2/3)。
        /// 对海/对地 IRHoming 不算——它们与 AGM 共用对地两态逻辑，不归 IR 空空状态机（2026-09-08 用户）。</summary>
        private static bool IsAirToAirIrAmmo(AmmunitionParameters ap)
        {
            if (ap == null) return false;
            if (ap._guidanceType != AmmunitionParameters.GuidanceType.IRHoming) return false;
            int tc = AmmoTargetCode(ap);
            return !(tc == 2 || tc == 3); // 非 ASuW/ASW 才对空
        }

        /// <summary>当前选中武器是否"对空 IR 寻的导弹"（IR 锁定只限对空弹，2026-09-08 用户：
        /// 对海/对地(ASuW/ASW)的 IRHoming 弹由 IsCurrentAntiSurfaceGuided 接管，走与 AGM 相同的对地两态）。</summary>
        internal static bool IsCurrentIrAmmo()
        {
            try
            {
                if (!DirectFlightState.IsActive) return false;
                ObjectBase host = DirectFlightState.Piloted;
                if (host == null) return false;
                EnsureSelections(host);
                return IsAirToAirIrAmmo(CurrentSelAmmo());
            }
            catch { return false; }
        }

        /// <summary>当前选中是否为“无 Loft 的激光制导导弹”（按指令线处理，不照激光）。</summary>
        private static bool IsCurrentLaserNoLoftMissile()
        {
            try
            {
                AmmunitionParameters ap = CurrentSelAmmo();
                return ap != null && ap._type == Ammunition.Type.Missile
                    && ap._guidanceType == AmmunitionParameters.GuidanceType.LaserHoming
                    && ap._maxLoftAltUnity <= 0.01f;
            }
            catch { return false; }
        }

        /// <summary>当前选中武器是否激光制导（LaserHoming，如激光制导炸弹）——供自动激光照射搭桥。</summary>
        internal static bool IsCurrentLaserGuided()
        {
            try
            {
                if (!DirectFlightState.IsActive) return false;
                ObjectBase host = DirectFlightState.Piloted;
                if (host == null) return false;
                EnsureSelections(host);
                AmmunitionParameters ap = CurrentSelAmmo();
                return ap != null && ap._guidanceType == AmmunitionParameters.GuidanceType.LaserHoming;
            }
            catch { return false; }
        }

        // 激光照射开关（RightShift）；发射激光导弹后自动打开。
        internal static bool LaserOn;

        internal static void ToggleLaser(ObjectBase host)
        {
            SetLaserOn(host, !LaserOn);
        }

        internal static void SetLaserOn(ObjectBase host, bool on)
        {
            LaserOn = on;
            try
            {
                if (host == null) return;
                if (_obpField == null) _obpField = AccessTools.Field(typeof(ObjectBase), "_obp");
                object obp = _obpField != null ? _obpField.GetValue(host) : null;
                if (obp == null) return;
                if (_laserSensorF == null) _laserSensorF = AccessTools.Field(obp.GetType(), "_sensorSystems");
                var systems = _laserSensorF != null ? _laserSensorF.GetValue(obp) as System.Collections.IEnumerable : null;
                if (systems == null) return;
                foreach (object o in systems)
                {
                    var d = o as SensorSystemLaserDesignator;
                    if (d == null) continue;
                    if (on)
                    {
                        if (!d.IsOn.Value) d.Enable(false);
                    }
                    else
                    {
                        try { d.Disable(false); } catch { }
                        try { d._associatedTargets.Clear(); } catch { }
                    }
                }
                DirectFlightDebug.Info("DirectFlight: 激光照射 " + (on ? "开" : "关"));
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 激光开关异常: " + e.Message); }
        }

        /// <summary>光学镜头中心射线命中的单位；稍高没打中碰撞体时，按 LaserSnapDeg 容差吸附近单位。</summary>
        internal static ObjectBase UnitUnderOpticalSight(ObjectBase host)
        {
            try
            {
                Vector3 origin, fwd;
                if (!DirectFlightFocus.TryGetWeaponSight(out origin, out fwd))
                {
                    Camera cam = DirectFlightHud.MainCam();
                    if (cam == null) return null;
                    origin = cam.transform.position;
                    fwd = cam.transform.forward;
                }
                float max = Mathf.Max(1f, DirectFlightFocus.MaxRangeUnity);
                var hits = Physics.RaycastAll(new Ray(origin, fwd),
                    max, ~0, QueryTriggerInteraction.Ignore);
                if (hits != null && hits.Length > 0)
                {
                    Array.Sort(hits, (a, b) => a.distance.CompareTo(b.distance));
                    for (int i = 0; i < hits.Length; i++)
                    {
                        if (hits[i].collider == null) continue;
                        ObjectBase ob = hits[i].collider.GetComponentInParent<ObjectBase>();
                        if (ob == null)
                        {
                            try { ob = hits[i].collider.transform.root.GetComponentInChildren<ObjectBase>(); }
                            catch { }
                        }
                        if (ob == null || ReferenceEquals(ob, host)) continue;
                        bool unit = false;
                        try { unit = ob.isUnit(); } catch { }
                        if (!unit) continue;
                        return ob;
                    }
                }
                return UnitNearOpticalSight(host);
            }
            catch { }
            return null;
        }

        /// <summary>视线容差内最近的单位（准星稍高/低时仍能照到车体）。</summary>
        internal static ObjectBase UnitNearOpticalSight(ObjectBase host)
        {
            try
            {
                Vector3 origin, fwd;
                if (!DirectFlightFocus.TryGetWeaponSight(out origin, out fwd))
                {
                    Camera cam = DirectFlightHud.MainCam();
                    if (cam == null) return null;
                    origin = cam.transform.position;
                    fwd = cam.transform.forward;
                }
                var cfg = DirectFlightConfig.Loaded;
                float half = cfg != null ? Mathf.Max(0f, cfg.LaserSnapDeg) : 1.5f;
                if (half <= 0.01f) return null;
                float max = Mathf.Max(1f, DirectFlightFocus.MaxRangeUnity);
                ObjectBase best = null;
                float bestAng = half;
                var om = Singleton<ObjectsManager>.Instance;
                if (om == null) return null;
                if (om.ListOfAllAIUnits != null)
                    ScanNearSight(om.ListOfAllAIUnits, origin, fwd, max, host, ref best, ref bestAng);
                if (om.ListOfAllNonAIUnits != null)
                    ScanNearSight(om.ListOfAllNonAIUnits, origin, fwd, max, host, ref best, ref bestAng);
                // 地面单位可能不在 AI/NonAI 表里：补扫全局对象/单位表
                if (om._listOfAllObjects != null)
                    ScanNearSight(om._listOfAllObjects, origin, fwd, max, host, ref best, ref bestAng);
                if (om._listOfAllUnits != null)
                    ScanNearSight(om._listOfAllUnits, origin, fwd, max, host, ref best, ref bestAng);
                return best;
            }
            catch { return null; }
        }

        private static void ScanNearSight(System.Collections.Generic.List<ObjectBase> list,
            Vector3 origin, Vector3 fwd, float max, ObjectBase host,
            ref ObjectBase best, ref float bestAng)
        {
            for (int i = 0; i < list.Count; i++)
            {
                ObjectBase o = list[i];
                if (o == null || o.transform == null || o.IsDestroyed || ReferenceEquals(o, host)) continue;
                bool unit = false;
                try { unit = o.isUnit(); } catch { }
                if (!unit) continue;
                Vector3 d = o.transform.position - origin;
                float mag = d.magnitude;
                if (mag < 1f || mag > max) continue;
                float ang = Vector3.Angle(fwd, d);
                if (ang < bestAng) { bestAng = ang; best = o; }
            }
        }

        /// <summary>激光瞄准点：第三人称有 Focus → Focus 单位/点；否则视线容差内单位优先，最后光学准星点。</summary>
        internal static Vector3 LaserAimPoint(ObjectBase host, out ObjectBase unit)
        {
            if (DirectFlightFocus.Valid && !DirectFlightOpticalCamera.IsOpen)
            {
                unit = DirectFlightFocus.Unit;
                if (unit != null && unit.transform != null) return unit.transform.position;
                return DirectFlightFocus.WorldPos;
            }
            unit = UnitUnderOpticalSight(host);
            if (unit != null && unit.transform != null) return unit.transform.position;
            return DirectFlightOpticalCamera.CurrentAimPoint(DirectFlightState.Heli);
        }

        /// <summary>自动激光照射（2026-09-07 桥接）：选中激光制导武器 + 有通用锁定时，用本机激光照射目标
        /// （调 SensorSystemLaserDesignator.CanLaserHitTarget(target,true)，内部会尝试开始照射）。每 0.3s 重复保光。</summary>
        internal static void AutoPaintLaser(ObjectBase host)
        {
            try
            {
                if (host == null) return;
                if (!LaserOn) return; // RightShift 关闭时不再照射
                // 激光照的是“光学镜头对准的单位”；第三人称有 Focus 时，虚拟光学连线指向 Focus 单位。
                ObjectBase t = DirectFlightState.Locked;
                if (DirectFlightState.Heli != null)
                {
                    t = (DirectFlightFocus.Valid && !DirectFlightOpticalCamera.IsOpen && DirectFlightFocus.Unit != null)
                        ? DirectFlightFocus.Unit
                        : UnitUnderOpticalSight(host);
                }
                if (t == null || t.transform == null || t.IsDestroyed) return;
                if (ReferenceEquals(_laserPaintTarget, t) && Time.unscaledTime - _laserPaintT < 0.3f) return;
                _laserPaintTarget = t;
                _laserPaintT = Time.unscaledTime;

                if (_obpField == null) _obpField = AccessTools.Field(typeof(ObjectBase), "_obp");
                if (_obpField == null) return;
                object obp = _obpField.GetValue(host);
                if (obp == null) return;
                if (_laserSensorF == null) _laserSensorF = AccessTools.Field(obp.GetType(), "_sensorSystems");
                if (_laserSensorF == null) return;
                var systems = _laserSensorF.GetValue(obp) as System.Collections.IEnumerable;
                if (systems == null) return;
                foreach (object sys in systems)
                {
                    if (sys == null) continue;
                    if (sys.GetType().Name.IndexOf("LaserDesignator", StringComparison.Ordinal) < 0) continue;
                    var d = sys as SensorSystemLaserDesignator;
                    if (d != null && !d.IsOn.Value) d.Enable(false);
                    if (_canLaserHitM == null)
                        _canLaserHitM = AccessTools.Method(sys.GetType(), "CanLaserHitTarget");
                    if (_canLaserHitM == null)
                    {
                        DirectFlightDebug.Info("DirectFlight: 本机无 SensorSystemLaserDesignator.CanLaserHitTarget");
                        return;
                    }
                    bool ok = false;
                    try
                    {
                        object r = _canLaserHitM.Invoke(sys, new object[] { t, true });
                        ok = r is bool && (bool)r;
                    }
                    catch (Exception ex)
                    {
                        DirectFlightDebug.Info("DirectFlight: 激光照射调用异常: " + ex);
                    }
                    // 原版交战实链（反 IL 2026-09-08）：Bomb.Container_Launch→SetGuidanceSystem(target)，
                    // LaserSeeker.setGuidingSystem 遍历本机设计器时须 HasLaserDesignationSucceeded(目标) 才建立指引，
                    // 而该判定（initiating:false）要求目标已在 designator._associatedTargets。CanLaserHitTarget(true) 只探测
                    // 能照中（LOS/FOV/距离），不登记 → 玩家直发 LGB 从未被"指派" → 没自动照射。修：能照中即 TryToAddTarget
                    // 把目标登记进设计器 = 自动照射（原版开火时 AI 交战已登记，直发需补此步）。
                    if (ok)
                    {
                        try
                        {
                            if (_tryAddTargetM == null)
                                _tryAddTargetM = AccessTools.Method(sys.GetType(), "TryToAddTarget", new[] { typeof(ObjectBase) });
                            if (_tryAddTargetM != null) _tryAddTargetM.Invoke(sys, new object[] { t });
                        }
                        catch (Exception ex)
                        {
                            DirectFlightDebug.Info("DirectFlight: 激光登记目标异常: " + ex);
                        }
                    }
                    string tn = "?";
                    try { tn = t.DisplayNameShort; } catch { }
                    DirectFlightDebug.Info("DirectFlight: 激光照射目标 [" + tn + "] ok=" + ok + (ok ? "（已登记激光照射）" : ""));
                    return;
                }
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 激光照射异常: " + e);
            }
        }

        /// <summary>当前武器是否"对地弹药"（2026-09-07：炸弹含 CCIP/激光制导——选中为挂架且装弹是 Bomb，或 guidance LaserHoming）。
        /// 供地面目标专用锁定框（白框+白十字）用。</summary>
        /// <summary>弹药 _targetType 数值（SeaPower.Ammunition+Target：UNKNOWN0/AAW1/ASuW2/ASW3）；读不到返 -1。</summary>
        internal static int AmmoTargetCode(AmmunitionParameters ap)
        {
            try
            {
                if (ap == null) return -1;
                if (_ammoTargetTypeF == null)
                    _ammoTargetTypeF = AccessTools.Field(typeof(AmmunitionParameters), "_targetType");
                if (_ammoTargetTypeF == null) return -1;
                object v = _ammoTargetTypeF.GetValue(ap);
                if (v == null) return -1;
                return System.Convert.ToInt32(v);
            }
            catch { return -1; }
        }

        internal static bool IsCurrentAirToGroundWeapon()
        {
            try
            {
                if (!DirectFlightState.IsActive || _sels.Count == 0) return false;
                ObjectBase host = DirectFlightState.Piloted;
                if (host == null) return false;
                EnsureSelections(host);
                if (_sels.Count == 0) return false;
                _idx = Mathf.Clamp(_idx, 0, _sels.Count - 1);
                Sel sel = _sels[_idx];
                if (!sel.Hardpoint) return false;
                WeaponBase w = FirstLoadedForFile(sel.AmmoFile, out _, out _); // 合并弹药跨系统找弹
                if (w == null) return false;
                if (w is Bomb) return true; // 炸弹(CCIP/激光)均对地
                AmmunitionParameters ap = Ammo(w);
                if (ap == null) return false;
                if (ap._guidanceType == AmmunitionParameters.GuidanceType.LaserHoming) return true;
                if (ap._type == Ammunition.Type.AerialRocket) return false; // 空射火箭非"对地弹药"（火箭弹道 CCIP 另画）
                int c = AmmoTargetCode(ap);
                return c == 2 || c == 3; // ASuW/ASW：对海/对地(如 AGM)
            }
            catch { return false; }
        }

        /// <summary>当前武器是否"对海/对地/对潜导弹"（ASuW/ASW，不含炸弹）：有导引头(如 AGM-84)与**无制导对地导弹都算**
        /// （2026-09-08 用户：无制导对地导弹同 AGM）。供 R 两态门控/白框与锁定视觉——进入该两态逻辑的判定。</summary>
        internal static bool IsCurrentAntiSurfaceGuided()
        {
            try
            {
                if (!DirectFlightState.IsActive || _sels.Count == 0) return false;
                ObjectBase host = DirectFlightState.Piloted;
                if (host == null) return false;
                EnsureSelections(host);
                if (_sels.Count == 0) return false;
                _idx = Mathf.Clamp(_idx, 0, _sels.Count - 1);
                Sel sel = _sels[_idx];
                if (!sel.Hardpoint) return false;
                WeaponBase w = FirstLoadedForFile(sel.AmmoFile, out _, out _); // 合并弹药跨系统找弹
                if (w == null) return false;
                if (w is Bomb) return false; // 炸弹走 CCIP/激光分支，不属于"对海制导弹"两态
                AmmunitionParameters ap = Ammo(w);
                if (ap == null) return false;
                if (ap._type == Ammunition.Type.AerialRocket) return false; // 空射火箭走火箭弹道计算机，不进对地两态（2026-09-08 用户）
                int c = AmmoTargetCode(ap);
                return c == 2 || c == 3; // ASuW/ASW：对海/对地/对潜导弹（不要求导引头）
            }
            catch { return false; }
        }

        /// <summary>对地弹药锁定状态(白框)机头锥门控（2026-09-09 用户）：选中对海/对地制导弹时，
        /// 进入/保持"锁定状态(白框)"的目标须在相对机头 ±SurfLockConeDeg(默认 45°) 内；其他武器不限。</summary>
        internal static bool NoseConeAllows(ObjectBase t)
        {
            try
            {
                if (DirectFlightPilot.AceOn) return true; // 皇牌空战：关闭机头锥锁定限制（2026-09-09 用户）
                if (t == null || t.transform == null) return false;
                if (!IsCurrentAntiSurfaceGuided()) return true; // 非对海/对地制导弹：不限制
                ObjectBase host = DirectFlightState.Piloted;
                if (host == null || host.transform == null) return true;
                float cone = Mathf.Clamp(DirectFlightConfig.Loaded.SurfLockConeDeg, 1f, 180f);
                Vector3 to = t.transform.position - host.transform.position;
                if (to.sqrMagnitude < 0.0001f) return true;
                return Vector3.Angle(to, host.transform.forward) <= cone;
            }
            catch { return true; }
        }

        /// <summary>每帧保持校验：对地弹药处于"锁定状态(白框)"时，绿框目标出机头锥（或丢绿框）→ 解除锁定（2026-09-09 用户）。</summary>
        private static void EnforceNoseCone()
        {
            try
            {
                if (!_surfLocked) return;
                ObjectBase t = DirectFlightState.Locked;
                if (t != null && NoseConeAllows(t)) return;
                _surfLocked = false;
                _surfLockT = float.NegativeInfinity;
                DirectFlightDebug.Info("DirectFlight: 对地弹药锁定目标出机头 ±"
                    + DirectFlightConfig.Loaded.SurfLockConeDeg.ToString("0") + "°（或丢绿框）→ 解除锁定(白框)");
            }
            catch { }
        }

        /// <summary>当前选择弹药是否空射火箭（AerialRocket）。火箭不进 AGM/IR/NonIR 锁定状态机（2026-09-08 用户）。</summary>
        private static bool IsRocketSel(Sel sel)
        {
            try
            {
                WeaponBase w = FirstLoadedForFile(sel.AmmoFile, out _, out _);
                if (w == null) return false;
                AmmunitionParameters ap = Ammo(w);
                return ap != null && ap._type == Ammunition.Type.AerialRocket && !(w is Bomb);
            }
            catch { return false; }
        }

        /// <summary>对海/对地制导弹是否处于"启用"状态（R 切换；供锁定符号叠加/开火门控）。</summary>
        internal static bool IsSurfGuidedArmed()
        {
            return _surfArmed;
        }

        /// <summary>对海/对地制导弹是否处于 0.5s"锁定中"（白框闪烁提示；期满前不可发射，2026-09-08 用户）。</summary>
        internal static bool IsSurfGuidedLocking()
        {
            return _surfLocked && Time.unscaledTime - _surfLockT < SurfLockDelaySec;
        }

        /// <summary>对海/对地制导弹是否已真正"锁定"当前目标（0.5s 锁定延迟结束；开火第一下进入；视觉叠加/发射门控用）。</summary>
        internal static bool IsSurfGuidedLocked()
        {
            return _surfLocked && !IsSurfGuidedLocking();
        }

        /// <summary>当前选中弹是否半主动雷达弹（SARH；2026-09-09 用户：锁定状态不得超出载机雷达范围，并画雷达范围圈）。</summary>
        internal static bool IsCurrentSarhMissile()
        {
            try
            {
                if (!DirectFlightState.IsActive || _sels.Count == 0) return false;
                ObjectBase host = DirectFlightState.Piloted;
                if (host == null) return false;
                EnsureSelections(host);
                if (_sels.Count == 0) return false;
                _idx = Mathf.Clamp(_idx, 0, _sels.Count - 1);
                Sel sel = _sels[_idx];
                if (!sel.Hardpoint) return false;
                WeaponBase w = FirstLoadedForFile(sel.AmmoFile, out _, out _);
                if (w == null || w is Bomb) return false;
                AmmunitionParameters ap = Ammo(w);
                return ap != null && ap._guidanceType == AmmunitionParameters.GuidanceType.SemiActiveRadarHoming;
            }
            catch { return false; }
        }

        /// <summary>当前选中弹是否反辐射武器（ARM，guidanceType == AntiRadiationHoming；2026-09-09 用户）。</summary>
        internal static bool IsCurrentArmMissile()
        {
            try
            {
                if (!DirectFlightState.IsActive || _sels.Count == 0) return false;
                ObjectBase host = DirectFlightState.Piloted;
                if (host == null) return false;
                EnsureSelections(host);
                if (_sels.Count == 0) return false;
                _idx = Mathf.Clamp(_idx, 0, _sels.Count - 1);
                Sel sel = _sels[_idx];
                if (!sel.Hardpoint) return false;
                WeaponBase w = FirstLoadedForFile(sel.AmmoFile, out _, out _);
                if (w == null || w is Bomb) return false;
                AmmunitionParameters ap = Ammo(w);
                return ap != null && ap._guidanceType == AmmunitionParameters.GuidanceType.AntiRadiationHoming;
            }
            catch { return false; }
        }

        // ---- 传感器开机状态（SensorSystem._state，枚举 State：Idle/Enable/OpenSystem/WaitForOpenSystem/Run/…） ----
        private static FieldInfo _stateField;
        private static int _runStateValue = -1;

        /// <summary>某单位是否有雷达类传感器正在开机辐射（_state == Run；2026-09-09 用户：反辐射武器的可见目标）。</summary>
        internal static bool IsRadarEmitting(ObjectBase o)
        {
            try
            {
                if (o == null) return false;
                if (_obpField == null) _obpField = AccessTools.Field(typeof(ObjectBase), "_obp");
                if (_obpField == null) return false;
                object obp = _obpField.GetValue(o);
                if (obp == null) return false;
                if (_laserSensorF == null) _laserSensorF = AccessTools.Field(obp.GetType(), "_sensorSystems");
                if (_laserSensorF == null) return false;
                var systems = _laserSensorF.GetValue(obp) as System.Collections.IEnumerable;
                if (systems == null) return false;
                foreach (object sys in systems)
                {
                    if (sys == null) continue;
                    if (sys.GetType().Name.IndexOf("Radar", StringComparison.Ordinal) < 0) continue;
                    if (_stateField == null) _stateField = FindFieldHierarchy(sys.GetType(), "_state");
                    object st = _stateField != null ? _stateField.GetValue(sys) : null;
                    if (st == null) continue;
                    if (_runStateValue < 0)
                    {
                        try { _runStateValue = Convert.ToInt32(Enum.Parse(st.GetType(), "Run")); }
                        catch { _runStateValue = 4; }
                    }
                    if (Convert.ToInt32(st) == _runStateValue) return true; // 开机辐射
                }
                return false;
            }
            catch { return false; }
        }

        /// <summary>反辐射武器导引头是否覆盖该目标（2026-09-09 用户）：距离 ≤ 弹被动探测范围
        /// （_seekerPassiveRange；无则退 _seekerActiveRange / _maxLaunchRangeInMiles），角度 ≤ 导引头 FOV
        /// （_seekerGimbalFOV 优先、否则 _seekerFOV；都为 0 则不限角）。</summary>
        internal static bool ArmSeekerCovers(ObjectBase host, ObjectBase t)
        {
            try
            {
                if (host == null || t == null || host.transform == null || t.transform == null) return false;
                AmmunitionParameters ap = CurrentSelAmmo();
                if (ap == null) return false;
                Vector3 to = t.transform.position - host.transform.position;
                float dist = to.magnitude;

                float rng = ap._seekerPassiveRange;
                if (rng <= 0.01f) rng = ap._seekerActiveRange;
                if (rng <= 0.01f) rng = DirectFlightGeo.NmToUnity(ap._maxLaunchRangeInMiles);
                if (rng > 0.01f && dist > rng) return false;

                float cone = ap._seekerGimbalFOV;
                if (cone <= 0.01f) cone = ap._seekerFOV;
                if (cone > 0.01f && Vector3.Angle(to, host.transform.forward) > cone) return false;
                return true;
            }
            catch { return false; }
        }

        /// <summary>反辐射武器可见目标列表（2026-09-09 用户）：全单位表里筛"雷达开机 + 导引头覆盖"，**不筛阵营**
        /// （2026-09-09 用户：友/中立/敌只要有雷达开机都显示）。供 HUD 只显示这些辐射源 + 循环锁定使用。</summary>
        internal static List<ObjectBase> ArmRadarTargets(ObjectBase host)
        {
            var res = new List<ObjectBase>();
            try
            {
                if (host == null || host.transform == null) return res;
                var om = Singleton<ObjectsManager>.Instance;
                var all = new List<ObjectBase>();
                if (om != null)
                {
                    if (om.ListOfAllAIUnits != null) all.AddRange(om.ListOfAllAIUnits);
                    if (om.ListOfAllNonAIUnits != null) all.AddRange(om.ListOfAllNonAIUnits);
                }
                foreach (ObjectBase o in all)
                {
                    if (o == null || o.transform == null || ReferenceEquals(o, host)) continue;
                    if (o.IsDestroyed) continue;
                    if (!IsRadarEmitting(o)) continue;      // 只显示"打开雷达"的辐射源（不筛阵营）
                    if (!ArmSeekerCovers(host, o)) continue; // 只显示导引头范围内的
                    res.Add(o);
                }
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 反辐射目标枚举异常: " + e); }
            return res;
        }

        /// <summary>某单位是否装有雷达类传感器（**不判开关机**；2026-09-09 用户：反辐射数据链额外标记用）。</summary>
        internal static bool HasRadarSensorAny(ObjectBase o)
        {
            try
            {
                if (o == null) return false;
                if (_obpField == null) _obpField = AccessTools.Field(typeof(ObjectBase), "_obp");
                object obp = _obpField != null ? _obpField.GetValue(o) : null;
                if (obp == null) return false;
                if (_laserSensorF == null) _laserSensorF = AccessTools.Field(obp.GetType(), "_sensorSystems");
                var systems = _laserSensorF != null ? _laserSensorF.GetValue(obp) as System.Collections.IEnumerable : null;
                if (systems == null) return false;
                foreach (object sys in systems)
                {
                    if (sys == null) continue;
                    if (sys.GetType().Name.IndexOf("Radar", StringComparison.Ordinal) >= 0) return true;
                }
                return false;
            }
            catch { return false; }
        }

        /// <summary>某单位是否有"对空(AAW)弹药"的武器系统（SAM 发射能力；2026-09-09 用户）。</summary>
        internal static bool HasAawWeapons(ObjectBase o)
        {
            try
            {
                if (o == null) return false;
                if (_obpField == null) _obpField = AccessTools.Field(typeof(ObjectBase), "_obp");
                object obp = _obpField != null ? _obpField.GetValue(o) : null;
                if (obp == null) return false;
                if (_weaponSystemsField == null) _weaponSystemsField = AccessTools.Field(obp.GetType(), "_weaponSystems");
                var systems = _weaponSystemsField != null ? _weaponSystemsField.GetValue(obp) as System.Collections.IEnumerable : null;
                if (systems == null) return false;
                foreach (object sys in systems)
                {
                    if (sys == null) continue;
                    FieldInfo af = FindFieldHierarchy(sys.GetType(), "_ammoForEngage");
                    object ammo = af != null ? af.GetValue(sys) : null;
                    if (ammo == null) continue;
                    AmmunitionParameters ap = null;
                    FieldInfo apf = FindTypedField(ammo.GetType(), typeof(AmmunitionParameters));
                    if (apf != null) ap = apf.GetValue(ammo) as AmmunitionParameters;
                    if (ap == null)
                    {
                        FieldInfo f2 = FindFieldHierarchy(ammo.GetType(), "_ap");
                        if (f2 != null) ap = f2.GetValue(ammo) as AmmunitionParameters;
                    }
                    if (ap != null && AmmoTargetCode(ap) == 1) return true; // AAW=1 对空
                }
                return false;
            }
            catch { return false; }
        }

        /// <summary>某单位是否"SAM 阵地 / 雷达平台"（2026-09-09 用户，反辐射武器+数据链的额外标记）：
        /// 非空中 +（装有雷达类传感器 或 有对空发射能力）。**不管雷达是否开机**。</summary>
        internal static bool IsSamOrRadarSite(ObjectBase o)
        {
            try
            {
                if (o == null || o.transform == null) return false;
                if (DirectFlightHud.IsAir(o)) return false; // 只算水面/地面
                if (HasRadarSensorAny(o)) return true;
                return HasAawWeapons(o);
            }
            catch { return false; }
        }

        // ---- 雷达参数反射（2026-09-09）：_obp._sensorSystems → 雷达类传感器 ----
        private static FieldInfo _radarField;      // SensorSystemRadar._radar
        private static FieldInfo _rpField;         // Radar._rp
        private static FieldInfo _maxRangeField;   // RadarParameters._maxRange
        private static FieldInfo _hArcField;       // SensorSystem._horizontalViewArc (Vector2 度)
        private static FieldInfo _vArcField;       // SensorSystem._verticalViewArc (Vector2 度)

        /// <summary>宿主上"雷达类"传感器对象列表（类名含 Radar；无则空表）。</summary>
        private static List<object> RadarSystemsOf(ObjectBase host)
        {
            var list = new List<object>();
            try
            {
                if (host == null) return list;
                if (_obpField == null) _obpField = AccessTools.Field(typeof(ObjectBase), "_obp");
                if (_obpField == null) return list;
                object obp = _obpField.GetValue(host);
                if (obp == null) return list;
                if (_laserSensorF == null) _laserSensorF = AccessTools.Field(obp.GetType(), "_sensorSystems");
                if (_laserSensorF == null) return list;
                var systems = _laserSensorF.GetValue(obp) as System.Collections.IEnumerable;
                if (systems == null) return list;
                foreach (object sys in systems)
                {
                    if (sys == null) continue;
                    if (sys.GetType().Name.IndexOf("Radar", StringComparison.Ordinal) < 0) continue;
                    list.Add(sys);
                }
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 枚举雷达传感器异常: " + e); }
            return list;
        }

        /// <summary>宿主雷达最大作用距离（unity 压缩单位；读 _radar._rp._maxRange 取最大；无雷达/取不到返 0）。</summary>
        internal static float HostRadarMaxRangeUnity(ObjectBase host)
        {
            float best = 0f;
            try
            {
                foreach (object sys in RadarSystemsOf(host))
                {
                    if (_radarField == null) _radarField = FindFieldHierarchy(sys.GetType(), "_radar");
                    object radar = _radarField != null ? _radarField.GetValue(sys) : null;
                    if (radar == null) continue;
                    if (_rpField == null) _rpField = FindFieldHierarchy(radar.GetType(), "_rp");
                    object rp = _rpField != null ? _rpField.GetValue(radar) : null;
                    if (rp == null) continue;
                    if (_maxRangeField == null) _maxRangeField = FindFieldHierarchy(rp.GetType(), "_maxRange");
                    object mv = _maxRangeField != null ? _maxRangeField.GetValue(rp) : null;
                    if (mv is float f && f > best) best = f;
                }
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 读雷达最大距离异常: " + e); }
            return best;
        }

        /// <summary>宿主雷达视场角（SensorSystem._horizontalViewArc/_verticalViewArc，度；取水平弧最宽的那部雷达）。
        /// 有雷达返 true。供半主动弹角度门控 + 第三人称视场锥（2026-09-09 用户："看有没有超出角度"）。</summary>
        internal static bool TryGetRadarViewArcs(ObjectBase host, out Vector2 hArc, out Vector2 vArc)
        {
            hArc = new Vector2(-180f, 180f);
            vArc = new Vector2(-90f, 90f);
            bool found = false;
            float bestW = -1f;
            try
            {
                foreach (object sys in RadarSystemsOf(host))
                {
                    if (_hArcField == null) _hArcField = FindFieldHierarchy(sys.GetType(), "_horizontalViewArc");
                    if (_vArcField == null) _vArcField = FindFieldHierarchy(sys.GetType(), "_verticalViewArc");
                    object hv = _hArcField != null ? _hArcField.GetValue(sys) : null;
                    object vv = _vArcField != null ? _vArcField.GetValue(sys) : null;
                    if (!(hv is Vector2 h)) continue;
                    Vector2 v = vv is Vector2 vv2 ? vv2 : new Vector2(-90f, 90f);
                    float w = Mathf.Abs(h.y - h.x);
                    if (w > bestW) { bestW = w; hArc = h; vArc = v; found = true; }
                }
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 读雷达视场角异常: " + e); }
            return found;
        }

        /// <summary>某世界方向是否在宿主雷达视场角内（水平/垂直 arc 内；多雷达任一覆盖即可；无雷达数据返 true 不限制）。
        /// 用于半主动弹锁定角度门控（2026-09-09 用户）。</summary>
        internal static bool RadarViewContains(ObjectBase host, Vector3 worldDir)
        {
            try
            {
                if (host == null || host.transform == null || worldDir.sqrMagnitude < 0.0001f) return true;
                var radars = RadarSystemsOf(host);
                if (radars.Count == 0) return true; // 无雷达数据：不限制
                Vector3 ld = host.transform.InverseTransformDirection(worldDir.normalized);
                float az = Mathf.Atan2(ld.x, ld.z) * Mathf.Rad2Deg;                        // 右正
                float el = Mathf.Asin(Mathf.Clamp(ld.y, -1f, 1f)) * Mathf.Rad2Deg;         // 上正
                foreach (object sys in radars)
                {
                    if (_hArcField == null) _hArcField = FindFieldHierarchy(sys.GetType(), "_horizontalViewArc");
                    if (_vArcField == null) _vArcField = FindFieldHierarchy(sys.GetType(), "_verticalViewArc");
                    object hv = _hArcField != null ? _hArcField.GetValue(sys) : null;
                    object vv = _vArcField != null ? _vArcField.GetValue(sys) : null;
                    if (!(hv is Vector2 h)) continue;
                    Vector2 v = vv is Vector2 vv2 ? vv2 : new Vector2(-90f, 90f);
                    if (az >= h.x - 0.01f && az <= h.y + 0.01f && el >= v.x - 0.01f && el <= v.y + 0.01f)
                        return true;
                }
                return false;
            }
            catch { return true; }
        }

        /// <summary>当前武器是否"非 IR 制导导弹"（雷达/主动/半主动等空空弹，非枪炮/炸弹/IR 弹）。
        /// 判定：挂架(Hardpoint) + 装弹非 Bomb + guidanceType != IRHoming。供非 IR 导弹"未启用/锁定"视觉（2026-09-07 用户）。</summary>
        internal static bool IsCurrentNonIrMissile()
        {
            try
            {
                if (!DirectFlightState.IsActive || _sels.Count == 0) return false;
                ObjectBase host = DirectFlightState.Piloted;
                if (host == null) return false;
                EnsureSelections(host);
                if (_sels.Count == 0) return false;
                _idx = Mathf.Clamp(_idx, 0, _sels.Count - 1);
                Sel sel = _sels[_idx];
                if (!sel.Hardpoint) return false; // 枪炮/CIWS 非导弹
                WeaponBase w = FirstLoadedForFile(sel.AmmoFile, out _, out _); // 合并弹药跨系统找弹
                if (w == null) return false;
                if (w is Bomb) return false;      // 炸弹非导弹
                AmmunitionParameters ap = Ammo(w);
                if (ap == null) return false;
                if (ap._guidanceType == AmmunitionParameters.GuidanceType.IRHoming) return false;
                // 2026-09-07：对海/对地(ASuW/ASW)由独立的"启用/未启用"机制管，不属于"非IR空空弹"状态机
                int tc = AmmoTargetCode(ap);
                if (tc == 2 || tc == 3) return false;
                return true;
            }
            catch { return false; }
        }

        /// <summary>调试：打印当前 IR 弹识别标志（isRearAspectOnly/targetRearCone/导引头参数），
        /// 用于查"是否被 mod 误判成仅尾后"（2026-09-06，PL-8B 尾后锁不上问题）。</summary>
        internal static void LogCurrentIrAmmoFlags(string why)
        {
            try
            {
                AmmunitionParameters ap = CurrentSelAmmo();
                if (ap == null) return;
                DirectFlightDebug.Info("DirectFlight: IR 弹[" + (ap._ammunitionFileName ?? "?") + "](" + why + ") "
                    + "guidance=" + ap._guidanceType
                    + " isRearAspectOnly=" + ap._isRearAspectOnly
                    + " rearCone=" + ap._targetRearCone.ToString("0.0") + "°"
                    + " seekerPassive=" + ap._seekerPassiveRange.ToString("0.0")
                    + " seekerActive=" + ap._seekerActiveRange.ToString("0.0")
                    + " gimbal=" + ap._seekerGimbalFOV.ToString("0.0") + "°"
                    + " fov=" + ap._seekerFOV.ToString("0.0") + "°"
                    + " maxLaunch=" + ap._maxLaunchRangeInMiles.ToString("0.0") + "nm");
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: IR 弹标志打印异常: " + e); }
        }

        /// <summary>当前 IR 弹导引头视界角 SeekerGimbalFOV（度；无/取不到返回 0）。</summary>
        internal static float CurrentSeekerGimbalDeg()
        {
            try
            {
                AmmunitionParameters ap = CurrentSelAmmo();
                if (ap == null || ap._seekerGimbalFOV <= 0.01f) return 0f;
                return ap._seekerGimbalFOV;
            }
            catch { return 0f; }
        }

        /// <summary>当前武器最大射程（海里；无则 0）。</summary>
        internal static float CurrentMaxLaunchRangeMiles()
        {
            try
            {
                AmmunitionParameters ap = CurrentSelAmmo();
                return ap == null ? 0f : ap._maxLaunchRangeInMiles;
            }
            catch { return 0f; }
        }

        /// <summary>某目标当前可否被 IR 获取/锁定（原版语义，2026-09-06 用户口径）：
        /// ① 距离 ≤ _seekerPassiveRange × SensorUtils.CalculateIRScalingFactor(目标, 射手位置) —— **所有 IR 弹**都按
        ///    敌方姿态缩小 IR 探测范围（原版 IRSeeker.isInRange 即如此：直接比 unity 距离，_seekerPassiveRange 就是世界压缩单位，勿再 ×1852/转 nm）；
        /// ② 仅尾后弹(_isRearAspectOnly)：射手还须在目标尾后 _targetRearCone 半角内（"尾后是另外的"限制）。
        /// _seekerPassiveRange 缺数据时回退 cfg.IrLockRangeNm(海里)。</summary>
        internal static bool IrCanAcquire(ObjectBase host, ObjectBase target)
        {
            try
            {
                if (host == null || target == null || host.transform == null || target.transform == null) return false;
                AmmunitionParameters ap = CurrentSelAmmo();
                if (ap == null) return false;
                float dist = (target.transform.position - host.transform.position).magnitude;
                float mul = DirectFlightConfig.Loaded.IrRangeMul;
                if (mul <= 0f) mul = 1f;

                float passive = ap._seekerPassiveRange * mul;
                if (passive > 0.01f)
                {
                    if (dist > IrEffectiveRangeUnity(host, target)) return false; // 距离 × 敌方姿态乘数
                }
                else
                {
                    float fallback = DirectFlightGeo.NmToUnity(DirectFlightConfig.Loaded.IrLockRangeNm) * mul;
                    if (dist > fallback) return false;
                }

                if (ap._isRearAspectOnly && ap._targetRearCone > 0.01f)
                {
                    Vector3 fromT = host.transform.position - target.transform.position; // 目标→射手
                    if (Vector3.Angle(fromT, -target.transform.forward) > ap._targetRearCone)
                        return false; // 不在目标尾后锥内（仅尾后弹）
                }
                return true;
            }
            catch { return false; }
        }

        /// <summary>目标当前姿态下的 IR 有效锁距（世界压缩单位）= _seekerPassiveRange × CalculateIRScalingFactor；
        /// 无被动数据回退 cfg.IrLockRangeNm(海里→单位)。供 TryLock/日志用。</summary>
        internal static float IrEffectiveRangeUnity(ObjectBase host, ObjectBase target)
        {
            try
            {
                AmmunitionParameters ap = CurrentSelAmmo();
                if (ap == null || host == null || target == null) return 0f;
                float mul = DirectFlightConfig.Loaded.IrRangeMul;
                if (mul <= 0f) mul = 1f;
                float passive = ap._seekerPassiveRange * mul;
                if (passive <= 0.01f)
                    return DirectFlightGeo.NmToUnity(DirectFlightConfig.Loaded.IrLockRangeNm) * mul;
                float factor = SensorUtils.CalculateIRScalingFactor(target, host.transform.position);
                return passive * factor;
            }
            catch { return 0f; }
        }

        /// <summary>导引头搜索视场（度）：先 _seekerFOV，再 _wideSeekerFOV，再 _narrowSeekerFOV；无则 0。</summary>
        internal static float CurrentSeekerSearchFovDeg()
        {
            try
            {
                AmmunitionParameters ap = CurrentSelAmmo();
                if (ap == null) return 0f;
                if (ap._seekerFOV > 0.01f) return ap._seekerFOV;
                if (ap._wideSeekerFOV > 0.01f) return ap._wideSeekerFOV;
                if (ap._narrowSeekerFOV > 0.01f) return ap._narrowSeekerFOV;
                return 0f;
            }
            catch { return 0f; }
        }

        /// <summary>是否仅尾后热源可锁（IR 老式弹）。</summary>
        internal static bool CurrentIsRearAspectOnly()
        {
            try
            {
                AmmunitionParameters ap = CurrentSelAmmo();
                return ap != null && ap._isRearAspectOnly;
            }
            catch { return false; }
        }

        /// <summary>尾锥半角（度，目标后向）；无数据回退 0。</summary>
        internal static float CurrentRearConeDeg()
        {
            try
            {
                AmmunitionParameters ap = CurrentSelAmmo();
                if (ap == null || ap._targetRearCone <= 0.01f) return 0f;
                return ap._targetRearCone;
            }
            catch { return 0f; }
        }

        /// <summary>在 WeaponSystem（挂架 _weapons 或导弹发射箱各容器 _weapons）里找第一个同弹药且未发射的 WeaponBase。</summary>
        private static WeaponBase FindLoaded(WeaponSystem sys, string file)
        {
            foreach (WeaponBase w in LoadedWeaponsOf(sys))
            {
                if (w == null || w.isLaunched()) continue;
                AmmunitionParameters ap = Ammo(w);
                if (ap != null && ap._ammunitionFileName == file) return w;
            }
            return null;
        }

        /// <summary>在导弹发射箱(Launcher)各容器里找第一个同弹药且未发射的 WeaponBase，并带出所在容器（供发射后从容器 _weapons 移除）。</summary>
        private static WeaponBase FindLoadedInLauncher(WeaponSystem sys, string file, out WeaponContainer container)
        {
            container = null;
            if (!(sys is WeaponSystemLauncher)) return null;
            if (sys._containers == null) return null;
            foreach (WeaponContainer c in sys._containers)
            {
                if (c == null || c._weapons == null) continue;
                foreach (WeaponBase w in c._weapons)
                {
                    if (w == null || w.isLaunched()) continue;
                    AmmunitionParameters ap = Ammo(w);
                    if (ap != null && ap._ammunitionFileName == file)
                    {
                        container = c;
                        return w;
                    }
                }
            }
            return null;
        }

        /// <summary>读 WeaponBase / Ammunition 的 AmmunitionParameters（_ap 字段按类型链查）。</summary>
        private static AmmunitionParameters Ammo(WeaponBase w)
        {
            try
            {
                if (_weaponApField == null) _weaponApField = FindField(w.GetType(), "_ap");
                if (_weaponApField == null) return null;
                return _weaponApField.GetValue(w) as AmmunitionParameters;
            }
            catch { return null; }
        }

        /// <summary>武器系统显示名：_vwp._systemName，失败回退类型名。</summary>
        private static string SystemName(WeaponSystem sys)
        {
            try
            {
                if (_vwpField == null) _vwpField = FindField(sys.GetType(), "_vwp");
                if (_vwpField != null)
                {
                    object wp = _vwpField.GetValue(sys);
                    if (wp != null)
                    {
                        if (_systemNameField == null) _systemNameField = FindField(wp.GetType(), "_systemName");
                        if (_systemNameField != null && _systemNameField.GetValue(wp) is string nm && !string.IsNullOrEmpty(nm))
                            return nm;
                    }
                }
            }
            catch { }
            string n = sys.GetType().Name;
            return n.Replace("WeaponSystem", "");
        }

        /// <summary>从 t 沿继承链向上找第一个命名字段（反射私有也可见）。</summary>
        private static FieldInfo FindField(Type t, string name)
        {
            for (Type cur = t; cur != null; cur = cur.BaseType)
            {
                FieldInfo f = cur.GetField(name,
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (f != null) return f;
            }
            return null;
        }
    }
}
