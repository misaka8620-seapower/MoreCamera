using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace MoreCameraMod
{
    /// <summary>
    /// 读取 mod 目录下的 lockview.cfg 键位/速度配置。
    /// 手动解析简单 key=value。
    /// </summary>
    internal sealed class MoreCameraConfig
    {
        /// <summary>全局已加载配置。</summary>
        public static MoreCameraConfig Loaded { get; private set; } = new MoreCameraConfig();

        // ---- 键位（可在 lockview.cfg 的 [Keys] 覆盖；未设置的功能为 None=未绑定） ----
        public KeyCode TogglePanel = KeyCode.F6;      // 管理面板开关
        public KeyCode ToggleMouseLook = KeyCode.F7;  // 鼠标旋转开关（鼠标控制+隐藏光标）
        public KeyCode JoystickToggle = KeyCode.KeypadMinus; // 鼠标摇杆快捷键（小键盘 -）
        public KeyCode ToggleMoreCamera = KeyCode.None;      // 锁定视角开关
        public KeyCode ToggleFirstPerson = KeyCode.None;     // 第一人称开关
        public KeyCode ToggleLinearCamera = KeyCode.None;    // 线性摄像机开关
        public KeyCode ToggleMeshOrigin = KeyCode.None;      // 动态 mesh 原点开关
        public KeyCode ToggleAutoFov = KeyCode.None;         // 自动 FOV 开关
        public KeyCode ToggleDrift = KeyCode.None;           // 随机漂移开关（锁定目标附近中心点漂移）
        public KeyCode RecenterView = KeyCode.KeypadPlus;    // 平滑回中（把当前视角平滑带回正前方；第一人称/鼠标旋转中可用）
        public KeyCode PacLookLockKey = KeyCode.Mouse5;      // 3PAC 视觉锁：把视线中心范围内（PacLookLockConeDeg 锥 + PacLookLockRangeNm 距离）最近的敌方目标设为 3PAC 锁定目标（脱离雷达限制；仅 3PAC 检测通过且驾驶中生效，粘住，再按释放）
        public KeyCode ToggleThirdPerson = KeyCode.None;     // 第三人称追尾视角开关（驾驶中/看选中单位；需直接驾驶模块 DirectFlight 或任意可跟随单位）
        public KeyCode ThirdPersonLookAlt = KeyCode.C;       // 第三人称按住此键 = 绕飞机中心观察（轨道，飞机保持画面中心；松开回尾随）

        // ---- 第一人称/第三人称相机调整键位（2026-09-06 用户改：Shift+↑↓←→ ; / 六个键）----
        // 按住 LeftShift/RightShift + 键触发；第三方/第一人称共用（ThirdPersonCore 微调 & FirstPersonCore Walk）。
        // 分配：↑=前 ↓=后 ←=左 →=右 ;=上 /=下（沿飞机本地轴）
        public KeyCode FpsWalkForward = KeyCode.UpArrow;    // 前（Shift+↑）
        public KeyCode FpsWalkBack = KeyCode.DownArrow;     // 后（Shift+↓）
        public KeyCode FpsWalkLeft = KeyCode.LeftArrow;     // 左（Shift+←）
        public KeyCode FpsWalkRight = KeyCode.RightArrow;   // 右（Shift+→）
        public KeyCode FpsWalkUp = KeyCode.Semicolon;       // 上（Shift+;）
        public KeyCode FpsWalkDown = KeyCode.Slash;         // 下（Shift+/）
        public KeyCode FpsRmbZoomKey = KeyCode.Mouse1;      // 右键放大键（第一人称切换式 / 第三人称按住式；默认鼠标右键）
        public KeyCode CamMoveModifier = KeyCode.Keypad0;   // 镜头移动修饰键（按住此键+方向键微调相机；Keypad0 与 Insert 同物理键）

        // ---- 速度（[Settings]） ----
        public float ZoomSpeed = 10f;           // 滚轮缩放速度
        public float MouseLookSensitivity = 3f; // 鼠标平滑旋转敏感度
        public bool FovMouseComp = true;        // 放大 FOV 时按比例减小鼠标灵敏度（第一人称放大画面扫视不过快）：乘子=当前FOV/FpsFov（FOV 越小越小）；false=不缩放

        // ---- 平滑回中（2026-09-02，RecenterView 键/面板按钮触发，cfg 默认）----
        public float RecenterTime = 0.6f;  // 回中平滑时长（秒，越大回得越慢越平滑；末尾约 1° 内直接收尾到正前方）
        public float LinearCameraSensitivity = 20f; // 线性摄像机（旋转惯性）灵敏度：鼠标驱动的惯性角速度增益 + 上限（20=跟手）
        public float JoystickSensitivity = 60f; // 鼠标摇杆灵敏度（度/秒，满偏中心时）
        public float JoystickDeadZone = 0.05f;  // 鼠标摇杆死区（0~1，中心附近偏移小于此值不响应）
        public float InertiaDamping = 0.9f;     // 线性摄像机阻尼（每帧旋转速度衰减系数，0~1）
        public bool DynamicFov = true;          // 锁定视角动态 FOV（按距离保持目标角大小）；false 时滚轮手动 FOV 保持
        public bool Follow3PacLock = true;      // 3PAC 锁定时自动把本 mod「视线目标 A」同步为 3PAC 锁定的目标（无 3PAC 时无操作）
        public bool OpticalAnyMode = true;       // 光学视角任意模式可用：任意 CurrentMode（含 3PAC 驾驶的 Free）下都能开原版光学视角；false=原版行为（仅 Follow 可开）
        public bool OverrideVanillaKeys = true;  // 按键覆盖（2026-10-02）：true=本 mod 绑定的键让原版同名热键失效（按 F6 只开面板、不再切下一艘玩家舰船；F7 只切鼠标旋转、不再切上一架玩家飞机……）；false=旧行为（按 mod 键时原版功能也会触发）

        // ---- 3PAC 视觉锁（2026-09-04）：按键把视线范围内最近敌方目标设为 3PAC 锁定目标（脱离雷达限制）。
        // 候选 = 全局任意敌方单位，满足：距相机 ≤ PacLookLockRangeNm、偏离视线 ≤ 有效锥角（半角）。
        // 锥角按驾驶平台分：固定翼飞机 PacLookLockConeAircraftDeg(默认 4°)、直升机 PacLookLockConeHeliDeg(默认 0.5°)；
        // PacLookLockConeDeg 作兜底（3PAC 只能驾这两种，通常用不到）。
        // 只在「3PAC 判定成功」后才允许启用（没装 3PAC / 类型未解析成功 → 一律禁用）；仅驾驶中可锁定。按键粘住：再按本键 / 3PAC clear(T/R) / cycle(T/Z) / 目标毁 / 退出驾驶 才释放。 ----
        public bool PacLookLock = true;                // 3PAC 视觉锁总开关（仍需 3PAC 检测通过 + 驾驶中才可用）
        public float PacLookLockRangeNm = 10f;         // 候选距离上限（海里，1852m）
        public float PacLookLockConeAircraftDeg = 4f;  // 驾驶固定翼飞机时的视线锥半角（度；用户要求 4°）
        public float PacLookLockConeHeliDeg = 0.5f;    // 驾驶直升机时的视线锥半角（度；用户要求 0.5°）
        public float PacLookLockConeDeg = 2.5f;        // 视线锥半角兜底（度，驾驶类型不属于飞机/直升机时用；屏幕中心细空心圆即此范围）
        public float NearClipPlane = 0.0001f;   // 近裁剪面（第一人称开启时，cfg 改，局内不可编辑）
        public float FpsFov = 90f;              // 第一人称默认 FOV（放大，画面缩小约 1.5 倍，按默认 60° 计）
        public Vector3 FpsEyeOffset = new Vector3(0f, 1.8f, 0f); // 第一人称眼睛偏移（相对宿主，米）
        public float FpsWalkSpeed = 1f;   // 第一人称观察点移动速度（LeftShift+WASDRF，米/秒，相对飞机本地坐标）

        // ---- 第一人称右键放大（2026-09-03）：按住右键画面放大 FpsRmbZoomFactor 倍（FOV÷倍数），松开还原 ----
        public bool FpsRmbZoom = true;         // true=第一人称按住鼠标右键放大；false=关闭（右键留给其他）
        public float FpsRmbZoomFactor = 3f;     // 放大倍数（3=画面放大 3 倍，FOV 除以该值）

        // ---- 第一人称座舱隐藏子模型（2026-09-02，cfg 调节）----
        public bool FpsHidePilot = true;           // 第一人称（飞机/直升机）开启时隐藏座舱内飞行员等子模型（挡视线）
        public string FpsHidePilotNames = "pilot,crew,crew1"; // 要隐藏的子模型名（逗号分隔多个，名字"包含"即隐藏，大小写不敏感；参考飞机 ini 的 [pilot]/[Crew]/[Crew1]，某机没有就跳过）

        // ---- 第一人称浮动机体（2026-09-04，修贴脸高速抖动）：true=飞机/直升机机体镜像副本放 0 点渲染（浮动原点，小坐标），
        // 高速时贴脸近物不抖；false=回退原路径（机体在世界大坐标渲，高速可能抖）。船/地面单位始终走原路径。 ----
        public bool FpsFloatOrigin = true;

        // ---- **近景相机**（用户 2026-10-17："给相机mod加个面板开关：开关近景相机"）----
        // true（默认）= 第一人称的座舱相机（near=0.0001，贴脸渲自身）+ 中景相机（0.05→50）双相机方案，
        //   飞机/直升机还会走浮动机体副本；false = 撤掉这两台辅助相机，主相机直接渲染真实机体
        //   （机内很近的细节可能被原版近裁剪面裁掉）。
        // 面板「第一人称」一节有同名开关，可局内切换并立即生效。
        public bool NearCameraEnabled = true;

        // ---- 第一人称光学镜头稳定器（2026-09-04，惯性定轴）：FP+光学镜头激活时镜头方向在世界空间定轴，
        // 机体滚转/机动不带动画面，只由鼠标扫视（MouseLook Yaw/Pitch 增量）改变方向；false=关闭（跟随头部原样）。 ----
        public bool FpsOpticalStab = true;

        // ---- FOV ----
        public float FovScrollSensitivity = 1.5f;  // 滚轮 FOV 灵敏度（每格倍率，越大缩放越快；远距离视角小每格变化小，可再调大）
        public float FovSmoothSpeed = 20f;    // 滚轮 FOV 平滑趋近强度（目标弹簧，越大越快到位；20=接近之前瞬变手感）
        public float FovSmoothInertia = 0.9f; // 滚轮 FOV 惯性（速度响应比例 0~1，越小滑行越远；0.9=跟手，弱惯性）
        public float FpsFovMin = 30f;              // 第一人称滚轮 FOV 下限（原版 MinFOV）
        public float FpsFovMax = 80f;              // 第一人称滚轮 FOV 上限（原版 MaxFOV）
        public float LockFovMax = 170f;            // 锁定跟踪 FOV 上限（超大阈值）

        // ---- 第一人称锁定平滑转向（2026-09-03）：锁定+第一人称激活时，进入/切换目标平滑转到目标；取消锁定继承当前朝向 ----
        public bool LockSmooth = true;       // true=开锁/换目标时一次柔转（最长约该时长）；false=瞬移到目标
        public float LockSmoothTime = 0.7f;  // 入场柔转时长（秒，默认 0.7；仅开锁/换目标那一下，锁定后跟踪旋转精确跟手、不持续平滑）

        // ---- 第三人称追尾（2026-09-05，DirectFlight 驾驶联动；无 DirectFlight 时纯看选中单位） ----
        // 2026-09-06 用户：默认=飞机正后方刚性尾随（恒跟随机头 forward、不平滑不延迟、画面不随滚转）
        // ——三者都做成可选项，改动默认值时需同步"部署 lockview.cfg"对应行。
        public bool ThirdPersonUseAimDir = false;      // 驾驶中朝向是否跟随 DirectFlight 鼠标指向(AimDir)；默认 false=恒跟随机头 forward（不随鼠标 aim 乱甩）
        public bool AutoThirdPersonOnPilot = false;    // 进入驾驶自动开启第三人称（默认关：驾驶与相机独立，不强制换视角，任选 FP/锁定/第三人称）；开=驾驶自动第三人称，退出自动关
        public bool ThirdPersonExclusive = true;       // 开启第三人称时关闭并记忆 FP/锁定/鼠标旋转/摇杆/线性，退出恢复（避免相机互抢）
        public Vector3 ThirdPersonCamOffset = new Vector3(0f, 2f, -30f); // 第三人称相机相对宿主偏移（单位：米；y=上高(世界up)、z=后距(沿 -dir 反退，取幅值)，x 未用；默认 上 2m / 后 30m）
        public float ThirdPersonCamAdjustSpeed = 2f;   // 第三人称相机微调速度（米/秒：第三人称中按住 Shift+WASDRF 沿机头本地轴移动相机，同第一人称 Walk；退出/换宿主清零）
        public float ChaseCamSmooth = 0f;              // 追尾旋转跟随平滑（指数系数，越大越刚/越贴；默认 0=旋转刚性不平滑不延迟；>0 启用平滑尾随）
        public float ThirdPersonLookSensitivity = 3f;  // 第三人称扫视灵敏度（度/鼠标单位）
        public bool ThirdPersonRollFollow = false;     // 第三人称相机是否跟随飞机滚转（默认 false=画面保持水平(up=世界)；true=随坡度一起滚）
        public float ThirdPersonMouseBack = 31.5f;     // 鼠标操纵模式专署第三人称：机后距（米；2026-09-07 0.7 倍 → 31.5）
        public float ThirdPersonMouseHeight = 4.2f;    // 鼠标操纵模式专署第三人称：机上方高（米；2026-09-07 0.7 倍 → 4.2）

        // ---- 锁定视角随机漂移（2026-09-02） ----
        public bool Drift = false;       // 随机漂移开关：true=中心点在锁定目标附近漂移（仍锁定不丢目标）
        public float DriftAngle = 2f;    // 漂移最大角度（度，目标偏离画面中心上限）
        public float DriftSpeed = 1f;    // 漂移速度（Perlin 噪声时间尺度，越大漂得越快）
        public bool DriftDistScale = false; // 漂移距离比例缩放：true=漂移角度/速度随"距离/参考距离"缩放（参考距离与自动FOV同一 RefDistance，可同步）
        public float DriftDistMax = 4f;  // 漂移距离缩放系数上限（距离/参考距离封顶值，防过远时角度/速度爆表）

        private readonly Dictionary<string, string> _kv =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public void Load()
        {
            try
            {
                string dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                string ini = Path.Combine(dir ?? "", "lockview.cfg");
                if (!File.Exists(ini)) return;

                foreach (string rawLine in File.ReadAllLines(ini))
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0 || line[0] == ';' || line[0] == '#') continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim();
                    string val = line.Substring(eq + 1).Trim();
                    int sem = val.IndexOf(';');
                    if (sem >= 0) val = val.Substring(0, sem).Trim();
                    _kv[key] = val;
                }

                TogglePanel = ReadKey("TogglePanel", TogglePanel);
                ToggleMouseLook = ReadKey("ToggleMouseLook", ToggleMouseLook);
                JoystickToggle = ReadKey("JoystickToggle", JoystickToggle);
                ToggleMoreCamera = ReadKey("ToggleMoreCamera", ToggleMoreCamera);
                ToggleFirstPerson = ReadKey("ToggleFirstPerson", ToggleFirstPerson);
                ToggleLinearCamera = ReadKey("ToggleLinearCamera", ToggleLinearCamera);
                ToggleMeshOrigin = ReadKey("ToggleMeshOrigin", ToggleMeshOrigin);
                ToggleAutoFov = ReadKey("ToggleAutoFov", ToggleAutoFov);
                ToggleDrift = ReadKey("ToggleDrift", ToggleDrift);
                RecenterView = ReadKey("RecenterView", RecenterView);
                ToggleThirdPerson = ReadKey("ToggleThirdPerson", ToggleThirdPerson);
                ThirdPersonLookAlt = ReadKey("ThirdPersonLookAlt", ThirdPersonLookAlt);
                FpsWalkForward = ReadKey("FpsWalkForward", FpsWalkForward);
                FpsWalkBack = ReadKey("FpsWalkBack", FpsWalkBack);
                FpsWalkLeft = ReadKey("FpsWalkLeft", FpsWalkLeft);
                FpsWalkRight = ReadKey("FpsWalkRight", FpsWalkRight);
                FpsWalkUp = ReadKey("FpsWalkUp", FpsWalkUp);
                FpsWalkDown = ReadKey("FpsWalkDown", FpsWalkDown);
                FpsRmbZoomKey = ReadKey("FpsRmbZoomKey", FpsRmbZoomKey);
                CamMoveModifier = ReadKey("CamMoveModifier", CamMoveModifier);
                ZoomSpeed = ReadFloat("ZoomSpeed", ZoomSpeed);
                MouseLookSensitivity = ReadFloat("MouseLookSensitivity", MouseLookSensitivity);
                FovMouseComp = ReadBool("FovMouseComp", FovMouseComp);
                RecenterTime = ReadFloat("RecenterTime", RecenterTime);
                LinearCameraSensitivity = ReadFloat("LinearCameraSensitivity", LinearCameraSensitivity);
                JoystickSensitivity = ReadFloat("JoystickSensitivity", JoystickSensitivity);
                JoystickDeadZone = ReadFloat("JoystickDeadZone", JoystickDeadZone);
                InertiaDamping = ReadFloat("InertiaDamping", InertiaDamping);
                DynamicFov = ReadBool("DynamicFov", DynamicFov);
                Follow3PacLock = ReadBool("Follow3PacLock", Follow3PacLock);
                OpticalAnyMode = ReadBool("OpticalAnyMode", OpticalAnyMode);
                OverrideVanillaKeys = ReadBool("OverrideVanillaKeys", OverrideVanillaKeys);
                PacLookLockKey = ReadKey("PacLookLockKey", PacLookLockKey);
                PacLookLock = ReadBool("PacLookLock", PacLookLock);
                PacLookLockRangeNm = ReadFloat("PacLookLockRangeNm", PacLookLockRangeNm);
                PacLookLockConeAircraftDeg = ReadFloat("PacLookLockConeAircraftDeg", PacLookLockConeAircraftDeg);
                PacLookLockConeHeliDeg = ReadFloat("PacLookLockConeHeliDeg", PacLookLockConeHeliDeg);
                PacLookLockConeDeg = ReadFloat("PacLookLockConeDeg", PacLookLockConeDeg);
                NearClipPlane = ReadFloat("NearClipPlane", NearClipPlane);
                FpsFov = ReadFloat("FpsFov", FpsFov);
                FpsEyeOffset = ReadVec3("FpsEyeOffset", FpsEyeOffset);
                FpsWalkSpeed = ReadFloat("FpsWalkSpeed", FpsWalkSpeed);
                FpsHidePilot = ReadBool("FpsHidePilot", FpsHidePilot);
                FpsHidePilotNames = ReadString("FpsHidePilotNames", FpsHidePilotNames);
                FpsFloatOrigin = ReadBool("FpsFloatOrigin", FpsFloatOrigin);
                NearCameraEnabled = ReadBool("NearCameraEnabled", NearCameraEnabled);
                FpsOpticalStab = ReadBool("FpsOpticalStab", FpsOpticalStab);
                FpsRmbZoom = ReadBool("FpsRmbZoom", FpsRmbZoom);
                FpsRmbZoomFactor = ReadFloat("FpsRmbZoomFactor", FpsRmbZoomFactor);
                FovScrollSensitivity = ReadFloat("FovScrollSensitivity", FovScrollSensitivity);
                FovSmoothSpeed = ReadFloat("FovSmoothSpeed", FovSmoothSpeed);
                FovSmoothInertia = ReadFloat("FovSmoothInertia", FovSmoothInertia);
                FpsFovMin = ReadFloat("FpsFovMin", FpsFovMin);
                FpsFovMax = ReadFloat("FpsFovMax", FpsFovMax);
                LockFovMax = ReadFloat("LockFovMax", LockFovMax);
                LockSmooth = ReadBool("LockSmooth", LockSmooth);
                LockSmoothTime = ReadFloat("LockSmoothTime", LockSmoothTime);
                ThirdPersonUseAimDir = ReadBool("ThirdPersonUseAimDir", ThirdPersonUseAimDir);
                AutoThirdPersonOnPilot = ReadBool("AutoThirdPersonOnPilot", AutoThirdPersonOnPilot);
                ThirdPersonExclusive = ReadBool("ThirdPersonExclusive", ThirdPersonExclusive);
                ThirdPersonCamOffset = ReadVec3("ThirdPersonCamOffset", ThirdPersonCamOffset);
                ThirdPersonCamAdjustSpeed = ReadFloat("ThirdPersonCamAdjustSpeed", ThirdPersonCamAdjustSpeed);
                ChaseCamSmooth = ReadFloat("ChaseCamSmooth", ChaseCamSmooth);
                ThirdPersonRollFollow = ReadBool("ThirdPersonRollFollow", ThirdPersonRollFollow);
                ThirdPersonMouseBack = ReadFloat("ThirdPersonMouseBack", ThirdPersonMouseBack);
                ThirdPersonMouseHeight = ReadFloat("ThirdPersonMouseHeight", ThirdPersonMouseHeight);
                ThirdPersonLookSensitivity = ReadFloat("ThirdPersonLookSensitivity", ThirdPersonLookSensitivity);
                Drift = ReadBool("Drift", Drift);
                DriftAngle = ReadFloat("DriftAngle", DriftAngle);
                DriftSpeed = ReadFloat("DriftSpeed", DriftSpeed);
                DriftDistScale = ReadBool("DriftDistScale", DriftDistScale);
                DriftDistMax = ReadFloat("DriftDistMax", DriftDistMax);

                MoreCameraDebug.Info("MoreCamera: 配置已加载（" + ini + "）");
            }
            catch (Exception e)
            {
                MoreCameraDebug.Info("MoreCamera: 配置加载失败，用默认值: " + e);
            }
        }

        /// <summary>镜头移动修饰键是否按住（默认 Keypad0；Keypad0 与 Insert 同物理键，NumLock 开/关各发其一，一并认）。</summary>
        public bool CamMoveModifierHeld()
        {
            if (CamMoveModifier == KeyCode.None) return false;
            bool held = Input.GetKey(CamMoveModifier);
            if (CamMoveModifier == KeyCode.Keypad0) held = held || Input.GetKey(KeyCode.Insert);
            return held;
        }

        /// <summary>
        /// 热键"单独按才生效"（用户 2026-12-11）：没配修饰键的开关类热键，
        /// 按住其它 Ctrl/Alt/Shift 时一律不触发（避免 F6 与别的 mod 的组合键互相连带）。
        /// 热键本身若是修饰键（Shift 等），它自己不算"其它修饰键"。
        /// </summary>
        public static bool KeyDownAlone(KeyCode k)
        {
            if (k == KeyCode.None || !Input.GetKeyDown(k)) return false;
            bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            bool alt = Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt);
            bool shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            if (k == KeyCode.LeftControl || k == KeyCode.RightControl) ctrl = false;
            if (k == KeyCode.LeftAlt || k == KeyCode.RightAlt) alt = false;
            if (k == KeyCode.LeftShift || k == KeyCode.RightShift) shift = false;
            return !ctrl && !alt && !shift;
        }

        private KeyCode ReadKey(string key, KeyCode def)
        {
            return _kv.TryGetValue(key, out string s) && Enum.TryParse(s, true, out KeyCode k) ? k : def;
        }

        private float ReadFloat(string key, float def)
        {
            return _kv.TryGetValue(key, out string s) && float.TryParse(s, out float f) ? f : def;
        }

        private string ReadString(string key, string def)
        {
            return _kv.TryGetValue(key, out string s) && s.Length > 0 ? s : def;
        }

        private bool ReadBool(string key, bool def)
        {
            if (!_kv.TryGetValue(key, out string s)) return def;
            return s.Equals("true", StringComparison.OrdinalIgnoreCase) || s.Equals("1");
        }

        private Vector3 ReadVec3(string key, Vector3 def)
        {
            if (!_kv.TryGetValue(key, out string s)) return def;
            string[] parts = s.Split(',');
            if (parts.Length != 3) return def;
            if (float.TryParse(parts[0].Trim(), out float x)
                && float.TryParse(parts[1].Trim(), out float y)
                && float.TryParse(parts[2].Trim(), out float z))
                return new Vector3(x, y, z);
            return def;
        }
    }
}
