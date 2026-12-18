using System;
using System.Reflection;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// 本机雷达开关（2026-09-12 用户："T 开关雷达（原版有这个）"）。
    ///
    /// 原版这条路怎么走的（反编译 InputHandler.handleGameplayHotkeys，LeftShift+A）：
    ///   `Globals._mainGameViewModel.SelectedViewModel.Value as ObjectBaseViewModel`
    ///   → `ObjectSensors.ToggleAirSearchRadars()`（SeapowerUI.ViewModels.ObjectSensorViewModel:83）：
    ///   把 `_obp._airSearchRadars` 里每个 SensorSystemRadar 挨个 Enable()/Disable()，
    ///   翻 `ObjectBase.IsAirSearchRadarsOn`，再放一句语音（AirRadarOn / AirRadarOff）。
    ///
    /// 这里**直接复用原版那个 ViewModel**（不自己重写开关逻辑，行为/语音与 Shift+A 完全一致），
    /// 目标换成"正在驾驶的这架"（原版走的是"当前选中"的单位）。ViewModel 构造里会建上下文菜单，
    /// 所以按机缓存一份（换机才重建），不要每次按键 new。
    ///
    /// 用反射解析类型：游戏版本不含这些类型时只打一条日志、静默关闭本功能，不影响其它部分。
    /// </summary>
    internal static class DirectFlightRadar
    {
        private static bool _resolved;
        private static ConstructorInfo _ctor;      // ObjectSensorViewModel(ObjectBase)
        private static MethodInfo _toggle;         // ToggleAirSearchRadars()
        private static bool _unavailable;
        private static object _vm;                 // 缓存的 ViewModel
        private static ObjectBase _vmOwner;        // 它服务的那架

        private static void Resolve()
        {
            if (_resolved) return;
            _resolved = true;
            try
            {
                Type t = AccessTools.TypeByName("SeapowerUI.ViewModels.ObjectSensorViewModel");
                if (t == null)
                {
                    _unavailable = true;
                    DirectFlightDebug.Info("DirectFlight: 未找到 ObjectSensorViewModel，T 键雷达开关关闭");
                    return;
                }
                _ctor = t.GetConstructor(new[] { typeof(ObjectBase) });
                _toggle = t.GetMethod("ToggleAirSearchRadars", BindingFlags.Public | BindingFlags.Instance);
                if (_ctor == null || _toggle == null)
                {
                    _unavailable = true;
                    DirectFlightDebug.Info("DirectFlight: ObjectSensorViewModel 缺构造/方法，T 键雷达开关关闭");
                }
            }
            catch (Exception e)
            {
                _unavailable = true;
                DirectFlightDebug.Info("DirectFlight: T 键雷达开关解析异常: " + e);
            }
        }

        /// <summary>切换正在驾驶这架飞机的机载雷达；返回是否真的动了（无雷达/解析失败 = false）。</summary>
        public static bool Toggle(ObjectBase obj)
        {
            Resolve();
            if (_unavailable || obj == null) return false;
            try
            {
                if (!ReferenceEquals(_vmOwner, obj))
                {
                    _vm = _ctor.Invoke(new object[] { obj });
                    _vmOwner = obj;
                }
                bool ok = (bool)_toggle.Invoke(_vm, null);
                DirectFlightDebug.Info("DirectFlight: T 键雷达 " + (ok ? "已切换（原版 ToggleAirSearchRadars）" : "无雷达可切"));
                return ok;
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: T 键雷达异常: " + e);
                return false;
            }
        }

        /// <summary>退出驾驶时丢缓存（下次驾驶重建，避免留着旧机的 ViewModel）。</summary>
        public static void Reset()
        {
            _vm = null;
            _vmOwner = null;
        }

        private static PropertyInfo _isOnProp;      // ObjectBase.IsAirSearchRadarsOn（ReactiveProperty<bool>）
        private static PropertyInfo _reactiveValue; // ReactiveProperty<T>.Value

        /// <summary>本机雷达当前是否开机（面板显示用；没雷达/拿不到时返回 null）。
        /// 走反射读：ReactiveProperty 在 UniRx 程序集里，本 mod 不引用它（只用它的 Value）。</summary>
        public static bool? IsOn(ObjectBase obj)
        {
            try
            {
                if (obj == null || obj._obp == null || obj._obp._airSearchRadars == null
                    || obj._obp._airSearchRadars.Count < 1) return null;
                if (_isOnProp == null) _isOnProp = AccessTools.Property(typeof(ObjectBase), "IsAirSearchRadarsOn");
                object rp = _isOnProp != null ? _isOnProp.GetValue(obj, null) : null;
                if (rp == null) return null;
                if (_reactiveValue == null) _reactiveValue = AccessTools.Property(rp.GetType(), "Value");
                object v = _reactiveValue != null ? _reactiveValue.GetValue(rp, null) : null;
                return v is bool b ? (bool?)b : null;
            }
            catch { return null; }
        }
    }
}
