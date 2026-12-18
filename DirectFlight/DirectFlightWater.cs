using System;
using System.Collections.Generic;
using System.Reflection;
using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// 只调水面的“直接调色”：找 Ceto 海洋材质，改浅水/深水/水体/高光颜色。
    /// 与全局 LUT 不同，天空/机体/UI 不受影响；随游戏滤镜开关，关闭恢复。
    /// </summary>
    internal static class DirectFlightWater
    {
        private sealed class Entry
        {
            public Material M;
            public string Prop;
            public Color Orig;
        }

        private static readonly List<Entry> Entries = new List<Entry>();
        private static readonly List<Material> Mats = new List<Material>();
        private static bool _active;
        private static float _nextScan;
        private static bool _oceanColorScanned;

        private static readonly string[] ColorProps =
        {
            "_ShallowWaterColor", "_DeepWaterColor", "_WaterColor",
            "_AboveWaterFogColor", "_BelowWaterFogColor", "_SpecularColor",
            "_DefaultOceanColor", "_Ocean", "Ceto_BelowInscatterColor",
            "_BelowInscatterColor", "_AboveInscatterColor"
        };

        internal static void SetActive(bool on)
        {
            _active = on;
            if (!on) { Restore(); return; }
            Scan();
        }

        internal static void Tick()
        {
            if (!_active) return;
            if (Time.unscaledTime < _nextScan) return;
            _nextScan = Time.unscaledTime + 1f;
            if (Mats.Count == 0) Scan();
        }

        private static void Scan()
        {
            try
            {
                if (Mats.Count == 0)
                {
                    // 所有已加载材质里找带水面颜色属性的（不依赖命名），避免扫全场景 Renderer 卡顿
                    var all = Resources.FindObjectsOfTypeAll<Material>();
                    for (int i = 0; i < all.Length; i++)
                    {
                        var m = all[i];
                        if (m == null || m.shader == null || Mats.Contains(m)) continue;
                        if (HasWaterColor(m)) Mats.Add(m);
                    }
                    // Ceto Ocean 实例上的 Material 字段
                    FindOceanInstanceMaterials();
                }
                if (!_oceanColorScanned)
                {
                    _oceanColorScanned = true;
                    FindOceanColorFields();
                }
                for (int i = 0; i < Mats.Count; i++) ApplyMaterial(Mats[i]);
            }
            catch { }
        }

        /// <summary>一次性打印海洋相关 Renderer/材质/Shader 属性，确认这版 Ceto 水面材质叫什么。</summary>
        private static void LogOceanDiagnostics()
        {
            try
            {
                FindOceanColorFields();
                // OceanManager 的 ProjectedGrid/PlanarReflection/UnderWater 子物体
                var om = Singleton<OceanManager>.Instance;
                if (om != null)
                {
                    var t = typeof(OceanManager);
                    var ps = t.GetProperties(BindingFlags.Public | BindingFlags.Instance);
                    for (int i = 0; i < ps.Length; i++)
                    {
                        object v = null;
                        try { v = ps[i].GetValue(om, null); } catch { }
                        var c = v as Component;
                        if (c == null || c.gameObject == null) continue;
                        LogRenderers(c.gameObject, "OceanManager." + ps[i].Name);
                    }
                }
                // 场景里所有名字/Shader 像海洋的 Renderer
                var rs = Resources.FindObjectsOfTypeAll<Renderer>();
                for (int i = 0; i < rs.Length; i++)
                {
                    var r = rs[i];
                    if (r == null) continue;
                    var m = r.sharedMaterial;
                    string sh = m != null && m.shader != null ? (m.shader.name ?? "").ToLowerInvariant() : "";
                    string mn = m != null ? (m.name ?? "").ToLowerInvariant() : "";
                    // 只记 Ceto/Ocean 本体，不要水花/气泡粒子刷屏
                    if (!(sh.Contains("ceto") || sh.Contains("ocean") || mn.Contains("ocean")))
                        continue;
                    LogRenderers(r.gameObject, "Scene");
                }
            }
            catch { }
        }

        private sealed class OceanColorEntry
        {
            public object Obj;
            public FieldInfo Field;
            public PropertyInfo Prop;
            public object Orig;
        }
        private static readonly List<OceanColorEntry> OceanColors = new List<OceanColorEntry>();

        private static void FindOceanColorFields()
        {
            try
            {
                Type ot = null;
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    var t = a.GetType("Ceto.Ocean", false) ?? a.GetType("Ocean", false);
                    if (t != null) { ot = t; break; }
                }
                if (ot == null) return;
                var pi = ot.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static);
                object inst = pi != null ? pi.GetValue(null) : null;
                if (inst == null) return;

                var fs = ot.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                for (int i = 0; i < fs.Length; i++)
                {
                    string n = fs[i].Name.ToLowerInvariant();
                    if (!(n.Contains("ocean") || n.Contains("water") || n.Contains("inscatter"))) continue;
                    if (fs[i].FieldType == typeof(Color))
                    {
                        var e = new OceanColorEntry { Obj = inst, Field = fs[i], Orig = fs[i].GetValue(inst) };
                        OceanColors.Add(e);
                        fs[i].SetValue(inst, Grade((Color)e.Orig, fs[i].Name));
                    }
                    else if (fs[i].FieldType == typeof(Color32))
                    {
                        Color32 c = (Color32)fs[i].GetValue(inst);
                        var e = new OceanColorEntry { Obj = inst, Field = fs[i], Orig = (object)c };
                        OceanColors.Add(e);
                        Color g = Grade(c, fs[i].Name);
                        fs[i].SetValue(inst, (Color32)g);
                    }
                }
            }
            catch { }
        }

        private static void LogRenderers(GameObject go, string tag)
        {
            try
            {
                var rs = go.GetComponentsInChildren<Renderer>(true);
                for (int i = 0; i < rs.Length; i++)
                {
                    var r = rs[i];
                    if (r == null) continue;
                    var ms = r.sharedMaterials;
                    if (ms == null) continue;
                    for (int k = 0; k < ms.Length; k++)
                    {
                        var m = ms[k];
                        if (m == null || m.shader == null) continue;
                        LogProps(m);
                        DirectFlightDebug.Info("DirectFlight: 海洋候选 [" + tag + "] renderer=" + r.name
                            + " material=" + m.name + " shader=" + m.shader.name);
                    }
                }
            }
            catch { }
        }

        private static bool HasWaterColor(Material m)
        {
            for (int i = 0; i < ColorProps.Length; i++)
                if (m.HasProperty(ColorProps[i])) return true;
            return false;
        }

        private static void FindOceanInstanceMaterials()
        {
            try
            {
                Type ot = null;
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    var t = a.GetType("Ceto.Ocean", false);
                    if (t != null) { ot = t; break; }
                }
                if (ot == null) return;
                object inst = null;
                var pi = ot.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static);
                if (pi != null) inst = pi.GetValue(null);
                if (inst == null) return;
                AddMaterialMembers(ot, inst);
            }
            catch { }
        }

        private static void AddMaterialMembers(Type t, object inst)
        {
            try
            {
                var fs = t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                for (int i = 0; i < fs.Length; i++)
                {
                    if (fs[i].FieldType == typeof(Material))
                        AddMat(fs[i].GetValue(inst) as Material);
                    else if (fs[i].FieldType == typeof(Material[]))
                    {
                        var arr = fs[i].GetValue(inst) as Material[];
                        if (arr != null) for (int k = 0; k < arr.Length; k++) AddMat(arr[k]);
                    }
                }
                var ps = t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                for (int i = 0; i < ps.Length; i++)
                {
                    if (ps[i].PropertyType == typeof(Material))
                        AddMat(ps[i].GetValue(inst, null) as Material);
                }
            }
            catch { }
        }

        private static void AddMat(Material m)
        {
            if (m == null || m.shader == null || Mats.Contains(m)) return;
            Mats.Add(m);
        }

        private static void LogProps(Material m)
        {
            try
            {
                string list = "";
                int n = m.shader.GetPropertyCount();
                for (int i = 0; i < n; i++)
                {
                    string p = m.shader.GetPropertyName(i);
                    if (p.IndexOf("color", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        p.IndexOf("water", StringComparison.OrdinalIgnoreCase) >= 0)
                        list += p + " ";
                }
                DirectFlightDebug.Info("DirectFlight: 水体材质 " + m.name + " shader=" + m.shader.name
                    + " 有水面色=" + HasWaterColor(m) + " 颜色属性=" + list);
            }
            catch { }
        }

        private static void ApplyMaterial(Material m)
        {
            for (int i = 0; i < ColorProps.Length; i++)
            {
                string p = ColorProps[i];
                if (!m.HasProperty(p)) continue;
                Entry e = Entries.Find(x => ReferenceEquals(x.M, m) && x.Prop == p);
                if (e == null)
                {
                    e = new Entry { M = m, Prop = p, Orig = m.GetColor(p) };
                    Entries.Add(e);
                }
                m.SetColor(p, Grade(e.Orig, p));
            }
        }

        private static Color Grade(Color c, string prop)
        {
            // 只让水更深、更饱和，不下重手；高光只轻微暖一点
            float darken = prop == "_SpecularColor" ? 1f : 0.88f;
            float sat = prop == "_SpecularColor" ? 1f : 1.12f;
            Color.RGBToHSV(c, out float h, out float s, out float v);
            s = Mathf.Clamp01(s * sat);
            v = Mathf.Clamp01(v * darken);
            // 蓝色系稍微往青蓝偏一点，避免死蓝
            if (h > 0.45f && h < 0.72f) h = Mathf.Lerp(h, 0.55f, 0.12f);
            return Color.HSVToRGB(h, s, v);
        }

        private static void Restore()
        {
            for (int i = 0; i < Entries.Count; i++)
            {
                var e = Entries[i];
                if (e.M != null) { try { e.M.SetColor(e.Prop, e.Orig); } catch { } }
            }
            Entries.Clear();
            Mats.Clear();
            for (int i = 0; i < OceanColors.Count; i++)
            {
                var e = OceanColors[i];
                if (e == null) continue;
                try
                {
                    if (e.Field != null) e.Field.SetValue(e.Obj, e.Orig);
                    else if (e.Prop != null) e.Prop.SetValue(e.Obj, e.Orig, null);
                }
                catch { }
            }
            OceanColors.Clear();
            _oceanColorScanned = false;
        }
    }
}
