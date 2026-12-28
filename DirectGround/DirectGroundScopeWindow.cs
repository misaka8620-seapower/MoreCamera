using System;
using System.Collections.Generic;
using SeaPower;
using UnityEngine;

namespace DirectGroundMod
{
    /// <summary>
    /// 雷达页右栏下半的“炮镜窗口”：
    /// 一台独立离屏相机从炮口沿 AIM 出图到 RenderTexture，由 DirectGroundHud 用 IMGUI 绘制。
    /// 不改主相机设置，也不启用相机自动渲染（每帧手动 Render 一次，保证画面与当前帧同步）。
    /// </summary>
    internal static class DirectGroundScopeWindow
    {
        private const int HideLayer = 28;

        private static GameObject _go;
        private static Camera _cam;
        private static RenderTexture _rt;
        private static int _rtW, _rtH;
        private static bool _open;
        private static readonly Dictionary<GameObject, int> SavedLayers = new Dictionary<GameObject, int>();
        private static int _oldMask = -1;
        private static float _nextWarn;

        // 雷达页炮镜窗口自己的倍率与滤镜（与第三人称/炮镜热像互不影响）
        private static float _zoom = 4f, _zoomTarget = 4f;
        private static bool _zoomInit;
        private static int _filterMode; // 0=白光 1=白热(WHOT, FK-3000 LUT) 2=夜视(LLLTV)
        private static FullscreenShaderToggleCycle _filter;
        private static Material _filterMat;
        private static string _filterName;
        private static bool _filterOwned; // _filterMat 是克隆材质时需要手动销毁
        private static Rect _viewRect;

        internal static bool IsOpen { get { return _open; } }
        internal static Texture Texture { get { return _rt; } }
        /// <summary>窗口滤镜档位：0=白光 1=白热 2=夜视（导弹拖尾配色用）。</summary>
        internal static int FilterMode { get { return _filterMode; } }

        /// <summary>HUD 每帧设置窗口画面区域（屏幕坐标），供右键命中判断。</summary>
        internal static void SetViewRect(Rect r) { _viewRect = r; }

        internal static bool MouseOverWindow
        {
            get
            {
                if (_viewRect.width <= 0f) return false;
                Vector2 m = new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y);
                return _viewRect.Contains(m);
            }
        }

        /// <summary>右键：炮镜窗口倍率 min ⇄ max。</summary>
        internal static void ToggleZoom()
        {
            EnsureZoomInit();
            var cfg = DirectGroundConfig.Loaded;
            float max = Mathf.Max(cfg.ScopeZoomMin + 0.01f, DirectGroundCamera.MaxZoom());
            float mid = (cfg.ScopeZoomMin + max) * 0.5f;
            _zoomTarget = _zoomTarget > mid ? cfg.ScopeZoomMin : max;
        }

        /// <summary>N：炮镜窗口滤镜 白光 → 白热(WHOT) → 夜视(LLLTV) → 白光。</summary>
        internal static void CycleFilter()
        {
            _filterMode = (_filterMode + 1) % 3;
            ApplyFilter();
        }

        private static void EnsureZoomInit()
        {
            if (_zoomInit) return;
            var cfg = DirectGroundConfig.Loaded;
            float max = Mathf.Max(cfg.ScopeZoomMin + 0.01f, DirectGroundCamera.MaxZoom());
            _zoom = _zoomTarget = Mathf.Clamp(DirectGroundState.ScopeZoom, cfg.ScopeZoomMin, max);
            _zoomInit = true;
        }

        private static void ApplyFilter()
        {
            if (_cam == null) return;
            try
            {
                if (_filter == null)
                {
                    _filter = _cam.GetComponent<FullscreenShaderToggleCycle>();
                    if (_filter == null) _filter = _cam.gameObject.AddComponent<FullscreenShaderToggleCycle>();
                }
                // 清掉上一份配置，并销毁上一份克隆材质
                try { _filter.ClearOpticalConfiguration(); } catch { }
                if (_filterOwned && _filterMat != null)
                {
                    try { UnityEngine.Object.Destroy(_filterMat); } catch { }
                }
                _filterOwned = false; _filterMat = null; _filterName = null;
                // 白热档不在窗口相机上用 overlay 材质，而是挂 AmplifyColorEffect + 白热 LUT
                DirectGroundThermal.SetExtraWhiteHot(null, false);
                if (_filterMode == 0) return;
                if (_filterMode == 1)
                {
                    if (!DirectGroundThermal.SetExtraWhiteHot(_cam, true))
                    {
                        DirectGroundDebug.Warn("炮镜窗口白热 LUT 不可用");
                        _filterMode = 0;
                    }
                    return;
                }
                string[] names = { "LLLTV", "LLLTV-BW", "ROS - WHOT" };
                Material m = null;
                foreach (var n in names)
                {
                    m = DirectGroundThermal.LoadOverlay(n);
                    if (m != null) { _filterName = n; break; }
                }
                if (m == null) { _filterMode = 0; return; }
                _filterMat = m;
                _filter.Configure(new[] { _filterMat }, new[] { _filterName }, 0, false, null);
            }
            catch (Exception e) { DirectGroundDebug.Warn("炮镜窗口滤镜异常: " + e.Message); }
        }

        /// <summary>雷达页每帧调用：建立/更新相机并渲染一帧到 RT。</summary>
        internal static void Tick()
        {
            if (!DirectGroundState.IsActive || !DirectGroundState.RadarViewOpen)
            {
                Close();
                return;
            }
            var host = DirectGroundState.Host;
            if (host == null)
            {
                Close();
                return;
            }
            if (!Ensure()) return;
            if (!_open)
            {
                _open = true;
                HideVehicle(true);
            }
            EnsureZoomInit();
            _zoom = Mathf.Lerp(_zoom, _zoomTarget, 1f - Mathf.Exp(-Time.unscaledDeltaTime * 12f));
            UpdateCamera(host);
            if (_rt == null) return; // 等 OnGUI 建好 RT（第一帧）
            RenderTexture prev = RenderTexture.active;
            try
            {
                _cam.Render();
            }
            catch (Exception e)
            {
                if (Time.unscaledTime >= _nextWarn)
                {
                    _nextWarn = Time.unscaledTime + 5f;
                    DirectGroundDebug.Warn("炮镜窗口渲染异常: " + e.Message);
                }
            }
            finally
            {
                RenderTexture.active = prev;
            }
        }

        internal static void Close()
        {
            if (!_open && _go == null && _rt == null) return;
            try { DirectGroundThermal.SetExtraWhiteHot(null, false); } catch { }
            HideVehicle(false);
            if (_cam != null)
            {
                try { _cam.targetTexture = null; } catch { }
                try { _cam.enabled = false; } catch { }
            }
            if (_rt != null)
            {
                try { _rt.Release(); UnityEngine.Object.Destroy(_rt); } catch { }
                _rt = null;
            }
            if (_go != null)
            {
                try { UnityEngine.Object.Destroy(_go); } catch { }
            }
            if (_filterOwned && _filterMat != null)
            {
                try { UnityEngine.Object.Destroy(_filterMat); } catch { }
            }
            _filterOwned = false;
            _go = null; _cam = null;
            _filter = null; _filterMat = null; _filterName = null;
            _rtW = _rtH = 0;
            _open = false;
        }

        /// <summary>由 HUD 在知道窗口像素尺寸后调用：按尺寸重建 RT 并设置相机宽高比。</summary>
        internal static void EnsureTarget(int w, int h)
        {
            if (_cam == null) return;
            w = Mathf.Clamp(w, 64, 1280);
            h = Mathf.Clamp(h, 64, 1024);
            if (_rt != null && w == _rtW && h == _rtH) return;
            try
            {
                if (_rt != null)
                {
                    _cam.targetTexture = null;
                    _rt.Release();
                    UnityEngine.Object.Destroy(_rt);
                    _rt = null;
                }
                _rt = new RenderTexture(w, h, 24, RenderTextureFormat.ARGB32);
                _rt.name = "DirectGroundScopeWindowRT";
                _rt.Create();
                _cam.targetTexture = _rt;
                _cam.aspect = (float)w / h;
                _rtW = w; _rtH = h;
            }
            catch (Exception e)
            {
                DirectGroundDebug.Warn("炮镜窗口 RT 创建失败: " + e.Message);
                _rt = null;
            }
        }

        private static bool Ensure()
        {
            if (_cam != null && _go != null) return true;
            Camera main = DirectGroundCamera.MainCam;
            if (main == null) return false;
            try
            {
                _go = new GameObject("DirectGroundScopeWindowCam");
                UnityEngine.Object.DontDestroyOnLoad(_go);
                _cam = _go.AddComponent<Camera>();
                _cam.enabled = false; // 手动 Render，避免往屏幕出图
                _cam.orthographic = false;
                _cam.clearFlags = main.clearFlags;
                _cam.backgroundColor = main.backgroundColor;
                _cam.cullingMask = main.cullingMask;
                _cam.nearClipPlane = Mathf.Max(0.01f, main.nearClipPlane);
                _cam.farClipPlane = main.farClipPlane;
                _cam.depth = -10f;
                _cam.allowHDR = false;
                _cam.allowMSAA = false;
                _cam.allowDynamicResolution = false;
                _cam.stereoTargetEye = StereoTargetEyeMask.None;
                if (_filterMode != 0) ApplyFilter();
                return true;
            }
            catch (Exception e)
            {
                DirectGroundDebug.Warn("炮镜窗口相机创建失败: " + e.Message);
                _cam = null;
                if (_go != null) { try { UnityEngine.Object.Destroy(_go); } catch { } }
                _go = null;
                return false;
            }
        }

        private static void UpdateCamera(LandUnit host)
        {
            Vector3 pos;
            var main = DirectGroundWeapons.Main;
            if (main != null) pos = DirectGroundWeapons.SightPositionOf(main);
            else pos = host.transform.position + Vector3.up * (1.6f * DirectGroundState.MetersToUnit);

            Vector3 dir = DirectGroundAim.AimDir;
            if (dir.sqrMagnitude < 1e-8f) dir = host.transform.forward;
            dir.Normalize();

            _cam.transform.SetPositionAndRotation(pos, Quaternion.LookRotation(dir, Vector3.up));
            float zoom = Mathf.Max(1f, _zoom);
            float half = DirectGroundConfig.Loaded.CameraFov * 0.5f * Mathf.Deg2Rad;
            _cam.fieldOfView = 2f * Mathf.Atan(Mathf.Tan(half) / zoom) * Mathf.Rad2Deg;
            // 有 RT 时宽高比以 RT 为准（EnsureTarget 已设置）
        }

        /// <summary>炮镜窗口内隐藏本车模型（避免挡住视线）；只影响本相机，不动主相机。</summary>
        private static void HideVehicle(bool hide)
        {
            if (hide)
            {
                var host = DirectGroundState.Host;
                if (host == null || _cam == null) return;
                SavedLayers.Clear();
                try
                {
                    foreach (var r in host.GetComponentsInChildren<Renderer>(true))
                    {
                        if (r == null || r.gameObject == null) continue;
                        if ((r is ParticleSystemRenderer || r is TrailRenderer) && IsMuzzleEffectName(r.gameObject.name)) continue;
                        GameObject go = r.gameObject;
                        if (SavedLayers.ContainsKey(go)) continue;
                        SavedLayers[go] = go.layer;
                        go.layer = HideLayer;
                    }
                    _oldMask = _cam.cullingMask;
                    _cam.cullingMask &= ~(1 << HideLayer);
                }
                catch { }
            }
            else
            {
                foreach (var kv in SavedLayers)
                    if (kv.Key != null) { try { kv.Key.layer = kv.Value; } catch { } }
                SavedLayers.Clear();
                if (_cam != null && _oldMask != -1) _cam.cullingMask = _oldMask;
                _oldMask = -1;
            }
        }

        private static bool IsMuzzleEffectName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            string n = name.ToLowerInvariant();
            return n.Contains("muzzle") || n.Contains("flash") || n.Contains("fire") ||
                   n.Contains("flame") || n.Contains("smoke_gun") || n.Contains("gun_smoke");
        }
    }
}
