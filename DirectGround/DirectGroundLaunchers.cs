using System;
using System.Collections.Generic;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace DirectGroundMod
{
    /// <summary>
    /// 直控单位的导弹发射器装填周期。
    /// 原版这套流程只在 AI 交战链路（getContainer → triggerLoadSystem）里才会走：
    /// 玩家直控时没有交战任务，打完最后一发后除了 StartReload 计时外什么动画都不做。
    /// 这里按“一个发射器能装多少发”统计：全部发射单元打空后才进入
    /// 转到 RestAngles/LoadAngles → 关闭系统/降甲板 → 卸载/装填动画 → 重新开启 的完整周期。
    /// </summary>
    internal static class DirectGroundLaunchers
    {
        private sealed class Cycle
        {
            public bool Active;          // 处于本 mod 驱动的装填周期
            public bool LoadTriggered;   // 已触发原版 updateLoadSystem 状态机
            public bool LoggedEmpty;     // “全部打完”日志只打一次
            public int Capacity;         // 本 WS 一整套装填的载弹数（诊断）
        }

        private static readonly Dictionary<WeaponSystemLauncher, Cycle> _cycles =
            new Dictionary<WeaponSystemLauncher, Cycle>();
        private static readonly List<WeaponSystemLauncher> _deadKeys = new List<WeaponSystemLauncher>();

        internal static void Reset()
        {
            _cycles.Clear();
            _deadKeys.Clear();
        }

        /// <summary>
        /// 原版 launch() 打空时会立刻 triggerLoadSystem（ReloadsLowerDeck 的降甲板动画就开始转了）。
        /// 直控单位要求“等装填倒计时结束再转装填角/做动画”，所以倒计时期间把原版的自动触发挡掉，
        /// 由本类的 Tick 在倒计时结束时再调用。
        /// </summary>
        internal static void ApplyPatches(Harmony h)
        {
            try
            {
                var m = AccessTools.Method(typeof(WeaponSystemLauncher), "triggerLoadSystem");
                if (m == null) { DirectGroundDebug.Warn("未找到 WeaponSystemLauncher.triggerLoadSystem"); return; }
                h.Patch(m, prefix: new HarmonyMethod(typeof(DirectGroundLaunchers), nameof(TriggerLoadSystemPrefix)));
                // 转装填角：原版 moveToLoadPosition 只查传感器 _isGuiding，指令线/线导弹不会置位；
                // 这里补上扩展判断，引导中不转/不关系统（状态机停在 MoveToLoadPosition，_isReloading 被顶住）
                var mv = AccessTools.Method(typeof(WeaponSystem), "moveToLoadPosition");
                if (mv != null)
                    h.Patch(mv, prefix: new HarmonyMethod(typeof(DirectGroundLaunchers), nameof(MoveToLoadPositionPrefix)));
                DirectGroundDebug.Info("已挂载发射器装载触发/转装填角补丁（引导中等待、倒计时结束/原版时机装载）");
            }
            catch (Exception e) { DirectGroundDebug.Warn("发射器装载触发补丁失败: " + e.Message); }
        }

        private static bool MoveToLoadPositionPrefix(WeaponSystem __instance, ref bool __result)
        {
            try
            {
                var l = __instance as WeaponSystemLauncher;
                if (l != null && DirectGroundState.DirectHost(l._baseObject))
                {
                    // 引导中：不转装填角、不关系统（状态机停在 MoveToLoadPosition 等引导结束）
                    if (Guiding(l)) { __result = false; return false; }
                    // 直控时炮塔始终归 AIM 控制：直接“视为已到装填角”，跳过原版旋转，
                    // 否则装填动画期间炮塔会被拖向 RestAngles/LoadAngles（玩家感觉被扯）。
                    __result = true;
                    return false;
                }
            }
            catch { }
            return true;
        }

        private static bool TriggerLoadSystemPrefix(WeaponSystemLauncher __instance)
        {
            try
            {
                if (__instance == null || !DirectGroundState.DirectHost(__instance._baseObject)) return true;
                // ReloadsLowerDeck：必须让原版打空即触发装载状态机。
                // 它在 MoveToLoadPosition 里自己检查 WaitWhileSensorIsGuiding（引导中不转/不关系统），
                // 同时 _isReloading 被顶住 → 不会走 OnUpdate 结尾的“预装填瞬间补弹”分支，
                // 这样 CloseSystemAnimation 等装载动画才不会被跳过。
                if (__instance._vwp != null &&
                    __instance._vwp._loadingType == WeaponSystem.LoadingType.ReloadsLowerDeck) return true;
                // 其它类型：引导中不开始装载（原版没有靠状态机顶住计时，会被瞬间预装填绕过动画）
                if (Guiding(__instance)) return false;
                // 原版是在装填计时结束、需要下一发时才由 getContainer 触发，这里同样等倒计时结束
                if (!__instance._isReloading) return true;
                return CountdownRemaining(__instance) <= 0.05f;
            }
            catch { }
            return true;
        }

        /// <summary>
        /// 武器系统是否正在“转装填角/关系统/动画”这一段（AimAll 不再抢它的方向机/高低机）。
        /// 注意：装填倒计时期间不算（发射架仍跟 AIM），只有倒计时结束、真正开始装载流程时才算。
        /// </summary>
        internal static bool IsCycling(WeaponSystem ws)
        {
            var l = ws as WeaponSystemLauncher;
            if (l == null) return false;
            Cycle c;
            // 引导中一律不冻结：让 AIM 继续控制发射架（原版状态机会停在 MoveToLoadPosition 等引导）
            if (Guiding(l)) return false;
            if (_cycles.TryGetValue(l, out c) && c.Active && c.LoadTriggered) return true;
            if (l._state == WeaponSystemLauncher.State.Idle) return false;
            return true;
        }

        private static System.Reflection.FieldInfo _reloadStartField;

        /// <summary>装填倒计时剩余秒数（原版 _remainingReloadTime 在刚 StartReload 时还没刷新，这里按 _reloadStartTime 算）。</summary>
        internal static float CountdownRemaining(WeaponSystemLauncher l)
        {
            if (l == null || l._vwp == null) return 0f;
            float total = Mathf.Max(0f, l._vwp._magazineReloadTime);
            double start = -1000.0;
            try
            {
                if (_reloadStartField == null) _reloadStartField = AccessTools.Field(typeof(WeaponSystem), "_reloadStartTime");
                if (_reloadStartField != null)
                {
                    object v = _reloadStartField.GetValue(l);
                    if (v is double d) start = d;
                }
            }
            catch { }
            double elapsed = GameTime.missionElapsedTime - start;
            return Mathf.Max(0f, total - (float)elapsed);
        }

        internal static bool IsGroupCycling(WeaponGroup g)
        {
            if (g == null) return false;
            foreach (var m in g.Members)
                if (m != null && IsCycling(m)) return true;
            return false;
        }

        /// <summary>发射器是否还没准备好（装填计时、装填动画、关闭/开启动画中）。</summary>
        internal static bool IsBusy(WeaponSystemLauncher l)
        {
            if (l == null) return false;
            if (l._isReloading) return true;
            Cycle c;
            if (_cycles.TryGetValue(l, out c) && c.Active) return true;
            // 已经打空但状态机还没走完（例如 reload 计时先结束、动画还在跑）
            return l._state != WeaponSystemLauncher.State.Idle && LoadedCount(l) == 0;
        }

        internal static bool IsGroupBusy(WeaponGroup g)
        {
            if (g == null) return false;
            foreach (var m in g.Members)
            {
                var l = m as WeaponSystemLauncher;
                if (l != null && IsBusy(l)) return true;
            }
            return false;
        }

        /// <summary>该发射器一整套装填能装多少发（当前载弹 + 各容器还能装多少，含 density 多联装）。</summary>
        internal static int CapacityOf(WeaponSystemLauncher l, Ammunition ammo)
        {
            if (l == null || l._containers == null) return 0;
            int n = 0;
            for (int i = 0; i < l._containers.Count; i++)
            {
                var c = l._containers[i];
                if (c == null) continue;
                n += c._weapons != null ? c._weapons.Count : 0;
                try { n += c.LoadableCount(ammo); } catch { }
            }
            return n;
        }

        /// <summary>进入操控时：LoadAngles=Any（或没写 LoadAngles）的发射器改成用 RestAngles 装填。</summary>
        internal static void ConfigureLoadAngles(LandUnit host)
        {
            if (host == null || host._obp == null || host._obp._weaponSystems == null) return;
            foreach (var ws in host._obp._weaponSystems)
            {
                var l = ws as WeaponSystemLauncher;
                if (l == null || l._vwp == null) continue;
                var v = l._vwp;
                if (!v._anyLoadAngle && v._loadAngles != Vector2.zero) continue;
                Vector2 rest = v._restAngles;
                v._anyLoadAngle = false;
                v._loadAngles = rest;
                DirectGroundDebug.Info("[发射器] " + Name(l) + " 未定义装填角 → 使用 RestAngles(" +
                    rest.x.ToString("0.#") + "," + rest.y.ToString("0.#") + ") 作为装填角");
            }
        }

        /// <summary>每帧（所有视角路径都会调用）：驱动直控发射器的装填周期。</summary>
        internal static void Tick()
        {
            if (!DirectGroundState.IsActive) return;
            var host = DirectGroundState.Host;
            if (host == null || host._obp == null || host._obp._weaponSystems == null) return;

            _deadKeys.Clear();
            foreach (var kv in _cycles)
                if (kv.Key == null || kv.Key._baseObject == null) _deadKeys.Add(kv.Key);
            for (int i = 0; i < _deadKeys.Count; i++) _cycles.Remove(_deadKeys[i]);

            foreach (var ws in host._obp._weaponSystems)
            {
                var l = ws as WeaponSystemLauncher;
                if (l == null || l._vwp == null) continue;
                try { TickLauncher(l); }
                catch (Exception e) { DirectGroundDebug.Warn("发射器装填周期异常: " + e.Message); }
            }
        }

        private static void TickLauncher(WeaponSystemLauncher l)
        {
            if (l._vwp._perContainerReload) return;   // 单元独立装填：原版自己按格计时，不接管
            if (l.Inoperable.Value) return;

            Cycle c;
            if (!_cycles.TryGetValue(l, out c)) { c = new Cycle(); _cycles[l] = c; }

            int loaded = LoadedCount(l);
            Ammunition ammo0 = l._ammoForEngage != null ? l._ammoForEngage : l._ammunitionOnWeapon;
            // 换弹种：容器里还有弹，但没有当前弹种 → 同样要走一次卸载/装填周期
            bool typeMismatch = loaded > 0 && ammo0 != null && ammo0._ap != null &&
                                l.getLoadedAmmoCount(ammo0) <= 0 && l._ammunitionOnWeapon != null;

            if (loaded > 0 && !typeMismatch)
            {
                if (!c.Active) return;
                // 装填完成：所有状态机回到 Idle 后重新开系统，下一发可以正常发射
                if (l._state == WeaponSystemLauncher.State.Idle && !l._isReloading)
                {
                    try { l.openSystem(); } catch { }
                    DirectGroundDebug.Info("[发射器] " + Name(l) + " 装填完成，载弹 " + loaded + " 发");
                    c.Active = false; c.LoadTriggered = false; c.LoggedEmpty = false; c.Capacity = 0;
                }
                return;
            }

            // ---- 全部发射单元已打空（或需要换弹种） ----
            Ammunition ammo = ammo0;
            if (ammo == null || ammo._ap == null) { EndCycle(c); return; }
            if (MagazineCount(l, ammo) <= 0) { EndCycle(c); return; }

            if (!c.Active)
            {
                if (!c.LoggedEmpty)
                {
                    c.LoggedEmpty = true;
                    DirectGroundDebug.Info("[发射器] " + Name(l) + " 已打空/需换弹种（一套 " +
                        CapacityOf(l, ammo) + " 发），进入装填周期");
                }
                if (!l._isReloading)
                {
                    // WaitWhileSensorIsGuiding：还在制导时不进入装填/关闭系统
                    if (Guiding(l)) return;
                    l.StartReload();
                }
                c.Active = true;
                c.LoadTriggered = false;
                c.Capacity = CapacityOf(l, ammo);
            }

            if (c.LoadTriggered) return;

            // 原版已经触发装载（ReloadsLowerDeck 打空即装载）：直接采纳。
            // 但如果还在引导（指令线/线导/传感器），先不接管——否则 turret 会被冻在
            // MoveToLoadPosition（我们的 moveToLoadPosition Prefix 又拦着不让转），玩家拉不动炮塔。
            if (l._state != WeaponSystemLauncher.State.Idle)
            {
                if (Guiding(l)) return;
                c.LoadTriggered = true;
                return;
            }

            // 引导中不开始装载（原版 moveToLoadPosition 也会拦，这里提前拦住关闭系统）
            if (Guiding(l)) return;

            // 非 ReloadsLowerDeck：原版是在装填计时结束、需要下一发时才由 getContainer 触发装载；
            // 这里同样等倒计时结束，再进入“转到 RestAngles/LoadAngles → 装填动画”。
            // ReloadsLowerDeck 保持原版“打空即装载”：引导结束后立刻触发，不等倒计时。
            if (l._vwp._loadingType != WeaponSystem.LoadingType.ReloadsLowerDeck &&
                l._isReloading && CountdownRemaining(l) > 0.05f) return;

            l.triggerLoadSystem();
            c.LoadTriggered = true;
            DirectGroundDebug.Info("[发射器] " + Name(l) + " 倒计时结束，开始装载：类型=" +
                (l._vwp._loadingType == WeaponSystem.LoadingType.ReloadsLowerDeck ? "降甲板(ReloadsLowerDeck)" : l._vwp._loadingType.ToString()) +
                " 装填角=(" + l._vwp._loadAngles.x.ToString("0.#") + "," + l._vwp._loadAngles.y.ToString("0.#") + ")");
        }

        private static void EndCycle(Cycle c)
        {
            c.Active = false;
            c.LoadTriggered = false;
            c.Capacity = 0;
        }

        private static int LoadedCount(WeaponSystemLauncher l)
        {
            try { return l.getNumberOfAmmunitionInAllContainers(); }
            catch { return 0; }
        }

        private static int MagazineCount(WeaponSystemLauncher l, Ammunition ammo)
        {
            try { return l.getMagazineAmmoCount(ammo); }
            catch { return 0; }
        }

        /// <summary>
        /// WaitWhileSensorIsGuiding：本发射器还在“引导”时返回 true。
        /// 除了原版的传感器 `_isGuiding`，对**指令线/线导**导弹也按“引导中”处理——
        /// 这类弹没有传感器 `_isGuiding`（原版 `IsTubeHoldingWire` 又只管鱼雷），
        /// mod 的指令线制导还要持续用发射架的炮口/AIM 线喂弹，装填转动会打断它。
        /// </summary>
        private static bool Guiding(WeaponSystemLauncher l)
        {
            var v = l != null ? l._vwp : null;
            if (v == null || !v._waitWhileSensorIsGuiding) return false;
            if (v._associatedSensors != null)
            {
                for (int i = 0; i < v._associatedSensors.Count; i++)
                {
                    var s = v._associatedSensors[i];
                    if (s != null && s._isGuiding) return true;
                }
            }
            // 指令线/线导导弹仍在飞：发射架必须继续提供指令线（mod 用炮口/AIM 线喂弹）
            var launched = l._launchedWeapons;
            if (launched != null)
            {
                for (int i = 0; i < launched.Count; i++)
                {
                    var w = launched[i];
                    if (w == null || w.IsDestroyed) continue;
                    try { if (w.ConnectionLostForever.Value) continue; } catch { }
                    var ap = w._ap;
                    if (ap == null) continue;
                    var mc = ap._midCourseCorrection;
                    if (mc != null && (mc.IsWireGuided || mc.IsRadioCommand)) return true;
                }
            }
            return false;
        }

        private static string Name(WeaponSystemLauncher l)
        {
            try { return l._vwp != null ? l._vwp._systemName : "?"; }
            catch { return "?"; }
        }
    }
}
