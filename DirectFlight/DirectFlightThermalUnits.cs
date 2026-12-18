using System;
using System.Collections.Generic;
using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// 光学热像下的单位提亮（复制地面 mod DirectGroundThermal 的做法）：
    /// 扫描所有单位/武器实体，把 Mesh/SkinnedMeshRenderer 材质换成“保留原贴图 + 强自发光”的
    /// Standard 材质，让热像滤镜下单位呈亮白；关闭热像/光学时恢复原材质并销毁克隆。
    /// </summary>
    internal static class DirectFlightThermalUnits
    {
        private sealed class State
        {
            public Renderer R;
            public Material[] Mats;
            public bool Enabled;
        }

        private static readonly List<State> States = new List<State>();
        private static readonly HashSet<Renderer> Seen = new HashSet<Renderer>();
        private static readonly List<Material> Created = new List<Material>();
        // 热像下隐藏“冷粒子”（地面 mod 同款）：行走沙尘/烟雾/水汽/尾迹/尾流
        private static readonly List<State> SmokeStates = new List<State>();
        private static readonly HashSet<Renderer> SmokeSeen = new HashSet<Renderer>();
        private static Material _fallback;
        private static bool _active;
        private static float _nextScan;

        internal static void SetActive(bool on)
        {
            if (on == _active)
            {
                if (on) TickScan();
                return;
            }
            _active = on;
            if (!on)
            {
                Restore();
                return;
            }
            Scan();
        }

        internal static void TickScan()
        {
            if (!_active) return;
            if (Time.unscaledTime < _nextScan) return;
            _nextScan = Time.unscaledTime + 0.5f;
            Scan();
        }

        private static void Scan()
        {
            EnsureFallback();
            try
            {
                var om = Singleton<ObjectsManager>.Instance;
                if (om == null) return;
                if (om._listOfAllUnits != null)
                    foreach (var u in om._listOfAllUnits) ScanUnit(u);
                if (om._listOfAllObjects != null)
                    foreach (var o in om._listOfAllObjects)
                        if (o is WeaponBase) ScanUnit(o);
            }
            catch { }
            ScanSmoke();
        }

        // ---------------- 行走沙尘/烟雾隐藏（复制 DirectGroundThermal.ScanSmoke） ----------------

        private static bool ShouldHideParticle(GameObject go)
        {
            string n = (go.name ?? "").ToLowerInvariant();
            if (n.Contains("fire") || n.Contains("flame") || n.Contains("burn") || n.Contains("explosion") ||
                n.Contains("muzzle") || n.Contains("tracer") || n.Contains("flash"))
                return false;
            string[] keys = { "dust", "smoke", "steam", "exhaust", "contrail", "wake", "spray", "vehicle_movement" };
            foreach (var k in keys) if (n.Contains(k)) return true;
            return false;
        }

        private static void HideParticles(GameObject go)
        {
            var list = new List<Renderer>();
            try
            {
                foreach (var r in go.GetComponentsInChildren<ParticleSystemRenderer>(true)) if (r != null) list.Add(r);
                foreach (var r in go.GetComponentsInChildren<TrailRenderer>(true)) if (r != null) list.Add(r);
            }
            catch { }
            foreach (var r in list)
            {
                if (SmokeSeen.Contains(r)) continue;
                SmokeSeen.Add(r);
                var st = new State { R = r };
                SmokeStates.Add(st);
                st.Enabled = r.enabled;
                try { r.enabled = false; } catch { }
            }
        }

        private static void ScanSmoke()
        {
            try
            {
                var em = Singleton<EffectsManager>.Instance;
                if (em != null && em._spawnedEffects != null)
                {
                    foreach (var go in em._spawnedEffects)
                    {
                        if (go == null) continue;
                        // 热像里只隐藏灰尘/烟雾类冷粒子；火光/爆炸/炮口焰/曳光保留
                        if (!ShouldHideParticle(go)) continue;
                        HideParticles(go);
                    }
                }
                // 地面单位自带的 DustEffect（LandUnitParams._dustEffectPS）同样隐藏
                var om = Singleton<ObjectsManager>.Instance;
                if (om != null && om._listOfAllUnits != null)
                {
                    foreach (var u in om._listOfAllUnits)
                    {
                        var lu = u as LandUnit;
                        if (lu == null || lu.LandUnitParams == null) continue;
                        var ps = lu.LandUnitParams._dustEffectPS;
                        if (ps != null && ps.gameObject != null) HideParticles(ps.gameObject);
                    }
                }
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 热像沙尘隐藏异常: " + e.Message); }
        }

        private static void ScanUnit(ObjectBase u)
        {
            if (u == null || u.transform == null) return;
            if (ReferenceEquals(u, DirectFlightState.Piloted)) return; // 本机在光学里隐藏，不用提亮
            try
            {
                var rs = u.GetComponentsInChildren<Renderer>(true);
                for (int i = 0; i < rs.Length; i++)
                {
                    Renderer r = rs[i];
                    if (!(r is MeshRenderer) && !(r is SkinnedMeshRenderer)) continue;
                    if (Seen.Contains(r)) continue;
                    Seen.Add(r);
                    var st = new State { R = r, Mats = r.sharedMaterials };
                    States.Add(st);
                    try
                    {
                        int n = st.Mats != null && st.Mats.Length > 0 ? st.Mats.Length : 1;
                        var mats = new Material[n];
                        for (int k = 0; k < n; k++)
                            mats[k] = MakeDetail(st.Mats != null && k < st.Mats.Length ? st.Mats[k] : null);
                        r.sharedMaterials = mats;
                    }
                    catch { }
                }
            }
            catch { }
        }

        private static Material MakeDetail(Material orig)
        {
            Texture tex = null;
            try { if (orig != null && orig.HasProperty("_MainTex")) tex = orig.mainTexture; } catch { }
            try
            {
                Shader sh = Shader.Find("Standard");
                if (sh != null)
                {
                    var m = new Material(sh) { name = "DF_ThermalDetail" };
                    m.color = Color.white;
                    if (tex != null) m.mainTexture = tex;
                    m.EnableKeyword("_EMISSION");
                    if (m.HasProperty("_EmissionMap") && tex != null) m.SetTexture("_EmissionMap", tex);
                    if (m.HasProperty("_EmissionColor"))
                        m.SetColor("_EmissionColor", new Color(3.2f, 3.2f, 3.2f, 1f));
                    if (m.HasProperty("_Glossiness")) m.SetFloat("_Glossiness", 0f);
                    if (m.HasProperty("_Metallic")) m.SetFloat("_Metallic", 0f);
                    Created.Add(m);
                    return m;
                }
            }
            catch { }
            try
            {
                Shader ush = Shader.Find("Unlit/Texture");
                if (ush != null)
                {
                    var m = new Material(ush) { name = "DF_ThermalDetail" };
                    if (tex != null) m.mainTexture = tex;
                    m.color = Color.white;
                    Created.Add(m);
                    return m;
                }
            }
            catch { }
            return _fallback;
        }

        private static void EnsureFallback()
        {
            if (_fallback != null) return;
            Shader sh = Shader.Find("Unlit/Color");
            if (sh == null) sh = Shader.Find("Sprites/Default");
            if (sh == null) sh = Shader.Find("Standard");
            if (sh == null) return;
            _fallback = new Material(sh) { name = "DF_ThermalUnit" };
            try
            {
                _fallback.color = Color.white;
                if (_fallback.HasProperty("_Color")) _fallback.SetColor("_Color", Color.white);
                if (_fallback.HasProperty("_EmissionColor"))
                {
                    _fallback.EnableKeyword("_EMISSION");
                    _fallback.SetColor("_EmissionColor", Color.white * 3.5f);
                }
            }
            catch { }
            Created.Add(_fallback);
        }

        // ---------------- 白光光学：导弹红光高亮（复制 DirectGroundThermal.TickScopeHighlight） ----------------

        private static bool _whiteGlow;
        private static float _nextWhiteGlowScan;
        private static Material _missileRedMat;
        private static readonly List<State> GlowStates = new List<State>();
        private static readonly HashSet<Renderer> GlowSeen = new HashSet<Renderer>();
        private static readonly HashSet<int> GlowObjects = new HashSet<int>();

        internal static void TickWhiteGlow(bool want)
        {
            try
            {
                bool on = want && !_active; // 热像开启时由单位白热高亮接管
                if (!on)
                {
                    if (_whiteGlow) RestoreWhiteGlow();
                    return;
                }
                if (!_whiteGlow)
                {
                    _whiteGlow = true;
                    _nextWhiteGlowScan = 0f;
                }
                if (Time.unscaledTime < _nextWhiteGlowScan) return;
                _nextWhiteGlowScan = Time.unscaledTime + 0.35f;
                ScanWhiteGlow();
            }
            catch { }
        }

        private static bool IsMissileLike(ObjectBase o)
        {
            var wb = o as WeaponBase;
            return wb != null && wb._ap != null && wb._ap._type == Ammunition.Type.Missile;
        }

        private static Material MissileRedMaterial()
        {
            if (_missileRedMat != null) return _missileRedMat;
            Shader sh = Shader.Find("Standard");
            if (sh == null) sh = Shader.Find("Unlit/Color");
            if (sh == null) return null;
            _missileRedMat = new Material(sh) { name = "DF_MissileRedGlow" };
            try
            {
                _missileRedMat.color = new Color(0.55f, 0.02f, 0.02f, 1f);
                if (_missileRedMat.HasProperty("_EmissionColor"))
                {
                    _missileRedMat.EnableKeyword("_EMISSION");
                    _missileRedMat.SetColor("_EmissionColor", new Color(3f, 0.08f, 0.04f, 1f));
                }
                if (_missileRedMat.HasProperty("_Glossiness")) _missileRedMat.SetFloat("_Glossiness", 0f);
                Created.Add(_missileRedMat);
            }
            catch { }
            return _missileRedMat;
        }

        private static void ScanWhiteGlow()
        {
            var red = MissileRedMaterial();
            if (red == null) return;
            for (int i = GlowStates.Count - 1; i >= 0; i--)
                if (GlowStates[i] == null || GlowStates[i].R == null) GlowStates.RemoveAt(i);
            try
            {
                var om = Singleton<ObjectsManager>.Instance;
                if (om == null || om._listOfAllObjects == null) return;
                foreach (var o in om._listOfAllObjects)
                {
                    if (o == null || o.IsDestroyed || !IsMissileLike(o)) continue;
                    if (!GlowObjects.Add(o.GetInstanceID())) continue;
                    foreach (var r in o.GetComponentsInChildren<Renderer>(true))
                    {
                        if (!(r is MeshRenderer) && !(r is SkinnedMeshRenderer)) continue;
                        if (!GlowSeen.Add(r)) continue;
                        var st = new State { R = r, Mats = r.sharedMaterials };
                        GlowStates.Add(st);
                        try
                        {
                            int n = st.Mats != null && st.Mats.Length > 0 ? st.Mats.Length : 1;
                            var mats = new Material[n];
                            for (int k = 0; k < n; k++) mats[k] = red;
                            r.sharedMaterials = mats;
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }

        private static void RestoreWhiteGlow()
        {
            _whiteGlow = false;
            for (int i = 0; i < GlowStates.Count; i++)
            {
                var s = GlowStates[i];
                if (s != null && s.R != null && s.Mats != null)
                {
                    try { s.R.sharedMaterials = s.Mats; } catch { }
                }
            }
            GlowStates.Clear();
            GlowSeen.Clear();
            GlowObjects.Clear();
        }

        private static void Restore()
        {
            RestoreWhiteGlow();
            for (int i = 0; i < States.Count; i++)
            {
                var st = States[i];
                if (st == null || st.R == null) continue;
                try { st.R.sharedMaterials = st.Mats; } catch { }
            }
            States.Clear();
            Seen.Clear();
            for (int i = 0; i < SmokeStates.Count; i++)
            {
                var st = SmokeStates[i];
                if (st == null || st.R == null) continue;
                try { st.R.enabled = st.Enabled; } catch { }
            }
            SmokeStates.Clear();
            SmokeSeen.Clear();
            for (int i = 0; i < Created.Count; i++)
                if (Created[i] != null) { try { UnityEngine.Object.Destroy(Created[i]); } catch { } }
            Created.Clear();
            _fallback = null;
            _missileRedMat = null;
            _active = false;
        }
    }
}
