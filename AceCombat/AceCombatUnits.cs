using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace AceCombatMod
{
    /// <summary>
    /// 全场单位枚举与属性读取（AI + 非 AI 两张表，原版 ObjectsManager 维护）。
    /// 只处理固定翼 Aircraft（直升机是独立的 Helicopter/HelicopterParameters，飞行模型不同，本 mod 不碰）。
    /// </summary>
    internal static class AceCombatUnits
    {
        private static readonly List<Aircraft> Buffer = new List<Aircraft>(256);
        private static readonly HashSet<ObjectBase> Seen = new HashSet<ObjectBase>();
        private static FieldInfo _apField; // WeaponBase/Ammunition 等运行时类型链上的 _ap

        /// <summary>当前选中的单位（无则 null）。</summary>
        public static ObjectBase Selected()
        {
            try
            {
                var rp = Singleton<RenderPosition>.Instance;
                return rp != null ? rp.getSelectedObject() : null;
            }
            catch { return null; }
        }

        /// <summary>控制 mod 正在操纵的那一架（没有则 null）。</summary>
        public static ObjectBase Piloted()
        {
            return AceCombatBridge.Piloted;
        }

        /// <summary>该单位是否由控制 mod 操纵（本 mod 默认不改它）。</summary>
        public static bool IsPiloted(ObjectBase o)
        {
            if (o == null) return false;
            return ReferenceEquals(o, AceCombatBridge.Piloted);
        }

        /// <summary>枚举场上全部"活着的固定翼飞机"（AI + 非 AI 去重）。每次调用返回的是内部缓冲，勿持有。</summary>
        public static List<Aircraft> AllAircraft()
        {
            Buffer.Clear();
            Seen.Clear();
            try
            {
                var om = Singleton<ObjectsManager>.Instance;
                if (om == null) return Buffer;
                AddFrom(om.ListOfAllAIUnits);
                AddFrom(om.ListOfAllNonAIUnits);
            }
            catch (Exception e)
            {
                AceCombatDebug.Info("AceCombat: 单位枚举异常: " + e);
            }
            return Buffer;
        }

        private static void AddFrom(List<ObjectBase> list)
        {
            if (list == null) return;
            for (int i = 0; i < list.Count; i++)
            {
                ObjectBase o = list[i];
                if (o == null || o.transform == null) continue;
                if (!Seen.Add(o)) continue;
                if (!(o is Aircraft ac)) continue;   // 只认固定翼
                if (ac.IsDestroyed) continue;
                Buffer.Add(ac);
            }
        }

        /// <summary>取某单位的飞机参数（不是 Aircraft 或取不到 → null）。</summary>
        public static AircraftParameters ApOf(ObjectBase o)
        {
            try
            {
                if (o is Aircraft ac) return ac.Ap as AircraftParameters;
            }
            catch { }
            return null;
        }

        /// <summary>机种 ini 名（如 usaf_f-15e），BOSS 设置以它为键。</summary>
        public static string IniNameOf(ObjectBase o)
        {
            try
            {
                if (o != null && o._obp != null && !string.IsNullOrEmpty(o._obp._objectIniName))
                    return o._obp._objectIniName;
            }
            catch { }
            return null;
        }

        /// <summary>显示名（面板用）。</summary>
        public static string NameOf(ObjectBase o)
        {
            try { return o != null ? o.DisplayNameShort : "-"; }
            catch { return "?"; }
        }

        /// <summary>运行时类型链上找名为 _ap 的字段（WeaponBase / Ammunition 等），找到后缓存。</summary>
        public static FieldInfo FindApField(Type t)
        {
            if (_apField != null && _apField.DeclaringType != null && _apField.DeclaringType.IsAssignableFrom(t))
                return _apField;
            try
            {
                for (Type cur = t; cur != null; cur = cur.BaseType)
                {
                    FieldInfo f = cur.GetField("_ap", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (f != null) { _apField = f; return f; }
                }
            }
            catch { }
            return null;
        }

        /// <summary>取 WeaponBase/Ammunition 上的弹药参数。</summary>
        public static AmmunitionParameters AmmoParams(object obj)
        {
            try
            {
                if (obj == null) return null;
                FieldInfo f = FindApField(obj.GetType());
                return f != null ? f.GetValue(obj) as AmmunitionParameters : null;
            }
            catch { return null; }
        }

        /// <summary>对象参数里的武器系统表。</summary>
        public static List<WeaponSystem> WeaponSystemsOf(ObjectBase o)
        {
            try
            {
                if (o == null || o._obp == null) return null;
                return o._obp._weaponSystems;
            }
            catch { return null; }
        }
    }
}
