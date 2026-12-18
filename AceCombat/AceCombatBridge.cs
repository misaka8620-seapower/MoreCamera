using System;
using System.Reflection;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace AceCombatMod
{
    /// <summary>
    /// 到控制 mod（DirectFlightMod.dll）的单向桥：只读它的两个状态，不引用其程序集（未装则全部功能静默关闭）。
    /// - 皇牌空战开关：DirectFlightMod.DirectFlightConfig.Loaded.AceMode（public 字段，类型 internal → 反射）
    /// - 被控制 mod 操纵的单位：DirectFlightMod.DirectFlightStatus.Piloted（public static 属性，跨 dll 契约）
    /// 依赖方向单向：DirectFlight 不知道本 mod 存在。
    /// </summary>
    internal static class AceCombatBridge
    {
        private static bool _tried;
        private static PropertyInfo _loadedProp;   // DirectFlightConfig.Loaded
        private static FieldInfo _aceField;        // DirectFlightConfig.AceMode
        private static PropertyInfo _pilotedProp;  // DirectFlightStatus.Piloted
        private static object _loadedObj;

        private static void Resolve()
        {
            if (_tried) return;
            _tried = true;
            try
            {
                Type cfgType = AccessTools.TypeByName("DirectFlightMod.DirectFlightConfig");
                if (cfgType != null)
                {
                    _loadedProp = cfgType.GetProperty("Loaded", BindingFlags.Public | BindingFlags.Static);
                    _aceField = cfgType.GetField("AceMode", BindingFlags.Public | BindingFlags.Instance);
                }
                Type stType = AccessTools.TypeByName("DirectFlightMod.DirectFlightStatus");
                if (stType != null)
                    _pilotedProp = stType.GetProperty("Piloted", BindingFlags.Public | BindingFlags.Static);

                bool ok = _loadedProp != null && _aceField != null;
                AceCombatDebug.Info("AceCombat: 桥接控制 mod → "
                    + (ok ? "成功" : "未找到（本 mod 功能将保持关闭）")
                    + (stType != null ? "；Piloted 契约可用" : "；Piloted 契约缺失"));
            }
            catch (Exception e)
            {
                AceCombatDebug.Info("AceCombat: 桥接解析异常: " + e);
            }
        }

        /// <summary>控制 mod 是否已加载且能读到皇牌空战开关。</summary>
        public static bool Available
        {
            get { Resolve(); return _loadedProp != null && _aceField != null; }
        }

        /// <summary>控制 mod 的皇牌空战模式是否开启（未装控制 mod → false）。</summary>
        public static bool AceOn
        {
            get
            {
                Resolve();
                try
                {
                    if (_loadedProp == null || _aceField == null) return false;
                    if (_loadedObj == null) _loadedObj = _loadedProp.GetValue(null);
                    if (_loadedObj == null) return false;
                    object v = _aceField.GetValue(_loadedObj);
                    return v is bool b && b;
                }
                catch { return false; }
            }
        }

        // ---- 控制 mod 的 F11 面板是否开着（读它的 DirectFlightDriver._showPanel 私有字段）----
        private static Component _driver;
        private static FieldInfo _showPanelField;
        private static float _nextFind;
        private static bool _lastKnown;

        /// <summary>是否拿到了控制 mod 面板的开关状态（拿不到时调用方走兜底）。</summary>
        public static bool ControlPanelKnown { get { return _driver != null && _showPanelField != null; } }

        /// <summary>控制 mod 的管理面板(F11)当前是否显示中——本 mod 面板跟着它一起显示/消失。</summary>
        public static bool ControlPanelOpen
        {
            get
            {
                Resolve();
                try
                {
                    if (_driver == null)
                    {
                        // 每 2 秒找一次它的 Driver（组件可能后于本 mod 创建/被销毁重建）
                        if (Time.unscaledTime < _nextFind) return _lastKnown;
                        _nextFind = Time.unscaledTime + 2f;
                        Type t = AccessTools.TypeByName("DirectFlightMod.DirectFlightDriver");
                        if (t == null) return _lastKnown;
                        if (_showPanelField == null) _showPanelField = AccessTools.Field(t, "_showPanel");
                        _driver = UnityEngine.Object.FindFirstObjectByType(t) as Component;
                        if (_driver == null) return _lastKnown;
                        AceCombatDebug.Info("AceCombat: 找到控制 mod 管理面板，开始同步显示");
                    }
                    if (_showPanelField == null) return _lastKnown;
                    object v = _showPanelField.GetValue(_driver);
                    _lastKnown = v is bool b && b;
                    return _lastKnown;
                }
                catch { return _lastKnown; }
            }
        }

        /// <summary>控制 mod 正在操纵的单位（没有则 null）。那一架由控制 mod 自己改，本 mod 默认跳过。</summary>
        public static ObjectBase Piloted
        {
            get
            {
                Resolve();
                try
                {
                    if (_pilotedProp == null) return null;
                    return _pilotedProp.GetValue(null) as ObjectBase;
                }
                catch { return null; }
            }
        }
    }
}
