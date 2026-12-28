using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace DirectGroundMod
{
    /// <summary>
    /// 热成像：优先用游戏主相机的 AmplifyColor LUT 做精确两色板；
    /// 找不到 AmplifyColor 时回退到原版 camera_overlays 滤镜。
    /// 同时把单位提亮、隐藏烟雾粒子。
    /// </summary>
    internal static class DirectGroundThermal
    {
        // Off=白光, WhiteHot=白热(FK-3000 同款 LUT), Green=夜视(LLLTV)
        internal enum Mode { Off, WhiteHot, Green }
        internal static Mode Current { get; private set; } = Mode.Off;
        // 第三人称 / 炮镜各自的热像档位，互不影响
        private static Mode _tpMode = Mode.Off;
        private static Mode _scopeMode = Mode.Off;

        // AmplifyColor（LUT 路径）
        private static Component _amp;
        private static FieldInfo _fLut, _fBlend, _fExposure, _fUseVolumes, _fUseDepthMask;
        private static object _oldLut, _oldBlend, _oldExposure, _oldUseVolumes, _oldUseDepthMask;
        private static bool _ampSaved, _ampActive;
        private static Texture2D _greenLut;

        // ---- 白热(WHOT)：照搬工坊 FK-3000 (3860309175) 的做法 ----
        // Harmony 拦截 AmplifyColorBase.OnRenderImage，渲染前临时把 LUT 换成自制白热 LUT，
        // 渲染后立即还原游戏原来的 LUT/混合参数（不破坏游戏的动态调色状态）。
        private static FieldInfo _fLut2, _fBlendTex, _fBlendTex2, _fMask;
        private static Harmony _whotHarmony;
        private static bool _whotHookInstalled;
        private static Texture2D _whotLut;
        private static bool _whotMainActive, _whotMainWasEnabled;
        private static Component _extraAmp;
        private static bool _whotExtraActive, _whotExtraWasEnabled;

        internal struct WhiteHotPalette
        {
            public bool saved;
            public Texture lut1, lut2, blend1, blend2, mask;
            public bool depthMask, volumes;
            public float blendAmount;
        }

        // 原版滤镜回退
        private static FullscreenShaderToggleCycle _cycle;
        private static Material _filterMat;
        private static string _filterName;
        // 导引头 FLIR-TV 滤镜（与地面热成像互斥，Current=Off 时也要持续维持）
        private static bool _tvActive;
        private static Material _tvMat;
        private static string _tvName = "FLIR - TV";

        private static Material _unitMat;
        private static float _nextScan;
        private static readonly List<Material> CreatedMats = new List<Material>();

        private sealed class RendererState
        {
            public Renderer R;
            public Material[] Mats;
            public bool Enabled;
        }
        private static readonly List<RendererState> UnitStates = new List<RendererState>();
        private static readonly List<RendererState> SmokeStates = new List<RendererState>();
        private static readonly HashSet<Renderer> UnitSeen = new HashSet<Renderer>();
        private static readonly HashSet<int> WeaponSeenObjects = new HashSet<int>();
        private static readonly HashSet<int> MissileGlowObjects = new HashSet<int>();

        /// <summary>N 键 / 面板按钮：当前视角按 白光 → 白热(WHOT) → 夜视(LLLTV) → 白光 循环。</summary>
        internal static void Cycle()
        {
            bool scope = DirectGroundState.ScopeOpen;
            Mode cur = scope ? _scopeMode : _tpMode;
            Mode next = cur == Mode.Off ? Mode.WhiteHot
                      : cur == Mode.WhiteHot ? Mode.Green
                      : Mode.Off;
            if (scope) _scopeMode = next;
            else _tpMode = next;
            ApplyMode(next);
        }

        internal static void Toggle()
        {
            Cycle();
        }

        /// <summary>炮镜开/关：切到该视角自己保存的档位（第三人称与炮镜互不影响）。</summary>
        internal static void OnScopeChanged(bool open)
        {
            Mode want = open ? _scopeMode : _tpMode;
            if (want == Current) return;
            ApplyMode(want);
        }

        /// <summary>原始应用入口（导引头视角保存/恢复也走这里），不改动两个视角的档位。</summary>
        internal static void SetMode(Mode mode)
        {
            ApplyMode(mode);
        }

        private static void ApplyMode(Mode mode)
        {
            RestoreScopeHighlight();
            RestoreAll();
            Current = mode;
            if (mode == Mode.Off) return;
            try
            {
                Camera cam = DirectGroundCamera.MainCam;
                if (cam == null) { DirectGroundDebug.Warn("热成像: 主相机为空"); return; }

                bool nightVision = mode == Mode.Green;
                if (mode == Mode.WhiteHot)
                {
                    // 白热(WHOT)：照搬 FK-3000，只做整屏亮度反相 LUT（不改单位材质、不隐藏粒子）
                    if (ApplyWhiteHot(cam))
                    {
                        DirectGroundDebug.Info("热成像开启: WhiteHot（FK-3000 白热 LUT）");
                        DirectGroundState.Message(DirectGroundUiText.T("msg_thermal") + " " +
                            DirectGroundUiText.T("thermal_whot", "白热"));
                        return;
                    }
                    DirectGroundDebug.Warn("热成像: 白热 LUT 不可用");
                    Current = Mode.Off;
                    RestoreAll();
                    return;
                }
                // 夜视(LLLTV) 只套滤镜，不把单位刷白/隐藏烟雾，保持真实夜视观感；LUT 只作后备
                bool filterOk = ApplyFallbackFilter(cam, mode);
                if (filterOk)
                {
                    DirectGroundDebug.Info((nightVision ? "夜视开启: " : "热成像开启: ") + mode + "（原版滤镜 " + _filterName + "）");
                }
                else if (ApplyAmplify(cam, mode))
                {
                    DirectGroundDebug.Info((nightVision ? "夜视开启: " : "热成像开启: ") + mode + "（自制 AmplifyColor LUT）");
                }
                else
                {
                    DirectGroundDebug.Warn("热成像: 原版滤镜与 LUT 都不可用");
                    Current = Mode.Off;
                    RestoreAll();
                    return;
                }
                DirectGroundState.Message(DirectGroundUiText.T("msg_nv", "夜视：") + " " +
                    DirectGroundUiText.T("thermal_green", "LLLTV"));
            }
            catch (Exception e)
            {
                DirectGroundDebug.Warn("热成像开启异常: " + e.Message);
                RestoreAll();
                Current = Mode.Off;
            }
        }

        internal static void Tick()
        {
            if (Current == Mode.Off)
            {
                // 导引头 FLIR-TV：没有热成像模式，但滤镜同样要防被游戏覆盖
                if (_tvActive && _tvMat != null && _cycle != null)
                {
                    try
                    {
                        var tm = _cycle.fullscreenMaterials;
                        if (tm == null || tm.Length != 1 || tm[0] != _tvMat)
                            _cycle.Configure(new[] { _tvMat }, new[] { _tvName }, 0, false, null);
                    }
                    catch (Exception e) { DirectGroundDebug.Warn("导引头 TV 滤镜维持异常: " + e.Message); }
                }
                return;
            }
            if (Current == Mode.WhiteHot)
            {
                // 白热 LUT 在 OnRenderImage 里逐帧临时替换；这里只保证 AmplifyColor 组件没被游戏关掉
                try
                {
                    if (_whotMainActive && _amp != null)
                    {
                        var bh = _amp as Behaviour;
                        if (bh != null && !bh.enabled) bh.enabled = true;
                    }
                }
                catch { }
                return;
            }
            try
            {
                if (_ampActive) ApplyAmplifyValues();
                else if (_filterMat != null && _cycle != null)
                {
                    var mats = _cycle.fullscreenMaterials;
                    if (mats == null || mats.Length != 1 || mats[0] != _filterMat)
                        _cycle.Configure(new[] { _filterMat }, new[] { _filterName }, 0, false, null);
                }
            }
            catch (Exception e) { DirectGroundDebug.Warn("热成像 Tick 异常: " + e.Message); }
        }

        internal static void Disable()
        {
            RestoreAll();
            try { SetExtraWhiteHot(null, false); } catch { }
            Current = Mode.Off;
            _tpMode = Mode.Off;
            _scopeMode = Mode.Off;
        }

        /// <summary>
        /// 导引头视角的非热像档：套原版 camera_overlays/FLIR - TV 光电滤镜（替代白光）。
        /// 不改变地面热成像状态，也不做单位染色/烟雾隐藏。
        /// </summary>
        internal static bool SetTvFilter()
        {
            RestoreScopeHighlight();
            RestoreAll();
            Current = Mode.Off;
            try
            {
                Camera cam = DirectGroundCamera.MainCam;
                if (cam == null) return false;
                _cycle = cam.GetComponent<FullscreenShaderToggleCycle>();
                if (_cycle == null) _cycle = cam.gameObject.AddComponent<FullscreenShaderToggleCycle>();
                Material m = LoadFilter("FLIR - TV");
                if (m == null) return false;
                _filterMat = m;
                _filterName = _tvName;
                _tvMat = m;
                _tvActive = true;
                _cycle.Configure(new[] { m }, new[] { _filterName }, 0, false, null);
                return true;
            }
            catch (Exception e)
            {
                DirectGroundDebug.Warn("导引头 TV 滤镜失败: " + e.Message);
                return false;
            }
        }

        /// <summary>相机 LateUpdate 之后再压一次，避免游戏天气/光学视图覆盖。</summary>
        internal static void ApplyLate()
        {
            if (Current == Mode.Off || !_ampActive) return;
            try
            {
                if (_fLut != null && _amp != null)
                    _fLut.SetValue(_amp, _greenLut);
                ApplyAmplifyValues();
            }
            catch { }
        }

        // ---------------- AmplifyColor LUT ----------------

        private static bool ApplyAmplify(Camera cam, Mode mode)
        {
            try
            {
                Type t = FindType("AmplifyColorEffect") ?? FindType("AmplifyColorBase");
                if (t == null) return false;
                if (_amp == null) _amp = cam.GetComponent(t);
                if (_amp == null) return false;
                if (_fLut == null) _fLut = FindField(t, "LutTexture");
                if (_fBlend == null) _fBlend = FindField(t, "BlendAmount");
                if (_fExposure == null) _fExposure = FindField(t, "Exposure");
                if (_fUseVolumes == null) _fUseVolumes = FindField(t, "UseVolumes");
                if (_fUseDepthMask == null) _fUseDepthMask = FindField(t, "UseDepthMask");
                if (_fLut == null || _fBlend == null) return false;

                if (!_ampSaved)
                {
                    _oldLut = _fLut.GetValue(_amp);
                    _oldBlend = _fBlend.GetValue(_amp);
                    if (_fExposure != null) _oldExposure = _fExposure.GetValue(_amp);
                    if (_fUseVolumes != null) _oldUseVolumes = _fUseVolumes.GetValue(_amp);
                    if (_fUseDepthMask != null) _oldUseDepthMask = _fUseDepthMask.GetValue(_amp);
                    _ampSaved = true;
                }
                if (_greenLut == null) _greenLut = BuildLut(true);
                _fLut.SetValue(_amp, _greenLut);
                ApplyAmplifyValues();
                _ampActive = true;
                return true;
            }
            catch (Exception e)
            {
                DirectGroundDebug.Warn("AmplifyColor LUT 应用失败: " + e.Message);
                return false;
            }
        }

        private static void ApplyAmplifyValues()
        {
            if (!_ampActive || _amp == null) return;
            try
            {
                if (_fBlend != null) _fBlend.SetValue(_amp, 1f);
                if (_fExposure != null) _fExposure.SetValue(_amp, 1f);
                if (_fUseVolumes != null) _fUseVolumes.SetValue(_amp, false);
                if (_fUseDepthMask != null) _fUseDepthMask.SetValue(_amp, false);
            }
            catch { }
        }

        // ---------------- 白热(WHOT) LUT：FK-3000 同款 ----------------

        /// <summary>安装 AmplifyColorBase.OnRenderImage 的渲染拦截（Prefix 换 LUT / Postfix 还原）。</summary>
        internal static void ApplyPatch(Harmony harmony)
        {
            _whotHarmony = harmony;
            TryInstallWhiteHotHook();
        }

        private static bool TryInstallWhiteHotHook()
        {
            if (_whotHookInstalled) return true;
            try
            {
                if (_whotHarmony == null) return false;
                Type t = FindType("AmplifyColorBase") ?? FindType("AmplifyColorEffect");
                if (t == null) return false;
                MethodInfo m = null;
                for (Type x = t; x != null && m == null; x = x.BaseType)
                    m = x.GetMethod("OnRenderImage",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                        null, new[] { typeof(RenderTexture), typeof(RenderTexture) }, null);
                if (m == null) return false;
                MethodInfo pre = typeof(DirectGroundThermal).GetMethod(nameof(WhiteHotPrefix),
                    BindingFlags.Static | BindingFlags.NonPublic);
                MethodInfo post = typeof(DirectGroundThermal).GetMethod(nameof(WhiteHotPostfix),
                    BindingFlags.Static | BindingFlags.NonPublic);
                if (pre == null || post == null) return false;
                _whotHarmony.Patch(m, prefix: new HarmonyMethod(pre), postfix: new HarmonyMethod(post));
                _whotHookInstalled = true;
                DirectGroundDebug.Info("[热像] 白热 LUT 拦截已安装: " + t.FullName + ".OnRenderImage");
                return true;
            }
            catch (Exception e)
            {
                DirectGroundDebug.Warn("[热像] 白热 LUT 拦截安装失败: " + e.Message);
                return false;
            }
        }

        private static bool EnsureAmplifyFields(Type t)
        {
            if (_fLut == null) _fLut = FindField(t, "LutTexture");
            if (_fLut2 == null) _fLut2 = FindField(t, "LutTexture2");
            if (_fBlend == null) _fBlend = FindField(t, "BlendAmount");
            if (_fBlendTex == null) _fBlendTex = FindField(t, "LutBlendTexture");
            if (_fBlendTex2 == null) _fBlendTex2 = FindField(t, "LutBlendTexture2");
            if (_fMask == null) _fMask = FindField(t, "MaskTexture");
            if (_fExposure == null) _fExposure = FindField(t, "Exposure");
            if (_fUseVolumes == null) _fUseVolumes = FindField(t, "UseVolumes");
            if (_fUseDepthMask == null) _fUseDepthMask = FindField(t, "UseDepthMask");
            return _fLut != null;
        }

        /// <summary>FK-3000 Controls.WhiteHot：亮度加权后反向映射（亮→暗、暗→白），夹在 9..246。</summary>
        private static byte WhiteHotValue(int r, int g, int b)
        {
            double lum = (0.25 * r + 0.6 * g + 0.15 * b) / 31.0;
            return (byte)Math.Max(9.0, Math.Min(246.0, 246.0 - 237.0 * lum));
        }

        /// <summary>1024×32 RGBA32 线性 3D LUT（32×32×32），布局与 AmplifyColor/Unity 3D LUT 一致。</summary>
        private static Texture2D BuildWhiteHotLut()
        {
            var tex = new Texture2D(1024, 32, TextureFormat.RGBA32, false, true);
            tex.name = "DG_WhiteHotLut";
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
            tex.anisoLevel = 0;
            var px = new Color32[1024 * 32];
            for (int i = 0; i < 32; i++)        // 蓝
                for (int j = 0; j < 32; j++)    // 绿
                    for (int k = 0; k < 32; k++) // 红
                    {
                        byte b = WhiteHotValue(k, j, i);
                        px[j * 1024 + i * 32 + k] = new Color32(b, b, b, 255);
                    }
            tex.SetPixels32(px);
            tex.Apply(false, true);
            return tex;
        }

        private static bool ApplyWhiteHot(Camera cam)
        {
            try
            {
                if (!TryInstallWhiteHotHook()) return false;
                Type t = FindType("AmplifyColorEffect") ?? FindType("AmplifyColorBase");
                if (t == null) { DirectGroundDebug.Warn("[热像] 未找到 AmplifyColorEffect 类型"); return false; }
                Component amp = cam.GetComponent(t);
                if (amp == null) { DirectGroundDebug.Warn("[热像] 主相机没有 AmplifyColorEffect"); return false; }
                if (!EnsureAmplifyFields(t)) { DirectGroundDebug.Warn("[热像] AmplifyColorEffect 字段不匹配"); return false; }
                if (_whotLut == null) _whotLut = BuildWhiteHotLut();
                var bh = amp as Behaviour;
                _whotMainWasEnabled = bh == null || bh.enabled;
                if (bh != null && !bh.enabled) bh.enabled = true;
                _amp = amp;
                _whotMainActive = true;
                return true;
            }
            catch (Exception e)
            {
                DirectGroundDebug.Warn("[热像] 白热 LUT 启用失败: " + e.Message);
                return false;
            }
        }

        /// <summary>雷达页炮镜窗口（独立相机）的白热档：给窗口相机挂 AmplifyColorEffect 并用同款 LUT。</summary>
        internal static bool SetExtraWhiteHot(Camera cam, bool on)
        {
            try
            {
                if (!on || cam == null)
                {
                    if (_extraAmp != null)
                    {
                        var ob = _extraAmp as Behaviour;
                        if (ob != null) { try { ob.enabled = _whotExtraWasEnabled; } catch { } }
                    }
                    _extraAmp = null;
                    _whotExtraActive = false;
                    _whotExtraWasEnabled = false;
                    return true;
                }
                if (!TryInstallWhiteHotHook()) return false;
                Type t = FindType("AmplifyColorEffect") ?? FindType("AmplifyColorBase");
                if (t == null) return false;
                Component amp = cam.GetComponent(t);
                if (amp == null) amp = cam.gameObject.AddComponent(t);
                if (amp == null || !EnsureAmplifyFields(t)) return false;
                // 新挂上的组件还没走过 Start/Update：主动调一次 CheckCamera 让它绑定 ownerCamera
                try
                {
                    MethodInfo cc = t.GetMethod("CheckCamera", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (cc != null) cc.Invoke(amp, null);
                }
                catch { }
                if (_whotLut == null) _whotLut = BuildWhiteHotLut();
                var b = amp as Behaviour;
                _whotExtraWasEnabled = b == null || b.enabled;
                if (b != null && !b.enabled) b.enabled = true;
                _extraAmp = amp;
                _whotExtraActive = true;
                return true;
            }
            catch (Exception e)
            {
                DirectGroundDebug.Warn("[热像] 炮镜窗口白热 LUT 失败: " + e.Message);
                return false;
            }
        }

        private static void WhiteHotPrefix(object __instance, out WhiteHotPalette __state)
        {
            __state = default(WhiteHotPalette);
            try
            {
                if (__instance == null || _whotLut == null || _fLut == null) return;
                bool target = (_whotMainActive && _amp != null && ReferenceEquals(__instance, _amp))
                           || (_whotExtraActive && _extraAmp != null && ReferenceEquals(__instance, _extraAmp));
                if (!target) return;
                var st = new WhiteHotPalette
                {
                    saved = true,
                    lut1 = _fLut.GetValue(__instance) as Texture,
                    lut2 = _fLut2 != null ? _fLut2.GetValue(__instance) as Texture : null,
                    blend1 = _fBlendTex != null ? _fBlendTex.GetValue(__instance) as Texture : null,
                    blend2 = _fBlendTex2 != null ? _fBlendTex2.GetValue(__instance) as Texture : null,
                    mask = _fMask != null ? _fMask.GetValue(__instance) as Texture : null,
                    depthMask = _fUseDepthMask != null && (bool)_fUseDepthMask.GetValue(__instance),
                    volumes = _fUseVolumes != null && (bool)_fUseVolumes.GetValue(__instance),
                    blendAmount = _fBlend != null ? Convert.ToSingle(_fBlend.GetValue(__instance)) : 0f
                };
                __state = st;
                _fLut.SetValue(__instance, _whotLut);
                if (_fLut2 != null) _fLut2.SetValue(__instance, _whotLut);
                if (_fBlendTex != null) _fBlendTex.SetValue(__instance, null);
                if (_fBlendTex2 != null) _fBlendTex2.SetValue(__instance, null);
                if (_fMask != null) _fMask.SetValue(__instance, null);
                if (_fBlend != null) _fBlend.SetValue(__instance, 0f);
                if (_fUseDepthMask != null) _fUseDepthMask.SetValue(__instance, false);
                if (_fUseVolumes != null) _fUseVolumes.SetValue(__instance, false);
            }
            catch { }
        }

        private static void WhiteHotPostfix(object __instance, WhiteHotPalette __state)
        {
            if (!__state.saved || __instance == null) return;
            try
            {
                if (_fLut != null) _fLut.SetValue(__instance, __state.lut1);
                if (_fLut2 != null) _fLut2.SetValue(__instance, __state.lut2);
                if (_fBlendTex != null) _fBlendTex.SetValue(__instance, __state.blend1);
                if (_fBlendTex2 != null) _fBlendTex2.SetValue(__instance, __state.blend2);
                if (_fMask != null) _fMask.SetValue(__instance, __state.mask);
                if (_fBlend != null) _fBlend.SetValue(__instance, __state.blendAmount);
                if (_fUseDepthMask != null) _fUseDepthMask.SetValue(__instance, __state.depthMask);
                if (_fUseVolumes != null) _fUseVolumes.SetValue(__instance, __state.volumes);
            }
            catch { }
        }

        private static Texture2D BuildLut(bool green)
        {
            var tex = new Texture2D(1024, 32, TextureFormat.RGBA32, false, false);
            tex.name = green ? "DG_ThermalGreenLut" : "DG_ThermalGrayLut";
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
            for (int b = 0; b < 32; b++)
                for (int g = 0; g < 32; g++)
                    for (int r = 0; r < 32; r++)
                    {
                        Color src = new Color(r / 31f, g / 31f, b / 31f, 1f);
                        // 1) 去色：只看亮度
                        float lum = 0.299f * src.r + 0.587f * src.g + 0.114f * src.b;
                        // 2) 降低亮度：gamma 压暗中间调，最高只到 ~0.5。
                        //    单位被渲染成纯白 L=1，会到这个上限；环境大多落在暗端。
                        float v = 0.012f + 0.45f * Mathf.Pow(lum, 1.7f);
                        Color c = green
                            ? new Color(v * 0.12f, v, v * 0.16f, 1f)
                            : new Color(v, v, v, 1f);
                        tex.SetPixel(b * 32 + r, g, c);
                    }
            tex.Apply(false, false);
            return tex;
        }

        private static Type FindType(string name)
        {
            try
            {
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    var t = a.GetType(name, false);
                    if (t != null) return t;
                }
            }
            catch { }
            return null;
        }

        private static FieldInfo FindField(Type t, string name)
        {
            for (Type x = t; x != null; x = x.BaseType)
            {
                var f = x.GetField(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.NonPublic);
                if (f != null) return f;
            }
            return null;
        }

        // ---------------- 原版滤镜回退 ----------------

        private static bool ApplyFallbackFilter(Camera cam, Mode mode)
        {
            try
            {
                _cycle = cam.GetComponent<FullscreenShaderToggleCycle>();
                if (_cycle == null) _cycle = cam.gameObject.AddComponent<FullscreenShaderToggleCycle>();
                // 夜视(LLLTV) 滤镜
                string[] names = { "LLLTV", "LLLTV-BW", "ROS - WHOT" };
                _filterMat = null; _filterName = null;
                foreach (string n in names)
                {
                    Material m = LoadFilter(n);
                    if (m != null) { _filterMat = m; _filterName = n; break; }
                }
                if (_filterMat == null) return false;
                _cycle.Configure(new[] { _filterMat }, new[] { _filterName }, 0, false, null);
                return true;
            }
            catch (Exception e) { DirectGroundDebug.Warn("滤镜回退失败: " + e.Message); return false; }
        }

        /// <summary>给雷达页炮镜窗口等独立相机加载原版 optical overlay 材质。</summary>
        internal static Material LoadOverlay(string name)
        {
            return LoadFilter(name);
        }

        private static Material LoadFilter(string name)
        {
            try
            {
                string res = "camera_overlays/" + name;
                Material m = Singleton<ResourceLoader>.Instance.getMaterialResource(res, true);
                if (m != null) return m;
                Shader sh = Resources.Load<Shader>(res);
                if (sh != null) return new Material(sh) { name = name };
            }
            catch { }
            return null;
        }

        // ---------------- 单位提亮 / 烟雾隐藏 ----------------

        private static void EnsureUnitMaterial()
        {
            if (_unitMat != null) return;
            Shader sh = Shader.Find("Unlit/Color");
            if (sh == null) sh = Shader.Find("Sprites/Default");
            if (sh == null) sh = Shader.Find("Standard");
            if (sh == null) { DirectGroundDebug.Warn("热成像: 找不到单位高亮 Shader"); return; }
            _unitMat = new Material(sh) { name = "DG_ThermalUnit" };
            try
            {
                _unitMat.color = Color.white;
                if (_unitMat.HasProperty("_Color")) _unitMat.SetColor("_Color", Color.white);
                if (_unitMat.HasProperty("_EmissionColor"))
                {
                    _unitMat.EnableKeyword("_EMISSION");
                    _unitMat.SetColor("_EmissionColor", Color.white * 3.5f);
                }
            }
            catch { }
        }

        /// <summary>
        /// 单位染色：热成像下单位统一纯白，和场景（黑热）拉开对比。
        /// （黑热滤镜下黑色单位会被映射成灰，看不清；用户要求单独调白。）
        /// </summary>
        private static void SetUnitTint(Mode mode, bool bhotFilter)
        {
            if (_unitMat == null) return;
            Color c = Color.white;
            try
            {
                _unitMat.color = c;
                if (_unitMat.HasProperty("_Color")) _unitMat.SetColor("_Color", c);
                if (_unitMat.HasProperty("_EmissionColor"))
                {
                    _unitMat.EnableKeyword("_EMISSION");
                    _unitMat.SetColor("_EmissionColor", c * 3.5f);
                }
            }
            catch { }
        }

        private static void Scan()
        {
            EnsureUnitMaterial();
            ScanUnits();
            ScanSmoke();
        }

        /// <summary>
        /// 单位“白色但保留细节”：用 Standard + 原贴图 + 适度自发光。
        /// 直接刷纯白 Unlit 会丢所有纹理/结构，这里保留贴图明暗细节，整体仍是亮白。
        /// </summary>
        private static Material MakeDetailMat(Material orig)
        {
            Texture tex = null;
            try { if (orig != null && orig.HasProperty("_MainTex")) tex = orig.mainTexture; } catch { }
            try
            {
                Shader sh = Shader.Find("Standard");
                if (sh != null)
                {
                    var m = new Material(sh) { name = "DG_ThermalDetail" };
                    m.color = Color.white;
                    if (tex != null) m.mainTexture = tex;
                    try
                    {
                        m.EnableKeyword("_EMISSION");
                        if (m.HasProperty("_EmissionMap") && tex != null) m.SetTexture("_EmissionMap", tex);
                        // 单位要“白且有细节”：贴图作为自发光，HDR 强度再提高（用户反馈仍不够白亮）
                        if (m.HasProperty("_EmissionColor")) m.SetColor("_EmissionColor", new Color(3.2f, 3.2f, 3.2f, 1f));
                        if (m.HasProperty("_Glossiness")) m.SetFloat("_Glossiness", 0f);
                        if (m.HasProperty("_Metallic")) m.SetFloat("_Metallic", 0f);
                    }
                    catch { }
                    CreatedMats.Add(m);
                    return m;
                }
            }
            catch { }
            try
            {
                Shader ush = Shader.Find("Unlit/Texture");
                if (ush != null)
                {
                    var m = new Material(ush) { name = "DG_ThermalDetail" };
                    if (tex != null) m.mainTexture = tex;
                    m.color = Color.white;
                    CreatedMats.Add(m);
                    return m;
                }
            }
            catch { }
            return _unitMat;
        }

        private static void ScanUnits()
        {
            if (_unitMat == null) return;
            try
            {
                var om = Singleton<ObjectsManager>.Instance;
                if (om == null) return;
                if (om._listOfAllUnits != null)
                    foreach (var u in om._listOfAllUnits)
                    {
                        if (u == null || u.transform == null) continue;
                        ScanObjectRenderers(u);
                    }
                // 导弹/炸弹/火箭弹等武器实体也按“热目标”高亮（原来只扫 _listOfAllUnits）
                if (om._listOfAllObjects != null)
                    foreach (var o in om._listOfAllObjects)
                    {
                        if (o == null || o.IsDestroyed) continue;
                        if (!(o is WeaponBase)) continue;
                        // 每 0.5s 扫描一次；已处理过的弹体不再重复遍历 Renderer 层级
                        if (!WeaponSeenObjects.Add(o.GetInstanceID())) continue;
                        ScanObjectRenderers(o);
                    }
            }
            catch (Exception e) { DirectGroundDebug.Warn("热成像单位扫描异常: " + e.Message); }
        }

        private static void ScanObjectRenderers(ObjectBase u)
        {
            if (_unitMat == null || u == null || u.transform == null) return;
            foreach (var r in u.GetComponentsInChildren<Renderer>(true))
            {
                if (!(r is MeshRenderer) && !(r is SkinnedMeshRenderer)) continue;
                if (UnitSeen.Contains(r)) continue;
                UnitSeen.Add(r);
                var st = new RendererState { R = r, Mats = r.sharedMaterials, Enabled = r.enabled };
                UnitStates.Add(st);
                try
                {
                    int n = st.Mats != null && st.Mats.Length > 0 ? st.Mats.Length : 1;
                    var mats = new Material[n];
                    for (int i = 0; i < n; i++)
                        mats[i] = MakeDetailMat(st.Mats != null && i < st.Mats.Length ? st.Mats[i] : null);
                    r.sharedMaterials = mats;
                }
                catch { }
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
                        // 热成像：只隐藏灰尘/烟雾类粒子，火光/爆炸/曳光保留
                        if (!ShouldHideParticle(go)) continue;
                        AddSmokeRenderer(go);
                    }
                }
                // 单位自带的 DustEffect（原版 LandUnitParams._dustEffectPS）也要隐藏
                try
                {
                    var om = Singleton<ObjectsManager>.Instance;
                    if (om != null && om._listOfAllUnits != null)
                    {
                        foreach (var u in om._listOfAllUnits)
                        {
                            var lu = u as LandUnit;
                            if (lu == null || lu.LandUnitParams == null) continue;
                            var ps = lu.LandUnitParams._dustEffectPS;
                            if (ps != null && ps.gameObject != null) AddSmokeRenderer(ps.gameObject);
                        }
                    }
                }
                catch { }
            }
            catch (Exception e) { DirectGroundDebug.Warn("热成像烟雾扫描异常: " + e.Message); }
        }

        /// <summary>热成像里要隐藏的“冷粒子”：灰尘/烟雾/水汽/尾迹；火光/爆炸/炮口焰/曳光保留。</summary>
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

        private static void AddSmokeRenderer(GameObject go)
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
                bool seen = false;
                foreach (var s in SmokeStates) if (ReferenceEquals(s.R, r)) { seen = true; break; }
                if (seen) continue;
                SmokeStates.Add(new RendererState { R = r, Enabled = r.enabled });
                try { r.enabled = false; } catch { }
            }
        }

        // ---------------- 白光炮镜：导弹红光高亮 ----------------

        private static bool _scopeMissileGlow;
        private static float _nextMissileGlowScan;
        private static Material _missileRedMat;
        private static readonly List<RendererState> MissileGlowStates = new List<RendererState>();
        private static readonly HashSet<Renderer> MissileGlowSeen = new HashSet<Renderer>();

        /// <summary>
        /// 白光炮镜中只把导弹渲染成红光（炸弹/火箭弹不套；热成像开启时不生效，由热成像统一白色高亮）。
        /// 每帧调用；开启/关闭仅做一次材质切换。
        /// </summary>
        internal static void TickScopeHighlight(bool want)
        {
            try
            {
                bool on = want && Current == Mode.Off;
                if (!on)
                {
                    if (_scopeMissileGlow) RestoreScopeHighlight();
                    return;
                }
                if (!_scopeMissileGlow)
                {
                    _scopeMissileGlow = true;
                    _nextMissileGlowScan = 0f;
                }
                if (Time.unscaledTime < _nextMissileGlowScan) return;
                _nextMissileGlowScan = Time.unscaledTime + 0.35f;
                ScanMissileGlow();
            }
            catch (Exception e) { DirectGroundDebug.Warn("炮镜导弹高亮异常: " + e.Message); }
        }

        private static bool IsMissileLike(ObjectBase o)
        {
            var wb = o as WeaponBase;
            if (wb == null || wb._ap == null) return false;
            // 只给导弹上红光；炸弹/火箭弹不再套（飞机投的炸弹会看起来带红色拖尾）
            return wb._ap._type == Ammunition.Type.Missile;
        }

        private static Material MissileRedMaterial()
        {
            if (_missileRedMat != null) return _missileRedMat;
            Shader sh = Shader.Find("Standard");
            if (sh == null) sh = Shader.Find("Unlit/Color");
            if (sh == null) return null;
            _missileRedMat = new Material(sh) { name = "DG_MissileRedGlow" };
            try
            {
                _missileRedMat.color = new Color(0.55f, 0.02f, 0.02f, 1f);
                if (_missileRedMat.HasProperty("_EmissionColor"))
                {
                    _missileRedMat.EnableKeyword("_EMISSION");
                    _missileRedMat.SetColor("_EmissionColor", new Color(3f, 0.08f, 0.04f, 1f));
                }
                if (_missileRedMat.HasProperty("_Glossiness")) _missileRedMat.SetFloat("_Glossiness", 0f);
            }
            catch { }
            return _missileRedMat;
        }

        private static void ScanMissileGlow()
        {
            var red = MissileRedMaterial();
            if (red == null) return;
            // 清理已销毁弹体的记录
            for (int i = MissileGlowStates.Count - 1; i >= 0; i--)
                if (MissileGlowStates[i].R == null) MissileGlowStates.RemoveAt(i);

            var om = Singleton<ObjectsManager>.Instance;
            if (om == null || om._listOfAllObjects == null) return;
            foreach (var o in om._listOfAllObjects)
            {
                if (o == null || o.IsDestroyed || !IsMissileLike(o)) continue;
                if (!MissileGlowObjects.Add(o.GetInstanceID())) continue;
                foreach (var r in o.GetComponentsInChildren<Renderer>(true))
                {
                    if (!(r is MeshRenderer) && !(r is SkinnedMeshRenderer)) continue;
                    if (!MissileGlowSeen.Add(r)) continue;
                    var st = new RendererState { R = r, Mats = r.sharedMaterials, Enabled = r.enabled };
                    MissileGlowStates.Add(st);
                    try
                    {
                        int n = st.Mats != null && st.Mats.Length > 0 ? st.Mats.Length : 1;
                        var mats = new Material[n];
                        for (int i = 0; i < n; i++) mats[i] = red;
                        r.sharedMaterials = mats;
                    }
                    catch { }
                }
            }
        }

        private static void RestoreScopeHighlight()
        {
            _scopeMissileGlow = false;
            for (int i = 0; i < MissileGlowStates.Count; i++)
            {
                var s = MissileGlowStates[i];
                if (s.R != null && s.Mats != null) { try { s.R.sharedMaterials = s.Mats; } catch { } }
            }
            MissileGlowStates.Clear();
            MissileGlowSeen.Clear();
            MissileGlowObjects.Clear();
        }

        private static void RestoreAll()
        {
            // 白热 LUT：如果当初是临时打开的 AmplifyColor 组件，离开时恢复关闭
            if (_whotMainActive)
            {
                try
                {
                    if (!_whotMainWasEnabled && _amp != null)
                    {
                        var bh = _amp as Behaviour;
                        if (bh != null) bh.enabled = false;
                    }
                }
                catch { }
            }
            _whotMainActive = false;
            _whotMainWasEnabled = false;

            RestoreScopeHighlight();
            foreach (var s in SmokeStates)
                if (s.R != null) { try { s.R.enabled = s.Enabled; } catch { } }
            SmokeStates.Clear();

            foreach (var s in UnitStates)
                if (s.R != null && s.Mats != null) { try { s.R.sharedMaterials = s.Mats; } catch { } }
            UnitStates.Clear();
            UnitSeen.Clear();
            WeaponSeenObjects.Clear();
            // 销毁热成像期间创建的单位材质
            for (int i = 0; i < CreatedMats.Count; i++)
                if (CreatedMats[i] != null) { try { UnityEngine.Object.Destroy(CreatedMats[i]); } catch { } }
            CreatedMats.Clear();

            // AmplifyColor 恢复
            if (_ampActive && _amp != null && _ampSaved)
            {
                try
                {
                    if (_fLut != null) _fLut.SetValue(_amp, _oldLut);
                    if (_fBlend != null) _fBlend.SetValue(_amp, _oldBlend);
                    if (_fExposure != null) _fExposure.SetValue(_amp, _oldExposure);
                    if (_fUseVolumes != null) _fUseVolumes.SetValue(_amp, _oldUseVolumes);
                    if (_fUseDepthMask != null) _fUseDepthMask.SetValue(_amp, _oldUseDepthMask);
                }
                catch { }
            }
            _ampActive = false;
            _amp = null;
            _ampSaved = false;

            try { if (_cycle != null) _cycle.ClearOpticalConfiguration(); } catch { }
            _cycle = null;
            _filterMat = null;
            _filterName = null;
            _tvActive = false;
            _tvMat = null;
        }
    }
}
