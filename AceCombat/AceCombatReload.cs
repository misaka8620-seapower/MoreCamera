using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace AceCombatMod
{
    /// <summary>
    /// 全场飞机的"打完再装填"（同控制 mod 皇牌空战里的 15s 装填规则，这里是给其它所有飞机做）。
    ///
    /// 原版打完就没了：挂架发射会把 WeaponBase 从 WeaponSystemHardpoint._weapons 移除并 decreaseLoadedAmmoCount，
    /// 之后既没有弹体实例、计数也为 0。所以补弹要两步一起：
    ///   ① 用私有 createAmmunitionObjectInstance(文件名, 生成位置, 站旋转, 站父物体, 参数) 在原挂点重建弹体；
    ///   ② increaseLoadedAmmoCount(文件名) 把弹药计数加回去。
    /// 生成位置用"同型挂弹现存实例"的变换（parent + localPosition + localEulerAngles）做模板——
    /// 打光某型弹时模板来自它打光前最后一次看到的实例，所以不会再打光后丢位置。
    ///
    /// 机炮/CIWS 这类走弹药库计数的（非 Hardpoint 系统），直接按"满弹量"在 15s 后回满。
    /// 被控制 mod 操纵的那一架默认跳过（它自己那套 15s 装填由控制 mod 管）。
    /// </summary>
    internal static class AceCombatReload
    {
        private sealed class Slot
        {
            public WeaponSystemHardpoint Hp;
            public string File;
            public ObjectBase Host;
            public int Full;          // 见过的满弹量
            public float NextAt;      // 下一次补弹时刻（0=不缺弹）
            public GameObject Parent;
            public Vector3 LocalPos;
            public Vector3 LocalEul;
            public float Mass;
            public float FuelMass;
        }

        private sealed class Mag
        {
            public WeaponSystem Sys;
            public string File;
            public int Full;
            public float NextAt;
        }

        private static readonly Dictionary<WeaponSystemHardpoint, List<Slot>> Slots =
            new Dictionary<WeaponSystemHardpoint, List<Slot>>();
        private static readonly Dictionary<WeaponSystem, Mag> Mags = new Dictionary<WeaponSystem, Mag>();
        // 发射箱容器补弹计时（按容器，秒）
        private static readonly Dictionary<WeaponContainer, float> _cellNext = new Dictionary<WeaponContainer, float>();

        private static MethodInfo _createM;
        private static float _nextScan;
        private static float _nextPurge;
        private const float ScanInterval = 0.5f;

        /// <summary>面板显示用：正在跟踪的挂弹点位 / 弹药库数量。</summary>
        public static int SlotCount { get { return Slots.Count; } }
        public static int MagCount { get { return Mags.Count; } }

        public static void Tick(bool aceOn)
        {
            try
            {
                var cfg = AceCombatConfig.Loaded;
                if (!aceOn) { Slots.Clear(); Mags.Clear(); _cellNext.Clear(); return; }
                if (!cfg.AceReloadEnabled) return;
                if (Time.unscaledTime < _nextScan) return;
                _nextScan = Time.unscaledTime + ScanInterval;

                var list = AceCombatUnits.AllAircraft();
                for (int i = 0; i < list.Count; i++)
                {
                    ObjectBase o = list[i];
                    if (o == null) continue;
                    if (!cfg.ApplyToPilotedUnit && AceCombatUnits.IsPiloted(o)) continue;
                    ScanUnit(o, cfg);
                }
                PurgeStale();
            }
            catch (Exception e)
            {
                AceCombatDebug.Info("AceCombat: 装填扫描异常: " + e);
            }
        }

        private static void ScanUnit(ObjectBase o, AceCombatConfig cfg)
        {
            List<WeaponSystem> systems = AceCombatUnits.WeaponSystemsOf(o);
            if (systems == null) return;
            for (int i = 0; i < systems.Count; i++)
            {
                WeaponSystem sys = systems[i];
                if (sys == null) continue;
                if (sys is WeaponSystemHardpoint hp) HandleHardpoint(o, hp, cfg);
                else if (sys is WeaponSystemLauncher lc) HandleLauncher(lc, cfg); // 发射箱/侧弹仓（容器）
                else HandleMagazine(sys, cfg);
            }
        }

        // ---------------- 挂架 ----------------

        private static void HandleHardpoint(ObjectBase o, WeaponSystemHardpoint hp, AceCombatConfig cfg)
        {
            List<WeaponBase> weapons = hp._weapons;
            if (weapons == null) return;
            List<Slot> list = GetSlots(hp);

            // ① 观察现役挂弹：刷新模板（位置/姿态/质量）与"满弹量"
            for (int i = 0; i < weapons.Count; i++)
            {
                WeaponBase w = weapons[i];
                if (w == null || w.transform == null) continue;
                AmmunitionParameters ap = w._ap;   // WeaponBase._ap 是 public 字段
                if (ap == null || string.IsNullOrEmpty(ap._ammunitionFileName)) continue;
                Slot s = GetSlot(list, hp, ap._ammunitionFileName);
                s.Host = o;
                if (w.transform.parent != null) s.Parent = w.transform.parent.gameObject;
                s.LocalPos = w.transform.localPosition;
                s.LocalEul = w.transform.localEulerAngles;
                s.Mass = ap._massInKg;
                s.FuelMass = ap._fuelMassInKg;
                int cnt = CountOf(hp, ap._ammunitionFileName);
                if (cnt > s.Full) s.Full = cnt;
            }

            // ② 缺弹则按间隔原位补回
            float now = Time.unscaledTime;
            for (int i = 0; i < list.Count; i++)
            {
                Slot s = list[i];
                if (s.Full <= 0) continue;
                int cur = CountOf(hp, s.File);
                if (cur >= s.Full) { s.NextAt = 0f; continue; }
                if (s.NextAt <= 0f) s.NextAt = now + cfg.AceReloadSec;
                if (now < s.NextAt) continue;
                if (SpawnOne(s, hp)) s.NextAt = cur + 1 >= s.Full ? 0f : now + cfg.AceReloadSec;
                else s.NextAt = now + 2f; // 补弹失败：稍后重试，别每帧刷
            }
        }

        private static bool SpawnOne(Slot s, WeaponSystemHardpoint hp)
        {
            try
            {
                if (_createM == null)
                    _createM = AccessTools.Method(typeof(WeaponSystemHardpoint), "createAmmunitionObjectInstance");
                if (_createM == null)
                {
                    AceCombatDebug.Info("AceCombat: 找不到 createAmmunitionObjectInstance，无法补弹");
                    return false;
                }
                ObjectBase host = s.Host;
                if (host == null || host.transform == null || host._obp == null) return false;

                // 生成位置语义与 createAmmunitionObjectInstance 内部一致：localPosition = spawnPosition - (父.position - 本体.position)
                Vector3 zero = Vector3.zero;
                if (s.Parent != null) zero = s.Parent.transform.position - host.transform.position;
                Vector3 spawn = s.LocalPos + zero;

                _createM.Invoke(hp, new object[] { s.File, spawn, s.LocalEul, s.Parent, host._obp });
                hp.increaseLoadedAmmoCount(s.File);

                // 补弹会累加挂载质量/燃油（原版只在装弹时加不减），长期会给飞机越堆越重 → 抵掉
                try
                {
                    host._obp._loadoutMass -= s.Mass;
                    host._obp._loadoutFuel -= s.FuelMass;
                }
                catch { }

                AceCombatDebug.Diag("AceCombat: 补弹 " + s.File + " @ " + AceCombatUnits.NameOf(host));
                return true;
            }
            catch (Exception e)
            {
                AceCombatDebug.Info("AceCombat: 补弹异常(" + s.File + "): " + e.Message);
                return false;
            }
        }

        // ---------------- 发射箱 / 侧弹仓（WeaponSystemLauncher 的容器） ----------------

        /// <summary>
        /// 容器补弹（2026-09-10 用户：侧弹仓也要能装填）。
        /// 发射箱的物理装弹在各 `WeaponContainer._weapons` 里，原版**没有任何自动补弹**（
        /// `_cellReloadEnd`/`HasReadyCell` 那套只是发射冷却与 UI 倒计时，不产生弹药）。
        /// 补弹用原版 public 的 `WeaponContainer.LoadAmmo(n)`：它会按 `_initialAmmunition` + `_attachmentPositions`
        /// 找空位创建弹体，并 `_weaponSystem.increaseLoadedAmmoCount(...)` 同步弹药计数——比挂架那套省事得多。
        /// `_initialAmmunition` 为 null 的容器（ini 没配默认弹种 / 走弹匣分支）跳过，避免原版 NRE。
        /// </summary>
        private static void HandleLauncher(WeaponSystemLauncher lc, AceCombatConfig cfg)
        {
            List<WeaponContainer> cs = lc._containers;
            if (cs == null) return;
            float now = Time.unscaledTime;
            for (int i = 0; i < cs.Count; i++)
            {
                WeaponContainer c = cs[i];
                if (c == null) continue;
                bool full;
                try { full = c.IsFull(); } catch { continue; }
                if (full) { _cellNext.Remove(c); continue; }
                if (c._initialAmmunition == null) continue; // 没配默认弹种，补不了

                if (!_cellNext.TryGetValue(c, out float t) || t <= 0f)
                {
                    _cellNext[c] = now + cfg.AceReloadSec; // 开始计时
                    continue;
                }
                if (now < t) continue;
                try
                {
                    int n = c.LoadAmmo(1);
                    if (n > 0)
                    {
                        _cellNext[c] = now + cfg.AceReloadSec;
                        AceCombatDebug.Diag("AceCombat: 发射箱容器补弹 " + n + " 发（容器索引 " + c._containerIndex
                            + "，现有 " + c._weapons.Count + " 发）");
                    }
                    else
                    {
                        _cellNext[c] = now + 2f; // 没空位/失败：稍后重试
                    }
                }
                catch (Exception e)
                {
                    _cellNext[c] = now + 2f;
                    AceCombatDebug.Info("AceCombat: 发射箱补弹异常: " + e.Message);
                }
            }
        }

        // ---------------- 弹药库（机炮/CIWS 等） ----------------

        private static void HandleMagazine(WeaponSystem sys, AceCombatConfig cfg)
        {
            try
            {
                Ammunition am = sys._ammoForEngage;
                if (am == null || am._ap == null) return;
                string file = am._ap._ammunitionFileName;
                if (string.IsNullOrEmpty(file)) return;

                if (!Mags.TryGetValue(sys, out Mag m))
                {
                    m = new Mag { Sys = sys, File = file };
                    Mags[sys] = m;
                }
                int cur = sys.getLoadedAmmoCount(file);
                if (cur > m.Full) m.Full = cur;
                if (m.Full <= 0) return;

                if (cur >= m.Full) { m.NextAt = 0f; return; }
                float now = Time.unscaledTime;
                if (m.NextAt <= 0f) m.NextAt = now + cfg.AceReloadSec;
                if (now < m.NextAt) return;
                sys.changeLoadedAmmoCount(file, m.Full);
                m.NextAt = 0f;
                AceCombatDebug.Diag("AceCombat: 弹药库回满 " + file + " = " + m.Full);
            }
            catch { }
        }

        // ---------------- 工具 ----------------

        private static int CountOf(WeaponSystemHardpoint hp, string file)
        {
            int n = 0;
            List<WeaponBase> weapons = hp._weapons;
            if (weapons == null) return 0;
            for (int i = 0; i < weapons.Count; i++)
            {
                WeaponBase w = weapons[i];
                if (w == null || w._ap == null) continue;
                if (w._ap._ammunitionFileName == file) n++;
            }
            return n;
        }

        private static List<Slot> GetSlots(WeaponSystemHardpoint hp)
        {
            if (!Slots.TryGetValue(hp, out List<Slot> list))
            {
                list = new List<Slot>();
                Slots[hp] = list;
            }
            return list;
        }

        private static Slot GetSlot(List<Slot> list, WeaponSystemHardpoint hp, string file)
        {
            for (int i = 0; i < list.Count; i++)
                if (list[i].File == file) return list[i];
            var s = new Slot { Hp = hp, File = file };
            list.Add(s);
            return s;
        }

        private static void PurgeStale()
        {
            if (Time.unscaledTime < _nextPurge) return;
            _nextPurge = Time.unscaledTime + 10f;

            List<WeaponSystemHardpoint> deadHp = null;
            foreach (KeyValuePair<WeaponSystemHardpoint, List<Slot>> kv in Slots)
            {
                bool dead = kv.Key == null || kv.Key._baseObject == null || kv.Key._baseObject.IsDestroyed;
                if (dead) (deadHp ?? (deadHp = new List<WeaponSystemHardpoint>())).Add(kv.Key);
            }
            if (deadHp != null) for (int i = 0; i < deadHp.Count; i++) Slots.Remove(deadHp[i]);

            List<WeaponSystem> deadSys = null;
            foreach (KeyValuePair<WeaponSystem, Mag> kv in Mags)
            {
                bool dead = kv.Key == null || kv.Key._baseObject == null || kv.Key._baseObject.IsDestroyed;
                if (dead) (deadSys ?? (deadSys = new List<WeaponSystem>())).Add(kv.Key);
            }
            if (deadSys != null) for (int i = 0; i < deadSys.Count; i++) Mags.Remove(deadSys[i]);

            List<WeaponContainer> deadC = null;
            foreach (KeyValuePair<WeaponContainer, float> kv in _cellNext)
            {
                WeaponContainer c = kv.Key;
                bool dead = c == null || c._weaponSystem == null
                            || c._weaponSystem._baseObject == null || c._weaponSystem._baseObject.IsDestroyed;
                if (dead) (deadC ?? (deadC = new List<WeaponContainer>())).Add(c);
            }
            if (deadC != null) for (int i = 0; i < deadC.Count; i++) _cellNext.Remove(deadC[i]);
        }
    }
}
