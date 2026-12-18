using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace MoreCameraMod
{
    /// <summary>
    /// 按键覆盖（2026-10-02，用户要求「覆盖原生按键」）：
    /// 本 mod 绑定的键，游戏原版热键不再响应。典型：
    ///   F6 只开关管理面板（原版会切到"下一艘玩家舰船"）
    ///   F7 只切鼠标旋转（原版会切到"上一架玩家飞机"）
    ///   小键盘 Enter 只开锁定视角（原版是"备用截图"）
    ///   鼠标侧键 3 只做 3PAC 视觉锁（原版是"切换编队内上一个单位"）
    ///   ……（凡 lockview.cfg 绑定了的键，对应原版动作一律让位）
    ///
    /// 做法与 DirectFlight 的 DrivingKeyIsolation 同一套：patch SeaPower.InputHandler 的
    /// getKey / getKeyDown / getKeyUp，用 InputHandler.KeyBindings（运行时键位表，玩家改过键也能对上）
    /// 找出"绑定键命中本 mod 键位"的原版 KeyAction，返回 false 让原版当它没被按。
    /// 与 DirectFlight 的隔离并存、互不干扰：两处都是 prefix，任一返回 false 即吞。
    /// 不吞：Cancel(Esc) / Pause —— 菜单与暂停必须留给游戏。
    /// 开关：lockview.cfg 的 OverrideVanillaKeys（默认 true，false=回到"按 mod 键也会触发原版功能"的旧行为）。
    /// </summary>
    internal static class ModKeyGuard
    {
        private static readonly HashSet<KeyAction> _blocked = new HashSet<KeyAction>();
        private static bool _built;
        private static float _nextTry;   // 建表失败（键位表还没就绪）时的下次重试时间
        /// <summary>兜底放行的原版动作（按名字比，不引枚举成员，游戏改了枚举也不炸）。</summary>
        private static readonly string[] _alwaysAllow = { "Cancel", "Pause" };

        internal static void ApplyAll(Harmony harmony)
        {
            Patch(harmony, "getKey");
            Patch(harmony, "getKeyDown");
            Patch(harmony, "getKeyUp");
        }

        private static void Patch(Harmony h, string methodName)
        {
            try
            {
                Type t = AccessTools.TypeByName("SeaPower.InputHandler");
                if (t == null) { MoreCameraDebug.Info("MoreCamera: 未找到 SeaPower.InputHandler，跳过按键覆盖 " + methodName); return; }
                MethodInfo mi = AccessTools.Method(t, methodName);
                if (mi == null) { MoreCameraDebug.Info("MoreCamera: 未找到 InputHandler." + methodName + "，跳过该条按键覆盖"); return; }
                h.Patch(mi, prefix: new HarmonyMethod(typeof(ModKeyGuard), nameof(BlockIfOwned)));
                MoreCameraDebug.Info("MoreCamera: 已挂按键覆盖 SeaPower.InputHandler." + methodName);
            }
            catch (Exception e)
            {
                MoreCameraDebug.Info("MoreCamera: 挂按键覆盖 " + methodName + " 异常: " + e.Message);
            }
        }

        /// <summary>Prefix：该原版动作的绑定键含本 mod 的键 → 返回 false 让原版当它没按。</summary>
        private static bool BlockIfOwned(object __instance, KeyAction action)
        {
            try
            {
                var cfg = MoreCameraConfig.Loaded;
                if (cfg == null || !cfg.OverrideVanillaKeys) return true;
                // 键位表由 InputHandler 在进关卡后装载，可能晚于本 patch 首次调用 → 失败时每秒重试
                if (!_built)
                {
                    if (Time.unscaledTime < _nextTry) return true;
                    _nextTry = Time.unscaledTime + 1f;
                    Rebuild(__instance);
                }
                return !_built || !_blocked.Contains(action);
            }
            catch { return true; }
        }

        private static void Rebuild(object inputHandler)
        {
            _blocked.Clear();
            _built = false;
            try
            {
                var mine = CollectModKeys();
                if (mine.Count == 0) return;
                PropertyInfo pi = AccessTools.Property(inputHandler.GetType(), "KeyBindings");
                var bindings = pi != null ? pi.GetValue(inputHandler) as System.Collections.IEnumerable : null;
                if (bindings == null) return;
                FieldInfo codesField = null;
                PropertyInfo actionProp = null;
                foreach (object b in bindings)
                {
                    if (b == null) continue;
                    Type bt = b.GetType();
                    if (codesField == null) codesField = AccessTools.Field(bt, "keyCodes");
                    if (actionProp == null) actionProp = AccessTools.Property(bt, "KeyAction");
                    if (codesField == null || actionProp == null) return;
                    var codes = codesField.GetValue(b) as List<KeyCode>;
                    if (codes == null) continue;
                    bool hit = false;
                    for (int i = 0; i < codes.Count && !hit; i++)
                        hit = mine.Contains(codes[i]);
                    if (!hit) continue;
                    object act = actionProp.GetValue(b, null);
                    if (act is KeyAction ka)
                    {
                        string nm = ka.ToString();
                        bool allow = false;
                        for (int i = 0; i < _alwaysAllow.Length && !allow; i++) allow = nm == _alwaysAllow[i];
                        if (!allow) _blocked.Add(ka);
                    }
                }
                _built = true;
                var sb = new System.Text.StringBuilder();
                foreach (KeyAction a in _blocked)
                {
                    if (sb.Length > 0) sb.Append(", ");
                    sb.Append(a);
                }
                MoreCameraDebug.Info("MoreCamera: 按键覆盖生效，原版热键被本 mod 键位占用 " + _blocked.Count + " 个: " + sb);
            }
            catch (Exception e)
            {
                _built = false;
                MoreCameraDebug.Info("MoreCamera: 构建按键覆盖表异常: " + e);
            }
        }

        /// <summary>本 mod 用到的所有键（MoreCameraConfig 的 KeyCode 字段自动收集，含后续新增的键）。</summary>
        private static HashSet<KeyCode> CollectModKeys()
        {
            var set = new HashSet<KeyCode>();
            try
            {
                var cfg = MoreCameraConfig.Loaded;
                if (cfg == null) return set;
                foreach (FieldInfo f in typeof(MoreCameraConfig).GetFields(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (f.FieldType != typeof(KeyCode)) continue;
                    var v = (KeyCode)f.GetValue(cfg);
                    if (v != KeyCode.None) set.Add(v);
                }
            }
            catch { }
            return set;
        }
    }
}
