using System;
using System.Reflection;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// 鼠标自动飞控（战雷 WT 式 Instructor：director 指向 + PD + bank-to-turn）。
    /// 2026-09-06 复刻 RC TickMouseFlight 的控制律结构，但按游戏原版 OnUpdate 键盘块的权威符号修正：
    ///   controlInput 轴序 = (x:pitch, y:yaw, z:roll)；
    ///   权威符号 = x:+1 抬头(W)/-1 低头(S) · y:-1 左舵(Q)/+1 右舵(E) · z:+1 左滚(A)/-1 右滚(D)。
    /// 关键修正：RC 原版 pitch = -local.y 符号反了（aim 在上方会低头），此处改为 +local.y；
    ///   roll 的 -local.x 方向是对的（aim 右 → 滚负 → 右滚），照搬不动。
    /// 所有轴最终符号只由 cfg AxisSignPitch/Roll/Yaw 决定（默认 1），实测若反只改对应 AxisSign*。
    /// aim 仍为世界系相机轴（用户语义：飞机机动不回馈 aim、镜头只随鼠标），无回中/无幅度钳。
    /// </summary>
    internal static class DirectFlightMouseFlight
    {
        // 平滑状态（Lerp 系数 cfg.ControlSmoothing，默认 0.35；与键盘直控分支共用 → 切换不断层）
        private static float _spitch;
        private static float _syaw;
        private static float _sroll;
        // debug：限制日志频率
        private static float _lastDbg = -1f;
        // 鼠标拖动时间（线性加速：拖动越久灵敏度越高，上限 1.2 倍）
        private static float _dragTime;
        // aim 惯性平滑角速度（绕相机 up/right，度/帧；仿 MouseLook 线性摄像机：鼠标给增量、阻尼衰减、停后漂移）
        private static float _aimVx;
        private static float _aimVy;
        // C(轨道/自由视角)期间键盘人工锁存：C+键盘有操作后即锁住，直到松开 C 前 aim 都不操纵飞机（2026-09-07 用户）
        private static bool _cManual;
        // aim 世界竖直极点钳（2026-09-08 用户：aim 到 ±90° 视角抽搐）：|aim.y| ≤ cos(1°) ≈0.99985 → 最大俯仰 ≈±89°
        private const float kPoleLimY = 0.99985f;
        // 光标：DirectFlight 是否锁定了光标（只解锁自己锁的，退出/关鼠标飞控时还原，不覆盖 MoreCamera）
        private static bool _cursorLocked;

        // 动力读数（MotionController 只读属性，反射读取；缺则阻尼项为 0 不炸）
        private static PropertyInfo _pPitchRate;
        private static PropertyInfo _pBankAngle;
        private static PropertyInfo _pBankRate;

        /// <summary>鼠标自己的 aim（与对外/飞控用的 DirectFlightState.AimDir 分开存）：
        /// 失速时会让 AimDir 顶替成"指向正下方"的虚拟 aim，鼠标这份要留着，失速结束好自动飞回来。</summary>
        private static Vector3 _mouseAim;

        // ---- 诊断量（飞行姿态日志用：定位抖动/回正问题）----
        /// <summary>C 键手动模式（键盘接管、未按的轴清零）——日志里区分"手动飞"与"aim 飞控"。</summary>
        internal static bool IsCManual { get { return _cManual; } }
        internal static float DiagOffAng, DiagPitchSmall, DiagPitchLarge, DiagRollSmall, DiagRollLarge;
        internal static float DiagF45, DiagFaceIntent;
        internal static float DiagPitchDampTerm, DiagRollDampTerm;
        internal static float DiagYaw, DiagLatErr;

        /// <summary>战雷 Instructor：鼠标 aim → 误差分解 → 俯仰/坡度 PD → 平滑 → ActiveCommand=(pitch,yaw,roll)。
        /// 失速**不**在这里处理：控制律照常吃鼠标 aim，失速由 DirectFlightStall 直接作用于机体
        /// （下沉 + 转机体低头），杆量完全不受失速影响。</summary>
        internal static void ComputeRc(FixedWingFlightPhysics fw, ObjectBase host)
        {
            try
            {
                if (fw == null || host == null || host.transform == null) return;
                var cfg = DirectFlightConfig.Loaded;
                Transform t = host.transform;

                // C 绕机观察中：鼠标只转视角、不计入飞控 aim（和 LeftAlt 冻结一样跳过鼠标积分）
                // ★ 0.8.7 用户要求：按住 C 时焦点白圈跟随**机头实际指向**；松开 C 后 aim 停在机头，
                //   相机自然转回机头方向。这里直接读 C 键，而不是等 DirectFlightCamera.OrbitHeld
                //   （UpdateChase 在本函数之后才跑，晚一帧会先按旧的 aim 锁 _cvBase）。
                bool cLook = cfg.ChaseLookKey != KeyCode.None && Input.GetKey(cfg.ChaseLookKey);
                bool cHold = cLook || DirectFlightCamera.OrbitHeld;
                // 复用已有判定：只有 C + WASDQE 真正操作过之后才进入 _cManual；
                // 单纯按住 C 不算，白圈不会自己跑去机头。
                if (!cHold)
                    _cManual = false;
                else if (IsKey(cfg.PitchUp) || IsKey(cfg.PitchDown) || IsKey(cfg.RollLeft)
                         || IsKey(cfg.RollRight) || IsKey(cfg.YawLeft) || IsKey(cfg.YawRight))
                    _cManual = true;
                bool frozen = (cfg.LookFreezeKey != KeyCode.None && Input.GetKey(cfg.LookFreezeKey)) || cHold;

                // ===== aim：世界系、以相机视轴为基准（用户语义：飞机动不回馈 aim、镜头只随鼠标）=====
                if (!frozen)
                {
                    float mxRaw = Input.GetAxis("Mouse X");
                    float myRaw = Input.GetAxis("Mouse Y");
                    // 线性加速：拖动时间越长灵敏度越高（静止清零，上限 1.2 倍，约 0.5s 涨满）
                    if (Mathf.Abs(mxRaw) > 0.001f || Mathf.Abs(myRaw) > 0.001f)
                        _dragTime += Time.unscaledDeltaTime;
                    else
                        _dragTime = 0f;
                    float accel = 1f + Mathf.Clamp01(_dragTime / 0.5f) * 0.2f;
                    float g = cfg.MouseStickGain * accel;
                    Vector3 aimW = _mouseAim.sqrMagnitude > 0.01f ? _mouseAim.normalized : t.forward;
                    Camera cam = DirectFlightHud.MainCam(); // 第三人称主相机（取不到则退化为机体轴）
                    Vector3 upA = cam != null ? cam.transform.up : t.up;
                    Vector3 rA = cam != null ? cam.transform.right : t.right;
                    float mx = mxRaw * g;
                    float my = myRaw * g;
                    if (cfg.MouseFlightInvertY) my = -my;
                    // 2026-09-07 用户：aim 自身随鼠标平滑移动（仿 MoreCamera MouseLook+线性摄像机）——
                    // 鼠标给角速度增量、阻尼衰减、鼠标停后 aim 漂移渐停；cfg MouseAimSmooth=false 回旧 1:1。
                    if (cfg.MouseAimSmooth)
                    {
                        float dt = Mathf.Max(0.0001f, Time.unscaledDeltaTime);
                        float damp = Mathf.Pow(cfg.MouseAimDamping, dt * 60f);
                        float maxVel = Mathf.Max(0.05f, g * 0.5f);
                        _aimVx = Mathf.Clamp(_aimVx + mx * 0.05f, -maxVel, maxVel);
                        _aimVy = Mathf.Clamp(_aimVy + my * 0.05f, -maxVel, maxVel);
                        aimW = (Quaternion.AngleAxis(_aimVx, upA) * aimW).normalized;   // 左右
                        aimW = (Quaternion.AngleAxis(-_aimVy, rA) * aimW).normalized;   // 上下（负=上拉）
                        _aimVx *= damp;
                        _aimVy *= damp;
                    }
                    else
                    {
                        _aimVx = mx;  // 旧 1:1：直接以当帧输入为速度，避免下帧开平滑时残留漂移
                        _aimVy = my;
                        aimW = (Quaternion.AngleAxis(mx, upA) * aimW).normalized;   // 左右
                        aimW = (Quaternion.AngleAxis(-my, rA) * aimW).normalized;   // 上下
                    }
                    // aim 顶到世界竖直极点(±90°)会让相机 LookRotation 万向锁/up 参考翻转 → 视角抽搐（2026-09-08 用户）。
                    // 钳 aim 到离世界竖直 ≥1°，即最大俯仰 ≈±89°（视觉上仍像正上/正下，但不触极点）。
                    if (aimW.y > kPoleLimY || aimW.y < -kPoleLimY)
                    {
                        aimW.y = aimW.y > 0f ? kPoleLimY : -kPoleLimY;
                        aimW.Normalize();
                    }
                    _mouseAim = aimW; // 只存鼠标这一份；对外 AimDir 下面按需顶替
                }
                else
                {
                    _aimVx = 0f; // C/冻结时清零，避免放开后残留 aim 漂移
                    _aimVy = 0f;
                    // C + WASDQE 手动模式：把鼠标 aim 同步到机头实际指向 → 白圈跟机头；
                    // 只按住 C 不进这个分支（_cManual=false）。松开 C 后 aim 留在机头，相机回机头。
                    if (_cManual)
                        _mouseAim = t.forward;
                }

                // ===== 生效 aim =====
                // 控制律吃的是鼠标那份 aim（_mouseAim）；失速时只把**对外显示/相机**的 AimDir 换成
                // "指向正下方"的虚拟 aim（DirectFlightPilot.StallAimDir），飞控/杆量完全不受影响。
                Vector3 aw = _mouseAim.sqrMagnitude > 0.01f ? _mouseAim.normalized
                             : (DirectFlightState.AimDir.sqrMagnitude > 0.01f ? DirectFlightState.AimDir.normalized : t.forward);
                DirectFlightState.AimDir = DirectFlightPilot.IsStalled(fw)
                    ? DirectFlightPilot.StallAimDir(t, DirectFlightPilot.StallAmount(fw))
                    : aw;
                // 显示用相对机体偏角（仅诊断）
                Vector3 lc = t.InverseTransformDirection(aw);
                DirectFlightState.AimYawDeg = Mathf.Atan2(lc.x, Mathf.Abs(lc.z)) * Mathf.Rad2Deg;
                DirectFlightState.AimPitchDeg = Mathf.Asin(Mathf.Clamp(lc.y, -1f, 1f)) * Mathf.Rad2Deg;
                Vector3 local = t.InverseTransformDirection(aw); // aim 相对机体：x 右+ / y 上+ / z 前+

                // ===== 战雷 Instructor 控制律（WT director + PD + bank-to-turn；大角度滚转朝向 + 45°过渡）=====
                float offAng = Mathf.Acos(Mathf.Clamp(local.z, -1f, 1f)) * Mathf.Rad2Deg; // 机头-aim 夹角
                float bankNow = GetRate(_pBankAngle, "BankAngle", fw);
                float pitchRate = GetRate(_pPitchRate, "PitchRate", fw);
                float bankRate = GetRate(_pBankRate, "BankRate", fw);

                // ===== 世界系合成误差：航向差 + 仰角差 =====
                // 机体系的 local.x/local.y 在带坡度时会把“横向 AIM”投影到 local.y，
                // 于是横移 AIM 会平白产生俯仰指令、把机头带下去。这里改用世界航向/仰角：
                // 横向只进滚转/偏航，纵向只进俯仰，互不耦合。
                float fwdYawW = Mathf.Atan2(t.forward.x, t.forward.z) * Mathf.Rad2Deg;
                float aimYawW = Mathf.Atan2(aw.x, aw.z) * Mathf.Rad2Deg;
                float headingErr = Mathf.DeltaAngle(fwdYawW, aimYawW); // + = aim 在右
                float fwdElW = Mathf.Asin(Mathf.Clamp(t.forward.y, -1f, 1f)) * Mathf.Rad2Deg;
                float aimElW = Mathf.Asin(Mathf.Clamp(aw.y, -1f, 1f)) * Mathf.Rad2Deg;
                float elevErr = Mathf.DeltaAngle(fwdElW, aimElW);      // + = aim 在上

                // ===== 两套律 + f45 混合（2026-09-10 用户："还原到改成完全战雷式之前"）=====
                //   小角度（< 起始阈值）：bank-to-turn —— 横向误差 → 目标坡度，PD 滚到该坡度
                //   大角度（> 起始阈值+过渡宽度）：滚转朝向 —— 机背滚到 aim 法向，对齐后拉杆
                //   中间用 f45 线性混合；阈值见 MouseLargeAngleStartDeg / BlendDeg（用户要求都取 1°）。
                // ---- 小角度（战雷式 bank-to-turn）----
                float pitchBoost = 1.35f + 0.7f * Mathf.Clamp01(offAng / 15f);
                // 接近 aim 时追加俯仰角速率阻尼：抑制对到 aim 后升降舵上下抖
                float pitchDampEff = cfg.MousePitchDamp;
                if (cfg.MousePitchDampNearAimEnabled && cfg.MousePitchDampNearAimDeg > 0.1f)
                {
                    float nearP = Mathf.Clamp01((cfg.MousePitchDampNearAimDeg - offAng) / cfg.MousePitchDampNearAimDeg);
                    pitchDampEff += cfg.MousePitchDampNearAimAdd * nearP;
                }
                // 注意：MousePitchGain 是按“正弦误差 0..1”标定的，这里必须用 sin(仰角差)，
                // 不能直接喂度数（4°/° 会让 0.25° 误差就满杆 → 准星附近升降舵来回抖）。
                float elevErrSin = Mathf.Sin(elevErr * Mathf.Deg2Rad);
                float pitchSmall = -elevErrSin * cfg.MousePitchGain * pitchBoost - pitchRate * pitchDampEff;
                // 坡度升力损失补偿：坡度 φ 时升力竖直分量减少，需要拉杆/抬头保持机头水平。
                // n = 1/cosφ，额外抬头 ≈ (n-1)×MouseBankPitchComp（负=抬头，与本文件符号约定一致）。
                // 接近 aim 时淡出：否则补偿与仰角误差互相对抗 → 升降舵上下抖。
                if (cfg.MouseBankPitchComp > 0.001f)
                {
                    float cosB = Mathf.Max(0.2f, Mathf.Cos(bankNow * Mathf.Deg2Rad));
                    float compFade = cfg.MouseBankPitchCompFadeDeg > 0.1f
                        ? Mathf.Clamp01(offAng / cfg.MouseBankPitchCompFadeDeg)
                        : 1f;
                    pitchSmall -= (1f / cosB - 1f) * cfg.MouseBankPitchComp * compFade;
                }
                float targetBank = cfg.MouseBankPerDeg > 0.01f
                    ? Mathf.Clamp(-headingErr * cfg.MouseBankPerDeg, -cfg.MouseBankMaxDeg, cfg.MouseBankMaxDeg)
                    : Mathf.Clamp(-Mathf.Sin(headingErr * Mathf.Deg2Rad) * cfg.MouseRollLateralDeg, -cfg.MouseBankMaxDeg, cfg.MouseBankMaxDeg);
                // 滚转 D 项：接近 aim（off 小）时追加阻尼，抑制"对到 aim 后 bank 来回摆"的极限环
                // （2026-11-11 用户实测；气动模拟关时原版滚转回路没有 SAS 阻尼）。
                float nearAimW = cfg.MouseRollDampNearAimEnabled
                    ? Mathf.Clamp01((cfg.MouseRollDampNearAimDeg - offAng) / Mathf.Max(1f, cfg.MouseRollDampNearAimDeg))
                    : 0f;
                float rollDampEff = cfg.MouseRollDamp + cfg.MouseRollDampNearAimAdd * nearAimW;
                float rollSmall = (targetBank - bankNow) * cfg.MouseBankHold - bankRate * rollDampEff;

                // ---- 大角度（滚转朝向）：机背滚到 aim 垂直机头的法向，对齐后拉杆 ----
                Vector3 an = aw - t.forward * Vector3.Dot(aw, t.forward);
                Vector3 uDes = an.sqrMagnitude > 1e-6f ? an.normalized : t.up;
                float dotUD = Mathf.Clamp(Vector3.Dot(t.up, uDes), -1f, 1f);
                float gap = Mathf.Acos(dotUD) * Mathf.Rad2Deg;                       // 机背与目标法向的角距
                float sinS = Vector3.Dot(Vector3.Cross(t.up, uDes), t.forward);
                float rollLarge = Mathf.Clamp((sinS >= 0f ? 1f : -1f) * gap / Mathf.Max(1f, cfg.MouseLargeRollDivDeg), -1f, 1f);
                float rollDone = 1f - Mathf.Clamp01(gap / Mathf.Max(0.5f, cfg.MouseLargeAlignGapDeg));
                float pitchLarge = -rollDone;                                        // 对齐后拉正杆（上仰）

                // ---- 过渡（阈值 = MouseLargeAngleStartDeg，宽度 = MouseLargeAngleBlendDeg）----
                // 大角度意图：横向偏（原逻辑）**或** aim 明显低于机头（机腹朝上/AIM 朝下需要滚过来拉）。
                float latIntent = Mathf.Clamp01(Mathf.Abs(local.x) / Mathf.Max(0.02f, cfg.MouseLargeFaceLatX));
                float downIntent = cfg.MouseLargeDownDeg > 0.01f
                    ? Mathf.Clamp01((-elevErr - cfg.MouseLargeDownDeg) / Mathf.Max(0.05f, cfg.MouseLargeDownBlendDeg))
                    : 0f;
                float faceIntent = Mathf.Max(latIntent, downIntent);
                // 大角度滚转朝向律的最小总偏角门限：小横向 AIM（如 2°）不触发“机背滚到 aim 法向”的 90° 滚转。
                float largeGate = cfg.MouseLargeAngleMinOffDeg > 0.01f
                    ? Mathf.Clamp01((offAng - cfg.MouseLargeAngleMinOffDeg) / Mathf.Max(0.05f, cfg.MouseLargeAngleMinOffBlendDeg))
                    : 1f;
                float f45 = cfg.MouseLargeAngleEnable
                    ? Mathf.Clamp01((offAng - cfg.MouseLargeAngleStartDeg) / Mathf.Max(0.05f, cfg.MouseLargeAngleBlendDeg)) * faceIntent * largeGate
                    : 0f;
                float pitch = Mathf.Lerp(pitchSmall, pitchLarge, f45);
                float roll = Mathf.Lerp(rollSmall, rollLarge, f45);

                // 诊断量落盘（供飞行姿态日志）
                DiagOffAng = offAng; DiagPitchSmall = pitchSmall; DiagPitchLarge = pitchLarge;
                DiagRollSmall = rollSmall; DiagRollLarge = rollLarge;
                DiagF45 = f45; DiagFaceIntent = faceIntent;
                DiagPitchDampTerm = -pitchRate * pitchDampEff;
                DiagRollDampTerm = -bankRate * rollDampEff;

                // ---- 偏航（小误差咬指针，2026-09-07 用户"靠近 aim 时偏航要修正"）：off<20° 生效 ----
                float latErr = headingErr; // 诊断：世界航向差（横向 AIM）
                // 锥角/过渡宽度可调（2026-09-10：原写死 20°/12°，用户"准星回正极慢"→ 放宽到 30°）
                float yawWeight = Mathf.Clamp01((cfg.MouseYawConeDeg - offAng) / Mathf.Max(1f, cfg.MouseYawConeFadeWideDeg));
                // 偏航按航向误差归一化：小横向 AIM 只给很小的舵，避免满舵侧滑把机头带下去；
                // 大误差到 MouseYawFullDeg 才满偏航。MouseYawFullDeg=0 回旧的“度×MouseYawGain”。
                float yawN = cfg.MouseYawFullDeg > 0.1f
                    ? Mathf.Clamp(headingErr / cfg.MouseYawFullDeg, -1f, 1f)
                    : headingErr;
                float yaw = yawN * cfg.MouseYawGain * yawWeight;
                // 自动协调舵（2026-09-10：气动偏航模型默认关掉后，协调舵改由**控制律**发）：
                // 玩家不踩舵时用方向舵把侧滑 β 压回 0。β>0（速度矢量偏右）→ 右舵（正）消掉它。
                if (cfg.AeroSimEnabled && cfg.AeroAutoCoordEnabled
                    && Mathf.Abs(yaw) < Mathf.Max(0.01f, cfg.AeroAutoCoordStickThresh))
                    yaw = Mathf.Clamp(DirectFlightAero.SideslipDeg * cfg.AeroAutoCoordGain, -1f, 1f);
                // 偏航轴额外叠加值（2026-09-10 用户："直接加一个额外的值在偏航轴上"）——cfg MouseYawCmd，0=不加
                yaw += cfg.MouseYawCmd;
                DiagYaw = yaw; DiagLatErr = latErr;

                // ---- 键盘按轴覆盖（权威符号，同 RC/游戏原版）----
                // `_cManual` 已在方法开头按"C + WASDQE 有操作"更新；这里只负责按轴给量。
                // 俯仰：PitchUp 键（默认 S，"反转Y轴"约定）= 抬头 → −1（controlInput.x 负=抬头）
                if (IsKey(cfg.PitchUp)) pitch = -1f; else if (IsKey(cfg.PitchDown)) pitch = 1f; else if (_cManual) pitch = 0f;
                if (IsKey(cfg.RollLeft)) roll = 1f; else if (IsKey(cfg.RollRight)) roll = -1f; else if (_cManual) roll = 0f;
                if (IsKey(cfg.YawLeft)) yaw = -1f; else if (IsKey(cfg.YawRight)) yaw = 1f; else if (_cManual) yaw = 0f;

                // ---- 符号校准：只由 cfg AxisSign* 决定（某轴反 → 只改对应 AxisSign*，勿改公式）----
                pitch *= cfg.AxisSignPitch;
                roll *= cfg.AxisSignRoll;
                yaw *= cfg.AxisSignYaw;
                pitch = Mathf.Clamp(pitch, -1f, 1f);
                roll = Mathf.Clamp(roll, -1f, 1f);
                yaw = Mathf.Clamp(yaw, -1f, 1f);

                // ---- debug（~10Hz）：打印逐拍制导量，便于对照"它怎么动" ----
                float nowD = Time.unscaledTime;
                if (nowD - _lastDbg >= 0.1f)
                {
                    _lastDbg = nowD;
                    DirectFlightDebug.Diag(
                        $"MF off={offAng:0.0} f45={f45:0.00} gap={gap:0.0} bank={bankNow:0.0} " +
                        $"P={pitch:0.00} R={roll:0.00} Y={yaw:0.00} dR={rollDampEff:0.0000} " +
                        $"hdg={headingErr:0.0} el={elevErr:0.0} lx={local.x:0.00} ly={local.y:0.00} lz={local.z:0.00}");
                }

                // ---- 输出平滑（Lerp 系数 cfg.ControlSmoothing，默认 0.35/帧）----
                _spitch = Mathf.Lerp(_spitch, pitch, cfg.ControlSmoothing);
                _syaw = Mathf.Lerp(_syaw, yaw, cfg.ControlSmoothing);
                _sroll = Mathf.Lerp(_sroll, roll, cfg.ControlSmoothing);

                DirectFlightState.ActiveCommand = new Vector3(_spitch, _syaw, _sroll); // (pitch,yaw,roll)
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 鼠标飞控(ComputeRc)异常: " + e);
            }
        }

        /// <summary>重置平滑（进驾驶、关鼠标飞控时调用，避免旧残值）。</summary>
        internal static void ResetState()
        {
            _spitch = 0f; _syaw = 0f; _sroll = 0f;
            _lastDbg = -1f;
            _cursorLocked = false;
            _dragTime = 0f;
            _aimVx = 0f; _aimVy = 0f;
            _cManual = false;
            _mouseAim = Vector3.zero;
        }

        private static float GetRate(PropertyInfo cached, string name, FixedWingFlightPhysics fw)
        {
            try
            {
                var pi = cached;
                if (pi == null)
                {
                    pi = AccessTools.Property(typeof(MotionController), name);
                    if (pi == null) return 0f;
                    if (name == "PitchRate") _pPitchRate = pi;
                    else if (name == "BankAngle") _pBankAngle = pi;
                    else _pBankRate = pi;
                }
                object v = pi.GetValue(fw, null);
                return v is float f ? f : 0f;
            }
            catch { return 0f; }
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
                // 让系统光标一帧一帧地闪（2026-12-06 用户：“光标每秒闪烁一次”）。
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
