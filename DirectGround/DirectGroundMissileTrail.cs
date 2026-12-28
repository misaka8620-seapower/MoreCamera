using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SeaPower;
using UnityEngine;
using UnityEngine.Rendering;

namespace DirectGroundMod
{
    /// <summary>
    /// 本车发射的导弹曳光拖尾（世界空间 TrailRenderer）。
    /// 颜色随当前观察滤镜自动切换：
    ///   白光 = 红色发光；白热 = 白色；夜视 LLLTV = 绿色。
    /// 雷达页时跟随炮镜窗口自己的滤镜档位。
    /// </summary>
    internal static class DirectGroundMissileTrail
    {
        private sealed class Entry
        {
            public GameObject Go;
            public TrailRenderer Trail;
            public float LastSeen;
            public float DestroyAt;
        }

        private sealed class CiwsEntry
        {
            public GameObject Go;
            public TrailRenderer Trail;
            public int Uid;
            public float ExpireAt;    // 拖尾在弹丸上的最长存在时间（3s）
            public float DestroyAt;
        }

        private static readonly Dictionary<Missile, Entry> Entries = new Dictionary<Missile, Entry>();
        private static readonly List<Missile> Scratch = new List<Missile>();
        private static readonly Dictionary<int, CiwsEntry> CiwsEntries = new Dictionary<int, CiwsEntry>();
        private static readonly HashSet<int> CiwsSeen = new HashSet<int>();
        private static Material _mat;
        private static bool _matFailed;
        private static int _lastMode = -1;
        private static float _nextWarn;
        private static FieldInfo _ciwsTracersField;

        private const float TrailTime = 0.12f; // 0.08 × 1.5（拖尾放大 0.5 倍）
        private const float CiwsTrailTime = 0.04f; // = 导弹拖尾的一半

        /// <summary>每帧调用（驾驶中）。</summary>
        internal static void Tick()
        {
            if (!DirectGroundState.IsActive)
            {
                Clear();
                return;
            }
            try
            {
                DirectGroundMissiles.CollectHostMissiles(Scratch);
                int mode = CurrentMode();
                if (mode != _lastMode)
                {
                    _lastMode = mode;
                    ApplyMode(mode);
                }

                float now = Time.unscaledTime;
                for (int i = 0; i < Scratch.Count; i++)
                {
                    var ms = Scratch[i];
                    if (ms == null || ms.IsDestroyed || ms.transform == null) continue;
                    Entry e;
                    if (!Entries.TryGetValue(ms, out e) || e.Go == null)
                    {
                        e = Create(ms, mode);
                        if (e == null) continue;
                        Entries[ms] = e;
                    }
                    e.LastSeen = now;
                    e.DestroyAt = 0f;
                    e.Go.transform.position = ms.transform.position;
                    if (e.Trail != null) e.Trail.emitting = true;
                }

                // 导弹销毁/离开列表：停发拖尾，等它自然淡出后销毁
                List<Missile> dead = null;
                foreach (var kv in Entries)
                {
                    var ms = kv.Key;
                    var e = kv.Value;
                    if (e.Go == null)
                    {
                        if (dead == null) dead = new List<Missile>();
                        dead.Add(ms);
                        continue;
                    }
                    bool alive = ms != null && !ms.IsDestroyed && now - e.LastSeen < 0.15f;
                    if (alive) continue;
                    if (e.DestroyAt <= 0f)
                    {
                        e.DestroyAt = now + TrailTime + 0.3f;
                        if (e.Trail != null) e.Trail.emitting = false;
                    }
                    else if (now >= e.DestroyAt)
                    {
                        UnityEngine.Object.Destroy(e.Go);
                        if (dead == null) dead = new List<Missile>();
                        dead.Add(ms);
                    }
                }
                if (dead != null)
                    foreach (var k in dead) Entries.Remove(k);

                TickCiws();
            }
            catch (Exception e)
            {
                if (Time.unscaledTime >= _nextWarn)
                {
                    _nextWarn = Time.unscaledTime + 5f;
                    DirectGroundDebug.Warn("导弹拖尾异常: " + e.Message);
                }
            }
        }

        internal static void Clear()
        {
            foreach (var kv in Entries)
                if (kv.Value != null && kv.Value.Go != null)
                    UnityEngine.Object.Destroy(kv.Value.Go);
            Entries.Clear();
            foreach (var kv in CiwsEntries)
                if (kv.Value != null && kv.Value.Go != null)
                    UnityEngine.Object.Destroy(kv.Value.Go);
            CiwsEntries.Clear();
            _lastMode = -1;
        }

        // ---------------- CIWS 判定球拖尾 ----------------

        /// <summary>
        /// 给本车 CIWS 曳光加小拖尾（尺寸/时长 = 导弹拖尾的一半），不依赖判定球是否存在。
        /// 每帧从 CIWS._tracerPositions 取曳光位置；同一发曳光最多跟 3s。
        /// </summary>
        private static void TickCiws()
        {
            float now = Time.unscaledTime;
            CiwsSeen.Clear();
            int mode = CurrentMode();
            var host = DirectGroundState.Host;
            if (host != null && host._obp != null && host._obp._weaponSystems != null)
            {
                if (_ciwsTracersField == null)
                    _ciwsTracersField = AccessTools.Field(typeof(CIWS), "_tracerPositions");
                if (_ciwsTracersField != null)
                {
                    foreach (var ws in host._obp._weaponSystems)
                    {
                        var sys = ws as WeaponSystemCIWS;
                        if (sys == null || sys._ciws == null) continue;
                        System.Collections.IList list = null;
                        try { list = _ciwsTracersField.GetValue(sys._ciws) as System.Collections.IList; } catch { }
                        if (list == null) continue;
                        for (int i = 0; i < list.Count; i++)
                        {
                            CIWS.Tracer tr;
                            try { tr = (CIWS.Tracer)list[i]; } catch { continue; }
                            CiwsSeen.Add(tr._uid);
                            CiwsEntry e;
                            if (!CiwsEntries.TryGetValue(tr._uid, out e) || e.Go == null)
                            {
                                e = CreateCiwsTrail(tr._uid, tr._pos, mode, now);
                                if (e == null) continue;
                                CiwsEntries[tr._uid] = e;
                            }
                            if (now >= e.ExpireAt) continue; // 已跟满 3s，等清理
                            e.Go.transform.position = tr._pos;
                            if (e.DestroyAt > 0f)
                            {
                                e.DestroyAt = 0f;
                                if (e.Trail != null) e.Trail.emitting = true;
                            }
                        }
                    }
                }
            }

            List<int> dead = null;
            foreach (var kv in CiwsEntries)
            {
                var e = kv.Value;
                if (e.Go == null)
                {
                    if (dead == null) dead = new List<int>();
                    dead.Add(kv.Key);
                    continue;
                }
                bool alive = CiwsSeen.Contains(kv.Key) && now < e.ExpireAt;
                if (alive) continue;
                if (e.DestroyAt <= 0f)
                {
                    // 曳光没了或跟满 3s：停发，等尾迹消失后销毁
                    e.DestroyAt = now + CiwsTrailTime + 0.05f;
                    if (e.Trail != null) e.Trail.emitting = false;
                }
                else if (now >= e.DestroyAt)
                {
                    UnityEngine.Object.Destroy(e.Go);
                    if (dead == null) dead = new List<int>();
                    dead.Add(kv.Key);
                }
            }
            if (dead != null)
                foreach (var uid in dead) CiwsEntries.Remove(uid);
        }

        private static CiwsEntry CreateCiwsTrail(int uid, Vector3 pos, int mode, float now)
        {
            var mat = TrailMaterial();
            if (mat == null) return null;
            var go = new GameObject("DG_CiwsTracerTrail");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.transform.position = pos;
            var tr = go.AddComponent<TrailRenderer>();
            // 先套导弹拖尾的一半：0.08s→0.04s、宽 0.0016/0.00035→0.0008/0.000175
            tr.time = CiwsTrailTime;
            tr.minVertexDistance = 0.0025f;
            tr.startWidth = 0.0008f;
            tr.endWidth = 0.000175f;
            tr.numCapVertices = 2;
            tr.numCornerVertices = 2;
            tr.alignment = LineAlignment.View;
            tr.textureMode = LineTextureMode.Stretch;
            tr.shadowCastingMode = ShadowCastingMode.Off;
            tr.receiveShadows = false;
            tr.generateLightingData = false;
            tr.sharedMaterial = mat;
            tr.colorGradient = GradientFor(mode);
            tr.emitting = true;
            return new CiwsEntry { Go = go, Trail = tr, Uid = uid, ExpireAt = now + 3f };
        }

        /// <summary>0=白光(红) 1=白热(白) 2=夜视(绿)。</summary>
        private static int CurrentMode()
        {
            if (DirectGroundState.RadarViewOpen)
            {
                int fm = DirectGroundScopeWindow.FilterMode;
                return fm == 2 ? 2 : fm == 0 ? 0 : 1;
            }
            var m = DirectGroundThermal.Current;
            return m == DirectGroundThermal.Mode.WhiteHot ? 1
                 : m == DirectGroundThermal.Mode.Green ? 2 : 0;
        }

        private static Entry Create(Missile ms, int mode)
        {
            var mat = TrailMaterial();
            if (mat == null) return null;
            var go = new GameObject("DG_MissileTrail");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.transform.position = ms.transform.position;
            var tr = go.AddComponent<TrailRenderer>();
            tr.time = TrailTime;
            tr.minVertexDistance = 0.0075f; // 0.005 × 1.5
            tr.startWidth = 0.0024f;  // 0.0016 × 1.5（世界单位约 0.16 m）
            tr.endWidth = 0.000525f;  // 0.00035 × 1.5
            tr.numCapVertices = 2;
            tr.numCornerVertices = 2;
            tr.alignment = LineAlignment.View;
            tr.textureMode = LineTextureMode.Stretch;
            tr.shadowCastingMode = ShadowCastingMode.Off;
            tr.receiveShadows = false;
            tr.generateLightingData = false;
            tr.sharedMaterial = mat;
            tr.colorGradient = GradientFor(mode);
            tr.emitting = true;
            return new Entry { Go = go, Trail = tr, LastSeen = Time.unscaledTime };
        }

        private static Material TrailMaterial()
        {
            if (_mat != null) return _mat;
            if (_matFailed) return null;
            Shader sh = Shader.Find("Particles/Additive");
            if (sh == null) sh = Shader.Find("Legacy Shaders/Particles/Additive");
            if (sh == null) sh = Shader.Find("Sprites/Default");
            if (sh == null) sh = Shader.Find("Unlit/Color");
            if (sh == null)
            {
                _matFailed = true;
                DirectGroundDebug.Warn("导弹拖尾: 找不到可用 Shader");
                return null;
            }
            _mat = new Material(sh) { name = "DG_MissileTrailMat" };
            try
            {
                if (_mat.HasProperty("_TintColor")) _mat.SetColor("_TintColor", Color.white);
                if (_mat.HasProperty("_Color")) _mat.SetColor("_Color", Color.white);
                if (_mat.HasProperty("_MainTex")) _mat.SetTexture("_MainTex", Texture2D.whiteTexture);
            }
            catch { }
            return _mat;
        }

        private static Gradient GradientFor(int mode)
        {
            Color c = mode == 1 ? new Color(1f, 1f, 1f, 1f)
                    : mode == 2 ? new Color(0.35f, 1f, 0.4f, 1f)
                    : new Color(1f, 0.13f, 0.06f, 1f);
            var g = new Gradient();
            g.SetKeys(
                new[]
                {
                    new GradientColorKey(c, 0f),
                    new GradientColorKey(c, 0.55f),
                    new GradientColorKey(c, 1f)
                },
                new[]
                {
                    new GradientAlphaKey(1f, 0f),
                    new GradientAlphaKey(0.85f, 0.25f),
                    new GradientAlphaKey(0f, 1f)
                });
            return g;
        }

        private static void ApplyMode(int mode)
        {
            var g = GradientFor(mode);
            foreach (var kv in Entries)
                if (kv.Value != null && kv.Value.Trail != null)
                    kv.Value.Trail.colorGradient = g;
            foreach (var kv in CiwsEntries)
                if (kv.Value != null && kv.Value.Trail != null)
                    kv.Value.Trail.colorGradient = g;
        }
    }
}
