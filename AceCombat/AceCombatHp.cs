using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using HarmonyLib;
using SeaPower;

namespace AceCombatMod
{
    /// <summary>
    /// 命中来源：记下"正在结算的这一发是什么弹药"，供 Aircraft.notifyOfHit 分辨扣血权重。
    ///
    /// 为什么要它：原版导弹/机炮/CIWS 最终都调同一个 Aircraft.notifyOfHit，光看方法本身分不出来。
    /// 但两条来路都带着自己的弹药参数：
    ///   - Projectile.ProcessCollision（弹丸直接命中）→ Projectile._pp
    ///   - Blastzone.OnHitUnit（弹丸/战斗部/近炸的爆炸结算）→ Blastzone._ap（也可能是 Projectile._pp）
    /// 而弹药类型写在数据里（已核游戏 ini：20mm 机炮 Type=Projectile、AIM-9L Type=Missile），
    /// 所以 **Type==Projectile 就是机炮/CIWS，其余算导弹/爆炸**。
    /// 用 frameCount 做有效期，即使 Prefix/Postfix 因异常没配对上，下一帧也自动失效，不会一直误判。
    /// </summary>
    internal static class AceCombatHitSource
    {
        private static AmmunitionParameters _ap;
        private static int _depth;
        private static int _frame = -1;
        private static FieldInfo _bzApField;

        public static void Enter(AmmunitionParameters ap)
        {
            _depth++;
            _ap = ap;
            _frame = Time.frameCount;
        }

        /// <summary>Blastzone 入口：取它的 _ap（私有字段）。</summary>
        public static void EnterBlastzone(object blastzone)
        {
            try
            {
                if (_bzApField == null)
                    _bzApField = AccessTools.Field(typeof(Blastzone), "_ap");
                Enter(_bzApField != null ? _bzApField.GetValue(blastzone) as AmmunitionParameters : null);
            }
            catch { Enter(null); }
        }

        public static void Exit()
        {
            if (_depth > 0) _depth--;
            if (_depth == 0) _ap = null;
        }

        /// <summary>当前这一发是不是机炮/CIWS 弹丸。</summary>
        public static bool IsGunRound
        {
            get
            {
                if (_ap == null || Time.frameCount != _frame) return false;
                try { return _ap._type == Ammunition.Type.Projectile; }
                catch { return false; }
            }
        }
    }

    /// <summary>
    /// 全场飞机"血条"（命中不再一击即毁）。血条以**发导弹**计价：
    ///   导弹/爆炸命中 扣 1.0，机炮/CIWS 命中 扣 cfg.GunHitFraction（默认 0.5 = 一次机炮算半发导弹）。
    /// 默认血条 2 → 挨 2 发导弹，或 4 次 CIWS/机炮命中；两者**共用同一条血条**。
    ///
    /// 反编译实证：原版所有"命中即毁"都走同一条路 ——
    ///   Aircraft.notifyOfHit(RaycastHit, Penetration, ImpactSize, bool, float)
    /// 调用者四条：Projectile.ProcessCollision（机炮/CIWS 弹丸）、Blastzone.OnHitUnit（弹丸/战斗部/近炸，两处）、
    ///   ASROC.OnTriggerEnter（反潜，基本与飞机无关）。
    ///
    /// 与控制 mod 的分工：控制 mod（DirectFlight）也 patch 了同一个方法，给它自己操纵的那一架做 HP8。
    /// 本 mod 对被控制 mod 操纵的单位直接放行（return true），不抢它的账。
    /// </summary>
    internal static class AceCombatHp
    {
        private static readonly Dictionary<ObjectBase, float> Hp = new Dictionary<ObjectBase, float>();
        private static float _nextSync;
        private const float SyncInterval = 5f;

        public static int TrackedCount { get { return Hp.Count; } }

        /// <summary>登记血条（已登记则按 force 决定是否覆盖）。</summary>
        public static void Ensure(ObjectBase o, float hp, bool force)
        {
            if (o == null) return;
            if (hp < 0f) hp = 0f;
            if (Hp.ContainsKey(o))
            {
                if (force) Hp[o] = hp;
                return;
            }
            Hp[o] = hp;
        }

        public static bool Tracked(ObjectBase o)
        {
            return o != null && Hp.ContainsKey(o);
        }

        public static float Remaining(ObjectBase o)
        {
            return o != null && Hp.TryGetValue(o, out float v) ? v : -1f;
        }

        /// <summary>受击一次（扣 dmg），返回剩余血条（&gt;0 = 还能扛）。</summary>
        public static float Consume(ObjectBase o, float dmg)
        {
            if (o == null || !Hp.TryGetValue(o, out float v)) return -1f;
            v -= dmg;
            Hp[o] = v;
            return v;
        }

        public static void Forget(ObjectBase o)
        {
            if (o != null) Hp.Remove(o);
        }

        public static void Clear()
        {
            Hp.Clear();
        }

        /// <summary>定期清理已毁/消失的单位（避免字典越积越大）。</summary>
        public static void Sync(bool aceOn)
        {
            if (!aceOn) { Hp.Clear(); return; }
            if (Time.unscaledTime < _nextSync) return;
            _nextSync = Time.unscaledTime + SyncInterval;
            List<ObjectBase> dead = null;
            foreach (KeyValuePair<ObjectBase, float> kv in Hp)
            {
                if (kv.Key == null || kv.Key.transform == null || kv.Key.IsDestroyed)
                    (dead ?? (dead = new List<ObjectBase>())).Add(kv.Key);
            }
            if (dead == null) return;
            for (int i = 0; i < dead.Count; i++) Hp.Remove(dead[i]);
        }
    }

    /// <summary>
    /// 命中拦截：被本 mod 登记过的飞机按血条扛，扣完才放行原版击毁。
    /// 被控制 mod 操纵的那一架直接放行（由控制 mod 自己的 HP 逻辑管）。
    /// </summary>
    [HarmonyPatch(typeof(Aircraft), "notifyOfHit",
        new Type[]
        {
            typeof(RaycastHit), typeof(AmmunitionParameters.Penetration),
            typeof(AmmunitionParameters.ImpactSize), typeof(bool), typeof(float)
        })]
    internal static class AceCombatHitPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(Aircraft __instance)
        {
            try
            {
                if (__instance == null) return true;
                if (!AceCombatBridge.AceOn) return true;               // 皇牌空战没开 → 原版一击即毁
                if (AceCombatUnits.IsPiloted(__instance)) return true;  // 控制 mod 操纵的那一架归它管
                if (!AceCombatHp.Tracked(__instance)) return true;      // 没登记 → 原版

                bool gun = AceCombatHitSource.IsGunRound;
                var cfg = AceCombatConfig.Loaded;
                float dmg = gun ? cfg.GunHitFraction : 1f;             // 血条以"发导弹"计价
                float left = AceCombatHp.Consume(__instance, dmg);
                if (left > 0.0001f)
                {
                    AceCombatDebug.Info("AceCombat: " + AceCombatUnits.NameOf(__instance)
                        + " 受" + (gun ? "机炮/CIWS" : "导弹") + "命中 -" + dmg.ToString("0.##")
                        + "，剩余血条 " + left.ToString("0.##") + "（拦截本次击毁）");
                    return false; // 免毁本次
                }
                AceCombatDebug.Info("AceCombat: " + AceCombatUnits.NameOf(__instance) + " 血条耗尽，放行击毁");
                return true;
            }
            catch { return true; }
        }
    }

    /// <summary>
    /// CIWS 对空拦截也要吃血条（2026-09-11 IL 实证 —— 之前这版血条其实漏了 CIWS）：
    /// 原版 CIWS 打**空中单位**根本不走 notifyOfHit：
    ///   CIWS.CheckCollision → CIWS.ProcessCollision（命中空中单位分支）→
    ///   WeaponSystemCIWS.InterceptAirTarget(ObjectBase target) → 方法尾部直接
    ///   `target.notifyOfExternalDestruction()`（还有 `DM._ciwsOverride` 的"永远击毁"分支）→ **一发即毁**。
    /// 于是"机炮/CIWS 与导弹共用同一条血条"这条口径在 CIWS 上是空的 —— 在这里补上：
    /// CIWS 属枪炮类 → 一律按 cfg.GunHitFraction 扣（默认 0.5 = 两发 CIWS 顶一发导弹）。
    ///
    /// 与控制 mod 的分工同 notifyOfHit：被控制 mod 操纵的那一架直接放行（由它自己的 HP 逻辑管）。
    /// **手动挂载**（方法缺失只跳过这一条，不影响别的补丁）。
    /// </summary>
    internal static class AceCombatCiwsPatch
    {
        private static bool _hooked;

        internal static void ApplyAll(Harmony harmony)
        {
            if (_hooked) return;
            _hooked = true;
            try
            {
                System.Reflection.MethodInfo m = AccessTools.Method(typeof(WeaponSystemCIWS), "InterceptAirTarget",
                    new Type[] { typeof(ObjectBase) });
                if (m == null)
                {
                    AceCombatDebug.Info("AceCombat: 未找到 WeaponSystemCIWS.InterceptAirTarget，跳过（CIWS 仍一发即毁）");
                    return;
                }
                harmony.Patch(m, prefix: new HarmonyMethod(typeof(AceCombatCiwsPatch), nameof(Prefix)));
                AceCombatDebug.Info("AceCombat: 已挂 WeaponSystemCIWS.InterceptAirTarget（CIWS 命中也吃血条）");
            }
            catch (Exception e)
            {
                AceCombatDebug.Info("AceCombat: 挂 InterceptAirTarget 异常: " + e.Message);
            }
        }

        private static bool Prefix(ObjectBase target)
        {
            try
            {
                if (target == null) return true;
                if (!AceCombatBridge.AceOn) return true;                 // 皇牌空战没开 → 原版一发即毁
                if (AceCombatUnits.IsPiloted(target)) return true;       // 控制 mod 操纵的那一架归它管
                if (!AceCombatHp.Tracked(target)) return true;           // 没登记 → 原版

                var cfg = AceCombatConfig.Loaded;
                float dmg = cfg != null ? Mathf.Clamp01(cfg.GunHitFraction) : 0.5f; // CIWS = 枪炮类
                float left = AceCombatHp.Consume(target, dmg);
                if (left > 0.0001f)
                {
                    AceCombatDebug.Info("AceCombat: " + AceCombatUnits.NameOf(target)
                        + " 受CIWS命中 -" + dmg.ToString("0.##")
                        + "，剩余血条 " + left.ToString("0.##") + "（拦截本次击毁）");
                    return false; // 免毁本次
                }
                AceCombatDebug.Info("AceCombat: " + AceCombatUnits.NameOf(target) + " 被 CIWS 打光血条，放行击毁");
                return true;
            }
            catch { return true; }
        }
    }

    /// <summary>
    /// 命中来源标记（弹丸 / 爆炸）：**手动挂载**（方法缺失只跳过这一条，不影响别的补丁）。
    /// </summary>
    internal static class AceCombatHitSourcePatches
    {
        private static bool _hooked;

        internal static void ApplyAll(Harmony harmony)
        {
            if (_hooked) return;
            _hooked = true;

            Guard(harmony,
                AccessTools.Method(typeof(Projectile), "ProcessCollision", new Type[] { typeof(RaycastHit) }),
                nameof(ProjectilePrefix), nameof(ExitPostfix), "Projectile.ProcessCollision");

            Guard(harmony,
                AccessTools.Method(typeof(Blastzone), "OnHitUnit",
                    new Type[] { typeof(ObjectBase), typeof(Collider), typeof(Vector3) }),
                nameof(BlastzonePrefix), nameof(ExitPostfix), "Blastzone.OnHitUnit");
        }

        private static void Guard(Harmony h, MethodInfo target, string prefix, string postfix, string label)
        {
            try
            {
                if (target == null)
                {
                    AceCombatDebug.Info("AceCombat: 未找到 " + label + "，跳过（该来源的命中会按导弹权重计）");
                    return;
                }
                h.Patch(target,
                    prefix: new HarmonyMethod(typeof(AceCombatHitSourcePatches), prefix),
                    postfix: new HarmonyMethod(typeof(AceCombatHitSourcePatches), postfix));
                AceCombatDebug.Info("AceCombat: 已挂 " + label);
            }
            catch (Exception e)
            {
                AceCombatDebug.Info("AceCombat: 挂 " + label + " 异常: " + e.Message);
            }
        }

        private static void ProjectilePrefix(Projectile __instance)
        {
            if (!AceCombatBridge.AceOn) return;
            AceCombatHitSource.Enter(__instance != null ? __instance._pp : null);
        }

        private static void BlastzonePrefix(Blastzone __instance)
        {
            if (!AceCombatBridge.AceOn) return;
            AceCombatHitSource.EnterBlastzone(__instance);
        }

        private static void ExitPostfix()
        {
            AceCombatHitSource.Exit();
        }
    }
}
