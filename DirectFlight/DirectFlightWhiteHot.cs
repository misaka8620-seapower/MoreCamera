using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// 白热(WHOT)热像：照搬工坊 FK-3000 (3860309175) 的做法——
    /// 用 Harmony 拦截主相机 AmplifyColorBase.OnRenderImage：渲染前临时把调色 LUT 换成自制的
    /// 1024×32 3D LUT（亮度加权后线性反相，夹在 9..246），渲染完立即还原游戏原来的
    /// LUT/混合参数，不破坏游戏的动态调色状态；效果组件原本关着时临时打开，关闭白热时恢复。
    /// </summary>
    internal static class DirectFlightWhiteHot
    {
        internal static bool Active { get; private set; }

        internal struct Palette
        {
            public bool saved;
            public Texture lut1, lut2, blend1, blend2, mask;
            public bool depthMask, volumes;
            public float blendAmount;
        }

        private static Harmony _harmony;
        private static bool _hookInstalled;
        private static Component _amp;
        private static bool _ampWasEnabled;
        private static Texture2D _lut;

        private static FieldInfo _fLut, _fLut2, _fBlend, _fBlendTex, _fBlendTex2, _fMask, _fUseVolumes, _fUseDepthMask;

        /// <summary>安装 AmplifyColorBase.OnRenderImage 的渲染拦截（Prefix 换 LUT / Postfix 还原）。</summary>
        internal static void ApplyPatch(Harmony harmony)
        {
            _harmony = harmony;
            TryInstallHook();
        }

        private static bool TryInstallHook()
        {
            if (_hookInstalled) return true;
            try
            {
                if (_harmony == null) return false;
                Type t = FindType("AmplifyColorBase") ?? FindType("AmplifyColorEffect");
                if (t == null) return false;
                MethodInfo m = null;
                for (Type x = t; x != null && m == null; x = x.BaseType)
                    m = x.GetMethod("OnRenderImage",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                        null, new[] { typeof(RenderTexture), typeof(RenderTexture) }, null);
                if (m == null) return false;
                MethodInfo pre = typeof(DirectFlightWhiteHot).GetMethod(nameof(Prefix),
                    BindingFlags.Static | BindingFlags.NonPublic);
                MethodInfo post = typeof(DirectFlightWhiteHot).GetMethod(nameof(Postfix),
                    BindingFlags.Static | BindingFlags.NonPublic);
                if (pre == null || post == null) return false;
                _harmony.Patch(m, prefix: new HarmonyMethod(pre), postfix: new HarmonyMethod(post));
                _hookInstalled = true;
                DirectFlightDebug.Info("DirectFlight: 白热 LUT 拦截已安装: " + t.FullName + ".OnRenderImage");
                return true;
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 白热 LUT 拦截安装失败: " + e.Message);
                return false;
            }
        }

        /// <summary>开启白热：找到主相机上的 AmplifyColorEffect，必要时临时启用它。</summary>
        internal static bool Enable(Camera cam)
        {
            try
            {
                if (Active) Disable();
                if (!TryInstallHook())
                {
                    DirectFlightDebug.Info("DirectFlight: 白热 LUT 拦截不可用");
                    return false;
                }
                Type t = FindType("AmplifyColorEffect") ?? FindType("AmplifyColorBase");
                if (t == null) { DirectFlightDebug.Info("DirectFlight: 未找到 AmplifyColorEffect 类型"); return false; }
                if (cam == null) { DirectFlightDebug.Info("DirectFlight: 白热启动时主相机为空"); return false; }
                Component amp = cam.GetComponent(t);
                if (amp == null) { DirectFlightDebug.Info("DirectFlight: 主相机没有 AmplifyColorEffect"); return false; }
                if (!EnsureFields(t)) { DirectFlightDebug.Info("DirectFlight: AmplifyColorEffect 字段不匹配"); return false; }
                if (_lut == null) _lut = BuildLut();
                var bh = amp as Behaviour;
                _ampWasEnabled = bh == null || bh.enabled;
                if (bh != null && !bh.enabled) bh.enabled = true;
                _amp = amp;
                Active = true;
                return true;
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 白热 LUT 启用失败: " + e.Message);
                return false;
            }
        }

        internal static void Disable()
        {
            if (Active)
            {
                try
                {
                    if (!_ampWasEnabled && _amp != null)
                    {
                        var bh = _amp as Behaviour;
                        if (bh != null) bh.enabled = false;
                    }
                }
                catch { }
            }
            Active = false;
            _ampWasEnabled = false;
            _amp = null;
        }

        /// <summary>每帧维持：保证 AmplifyColor 组件没被游戏关掉（LUT 替换本身在 OnRenderImage 里做）。</summary>
        internal static void Tick()
        {
            if (!Active) return;
            try
            {
                if (_amp != null)
                {
                    var bh = _amp as Behaviour;
                    if (bh != null && !bh.enabled) bh.enabled = true;
                }
            }
            catch { }
        }

        private static bool EnsureFields(Type t)
        {
            if (_fLut == null) _fLut = FindField(t, "LutTexture");
            if (_fLut2 == null) _fLut2 = FindField(t, "LutTexture2");
            if (_fBlend == null) _fBlend = FindField(t, "BlendAmount");
            if (_fBlendTex == null) _fBlendTex = FindField(t, "LutBlendTexture");
            if (_fBlendTex2 == null) _fBlendTex2 = FindField(t, "LutBlendTexture2");
            if (_fMask == null) _fMask = FindField(t, "MaskTexture");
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
        private static Texture2D BuildLut()
        {
            var tex = new Texture2D(1024, 32, TextureFormat.RGBA32, false, true);
            tex.name = "DF_WhiteHotLut";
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

        private static void Prefix(object __instance, out Palette __state)
        {
            __state = default(Palette);
            try
            {
                if (!Active || __instance == null || _amp == null || _lut == null || _fLut == null) return;
                if (!ReferenceEquals(__instance, _amp)) return;
                var st = new Palette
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
                _fLut.SetValue(__instance, _lut);
                if (_fLut2 != null) _fLut2.SetValue(__instance, _lut);
                if (_fBlendTex != null) _fBlendTex.SetValue(__instance, null);
                if (_fBlendTex2 != null) _fBlendTex2.SetValue(__instance, null);
                if (_fMask != null) _fMask.SetValue(__instance, null);
                if (_fBlend != null) _fBlend.SetValue(__instance, 0f);
                if (_fUseDepthMask != null) _fUseDepthMask.SetValue(__instance, false);
                if (_fUseVolumes != null) _fUseVolumes.SetValue(__instance, false);
            }
            catch { }
        }

        private static void Postfix(object __instance, Palette __state)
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
    }
}
