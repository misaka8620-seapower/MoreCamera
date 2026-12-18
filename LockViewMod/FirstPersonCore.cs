using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace MoreCameraMod
{
    /// <summary>
    /// 第一人称核心逻辑（参考 RealisticCombat 双相机方案）：
    /// - 主相机：near/far 用原版（看世界），排除飞机层（cullingMask 隐藏飞机自身），FOV=FpsFov（画面缩小约 1.5 倍）；
    /// - 飞机自身：激活时设到专用层 CockpitLayer（记录原层，退出恢复）；
    /// - 座舱相机：独立 Camera，clearFlags=Depth（叠加），只渲染飞机层，near=0.0001/far=0.05（贴脸看座舱/机身），depth 高于主相机，每帧跟随主相机。
    /// 主相机位置跟随宿主眼位；旋转 = 头部 × 宿主朝向（AngleAxis 绕基础 up/right 轴）。
    /// </summary>
    internal static class FirstPersonCore
    {
        private const int CockpitLayer = 30;
        private static readonly FieldInfo ObjectIniNameField =
            AccessTools.Field(typeof(ObjectBase), "_objectIniName");

        private static Camera _cockpitCam;
        private static Camera _overviewCam;   // 中景相机：与主视角一致（位置/旋转/FOV/aspect），仅 near=座舱far(0.05)/far=1000×near(50)
        private static float _origNear, _origFov;
        private static int _origMainCullingMask;
        private static readonly List<(GameObject go, int layer)> _savedLayers = new List<(GameObject, int)>();

        /// <summary>第一人称激活时被隐藏的飞行员等座舱子模型（退出恢复）。</summary>
        private static readonly List<GameObject> _hiddenSubmodels = new List<GameObject>();

        /// <summary>上次宿主（切换选中单位时重置 WalkOffset，避免偏移残留到别的飞机上）。</summary>
        private static ObjectBase _lastHost;

        // ---- 光学镜头稳定器（惯性定轴，2026-09-04）：FP + 光学镜头激活时，镜头方向在世界空间定轴——
        // 机体滚转/俯仰/机动不带动画面，只由鼠标扫视（MouseLook Yaw/Pitch 每帧增量）改变方向；退出光学恢复跟随头部。----
        private static bool _optStabActive;          // 稳定器当前激活
        private static Quaternion _optStabRot = Quaternion.identity; // 世界稳定朝向（进入时从当前朝向起）
        private static float _optStabPrevYaw;        // 上帧 MouseLook Yaw（求扫视增量）
        private static float _optStabPrevPitch;      // 上帧 MouseLook Pitch

        // ---- 浮动原点机体（2026-09-04 修贴脸高速抖动，仅飞机/直升机）：
        // 根因：机身真实 mesh 挂在宿主世界大坐标（±1000 单位量级，float32 精度只到 ~4mm）上，
        // 被 near=0.0001 的座舱相机贴脸渲染 → 毫米级近物（机头/风挡/仪表）直接以 4mm 步长跳，速度越快越剧烈。
        // 修法（参考 Cockpit3D/README 浮动原点）：把宿主机体 transform 树整棵镜像成"副本树"放 0 点附近
        // （副本根 position=0、rotation=宿主），座舱/中景相机锚到本地眼位 baseRot*(eye+walk) 渲副本层——
        // 几何全程小坐标，杜绝大数 float 精度退化；真实机体 renderer 禁用（动画/旋翼/襟翼/损坏切换照常，
        // 靠逐帧拷贝 local transform 驱动副本，可动件自动跟随）。真实树保留 inactive 层级用于 active 同步。
        private static bool _fpFloating;            // 当前宿主是否走浮动路径（cfg FpsFloatOrigin 开 + 飞机/直升机）
        private static GameObject _fpRoot;          // 副本树根（position=0、rotation=宿主、scale=宿主）
        private static readonly List<(Transform orig, Transform copy)> _fpPairs = new List<(Transform, Transform)>();
        private static readonly List<(Renderer r, bool en)> _fpRealDisabled = new List<(Renderer, bool)>(); // 被禁的真实 renderer（原始 enabled 快照）
        private static int _fpRendererCount;        // 建树时真实 renderer 计数（投放/加挂重建检测）
        private static float _fpRebuildTime;        // 下次重建检测时刻
        private static Vector3 _fpAnchor;           // 本帧相机在浮动空间的锚点 = baseRot*(eye+walk)（无宿主大坐标平移）


        /// <summary>右键放大状态（按住放大 FpsRmbZoomFactor 倍、松开还原按下时 FOV；仅第一人称）。</summary>
        private static bool _rmbZoomed;
        /// <summary>按下右键那一刻的主相机 FOV（松开右键还原到它）。</summary>
        private static float _rmbRestoreFov = 60f;

        /// <summary>切换第一人称开/关（面板调用）。</summary>
        public static void Toggle()
        {
            FirstPersonState.Active = !FirstPersonState.Active;
            var cm = Singleton<CameraManager>.Instance;
            Camera main = null;
            if (cm != null && cm.getCurrentCamera() != null)
                main = cm.getCurrentCamera().getCamera();

            if (FirstPersonState.Active)
            {
                var rp = Singleton<RenderPosition>.Instance;
                var host = rp != null ? rp.getSelectedObject() : null;
                if (host == null || host.transform == null)
                {
                    FirstPersonState.Active = false;
                    MoreCameraDebug.Info("MoreCamera: 第一人称开启失败，无宿主");
                    return;
                }

                if (main != null)
                {
                    _origFov = main.fieldOfView;
                    _origMainCullingMask = main.cullingMask;
                    main.fieldOfView = MoreCameraConfig.Loaded.FpsFov;       // 画面缩小约 1.5 倍
                    main.nearClipPlane = _origNear = main.nearClipPlane;    // near 用原版（不压）
                }

                // 浮动机体判定：**近景相机开着** + cfg FpsFloatOrigin 开 + 飞行器（飞机/直升机，有贴脸座舱细节与高速）
                // 近景相机关掉时不建副本树，也不用座舱/中景相机，主相机直接渲真实机体。
                bool nearOn = MoreCameraConfig.Loaded.NearCameraEnabled;
                bool floatOn = nearOn && MoreCameraConfig.Loaded.FpsFloatOrigin
                    && (host is Aircraft || host is Helicopter);

                // 隐藏座舱内飞行员等子模型（cfg FpsHidePilotNames，退出恢复；仅飞机/直升机）
                HidePilotSubmodels(host);

                if (floatOn)
                {
                    // 浮动路径：宿主机体镜像副本树放 0 点、真实 renderer 禁用；主相机不渲 30 层副本
                    //（座舱/中景相机在本地锚点渲副本）。宿主层级原样不动，避免 3PAC/其它系统受影响。
                    _fpFloating = true;
                    _fpRealDisabled.Clear();
                    BuildFloatingBody(host);
                    if (main != null) main.cullingMask &= ~(1 << CockpitLayer);
                    MoreCameraDebug.Info("MoreCamera: 第一人称（浮动机体）开启 机型=" + (host is Aircraft ? "Aircraft" : "Helicopter"));
                }
                else
                {
                    // 原路径（船/地面/低速单位，或 FpsFloatOrigin 关闭）：宿主真实 mesh 设座舱层由主相机补渲
                    _fpFloating = false;
                    if (main != null) main.cullingMask |= 1 << CockpitLayer;
                    _savedLayers.Clear();
                    SetLayerRecursively(host.transform, CockpitLayer, _savedLayers);
                }

                FirstPersonState.WalkOffset = Vector3.zero;
                if (nearOn)
                {
                    EnsureCockpitCam(main);
                    EnsureOverviewCam(main);
                }
                else
                {
                    // 近景相机在面板里被关掉：不启用座舱/中景相机（主相机直接渲机体）
                    if (_cockpitCam != null) _cockpitCam.enabled = false;
                    if (_overviewCam != null) _overviewCam.enabled = false;
                }
                _lastHost = host; // 记录当前宿主，避免激活后首帧被 Apply 误判为"切换单位"

                // 3PAC 兼容惰性兜底：此刻必然已在关卡内且 3PAC 加载完毕，装了才挂钩。
                // 若进关卡检测已挂过则幂等直接返回；没装 3PAC 则静默跳过。
                try { MoreCameraMod.Instance.EnsurePacCompat(); }
                catch (Exception e) { MoreCameraDebug.Info("MoreCamera: 3PAC 兼容挂钩异常: " + e); }

                MoreCameraDebug.Info($"MoreCamera: 第一人称开启 fov={(main != null ? main.fieldOfView : 0)} 座舱={(_cockpitCam != null)} 中景={(_overviewCam != null)}");
            }
            else
            {
                if (main != null)
                {
                    main.fieldOfView = _origFov;
                    main.cullingMask = _origMainCullingMask;
                    main.nearClipPlane = _origNear;
                }
                RestoreLayers();
                RestorePilotSubmodels();
                if (_fpFloating)
                {
                    _fpFloating = false;
                    DestroyFloatingBody();   // 恢复真实 renderer + 销毁副本树
                }
                if (_cockpitCam != null) _cockpitCam.enabled = false;
                if (_overviewCam != null) _overviewCam.enabled = false;
                FirstPersonState.WalkOffset = Vector3.zero;
                _lastHost = null;
                _rmbZoomed = false; // 退出第一人称：清右键放大状态（FOV 已由本分支还原原值）
                MoreCameraCore.ReleaseFovOverride(); // 无其他 mod 模式激活则恢复游戏 FOV 管理
                MoreCameraDebug.Info("MoreCamera: 第一人称关闭");
            }
        }

        /// <summary>面板/局内：开/关**近景相机**（座舱 + 中景双相机方案；用户 2026-10-17）。</summary>
        public static void SetNearCamera(bool on)
        {
            try
            {
                var cfg = MoreCameraConfig.Loaded;
                if (cfg != null) cfg.NearCameraEnabled = on;
                if (FirstPersonState.Active) ApplyNearCameraMode();
                MoreCameraDebug.Info("MoreCamera: 近景相机" + (on ? "开启" : "关闭")
                    + (FirstPersonState.Active ? "（立即生效）" : ""));
            }
            catch (Exception e) { MoreCameraDebug.Info("MoreCamera: 近景相机切换异常: " + e); }
        }

        /// <summary>
        /// 第一人称运行中切换近景相机：拆掉/重建浮动副本树与座舱+中景相机，
        /// 并同步主相机的遮挡掩码（关 = 主相机直接渲真实机体；开 = 副本/30 层由辅助相机渲）。
        /// </summary>
        private static void ApplyNearCameraMode()
        {
            var cm = Singleton<CameraManager>.Instance;
            Camera main = (cm != null && cm.getCurrentCamera() != null) ? cm.getCurrentCamera().getCamera() : null;
            var rp = Singleton<RenderPosition>.Instance;
            var host = rp != null ? rp.getSelectedObject() : null;
            if (main == null || host == null || host.transform == null) return;
            var cfg = MoreCameraConfig.Loaded;
            bool nearOn = cfg == null || cfg.NearCameraEnabled;

            // ① 先拆掉当前这套（真实 renderer 恢复 / 层恢复 / 辅助相机关）
            if (_fpFloating) { _fpFloating = false; DestroyFloatingBody(); }
            RestoreLayers();
            if (_cockpitCam != null) _cockpitCam.enabled = false;
            if (_overviewCam != null) _overviewCam.enabled = false;

            if (!nearOn)
            {
                // ② 关：主相机直接渲染真实机体（near/far 用原版；贴脸细节可能被裁）
                main.cullingMask |= 1 << CockpitLayer;
                _savedLayers.Clear();
                SetLayerRecursively(host.transform, CockpitLayer, _savedLayers);
                return;
            }

            // ③ 开：恢复原来的两条路径（飞机/直升机浮动副本；其余单位 30 层 + 双相机）
            bool floatOn = cfg != null && cfg.FpsFloatOrigin && (host is Aircraft || host is Helicopter);
            if (floatOn)
            {
                _fpFloating = true;
                _fpRealDisabled.Clear();
                BuildFloatingBody(host);
                main.cullingMask &= ~(1 << CockpitLayer);
            }
            else
            {
                _fpFloating = false;
                main.cullingMask |= 1 << CockpitLayer;
                _savedLayers.Clear();
                SetLayerRecursively(host.transform, CockpitLayer, _savedLayers);
            }
            EnsureCockpitCam(main);
            EnsureOverviewCam(main);
            SetAuxCamerasEnabled(true);
        }

        /// <summary>每帧调用（CameraManager.OnLateUpdate Postfix，统一调度）。</summary>
        public static void Apply(CameraManager cm)
        {
            if (!FirstPersonState.Active) return;

            var cur = cm.getCurrentCamera();
            var cam = cur != null ? cur.getCameraTransform() : null;
            if (cam == null) return;

            var rp = Singleton<RenderPosition>.Instance;
            var host = rp != null ? rp.getSelectedObject() : null;
            if (host == null || host.transform == null)
            {
                // 宿主丢失（退出关卡/解散/暂无选中）→ 干净退出第一人称，
                // 避免残留座舱/中景相机、层与状态带进下一场景
                if (FirstPersonState.Active)
                {
                    MoreCameraDebug.Info("MoreCamera: 第一人称宿主丢失，自动退出");
                    Toggle(); // Active → 走关闭分支
                }
                return;
            }

            // 切换宿主（选中别的单位）→ 退出第一人称模式（恢复 FOV/层/座舱相机/OverrideFOV）
            if (!ReferenceEquals(_lastHost, host))
            {
                MoreCameraDebug.Info("MoreCamera: 切换单位，退出第一人称");
                Toggle(); // 当前 Active，Toggle 走关闭分支
                return;
            }

            // 第一人称 + 光学镜头：浮动机体的 30 层副本靠座舱/中景相机渲，原版 SetOpticalViewModelVisible
            // 只藏真实机体（_visibleObjectsParent），管不到副本 → 光学激活期间关掉这两台辅助相机藏副本，退出光学恢复。
            bool opticalActive;
            try { opticalActive = CameraOpticalAnyMode.IsOpticalActive(cm); }
            catch { opticalActive = false; }
            try
            {
                // 近景相机被面板关掉时，座舱/中景相机一律不启用（主相机渲真实机体）
                SetAuxCamerasEnabled(MoreCameraConfig.Loaded.NearCameraEnabled && !opticalActive);
            }
            catch (Exception e)
            {
                MoreCameraDebug.Info("MoreCamera: 光学镜头隐藏 FP 副本异常: " + e);
            }

            // 按键平滑回中：本处逐帧改 yaw/pitch（下面用它重算相机朝向）。独立模式由 MouseLookCore.Apply 处理。
            MouseLookCore.StepRecenterIfRequested();

            // 基础 = 宿主朝向（跟随宿主三轴，含 roll）
            Quaternion baseRot = host.transform.rotation;

            // 头部旋转（参考 RealisticCombat）：AngleAxis 绕基础 up/right 轴，不丢 roll
            Vector3 up = baseRot * Vector3.up;
            Vector3 right = baseRot * Vector3.right;
            Quaternion headRot = Quaternion.AngleAxis(MouseLookState.Yaw, up)
                               * Quaternion.AngleAxis(MouseLookState.Pitch, right);

            // 主相机位置跟随宿主眼位 + LeftShift+WASDRF 附加偏移（飞机本地坐标转世界）；far 保持原版（看世界）
            Vector3 eye = GetEyeOffset(host) + FirstPersonState.WalkOffset;
            cam.position = host.transform.position + baseRot * eye;
            cam.rotation = headRot * baseRot;

            // 浮动路径：每帧同步副本树（local 拷贝 + 重建检测），并记录本地锚点供座舱/中景相机（渲 0 点副本）使用
            if (_fpFloating)
            {
                if (_fpRoot != null) UpdateFloatingHost(host);
                _fpAnchor = baseRot * eye;   // 去掉 hostPos 大坐标后的相机锚点（纯小坐标）
            }

            // 第一人称滚轮调 FOV：锁定跟踪开 → 阈值超大（LockFovMax）；否则原版阈值（FpsFovMin/Max）。
            // 光学激活时跳过：滚轮对光学档位无效，且此时 CameraFOV 是档位值，作基准算出的目标会污染接管状态。
            float wheel = Input.GetAxis("Mouse ScrollWheel");
            if (!opticalActive && Mathf.Abs(wheel) > 0.0001f)
            {
                var cfg = MoreCameraConfig.Loaded;
                var cm2 = Singleton<CameraManager>.Instance;
                if (cm2 != null)
                {
                    float fov = cm2.CameraFOV * Mathf.Pow(cfg.FovScrollSensitivity, -wheel);
                    // 第一人称滚轮 FOV：下限放宽到 0.1（锁定激活时上限 LockFovMax，否则原版上限 FpsFovMax）；平滑
                    MoreCameraCore.RequestFov(cm2, Mathf.Clamp(fov, 0.1f,
                        MoreCameraState.IsActive ? cfg.LockFovMax : cfg.FpsFovMax));
                }
            }

            // 第一人称右键放大（cfg FpsRmbZoom 开）：按一下画面放大 FpsRmbZoomFactor 倍（FOV÷倍数），再按一下还原
            // （切换式放大/缩小）。放大的基准 FOV = 开启那一刻的主相机 FOV（含已滚轮缩放）。实时作用于接管中的 FOV。
            var rmbCfg = MoreCameraConfig.Loaded;
            float rmbMax = MoreCameraState.IsActive ? rmbCfg.LockFovMax : rmbCfg.FpsFovMax;
            // 光学激活时禁按右键放大：光学期间主相机 fieldOfView 是档位值，若此时记录放大基准会污染 _rmbRestoreFov
            if (!opticalActive && rmbCfg.FpsRmbZoom && rmbCfg.FpsRmbZoomKey != KeyCode.None && Input.GetKeyDown(rmbCfg.FpsRmbZoomKey))
            {
                if (_rmbZoomed)
                {
                    _rmbZoomed = false; // 再按一下：还原放大前的 FOV
                    MoreCameraCore.RequestFov(cm, Mathf.Clamp(_rmbRestoreFov, 0.1f, rmbMax));
                }
                else
                {
                    _rmbZoomed = true;  // 放大：记录按下时的 FOV 为基准
                    _rmbRestoreFov = ReadCurrentMainFov(cm);
                }
            }
            if (_rmbZoomed && rmbCfg.FpsRmbZoom)
                MoreCameraCore.RequestFov(cm, Mathf.Clamp(_rmbRestoreFov / Mathf.Max(1.01f, rmbCfg.FpsRmbZoomFactor), 0.1f, rmbMax));
            else if (_rmbZoomed)
            {
                // 局内关掉右键放大但还处于放大中：还原已放大的 FOV
                _rmbZoomed = false;
                MoreCameraCore.RequestFov(cm, Mathf.Clamp(_rmbRestoreFov, 0.1f, rmbMax));
            }

            MoreCameraDebug.Diag($"Fps: headYaw={MouseLookState.Yaw:F1} headPitch={MouseLookState.Pitch:F1} walk={FirstPersonState.WalkOffset} rmb={_rmbZoomed} fov={_rmbRestoreFov / Mathf.Max(1.01f, rmbCfg.FpsRmbZoomFactor):F1}");
        }

        /// <summary>读当前主相机实际 fieldOfView（右键放大按下那一刻记录基础 FOV，松开还原到它）。</summary>
        private static float ReadCurrentMainFov(CameraManager cm)
        {
            try
            {
                var cur = cm != null ? cm.getCurrentCamera() : null;
                var camC = cur != null ? cur.getCamera() : null;
                if (camC != null) return camC.fieldOfView;
            }
            catch { }
            return MoreCameraConfig.Loaded.FpsFov;
        }

        /// <summary>
        /// 每帧 Update 调用（Driver）：第一人称开启时按住 LeftShift（或 RightShift）+ WASDRF 基于飞机移动观察点。
        /// W/S=前后 A/D=左右 R/F=上下，方向取飞机本地坐标（跟随飞机三轴，含滚转）；速度由 cfg.FpsWalkSpeed（米/秒）。
        /// </summary>
        public static void UpdateWalk()
        {
            if (!FirstPersonState.Active)
            {
                FirstPersonState.WalkOffset = Vector3.zero;
                return;
            }

            // 未按住小键盘 0（NumPad0）不响应（2026-09-06 用户：修饰键改小键盘 0）
            // NumLock 关着时小键盘 0 发的是 Insert（同一物理键），一并认，避免"镜头动不了"。
            if (!MoreCameraConfig.Loaded.CamMoveModifierHeld())
                return;

            var rp = Singleton<RenderPosition>.Instance;
            var host = rp != null ? rp.getSelectedObject() : null;
            if (host == null || host.transform == null) return;

            var cfg = MoreCameraConfig.Loaded;
            Vector3 dir = Vector3.zero;
            if (cfg.FpsWalkForward != KeyCode.None && Input.GetKey(cfg.FpsWalkForward)) dir += Vector3.forward;
            if (cfg.FpsWalkBack != KeyCode.None && Input.GetKey(cfg.FpsWalkBack)) dir -= Vector3.forward;
            if (cfg.FpsWalkLeft != KeyCode.None && Input.GetKey(cfg.FpsWalkLeft)) dir -= Vector3.right;
            if (cfg.FpsWalkRight != KeyCode.None && Input.GetKey(cfg.FpsWalkRight)) dir += Vector3.right;
            if (cfg.FpsWalkUp != KeyCode.None && Input.GetKey(cfg.FpsWalkUp)) dir += Vector3.up;
            if (cfg.FpsWalkDown != KeyCode.None && Input.GetKey(cfg.FpsWalkDown)) dir -= Vector3.up;

            if (dir.sqrMagnitude <= 0f) return;
            dir.Normalize();

            // 飞机本地坐标位移（TransformDirection 含飞机俯仰/偏航/横滚）
            Vector3 worldDelta = host.transform.TransformDirection(dir) * (MoreCameraConfig.Loaded.FpsWalkSpeed * Time.unscaledDeltaTime);
            FirstPersonState.WalkOffset += host.transform.InverseTransformDirection(worldDelta);

            if (MoreCameraDebug.Enabled)
                MoreCameraDebug.Diag($"FpsWalk: dir={dir} offset={FirstPersonState.WalkOffset:F2} speed={MoreCameraConfig.Loaded.FpsWalkSpeed}");
        }

        /// <summary>
        /// 每帧最后（调度链末尾）把座舱相机对齐主相机——主相机此后已被锁定视角 LookAt(A)/
        /// 鼠标旋转/摇杆改过朝向，座舱镜头必须同步最终旋转（"同步旋转座舱镜头"），否则座舱画面与背景撕裂。
        /// </summary>
        public static void SyncCockpitCam(CameraManager cm)
        {
            if (!FirstPersonState.Active || _cockpitCam == null || !_cockpitCam.enabled) return;
            var cur = cm.getCurrentCamera();
            var cam = cur != null ? cur.getCameraTransform() : null;
            if (cam == null) return;
            var rp = Singleton<RenderPosition>.Instance;
            var host = rp != null ? rp.getSelectedObject() : null;
            if (_fpFloating)
            {
                // 浮动机体：座舱相机渲 0 点副本，位置用本地锚（小坐标），旋转/视口仍与主相机一致
                _cockpitCam.transform.position = _fpAnchor;
                _cockpitCam.transform.rotation = cam.rotation;
            }
            else
            {
                _cockpitCam.transform.position = cam.position;
                _cockpitCam.transform.rotation = cam.rotation;
            }
            var mainC = cur.getCamera();
            if (mainC != null)
            {
                _cockpitCam.fieldOfView = mainC.fieldOfView;
                // 同步光影相关设置 → 座舱渲染的飞机光照/阴影与主相机一致
                _cockpitCam.renderingPath = mainC.renderingPath;
                _cockpitCam.allowHDR = mainC.allowHDR;
                _cockpitCam.allowMSAA = mainC.allowMSAA;
                _cockpitCam.allowDynamicResolution = mainC.allowDynamicResolution;
                // 非航空器宿主（船只 / 地面固定单位 / 建筑）：座舱相机除 near/far 外与主相机一致
                //（几何与主相机完全重合；near/far 仍保持座舱贴脸值 0.0001/0.05，船/建筑场景自然不贴脸）
                if (host != null && !(host is Aircraft) && !(host is Helicopter))
                    _cockpitCam.aspect = mainC.aspect;
            }
        }

        /// <summary>
        /// 每帧最后同步中景相机（与主视角一致，仅 near/far 不同）：位置/旋转/FOV/aspect 跟随主相机；
        /// near=座舱far(0.05)、far=1000×near(50)，与座舱相机无缝衔接，clearFlags=Nothing（复用主相机深度，正确遮挡）。
        /// </summary>
        public static void SyncOverviewCam(CameraManager cm)
        {
            if (!FirstPersonState.Active || _overviewCam == null || !_overviewCam.enabled) return;
            var cur = cm.getCurrentCamera();
            var cam = cur != null ? cur.getCameraTransform() : null;
            if (cam == null) return;
            if (_fpFloating)
            {
                // 浮动机体：中景相机渲 0 点副本，位置用本地锚，与主相机世界层投影逐像素一致
                _overviewCam.transform.position = _fpAnchor;
                _overviewCam.transform.rotation = cam.rotation;
            }
            else
            {
                _overviewCam.transform.position = cam.position;
                _overviewCam.transform.rotation = cam.rotation;
            }
            var mainC = cur.getCamera();
            if (mainC != null)
            {
                _overviewCam.fieldOfView = mainC.fieldOfView;
                _overviewCam.aspect = mainC.aspect;                    // 与主视角纵横比一致（画面几何完全重合）
                _overviewCam.nearClipPlane = _cockpitCam != null ? _cockpitCam.farClipPlane : mainC.nearClipPlane; // near=座舱far(0.05)
                _overviewCam.farClipPlane = _overviewCam.nearClipPlane * 1000f; // far=1000×near（保深度精度）
            }
        }

        /// <summary>中景相机渲染前强制同步到主相机最终位置（消除 LateUpdate 后主相机被游戏改动的时序偏差）。</summary>
        private static void SyncOverviewPreRender(Camera c)
        {
            if (c != _overviewCam) return;   // 静态事件对所有相机触发，只处理本相机
            var cm = Singleton<CameraManager>.Instance;
            var cur = cm != null ? cm.getCurrentCamera() : null;
            var cam = cur != null ? cur.getCameraTransform() : null;
            var mainC = cur != null ? cur.getCamera() : null;
            if (cam == null || mainC == null) return;
            c.transform.position = _fpFloating ? _fpAnchor : cam.position;   // 浮动机体：中景相机锚到本地小坐标
            c.transform.rotation = cam.rotation;
            c.fieldOfView = mainC.fieldOfView;
            c.aspect = mainC.aspect;
            c.nearClipPlane = _cockpitCam != null ? _cockpitCam.farClipPlane : mainC.nearClipPlane; // near=座舱far(0.05)
            c.farClipPlane = c.nearClipPlane * 1000f;
        }

        /// <summary>
        /// 构建浮动机体副本树：把宿主 transform 树（含 inactive 层级）镜像成同构副本树放 0 点附近，
        /// 渲 30 层副本；真实机体 renderer 禁用（记录原始 enabled，退出恢复）。此后每帧由 UpdateFloatingHost
        /// 逐节点拷贝 local transform（含旋翼/襟翼/起落架/损坏网格切换的动画驱动）与 active。
        /// 注：本方法可被重建（投放/加挂后 renderer 数变化）再次调用——重建只销毁旧副本，不重复禁用真实 renderer。
        /// </summary>
        private static void BuildFloatingBody(ObjectBase host)
        {
            DestroyFloatingCopy();

            var rootGO = new GameObject("PN_MoreCameraFpBody");
            rootGO.layer = CockpitLayer;
            var rootT = rootGO.transform;
            rootT.SetParent(null, false);
            rootT.position = Vector3.zero;
            rootT.rotation = host.transform.rotation;
            rootT.localScale = host.transform.localScale;

            _fpPairs.Clear();
            foreach (Transform child in host.transform)   // 主机身段都是 host 直接/深层子节点
                BuildNode(child, rootT);
            _fpRoot = rootGO;

            // 真实机体 renderer 禁用（仅首次建树时；重建不重复记录以免覆盖原始 enabled 快照）。
            // 每（重）建都以当前真实 renderer 集合为准更新 _fpRendererCount——若只在首次记录，
            // 重建后计数仍是旧值，会每 0.5s 误判"又变化"而无限反复重建副本。
            if (_fpRealDisabled.Count == 0)
            {
                Renderer[] init = host.transform.GetComponentsInChildren<Renderer>(true);
                foreach (Renderer r in init)
                {
                    if (r == null) continue;
                    _fpRealDisabled.Add((r, r.enabled));
                    r.enabled = false;
                }
                _fpRendererCount = init.Length;
            }
            else
            {
                Renderer[] cur = host.transform.GetComponentsInChildren<Renderer>(true);
                int rc = 0;
                foreach (Renderer r in cur) if (r != null) rc++;
                _fpRendererCount = rc;
            }
            _fpRebuildTime = Time.realtimeSinceStartup + 0.5f;
            MoreCameraDebug.Info($"MoreCamera: 浮动机体副本已建 节点={_fpPairs.Count} renderer={_fpRendererCount} 根={rootGO.name}");
        }

        /// <summary>递归镜像一个宿主节点到副本（同构 transform + 若含 MeshRenderer 则共享 sharedMesh/sharedMaterial）。</summary>
        private static void BuildNode(Transform orig, Transform parent)
        {
            foreach (Transform child in orig)
            {
                var go = new GameObject(child.name + "_fp");
                go.layer = CockpitLayer;
                var t = go.transform;
                t.SetParent(parent, false);
                t.localPosition = child.localPosition;
                t.localRotation = child.localRotation;
                t.localScale = child.localScale;
                go.SetActive(child.gameObject.activeSelf);
                _fpPairs.Add((child, t));

                // 只镜像 MeshRenderer（Sea Power 机体为纯静态 MeshFilter/MeshRenderer 层级，无蒙皮）
                var mr = child.GetComponent<MeshRenderer>();
                if (mr != null)
                {
                    var mf = child.GetComponent<MeshFilter>();
                    if (mf != null && mf.sharedMesh != null)
                    {
                        var cmf = go.AddComponent<MeshFilter>();
                        cmf.sharedMesh = mf.sharedMesh;
                        var cmr = go.AddComponent<MeshRenderer>();
                        cmr.sharedMaterials = mr.sharedMaterials;
                        cmr.enabled = RealRendererVisible(mr);    // 真实可能已被本 mod 禁用（重建时），取禁用前可见性快照
                        cmr.shadowCastingMode = mr.shadowCastingMode;
                        cmr.receiveShadows = mr.receiveShadows;
                    }
                }
                BuildNode(child, t);
            }
        }

        /// <summary>
        /// 真实 renderer 的"应显示"状态：浮动机体开启时真实 renderer 已被全部禁用（enabled=false），
        /// 重建副本树时若直接拷贝 mr.enabled，新副本会全部不渲染 → 整架飞机消失（发射导弹/投放致
        /// renderer 数变化触发重建后）。命中禁用快照（_fpRealDisabled）的取快照的原始 enabled；
        /// 未命中（首次建树真实尚未禁用、或重建时新增的挂载 renderer）取当前 enabled。
        /// </summary>
        private static bool RealRendererVisible(Renderer mr)
        {
            for (int i = 0; i < _fpRealDisabled.Count; i++)
                if (_fpRealDisabled[i].r == mr) return _fpRealDisabled[i].en;
            return mr.enabled;
        }

        /// <summary>
        /// 每帧（宿主有效时）：副本根随宿主姿态/缩放；逐节点同步 local transform 与 active（渲染几何 = 宿主相对本地的
        /// 结构 + 全部可动件动画）；间隔检测宿主 renderer 集合数量，投放/加挂/部件增删时重建镜像。
        /// </summary>
        private static void UpdateFloatingHost(ObjectBase host)
        {
            if (_fpRoot == null || host.transform == null) return;
            Transform rootT = _fpRoot.transform;
            rootT.rotation = host.transform.rotation;   // 姿态随动（四元数无量纲，无大坐标精度问题）
            rootT.localScale = host.transform.localScale;

            // 重建检测：真实 renderer 集合变化（挂弹分离/投放/损坏切换新增等）→ 重建镜像
            if (Time.realtimeSinceStartup >= _fpRebuildTime)
            {
                _fpRebuildTime = Time.realtimeSinceStartup + 0.5f;
                Renderer[] rs = host.transform.GetComponentsInChildren<Renderer>(true);
                int n = 0;
                foreach (Renderer r in rs) if (r != null) n++;
                if (n != _fpRendererCount)
                {
                    MoreCameraDebug.Info($"MoreCamera: 浮动机体重建（renderer {_fpRendererCount}→{n}）");
                    BuildFloatingBody(host);
                    return;
                }
            }

            for (int i = 0; i < _fpPairs.Count; i++)
            {
                var p = _fpPairs[i];
                if (p.orig == null || p.copy == null) continue;
                p.copy.localPosition = p.orig.localPosition;
                p.copy.localRotation = p.orig.localRotation;
                p.copy.localScale = p.orig.localScale;
                if (p.copy.gameObject.activeSelf != p.orig.gameObject.activeSelf)
                    p.copy.gameObject.SetActive(p.orig.gameObject.activeSelf);
            }
        }

        /// <summary>销毁副本树（重建与退出共用；重建时不清真实 renderer 禁用记录）。</summary>
        private static void DestroyFloatingCopy()
        {
            _fpPairs.Clear();
            if (_fpRoot != null) { UnityEngine.Object.Destroy(_fpRoot); _fpRoot = null; }
        }

        /// <summary>退出浮动路径：恢复真实 renderer enabled，销毁副本树。</summary>
        private static void DestroyFloatingBody()
        {
            foreach (var s in _fpRealDisabled)
                if (s.r != null) s.r.enabled = s.en;
            _fpRealDisabled.Clear();
            DestroyFloatingCopy();
        }

        /// <summary>
        /// 座舱/中景相机整体开关：浮动机体的 30 层副本靠这两台渲。光学镜头开启时原版只藏真实机体
        /// （_visibleObjectsParent），管不到 FP 副本——要藏住副本须临时关掉这两台，退出光学再恢复。
        /// 只在第一人称激活时允许开，避免 FP 未开时误启用。
        /// </summary>
        internal static void SetAuxCamerasEnabled(bool on)
        {
            bool active = on && FirstPersonState.Active;
            if (_cockpitCam != null) _cockpitCam.enabled = active;
            if (_overviewCam != null) _overviewCam.enabled = active;
        }

        /// <summary>
        /// 光学镜头稳定器（惯性定轴）：第一人称 + 光学镜头激活时，镜头方向在世界空间定轴——
        /// 机体滚转/俯仰/机动不带动画面（真实吊舱/光电转塔式稳定），只由鼠标扫视改变方向。
        /// 用法：在调度链末尾（MouseLook/摇杆已更新 Yaw/Pitch 后）逐帧调用，覆盖主相机最终旋转。
        /// 实现：把 MouseLook Yaw/Pitch 的每帧增量，绕当前稳定朝向自己的 up/right 轴累积成 _optStabRot
        /// （Yaw/Pitch 仍是"相对宿主的头部角"，机体一动它不变 → 画面不随机体转；增量即扫视）。
        /// </summary>
        internal static void ApplyOpticalStabilizer(CameraManager cm)
        {
            if (!FirstPersonState.Active) { _optStabActive = false; return; }
            var cfg = MoreCameraConfig.Loaded;
            bool optical;
            // 光学镜头 + 锁定视角同时开启（2026-09-05）：稳定器让位，视线由锁定接管（锁 A，机体轴，
            // 见 MoreCameraCore.ApplyOverride 第一人称分支）——光学画面持续跟随锁定目标而非世界定轴自由扫视；
            // 方向继承由锁定的入场平滑（LockSmooth）/退出继承（SyncFpHeadFromCamera）承担，进出光学不跳变。
            // 无锁定时维持稳定器行为（真实光电转塔式：机体机动不带动画面，仅鼠标扫视改变方向）。
            try { optical = cfg.FpsOpticalStab && !MoreCameraState.IsActive && CameraOpticalAnyMode.IsOpticalActive(cm); }
            catch { optical = false; }

            var cur = cm != null ? cm.getCurrentCamera() : null;
            var cam = cur != null ? cur.getCameraTransform() : null;
            if (cam == null) { _optStabActive = false; return; }

            if (!optical)
            {
                _optStabActive = false;
                return;
            }

            if (!_optStabActive)
            {
                // 进入稳定：从当前（光学）朝向起、不跳；并记下此刻 Yaw/Pitch 作为增量基准（本帧输入不再叠加）
                _optStabActive = true;
                _optStabRot = cam.rotation;
                _optStabPrevYaw = MouseLookState.Yaw;
                _optStabPrevPitch = MouseLookState.Pitch;
                return;
            }

            // 扫视增量 = 头部角每帧变化（机体转动不改这两个值 → 画面稳定；只有鼠标扫视/回中等改它们）
            float dYaw = MouseLookState.Yaw - _optStabPrevYaw;
            float dPitch = MouseLookState.Pitch - _optStabPrevPitch;
            _optStabPrevYaw = MouseLookState.Yaw;
            _optStabPrevPitch = MouseLookState.Pitch;

            if (Mathf.Abs(dYaw) < 0.0005f && Mathf.Abs(dPitch) < 0.0005f)
            {
                cam.rotation = _optStabRot; // 无输入：保持定轴（机体再动画面也不转）
                return;
            }

            Vector3 f = _optStabRot * Vector3.forward;
            Vector3 up = _optStabRot * Vector3.up;
            Vector3 right = _optStabRot * Vector3.right;

            // 俯仰限幅（避免接近垂直时 up/right 退化）。方向与 FP 一致：
            //  原版 Pitch 关系 仰角(asin f.y)≈−Pitch，正 Pitch=看下；鼠标上移 → Pitch 减小 → 仰角应增大。
            //  期望仰角 targetE = E0 − dPitch（dPitch 负=鼠标上=仰角增），绕 right 角 a = E0 − targetE（正=向下）。
            float E0 = Mathf.Asin(Mathf.Clamp(f.y, -1f, 1f)) * Mathf.Rad2Deg;
            float targetE = Mathf.Clamp(E0 - dPitch, -85f, 85f);
            float a = E0 - targetE;

            _optStabRot = Quaternion.AngleAxis(dYaw, up) * Quaternion.AngleAxis(a, right) * _optStabRot;
            cam.rotation = _optStabRot;
        }

        /// <summary>创建座舱相机（独立，只渲染飞机层，near/far 压小，Depth 叠加）。</summary>
        private static void EnsureCockpitCam(Camera main)
        {
            if (_cockpitCam == null)
            {
                var go = new GameObject("PN_MoreCameraCockpit");
                _cockpitCam = go.AddComponent<Camera>();
                _cockpitCam.clearFlags = CameraClearFlags.Depth;   // 叠加在主画面上
                _cockpitCam.cullingMask = 1 << CockpitLayer;       // 只渲染飞机自身层
                _cockpitCam.nearClipPlane = 0.0001f;
                _cockpitCam.farClipPlane = 0.05f;                  // 贴脸看飞机自身，far/near=500
                _cockpitCam.depth = 20f;                           // 置于最上层（主相机0 < 中景5 < 座舱20）
            }
            _cockpitCam.enabled = true;
            if (main != null)
            {
                _cockpitCam.transform.position = main.transform.position;
                _cockpitCam.transform.rotation = main.transform.rotation;
                _cockpitCam.fieldOfView = main.fieldOfView;
            }
        }

        /// <summary>
        /// 创建中景相机（船/飞机层，与主视角一致仅 near/far 不同）：
        /// 位置/旋转/FOV/aspect 跟随主相机（画面几何完全重合），clearFlags=Nothing（复用主相机深度，正确遮挡），
        /// near=座舱相机 far(0.05)（无缝衔接）、far=1000×near(50)。渲染顺序：主相机(0) → 中景(5) → 座舱(10)。
        /// </summary>
        private static void EnsureOverviewCam(Camera main)
        {
            if (_overviewCam == null)
            {
                var go = new GameObject("PN_MoreCameraOverview");
                _overviewCam = go.AddComponent<Camera>();
                _overviewCam.clearFlags = CameraClearFlags.Nothing; // 复用主相机深度 → 船/飞机与海面/世界正确遮挡
                _overviewCam.cullingMask = 1 << CockpitLayer;       // 只渲染飞机自身层
                _overviewCam.depth = 5f;                            // 主相机之上、座舱相机(10)之下
                Camera.onPreRender += SyncOverviewPreRender;  // 渲染前强制同步，消除与主相机（海面）的时序偏差
            }
            _overviewCam.enabled = true;
            if (main != null)
            {
                _overviewCam.transform.position = main.transform.position;
                _overviewCam.transform.rotation = main.transform.rotation;
                _overviewCam.fieldOfView = main.fieldOfView;
                _overviewCam.aspect = main.aspect;                  // 与主视角纵横比一致
                _overviewCam.nearClipPlane = _cockpitCam != null ? _cockpitCam.farClipPlane : main.nearClipPlane; // near=座舱far(0.05)，无缝衔接
                _overviewCam.farClipPlane = _overviewCam.nearClipPlane * 1000f; // far=1000×near（0.05→50），保深度精度
            }
        }

        /// <summary>把物体及其子物体设到指定层，并记录原层（退出恢复用）。</summary>
        private static void SetLayerRecursively(Transform t, int layer, List<(GameObject, int)> saved)
        {
            if (t == null) return;
            saved.Add((t.gameObject, t.gameObject.layer));
            t.gameObject.layer = layer;
            foreach (Transform c in t)
                SetLayerRecursively(c, layer, saved);
        }

        private static void RestoreLayers()
        {
            foreach (var s in _savedLayers)
                if (s.go != null) s.go.layer = s.layer;
            _savedLayers.Clear();
        }

        /// <summary>
        /// 第一人称激活时隐藏座舱内挡视线的子模型（默认飞行员 pilot）：递归隐藏宿主(飞机/直升机)下
        /// 名字"包含" cfg.FpsHidePilotNames 任一名字的子物体（SetActive(false)），退出时恢复。
        /// 参考飞机 ini 的 [pilot] 段（Mesh=pilot 部件经 LoadSubmodel 加载为飞机模型子节点）。
        /// </summary>
        private static void HidePilotSubmodels(ObjectBase host)
        {
            _hiddenSubmodels.Clear();
            try
            {
                var cfg = MoreCameraConfig.Loaded;
                if (!FirstPersonState.HidePilot) return;                   // 局内开关关 → 不隐藏
                if (!(host is Aircraft) && !(host is Helicopter)) return;  // 只对飞行器（座舱有人）生效
                string[] raw = cfg.FpsHidePilotNames.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
                if (raw.Length == 0) return;

                string[] names = new string[raw.Length];
                for (int i = 0; i < raw.Length; i++) names[i] = raw[i].Trim().ToLowerInvariant();

                Transform[] all = host.GetComponentsInChildren<Transform>(true);
                foreach (Transform t in all)
                {
                    if (t == null || !t.gameObject.activeSelf) continue;   // 只隐藏本处于激活的节点
                    string n = t.name.ToLowerInvariant();
                    bool hit = false;
                    foreach (string nm in names)
                        if (nm.Length > 0 && n.IndexOf(nm, StringComparison.Ordinal) >= 0) { hit = true; break; }
                    if (!hit) continue;
                    _hiddenSubmodels.Add(t.gameObject);
                    t.gameObject.SetActive(false);
                }
                if (_hiddenSubmodels.Count > 0)
                    MoreCameraDebug.Info($"MoreCamera: 第一人称隐藏 {_hiddenSubmodels.Count} 个子模型（{cfg.FpsHidePilotNames}）");
            }
            catch (Exception e)
            {
                MoreCameraDebug.Info("MoreCamera: 隐藏飞行员子模型异常: " + e);
            }
        }

        /// <summary>第一人称隐藏飞行员局内开关（面板调用）：改了立即生效——开着且已开启第一人称则当场隐藏，关则当场恢复；未开第一人称则下次开启生效。</summary>
        public static void SetHidePilot(bool on)
        {
            FirstPersonState.HidePilot = on;
            MoreCameraDebug.Info("MoreCamera: 第一人称隐藏飞行员子模型 " + (on ? "开" : "关"));
            if (!FirstPersonState.Active) return; // 未开第一人称：开关状态留到开启时用

            var rp = Singleton<RenderPosition>.Instance;
            var host = rp != null ? rp.getSelectedObject() : null;
            if (host == null || host.transform == null) return;
            if (on) HidePilotSubmodels(host);
            else RestorePilotSubmodels();
        }

        /// <summary>退出第一人称时恢复被隐藏的飞行员等子模型（对象可能已销毁，空判断跳过）。</summary>
        private static void RestorePilotSubmodels()
        {
            foreach (GameObject go in _hiddenSubmodels)
            {
                try { if (go != null) go.SetActive(true); }
                catch (Exception e) { MoreCameraDebug.Info("MoreCamera: 恢复飞行员子模型异常: " + e); }
            }
            _hiddenSubmodels.Clear();
        }

        /// <summary>
        /// 读取宿主单位（飞机/直升机）ini 的 [MoreCamera] FirstPersonReferencePoint=x,y,z；
        /// 没有该配置则返回全局 FpsEyeOffset。
        /// </summary>
        private static Vector3 GetEyeOffset(ObjectBase host)
        {
            var cfg = MoreCameraConfig.Loaded;
            if (host is Aircraft || host is Helicopter)
            {
                try
                {
                    string iniName = ObjectIniNameField != null ? ObjectIniNameField.GetValue(host) as string : null;
                    if (!string.IsNullOrEmpty(iniName))
                    {
                        foreach (var dir in FileManager.Instance.Directories)
                        {
                            string path = Path.Combine(dir.DirectoryInfo.FullName, "aircraft", iniName + ".ini");
                            if (!File.Exists(path)) continue;
                            // 0.9.0：绝对路径 4 参重载被删，改走 (rootPath, name) 重载
                            var ini = Utils.openIniFile(Path.GetDirectoryName(path), Path.GetFileName(path), false, false);
                            if (ini == null || !ini.doesSectionExist("MoreCamera")) break;
                            if (ini.doesKeyExist("MoreCamera", "FirstPersonReferencePoint"))
                            {
                                string s = ini.readValue("MoreCamera", "FirstPersonReferencePoint", "", false).Trim();
                                string[] parts = s.Split(',');
                                if (parts.Length == 3
                                    && float.TryParse(parts[0].Trim(), out float x)
                                    && float.TryParse(parts[1].Trim(), out float y)
                                    && float.TryParse(parts[2].Trim(), out float z))
                                {
                                    MoreCameraDebug.Diag("Fps: 读到 FirstPersonReferencePoint = " + s);
                                    return new Vector3(x, y, z);
                                }
                            }
                            break;
                        }
                    }
                }
                catch (Exception e)
                {
                    MoreCameraDebug.Info("MoreCamera: 读取 FirstPersonReferencePoint 异常: " + e);
                }
            }
            return cfg.FpsEyeOffset;
        }
    }
}
