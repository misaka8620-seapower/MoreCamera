using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace AceCombatMod
{
    /// <summary>
    /// 机动参数（转向率/转向加速度/结构G）的全场改写与还原。
    ///
    /// 原理（已反编译实证）：固定翼的实际角速度 = controlInput × turnSpeed，
    /// 而 turnSpeed = AircraftParameters._maxTurnRates × _turnEfficiency（机组乘数，每 30s 重掷一次）。
    /// 所以改 _maxTurnRates 就能等比放大转向率，且 30s 重掷/换物理实例都自动沿用；
    /// 但 __maxTurnRates 改了要等下一次重掷才生效（最多 30s），故再直接写一次物理实例的私有 turnSpeed 立即生效。
    ///
    /// 只改数据字段、退出（皇牌空战关）时按记录的原始值还原，不做永久修改。
    /// </summary>
    internal static class AceCombatMobility
    {
        internal sealed class Rec
        {
            public ObjectBase Owner;
            public Aircraft Ac;
            public AircraftParameters Ap;
            public Vector3 Rates0;
            public Vector3 Acc0;
            public float G0;
            public float Dry0;   // 原始干推力
            public float Wet0;   // 原始加力推力
            // ---- AI 仇恨值（乘 _missilesToSaturateValue/_torpedoesToSaturateValue）----
            public object Obp;
            public float SatM0;
            public float SatT0;
            public bool HasThreat;
            // ---- BOSS 转向爆发（每次随机在 [BoostMin, BoostMax] 秒后来一次 BossBoostSec 秒的 ×BossBoostMul）----
            public float BoostMin;
            public float BoostMax;
            public float NextBoostAt;
            public float BoostUntil;
            public float LastBoostMul = 1f;
        }

        private static readonly Dictionary<ObjectBase, Rec> Applied = new Dictionary<ObjectBase, Rec>();
        private static readonly List<Rec> Boosters = new List<Rec>();  // 配了爆发间隔的单位（每帧处理）
        private static readonly Dictionary<Type, FieldInfo> _satMFields = new Dictionary<Type, FieldInfo>();
        private static readonly Dictionary<Type, FieldInfo> _satTFields = new Dictionary<Type, FieldInfo>();
        private static FieldInfo _turnSpeedF;
        private static FieldInfo _turnEffF;

        /// <summary>按运行时类型找仇恨值字段（`_missilesToSaturateValue`/`_torpedoesToSaturateValue`，
        /// public float，可能在基类上 → AccessTools.Field 会沿继承链找）。按类型缓存。</summary>
        private static FieldInfo ThreatField(object obp, string name)
        {
            try
            {
                if (obp == null) return null;
                Type t = obp.GetType();
                Dictionary<Type, FieldInfo> cache = name == "_missilesToSaturateValue" ? _satMFields : _satTFields;
                if (cache.TryGetValue(t, out FieldInfo cached)) return cached;
                FieldInfo f = AccessTools.Field(t, name);
                cache[t] = f;
                return f;
            }
            catch { return null; }
        }
        private static float _nextSync;

        /// <summary>重新扫描间隔（秒）：新出现的飞机最多 2 秒后被套用。</summary>
        public const float SyncInterval = 2f;

        public static int AppliedCount { get { return Applied.Count; } }

        /// <summary>每帧调用（便宜，内部按 SyncInterval 节流）。aceOn=false 时全部还原。</summary>
        public static void Sync(bool aceOn)
        {
            try
            {
                if (!aceOn) { RestoreAll(); return; }
                if (Time.unscaledTime < _nextSync) return;
                _nextSync = Time.unscaledTime + SyncInterval;

                var list = AceCombatUnits.AllAircraft();
                var cfg = AceCombatConfig.Loaded;
                for (int i = 0; i < list.Count; i++)
                {
                    ObjectBase o = list[i];
                    if (o == null) continue;
                    if (!cfg.ApplyToPilotedUnit && AceCombatUnits.IsPiloted(o)) continue; // 控制 mod 那一架由控制 mod 改
                    if (Applied.ContainsKey(o)) continue;
                    ApplyUnit(o, cfg);
                }
                DropStale();
            }
            catch (Exception e)
            {
                AceCombatDebug.Info("AceCombat: 机动参数同步异常: " + e);
            }
        }

        /// <summary>面板改了全局值/BOSS 值后调用：全部还原再立刻重套。</summary>
        public static void ReapplyAll()
        {
            try
            {
                RestoreAll();
                _nextSync = 0f;
                if (AceCombatBridge.AceOn) Sync(true);
                AceCombatDebug.Info("AceCombat: 机动参数已按新设置重套");
            }
            catch (Exception e)
            {
                AceCombatDebug.Info("AceCombat: 重套异常: " + e);
            }
        }

        /// <summary>把记录里已经不存在的单位清掉（已毁的不用还原）。</summary>
        private static void DropStale()
        {
            List<ObjectBase> dead = null;
            foreach (KeyValuePair<ObjectBase, Rec> kv in Applied)
            {
                if (kv.Key == null || kv.Key.transform == null || kv.Key.IsDestroyed)
                {
                    (dead ?? (dead = new List<ObjectBase>())).Add(kv.Key);
                }
            }
            if (dead == null) return;
            for (int i = 0; i < dead.Count; i++)
            {
                Applied.Remove(dead[i]);
                AceCombatHp.Forget(dead[i]);
                AceCombatBoss.Remove(dead[i]);
            }
        }

        /// <summary>给一架飞机套用当前设置（含该机单机设置覆盖）。resetHp=true 时血条按新设置重算（面板"应用"用）。</summary>
        public static void ApplyUnit(ObjectBase o, AceCombatConfig cfg, bool resetHp = false)
        {
            try
            {
                Aircraft ac = o as Aircraft;
                AircraftParameters ap = AceCombatUnits.ApOf(o);
                if (ac == null || ap == null) return;

                float turnMul = cfg.AceTurnMultiplier;
                float accelMul = cfg.AceAccelMultiplier;
                float thrustMul = cfg.AceThrustMultiplier;
                float threatMul = cfg.AceThreatMultiplier;
                float maxG = 0f;
                int hp = cfg.AceAircraftHp;

                float boostMin = 0f, boostMax = 0f;
                if (cfg.BossOverrideEnabled)
                {
                    BossEntry boss = AceCombatBoss.Get(o); // 局内单机设置（只对选中的那一架）
                    if (boss != null)
                    {
                        if (boss.TurnMul > 0f) turnMul = boss.TurnMul;
                        if (boss.AccelMul > 0f) accelMul = boss.AccelMul;
                        if (boss.ThrustMul > 0f) thrustMul = boss.ThrustMul;
                        if (boss.ThreatMul > 0f) threatMul = boss.ThreatMul;
                        if (boss.MaxG > 0f) maxG = boss.MaxG;
                        if (boss.Hp > 0) hp = boss.Hp;
                        boostMin = Mathf.Clamp(boss.BoostIntervalMin, 0f, 30f);
                        boostMax = Mathf.Clamp(boss.BoostIntervalMax, 0f, 30f);
                        if (boostMax < boostMin) boostMax = boostMin; // 填反了按最小值兜底
                    }
                }

                var rec = new Rec
                {
                    Owner = o,
                    Ac = ac,
                    Ap = ap,
                    Rates0 = ap._maxTurnRates,
                    Acc0 = ap._maxTurnAccelerations,
                    G0 = ap._maxG,
                    Dry0 = ap._maxDryThrust,
                    Wet0 = ap._maxWetThrust,
                    BoostMin = boostMin,
                    BoostMax = boostMax,
                    NextBoostAt = Time.unscaledTime + NextBoostDelay(boostMin, boostMax, 0f) // 应用后先随机等一段再爆发
                };

                if (turnMul > 0f && !Mathf.Approximately(turnMul, 1f))
                    ap._maxTurnRates = rec.Rates0 * turnMul;
                if (accelMul > 0f && !Mathf.Approximately(accelMul, 1f))
                    ap._maxTurnAccelerations = rec.Acc0 * accelMul;
                if (maxG > 0f) ap._maxG = maxG;
                if (thrustMul > 0f && !Mathf.Approximately(thrustMul, 1f))
                {
                    ap._maxDryThrust = rec.Dry0 * thrustMul;
                    ap._maxWetThrust = rec.Wet0 * thrustMul;
                }

                // AI 仇恨值：AI 用 _missilesToSaturateValue 算"要几发导弹才能饱和这架"，乘大 = 更招打
                // （与 DirectFlight 皇牌空战给自己那架乘 3 同一套字段；2026-09-10 用户，默认 ×2）
                if (threatMul > 0f && !Mathf.Approximately(threatMul, 1f))
                {
                    object obp = o._obp;
                    FieldInfo fm = ThreatField(obp, "_missilesToSaturateValue");
                    FieldInfo ft = ThreatField(obp, "_torpedoesToSaturateValue");
                    if (obp != null && fm != null && ft != null)
                    {
                        rec.Obp = obp;
                        rec.SatM0 = Convert.ToSingle(fm.GetValue(obp));
                        rec.SatT0 = Convert.ToSingle(ft.GetValue(obp));
                        fm.SetValue(obp, rec.SatM0 * threatMul);
                        ft.SetValue(obp, rec.SatT0 * threatMul);
                        rec.HasThreat = true;
                    }
                }

                Applied[o] = rec;
                if (rec.BoostMax > 0f) Boosters.Add(rec);
                AceCombatHp.Ensure(o, hp, resetHp);
                PushTurnSpeed(rec, 1f);
            }
            catch (Exception e)
            {
                AceCombatDebug.Info("AceCombat: 套用机动参数异常: " + e);
            }
        }

        /// <summary>
        /// 只对一架飞机重套（面板"应用给这架飞机"/"清除该机设置"用）：
        /// 先把这架还原成原始值，再按最新设置（含单机设置）套上，血条按新设置重置。
        /// </summary>
        public static void ReapplyUnit(ObjectBase o)
        {
            try
            {
                if (o == null || o.transform == null) return;
                if (Applied.TryGetValue(o, out Rec r)) RestoreOne(o, r);
                if (!AceCombatBridge.AceOn) return;
                var cfg = AceCombatConfig.Loaded;
                if (!cfg.ApplyToPilotedUnit && AceCombatUnits.IsPiloted(o)) return;
                ApplyUnit(o, cfg, true);
            }
            catch (Exception e)
            {
                AceCombatDebug.Info("AceCombat: 单机重套异常: " + e);
            }
        }

        /// <summary>还原 AI 仇恨值（幂等）。</summary>
        private static void RestoreThreat(Rec r)
        {
            try
            {
                if (r == null || !r.HasThreat || r.Obp == null) return;
                FieldInfo fm = ThreatField(r.Obp, "_missilesToSaturateValue");
                FieldInfo ft = ThreatField(r.Obp, "_torpedoesToSaturateValue");
                if (fm != null) fm.SetValue(r.Obp, r.SatM0);
                if (ft != null) ft.SetValue(r.Obp, r.SatT0);
                r.HasThreat = false;
            }
            catch { }
        }

        private static void RestoreOne(ObjectBase o, Rec r)
        {
            try
            {
                if (r == null || r.Ap == null) { Applied.Remove(o); return; }
                r.Ap._maxTurnRates = r.Rates0;
                r.Ap._maxTurnAccelerations = r.Acc0;
                if (r.G0 > 0f) r.Ap._maxG = r.G0;
                if (r.Dry0 > 0f) r.Ap._maxDryThrust = r.Dry0;
                if (r.Wet0 > 0f) r.Ap._maxWetThrust = r.Wet0;
                RestoreThreat(r);
                r.LastBoostMul = 1f;
                PushTurnSpeed(r, 1f);
                Boosters.Remove(r);
                Applied.Remove(o);
            }
            catch { Applied.Remove(o); }
        }

        /// <summary>还原全部被改过的飞机（皇牌空战关、卸 mod）。</summary>
        public static void RestoreAll()
        {
            if (Applied.Count == 0) return;
            try
            {
                foreach (KeyValuePair<ObjectBase, Rec> kv in Applied)
                {
                    Rec r = kv.Value;
                    if (r == null || r.Ap == null) continue;
                    r.Ap._maxTurnRates = r.Rates0;
                    r.Ap._maxTurnAccelerations = r.Acc0;
                    if (r.G0 > 0f) r.Ap._maxG = r.G0;
                    if (r.Dry0 > 0f) r.Ap._maxDryThrust = r.Dry0;
                    if (r.Wet0 > 0f) r.Ap._maxWetThrust = r.Wet0;
                    RestoreThreat(r);
                    r.LastBoostMul = 1f;
                    PushTurnSpeed(r, 1f); // 立即把物理实例的 turnSpeed 也还原回去
                }
                int n = Applied.Count;
                Applied.Clear();
                Boosters.Clear();
                // 注意：这里**不清血条**——面板调全局参数会触发全量重套，清血条等于给全场回血。
                // 血条的清空走 AceCombatHp.Sync(false)（皇牌空战关时）。
                AceCombatDebug.Info("AceCombat: 已还原 " + n + " 架飞机的机动参数");
            }
            catch (Exception e)
            {
                AceCombatDebug.Info("AceCombat: 还原机动参数异常: " + e);
            }
        }

        /// <summary>
        /// 立即把物理实例的私有 turnSpeed 按新的 _maxTurnRates 重算（否则要等原版每 30s 的
        /// RollTurnEfficiency 重掷才生效）。turnSpeed = _maxTurnRates × _turnEfficiency。
        /// </summary>
        private static void PushTurnSpeed(Rec r, float extraMul)
        {
            try
            {
                if (r == null || r.Ac == null || r.Ap == null) return;
                var fw = r.Ac.Motioncontroller as FixedWingFlightPhysics;
                if (fw == null) return; // 非巡航物理（滑行/编队/坠毁等）不用 turnSpeed，等切回巡航自然生效
                if (_turnSpeedF == null) _turnSpeedF = AccessTools.Field(typeof(FixedWingFlightPhysics), "turnSpeed");
                if (_turnSpeedF == null) return;
                float eff = 1f;
                if (_turnEffF == null) _turnEffF = AccessTools.Field(typeof(FixedWingFlightPhysics), "_turnEfficiency");
                if (_turnEffF != null)
                {
                    object v = _turnEffF.GetValue(fw);
                    if (v is float f) eff = f;
                }
                _turnSpeedF.SetValue(fw, r.Ap._maxTurnRates * eff * extraMul);
            }
            catch { /* 还原/套用失败不影响其它 */ }
        }

        /// <summary>
        /// BOSS 超机动掉速（2026-09-10 用户："并且同样减速"）：爆发期间按控制 mod 同一套转弯诱导阻力公式
        /// dv/dt = −k·v·(G−1)（k = BossBoostDragK，默认同控制 mod 的 TurnDecelCoef）扣速度，
        /// 让 AI 的 5× 超机动同样付出能量代价、不会白嫖。
        /// </summary>
        private static void ApplyBoostDrag(Rec r, AceCombatConfig cfg)
        {
            try
            {
                float k = cfg.BossBoostDragK;
                if (k <= 0f || r == null || r.Ac == null) return;
                MotionController mc = r.Ac.Motioncontroller;
                if (mc == null) return;
                float g = Mathf.Abs(mc.GLoad);
                if (g <= 1.01f) return;
                float v = mc.Velocity;
                if (v <= 1f) return;
                float dt = Mathf.Max(0.0001f, Time.unscaledDeltaTime);
                mc.Velocity = Mathf.Max(0f, v - k * v * (g - 1f) * dt);
            }
            catch { }
        }

        /// <summary>
        /// 下一次爆发的等待秒数：在 [min, max] 之间**随机**取（max≤0 = 关闭）。
        /// 结果不小于 dur+0.1s，避免间隔短于持续时间时退化成永久爆发。
        /// </summary>
        private static float NextBoostDelay(float min, float max, float dur)
        {
            if (max <= 0f) return float.PositiveInfinity;
            if (max < min) max = min;
            float t = (min >= max) ? min : UnityEngine.Random.Range(min, max);
            return Mathf.Max(t, dur + 0.1f);
        }

        /// <summary>
        /// BOSS 转向爆发：每帧处理配了区间的单位——每次随机等 [min,max] 秒，来一次 BoostSec 秒的 ×BoostMul 转向。
        /// 只改物理实例的 turnSpeed（不动 _maxTurnRates），爆发期每帧重申（防原版每 30s 的
        /// RollTurnEfficiency 重掷把爆发倍率冲掉），结束那帧写回 1×。
        /// </summary>
        public static void TickBursts(bool aceOn)
        {
            try
            {
                if (!aceOn)
                {
                    if (Boosters.Count > 0) Boosters.Clear();
                    return;
                }
                if (Boosters.Count == 0) return;
                var cfg = AceCombatConfig.Loaded;
                float now = Time.unscaledTime;
                float dur = Mathf.Max(0.1f, cfg.BossBoostSec);
                float mul = Mathf.Max(1f, cfg.BossBoostMul);

                for (int i = Boosters.Count - 1; i >= 0; i--)
                {
                    Rec r = Boosters[i];
                    ObjectBase o = r != null ? r.Owner : null;
                    if (r == null || o == null || o.transform == null || o.IsDestroyed || !Applied.ContainsKey(o))
                    {
                        Boosters.RemoveAt(i);
                        continue;
                    }
                    if (r.BoostMax <= 0f)
                    {
                        if (r.LastBoostMul > 1f) PushTurnSpeed(r, 1f);
                        r.LastBoostMul = 1f;
                        Boosters.RemoveAt(i);
                        continue;
                    }

                    if (now >= r.NextBoostAt)
                    {
                        r.BoostUntil = now + dur;
                        // 下一次的间隔在区间内**随机**取；短于持续时间时按"持续+0.1s"兜底，避免退化成永久爆发
                        r.NextBoostAt = now + NextBoostDelay(r.BoostMin, r.BoostMax, dur);
                        AceCombatDebug.Diag("AceCombat: BOSS 转向爆发开始 " + AceCombatUnits.NameOf(o)
                            + " ×" + mul.ToString("0.##") + " (" + dur.ToString("0.#") + "s)，"
                            + "下次随机 " + r.BoostMin.ToString("0.#") + "~" + r.BoostMax.ToString("0.#") + "s 后");
                    }

                    bool boosting = now < r.BoostUntil;
                    if (boosting)
                    {
                        PushTurnSpeed(r, mul);            // 爆发中：每帧重申
                        ApplyBoostDrag(r, cfg);           // 超机动同样掉速（2026-09-10 用户）
                    }
                    else if (r.LastBoostMul > 1f) PushTurnSpeed(r, 1f);        // 刚结束：写回正常
                    r.LastBoostMul = boosting ? mul : 1f;
                }
            }
            catch (Exception e)
            {
                AceCombatDebug.Info("AceCombat: BOSS 爆发异常: " + e);
            }
        }
    }
}
