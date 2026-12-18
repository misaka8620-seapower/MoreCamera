using System;
using System.Reflection;
using System.Text;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace MoreCameraMod
{
    /// <summary>
    /// 锁定视角核心逻辑（叠加模式）：叠加在原版 F1/F2 上，不切换模式。
    /// 摄像机位置完全由原版控制（F1 跟随单位 + 中心点移动，F2 自由位置）；
    /// mod 每帧把摄像机视觉方向锁定到 A（LookAt），并让滚轮控制 FOV 缩放。
    /// </summary>
    internal static class MoreCameraCore
    {
        private static readonly FieldInfo ParticleCameraField = AccessTools.Field(typeof(CameraManager), "_particleCamera");

        // ---- 3PAC 锁定目标同步：读 _3PAC.TargetLock.CurrentTarget，3PAC 锁定时同步为视线目标 A。
        // 解析改为惰性一次性：进关卡 / 首次开启第一人称时由 EnsurePacCompat → ResolvePacTargetLockIfNeeded 完成，
        // 用 PacType 按已加载程序集反射（不装 3PAC 不触发 TypeByName 的 Warning，也不每秒空转）。----
        private static PropertyInfo _pacTargetProp;     // _3PAC.TargetLock.CurrentTarget（ready 时非空）
        private static bool _pacTargetTried;            // 解析是否已尝试（无论成败只试一次）
        private static bool _pacTargetReady;            // CurrentTarget 属性已解析成功，可每帧读取
        private static ObjectBase _lastSyncedPacTarget; // 上次同步的 3PAC 目标（变化才写 A + 记日志）

        /// <summary>
        /// 写相机 FOV。锁定/第一人称激活时：
        /// ① 置 OverrideFOV=true —— 游戏各相机的距离自适应 FOV 写入（FollowBehindCamera.setWantedDistance
        ///    每帧 `_currentFOV = _minFOV + 归一化距离×_rangeFOV` 后 SmoothStep 写相机，但写前有
        ///    `if (OverrideFOV) return` 检查）会全部跳过，mod 直写才不被下一帧覆盖（这是"无法放大"的根因）；
        /// ② 直写当前活动相机 + 粒子相机 fieldOfView（绕过 CameraFOV 属性对 OverrideFOV 的依赖）。
        /// 非 mod 模式走原版 CameraFOV 属性。mod 模式全部退出时需调 ReleaseFovOverride() 恢复 OverrideFOV=false。
        /// </summary>
        public static void ApplyFov(CameraManager cm, float fov)
        {
            // 光学设备（望远镜/潜望镜）激活：FOV 归设备自己的档位（ApplyOpticalFOV 按 OpticalViewProfile.FOVs
            // 写 CameraFOV/相机），本 mod 一律不直写、也不动 OverrideFOV——其余（位姿/锁定等）照旧。
            if (CameraOpticalAnyMode.IsOpticalActive(cm)) return;
            if (MoreCameraState.IsActive || FirstPersonState.Active)
            {
                try
                {
                    cm.OverrideFOV = true; // 关键：跳过游戏距离自适应 FOV 写入
                    var cur = cm.getCurrentCamera();
                    if (cur != null)
                    {
                        var cam = cur.getCamera();
                        if (cam != null) cam.fieldOfView = fov;
                    }
                    var pc = ParticleCameraField != null ? ParticleCameraField.GetValue(cm) as Camera : null;
                    if (pc != null) pc.fieldOfView = fov;
                }
                catch (Exception e)
                {
                    MoreCameraDebug.Info("MoreCamera: ApplyFov 异常: " + e);
                }
            }
            else
            {
                cm.CameraFOV = fov;
            }
        }

        // ---- 滚轮/自动 FOV 平滑 + 惯性（2026-09-01）----
        private static bool _fovSmoothActive;
        private static float _fovSmoothCurrent;
        private static float _fovSmoothTarget;
        private static float _fovVel; // FOV 变化速度（惯性，度/秒）

        // ---- 光学镜头 FOV 记录/还原（2026-09-04 起）：mod 模式(锁定/第一人称)激活期间，打开光学镜头前记录
        // 接管状态与 FOV，退出光学后按需还原。2026-09-05 修正"退出光学后放大缩小震荡"：
        // 只在"开光学前 mod 正接管 FOV（滚轮/自动 FOV 驱动中）"才由本 mod 还原；开光学前若本来就交原版
        // 距离自适应，退出后也交还原版（原版 EndOpticalView 会还原它自己保存的光学前 FOV），
        // 不在退出时强行建立接管 → 避免 mod 写固定 FOV 与原版自适应每帧冲突造成缩放震荡。----
        private static bool _optWasActive;    // 上帧光学镜头是否激活
        private static bool _preOpticalOwning; // 打开光学镜头前 mod 是否正接管 FOV（决定退出是否需还原）
        private static float _preOpticalFov;   // 打开光学镜头前的 mod 接管 FOV（接管中才有效，退出还原用）

        /// <summary>请求滚轮/自动 FOV 平滑到目标（首次从当前主相机实际 FOV 起步，兼容 3PAC 直写 fieldOfView）。</summary>
        public static void RequestFov(CameraManager cm, float target)
        {
            // 光学设备（望远镜/潜望镜）激活期间冻结 FOV 接管：不接收任何缩放/自动 FOV 请求，current/target/active
            // 保持进入光学前的原值——否则 autoFov 每帧会把 current 重读成光学档位 FOV，退出光学后缩放错乱/震荡
            //（2026-09-05 用户反馈"退出光学后放大缩小震荡"）。FOV 在光学期间由设备档位管理（ApplyFov 也不写）。
            if (CameraOpticalAnyMode.IsOpticalActive(cm)) return;
            if (!_fovSmoothActive)
                _fovSmoothCurrent = ReadMainFov(cm);
            _fovSmoothTarget = target;
            _fovSmoothActive = true;   // 接管 FOV：此后持续写我们的值，直到 mod 模式退出
        }

        /// <summary>读当前主相机实际 fieldOfView（3PAC 等直写 fieldOfView 时 CameraFOV 可能是旧的）。</summary>
        private static float ReadMainFov(CameraManager cm)
        {
            try
            {
                var cur = cm.getCurrentCamera();
                var cam = cur != null ? cur.getCamera() : null;
                if (cam != null) return cam.fieldOfView;
            }
            catch { }
            return cm.CameraFOV;
        }

        /// <summary>
        /// 每帧平滑步进（OnLateUpdate Postfix 调度链末尾调用）：mod 激活时用弹簧模型驱动 FOV——
        /// 速度向"目标弹簧力"靠拢（Lerp 混合，不能突跳=惯性），位置积分；滚轮停止后速度衰减滑行软停。
        /// </summary>
        public static void FovSmoothStep(CameraManager cm)
        {
            // 光学设备激活：冻结接管状态（不清 current/target/active）——本帧不续写、FOV 由设备档位管理；
            // 保留进入光学前的接管状态，退出光学后无缝续接（配合 RequestFov 的光学冻结，杜绝光学档位 FOV
            // 污染 current / 反复重读造成的缩放震荡，2026-09-05）。
            if (CameraOpticalAnyMode.IsOpticalActive(cm)) return;
            if (!MoreCameraState.IsActive && !FirstPersonState.Active)
            {
                _fovSmoothActive = false; // mod 模式退出，清平滑状态
                _fovVel = 0f;
                return;
            }
            if (!_fovSmoothActive) return;
            var cfg = MoreCameraConfig.Loaded;
            float dt = Mathf.Max(0.0001f, Time.unscaledDeltaTime);
            // 目标弹簧力：越接近目标越慢（平滑收敛）
            float desiredVel = (_fovSmoothTarget - _fovSmoothCurrent) * cfg.FovSmoothSpeed;
            // 惯性：速度按比例向 desiredVel 靠拢（值小→速度变化慢→滑行远）
            _fovVel = Mathf.Lerp(_fovVel, desiredVel, cfg.FovSmoothInertia);
            _fovSmoothCurrent += _fovVel * dt;
            ApplyFov(cm, _fovSmoothCurrent);
            // 到位：停住但保持接管（不再把 _fovSmoothActive 置 false）——接管后 FOV 归 mod，
            // 每帧续写同一值直到 mod 模式退出，防 3PAC 等每帧覆盖回跳（否则滚轮被锁）
            if (Mathf.Abs(_fovSmoothCurrent - _fovSmoothTarget) < 0.005f && Mathf.Abs(_fovVel) < 0.05f)
            {
                _fovSmoothCurrent = _fovSmoothTarget;
                _fovVel = 0f;
            }
        }

        /// <summary>
        /// 光学镜头 FOV 记录/还原（调度链 FovSmoothStep 前调用，含光学开/关过渡检测）：
        /// 普通（非光学）帧持续记录"此刻 mod 是否正接管 FOV"（_preOpticalOwning，开光学前一帧即真实开光学前
        /// 状态；接管中另存当前接管 FOV 值）。检测到退出光学且 mod 仍激活时：开光学前接管中 → RequestFov
        /// 还原回 _preOpticalFov；开光学前本就没接管（原版距离自适应）→ 不新立接管、交还原版自己恢复。
        /// 配合 RequestFov/FovSmoothStep 的光学冻结，保证退出光学后 mod 的 FOV 接管状态与开光学前完全一致。
        /// </summary>
        public static void HandleOpticalFov(CameraManager cm)
        {
            try
            {
                bool mod = MoreCameraState.IsActive || FirstPersonState.Active;
                bool opt = CameraOpticalAnyMode.IsOpticalActive(cm);
                bool exited = !opt && _optWasActive; // 本帧刚退出光学
                if (!opt && !exited)
                {
                    // 普通（非光学）帧：记录开光学前的"接管状态"（每帧刷新，避免遗留旧值）；
                    // 接管中再把当前接管 FOV 存为还原基准。
                    _preOpticalOwning = mod && _fovSmoothActive;
                    if (_preOpticalOwning)
                        _preOpticalFov = _fovSmoothCurrent;
                }
                else if (exited)
                {
                    // 退出光学：开光学前 mod 正接管（滚轮/自动 FOV）→ 还原回接管 FOV（mod 继续接管）；
                    // 开光学前未接管（原版距离自适应）→ mod 不新立接管，交还原版 EndOpticalView 恢复它自己
                    // 保存的光学前 FOV——若在此强行接管写固定值，会与原版自适应每帧冲突 → 缩放震荡（2026-09-05）。
                    if (mod && _preOpticalOwning)
                        RequestFov(cm, _preOpticalFov);
                    else if (mod)
                        _fovSmoothActive = false; // 保险：确保光学期间未因冻结被意外留下接管
                }
                _optWasActive = opt;
            }
            catch (Exception e)
            {
                MoreCameraDebug.Info("MoreCamera: 光学镜头 FOV 记录/还原异常: " + e);
            }
        }

        /// <summary>mod 模式（锁定/第一人称）全部退出时恢复 OverrideFOV=false，交还游戏 FOV 管理。</summary>
        public static void ReleaseFovOverride()
        {
            if (MoreCameraState.IsActive || FirstPersonState.Active) return; // 另一个 mod 模式还激活，不恢复
            try
            {
                var cm = Camera();
                if (cm != null) cm.OverrideFOV = false;
            }
            catch (Exception e)
            {
                MoreCameraDebug.Info("MoreCamera: ReleaseFovOverride 异常: " + e);
            }
        }

        public static CameraManager Camera()
        {
            return Singleton<CameraManager>.Instance;
        }

        /// <summary>当前是否已接管 FOV（mod 模式激活 + 已滚轮/自动请求过）。</summary>
        public static bool IsOwningFov
        {
            get { return (MoreCameraState.IsActive || FirstPersonState.Active) && _fovSmoothActive; }
        }

        /// <summary>接管中的 FOV 值（set_fieldOfView 拦截时用于覆盖任何外部写入）。</summary>
        public static float OwnedFov
        {
            get { return _fovSmoothCurrent; }
        }

        /// <summary>判断某 Camera 是否 = 接管模式针对的当前主相机。</summary>
        public static bool IsFovOwnerCamera(Camera c)
        {
            if (!IsOwningFov || c == null) return false;
            var cm = Camera();
            if (cm == null) return false;
            var cur = cm.getCurrentCamera();
            if (cur == null) return false;
            var main = cur.getCamera();
            return main != null && ReferenceEquals(c, main);
        }

        /// <summary>
        /// 接管期间把当前主相机 FOV 写回我们的值（供 3PAC UpdateCamera 的紧随 postfix 调用；
        /// 也可做其他兜底）。全 null 保护：关卡退出/CameraManager 未就绪时安全返回。
        /// </summary>
        public static void ApplyOwnedFov()
        {
            try
            {
                if (!IsOwningFov) return;
                var cm = Camera();
                if (cm == null) return;
                var cur = cm.getCurrentCamera();
                if (cur == null) return;
                var main = cur.getCamera();
                if (main == null) return;
                main.fieldOfView = OwnedFov;
            }
            catch (Exception e)
            {
                MoreCameraDebug.Info("MoreCamera: ApplyOwnedFov 异常: " + e);
            }
        }

        public static RenderPosition Render()
        {
            return Singleton<RenderPosition>.Instance;
        }

        /// <summary>当前选中单位（摄像机 pivot）。</summary>
        public static ObjectBase GetSelected()
        {
            var rp = Render();
            return rp != null ? rp.getSelectedObject() : null;
        }

        /// <summary>把当前选中设为视线目标 A（面板调用）。</summary>
        public static void SetAFromSelection()
        {
            var sel = GetSelected();
            if (sel == null)
            {
                MoreCameraDebug.Info("MoreCamera: 无选中单位，无法设 A");
                return;
            }
            MoreCameraState.A = sel;
            MoreCameraDebug.Info("MoreCamera: 视线目标 A = " + Describe(sel));
        }

        /// <summary>开启锁定视角（叠加）。要求已设 A，否则提示。</summary>
        public static bool Enter()
        {
            if (MoreCameraState.IsActive) return false;
            var a = MoreCameraState.A;
            if (a == null)
            {
                MoreCameraDebug.Info("MoreCamera: 请先设置视线目标 A");
                return false;
            }
            MoreCameraState.IsActive = true;
            _enterAnim = true; _animInit = false; _animTime = 0f; // 下次 ApplyOverride：从当前视角做一次性入场柔转（转锁定目标）

            // 进入即设 FOV 参考（当前 FOV + 当前距离），之后按距离自动保持目标角大小。
            // 光学镜头激活时跳过：此刻 CameraFOV 是光学档位值（极小），拿它当自动 FOV 参考会在退出光学后
            // 让 FOV 目标错乱（"光学里开锁定→退出后缩放震荡/异常"，2026-09-05）。非光学开锁仍正常设参考。
            var cm = Camera();
            if (cm != null && !CameraOpticalAnyMode.IsOpticalActive(cm))
            {
                MoreCameraState.HasFovRef = true;
                MoreCameraState.RefFov = cm.CameraFOV;
                MoreCameraState.RefDistance = Mathf.Max(0.001f, Vector3.Distance(cm.getCameraUnityPosition(), a.getUnityPosition()));
            }

            MoreCameraDebug.Info("MoreCamera: 开启锁定视角（叠加），A = " + Describe(a));
            return true;
        }

        /// <summary>关闭锁定视角（恢复原版视觉方向）。</summary>
        public static void Exit()
        {
            MoreCameraState.IsActive = false;
            MoreCameraState.HasFovRef = false;
            ReleaseFovOverride();
            MoreCameraDebug.Info("MoreCamera: 关闭锁定视角");
        }

        /// <summary>切换自动 FOV 局内开关（面板调用）。</summary>
        public static void ToggleAutoFov()
        {
            MoreCameraState.AutoFov = !MoreCameraState.AutoFov;
            MoreCameraDebug.Info("MoreCamera: 自动 FOV " + (MoreCameraState.AutoFov ? "开" : "关"));
        }

        /// <summary>锁定视角开/关切换（快捷键调用）。</summary>
        public static void ToggleLock()
        {
            if (MoreCameraState.IsActive) Exit();
            else Enter();
        }

        // ---- 随机漂移（2026-09-02）：仍锁定 A，但中心点在目标附近平滑随机漂移 ----
        private static float _driftClock; // 漂移噪声时钟（秒 × 有效漂移速度）
        private static float _lastDriftScale = 1f; // 最近一帧距离缩放系数（面板显示用）

        // ---- 第一人称锁定平滑转向（2026-09-03，精简版）：
        // 只做两件事，没有持续状态机——
        // ① 开启锁定/切换目标的那一刻，镜头从当前视角平滑转到目标（一次性的"入场平滑"）。注意入场必须能结束：
        //    收敛（角度小于阈值）或柔转时长超上限（_animTime >= cfg.LockSmoothTime，目标持续移动/机身转动时
        //    角度阈值永远达不到）都要吸到目标结束——否则锁定后镜头会一直走在指数趋近的柔化里=持续平滑不跟手。
        //    结束后每帧精确设锁定姿态（锁定后跟踪旋转"定死"、跟手，不再柔化）。2026-09-05 用户明确要求。
        // ② 锁定期间（第一人称）每帧把 FP 头部 Yaw/Pitch 同步成实际渲染朝向（同"鼠标继承朝向"思路），
        //    取消锁定后第一人称/鼠标直接从当前朝向继续、不跳回锁定前。
        // 非第一人称锁定仍走原 LookAt（不改变既有行为）。
        private static bool _enterAnim;     // 正在做入场平滑（开启锁定，或锁定中切换目标）
        private static bool _animInit;      // 本段入场平滑是否已取起始朝向（首帧=当前视角）
        private static Quaternion _animCur; // 入场平滑当前世界朝向
        private static float _animTime;     // 本段入场平滑已进行时长（超 cfg.LockSmoothTime 强制收尾，防目标/机体移动时无限柔化）
        private static ObjectBase _lockLastA; // 上一帧视线目标（A 变化 → 重新入场平滑，从当前视角转到新目标）
        private const float EnterSettleDeg = 0.5f; // 收敛后吸到目标并结束入场平滑（之后精确跟踪）

        /// <summary>最近一帧距离缩放系数（面板显示；未开/未激活时 = 1）。</summary>
        public static float LastDriftScale { get { return _lastDriftScale; } }

        /// <summary>随机漂移开/关（面板/快捷键调用）。</summary>
        public static void ToggleDrift()
        {
            MoreCameraState.Drift = !MoreCameraState.Drift;
            if (!MoreCameraState.Drift) _driftClock = 0f; // 关闭复位，重开从中心附近起步
            MoreCameraDebug.Info("MoreCamera: 随机漂移 " + (MoreCameraState.Drift ? "开" : "关"));
        }

        /// <summary>
        /// 随机漂移瞄准点：屏幕空间绕目标漂移（默认角度恒定、距离无关）。
        /// 视线前轴构造 right/up 基向量，两轴独立 Perlin 噪声平滑游走（连续无抖动），
        /// 最大偏离角 = DriftAngle（度）→ 映射到目标距离上的位移。垂直俯视/仰视时
        /// 视线与 up 近平行，换基准向量避免叉积退化。
        /// 距离比例缩放（DriftDistScale，2026-09-02）：开时有效角度/速度 × clamp(dist/RefDistance, 0.1, DriftDistMax)，
        /// RefDistance 与自动 FOV 用同一参考（MoreCameraState.RefDistance），开自动 FOV 时两者同步——距离等于
        /// 参考距离时系数 1（基础强度），更远漂移角度/速度同比例增大，更近则减小。
        /// </summary>
        private static Vector3 DriftAimPoint(Transform cam, Vector3 targetPos)
        {
            var cfg = MoreCameraConfig.Loaded;

            Vector3 toTarget = targetPos - cam.position;
            float dist = Mathf.Max(0.001f, toTarget.magnitude);
            toTarget /= dist;

            // 距离比例缩放（与自动 FOV 参考距离同步）
            float angle = cfg.DriftAngle;
            float speed = cfg.DriftSpeed;
            _lastDriftScale = 1f;
            if (cfg.DriftDistScale && MoreCameraState.HasFovRef)
            {
                _lastDriftScale = Mathf.Clamp(dist / MoreCameraState.RefDistance, 0.1f, cfg.DriftDistMax);
                angle *= _lastDriftScale;
                speed *= _lastDriftScale;
            }
            _driftClock += Time.unscaledDeltaTime * speed;

            Vector3 refVec = Mathf.Abs(toTarget.y) > 0.9f ? Vector3.right : Vector3.up;
            Vector3 right = Vector3.Cross(toTarget, refVec).normalized;
            Vector3 up = Vector3.Cross(right, toTarget).normalized;

            // 两轴独立 Perlin 噪声（连续平滑，映射到 [-1,1]）
            float nx = Mathf.PerlinNoise(_driftClock, 0f) * 2f - 1f;
            float ny = Mathf.PerlinNoise(_driftClock, 1f) * 2f - 1f;

            float tan = Mathf.Tan(angle * Mathf.Deg2Rad); // 角度 → 该距离上的屏幕位移
            return targetPos + (right * nx + up * ny) * (tan * dist);
        }

        /// <summary>
        /// 第一人称轴上的锁定姿态（需求 2026-09-05："锁定视角的轴与第一视角一样"）：
        /// 把目标方向转进机体本地系（relDir = inv(baseRot)·dir），解出绕机体 up/right 轴的头部角
        /// （yaw/pitch，与第一人称头部构成同一套数学的逆向，见 SyncFpHeadFromCamera），再按
        /// headRot×baseRot 还原成世界朝向。效果：画面 up/roll 始终跟随机体 baseRot（机体滚转/倒飞
        /// 时锁定画面随之倾斜，不被世界 up 拉平）；forward 精确对准目标（俯仰超头部限位 ±85° 时钳制
        /// 在极限——目标在机体正上/正下够不到，与第一人称抬头范围一致）。目标在眼前（距离≈0）不退化，
        /// 向前看即可。
        /// </summary>
        private static bool TryFirstPersonLockPose(Transform cam, Vector3 aim, out Quaternion pose)
        {
            pose = cam.rotation;
            try
            {
                var rp = Render();
                var host = rp != null ? rp.getSelectedObject() : null;
                if (host == null || host.transform == null) return false;

                Quaternion baseRot = host.transform.rotation;
                Vector3 rel = aim - cam.position;
                if (rel.sqrMagnitude < 1e-8f) { pose = baseRot; return true; } // 目标就在相机位置：向机体正前
                rel = Quaternion.Inverse(baseRot) * rel.normalized;

                float yaw = Mathf.Atan2(rel.x, rel.z) * Mathf.Rad2Deg;
                float pitch = Mathf.Clamp(-Mathf.Asin(Mathf.Clamp(rel.y, -1f, 1f)) * Mathf.Rad2Deg, -85f, 85f);
                Vector3 up = baseRot * Vector3.up;
                Vector3 right = baseRot * Vector3.right;
                Quaternion head = Quaternion.AngleAxis(yaw, up) * Quaternion.AngleAxis(pitch, right);
                pose = head * baseRot;
                return true;
            }
            catch (Exception e)
            {
                MoreCameraDebug.Info("MoreCamera: 第一人称轴锁定姿态异常: " + e);
                return false;
            }
        }

        /// <summary>
        /// 开启锁定时的一次性入场平滑（仅 FP 激活 + cfg LockSmooth 开 + 刚 Enter 时调用）：
        /// 起始朝向 = 当前视角，以指数收敛转到目标朝向（第一人称轴锁定姿态，见 TryFirstPersonLockPose）；
        /// 收敛后吸到目标并结束入场平滑——之后不再干预，每帧直接设精确锁定姿态（锁定跟踪就是平滑的，无需持续处理）。
        /// </summary>
        private static void ApplyEntryLockSmooth(Transform cam, Quaternion desired)
        {
            var cfg = MoreCameraConfig.Loaded;

            if (!_animInit)
            {
                // 入场首帧：起始朝向 = 当前视角（开启锁定时不瞬移）
                _animInit = true;
                _animCur = cam.rotation;
            }

            float dt = Mathf.Max(0.0001f, Time.unscaledDeltaTime);
            _animTime += dt; // 本段入场柔转累计时长（超 cfg.LockSmoothTime 强制收尾）
            float tau = Mathf.Max(0.05f, cfg.LockSmoothTime);
            float k = 1f - (float)Math.Exp(-dt / tau); // 指数趋近：越接近越慢，收尾平滑
            _animCur = Quaternion.Slerp(_animCur, desired, k);

            // 终端判定按"剩余角度 ≈ 半像素"收尾：平滑尾声直接吸到目标的那一下（硬收敛）若角度偏大，
            // 拉近/放大（FOV 小）时在屏幕上会是一个可见的小跳变。这里用每像素角度来算阈值——
            // 视角越小（放大越多）阈值自动越小，吸过去那下在屏幕上 < 半像素、看不出来。
            float settleDeg = EnterSettleDeg; // 兜底上限（读不到相机/极小屏时）
            var cc = cam.GetComponent<Camera>();
            if (cc != null)
                settleDeg = Mathf.Clamp(cc.fieldOfView / Mathf.Max(4, Screen.height) * 0.5f, 0.001f, EnterSettleDeg);

            if (Quaternion.Angle(_animCur, desired) < settleDeg)
            {
                _animCur = desired; // 已收敛（屏幕上半像素内）：吸到目标，结束入场平滑（此后每帧精确锁定姿态）
                _enterAnim = false;
            }
            else if (_animTime >= Mathf.Max(0.4f, cfg.LockSmoothTime))
            {
                // 柔转超时上限：目标持续移动/机身转动时角度阈值永远达不到，若只按收敛判据入场永不结束 →
                // 锁定后镜头一直走在指数趋近的柔化里=持续平滑不跟手。超时强制吸到当前目标并结束入场，
                // 此后每帧精确锁定姿态（锁定后跟踪旋转"定死"、跟手，不再柔化）。（2026-09-05 用户要求）
                _animCur = desired;
                _enterAnim = false;
            }
            cam.rotation = _animCur;
        }

        /// <summary>
        /// 第一人称锁定期间把 FP 头部角度（MouseLookState.Yaw/Pitch）持续同步成实际渲染朝向：
        /// 与 FirstPersonCore 头部构成相反运算，由"相机世界朝向相对宿主旋转"反解出 Yaw/Pitch。
        /// 取消锁定后第一人称直接用这对头部角度重建相机 → 继承锁定结束时的视角、不跳回锁定前（同鼠标继承朝向思路）。
        /// 注意：仅在 FP 激活（否则 Yaw/Pitch 无 FP 消费方，不应被改写）。
        /// </summary>
        private static void SyncFpHeadFromCamera(Transform cam)
        {
            if (!FirstPersonState.Active) return;
            MouseLookState.RecenterRequest = false; // 锁定期间不清除回中请求会在解锁后继续拉回 → 与"继承锁定朝向"冲突
            var rp = Render();
            var host = rp != null ? rp.getSelectedObject() : null;
            if (host == null || host.transform == null) return;

            try
            {
                // FP：cam.forward = headRot(up·base,right·base) × baseRot × fwd；
                // 转回宿主本地系 relDir = inv(baseRot)·forward = (cosP·sinY, −sinP, cosP·cosY)
                Vector3 rel = Quaternion.Inverse(host.transform.rotation) * cam.forward;
                float yaw = Mathf.Atan2(rel.x, rel.z) * Mathf.Rad2Deg;
                float pitch = -Mathf.Asin(Mathf.Clamp(rel.y, -1f, 1f)) * Mathf.Rad2Deg;
                MouseLookState.Yaw = yaw;
                MouseLookState.Pitch = Mathf.Clamp(pitch, -85f, 85f); // 与 MouseLook 头部俯仰范围一致
            }
            catch (Exception e)
            {
                MoreCameraDebug.Info("MoreCamera: 同步第一人称头部角度异常: " + e);
            }
        }

        /// <summary>
        /// 每帧调用（CameraManager.OnLateUpdate Postfix，游戏相机逻辑之后）：
        /// 视觉方向锁 A（位置不碰，原版控制）；滚轮控制 FOV 缩放。
        /// </summary>
        public static void ApplyOverride(CameraManager cm)
        {
            if (!MoreCameraState.IsActive) return;

            var a = MoreCameraState.A;
            if (a == null)
            {
                MoreCameraState.IsActive = false; // 目标失效自动关闭
                return;
            }

            var cur = cm.getCurrentCamera();
            var cam = cur != null ? cur.getCameraTransform() : null;
            if (cam == null) return;

            float d = Mathf.Max(0.001f, Vector3.Distance(cam.position, a.getUnityPosition()));

            // 滚轮 = FOV 缩放（比例步长：FOV 越小单步变化越小，避免小 FOV 跳变），并更新参考（距离 + FOV）
            // 锁定跟踪时 FOV 阈值超大（cfg LockFovMax），不受原版 Min/Max 限制。
            // 光学镜头激活时整块跳过：滚轮对光学档位无效，且会用光学档位 FOV 污染自动 FOV 参考
            //（RequestFov 自身也有光学冻结，此处再跳过参考更新，2026-09-05）。
            float fovMax = MoreCameraConfig.Loaded.LockFovMax;
            bool opticalNow = CameraOpticalAnyMode.IsOpticalActive(cm);
            float wheel = Input.GetAxis("Mouse ScrollWheel");
            if (!opticalNow && Mathf.Abs(wheel) > 0.0001f)
            {
                float fov = cm.CameraFOV * Mathf.Pow(MoreCameraConfig.Loaded.FovScrollSensitivity, -wheel);
                RequestFov(cm, Mathf.Clamp(fov, 0.1f, fovMax));
                MoreCameraState.HasFovRef = true;
                MoreCameraState.RefFov = cm.CameraFOV;
                MoreCameraState.RefDistance = d;
            }
            else if (!opticalNow && MoreCameraState.AutoFov && MoreCameraState.HasFovRef)
            {
                // 自动 FOV（局内开关 AutoFov，初始=cfg DynamicFov）：保持目标角大小恒定（距离变远→FOV 小→目标放大）
                RequestFov(cm, Mathf.Clamp(MoreCameraState.RefFov * (MoreCameraState.RefDistance / d), 0.1f, fovMax));
            }

            // 视觉方向锁定 A（随机漂移开时：瞄准点在目标附近平滑游走，仍锁定不丢目标）
            Vector3 aim = MoreCameraState.Drift ? DriftAimPoint(cam, a.getUnityPosition()) : a.getUnityPosition();

            // 锁定中切换目标（面板设 A / 3PAC 同步切目标）→ 重新触发一次入场平滑，从当前视角转到新目标
            if (!ReferenceEquals(_lockLastA, a)) { _lockLastA = a; _enterAnim = true; _animInit = false; _animTime = 0f; }

            if (FirstPersonState.Active)
            {
                // 第一人称锁定（2026-09-05 与第一人称同轴）：目标方向转成"相对机体的头部角"（绕机体
                // up/right 轴，见 TryFirstPersonLockPose），画面 up/roll 跟随机体、forward 精确对 A——
                // 机体滚转/倒飞时锁定画面随之倾斜，不再被世界 up 拉平（锁定视角的轴与第一视角一致）。
                // 刚 Enter/切换目标时做一次性入场平滑（从当前视角转到目标，收敛后每帧直接精确锁定姿态）；
                // 每帧同步 FP 头部角度（MouseLookState.Yaw/Pitch）成实际渲染朝向 → 取消锁定后第一人称/鼠标
                // 从当前朝向继续、不跳回锁定前。
                bool ok = TryFirstPersonLockPose(cam, aim, out Quaternion fpPose);
                if (!ok)
                {
                    _enterAnim = false; // 拿不到宿主（异常兜底）→ 回退世界 up 瞬时 LookAt，清掉入场平滑标记
                    cam.LookAt(aim, Vector3.up);
                }
                else if (MoreCameraConfig.Loaded.LockSmooth && _enterAnim)
                    ApplyEntryLockSmooth(cam, fpPose);
                else
                {
                    _enterAnim = false; // 非平滑（cfg 关 / 已收敛过）→ 直接精确锁定姿态；顺带清标记防卡
                    cam.rotation = fpPose;
                }
                SyncFpHeadFromCamera(cam);
            }
            else
            {
                // 非第一人称锁定：维持原有瞬时 LookAt（位置原版、方向锁 A），不改动既有行为
                cam.LookAt(aim, Vector3.up);
            }
        }

        /// <summary>锁定跟随目标 A 与当前摄像机的距离（米）。</summary>
        public static float DistanceToA()
        {
            if (!MoreCameraState.IsActive || MoreCameraState.A == null) return 0f;
            var cm = Camera();
            if (cm == null) return 0f;
            var cur = cm.getCurrentCamera();
            var cam = cur != null ? cur.getCameraTransform() : null;
            if (cam == null) return 0f;
            return Vector3.Distance(cam.position, MoreCameraState.A.getUnityPosition());
        }

        /// <summary>目标显示名（面板用）。</summary>
        public static string Describe(ObjectBase o)
        {
            if (o == null) return "无";
            try { return o.DisplayNameShort; }
            catch { return "?"; }
        }

        /// <summary>
        /// 每帧同步 3PAC 锁定目标到本 mod 视线目标 A（Driver Update 调用）：
        /// cfg Follow3PacLock 开启且 3PAC 当前有锁定（TargetLock.CurrentTarget 非空）时，把 MoreCameraState.A 改成
        /// 3PAC 锁定的目标——外部锁定相机就能跟着 3PAC 座舱内锁定的目标走（切目标自动跟上）。
        /// 3PAC 未锁定/解析未完成时不动 A。属性解析由 ResolvePacTargetLockIfNeeded 一次性完成
        /// （进关卡 / 首次第一人称触发，此时 3PAC 必然已加载；未装 3PAC 则永不 ready、本方法直接返回）。
        /// </summary>
        public static void TrySyncPacLockTarget()
        {
            if (!MoreCameraConfig.Loaded.Follow3PacLock) { _lastSyncedPacTarget = null; return; }
            if (!_pacTargetReady) return; // 解析未成功（3PAC 未装 / 版本不匹配 / 尚未进入关卡）→ 不动 A
            try
            {
                var target = _pacTargetProp.GetValue(null) as ObjectBase;
                if (target == null) return; // 3PAC 当前未锁定 → 保持我们已设的 A 不动
                if (!ReferenceEquals(_lastSyncedPacTarget, target))
                {
                    _lastSyncedPacTarget = target;
                    MoreCameraState.A = target;
                    MoreCameraDebug.Info("MoreCamera: 3PAC 锁定目标 → 同步视线目标 A = " + Describe(target));
                }
            }
            catch (Exception e)
            {
                MoreCameraDebug.Info("MoreCamera: 同步 3PAC 锁定目标异常: " + e);
            }
        }

        /// <summary>
        /// 一次性解析 3PAC TargetLock.CurrentTarget（由 EnsurePacCompat 在进关卡 / 首次第一人称时调用）。
        /// 只在 cfg Follow3PacLock 开启时解析；用 PacType 按已加载程序集反射——没装 3PAC 时只打一条说明日志，
        /// 不触发 AccessTools.TypeByName 的 "Could not find type" Warning，也不再每秒重试。
        /// 失败（未装/版本不匹配）即永久放弃，避免每帧 GetValue(null) 空引用。
        /// </summary>
        internal static void ResolvePacTargetLockIfNeeded()
        {
            if (_pacTargetTried) return;
            _pacTargetTried = true;
            if (!MoreCameraConfig.Loaded.Follow3PacLock) return; // 该同步未启用，无需解析
            try
            {
                var t = MoreCameraMod.PacType("_3PAC.TargetLock");
                if (t == null)
                {
                    MoreCameraDebug.Info("MoreCamera: 未检测到 3PAC，3PAC 锁定目标同步已禁用（cfg Follow3PacLock）");
                    return;
                }
                _pacTargetProp = AccessTools.Property(t, "CurrentTarget");
                if (_pacTargetProp == null)
                {
                    MoreCameraDebug.Info("MoreCamera: 3PAC TargetLock.CurrentTarget 未找到（3PAC 版本不匹配），锁定目标同步已禁用");
                    return;
                }
                _pacTargetReady = true;
                MoreCameraDebug.Info("MoreCamera: 已连接 3PAC TargetLock.CurrentTarget（锁定目标自动同步）");
            }
            catch (Exception e)
            {
                MoreCameraDebug.Info("MoreCamera: 解析 3PAC TargetLock 异常: " + e);
            }
        }
    }
}
