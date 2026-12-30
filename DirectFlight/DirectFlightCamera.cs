using System;
using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// 驾驶第三人称追尾相机（2026-09-07 由 MoreCamera cfb 全量迁移，DirectFlight 全权）。
    /// 激活：驾驶 && 非第一人称（第一人称仍 MoreCamera）。aim 冻结(按C)/键盘纯手动判定全在本 mod。
    /// F8 鼠标=世界 pivot 随 aim；F9 键盘=机体 pivot；按 C 多父级(绕基准自身轴)自由视角、F9 按 C 切 F8 式世界轴父级。
    /// </summary>
    internal static class DirectFlightCamera
    {
        private static bool _inited;
        private static Quaternion _smRot;
        private static Vector3 _adj; // 相机本地偏移微调（米，Shift+WASDRF 沿 pivot 轴；换宿主清零）
        private static ObjectBase _host; // 重置用
        // up 参考跨帧平滑（2026-09-08：防 aim 竖直时 LookRotation 的 up 参考离散切换致相机 roll 翻转抽搐）
        private static Vector3 _upRef;
        private static bool _upRefSet;

        // C 自由视角
        private static bool _cvBaseSet;
        private static Vector3 _cvBase;
        private static float _lookYaw;
        private static float _lookPitch;

        // ---- 自动追尾距离（2026-12-30 用户：按飞机 mesh 大小自动判断摄像机距离）----
        private static bool _autoDistComputed;
        private static bool _autoDistValid;
        private static float _autoBackM;
        private static float _autoHeightM;

        private static void ResetAutoDistance()
        {
            _autoDistComputed = false;
            _autoDistValid = false;
            _autoBackM = 0f;
            _autoHeightM = 0f;
        }

        /// <summary>按机体 mesh 包围盒（Renderer 本地包围盒 8 角点 → 机体本地系）求包围球半径 R（米），
        /// 再按默认半视场取追尾距离 d = R / sin(半视场 × AutoChaseFill)，高度沿用 ChaseHeight/ChaseBack 的比例。
        /// 找不到 mesh 渲染器则返回 false（回退到 cfg 固定 ChaseBack/ChaseHeight）。</summary>
        private static void ComputeAutoDistance(ObjectBase host)
        {
            _autoDistComputed = true;
            _autoDistValid = false;
            try
            {
                Transform ht = host.transform;
                Renderer[] rends = host.GetComponentsInChildren<Renderer>(false);
                if (rends == null || rends.Length == 0) return;
                Vector3 mn = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
                Vector3 mx = new Vector3(float.MinValue, float.MinValue, float.MinValue);
                bool any = false;
                for (int k = 0; k < rends.Length; k++)
                {
                    Renderer r = rends[k];
                    if (r == null) continue;
                    // 跳过粒子/线条/拖尾等特效渲染器，只统计网格本体（Mesh / SkinnedMesh）
                    if (r is ParticleSystemRenderer || r is LineRenderer || r is TrailRenderer) continue;
                    bool skinned = r is SkinnedMeshRenderer;
                    if (!skinned && r.GetComponent<MeshFilter>() == null) continue;
                    Bounds lb;
                    try { lb = r.localBounds; } catch { continue; }
                    Vector3 c = lb.center, e = lb.extents;
                    if (e.sqrMagnitude < 1e-12f) continue;
                    Matrix4x4 m = r.transform.localToWorldMatrix;
                    for (int i = 0; i < 8; i++)
                    {
                        Vector3 corner = new Vector3(
                            c.x + ((i & 1) == 0 ? -e.x : e.x),
                            c.y + ((i & 2) == 0 ? -e.y : e.y),
                            c.z + ((i & 4) == 0 ? -e.z : e.z));
                        Vector3 wp = m.MultiplyPoint3x4(corner);
                        Vector3 lp = ht.InverseTransformPoint(wp);
                        mn = Vector3.Min(mn, lp);
                        mx = Vector3.Max(mx, lp);
                        any = true;
                    }
                }
                if (!any) return;
                Vector3 halfM = (mx - mn) * (DirectFlightGeo.MeterPerUnit * 0.5f);
                float radiusM = halfM.magnitude; // 包围球半径（米）
                if (radiusM < 0.5f) return;
                var cfg = DirectFlightConfig.Loaded;
                float baseFov = Mathf.Clamp(DefaultFov(), 1f, 120f);
                float halfFov = baseFov * 0.5f * Mathf.Deg2Rad;
                float fill = Mathf.Clamp(cfg.AutoChaseFill, 0.1f, 1.5f);
                float sinA = Mathf.Sin(Mathf.Clamp(halfFov * fill, 0.02f, 1.5f));
                float backM = radiusM / Mathf.Max(0.02f, sinA);
                backM = Mathf.Clamp(backM, 5f, 400f);
                float ratio = cfg.ChaseBack > 0.01f ? cfg.ChaseHeight / cfg.ChaseBack : 0.133f;
                _autoBackM = backM;
                _autoHeightM = backM * ratio;
                _autoDistValid = true;
                DirectFlightDebug.Info($"[追尾自动距离] mesh 包围盒 {((mx - mn) * DirectFlightGeo.MeterPerUnit)} m，半径 {radiusM:0.0}m → 后距 {_autoBackM:0.0}m 高 {_autoHeightM:0.0}m");
            }
            catch (Exception e)
            {
                _autoDistValid = false;
                DirectFlightDebug.Info("[追尾自动距离] 计算异常: " + e.Message);
            }
        }

        // FOV（第三人称专属）
        private static float _tpFov = 60f;
        private static float _tpTargetFov = 60f; // 平滑目标（右键切换式放大用，2026-09-08 用户同第一人称）
        private static bool _tpFovSet;
        private static bool _rmbZoomed;          // 右键：切换式（按一下放大、再按还原），非按住式
        private static float _rmbRestoreFov = 60f;

        /// <summary>是否正按住 C 绕机观察（DirectFlight 冻结鼠标 aim / 键盘纯手动判定用）。</summary>
        internal static bool OrbitHeld;

        /// <summary>第三人称默认 FOV：取 MoreCamera 的主 FOV；不要读“当前相机 FOV”
        /// （上一次驾驶滚轮/右键放大后退出，读当前值会把放大带进新飞机）。</summary>
        private static float DefaultFov()
        {
            try { return Mathf.Clamp(DirectFlightMoreCamera.MainFov(), 1f, 120f); }
            catch { }
            try { return DirectFlightConfig.Loaded.FpsFov; } catch { }
            return 60f;
        }

        private static bool Active()
        {
            return DirectFlightState.IsActive && !DirectFlightMoreCamera.IsFirstPerson()
                   && DirectFlightState.Piloted != null && DirectFlightState.Piloted.transform != null;
        }

        /// <summary>Driver.Update：输入处理（C/滚轮/右键）。</summary>
        internal static void UpdateChase()
        {
            var cfg = DirectFlightConfig.Loaded;
            var host = DirectFlightState.Piloted;
            bool mouseFlight = DirectFlightState.MouseFlightActive;
            if (!Active())
            {
                OrbitHeld = false;
                ResetIfIdle();
                return;
            }
            if (!ReferenceEquals(_host, host)) ResetForHost(host);

            bool lookKey = cfg.ChaseLookKey != KeyCode.None && Input.GetKey(cfg.ChaseLookKey);
            OrbitHeld = lookKey;
            if (lookKey)
            {
                // 不反转 Y
                _lookYaw += Input.GetAxis("Mouse X") * cfg.ChaseLookSensitivity;
                _lookPitch += Input.GetAxis("Mouse Y") * cfg.ChaseLookSensitivity;
                if (!_cvBaseSet)
                {
                    // C 基准 = 按下 C 那一刻的**当前相机视轴**，不是 aim/机头。
                    // 这样按住 C 时相机不会立刻被拉回机头；白圈仍跟随机头（ComputeRc 里同步 AimDir），
                    // 松开 C 后 _cvBaseSet 衰减，相机再平滑转回 aim/机头。
                    Camera cam = DirectFlightHud.MainCam();
                    _cvBase = cam != null ? cam.transform.forward : host.transform.forward;
                    _cvBaseSet = true;
                }
            }
            else if (_cvBaseSet)
            {
                // 2026-11-09 用户：松开 C 归位会绕好几圈 —— 累计偏航可能已转过 360° 的整数倍，
                // 直接 MoveTowards(0) 会沿原路倒回好几圈。先折算到最近等效角（±180°）再回中，
                // 视觉上方向不变（相差 360° 的整数倍 = 同一朝向），但只走最短路径。
                _lookYaw = Mathf.Repeat(_lookYaw + 180f, 360f) - 180f;
                _lookPitch = Mathf.Repeat(_lookPitch + 180f, 360f) - 180f;
                float ret = 240f * Time.unscaledDeltaTime;
                _lookYaw = Mathf.MoveTowards(_lookYaw, 0f, ret);
                _lookPitch = Mathf.MoveTowards(_lookPitch, 0f, ret);
                if (Mathf.Abs(_lookYaw) < 0.5f && Mathf.Abs(_lookPitch) < 0.5f)
                {
                    _lookYaw = 0f; _lookPitch = 0f; _cvBaseSet = false;
                }
            }
        }

        /// <summary>Driver.LateUpdate：写主相机位姿 + FOV（帧尾）。</summary>
        internal static void ApplyChase()
        {
            var cfg = DirectFlightConfig.Loaded;
            var host = DirectFlightState.Piloted;
            if (!Active())
            {
                ResetIfIdle();
                return;
            }
            if (!ReferenceEquals(_host, host)) ResetForHost(host);
            Camera cam = DirectFlightHud.MainCam();
            if (cam == null) return;

            // ===== pivot 多父级（2026-09-07 用户：C 转轴不对，改回 MoreCamera 初版布置）=====
            // 视线 dir：平时=F8 aim / F9 机头；按 C 时先把 LookYaw/LookPitch 绕基准(_cvBase, F8=aim/F9=机头)
            // 自身正交轴(upP/rP，轴随基准倾斜不撞世界 up 万向锁)合成出转动后的 dir，再交给下方 pivot 做 LookRotation。
            bool mouseFlight = DirectFlightState.MouseFlightActive;
            Vector3 aimD = DirectFlightState.AimDir.sqrMagnitude > 0.01f
                ? DirectFlightState.AimDir.normalized : host.transform.forward;
            Vector3 dir = aimD;
            if (_cvBaseSet)
            {
                Vector3 b = _cvBase;
                Vector3 upP = Vector3.up - b * Mathf.Clamp(Vector3.Dot(Vector3.up, b), -1f, 1f);
                if (upP.sqrMagnitude < 1e-6f)
                {
                    Vector3 hu = host.transform.up - b * Mathf.Clamp(Vector3.Dot(host.transform.up, b), -1f, 1f);
                    if (hu.sqrMagnitude > 1e-6f) upP = hu;
                    else
                    {
                        Vector3 hr = host.transform.right - b * Mathf.Clamp(Vector3.Dot(host.transform.right, b), -1f, 1f);
                        upP = hr.sqrMagnitude > 1e-6f ? hr : Vector3.Cross(b, Vector3.forward);
                    }
                }
                upP.Normalize();
                Vector3 rP = Vector3.Cross(b, upP).normalized;
                Quaternion lr = Quaternion.AngleAxis(_lookYaw, upP) * Quaternion.AngleAxis(_lookPitch, rP);
                dir = (lr * b).normalized;
            }
            Vector3 viewDir = _cvBaseSet ? dir : aimD;
            // up 参考（2026-09-08 用户：aim ±90° 抽搐修复）：F9 平时=机体(随机身滚转)；F8 / C 期间=世界轴。
            // 参考用跨帧 Slerp 平滑 + 投影去掉与 viewDir 平行分量，避免 LookRotation 在 aim 接近竖直时
            // up 参考离散切换(世界↔机体/right)造成相机 roll 翻转抽搐。
            Vector3 cand = Vector3.up;
            if (!mouseFlight && !_cvBaseSet) cand = host.transform.up;          // F9 平时机体 pivot
            else
            {
                if (Mathf.Abs(Vector3.Dot(viewDir, Vector3.up)) > 0.92f) cand = host.transform.up;
                if (Mathf.Abs(Vector3.Dot(viewDir, cand)) > 0.92f) cand = host.transform.right;
                if (Mathf.Abs(Vector3.Dot(viewDir, cand)) > 0.92f) cand = host.transform.forward;
            }
            if (_upRefSet)
            {
                float k = 1f - Mathf.Exp(-Time.unscaledDeltaTime * 10f);
                cand = Vector3.Slerp(_upRef, cand, k);
            }
            Vector3 perp = cand - viewDir * Mathf.Clamp(Vector3.Dot(cand, viewDir), -1f, 1f);
            if (perp.sqrMagnitude < 1e-6f) perp = host.transform.up;
            perp.Normalize();
            _upRef = perp; _upRefSet = true;
            Quaternion pivotRot = Quaternion.LookRotation(viewDir, perp);

            const float m2unit = 1f / 67.2f;
            float backM = cfg.ChaseBack, heightM = cfg.ChaseHeight;
            if (cfg.AutoChaseDistance)
            {
                if (!_autoDistComputed) ComputeAutoDistance(host);
                if (_autoDistValid) { backM = _autoBackM; heightM = _autoHeightM; }
            }
            Vector3 camLocal = new Vector3(0f, heightM * m2unit, -backM * m2unit);
            // 位置：pivot 锚在机体原点，相机为其子级后上方，转 pivot 即绕飞机观察
            Vector3 targetPos = host.transform.position + pivotRot * camLocal + pivotRot * (_adj * m2unit);

            cam.transform.position = targetPos;
            cam.transform.rotation = pivotRot;

            // FOV（第三人称）：滚轮平滑 + 右键切换式放大（与第一人称一致：按一下放大 ×3、再按一下还原；平滑过渡，2026-09-08 用户）
            TakeFov();
            if (!_tpFovSet)
            {
                _tpFov = _tpTargetFov = DefaultFov();
                _tpFovSet = true;
            }
            float wheel = Input.GetAxis("Mouse ScrollWheel");
            // 鼠标在第三人称雷达 PPI 上时，滚轮用于局部放大/缩小雷达图，不再改相机 FOV
            if (!_rmbZoomed && Mathf.Abs(wheel) > 0.001f && !DirectFlightPpi.MouseOverPpi())
            {
                _tpTargetFov = Mathf.Clamp(_tpFov * Mathf.Pow(1.25f, -wheel), 0.1f, 120f);
                _rmbRestoreFov = _tpTargetFov; // 未放大时滚轮=基准
            }
            if (cfg.ChaseRmbZoomKey != KeyCode.None && Input.GetKeyDown(cfg.ChaseRmbZoomKey))
            {
                if (!_rmbZoomed)
                {
                    _rmbZoomed = true;
                    _rmbRestoreFov = _tpFov;                 // 进入放大：记录当前为基准
                    _tpTargetFov = Mathf.Clamp(_rmbRestoreFov / 3f, 0.1f, 120f);
                }
                else
                {
                    _rmbZoomed = false;
                    _tpTargetFov = _rmbRestoreFov;           // 再按一下：还原
                }
            }
            else if (_rmbZoomed)
            {
                _tpTargetFov = Mathf.Clamp(_rmbRestoreFov / 3f, 0.1f, 120f); // 放大保持
            }
            // 平滑逼近目标（12/s）
            _tpFov = Mathf.Lerp(_tpFov, _tpTargetFov, 1f - Mathf.Exp(-Time.unscaledDeltaTime * 12f));
            cam.fieldOfView = _tpFov;
        }

        private static void ResetForHost(ObjectBase host)
        {
            _host = host;
            _inited = false;
            _adj = Vector3.zero;
            ResetAutoDistance();
            _cvBaseSet = false;
            _upRefSet = false;
            _lookYaw = 0f; _lookPitch = 0f;
            // 换宿主（进入另一架飞机/直升机）：第三人称 FOV 必须回到默认，
            // 不能沿用上一架滚轮/右键放大后的值。
            _tpFov = _tpTargetFov = DefaultFov();
            _tpFovSet = true;
            _rmbZoomed = false;
        }

        private static void ResetIfIdle()
        {
            if (_host == null) return;
            _host = null;
            _inited = false;
            ResetAutoDistance();
            _cvBaseSet = false;
            _lookYaw = 0f; _lookPitch = 0f;
            _rmbZoomed = false;
            _upRefSet = false;
            _tpFov = _tpTargetFov = DefaultFov();
            _tpFovSet = false;
        }

        private static void TakeFov()
        {
            try
            {
                var cm = Singleton<CameraManager>.Instance;
                if (cm != null) cm.OverrideFOV = true;
            }
            catch { }
        }
    }
}
