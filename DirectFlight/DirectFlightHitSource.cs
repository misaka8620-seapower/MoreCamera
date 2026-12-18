using System;
using System.Reflection;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// 命中来源追踪：分辨"正在结算的这一发"是**机炮/CIWS 弹丸**还是**导弹/爆炸**。
    ///
    /// 为什么要它：原版飞机所有"命中即毁"都走同一个入口 Aircraft.notifyOfHit，方法签名里
    /// 只有 RaycastHit/Penetration/ImpactSize/bool/float —— **没有弹药类型**，光看它分不出来。
    /// 但两条来路各自带着弹药参数（反编译实证，同 AceCombat mod 的做法）：
    ///   - Projectile.ProcessCollision（弹丸直接命中）→ Projectile._pp（public 字段）
    ///   - Blastzone.OnHitUnit（弹丸/战斗部/近炸的爆炸结算）→ Blastzone._ap（private 字段）
    /// 而弹药类型写在游戏数据里（已核 ini：20mm 机炮 Type=Projectile、AIM-9L Type=Missile），
    /// 所以 **Type==Projectile 就是机炮/CIWS**，其余按导弹/爆炸计。
    ///
    /// 用 Time.frameCount 做有效期：即使 Prefix/Postfix 因异常没配对上，下一帧也自动失效，
    /// 不会一直误判成机炮（误判也只会让这一发按导弹计 = 原行为）。
    /// </summary>
    internal static class DirectFlightHitSource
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

        /// <summary>当前这一发是不是机炮/CIWS 弹丸（取不到或过期 → false = 按导弹计）。</summary>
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
    /// 命中来源标记的补丁：**手动挂载**（方法缺失只跳过这一条，不让整体 PatchAll 失败）。
    /// 挂在两条"进入命中结算"的方法上，进/出成对；被调用的 notifyOfHit 在其内部同步发生，
    /// 所以我们的 HP 前缀一定晚于这两个前缀 → 读到的就是本次命中的弹药。
    /// </summary>
    internal static class DirectFlightHitSourcePatches
    {
        private static bool _hooked;

        internal static void ApplyAll(Harmony harmony)
        {
            if (_hooked) return;
            _hooked = true;

            Guard(harmony,
                AccessTools.Method(typeof(Projectile), "ProcessCollision", new Type[] { typeof(RaycastHit) }),
                nameof(ProjectilePrefix), "Projectile.ProcessCollision");

            Guard(harmony,
                AccessTools.Method(typeof(Blastzone), "OnHitUnit",
                    new Type[] { typeof(ObjectBase), typeof(Collider), typeof(Vector3) }),
                nameof(BlastzonePrefix), "Blastzone.OnHitUnit");

            DirectFlightDebug.Info("DirectFlight: 命中来源标记补丁已尝试挂载（缺失方法自动跳过）");
        }

        private static void Guard(Harmony h, MethodInfo target, string prefix, string label)
        {
            try
            {
                if (target == null)
                {
                    DirectFlightDebug.Info("DirectFlight: 未找到 " + label + "，跳过（该来源命中按导弹权重计）");
                    return;
                }
                h.Patch(target,
                    prefix: new HarmonyMethod(typeof(DirectFlightHitSourcePatches), prefix),
                    postfix: new HarmonyMethod(typeof(DirectFlightHitSourcePatches), nameof(ExitPostfix)));
                DirectFlightDebug.Info("DirectFlight: 已挂 " + label);
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 挂 " + label + " 异常: " + e.Message);
            }
        }

        private static void ProjectilePrefix(Projectile __instance)
        {
            if (!DirectFlightState.IsActive) return; // 没在驾驶：不追踪（省开销，也避免与其它 mod 互相干扰）
            DirectFlightHitSource.Enter(__instance != null ? __instance._pp : null);
        }

        private static void BlastzonePrefix(Blastzone __instance)
        {
            if (!DirectFlightState.IsActive) return;
            DirectFlightHitSource.EnterBlastzone(__instance);
        }

        private static void ExitPostfix()
        {
            DirectFlightHitSource.Exit();
        }
    }
}
