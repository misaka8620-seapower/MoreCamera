using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// CIWS 弹丸**实际碰撞伤害**补丁。
    ///
    /// - 敌机/导弹：原版 `ResolveFireTick` 照常跑，这里再按 `CiwsBallistics` 加一份碰撞伤害（用户接受双算）。
    /// - 舰船/潜艇/地面：原版 `ProcessCollision` 只有在 `命中的 ObjectBase == t._targetObject` 时才建
    ///   `Blastzone`；没有锁定/目标标签时直接 return（用户实测"打船完全不结算"）。
    ///   这里在 `t._targetObject` 不匹配（包含 null）时，按原版同款 `Blastzone` 参数补一次爆炸，
    ///   保证弹丸实际命中舰船就结算；如果目标标签本身匹配，则跳过，交给原版，避免双爆炸。
    /// </summary>
    [HarmonyPatch(typeof(CIWS), "ProcessCollision")]
    internal static class DirectFlightCiwsCollisionDamagePatch
    {
        private static FieldInfo _baseSystemF;

        [HarmonyPrefix]
        static void Prefix(CIWS __instance, RaycastHit actualHit, CIWS.Tracer t)
        {
            try
            {
                if (!DirectFlightState.IsActive || __instance == null) return;
                if (_baseSystemF == null) _baseSystemF = AccessTools.Field(typeof(CIWS), "_baseSystem");
                var sys = _baseSystemF?.GetValue(__instance) as WeaponSystemCIWS;
                if (sys == null || !ReferenceEquals(sys._baseObject, DirectFlightState.Piloted)) return;
                if (actualHit.transform == null) return;

                ObjectBase hit = actualHit.transform.root.GetComponentInChildren<ObjectBase>();
                if (hit == null || hit.IsDestroyed || hit._externalDestructionNotified) return;

                var ap = sys._ammoForEngage?._ap;
                if (ap == null) return;

                bool isAir = hit.IsAirUnit || hit is WeaponBase || hit.isAirTarget();
                // 不筛阵营：弹丸实际命中谁就结算谁（友军飞机/舰船也一样）。
                if (isAir)
                {
                    // 空对空：原版 ResolveFireTick 仍在跑，这里再加一份实际碰撞伤害（用户接受双算）
                    var durability = CiwsBallistics.GetDurability(hit);
                    float damage = CiwsBallistics.CiwsEffectiveDamage(ap, in durability);
                    if (damage <= 0f) return;
                    float varied = CiwsBallistics.VariedHitDamage(damage, (float)Globals._rnd.NextDouble());
                    hit._ciwsDamageTaken += varied;
                    hit._ciwsHitsTaken++;
                    if (hit._ciwsDamageTaken >= durability._health)
                        sys.InterceptAirTarget(hit);
                    return;
                }

                // 舰船/潜艇/地面：目标标签匹配时原版自己会爆炸，别再补；不匹配（含无锁 null）才补
                if (hit.isUnit() && !ReferenceEquals(t._targetObject, hit))
                {
                    Blastzone blastzone = new Blastzone(ap, actualHit.point, t._dir, sys._baseObject);
                    float displacement = 1000f;
                    if (hit is Vessel vessel) displacement = vessel.VP._displacement;
                    else if (hit is Submarine submarine) displacement = submarine.SP._displacement;
                    if (displacement < 500f)
                    {
                        if ((float)sys._fireRatePerMinute > 999f)
                        {
                            blastzone._impactSizeUnity = 0.06f;
                            blastzone._createSplash = true;
                        }
                        blastzone._penetrationRange = 0.06f;
                    }
                    blastzone.CreateExplosion();
                    sys._baseObject?._taskforce?.RecordCiwsHitUnit(sys);

                    var ep = new EffectParameters(ap.getEffectToPlay(hit), actualHit.point);
                    ep._hit = actualHit;
                    ep._decalClassName = ap._decalClass;
                    ep._decalScale = ap.getDecalScaleForImpactSize();
                    Singleton<EffectsManager>.Instance.spawnEffect(ep);
                }
            }
            catch { }
        }
    }

    /// <summary>
    /// 0.8.7 CIWS 曳光/弹丸的目标标签补丁。
    ///
    /// 新的 `CIWS.update → CtrateTraces` 给每颗曳光写 `_targetObject = _currentClosestTarget`；
    /// `CIWS.ProcessCollision` 又要求 `命中的 ObjectBase == t._targetObject` 才结算（舰船/地面爆炸伤害）。
    /// 本 mod 为了不让原版交战链抢炮，把 `_currentClosestTarget` 清成 null → 曳光 `_targetObject` 永远 null，
    /// 于是“直飞弹丸命中舰船/地面”也只出水花、不结算。
    ///
    /// 这里在 `CIWS.update` 调用期间**临时**把 `_currentClosestTarget` 设成 mod 的 `_burstTarget`，
    /// update 返回后立刻还原 null。原版 AI 交战链不在这个调用栈里，所以不会醒；
    /// CtrateTraces 会正常给新曳光打目标标签，直飞命中就能结算。
    /// （对空目标，原版 ProcessCollision 的 IsAirUnit 分支本身不扣血；空对空仍走 ResolveFireTick 概率模型。）
    /// </summary>
    [HarmonyPatch(typeof(CIWS), "update")]
    internal static class DirectFlightCiwsTracerTargetPatch
    {
        private struct State { public bool Applied; public ObjectBase Old; }
        private static FieldInfo _baseSystemF;
        private static FieldInfo _burstF;
        private static FieldInfo _tracersF;

        [HarmonyPrefix]
        static void Prefix(CIWS __instance, out State __state)
        {
            __state = default;
            try
            {
                if (!DirectFlightState.IsActive || __instance == null) return;
                if (_baseSystemF == null) _baseSystemF = AccessTools.Field(typeof(CIWS), "_baseSystem");
                var sys = _baseSystemF?.GetValue(__instance) as WeaponSystemCIWS;
                if (sys == null || !ReferenceEquals(sys._baseObject, DirectFlightState.Piloted)) return;
                if (_burstF == null) _burstF = AccessTools.Field(typeof(WeaponSystemCIWS), "_burstTarget");
                var tgt = _burstF?.GetValue(sys) as ObjectBase;
                if (tgt == null || tgt.transform == null || tgt.IsDestroyed) return;

                __state.Applied = true;
                __state.Old = sys._currentClosestTarget;
                sys._currentClosestTarget = tgt;

                // 已在空中的曳光也补标签（只补 null 的，不覆盖旧目标）
                if (_tracersF == null) _tracersF = AccessTools.Field(typeof(CIWS), "_tracerPositions");
                if (_tracersF?.GetValue(__instance) is IList<CIWS.Tracer> list)
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        var tr = list[i];
                        if (tr._targetObject == null)
                        {
                            tr._targetObject = tgt;
                            list[i] = tr;
                        }
                    }
                }
            }
            catch { }
        }

        [HarmonyPostfix]
        static void Postfix(CIWS __instance, State __state)
        {
            if (!__state.Applied || __instance == null) return;
            try
            {
                var sys = _baseSystemF?.GetValue(__instance) as WeaponSystemCIWS;
                if (sys != null) sys._currentClosestTarget = __state.Old;
            }
            catch { }
        }
    }

    /// <summary>
    /// 驾驶写入补丁：FixedWingFlightPhysics.OnUpdate() 的 Postfix。
    /// 为什么在这写：原版 OnUpdate 内含"键盘手操块"（门控 selected==aircraft && _playerCommandOverride），
    /// 它先清 controlInput 再按 W/S/Q/E/A/D 写原始键——若只在 Driver.Update 写字段，同一帧里原版 OnUpdate
    /// 可能在后面把我们的值清掉。挂 OnUpdate Postfix 后，原版写完我们再覆盖为 mod 值，帧内终值必是我们的，
    /// 下一物理步（CalculateInput/UpdateThrottle）读到的一定是 mod 值。
    /// </summary>
    [HarmonyPatch(typeof(FixedWingFlightPhysics), "OnUpdate")]
    internal static class DirectFlightInputPatch
    {
        private static FieldInfo _betaCmdField;

        [HarmonyPostfix]
        static void Postfix(FixedWingFlightPhysics __instance)
        {
            try
            {
                if (!DirectFlightState.IsActive) return;
                if (__instance == null) return;
                if (!ReferenceEquals(DirectFlightState.Fw, __instance)) return; // 不是我们在驾的这架 → 不写

                // 重申接管（与 Tick 一致，防原版/其它逻辑在中间改回）
                __instance.controlOverride = true;
                __instance.controlInput = DirectFlightState.ActiveCommand;

                // ★ 0.8.7 固定翼物理把偏航改成"侧滑角"：FlyAerodynamics 里 YawRate=0，
                //   Sideslip 由私有字段 _betaCmd 驱动；controlInput.y 只写入 NormedYawControlDemand（HUD），
                //   不再参与机体旋转。原版手操块也只写 controlInput.y，所以 Q/E 在 0.8.7 里等于失效。
                //   这里把 mod 的 yaw 杆量按原版 AI 的约定（controlInput.y×3）转成 _betaCmd。
                //   2026-11-11：默认改由 DirectFlightDirectYaw 接管（直接转航向角速度）→ 此时把 _betaCmd 清 0；
                //   关掉 DirectYawEnabled 才回这条侧滑路径。气动模型自己接管时不写，避免双算。
                var cfg = DirectFlightConfig.Loaded;
                if (_betaCmdField == null) _betaCmdField = AccessTools.Field(typeof(FixedWingFlightPhysics), "_betaCmd");
                if (_betaCmdField != null)
                {
                    if (cfg.AeroSimEnabled && cfg.AeroYawMomentEnabled)
                    {
                        // 本 mod 气动模型自己接管偏航力矩：不碰
                    }
                    else if (DirectFlightDirectYaw.OwnsYaw(cfg))
                    {
                        // 直接偏航通道接管（2026-11-11）：偏航杆量已直接转航向，清掉侧滑命令，
                        // 避免"侧滑侧力 + 偏航旋转"双算。
                        _betaCmdField.SetValue(__instance, 0f);
                    }
                    else
                    {
                        _betaCmdField.SetValue(__instance, Mathf.Clamp(DirectFlightState.ActiveCommand.y * 3f, -3f, 3f));
                    }
                }

                DirectFlightPilot.WriteThrottle(__instance,
                    DirectFlightPilot.RawForThrottle(__instance, DirectFlightState.ActiveThrottle, DirectFlightState.BrakeActive));
            }
            catch { /* 退出/销毁瞬间访问失败不阻断（防 Alt+F4 时对象已销毁抛异常） */ }
        }
    }

    /// <summary>
    /// 油门即时化（2026-09-06 用户"按推力算/去掉逼近"）：
    /// 原版 UpdateThrottle 用 MoveTo(Throttle, throttleInput, |throttleInput|×_velocityGain×dt, 0, 1) 让实际推力
    /// 慢慢爬 → 大油门要数秒才到位。Prefix 驾驶本机时直接把 Throttle 设成 Clamp01(throttleInput)（Throttle∈0..1，
    /// 负 throttleInput 归 0 怠速），随后放行原版：MoveTo 已到位即 no-op，原版继续按新 Throttle 算
    /// ThrustForce = engineCount×Lerp(_idleThrust,_maxWetThrust,Throttle)——引擎推力曲线/减速板逻辑原样保留，
    /// 只是去掉了逼近（减速板触发仍是 Throttle≈0 且 throttleInput≤-0.75，负输入先把 Throttle 降到 0 再展板）。
    /// </summary>
    [HarmonyPatch(typeof(FixedWingFlightPhysics), "UpdateThrottle")]
    internal static class DirectFlightThrottlePatch
    {
        private static FieldInfo _throttleField;
        private static FieldInfo _throttleInputField;

        [HarmonyPrefix]
        static void Prefix(FixedWingFlightPhysics __instance)
        {
            try
            {
                if (!DirectFlightState.IsActive) return;
                if (!ReferenceEquals(DirectFlightState.Fw, __instance)) return;
                if (_throttleField == null) _throttleField = AccessTools.Field(typeof(FixedWingFlightPhysics), "Throttle");
                if (_throttleInputField == null) _throttleInputField = AccessTools.Field(typeof(FixedWingFlightPhysics), "throttleInput");
                if (_throttleField == null || _throttleInputField == null) return;
                object inp = _throttleInputField.GetValue(__instance);
                float t = inp is float f ? f : 0f;
                _throttleField.SetValue(__instance, Mathf.Clamp01(t));
            }
            catch { /* 油门即时化失败不影响其它 */ }
        }
    }

    /// <summary>
    /// 驾驶输入独占 + Esc 吞键退驾驶（2026-09-05 用户要求）：
    /// 进入驾驶后屏蔽原版相机 WASD/QE/方向键/缩放/鼠标拖转等处理（避免与我们抢 WASD/QE）；按 Esc 只退出驾驶、
    /// 不弹游戏暂停菜单（吞掉那一次 Esc）。方法逐个动态解析（TypeByName + AccessTools.Method），
    /// 版本不匹配/不存在时只跳过该条，不阻断加载。prefix 返回 false = 驾驶激活时让原版方法不执行。
    /// </summary>
    internal static class DrivingInputGuard
    {
        private static bool _hooked;

        internal static void ApplyAll(Harmony harmony)
        {
            if (_hooked) return;
            _hooked = true;
            // 原版相机 WASD/QE/方向键/缩放/鼠标拖转/观察点平移入口（见 _analysis/seapower.il 结论）：
            // InputHandler.OnUpdate 把这些键写成 CameraManager 状态字段，各相机 Update 消费。驾驶时直接让消费方 no-op。
            // （Free 相机 WASD 走 RenderPosition.moveInDirection——驾驶走 Follow 相机不用它，故不拦，避免误伤其它调用）
            Guard(harmony, "SeaPower.CameraBase", nameof(BlockAll),
                "handleRotation", "handleFOVZoomOverride");
            Guard(harmony, "SeaPower.FollowCamera", nameof(BlockAll),
                "handleZoom", "handleSecondaryTranslation");
            Guard(harmony, "SeaPower.FreeCamera", nameof(BlockAll), "handleZoom");
            Guard(harmony, "SeaPower.CameraManager", nameof(BlockAll),
                "panUp", "panDown", "panLeft", "panRight", "panNeutral");
            // 原版 handleMouseInputs 里直接读原始 Input.GetKey("left shift"/"left ctrl"/"left alt") 判"组合键"
            // （点选单位/攻击指令的修饰符、TerrainPainter 标志），不走 KeyBinding 表 → 上面的按键隔离管不到。
            // 驾驶时 Shift/Ctrl 是常按的油门键，原版会一直看见"按住修饰键"，故这条也一起独占（避免误点选/误下指令）。
            Guard(harmony, "SeaPower.InputHandler", nameof(BlockAll), "handleMouseInputs");
            Guard(harmony, "SeaPower.CancelAction", nameof(BlockEscCancel), "cancel");
            DrivingKeyIsolation.ApplyAll(harmony);   // 按键功能隔离（本 mod 用到的键不再触发原版功能）
            DirectFlightDebug.Info("DirectFlight: 驾驶输入独占 + Esc 吞键补丁已尝试挂载（缺失方法自动跳过）");
        }

        /// <summary>prefix：驾驶激活时返回 false 屏蔽原版该方法；否则放行。</summary>
        private static bool BlockAll()
        {
            return !DirectFlightState.IsActive;
        }

        private static bool _menuFieldTried;
        private static FieldInfo _menuField;

        /// <summary>
        /// Esc(Cancel) 开关暂停菜单的 prefix：驾驶激活且当前无菜单 → 退出驾驶并吞掉本次 Esc（不弹暂停菜单）；
        /// 已弹菜单（pause 中）→ 放行给游戏关菜单；未驾驶 → 原样放行。
        /// </summary>
        private static bool BlockEscCancel()
        {
            if (!DirectFlightState.IsActive) return true;
            if (MenuOpen()) return true; // 菜单已开：Esc 交给游戏关菜单
            DirectFlightPilot.Exit();
            DirectFlightDebug.Info("DirectFlight: Esc 退出驾驶（吞掉本次 Esc，未弹暂停菜单）");
            return false;
        }

        private static bool MenuOpen()
        {
            try
            {
                var ih = AccessTools.TypeByName("SeaPower.InputHandler");
                if (ih == null) return false;
                if (!_menuFieldTried)
                {
                    _menuFieldTried = true;
                    _menuField = AccessTools.Field(ih, "menuOpen");
                }
                return _menuField != null && (bool)_menuField.GetValue(null);
            }
            catch { return false; }
        }

        private static void Guard(Harmony h, string typeName, string prefixMethod, params string[] methodNames)
        {
            foreach (string m in methodNames)
            {
                try
                {
                    var type = AccessTools.TypeByName(typeName);
                    if (type == null) { DirectFlightDebug.Info($"DirectFlight: 未找到类型 {typeName}，跳过 {m}"); continue; }
                    var mi = AccessTools.Method(type, m);
                    if (mi == null) { DirectFlightDebug.Info($"DirectFlight: 未找到方法 {typeName}.{m}，跳过"); continue; }
                    h.Patch(mi, prefix: new HarmonyMethod(typeof(DrivingInputGuard), prefixMethod));
                    DirectFlightDebug.Info($"DirectFlight: 已屏蔽 {typeName}.{m}");
                }
                catch (Exception e)
                {
                    DirectFlightDebug.Info($"DirectFlight: 屏蔽 {typeName}.{m} 异常: {e}");
                }
            }
        }
    }

    // ★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★
    // ★★★ 本补丁为「游戏测试版（beta 分支）」专用 —— 2026-11-12 ★★★
    // ★  使用 PerfNow / AircraftPerformance.StoreParasiticDrag（测试版恢复的完整气动 API）。
    // ★  切回 0.9.0 正式版会 MissingMethodException；正式版请用旧 DLL。
    // ★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★★

    /// <summary>
    /// 失速模拟（2026-09-10 用户：失速速度以下要能接着减速）。
    ///
    /// 原版 FixedWingFlightPhysics.OnFixedUpdate 最后一句是
    ///   Velocity = Mathf.Clamp(Velocity, _stallSpeed*0.514444, machLimitSpeed)
    /// ——速度**永远降不到失速速度以下**，所以这游戏里飞不出失速。
    /// 这里 Postfix 把这条下限解掉：当原版结果正好被下钳（== 失速速度）时，按原版同一条算式
    /// （重力沿航迹分量 + (推力−阻力)/质量×dt，见反编译）重算一次"没被钳"的速度写回去。
    /// 只降不升：重算值高于原版值时不覆盖。
    /// </summary>
    [HarmonyPatch(typeof(FixedWingFlightPhysics), "OnFixedUpdate")]
    internal static class DirectFlightStallSpeedPatch
    {
        [HarmonyPrefix]
        static void Prefix(FixedWingFlightPhysics __instance, out float __state)
        {
            __state = -1f;
            try
            {
                var cfg = DirectFlightConfig.Loaded;
                if (cfg == null) return;
                if (!DirectFlightState.IsActive) return;
                if (!ReferenceEquals(DirectFlightState.Fw, __instance)) return;
                __state = __instance.Velocity; // 本步开始时的速度
                DirectFlightAero.Capture(__instance); // 攻角模型：记本帧起始位置（用于替换沿机头位移）
            }
            catch { }
        }

        [HarmonyPostfix]
        static void Postfix(FixedWingFlightPhysics __instance, float __state)
        {
            try
            {
                if (__state < 0f || __instance == null) return;
                var cfg = DirectFlightConfig.Loaded;
                var ap = __instance._ap as AircraftParameters;
                if (ap == null) return;

                // 攻角/推力矢量：先把航迹积分好（它决定本帧位移），失速的额外下沉等随后叠加
                DirectFlightAero.Apply(__instance);

                // 直接偏航：0.8.7 原版偏航角速度恒 0，偏航杆量在这里真正转动机头航向（气动模式让位）
                DirectFlightDirectYaw.Apply(__instance);

                if (!cfg.StallEnabled) return;

                // ---- 失速速度下限解锁：只在原版真把速度下钳了才动手 ----
                // （气动模拟开启时速度由它自己积分、本身就没有失速下限，这里跳过避免互相覆盖）
                // 节 → 米/秒；用全模型统一的有效失速速度（含增升/襟翼折算，2026-09-12 修锚点）
                float vStall = DirectFlightAero.EffectiveStallKt(ap._stallSpeed) * 0.514444f;
                if (!cfg.AeroSimEnabled && vStall > 0.1f)
                {
                    float vNow = __instance.Velocity;
                    if (vNow <= vStall + 0.05f)
                    {
                        float dt = GameTime.fixedDeltaTime;
                        // 原版这一帧的算式重放：先重力沿航迹的分量（Translate 后 position 差分推出，等价于 −forward.y·9.8·dt）
                        float vGrav = __state - __instance.transform.forward.y * 9.8f * dt;
                        if (vGrav < 0f) vGrav = 0f;

                        // 0.9.2：`PerfNow`/`AircraftPerformance` 已删除，用
                        // `ComputeDragPower()` + `InducedDrag()` 的等效阻力。
                        float dragPower = ap.ComputeDragPower();
                        float alt = __instance.transform.position.y * 67.200066f;
                        float drag = dragPower * (Atmosphere.Density(alt) / Atmosphere.Density(0f)) * vGrav * vGrav
                                   + ap.InducedDrag(vGrav, alt)
                                   + (__instance.CommandSpeedbrakeFraction > 0f ? 2f * ap._maxWetThrust : 0f);
                        float vNew = vGrav + (__instance.ThrustForce - drag) / ap.Mass * dt;

                        float floor = Mathf.Max(0f, cfg.StallFloorMps);
                        if (vNew < floor) vNew = floor;
                        if (vNew < vNow) __instance.Velocity = vNew; // 只在真的更低时写（只解锁下限，不动其它）
                    }
                }

                // ---- 失速模型（照 3PAC + 攻角判据）：算严重度 → 下沉/额外减速/直接转机体低头 ----
                // 每帧都算（攻角失速可能发生在高速）；全部不写 controlInput（玩家的杆量/鼠标 aim 不受影响）
                DirectFlightStall.ComputeSeverity(__instance);
                DirectFlightStall.ApplyPhysics(__instance);
            }
            catch { }
        }
    }

    /// <summary>
    /// 本机血条共用的"挨一下"：按来源权重扣血，返回 **true = 血条还在**（调用方 return false 拦下原版击毁）。
    /// 任何不适用的情况（没开皇牌空战 / 没在驾驶 / 不是本机 / 血已空）都返回 false = 放行原版。
    ///
    /// 计价（2026-09-11 用户："本机的 CIWS 抗性也应该是导弹×2"）——与 AceCombat mod 全场口径一致：
    /// 导弹/爆炸扣 1，机炮/CIWS 扣 cfg.AceGunHitFraction（默认 0.5 = 两发机炮顶一发导弹）。
    /// 满血 8 = 8 发导弹 或 16 次机炮/CIWS。
    /// </summary>
    internal static class DirectFlightAceHp
    {
        internal static bool Absorb(ObjectBase victim, bool gun, string source)
        {
            try
            {
                var cfg = DirectFlightConfig.Loaded;
                if (cfg == null || !cfg.AceMode) return false;
                if (!DirectFlightState.IsActive) return false;
                if (!ReferenceEquals(DirectFlightState.Piloted, victim)) return false;
                if (DirectFlightState.PilotHp <= 0f) return false; // 血空：放行原版击毁

                float dmg = gun ? Mathf.Clamp01(cfg.AceGunHitFraction) : 1f;
                DirectFlightState.PilotHp -= dmg;
                if (DirectFlightState.PilotHp <= 0f)
                {
                    DirectFlightDebug.Info("DirectFlight: 皇牌空战 本机被" + source + "命中 -"
                        + dmg.ToString("0.##") + "，血条耗尽 → 放行原版击毁");
                    return false;
                }
                DirectFlightDebug.Info("DirectFlight: 皇牌空战 本机受" + source + "命中 -"
                    + dmg.ToString("0.##") + "，剩余 HP " + DirectFlightState.PilotHp.ToString("0.##")
                    + "/8（拦截本次击毁）");
                return true;
            }
            catch { return false; }
        }
    }

    /// <summary>
    /// 本机 HP 化（2026-09-08 用户：飞机"被判定击中即毁"→ 血量制）。
    /// 原版 Aircraft.notifyOfHit：可杀(非 godMode/未毁)时把全部系统 inoperable + notifyOfExternalDestruction → 一次命中即毁。
    /// Prefix 拦下被驾驶本机：HP&gt;0 扣血并跳过原版(免毁)；HP≤0 放行原版击毁。
    ///
    /// 走路：导弹 / 近炸爆炸（Projectile.ProcessCollision、Blastzone.OnHitUnit → notifyOfHit）。
    /// **CIWS 不走这条路**（见下面的 DirectFlightCiwsInterceptPatch）。
    ///
    /// 仅对被驾对象生效；crash/落水（CheckAircraft*Terrain/WaterHit 路径）不经过 notifyOfHit，仍是即毁，不受影响。
    /// </summary>
    [HarmonyPatch(typeof(Aircraft), "notifyOfHit",
        new Type[]
        {
            typeof(RaycastHit), typeof(AmmunitionParameters.Penetration),
            typeof(AmmunitionParameters.ImpactSize), typeof(bool), typeof(float)
        })]
    internal static class DirectFlightAircraftHpPatch
    {
        [HarmonyPrefix]
        static bool Prefix(Aircraft __instance)
        {
            bool gun = DirectFlightHitSource.IsGunRound;      // 弹丸？来源由 ProcessCollision/OnHitUnit 标记
            bool absorbed = DirectFlightAceHp.Absorb(__instance, gun, gun ? "机炮" : "导弹");
            return !absorbed;                                  // 血条还在 → 拦下原版；否则放行击毁
        }
    }

    /// <summary>
    /// CIWS 对空拦截也要吃血条（2026-09-11 IL 实证 —— 这是"CIWS 一发就死"的根因）：
    /// 原版 CIWS 打**空中单位**根本不走 notifyOfHit：
    ///   CIWS.CheckCollision → CIWS.ProcessCollision（命中空中单位分支）→
    ///   WeaponSystemCIWS.InterceptAirTarget(ObjectBase target) → 方法尾部直接
    ///   `target.notifyOfExternalDestruction()`（还有 `DM._ciwsOverride` 的"永远击毁"分支）→ **一发即毁**。
    /// 所以在这里也拦一道：按机炮权重（CIWS 就是枪炮类）扣本机血条。
    ///
    /// 注意：这条只拦"打到**本机**"的（target == 被驾单位）；本机自己的 CIWS 打敌人不受影响。
    /// 手动挂载（方法缺失只跳过这一条，不让整体 PatchAll 失败）。
    /// </summary>
    internal static class DirectFlightCiwsInterceptPatch
    {
        private static bool _hooked;

        internal static void ApplyAll(Harmony harmony)
        {
            if (_hooked) return;
            _hooked = true;
            try
            {
                MethodInfo m = AccessTools.Method(typeof(WeaponSystemCIWS), "InterceptAirTarget",
                    new Type[] { typeof(ObjectBase) });
                if (m == null)
                {
                    DirectFlightDebug.Info("DirectFlight: 未找到 WeaponSystemCIWS.InterceptAirTarget，跳过（CIWS 仍一发即毁）");
                    return;
                }
                harmony.Patch(m, prefix: new HarmonyMethod(typeof(DirectFlightCiwsInterceptPatch), nameof(Prefix)));
                DirectFlightDebug.Info("DirectFlight: 已挂 WeaponSystemCIWS.InterceptAirTarget（CIWS 命中也吃本机血条）");
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 挂 InterceptAirTarget 异常: " + e.Message);
            }
        }

        private static bool Prefix(ObjectBase target)
        {
            // CIWS = 枪炮类 → 一律按机炮权重；血条还在就拦下这次"击毁"
            return !DirectFlightAceHp.Absorb(target, true, "CIWS");
        }
    }

    /// <summary>
    /// 按键功能隔离（2026-09-12 用户："隔离按键功能" → 驾驶中本 mod 用到的键不再触发游戏原生功能）。
    ///
    /// 为什么需要：本 mod 直接用 Unity `Input.GetKey*` 读键，原版同时也在读同一批键（InputHandler 的
    /// KeyBinding 表），于是"一键两用"。实测冲突（原版默认键位，见反编译 InputHandler.parseKeyBinding）：
    ///   Z 本 mod 切锁定方式 ↔ 原版 CamOpticalView（光学视角）
    ///   R 本 mod IR 锁定     ↔ 原版 AircraftIncreaseAltitude / FreeCamMoveUp
    ///   F 本 mod 襟翼        ↔ 原版 AircraftDecreaseAltitude / FreeCamMoveDown
    ///   T 本 mod 雷达        ↔ 原版 AircraftReturnToBase
    ///   L 本 mod 干扰弹      ↔ 原版 LaunchAircraft
    ///   F8/F9 本 mod 鼠标飞控/进退驾驶 ↔ 原版 SwitchToNextPlayerAircraft / QuickLoad
    ///   + W/S/A/D/Q/E、LeftShift/LeftCtrl/LeftAlt、C、B、Mouse1 等（相机/手操/测试键）
    ///
    /// 做法：在**原版按键的唯一出口**上挂 Prefix —— `SeaPower.InputHandler.getKey / getKeyDown / getKeyUp
    /// (KeyAction)`（InputHandler 里所有热键判断都走这三个，反编译 2016-2062 行）。驾驶中，凡是
    /// "键位绑定用到了本 mod 任意一个键"的 KeyAction 一律返回 false（= 原版当它没按）。
    /// 键位是运行时从 InputHandler.KeyBindings 读的，玩家改过键位也能对上；本 mod 的键从
    /// DirectFlightConfig 的所有 KeyCode 字段自动收集（含后续新增键），不用手工维护清单。
    ///
    /// 不隔离的：Cancel(Esc，退驾驶要用)、Pause(菜单) —— 它们本来也不在本 mod 的键位里，这里再保一道。
    /// </summary>
    internal static class DrivingKeyIsolation
    {
        private static readonly HashSet<KeyAction> _blocked = new HashSet<KeyAction>();
        /// <summary>常开隔离集合（不论是否驾驶）：面板(F11)/进驾驶(F9)/鼠标飞控(F8) 三个开关键。
        /// 否则非驾驶时按 F9 会同时触发原版「快速读档」、按 F8 会切到下一架玩家飞机 —— 玩家报的"键位冲突"之一
        /// （2026-10-02 用户要求「覆盖原生按键」）。</summary>
        private static readonly HashSet<KeyAction> _blockedAlways = new HashSet<KeyAction>();
        private static bool _built;
        private static bool _wasActive;
        private static float _nextBuildTry;   // 建表失败时下一次重试时间（键位表可能晚于驾驶初始化）
        /// <summary>兜底放行的原版动作（按名字比，不引枚举成员，游戏改了枚举也不炸）。</summary>
        private static readonly string[] _alwaysAllow = { "Cancel", "Pause" };

        /// <summary>修饰键族：原版 updateKeyStates 匹配组合键时**左右不分**（`LeftShift+Q` 按住右 Shift 也触发），
        /// 所以只要族里有一个是本 mod 的键（油门=Shift/Ctrl、冻结=Alt），整族都算"本 mod 的键"。
        /// 用户 2026-09-12："Shift/Ctrl+WASDQEFTZXC 等都要隔离，因为会同时按"——本 mod 的键与修饰键会一直同时按住。</summary>
        private static readonly KeyCode[][] _modFamilies =
        {
            new[] { KeyCode.LeftShift,   KeyCode.RightShift },
            new[] { KeyCode.LeftControl, KeyCode.RightControl },
            new[] { KeyCode.LeftAlt,     KeyCode.RightAlt },
            new[] { KeyCode.LeftMeta,    KeyCode.RightMeta },
        };

        internal static void ApplyAll(Harmony harmony)
        {
            Patch(harmony, "getKey");
            Patch(harmony, "getKeyDown");
            Patch(harmony, "getKeyUp");
        }

        private static void Patch(Harmony h, string methodName)
        {
            try
            {
                Type t = AccessTools.TypeByName("SeaPower.InputHandler");
                if (t == null) { DirectFlightDebug.Info("DirectFlight: 未找到 SeaPower.InputHandler，跳过按键隔离 " + methodName); return; }
                MethodInfo mi = AccessTools.Method(t, methodName);
                if (mi == null) { DirectFlightDebug.Info("DirectFlight: 未找到 InputHandler." + methodName + "，跳过该条按键隔离"); return; }
                h.Patch(mi, prefix: new HarmonyMethod(typeof(DrivingKeyIsolation), nameof(BlockIfIsolated)));
                DirectFlightDebug.Info("DirectFlight: 已挂按键隔离 SeaPower.InputHandler." + methodName);
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 挂按键隔离 " + methodName + " 异常: " + e.Message);
            }
        }

        /// <summary>Prefix：驾驶中且该动作的键位含本 mod 的键 → 返回 false 让原版当它没按。</summary>
        private static bool BlockIfIsolated(object __instance, KeyAction action)
        {
            try
            {
                bool active = DirectFlightState.IsActive;
                // 进/退驾驶时重建一次（玩家可能改过键位）；建表失败则每秒重试，直到键位表可用
                if (active != _wasActive) { _wasActive = active; _built = false; _nextBuildTry = 0f; }
                if (!_built && Time.unscaledTime >= _nextBuildTry)
                {
                    _nextBuildTry = Time.unscaledTime + 1f;
                    Rebuild(__instance);
                }
                if (!_built) return true;
                // ① 常开（不论是否驾驶）：面板/进驾驶/鼠标飞控三个开关键，见 _blockedAlways
                if (_blockedAlways.Contains(action)) return false;
                // ② 仅驾驶中：本 mod 用到的键全部隔离
                if (active) return !_blocked.Contains(action);
                return true;
            }
            catch { return true; }
        }

        private static void Rebuild(object inputHandler)
        {
            _blocked.Clear();
            _blockedAlways.Clear();
            _built = false;
            try
            {
                var dfKeys = ExpandModifiers(CollectModKeys());
                var alwaysKeys = ExpandModifiers(CollectAlwaysIsolatedKeys());
                if (dfKeys.Count == 0 && alwaysKeys.Count == 0) return;
                PropertyInfo pi = AccessTools.Property(inputHandler.GetType(), "KeyBindings");
                var bindings = pi != null ? pi.GetValue(inputHandler) as System.Collections.IEnumerable : null;
                if (bindings == null) return;
                FieldInfo codesField = null;
                PropertyInfo actionProp = null;
                foreach (object b in bindings)
                {
                    if (b == null) continue;
                    Type bt = b.GetType();
                    if (codesField == null) codesField = AccessTools.Field(bt, "keyCodes");
                    if (actionProp == null) actionProp = AccessTools.Property(bt, "KeyAction");
                    if (codesField == null || actionProp == null) return;
                    var codes = codesField.GetValue(b) as System.Collections.Generic.List<KeyCode>;
                    if (codes == null) continue;
                    bool hitAlways = false;
                    for (int i = 0; i < codes.Count && !hitAlways; i++)
                        hitAlways = alwaysKeys.Contains(codes[i]);
                    bool hit = hitAlways;
                    for (int i = 0; i < codes.Count && !hit; i++)
                        hit = dfKeys.Contains(codes[i]);
                    if (!hit) continue;
                    object act = actionProp.GetValue(b, null);
                    if (act is KeyAction ka)
                    {
                        string nm = ka.ToString();
                        bool allow = false;
                        for (int i = 0; i < _alwaysAllow.Length && !allow; i++) allow = nm == _alwaysAllow[i];
                        if (!allow)
                        {
                            _blocked.Add(ka);
                            if (hitAlways) _blockedAlways.Add(ka);
                        }
                    }
                }
                // 额外名单（cfg IsolateExtraActions，逗号分隔的 KeyAction 名）：本 mod 不用、但驾驶时也要屏蔽的键
                string extra = DirectFlightConfig.Loaded != null ? DirectFlightConfig.Loaded.IsolateExtraActions : null;
                if (!string.IsNullOrEmpty(extra))
                {
                    foreach (string nm in extra.Split(','))
                    {
                        string t2 = nm.Trim();
                        if (t2.Length == 0) continue;
                        if (Enum.TryParse(t2, true, out KeyAction ka2)) _blocked.Add(ka2);
                        else DirectFlightDebug.Info("DirectFlight: 按键隔离 未知的原版动作名: " + t2);
                    }
                }
                _built = true;
                // 名单落盘（自查哪些原版热键被隔离了，含 Shift/Ctrl/Alt 组合键）
                var sb = new System.Text.StringBuilder();
                foreach (KeyAction a in _blocked)
                {
                    if (sb.Length > 0) sb.Append(", ");
                    sb.Append(a);
                }
                DirectFlightDebug.Info("DirectFlight: 按键隔离生效，共屏蔽 " + _blocked.Count + " 个原版热键: " + sb);
                var sb2 = new System.Text.StringBuilder();
                foreach (KeyAction a in _blockedAlways)
                {
                    if (sb2.Length > 0) sb2.Append(", ");
                    sb2.Append(a);
                }
                DirectFlightDebug.Info("DirectFlight: 常开隔离（非驾驶时也屏蔽）" + _blockedAlways.Count + " 个: " + sb2);
            }
            catch (Exception e)
            {
                _built = false;
                DirectFlightDebug.Info("DirectFlight: 构建按键隔离表异常: " + e);
            }
        }

        /// <summary>把修饰键族补全（族里有一个 → 整族都算本 mod 的键）。</summary>
        private static HashSet<KeyCode> ExpandModifiers(HashSet<KeyCode> keys)
        {
            foreach (KeyCode[] fam in _modFamilies)
            {
                bool any = false;
                for (int i = 0; i < fam.Length && !any; i++) any = keys.Contains(fam[i]);
                if (!any) continue;
                for (int i = 0; i < fam.Length; i++) keys.Add(fam[i]);
            }
            return keys;
        }

        /// <summary>本 mod 用到的所有键（DirectFlightConfig 的 KeyCode 字段自动收集，含后续新增的键）。</summary>
        private static HashSet<KeyCode> CollectModKeys()
        {
            var set = new HashSet<KeyCode>();
            try
            {
                var cfg = DirectFlightConfig.Loaded;
                if (cfg == null) return set;
                foreach (FieldInfo f in typeof(DirectFlightConfig).GetFields(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (f.FieldType != typeof(KeyCode)) continue;
                    var v = (KeyCode)f.GetValue(cfg);
                    if (v != KeyCode.None) set.Add(v);
                }
            }
            catch { }
            return set;
        }

        /// <summary>常开隔离用的键（2026-10-02）：面板 / 进驾驶 / 鼠标飞控 三个开关键。
        /// 这几个键在非驾驶时也要挡在原版前面（F9=原版"快速读档"、F8=原版"切下一架玩家飞机"）；
        /// 其余键（WASDQE / Shift / Ctrl…）绝不能常开隔离——非驾驶时它们是原版舰船操控键，会毁掉原版操作。</summary>
        private static HashSet<KeyCode> CollectAlwaysIsolatedKeys()
        {
            var set = new HashSet<KeyCode>();
            try
            {
                var cfg = DirectFlightConfig.Loaded;
                if (cfg == null) return set;
                if (cfg.TogglePanel != KeyCode.None) set.Add(cfg.TogglePanel);
                if (cfg.EnterExitPilot != KeyCode.None) set.Add(cfg.EnterExitPilot);
                if (cfg.MouseFlightToggle != KeyCode.None) set.Add(cfg.MouseFlightToggle);
            }
            catch { }
            return set;
        }
    }

    /// <summary>
    /// 玩家飞机/直升机发射的空射火箭：原版 `UnguidedRocket` 在 `InitialFlightPhaseDuration`
    /// （火箭 ini 0.25~0.8s）之前不调用 `CheckCollision`，而 `WeaponBase.CheckCollision`
    /// 又硬性跳过发射后 1.0s 内的所有碰撞；近距离打地面/水面时火箭会在 1s 内钻进地形下方，
    /// 之后再也不会检测到地面 → 直接穿地飞走（用户 2026-12-06：飞控/直升机近距离打火箭穿地）。
    /// 这里在 `OnFixedUpdate` 后补一段“本帧位移射线”，只对被驾平台发射的火箭、且只在
    /// `_dt &lt; 1.0` 的原版空窗期生效；命中静态地形/水面 → 原版同款
    /// `Destruction(..., createBlastzone: true)` 爆炸。单位碰撞仍交给原版，不重复结算。
    /// </summary>
    internal static class DirectFlightRocketGroundImpactPatch
    {
        private const float VanillaCollisionDelay = 1.0f;
        private const float SeaLevelY = -0.05f;
        private const int RaycastMask = ~(1 << 17); // 与原版 CheckCollision 同掩码

        internal static void ApplyAll(Harmony harmony)
        {
            try
            {
                MethodInfo m = AccessTools.Method(typeof(UnguidedRocket), "OnFixedUpdate");
                if (m == null)
                {
                    DirectFlightDebug.Info("DirectFlight: 未找到 UnguidedRocket.OnFixedUpdate，跳过火箭撞地补丁");
                    return;
                }
                harmony.Patch(m, postfix: new HarmonyMethod(
                    typeof(DirectFlightRocketGroundImpactPatch), nameof(Postfix)));
                DirectFlightDebug.Info("DirectFlight: 已挂 UnguidedRocket.OnFixedUpdate（玩家火箭近距离撞地爆炸）");
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 挂火箭撞地补丁异常: " + e.Message);
            }
        }

        private static void Postfix(UnguidedRocket __instance)
        {
            try
            {
                if (__instance == null || __instance.IsDestroyed) return;
                if (!DirectFlightState.IsActive) return;
                ObjectBase host = DirectFlightState.Piloted;
                if (host == null || host.transform == null) return;
                if (!ReferenceEquals(__instance._launchPlatform, host)) return; // 只处理玩家自己打的火箭
                if (__instance._dt >= VanillaCollisionDelay) return;            // 之后原版 CheckCollision 生效

                Vector3 a = __instance._lastPos;
                Vector3 b = __instance._newPos;
                Vector3 seg = b - a;
                float len = seg.magnitude;
                if (len > 1e-5f)
                {
                    RaycastHit[] hits = Physics.RaycastAll(a, seg / len, len, RaycastMask,
                        QueryTriggerInteraction.Ignore);
                    if (hits != null && hits.Length > 0)
                    {
                        Array.Sort(hits, (x, y) => x.distance.CompareTo(y.distance));
                        for (int i = 0; i < hits.Length; i++)
                        {
                            Collider c = hits[i].collider;
                            if (c == null || c.transform == null) continue;
                            Transform root = c.transform.root;
                            if (root == null) continue;
                            if (root.gameObject == host.transform.root.gameObject) continue;          // 本机
                            if (root.gameObject == __instance.transform.root.gameObject) continue;    // 火箭自身
                            // 有 ObjectBase = 单位/武器，碰撞交给原版（含 1s 后的正式结算）
                            if (c.GetComponentInParent<ObjectBase>() != null) continue;
                            // root 上没有 ObjectBase = 地形/建筑/水面等静态碰撞体
                            __instance.Destruction(hits[i].point, __instance.transform.rotation, null, true);
                            DirectFlightDebug.Info("DirectFlight: 火箭近距离撞地 → 爆炸");
                            return;
                        }
                    }
                }
                // 海面没有可靠碰撞体：原版用 y<-0.05 判落水，这里同样补一发爆炸
                if (b.y < SeaLevelY)
                {
                    __instance.Destruction(b, __instance.transform.rotation, null, true);
                    DirectFlightDebug.Info("DirectFlight: 火箭近距离落水 → 爆炸");
                }
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 火箭撞地补丁异常: " + e.Message);
            }
        }
    }
}
