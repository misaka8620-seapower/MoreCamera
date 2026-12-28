using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace DirectGroundMod
{
    /// <summary>
    /// 第三人称/炮镜相机。
    /// 旋转中心 = 主武器炮口中点（跟随炮塔）；朝向 = AIM（不跟炮塔旋转）。
    /// 炮镜位置在炮口，朝向 AIM；测距只改高低机，不动相机。
    /// </summary>
    internal static class DirectGroundCamera
    {
        private const int HideLayer = 28;
        private static Camera _cam;
        private static float _camFov = 55f;
        private static float _tpZoom = 1f;          // 第三人称当前倍率
        private static float _tpZoomTarget = 1f;    // 右键切换 1x/3x
        private static float _nextScopeLog;
        private static bool _oldOverride;
        private static bool _overrideSaved;
        // 发射器装填期间炮镜机位保持（车体局部坐标）
        private static bool _scopeHoldValid;
        private static Vector3 _scopeHoldLocal;
        private static ObjectBase _scopeHoldHost;
        private static readonly Dictionary<GameObject, int> SavedLayers = new Dictionary<GameObject, int>();
        private static int _oldMask;
        private static bool _hidden;
        private static int _appliedFrame = -1;

        internal static Camera MainCam
        {
            get
            {
                if (_cam != null) return _cam;
                try
                {
                    _cam = Camera.main;
                    if (_cam == null)
                    {
                        var cm = Singleton<CameraManager>.Instance;
                        if (cm != null && cm.getCurrentCamera() != null)
                            _cam = cm.getCurrentCamera().getCamera();
                    }
                }
                catch { }
                return _cam;
            }
        }

        internal static void ApplyPatch(Harmony h)
        {
            try
            {
                // 0.9.x 起，同目录其它 mod（DirectFlight/MoreCamera）给 CameraManager.OnLateUpdate
                // 注册了形参错误的 Postfix（把 CameraManager 实例当 cm 参数）。Harmony 的补丁表按方法
                // 全局共享，编译失败后坏 Postfix 仍留在表里，之后任何 mod 再 Patch 这个方法都会抛
                // “Parameter "cm" not found / IL Compile Error”，本 mod 的相机接管也因此完全失效
                // （F8 后鼠标能改 AIM，但没代码把相机写过去，看起来就是鼠标控制不了镜头）。
                // 改挂 GameLateUpdater.lateUpdate 的 Postfix：原版 GameMain.LateUpdate 里它在内部
                // 最后调用 CameraManager.OnLateUpdate（写相机），挂它之后写相机同样不会被游戏覆盖。
                var late = AccessTools.Method(typeof(GameLateUpdater), "lateUpdate");
                if (late != null)
                {
                    h.Patch(late, postfix: new HarmonyMethod(typeof(DirectGroundCamera), nameof(Postfix)));
                    DirectGroundDebug.Info("已挂载 GameLateUpdater.lateUpdate 相机接管");
                    // 关键：GameLateUpdater.lateUpdate 内部顺序是
                    // DynamicSky → CameraManager(写游戏相机) → TerrainSatelite → AutogenManager。
                    // AutogenManager.OnLateUpdate 会用当时的主相机写入全局着色器变量
                    // camPos / camDir / AUTOGEN_UNITY_MATRIX_VP（植被 AutogenVegetation、城市
                    // AutogenCity 都靠它做实例剔除/LOD）。如果只在 lateUpdate 末尾 Postfix 写相机，
                    // 自动生成系统采样到的是游戏的跟随相机，而真正渲染用的是 mod 相机，
                    // 两套矩阵不一致 → 树木和城市图层闪烁。因此在 TerrainSatelite / AutogenManager
                    // 之前再挂 Prefix，先写好 mod 相机（同帧只应用一次，由 _appliedFrame 去重）。
                    var terrainLate = AccessTools.Method(typeof(TerrainSatelite), "OnLateUpdate");
                    if (terrainLate != null)
                        h.Patch(terrainLate, prefix: new HarmonyMethod(typeof(DirectGroundCamera), nameof(Prefix)));
                    var autogenLate = AccessTools.Method(typeof(AutogenManager), "OnLateUpdate");
                    if (autogenLate != null)
                        h.Patch(autogenLate, prefix: new HarmonyMethod(typeof(DirectGroundCamera), nameof(Prefix)));
                    DirectGroundDebug.Info("已挂载 TerrainSatelite/AutogenManager.OnLateUpdate 前置相机");
                    return;
                }
                // 老版本回退：没有 GameLateUpdater 时仍挂 CameraManager.OnLateUpdate
                var m = AccessTools.Method(typeof(CameraManager), "OnLateUpdate");
                if (m == null) { DirectGroundDebug.Warn("未找到相机接管入口"); return; }
                h.Patch(m, postfix: new HarmonyMethod(typeof(DirectGroundCamera), nameof(Postfix)));
                DirectGroundDebug.Info("已挂载 CameraManager.OnLateUpdate 相机接管");
            }
            catch (Exception e) { DirectGroundDebug.Warn("相机补丁失败: " + e.Message); }
        }

        private static void Postfix()
        {
            ApplyOnce();
        }

        private static void Prefix()
        {
            ApplyOnce();
        }

        /// <summary>一帧只应用一次（无论从后半段 Postfix 还是自动生成系统前的 Prefix 进入）。</summary>
        private static void ApplyOnce()
        {
            if (!DirectGroundState.IsActive) return;
            if (_appliedFrame == Time.frameCount) return;
            _appliedFrame = Time.frameCount;
            try { ApplyNow(); } catch (Exception e) { DirectGroundDebug.Warn("相机异常: " + e.Message); }
            try { DirectGroundThermal.ApplyLate(); } catch { }
        }

        internal static void OnEnter()
        {
            _cam = null;
            _camFov = DirectGroundConfig.Loaded.CameraFov;
            _tpZoom = 1f;
            _tpZoomTarget = 1f;
            try
            {
                var cm = Singleton<CameraManager>.Instance;
                if (cm != null)
                {
                    _oldOverride = cm.OverrideFOV;
                    _overrideSaved = true;
                    cm.OverrideFOV = true;
                }
            }
            catch { }
        }

        internal static void OnExit()
        {
            CloseScope();
            _cam = null;
            try
            {
                var cm = Singleton<CameraManager>.Instance;
                if (cm != null && _overrideSaved) cm.OverrideFOV = _oldOverride;
            }
            catch { }
            _overrideSaved = false;
        }

        internal static void OpenScope()
        {
            if (DirectGroundState.ScopeOpen) return;
            // 开镜不再把 AIM 重置到炮口/炮镜方向，保留当前 AIM
            Vector3 d = DirectGroundAim.AimDir;
            Transform ev = DirectGroundWeapons.Main != null ? DirectGroundWeapons.ElevationOf(DirectGroundWeapons.Main) : null;
            DirectGroundDebug.Info("开镜: main=" + (DirectGroundWeapons.Main != null ? DirectGroundWeapons.Main.Name : "无") +
                " dir=" + d.ToString("F3") + " aimYaw=" + DirectGroundState.AimYaw.ToString("F1") +
                " aimPitch=" + DirectGroundState.AimPitch.ToString("F1") +
                " elev=" + (ev != null ? ev.name + "@" + ev.position.ToString("F2") : "无") +
                " sight=" + DirectGroundWeapons.SightPositionOf(DirectGroundWeapons.Main).ToString("F2"));
            DirectGroundState.ScopeOpen = true;
            DirectGroundState.ScopeZoom = DirectGroundConfig.Loaded.ScopeZoomMin;
            DirectGroundState.ScopeZoomTarget = DirectGroundState.ScopeZoom;
            HideVehicle(true);
            try { DirectGroundThermal.OnScopeChanged(true); } catch { } // 炮镜自己的热像/夜视档
            DirectGroundState.Message(DirectGroundUiText.T("msg_scope_on"));
        }

        internal static void CloseScope()
        {
            if (!DirectGroundState.ScopeOpen) return;
            DirectGroundState.ScopeOpen = false;
            _scopeHoldValid = false;
            _scopeHoldHost = null;
            HideVehicle(false);
            try { DirectGroundThermal.OnScopeChanged(false); } catch { } // 回到第三人称自己的档位
        }

        internal static void SetAimFromDir(Vector3 worldDir)
        {
            if (worldDir.sqrMagnitude < 1e-6f) return;
            Vector3 d = worldDir.normalized;
            float yaw = Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg;
            // 鼠标上推 = AimPitch 减小（Unity X 正 = 低头），这里同样取反
            float pitch = -Mathf.Asin(Mathf.Clamp(d.y, -1f, 1f)) * Mathf.Rad2Deg;
            DirectGroundState.SetAim(yaw, pitch);
        }

        /// <summary>
        /// 炮镜分划中心（机构驱动，仅用于 HUD 分划，不再驱动相机）：
        /// 横轴 = 方向机实际方向（炮管水平投影）；纵轴 = 高低机实际角度 − 当前密位。
        /// 炮管为打中测距点比瞄准线高一个射角，所以有密位时分划中心 ≠ 镜头中心（AIM）。
        /// </summary>
        internal static Vector3 SightDirNow()
        {
            var main = DirectGroundWeapons.Main;
            // 发射器装填/关闭系统期间：分划回到准星（否则会跟着发射架转到装填角，像“炮镜失控”）
            if (main != null && DirectGroundLaunchers.IsGroupCycling(main))
                return DirectGroundAim.AimDir.normalized;
            Vector3 barrel = main != null
                ? DirectGroundWeapons.ForwardOf(main)
                : (DirectGroundState.Host != null ? DirectGroundState.Host.transform.forward : Vector3.forward);
            if (barrel.sqrMagnitude < 1e-8f)
                barrel = DirectGroundState.Host != null ? DirectGroundState.Host.transform.forward : Vector3.forward;
            barrel.Normalize();

            float yaw = Mathf.Atan2(barrel.x, barrel.z) * Mathf.Rad2Deg;
            float milDeg = 0f;
            if (DirectGroundConfig.Loaded.BallisticElevation)
                milDeg = DirectGroundWeapons.LastMil * (1f / 17.45f);
            float pitchUp = Mathf.Asin(Mathf.Clamp(barrel.y, -1f, 1f)) * Mathf.Rad2Deg - milDeg;
            return (Quaternion.Euler(-pitchUp, yaw, 0f) * Vector3.forward).normalized;
        }

        /// <summary>当前有效瞄准线：炮镜内=机构驱动的瞄准线；第三人称/自由视角=AIM 输入方向。</summary>
        internal static Vector3 AimLineDir
        {
            get { return DirectGroundAim.AimDir.normalized; }
        }

        internal static void Wheel(float wheel)
        {
            var cfg = DirectGroundConfig.Loaded;
            if (DirectGroundState.ScopeOpen)
            {
                float max = MaxZoom();
                DirectGroundState.ScopeZoomTarget = Mathf.Clamp(
                    DirectGroundState.ScopeZoomTarget + wheel * Mathf.Max(0.5f, cfg.ScopeZoomStep),
                    cfg.ScopeZoomMin, max);
            }
            else
            {
                _camFov = Mathf.Clamp(_camFov - wheel * 4f, 20f, 90f);
            }
        }

        internal static void ToggleScopeZoom()
        {
            if (!DirectGroundState.ScopeOpen) return;
            var cfg = DirectGroundConfig.Loaded;
            float max = MaxZoom();
            float mid = (cfg.ScopeZoomMin + max) * 0.5f;
            DirectGroundState.ScopeZoomTarget = DirectGroundState.ScopeZoomTarget > mid
                ? cfg.ScopeZoomMin : max;
        }

        internal static float ThirdPersonZoom { get { return _tpZoom; } }

        /// <summary>第三人称右键切换 1x / 3x 缩放。</summary>
        internal static void ToggleThirdPersonZoom()
        {
            _tpZoomTarget = _tpZoomTarget > 1.5f ? 1f : 3f;
            DirectGroundState.Message(string.Format(
                DirectGroundUiText.T("msg_tpzoom", "第三人称缩放 {0}x"), _tpZoomTarget.ToString("0.#")));
        }

        internal static float MaxZoom()
        {
            var cfg = DirectGroundConfig.Loaded;
            try
            {
                var host = DirectGroundState.Host;
                if (host != null && host.LandUnitParams != null &&
                    host.LandUnitParams._landUnitSubType.ToString() == "SAM")
                    return cfg.ScopeZoomAaaMax;
                if (host != null && host._obp != null && host._obp._unitRoles != null &&
                    host._obp._unitRoles.Contains(ObjectBaseParameters.UnitRoles.AAW))
                    return cfg.ScopeZoomAaaMax;
            }
            catch { }
            return cfg.ScopeZoomMax;
        }

        private static void ApplyNow()
        {
            var host = DirectGroundState.Host;
            if (host == null) return;
            Camera cam = MainCam;
            if (cam == null) return;

            // 导弹导引头视角：相机挂在导弹弹头，朝向=球头方向（8~24 倍）
            if (DirectGroundMissiles.ViewActive)
            {
                var vm = DirectGroundMissiles.ViewMissile;
                float kz = 1f - Mathf.Exp(-Time.unscaledDeltaTime * 12f);
                DirectGroundMissiles.ViewZoom = Mathf.Lerp(DirectGroundMissiles.ViewZoom, DirectGroundMissiles.ViewZoomTarget, kz);
                Vector3 vpos = vm.transform.position + vm.transform.forward * 0.02f;
                Vector3 vdir = DirectGroundMissiles.ViewDir;
                if (vdir.sqrMagnitude < 1e-8f) vdir = vm.transform.forward;
                vdir.Normalize();
                Vector3 up = Mathf.Abs(Vector3.Dot(vdir, vm.transform.up)) > 0.98f ? Vector3.up : vm.transform.up;
                float baseHalf = DirectGroundConfig.Loaded.CameraFov * 0.5f * Mathf.Deg2Rad;
                float vfov = 2f * Mathf.Atan(Mathf.Tan(baseHalf) / Mathf.Max(1f, DirectGroundMissiles.ViewZoom)) * Mathf.Rad2Deg;
                cam.transform.SetPositionAndRotation(vpos, Quaternion.LookRotation(vdir, up));
                cam.fieldOfView = vfov;
                try
                {
                    var cm = Singleton<CameraManager>.Instance;
                    if (cm != null) cm.OverrideFOV = true;
                }
                catch { }
                UpdateCompassTape(cam);
                return;
            }

            // 炮镜镜头位置挂在炮架/炮口上（方向机→高低机→炮管的实际链），
            // 但视线中心始终 = AIM：炮管为了弹道会高于瞄准线，也不能带动镜头。
            // 第三人称同样看 AIM。
            Vector3 dir;
            if (DirectGroundState.FreeLook)
                dir = (Quaternion.Euler(DirectGroundState.FreeLookPitch, DirectGroundState.FreeLookYaw, 0f) * Vector3.forward).normalized;
            else
                dir = DirectGroundAim.AimDir.normalized;
            // 第三人称绑定车体；炮镜在炮口
            bool mainCycling = DirectGroundState.ScopeOpen && DirectGroundWeapons.Main != null &&
                               DirectGroundLaunchers.IsGroupCycling(DirectGroundWeapons.Main);
            Vector3 pivot;
            if (DirectGroundState.ScopeOpen && DirectGroundWeapons.Main != null)
            {
                Vector3 sight = DirectGroundWeapons.SightPositionOf(DirectGroundWeapons.Main);
                if (mainCycling)
                {
                    // 发射器装填时会转到 LoadAngles/RestAngles，炮镜如果继续挂在发射口上
                    // 会跟着转圈（看起来“炮镜不受控制”）。装填期间把机位锁在转装填前的车体局部位置。
                    if (!_scopeHoldValid || !ReferenceEquals(_scopeHoldHost, host))
                    {
                        _scopeHoldLocal = host.transform.InverseTransformPoint(sight);
                        _scopeHoldValid = true;
                        _scopeHoldHost = host;
                    }
                    pivot = host.transform.TransformPoint(_scopeHoldLocal);
                }
                else
                {
                    _scopeHoldValid = false;
                    pivot = sight;
                }
            }
            else
            {
                _scopeHoldValid = false;
                pivot = host.transform.position + Vector3.up * (1.6f * DirectGroundState.MetersToUnit);
            }

            Vector3 pos;
            float fov;
            var cfg = DirectGroundConfig.Loaded;
            if (DirectGroundState.ScopeOpen)
            {
                // 倍率平滑过渡
                float k = 1f - Mathf.Exp(-Time.unscaledDeltaTime * 12f);
                DirectGroundState.ScopeZoom = Mathf.Lerp(DirectGroundState.ScopeZoom, DirectGroundState.ScopeZoomTarget, k);
                // 位置：高低机上的炮口锚点（随方向机/高低机转动）。
                // 炮镜原本正好在炮口，炮口焰在相机之后/同一点，开火特效看不到。
                // 沿**炮管轴线**后退“炮管长度 + 3m”，保持镜头刚性地挂在炮架上（不能用 AIM，
                // 否则转向/俯仰过程中机位会相对炮管滑移，转动中心看起来变成镜头点）。
                pos = pivot;
                try
                {
                    if (DirectGroundConfig.Loaded.HideVehicleInScope)
                    {
                    Vector3 bore = DirectGroundWeapons.ForwardOf(DirectGroundWeapons.Main);
                    if (mainCycling) bore = dir;   // 装填中发射架已转向装填角，不要沿它后退
                    if (bore.sqrMagnitude < 1e-8f) bore = dir;
                    bore.Normalize();
                    float back = 0f;
                    var mainG = DirectGroundWeapons.Main;
                    if (mainG != null)
                    {
                        foreach (var ws in mainG.Members)
                        {
                            var gun = ws as WeaponSystemGun;
                            if (gun != null && gun._barrels != null)
                            {
                                foreach (var b in gun._barrels)
                                {
                                    if (b == null || b._gunObject == null) continue;
                                    back = Mathf.Max(back, Vector3.Dot(pivot - b._gunObject.transform.position, bore));
                                }
                            }
                            else
                            {
                                var ciws = ws as WeaponSystemCIWS;
                                if (ciws != null && ciws._ciws != null && ciws._ciws._gunObject != null)
                                    back = Mathf.Max(back, Vector3.Dot(pivot - ciws._ciws._gunObject.transform.position, bore));
                            }
                        }
                    }
                    // 额外后退 3m：游戏近裁剪面为 0.03 世界单位（约 2m），炮口焰要落在其前面才可见
                    back += 3.0f * DirectGroundState.MetersToUnit;
                    back = Mathf.Min(back, 10f * DirectGroundState.MetersToUnit);
                    if (back > 0f) pos -= bore * back;
                    pos += Vector3.up * (0.3f * DirectGroundState.MetersToUnit);
                    }
                }
                catch { }
                float zoom = Mathf.Max(1f, DirectGroundState.ScopeZoom);
                float half = cfg.CameraFov * 0.5f * Mathf.Deg2Rad;
                fov = 2f * Mathf.Atan(Mathf.Tan(half) / zoom) * Mathf.Rad2Deg;
            }
            else
            {
                pos = pivot - dir * (cfg.CameraDistance * DirectGroundState.MetersToUnit)
                      + Vector3.up * (cfg.CameraHeight * DirectGroundState.MetersToUnit);
                try
                {
                    float h = TerrainUtils.GetHeightAt(new GeoPosition(pos));
                    pos.y = Mathf.Max(pos.y, h + 0.5f * DirectGroundState.MetersToUnit);
                }
                catch { }
                // 第三人称 1x/3x（右键切换，平滑过渡）
                float kz = 1f - Mathf.Exp(-Time.unscaledDeltaTime * 12f);
                _tpZoom = Mathf.Lerp(_tpZoom, _tpZoomTarget, kz);
                float tpz = Mathf.Max(1f, _tpZoom);
                float halfFov = _camFov * 0.5f * Mathf.Deg2Rad;
                fov = 2f * Mathf.Atan(Mathf.Tan(halfFov) / tpz) * Mathf.Rad2Deg;
            }

            cam.transform.SetPositionAndRotation(pos, Quaternion.LookRotation(dir, Vector3.up));
            cam.fieldOfView = fov;
            try
            {
                var cm = Singleton<CameraManager>.Instance;
                if (cm != null) cm.OverrideFOV = true;
            }
            catch { }
            UpdateCompassTape(cam);
            if (DirectGroundState.ScopeOpen && Time.unscaledTime >= _nextScopeLog)
            {
                _nextScopeLog = Time.unscaledTime + 0.5f;
                try
                {
                    var main = DirectGroundWeapons.Main;
                    Transform elev = main != null ? DirectGroundWeapons.ElevationOf(main) : null;
                    Transform mount = main != null && main.Rep != null && main.Rep._vwp != null && main.Rep._vwp._mountObject != null
                        ? main.Rep._vwp._mountObject.transform : null;
                    DirectGroundDebug.Info("[炮镜诊断] aimYaw=" + DirectGroundState.AimYaw.ToString("0.0") +
                        " elev=" + (elev != null ? elev.name + " fwd=" + elev.forward.ToString("F2") : "-") +
                        " mount=" + (mount != null ? mount.name + " fwd=" + mount.forward.ToString("F2") : "-") +
                        " sight=" + dir.ToString("F2") + " cam=" + cam.transform.forward.ToString("F2"));
                }
                catch { }
            }
        }

        /// <summary>头顶罗盘带显示的是游戏相机的航向；我们接管相机后要同步视图模型，否则罗盘不准。</summary>
        private static void UpdateCompassTape(Camera cam)
        {
            try
            {
                if (cam == null || Globals._mainGameViewModel == null) return;
                bool bright = false;
                try { bright = Singleton<DynamicSky>.Instance.getSunAltitude() < 10f; } catch { }
                Globals._mainGameViewModel.SetAngle(cam.transform.eulerAngles.y, bright);
            }
            catch { }
        }

        private static void HideVehicle(bool hide)
        {
            if (!DirectGroundConfig.Loaded.HideVehicleInScope) hide = false;
            if (hide == _hidden) return;
            var host = DirectGroundState.Host;
            if (host == null) return;
            Camera cam = MainCam;
            if (hide)
            {
                SavedLayers.Clear();
                try
                {
                    foreach (var r in host.GetComponentsInChildren<Renderer>(true))
                    {
                        if (r == null || r.gameObject == null) continue;
                        // 炮口焰/火光类特效不要跟着车体一起隐藏（否则炮镜里看不到开火特效）
                        if ((r is ParticleSystemRenderer || r is TrailRenderer) && IsMuzzleEffectName(r.gameObject.name)) continue;
                        GameObject go = r.gameObject;
                        if (SavedLayers.ContainsKey(go)) continue;
                        SavedLayers[go] = go.layer;
                        go.layer = HideLayer;
                    }
                    _oldMask = -1;
                    if (cam != null)
                    {
                        _oldMask = cam.cullingMask;
                        cam.cullingMask &= ~(1 << HideLayer);
                    }
                }
                catch { }
                _hidden = true;
            }
            else
            {
                try
                {
                    foreach (var kv in SavedLayers)
                        if (kv.Key != null) kv.Key.layer = kv.Value;
                    if (cam != null && _oldMask != -1) cam.cullingMask = _oldMask;
                }
                catch { }
                SavedLayers.Clear();
                _hidden = false;
            }
        }

        private static bool IsMuzzleEffectName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            string n = name.ToLowerInvariant();
            return n.Contains("muzzle") || n.Contains("flash") || n.Contains("fire") ||
                   n.Contains("flame") || n.Contains("smoke_gun") || n.Contains("gun_smoke");
        }

        internal static void ForceRestore()
        {
            HideVehicle(false);
        }
    }
}
