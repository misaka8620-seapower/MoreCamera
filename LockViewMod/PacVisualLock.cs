using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace MoreCameraMod
{
    /// <summary>
    /// 3PAC 视觉锁（2026-09-04）：按键把「视线范围内最近的敌方目标」设为 _3PAC.TargetLock 的锁定目标，
    /// 完全脱离雷达限制（候选 = 全局任意敌方单位，按 距离≤cfg.PacLookLockRangeNm + 偏视线角≤有效锥角 筛；
    /// 有效锥角按驾驶平台分：固定翼飞机 4°、直升机 0.5°，见 EffectiveConeDeg）。
    ///
    /// 机制要点（来自 3PAC IL dump）：
    /// ① 锁本身只是可写静态属性 _3PAC.TargetLock.CurrentTarget（setter=裸写 backing field），HUD 锁框/机炮
    ///    WeaponFireControl/GunAimAssist 都消费它。锁的合法性检查 IsValidTarget 只要求：非空、未毁、isUnit、
    ///    piloted._taskforce.RelationshipTo(target)==Hostile —— 不查雷达。所以雷达没标绘的视觉目标放进锁完全合法。
    /// ② 唯一障碍：TargetLock.Update 每 0.5s 调 RescanCandidates，只从 SensorSystemRadar 探测重建候选，
    ///    且「CurrentTarget 不在候选 → 置 null」。非雷达目标的锁 ≤0.5s 会被它顶掉，而清掉那帧 WeaponFireControl
    ///    紧随其后读到 null → 开火可能顿一帧。
    /// ③ 解法 = Harmony postfix 挂在 TargetLock.RescanCandidates 之后（RescanCandidates 在 TargetLock.Update 内、
    ///    WeaponFireControl.Update 之前执行）：override 还激活且目标仍为合法敌方时，把 CurrentTarget 写回。
    ///    内部清空同帧被还原 → 无空帧、无开火顿挫，也不改 3PAC 的雷达候选表（3PAC 自己 cycle 仍是纯雷达）。
    /// ④ 释放（观察而非预测）：每帧 LateUpdate 看 CurrentTarget——override 激活时若它变 null（3PAC clear / Reset /
    ///    目标失效）或变成别的目标（3PAC cycle 切走）→ 放弃 override，交还 3PAC。这样 3PAC 的 clear(T/R)/cycle 键
    ///    永远优先，我们只在用户没动它时「粘住」视觉目标。
    ///
    /// 严格门控（用户要求：3PAC 判定后才允许启用）：
    ///   cfg.PacLookLock 开 且 3PAC 类型解析成功（EnsureResolved，进关卡/首次第一人称时 EnsurePacCompat 触发；
    ///   没装 3PAC → 永不 ready）且正在驾驶（PilotController.PilotedObject 非空）。三者缺一按键无效、也不画范围圈。
    /// </summary>
    internal static class PacVisualLock
    {
        // ---- 3PAC 反射缓存（解析成功才 ready；失败/没装 3PAC 永久禁用，不打 Warning、不空转）----
        private static PropertyInfo _targetProp;     // _3PAC.TargetLock.CurrentTarget（写锁）
        private static PropertyInfo _pilotedProp;    // _3PAC.PilotController.PilotedObject（驾驶判定 + 敌我判定的本方单位）
        private static bool _resolvedTried;          // 解析是否尝试过（一次性）
        private static bool _resolvedLogged;         // 是否已打过“3PAC 判定未通过”日志（避免每键重复刷屏）

        // ---- 视觉锁 override 状态（粘住：按键设一次，释放条件见 CheckKeepOverride）----
        private static bool _overrideActive;
        private static ObjectBase _overrideTarget;

        public static bool OverrideActive { get { return _overrideActive; } }
        public static ObjectBase OverrideTarget { get { return _overrideTarget; } }

        /// <summary>是否已 ready（= 3PAC 判定通过 + cfg 开）。</summary>
        public static bool IsReady { get { return _resolvedTried && _resolvedReady && MoreCameraConfig.Loaded.PacLookLock; } }
        private static bool _resolvedReady;

        /// <summary>当前正在驾驶的 3PAC 单位（PilotController.PilotedObject；非空=驾驶中）。</summary>
        private static ObjectBase Piloted
        {
            get
            {
                try { return _pilotedProp != null ? _pilotedProp.GetValue(null) as ObjectBase : null; }
                catch { return null; }
            }
        }

        /// <summary>当前 3PAC 锁定目标。</summary>
        private static ObjectBase CurrentTarget
        {
            get
            {
                try { return _targetProp != null ? _targetProp.GetValue(null) as ObjectBase : null; }
                catch { return null; }
            }
            set
            {
                try { if (_targetProp != null) _targetProp.SetValue(null, value); }
                catch { }
            }
        }

        // ==================== 有效锥角（按驾驶平台分） ====================

        /// <summary>
        /// 有效视线锥半角（度）：按驾驶平台分——固定翼飞机 PacLookLockConeAircraftDeg(默认4)、
        /// 直升机 PacLookLockConeHeliDeg(默认0.5)、其它（兜底）PacLookLockConeDeg。
        /// 锁定选目标与绿圈半径共用（3PAC 只能驾飞机/直升机）。
        /// </summary>
        private static float EffectiveConeDeg()
        {
            var cfg = MoreCameraConfig.Loaded;
            float cone = cfg.PacLookLockConeDeg;
            try
            {
                var p = Piloted;
                if (p is Helicopter) cone = cfg.PacLookLockConeHeliDeg;
                else if (p is Aircraft) cone = cfg.PacLookLockConeAircraftDeg;
            }
            catch { }
            return Mathf.Clamp(cone, 0.05f, 45f);
        }

        /// <summary>驾驶平台中文名（日志用）。</summary>
        private static string PlatformName(ObjectBase o)
        {
            try { return o is Helicopter ? "直升机" : (o is Aircraft ? "固定翼" : "其它"); }
            catch { return "其它"; }
        }

        // ==================== 解析 + 挂钩（MoreCameraMod.EnsurePacCompat 调用） ====================

        /// <summary>
        /// 一次性解析 3PAC 类型（进关卡 / 首次第一人称时由 EnsurePacCompat → TryHookPacLookLock 调用，
        /// 此刻 AnchorChain 必已加载 3PAC）。用 PacType 按已加载程序集反射——没装 3PAC 静默返回 false，
        /// 不触发 AccessTools.TypeByName 的 Warning；失败即永久禁用（功能默认关闭路径）。
        /// </summary>
        internal static bool EnsureResolved()
        {
            if (_resolvedTried) return _resolvedReady;
            _resolvedTried = true;
            if (!MoreCameraConfig.Loaded.PacLookLock)
            {
                MoreCameraDebug.Info("MoreCamera: 3PAC 视觉锁 cfg PacLookLock=false，未启用");
                return false;
            }
            try
            {
                var tl = MoreCameraMod.PacType("_3PAC.TargetLock");
                var pc = MoreCameraMod.PacType("_3PAC.PilotController");
                if (tl == null || pc == null)
                {
                    MoreCameraDebug.Info("MoreCamera: 未检测到 3PAC，3PAC 视觉锁不可用（需 3PAC 判定通过才启用）");
                    return false;
                }
                _targetProp = AccessTools.Property(tl, "CurrentTarget");
                _pilotedProp = AccessTools.Property(pc, "PilotedObject");
                if (_targetProp == null || _pilotedProp == null)
                {
                    MoreCameraDebug.Info("MoreCamera: 3PAC 视觉锁成员未找到（3PAC 版本不匹配），已禁用");
                    return false;
                }
                _resolvedReady = true;
                MoreCameraDebug.Info("MoreCamera: 3PAC 判定通过，3PAC 视觉锁已就绪（键 " + MoreCameraConfig.Loaded.PacLookLockKey + "）");
                return true;
            }
            catch (Exception e)
            {
                MoreCameraDebug.Info("MoreCamera: 解析 3PAC 视觉锁异常: " + e);
                return false;
            }
        }

        /// <summary>RescanCandidates 之后的 postfix：override 激活且目标仍合法 → 把锁写回（对抗 0.5s 雷达重扫顶掉）。</summary>
        internal static void RescanPostfix()
        {
            if (!_overrideActive) return;
            try
            {
                var piloted = Piloted;
                var t = _overrideTarget;
                if (piloted == null || t == null) return;
                if (!IsValidHostile(piloted, t)) return; // 目标已失效/非敌：3PAC 已清，不再写回
                CurrentTarget = t;
            }
            catch (Exception e)
            {
                MoreCameraDebug.Info("MoreCamera: 3PAC 视觉锁写回异常: " + e);
            }
        }

        // ==================== 每帧驱动（Driver） ====================

        /// <summary>按键（Driver.Update）：已粘住 → 释放；否则按视线最近敌方设锁。</summary>
        internal static void HandleKey()
        {
            if (!IsReady)
            {
                if (!_resolvedLogged)
                {
                    _resolvedLogged = true;
                    MoreCameraDebug.Info("MoreCamera: 3PAC 视觉锁按键忽略——3PAC 判定未通过 / cfg 关闭（需检测到 3PAC 且驾驶中）");
                }
                return;
            }
            if (_overrideActive) Release();
            else TryPickLock();
        }

        /// <summary>每帧观察（Driver.LateUpdate，晚于 3PAC 全部 Update）：3PAC 清锁/切目标/退驾驶/目标失效 → 放弃 override。</summary>
        internal static void CheckKeepOverride()
        {
            if (!_overrideActive) return;
            var cur = CurrentTarget;
            if (cur == null || !ReferenceEquals(cur, _overrideTarget))
            {
                Release(); // 3PAC 已 clear / reset / cycle 切走
                return;
            }
            var piloted = Piloted;
            if (piloted == null || !IsValidHostile(piloted, _overrideTarget))
            {
                Release(); // 退出驾驶或目标已失效
            }
        }

        // ==================== 核心 ====================

        /// <summary>
        /// 按键瞬间：在全局敌方单位里找「距相机 ≤ 距离上限 且 偏离视线 ≤ 锥角」中偏角最小者，写为 3PAC 锁并粘住。
        /// 敌我判定与 3PAC IsValidTarget 完全一致（piloted._taskforce.RelationshipTo(target._taskforce)==Hostile），
        /// 保证我们锁的目标 3PAC 自己的合法性检查一定放行。
        /// </summary>
        private static void TryPickLock()
        {
            try
            {
                var piloted = Piloted;
                if (piloted == null)
                {
                    MoreCameraDebug.Info("MoreCamera: 3PAC 视觉锁需在 3PAC 驾驶中（无被驾单位）");
                    return;
                }
                var cam = Camera.main;
                if (cam == null) return;

                var cfg = MoreCameraConfig.Loaded;
                float coneDeg = EffectiveConeDeg(); // 按驾驶平台分（固定翼 4°/直升机 1°，见 cfg）
                float maxRange = Mathf.Max(0.05f, cfg.PacLookLockRangeNm) * 1852f; // 海里→米
                float maxSq = maxRange * maxRange;

                var camPos = cam.transform.position;
                var camFwd = cam.transform.forward;

                var mgr = Singleton<ObjectsManager>.Instance;
                if (mgr == null) return;

                ObjectBase best = null;
                float bestAng = coneDeg; // 只收 ≤ 锥角
                foreach (var o in mgr.ListOfAllAIUnits)
                {
                    if (o == null) continue;
                    if (ReferenceEquals(o, piloted)) continue;
                    Vector3 d;
                    try { d = o.getUnityPosition() - camPos; }
                    catch { continue; }
                    float sq = d.sqrMagnitude;
                    if (sq < 1f || sq > maxSq) continue;
                    float ang = Vector3.Angle(camFwd, d);
                    if (ang > coneDeg) continue;
                    if (!IsValidHostile(piloted, o)) continue; // 合法敌方（含 isUnit/未毁/任务组关系）
                    if (ang < bestAng) { bestAng = ang; best = o; }
                }

                if (best == null)
                {
                    MoreCameraDebug.Info("MoreCamera: 3PAC 视觉锁范围内无敌方目标（驾驶" + PlatformName(piloted)
                        + "，锥≤" + coneDeg.ToString("0.##") + "° / ≤" + cfg.PacLookLockRangeNm + "nm）");
                    return;
                }

                _overrideActive = true;
                _overrideTarget = best;
                CurrentTarget = best;
                float distNm = Vector3.Distance(camPos, best.getUnityPosition()) / 1852f;
                MoreCameraDebug.Info("MoreCamera: 3PAC 视觉锁 = " + MoreCameraCore.Describe(best)
                    + "（驾驶" + PlatformName(piloted) + " 锥" + coneDeg.ToString("0.##") + "°；偏角 " + bestAng.ToString("0.0")
                    + "° 距离 " + distNm.ToString("0.0") + "nm，脱离雷达）");
            }
            catch (Exception e)
            {
                MoreCameraDebug.Info("MoreCamera: 3PAC 视觉锁选目标异常: " + e);
            }
        }

        /// <summary>释放 override：若 3PAC 锁的还是我们的目标则一并清掉，交还 3PAC。</summary>
        private static void Release()
        {
            if (!_overrideActive) return;
            var cur = CurrentTarget;
            if (cur != null && ReferenceEquals(cur, _overrideTarget))
                CurrentTarget = null;
            _overrideTarget = null;
            _overrideActive = false;
            MoreCameraDebug.Info("MoreCamera: 3PAC 视觉锁已释放（交还 3PAC 雷达锁定逻辑）");
        }

        /// <summary>敌方判定：与 3PAC TargetLock.IsValidTarget 相同（不查雷达）。piloted 为被驾单位（本方）。</summary>
        private static bool IsValidHostile(ObjectBase piloted, ObjectBase target)
        {
            try
            {
                if (target == null || target.IsDestroyed) return false;
                if (!target.isUnit()) return false;
                var tt = target._taskforce;
                var pt = piloted != null ? piloted._taskforce : null;
                if (tt == null || pt == null) return false;
                return pt.RelationshipTo(tt) == RelationsState.Hostile;
            }
            catch { return false; }
        }

        // ==================== 视线中心范围圈（细空心圆） ====================

        private static readonly Dictionary<int, Texture2D> _ringCache = new Dictionary<int, Texture2D>();

        /// <summary>
        /// 在视线中心画"有效锥角"（按驾驶平台：固定翼 4°/直升机 0.5°，见 EffectiveConeDeg）对应的细空心圆
        /// （范围提示；只画已就绪且驾驶中的情况）。圆半径 = 锥角 × (屏高 / 相机垂直FOV)（角度在屏幕上的像素
        /// 尺寸，随缩放 FOV 实时缩放）。光学设备视角（望远镜/潜望镜）激活时不画（用户要求：光学画面自带遮罩/刻度）。
        /// </summary>
        internal static void DrawRangeCircle()
        {
            if (!IsReady) return;
            if (Piloted == null) return;

            // 光学设备视角激活：不画绿圈（用户要求）。反射读 IsOpticalViewActive，读不到按非光学处理照常画。
            try
            {
                var cm = Singleton<CameraManager>.Instance;
                if (cm != null && CameraOpticalAnyMode.IsOpticalActive(cm)) return;
            }
            catch { }

            var cam = Camera.main;
            if (cam == null) return;

            float fov = cam.fieldOfView;
            if (fov < 0.5f) fov = 60f;

            float radius = EffectiveConeDeg() * (Screen.height / fov);
            float maxR = Mathf.Max(6f, Mathf.Min(Screen.width, Screen.height) * 0.5f - 2f);
            radius = Mathf.Clamp(radius, 5f, maxR);

            int r = Mathf.RoundToInt(radius);
            if (r < 4) return;

            if (!_ringCache.TryGetValue(r, out var tex))
            {
                tex = BuildRingTexture(r);
                if (tex == null) return;
                if (_ringCache.Count > 240) _ringCache.Clear(); // 防缩放扫过大量半径时缓存膨胀
                _ringCache[r] = tex;
            }

            var center = new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);
            var prevColor = GUI.color;
            GUI.color = new Color(0.45f, 1f, 0.55f, 0.95f);
            var rect = new Rect(center.x - r, center.y - r, r * 2, r * 2);
            GUI.DrawTexture(rect, tex, ScaleMode.StretchToFill, true);
            GUI.color = prevColor;
        }

        /// <summary>生成一张以 2r 像素为边、环心半径 r 的细环纹理（约 1.5px 宽、抗锯齿），1:1 绘制不缩放。</summary>
        private static Texture2D BuildRingTexture(int r)
        {
            int d = r * 2;
            try
            {
                var tex = new Texture2D(d, d, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp };
                var col = new Color[d * d];
                float cx = r - 0.5f;
                float cy = r - 0.5f;
                float ringR = r - 1.5f;        // 环心到中心距离（像素）
                for (int y = 0; y < d; y++)
                {
                    for (int x = 0; x < d; x++)
                    {
                        float dx = x - cx;
                        float dy = y - cy;
                        float dist = Mathf.Sqrt(dx * dx + dy * dy);
                        float a = 1f - Mathf.Abs(dist - ringR);   // |d-ringR|≤1 处为环，1px 过渡抗锯齿
                        a = Mathf.Clamp01(a);
                        col[y * d + x] = a <= 0f ? new Color(0f, 0f, 0f, 0f) : new Color(1f, 1f, 1f, a);
                    }
                }
                tex.SetPixels(col);
                tex.Apply();
                return tex;
            }
            catch
            {
                return null;
            }
        }
    }
}
