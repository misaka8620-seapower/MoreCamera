using System;
using System.Reflection;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// 襟翼（2026-09-12 用户："添加按 F 开启襟翼（动画 Flaps_Takeoff 与 Flaps_Takeoff_Retract），
    /// 会随速度提高升力（速度越高越强），并且降低一部分失速速度，提升一点诱导阻力（查找资料）"）。
    ///
    /// 参考资料：
    ///   · 3PAC `Flaps`（_refs/3pac_src/3PAC.decompiled.cs:565-620）——手动开关 + 放襟翼限速
    ///     （失速速度 ×1.6）+ 超速自动收（×1.8）+ 失速速度 ×0.85 + 额外减速 1.5 m/s²。
    ///   · 原版 FixedWingFlightPhysics.UpdateFlaps（_decomp/FixedWingFlightPhysics.cs:658）——按速度自动
    ///     放/收，调 AircraftAnimation.setAnimsForSlowFlight/FastFlight（直接播 `<机身>_flaps_takeoff` 片段）。
    ///   · 真实气动：起飞襟翼 ΔCLmax ≈ +30%~40%，Vs ∝ 1/√CLmax → 失速速度降约 12~15%；襟翼使展向流动变差、
    ///     Oswald 效率 e 下降 → 诱导阻力系数 k=1/(π·AR·e) 变大。
    ///
    /// 本 mod 的差别：
    ///   · 动画走**代码动画**（ObjectBase.PlayCodeAnim：Flaps_Takeoff / Flaps_Takeoff_Retract），
    ///     不用原版那套 setAnimsForSlowFlight/FastFlight —— 那套是按速度自动放的，会跟手动开关打架
    ///     （所以 UpdateFlaps 在原版里被本 mod 屏蔽，见文件末尾的补丁）。
    ///   · 物理增量交给气动模型 DirectFlightAero 按动压算（升力/失速速度/诱导阻力），开关只在这里管。
    /// </summary>
    internal static class DirectFlightFlaps
    {
        /// <summary>襟翼当前是否放下（气动模型 DirectFlightAero 读它）。</summary>
        public static bool Deployed { get; private set; }

        private static FieldInfo _flapsActiveField;   // FixedWingFlightPhysics._flapsActive（原版自己的襟翼状态）

        /// <summary>进/退驾驶时调用：收起襟翼并把可视化还原（退出后原版 UpdateFlaps 会自己按速度接管）。</summary>
        public static void Reset(ObjectBase obj)
        {
            if (Deployed) PlayVisual(obj, false);
            Deployed = false;
        }

        /// <summary>每帧（DirectFlightPilot.Tick 调）：F 键开关 + 限速/超速保护 + 与原版状态字段同步。</summary>
        public static void Tick(FixedWingFlightPhysics fw, ObjectBase obj)
        {
            try
            {
                var cfg = DirectFlightConfig.Loaded;
                if (cfg == null || fw == null || obj == null) return;
                AircraftParameters ap = fw._ap as AircraftParameters;
                if (ap == null) return;

                float kt = fw.Velocity * 1.94384f;
                float stallKt = Mathf.Max(1f, ap._stallSpeed);
                float deployMaxKt = stallKt * Mathf.Max(1f, cfg.FlapsDeployMaxFactor);
                float autoRetractKt = stallKt * Mathf.Max(1.01f, cfg.FlapsAutoRetractFactor);

                // ---- F 键：放下 / 收起（收起随时允许；放下受限速保护，同 3PAC）----
                if (cfg.FlapsKey != KeyCode.None && Input.GetKeyDown(cfg.FlapsKey))
                {
                    if (Deployed)
                        Set(obj, false, "按键收起");
                    else if (kt <= deployMaxKt)
                        Set(obj, true, "按键放下");
                    else
                        DirectFlightDebug.Info("DirectFlight: 襟翼 速度过高不许放（" + kt.ToString("0")
                            + "kt > 限速 " + deployMaxKt.ToString("0") + "kt）");
                }

                // ---- 超速自动收起（防止高速带襟翼飞）----
                if (Deployed && kt > autoRetractKt)
                    Set(obj, false, "超速 " + kt.ToString("0") + "kt>" + autoRetractKt.ToString("0") + "kt 自动收起");

                SyncVanillaState(fw);
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 襟翼异常: " + e); }
        }

        /// <summary>面板按钮用：与 F 键同一条路径（同一套限速/超速规则）。</summary>
        public static void ToggleByPanel()
        {
            try
            {
                var cfg = DirectFlightConfig.Loaded;
                var fw = DirectFlightState.Fw;
                var obj = DirectFlightState.Piloted;
                if (cfg == null || fw == null || obj == null) return;
                AircraftParameters ap = fw._ap as AircraftParameters;
                float deployMaxKt = (ap != null ? Mathf.Max(1f, ap._stallSpeed) : 1f)
                                    * Mathf.Max(1f, cfg.FlapsDeployMaxFactor);
                float kt = fw.Velocity * 1.94384f;
                if (Deployed) Set(obj, false, "面板收起");
                else if (kt <= deployMaxKt) Set(obj, true, "面板放下");
                else
                    DirectFlightDebug.Info("DirectFlight: 襟翼 速度过高不许放（" + kt.ToString("0")
                        + "kt > 限速 " + deployMaxKt.ToString("0") + "kt）");
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 襟翼面板开关异常: " + e); }
        }

        private static void Set(ObjectBase obj, bool down, string why)
        {
            Deployed = down;
            PlayVisual(obj, down);
            DirectFlightDebug.Info("DirectFlight: 襟翼 " + (down ? "放下" : "收起") + "（" + why + "）");
        }

        private static string _warnedKey;   // 已提示过"本机没有该动画"的键（同机型不重复刷日志）

        /// <summary>放/收的代码动画（机型 ini 里的 Animation3=Flaps_Takeoff / Animation4=Flaps_Takeoff_Retract）。
        /// 机型没这两个动画时只提示一次，物理效果照常（不影响飞行）。</summary>
        private static void PlayVisual(ObjectBase obj, bool down)
        {
            try
            {
                if (obj == null) return;
                string key = down ? "Flaps_Takeoff" : "Flaps_Takeoff_Retract";
                if (obj.GetCodeAnimationByName(key) == null)
                {
                    if (_warnedKey != key)
                    {
                        _warnedKey = key;
                        DirectFlightDebug.Info("DirectFlight: 本机无代码动画 " + key + "（襟翼动画不可用，气动效果照常）");
                    }
                    return;
                }
                obj.PlayCodeAnim(key);
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 襟翼动画异常: " + e); }
        }

        /// <summary>把原版自己的 _flapsActive 同步成我们的状态：UpdateFlaps 被屏蔽了，但别处可能读它；
        /// 退出驾驶后原版接着管时，起点状态也是对的。</summary>
        private static void SyncVanillaState(FixedWingFlightPhysics fw)
        {
            try
            {
                if (_flapsActiveField == null)
                    _flapsActiveField = AccessTools.Field(typeof(FixedWingFlightPhysics), "_flapsActive");
                if (_flapsActiveField != null && (bool)_flapsActiveField.GetValue(fw) != Deployed)
                    _flapsActiveField.SetValue(fw, Deployed);
            }
            catch { }
        }

        /// <summary>原版 _flapsActive 只读（诊断/日志用）。</summary>
        internal static bool VanillaFlapsActive(FixedWingFlightPhysics fw)
        {
            try
            {
                if (_flapsActiveField == null)
                    _flapsActiveField = AccessTools.Field(typeof(FixedWingFlightPhysics), "_flapsActive");
                return _flapsActiveField != null && (bool)_flapsActiveField.GetValue(fw);
            }
            catch { return false; }
        }
    }

    /// <summary>
    /// 屏蔽原版"按速度自动放/收襟翼"（FixedWingFlightPhysics.UpdateFlaps）——驾驶本机时改由 DirectFlightFlaps 管。
    /// 不屏蔽的话：原版会在低速时自己放、并把动画切回它那套 setAnimsForSlowFlight，与 F 键手动状态互相打架。
    /// </summary>
    [HarmonyPatch(typeof(FixedWingFlightPhysics), "UpdateFlaps")]
    internal static class DirectFlightFlapsPatch
    {
        [HarmonyPrefix]
        static bool Prefix(FixedWingFlightPhysics __instance)
        {
            try
            {
                if (!DirectFlightState.IsActive) return true;                 // 没驾驶 → 原版照常
                if (!ReferenceEquals(DirectFlightState.Fw, __instance)) return true; // 不是我们在驾的这架 → 原版照常
                return false;                                                  // 我们驾的这架：襟翼全交给我们
            }
            catch { return true; }
        }
    }
}
