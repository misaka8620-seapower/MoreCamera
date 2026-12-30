// ===== 第三方代码致谢 =====
// 本文件的鼠标自动飞控（aim 旋转 + Plane.RunAutopilot 控制律）移植/改写自开源 MouseFlight：
//   https://github.com/brihernandez/MouseFlight
// Copyright (c) 2018 Brian Hernandez, MIT License（许可全文见仓库根目录 THIRD_PARTY_NOTICES.md）
using System;
using System.Reflection;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// 鼠标自动飞控 —— 已替换为开源 MouseFlight（https://github.com/brihernandez/MouseFlight，MIT）的控制律：
    ///   1) 鼠标 aim：照搬 MouseFlightController.RotateRig —— 绕相机 right/up 轴直接旋转世界系 aim
    ///      （无惯性平滑、无拖动加速；C/冻结时不转 aim）。键位仍按本 mod 的 cfg（C 自由视角、LeftAlt 冻结等）。
    ///   2) 自动飞控：照搬 Demo Plane.RunAutopilot —— 目标点 = 本机 + aim 方向 × 500m，
    ///      机体局部目标向量 × sensitivity → 偏航=clamp(x)、俯仰=-clamp(y)；
    ///      滚转 = Lerp(wingsLevel(right.y), aggressive(clamp(x)), InverseLerp(0, 10°, 机头-目标夹角))。
    ///   3) 键盘覆盖：按本 mod 的 cfg 键位（PitchUp/RollLeft/YawLeft…），语义同开源 Plane.Update：
    ///      按住俯仰键时同时接管滚转（未按滚/偏键则该轴归 0）。
    ///   SeaPower 权威符号 controlInput=(x:pitch, y:yaw, z:roll)：
    ///     x 负=抬头、y 正=右舵、z 正=左滚。
    ///   开源 Plane：pitch 负=抬头、yaw 正=右转、roll 正=右滚 → x 同号、y 同号、z 取反。
    ///   所有轴最终符号仍由 cfg AxisSignPitch/Roll/Yaw 决定（默认 1）。
    /// </summary>
    internal static class DirectFlightMouseFlight
    {
        // debug：限制日志频率
        private static float _lastDbg = -1f;
        // C(轨道/自由视角)期间键盘人工锁存：C+键盘有操作后即锁住，直到松开 C 前 aim 都不操纵飞机（2026-09-07 用户）
        private static bool _cManual;
        // aim 世界竖直极点钳（2026-09-08 用户：aim 到 ±90° 视角抽搐）：|aim.y| ≤ cos(1°) ≈0.99985 → 最大俯仰 ≈±89°
        // （开源 MouseFlight 在相机端用 cameraRig.up 处理极点；本 mod 相机独立，这里保留钳制防 LookRotation 万向锁）
        private const float kPoleLimY = 0.99985f;
        // 光标：DirectFlight 是否锁定了光标（只解锁自己锁的，退出/关鼠标飞控时还原，不覆盖 MoreCamera）
        private static bool _cursorLocked;
        // 开源 aimDistance（m）：只用于定义目标点位置，不影响方向；保留以便对照源码
        private const float kAimDistance = 500f;

        /// <summary>鼠标自己的 aim（与对外/飞控用的 DirectFlightState.AimDir 分开存）：
        /// 失速时会让 AimDir 顶替成"指向正下方"的虚拟 aim，鼠标这份要留着，失速结束好自动飞回来。</summary>
        private static Vector3 _mouseAim;

        // ---- 诊断量（飞行姿态日志用）----
        /// <summary>C 键手动模式（键盘接管、未按的轴清零）——日志里区分"手动飞"与"aim 飞控"。</summary>
        internal static bool IsCManual { get { return _cManual; } }
        internal static float DiagOffAng, DiagPitchSmall, DiagPitchLarge, DiagRollSmall, DiagRollLarge;
        internal static float DiagF45, DiagFaceIntent;
        internal static float DiagPitchDampTerm, DiagRollDampTerm;
        internal static float DiagYaw, DiagLatErr;

        /// <summary>开源 MouseFlight 自动飞控：鼠标 aim → 目标点局部坐标 → 偏航/俯仰/滚转 → ActiveCommand=(pitch,yaw,roll)。
        /// 失速**不**在这里处理：控制律照常吃鼠标 aim，失速由 DirectFlightStall 直接作用于机体。</summary>
        internal static void ComputeRc(FixedWingFlightPhysics fw, ObjectBase host)
        {
            try
            {
                if (fw == null || host == null || host.transform == null) return;
                var cfg = DirectFlightConfig.Loaded;
                Transform t = host.transform;

                // C 绕机观察中：鼠标只转视角、不计入飞控 aim（和 LeftAlt 冻结一样跳过鼠标旋转）。
                bool cLook = cfg.ChaseLookKey != KeyCode.None && Input.GetKey(cfg.ChaseLookKey);
                bool cHold = cLook || DirectFlightCamera.OrbitHeld;
                // 只有 C + WASDQE 真正操作过之后才进入 _cManual；单纯按住 C 不算。
                if (!cHold)
                    _cManual = false;
                else if (IsKey(cfg.PitchUp) || IsKey(cfg.PitchDown) || IsKey(cfg.RollLeft)
                         || IsKey(cfg.RollRight) || IsKey(cfg.YawLeft) || IsKey(cfg.YawRight))
                    _cManual = true;
                bool frozen = (cfg.LookFreezeKey != KeyCode.None && Input.GetKey(cfg.LookFreezeKey)) || cHold;

                // ===== 鼠标 aim：照搬开源 MouseFlightController.RotateRig =====
                // mouseX = Mouse X × 灵敏度；mouseY = -Mouse Y × 灵敏度；
                // 先绕相机 right 轴转 mouseY，再绕相机 up 轴转 mouseX（世界空间）。
                if (!frozen)
                {
                    float sens = cfg.MouseStickGain; // 度/鼠标单位（开源默认 mouseSensitivity=3，面板"瞄准增益"=cfg.MouseStickGain）
                    float mouseX = Input.GetAxis("Mouse X") * sens;
                    float mouseY = -Input.GetAxis("Mouse Y") * sens;
                    if (cfg.MouseFlightInvertY) mouseY = -mouseY;
                    Vector3 aimW = _mouseAim.sqrMagnitude > 0.01f ? _mouseAim.normalized : t.forward;
                    Camera cam = DirectFlightHud.MainCam(); // 主相机（取不到则退化为机体轴）
                    Vector3 camRight = cam != null ? cam.transform.right : t.right;
                    Vector3 camUp = cam != null ? cam.transform.up : t.up;
                    aimW = (Quaternion.AngleAxis(mouseY, camRight) * aimW).normalized; // 上下
                    aimW = (Quaternion.AngleAxis(mouseX, camUp) * aimW).normalized;    // 左右
                    // 极点钳（防相机万向锁/视角抽搐）
                    if (aimW.y > kPoleLimY || aimW.y < -kPoleLimY)
                    {
                        aimW.y = aimW.y > 0f ? kPoleLimY : -kPoleLimY;
                        aimW.Normalize();
                    }
                    _mouseAim = aimW;
                }
                else if (_cManual)
                {
                    // C + WASDQE 手动模式：aim 同步到机头实际指向 → 白圈跟机头。
                    _mouseAim = t.forward;
                }

                // ===== 生效 aim =====
                // 控制律吃的是鼠标那份 aim（_mouseAim）；失速时只把**对外显示/相机**的 AimDir 换成
                // "指向正下方"的虚拟 aim，飞控/杆量完全不受影响。
                Vector3 aw = _mouseAim.sqrMagnitude > 0.01f ? _mouseAim.normalized
                             : (DirectFlightState.AimDir.sqrMagnitude > 0.01f ? DirectFlightState.AimDir.normalized : t.forward);
                DirectFlightState.AimDir = DirectFlightPilot.IsStalled(fw)
                    ? DirectFlightPilot.StallAimDir(t, DirectFlightPilot.StallAmount(fw))
                    : aw;
                Vector3 local = t.InverseTransformDirection(aw); // aim 相对机体：x 右+ / y 上+ / z 前+
                DirectFlightState.AimYawDeg = Mathf.Atan2(local.x, Mathf.Abs(local.z)) * Mathf.Rad2Deg;
                DirectFlightState.AimPitchDeg = Mathf.Asin(Mathf.Clamp(local.y, -1f, 1f)) * Mathf.Rad2Deg;

                // ===== 开源 MouseFlight 自动飞控（Plane.RunAutopilot）=====
                // Vector3 flyTarget = t.position + aw * kAimDistance;
                // localFlyTarget = InverseTransformPoint(flyTarget).normalized * sensitivity
                // → 与本机 unit 方向 local（x 右 / y 上 / z 前）完全等价，乘 sensitivity。
                Vector3 localFlyTarget = local * cfg.MouseFlightSensitivity;
                float angleOffTarget = Mathf.Acos(Mathf.Clamp(local.z, -1f, 1f)) * Mathf.Rad2Deg; // Vector3.Angle(forward, flyTarget - pos)

                // —— 偏航/俯仰：把目标拉正到机头正前方（机体系 x、y 误差清零）——
                float yawCmd = Mathf.Clamp(localFlyTarget.x, -1f, 1f);      // 开源 yaw = clamp(local.x)
                float pitchCmd = -Mathf.Clamp(localFlyTarget.y, -1f, 1f);   // 开源 pitch = -clamp(local.y)，负=抬头

                // —— 滚转：目标在侧方 → 滚向目标（aggressive）；目标在正前 → 改平（wings level）——
                float aggressiveRoll = Mathf.Clamp(localFlyTarget.x, -1f, 1f); // 开源滚转正=右滚
                float wingsLevelRoll = t.right.y;                              // 右翼上抬(right.y>0) → 正滚回平
                float wingsLevelInfluence = Mathf.InverseLerp(0f, Mathf.Max(0.01f, cfg.MouseFlightAggressiveTurnDeg), angleOffTarget);
                float rollPlane = Mathf.Lerp(wingsLevelRoll, aggressiveRoll, wingsLevelInfluence);

                // ===== 映射到 SeaPower controlInput=(x:pitch, y:yaw, z:roll) =====
                // x 同号（负=抬头）；y 同号（正=右舵）；z 取反（SeaPower 正=左滚，开源 roll 正=右滚）
                float pitch = pitchCmd;
                float yaw = yawCmd;
                float roll = -rollPlane;

                // 诊断量落盘（供飞行姿态日志）
                DiagOffAng = angleOffTarget; DiagPitchSmall = pitchCmd; DiagPitchLarge = 0f;
                DiagRollSmall = rollPlane; DiagRollLarge = 0f;
                DiagF45 = wingsLevelInfluence; DiagFaceIntent = aggressiveRoll;
                DiagPitchDampTerm = 0f; DiagRollDampTerm = 0f;
                DiagYaw = yaw; DiagLatErr = localFlyTarget.x;

                // ---- 键盘覆盖（用户键位；语义同开源 Plane.Update：按俯仰键时同时接管滚转）----
                // 俯仰：PitchUp（默认 S）= 抬头 → -1（controlInput.x 负=抬头）；PitchDown（默认 W）= 低头 → +1
                bool pitchKey = IsKey(cfg.PitchUp) || IsKey(cfg.PitchDown);
                bool rollKey = IsKey(cfg.RollLeft) || IsKey(cfg.RollRight);
                if (pitchKey)
                {
                    pitch = IsKey(cfg.PitchUp) ? -1f : 1f;
                    rollKey = true; // 开源：pitchOverride 同时 rollOverride（未按滚键则滚转归 0）
                }
                if (rollKey)
                    roll = IsKey(cfg.RollLeft) ? 1f : IsKey(cfg.RollRight) ? -1f : 0f; // RollLeft(默认 A)=左滚 → +1
                if (IsKey(cfg.YawLeft)) yaw = -1f; else if (IsKey(cfg.YawRight)) yaw = 1f;
                // C + WASDQE 手动模式：未按键的轴清零（aim 控制律不再写）
                if (_cManual)
                {
                    if (!pitchKey) pitch = 0f;
                    if (!rollKey) roll = 0f;
                    if (!IsKey(cfg.YawLeft) && !IsKey(cfg.YawRight)) yaw = 0f;
                }

                // ---- 符号校准：只由 cfg AxisSign* 决定（某轴反 → 只改对应 AxisSign*，勿改公式）----
                pitch *= cfg.AxisSignPitch;
                roll *= cfg.AxisSignRoll;
                yaw *= cfg.AxisSignYaw;
                pitch = Mathf.Clamp(pitch, -1f, 1f);
                roll = Mathf.Clamp(roll, -1f, 1f);
                yaw = Mathf.Clamp(yaw, -1f, 1f);

                // ---- debug（~10Hz）：打印逐拍制导量 ----
                float nowD = Time.unscaledTime;
                if (nowD - _lastDbg >= 0.1f)
                {
                    _lastDbg = nowD;
                    DirectFlightDebug.Diag(
                        $"MF(MouseFlight) off={angleOffTarget:0.0} lx={local.x:0.00} ly={local.y:0.00} lz={local.z:0.00} " +
                        $"P={pitch:0.00} R={roll:0.00} Y={yaw:0.00} rollMix={wingsLevelInfluence:0.00} wing={wingsLevelRoll:0.00}");
                }

                // 开源 Plane 直接输出杆量（无输出平滑）：ActiveCommand=(pitch,yaw,roll)
                DirectFlightState.ActiveCommand = new Vector3(pitch, yaw, roll);
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 鼠标飞控(ComputeRc)异常: " + e);
            }
        }

        /// <summary>重置状态（进驾驶、关鼠标飞控时调用，避免旧残值）。</summary>
        internal static void ResetState()
        {
            _lastDbg = -1f;
            _cursorLocked = false;
            _cManual = false;
            _mouseAim = Vector3.zero;
        }

        private static bool IsKey(KeyCode k)
        {
            return k != KeyCode.None && Input.GetKey(k);
        }

        /// <summary>光标：**驾驶中强制锁定隐藏**（含键盘模式/第一人称/第三人称）。
        /// 仅按住冻结键(默认 LeftAlt) 或退出驾驶/退出游戏时释放（可点面板等 UI）；
        /// 每帧在 Update/LateUpdate/OnGUI 都重申，防止游戏或 MoreCamera 又把光标显示出来。</summary>
        private static float _nextCursorDiag;

        internal static void RefreshCursor()
        {
            var cfg = DirectFlightConfig.Loaded;
            bool frozenByAlt = cfg.LookFreezeKey != KeyCode.None && Input.GetKey(cfg.LookFreezeKey);
            bool want = DirectFlightState.IsActive && !frozenByAlt;
            if (want)
            {
                // 只在状态不对时写：每帧无条件重复 Cursor.lockState=Locked 在部分 Windows 环境会
                // 让系统光标一帧一帧地闪（2026-12-06 用户："光标每秒闪烁一次"）。
                if (Cursor.lockState != CursorLockMode.Locked)
                {
                    CursorLockMode old = Cursor.lockState;
                    Cursor.lockState = CursorLockMode.Locked;
                    if (Time.unscaledTime >= _nextCursorDiag)
                    {
                        _nextCursorDiag = Time.unscaledTime + 0.5f;
                        DirectFlightDebug.Info("[光标诊断] 外部把 lockState 改成 " + old
                            + "（visible=" + Cursor.visible + "），已重申锁定隐藏");
                    }
                }
                if (Cursor.visible)
                {
                    Cursor.visible = false;
                    if (Time.unscaledTime >= _nextCursorDiag)
                    {
                        _nextCursorDiag = Time.unscaledTime + 0.5f;
                        DirectFlightDebug.Info("[光标诊断] 外部把光标显示出来（lockState=" + Cursor.lockState
                            + "），已重申隐藏");
                    }
                }
                _cursorLocked = true;
            }
            else if (_cursorLocked)
            {
                // 只解锁 DirectFlight 自己锁过的光标（退出驾驶/关鼠标飞控/进第一人称自动关后），不碰 MoreCamera 的光标管理。
                // 修复：只锁不解锁会导致退出游戏(Alt+F4)时光标仍 Locked → Unity 退出挂起，Steam 还显示"运行中"。
                if (Cursor.lockState != CursorLockMode.None) Cursor.lockState = CursorLockMode.None;
                if (!Cursor.visible) Cursor.visible = true;
                _cursorLocked = false;
            }
        }
    }
}
