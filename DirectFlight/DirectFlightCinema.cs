using System;
using System.Reflection;
using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// 飞控第三人称游戏画面滤镜（2026-12-06 用户）：独立于光学/热像/夜视。
    /// 只做游戏调色 LUT（黑位 + 对比 S 曲线 + 饱和 + 轻微冷暗部/暖高光），
    /// 不加胶片颗粒/暗角；默认键 J。
    /// </summary>
    internal static class DirectFlightCinema
    {
        internal static bool On { get; private set; } = true;

        private static Component _amp;
        private static FieldInfo _fLut, _fBlend, _fExposure, _fUseVolumes, _fUseDepthMask;
        private static object _oldLut, _oldBlend, _oldExposure, _oldUseVolumes, _oldUseDepthMask;
        private static bool _saved, _applied;
        private static Texture2D _lut;

        internal static void Toggle() { SetActive(!On); }

        internal static void SetActive(bool on)
        {
            On = on;
            if (!on) Restore();
            Tick();
            DirectFlightDebug.Info("DirectFlight: 游戏画面滤镜 " + (on ? "开" : "关"));
        }

        internal static void Tick()
        {
            try
            {
                bool want = On && DirectFlightState.IsActive
                            && !DirectFlightFocus.OpticalActive
                            && !DirectFlightNightVision.On
                            && !DirectFlightMissileView.ViewActive
                            && !DirectFlightMoreCamera.IsFirstPerson();
                if (want && !_applied) Apply();
                else if (!want && _applied) Restore();
                if (_applied) { ApplyValues(); DirectFlightWater.Tick(); }
            }
            catch { }
        }

        private static void Apply()
        {
            try
            {
                Camera cam = DirectFlightHud.MainCam();
                if (cam == null) return;
                Type t = FindType("AmplifyColorEffect") ?? FindType("AmplifyColorBase");
                if (t == null) return;
                if (_amp == null) _amp = cam.GetComponent(t);
                if (_amp == null) return;
                if (_fLut == null) _fLut = FindField(t, "LutTexture");
                if (_fBlend == null) _fBlend = FindField(t, "BlendAmount");
                if (_fExposure == null) _fExposure = FindField(t, "Exposure");
                if (_fUseVolumes == null) _fUseVolumes = FindField(t, "UseVolumes");
                if (_fUseDepthMask == null) _fUseDepthMask = FindField(t, "UseDepthMask");
                if (_fLut == null || _fBlend == null) return;
                if (!_saved)
                {
                    _oldLut = _fLut.GetValue(_amp);
                    _oldBlend = _fBlend.GetValue(_amp);
                    if (_fExposure != null) _oldExposure = _fExposure.GetValue(_amp);
                    if (_fUseVolumes != null) _oldUseVolumes = _fUseVolumes.GetValue(_amp);
                    if (_fUseDepthMask != null) _oldUseDepthMask = _fUseDepthMask.GetValue(_amp);
                    _saved = true;
                }
                if (_lut == null) _lut = BuildLut();
                _fLut.SetValue(_amp, _lut);
                ApplyValues();
                _applied = true;
                DirectFlightWater.SetActive(true);
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 游戏滤镜 LUT 失败: " + e.Message); }
        }

        private static void ApplyValues()
        {
            if (!_applied || _amp == null) return;
            try
            {
                if (_fBlend != null) _fBlend.SetValue(_amp, 1f);
                if (_fExposure != null) _fExposure.SetValue(_amp, 1f);
                if (_fUseVolumes != null) _fUseVolumes.SetValue(_amp, false);
                if (_fUseDepthMask != null) _fUseDepthMask.SetValue(_amp, false);
            }
            catch { }
        }

        private static void Restore()
        {
            try
            {
                if (_applied && _amp != null && _saved)
                {
                    if (_fLut != null) _fLut.SetValue(_amp, _oldLut);
                    if (_fBlend != null) _fBlend.SetValue(_amp, _oldBlend);
                    if (_fExposure != null) _fExposure.SetValue(_amp, _oldExposure);
                    if (_fUseVolumes != null) _fUseVolumes.SetValue(_amp, _oldUseVolumes);
                    if (_fUseDepthMask != null) _fUseDepthMask.SetValue(_amp, _oldUseDepthMask);
                }
            }
            catch { }
            _applied = false;
            _amp = null;
            _saved = false;
            DirectFlightWater.SetActive(false);
        }

        private static Color Grade(Color c)
        {
            // 按 Photoshop 照片调色流程做：
            // 去雾 → 色阶 → RGB 曲线 → 阴影/高光 → 自然饱和度 → 可选颜色 → 色彩平衡/分离色调
            float r = c.r, g = c.g, b = c.b;

            // 1) 去雾（Camera Raw Dehaze 的全局近似）：去掉一层冷灰纱
            const float dehaze = 0.055f;
            r = Mathf.Clamp01((r - 0.52f * dehaze) / (1f - dehaze));
            g = Mathf.Clamp01((g - 0.58f * dehaze) / (1f - dehaze));
            b = Mathf.Clamp01((b - 0.65f * dehaze) / (1f - dehaze));

            // 2) 色阶：黑点 0.020 / 白点 0.970
            r = Mathf.Clamp01((r - 0.020f) / 0.950f);
            g = Mathf.Clamp01((g - 0.020f) / 0.950f);
            b = Mathf.Clamp01((b - 0.020f) / 0.950f);

            // 3) RGB 曲线：中间调对比 S 曲线
            r = Mathf.Lerp(r, r * r * (3f - 2f * r), 0.55f);
            g = Mathf.Lerp(g, g * g * (3f - 2f * g), 0.55f);
            b = Mathf.Lerp(b, b * b * (3f - 2f * b), 0.55f);

            float lum = 0.2126f * r + 0.7152f * g + 0.0722f * b;
            float shadowMask = Mathf.Clamp01(1f - lum * 2.6f);
            float highMask = Mathf.Clamp01((lum - 0.62f) * 2.6f);

            // 4) 阴影/高光：暗部压一点，高光回收一点
            r *= 1f - 0.035f * shadowMask;
            g *= 1f - 0.030f * shadowMask;
            b *= 1f - 0.025f * shadowMask;
            r = r * (1f - 0.020f * highMask) + 0.006f * highMask;
            g = g * (1f - 0.015f * highMask) + 0.004f * highMask;
            b = b * (1f - 0.025f * highMask) + 0.002f * highMask;

            // 5) 自然饱和度（Vibrance）：只推已经有颜色的区域；白/灰机体保持中性
            Color.RGBToHSV(new Color(Mathf.Clamp01(r), Mathf.Clamp01(g), Mathf.Clamp01(b), 1f),
                out float h, out float s, out float v);
            if (s > 0.12f)
                s = Mathf.Clamp01(s * (1f + 0.26f * (1f - s)));

            // 6) 可选颜色：只对饱和色（海/天/林地/云）生效，避免白机体被染蓝
            if (s > 0.14f)
            {
                if (h > 0.48f && h < 0.72f)
                {
                    s = Mathf.Clamp01(s * 1.05f);
                    v *= 0.965f;
                }
                else if (h >= 0.20f && h <= 0.45f)
                {
                    s = Mathf.Clamp01(s * 1.04f);
                    v *= 0.960f;
                }
                else if (h >= 0.04f && h < 0.20f)
                {
                    s = Mathf.Clamp01(s * 1.08f);
                    v = Mathf.Clamp01(v * 1.015f);
                }
            }

            Color o = Color.HSVToRGB(h, s, Mathf.Clamp01(v));
            r = o.r; g = o.g; b = o.b;

            // 7) 色彩平衡 / 分离色调：只给有颜色的区域，灰白机体不偏蓝
            float colorMask = Mathf.Clamp01((s - 0.06f) * 5f);
            r += (highMask * 0.020f - shadowMask * 0.006f) * colorMask;
            g += (highMask * 0.005f + shadowMask * 0.005f) * colorMask;
            b += (shadowMask * 0.014f - highMask * 0.010f) * colorMask;

            // 8) 轻微暖色照片滤镜（同样只作用于有色区域）
            r = Mathf.Clamp01(r * (1f + 0.010f * colorMask));
            b = Mathf.Clamp01(b * (1f - 0.010f * colorMask));
            return new Color(Mathf.Clamp01(r), Mathf.Clamp01(g), Mathf.Clamp01(b), 1f);
        }

        private static Texture2D BuildLut()
        {
            var tex = new Texture2D(1024, 32, TextureFormat.RGBA32, false, false);
            tex.name = "DF_CinemaLut";
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = UnityEngine.FilterMode.Bilinear;
            for (int b = 0; b < 32; b++)
                for (int g = 0; g < 32; g++)
                    for (int r = 0; r < 32; r++)
                    {
                        Color c = new Color(r / 31f, g / 31f, b / 31f, 1f);
                        tex.SetPixel(b * 32 + r, g, Grade(c));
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
    }
}
