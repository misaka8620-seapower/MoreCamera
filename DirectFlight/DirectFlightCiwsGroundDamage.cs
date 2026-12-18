using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// 直升机实体机炮/CIWS 打**地面移动单位**的伤害修正（2026-12-06 用户：
    /// “20MM CIWS 为什么能秒杀坦克”）。
    ///
    /// 原版规则（反编译 Blastzone.OnHitUnit / GetWeaponDamage）：
    ///   `_weaponType == Projectile && _launchPlatform.IsAirUnit && hitObject is LandUnit { _isMobile }`
    ///   → 装甲穿透判定被**强制写死为 1**（num12 = 1f / num20 = 1f，完全无视装甲）
    ///   → GetWeaponDamage 里伤害 **×4**（且不足 2 时补到 2）。
    /// 所以 20mm（Power=0.35，Penetration=Minor）每发对 T-55 的每个系统都按“必定穿透 + 2.2”结算；
    /// T-55 的 ControlSystem 只有 6 HP、射速又高，几发就整车击毁 —— 看起来就是“秒杀”。
    ///
    /// 本补丁只处理**玩家正在驾驶的单位发射的实体弹丸**（直升机 FireCiwsPhysical 创建的 Projectile）：
    ///   1) 在 Blastzone.OnHitUnit 期间压一个上下文；
    ///   2) 在 BaseSystem.AddDamage 前缀里按**该系统自己的装甲类型**重新做一次真实穿深判定，
    ///      再乘 cfg.HeliCiwsGroundDamageScale。
    /// 软目标（ArmorType=None）穿透=1，只乘缩放；坦克（Moderate/Heavy）按穿深矩阵大幅衰减，
    /// 20mm/30mm（Minor 穿深）从正面几乎打不动，侧后/轻装甲目标仍有伤害。
    ///
    /// 只影响“本机弹丸 → 地面单位”，不改原版其它来源（AI、导弹、爆炸、舰船）的结算。
    /// </summary>
    internal static class DirectFlightCiwsGroundDamage
    {
        private struct Ctx
        {
            public LandUnit Unit;
            public AmmunitionParameters Ap;
            public float PenetrationBonus;
        }

        private static readonly Stack<Ctx> _ctx = new Stack<Ctx>();
        private static FieldInfo _bzProjectileF;
        private static FieldInfo _bzLaunchPlatformF;
        private static FieldInfo _bzApF;
        private static bool _hooked;

        internal static void ApplyAll(Harmony harmony)
        {
            if (_hooked) return;
            _hooked = true;

            try
            {
                _bzProjectileF = AccessTools.Field(typeof(Blastzone), "_projectile");
                _bzLaunchPlatformF = AccessTools.Field(typeof(Blastzone), "_launchPlatform");
                _bzApF = AccessTools.Field(typeof(Blastzone), "_ap");
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 地面伤害修正取字段异常: " + e.Message);
            }

            try
            {
                MethodInfo onHit = AccessTools.Method(typeof(Blastzone), "OnHitUnit",
                    new Type[] { typeof(ObjectBase), typeof(Collider), typeof(Vector3) });
                if (onHit != null)
                {
                    harmony.Patch(onHit,
                        prefix: new HarmonyMethod(typeof(DirectFlightCiwsGroundDamage), nameof(OnHitUnitPrefix)),
                        postfix: new HarmonyMethod(typeof(DirectFlightCiwsGroundDamage), nameof(OnHitUnitPostfix)));
                }
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 挂 Blastzone.OnHitUnit（地面伤害）异常: " + e.Message);
            }

            try
            {
                MethodInfo add = AccessTools.Method(typeof(BaseSystem), "AddDamage", new Type[] { typeof(float) });
                if (add != null)
                {
                    harmony.Patch(add,
                        prefix: new HarmonyMethod(typeof(DirectFlightCiwsGroundDamage), nameof(AddDamagePrefix)));
                    DirectFlightDebug.Info("DirectFlight: 已挂 BaseSystem.AddDamage（直升机机炮对地按装甲衰减）");
                }
                else
                {
                    DirectFlightDebug.Info("DirectFlight: 未找到 BaseSystem.AddDamage，对地装甲衰减跳过");
                }
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 挂 BaseSystem.AddDamage 异常: " + e.Message);
            }
        }

        private static void OnHitUnitPrefix(Blastzone __instance, ObjectBase hitObject, out bool __state)
        {
            __state = false;
            try
            {
                if (!DirectFlightState.IsActive || __instance == null) return;
                // 只处理原版特殊加成覆盖的“移动地面单位”（坦克/车辆）；固定设施保持原版结算
                if (!(hitObject is LandUnit landUnit) || !landUnit._isMobile) return;

                ObjectBase launch = _bzLaunchPlatformF != null ? _bzLaunchPlatformF.GetValue(__instance) as ObjectBase : null;
                if (!ReferenceEquals(launch, DirectFlightState.Piloted)) return;

                Projectile proj = _bzProjectileF != null ? _bzProjectileF.GetValue(__instance) as Projectile : null;
                AmmunitionParameters ap;
                if (proj != null)
                {
                    // 直升机实体机炮/CIWS 弹丸（导弹/炸弹仍走原版）
                    if (!(proj._ws is WeaponSystemCIWS) && !(proj._ws is WeaponSystemGun)) return;
                    ap = proj._pp;
                }
                else
                {
                    // 固定翼 CIWS 曳光打地面：Blastzone(AmmunitionParameters, …) 无 projectile/weapon，
                    // 只有 _ap；Type==Projectile 即机炮/CIWS。
                    ap = _bzApF != null ? _bzApF.GetValue(__instance) as AmmunitionParameters : null;
                    if (ap == null || ap._type != Ammunition.Type.Projectile) return;
                }
                if (ap == null) return;

                float bonus = 0f;
                try
                {
                    Taskforce tf = proj != null ? proj._taskforce : launch._taskforce;
                    if (tf == Globals._playerTaskforce)
                        bonus = Globals._armorPenetrationBonus;
                }
                catch { }

                _ctx.Push(new Ctx { Unit = landUnit, Ap = ap, PenetrationBonus = bonus });
                __state = true;
            }
            catch { }
        }

        private static void OnHitUnitPostfix(bool __state)
        {
            if (__state && _ctx.Count > 0) _ctx.Pop();
        }

        /// <summary>OnHitUnit 内逐个系统结算时的前缀：用该系统自己的装甲类型重算穿深，再乘配置系数。</summary>
        private static void AddDamagePrefix(BaseSystem __instance, ref float __0)
        {
            try
            {
                if (_ctx.Count == 0 || __instance == null) return;
                Ctx c = _ctx.Peek();
                if (c.Unit == null || c.Ap == null) return;
                if (!ReferenceEquals(__instance._baseObject, c.Unit)) return;

                // 被主装甲覆盖的系统：取“该系统装甲”和“车体主装甲”里更硬的一档。
                // （很多系统 ini 不写 ArmorType → 默认 None，但实际受车体主装甲保护。）
                BaseSystem.ArmorType armor = __instance._armorType;
                if (__instance._isCoveredByMainArmor && c.Unit._obp != null
                    && (int)c.Unit._obp._armorType > (int)armor)
                {
                    armor = c.Unit._obp._armorType;
                }

                float pen = c.Unit.GetPenetrationDamageMultiplier(
                    c.Ap._penetration, armor, c.PenetrationBonus);
                var cfg = DirectFlightConfig.Loaded;
                float scale = (cfg != null && armor != BaseSystem.ArmorType.None)
                    ? Mathf.Max(0f, cfg.HeliCiwsGroundDamageScale) : 1f;

                float scaled = __0 * Mathf.Max(0f, pen) * scale;
                __0 = scaled < 0.0001f ? 0f : scaled;
            }
            catch { }
        }
    }
}
