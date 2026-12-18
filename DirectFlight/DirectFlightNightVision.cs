using System;
using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// 第三人称独立夜视档（2026-12-06 用户）：DirectFlight 直升机/飞控（固定翼）第三人称按 N 切换 LLLTV。
    /// 与光学镜头的白光/热像/夜视互不影响；光学打开时让位给光学滤镜，关闭后自动恢复。
    /// </summary>
    internal static class DirectFlightNightVision
    {
        internal static bool On { get; private set; }

        private static FullscreenShaderToggleCycle _cycle;
        private static Material _mat;
        private static string _name;

        internal static void Toggle() { SetActive(!On); }

        internal static void SetActive(bool on)
        {
            if (on == On && (on ? _mat != null : _cycle == null)) return;
            On = on;
            if (!on)
            {
                Restore();
                DirectFlightDebug.Info("DirectFlight: 第三人称夜视 关");
                return;
            }
            Apply();
            DirectFlightDebug.Info("DirectFlight: 第三人称夜视 开（" + _name + "）");
        }

        internal static void Tick()
        {
            try
            {
                if (!DirectFlightState.IsActive)
                {
                    if (On) SetActive(false);
                    return;
                }
                if (!On) return;
                // 光学/MITL 视角/第一人称：让位给对应滤镜，不抢主相机
                if (DirectFlightFocus.OpticalActive || DirectFlightMissileView.ViewActive
                    || DirectFlightMoreCamera.IsFirstPerson()) return;
                Apply();
            }
            catch { }
        }

        private static void Apply()
        {
            try
            {
                if (_mat == null)
                {
                    string[] names = { "LLLTV", "LLLTV-BW", "ROS - WHOT" };
                    for (int i = 0; i < names.Length; i++)
                    {
                        Material m = LoadFilter(names[i]);
                        if (m != null) { _mat = m; _name = names[i]; break; }
                    }
                }
                if (_mat == null) return;
                Camera cam = DirectFlightHud.MainCam();
                if (cam == null) return;
                _cycle = cam.GetComponent<FullscreenShaderToggleCycle>();
                if (_cycle == null) _cycle = cam.gameObject.AddComponent<FullscreenShaderToggleCycle>();
                var mats = _cycle.fullscreenMaterials;
                if (mats == null || mats.Length != 1 || mats[0] != _mat)
                    _cycle.Configure(new[] { _mat }, new[] { _name }, 0, false, null);
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 第三人称夜视异常: " + e.Message); }
        }

        private static void Restore()
        {
            try
            {
                if (_cycle != null) _cycle.ClearOpticalConfiguration();
            }
            catch { }
            _cycle = null;
            _mat = null;
            _name = null;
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
    }
}
