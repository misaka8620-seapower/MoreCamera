using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// RWR 界面（2026-12-04 用户）：
    /// 屏幕左侧圆形，大小与地面 mod 第三人称雷达小图相同；中心小十字；
    /// 信号按朝向投影（机头朝上，随航向转），半径表示距离（最外圈 15km）；
    /// 每条信号 = 一条朝外、两端都不连接的径向短线，靠外一端标所属单位代码（导弹=M，MiG-29=M29…）。
    ///
    /// 规则：
    ///   ① 侦测所有雷达频段（含预警机的 UHF），最远 400km；但告警（告警音/闪烁）只对本机 RWR 频段内的辐射源；
    ///   ② 被搜索：按该雷达 RPM 亮起，0.5s 内线性变淡；空中平台固定 3s 一亮；
    ///   ③ 锁定/照射告警：绿色、加粗、**常亮**（炮控/跟踪雷达也是持续锁定）；导弹/发射锁定才闪烁；
    ///   ④ 按雷达所属单位分类：MIG-29→M29、F-15→F15、S-300→S300（导弹仍为 M）。
    /// </summary>
    internal static class DirectFlightRwr
    {
        private const float MaxRangeMeters = 20000f;      // 最外圈 20km
        private const float ScanRangeMeters = 45000f;     // 扫描范围（超出 20km 的压在边缘）
        private const float EmitterRangeMeters = 400000f; // 辐射源侦测距离（预警机等远程搜索雷达）
        private const float ScanInterval = 0.1f;
        private const float FadeSeconds = 0.5f;           // 被搜索后变淡时间
        private const float AirPulseSeconds = 3f;         // 空中平台 3s 一亮

        private sealed class Signal
        {
            public float Rel;          // 相对机头方位（度，右正）
            public float DistU;        // 世界单位
            public bool Missile;       // 主动雷达弹体（标 M）
            public bool Lock;          // 锁定/照射告警（绿色加粗常亮；炮控/跟踪雷达也属于这类）
            public bool LaunchLock;    // 由在飞导弹导致的锁定告警（闪烁；音效用 Missile、绘制归导弹层）
            public ObjectBase Emitter; // 发射源单位/导弹
            public float WorldBearing; // 信号的世界方位（Unity 偏航，用于和天线比较）
            public float Period;       // 发射雷达扫描周期（秒）
            public bool HasRpm;        // 雷达有 RPM（周期由天线转速决定）；否则 3s 一亮
            public float LastPulse;    // 最近一次收到脉冲的时间（Time.unscaledTime）
            public bool Air;           // 空中平台（3s 一亮）
            public bool Warn;          // 是否在本机 RWR 频段内（只有这些会触发告警音）
            public string Label;       // 单位代码
        }

        private struct Emitter
        {
            public ObjectBase Obj;
            public float Rel;          // 全姿态换算（锁定/连续波与告警配对用）
            public float RelPulse;     // 只按航向换算：脉冲搜索信号用（固定朝向，不受俯仰滚转影响）
            public float DistU;
            public float WorldBearing;
            public float Period;
            public bool HasRpm;
            public float LastPulse;
            public bool Air;
            public bool Warn;
        }

        private static readonly List<Signal> _signals = new List<Signal>();
        private static readonly List<Emitter> _emitters = new List<Emitter>();     // 雷达开机/同波段的搜索辐射源
        private static readonly List<Emitter> _candidates = new List<Emitter>();   // 扫描范围内所有非友军单位（用于告警配对）
        private static readonly List<float> _threatBearings = new List<float>();   // 来袭导弹自身的方位（用于丢掉原版弹体方位条目）
        private static readonly List<Globals.Frequency> _bands = new List<Globals.Frequency>();
        private static float _nextScan;

        // 持续跟踪：搜索雷达每次“脉冲扫过本机”才更新一次方位/距离；
        // 两次脉冲之间固定不动（但仍按机体当前姿态显示），10s 没再收到回波就彻底消失。
        private const float MemorySeconds = 10f;
        private sealed class Track
        {
            public ObjectBase Obj;
            public float WorldBearing;   // 脉冲瞬间的世界方位（去重用）
            public float RelPulse;       // 脉冲瞬间相对机头的屏幕方位（固定显示用）
            public float DistU;          // 脉冲瞬间的距离
            public float LastPulse;      // 最近一次脉冲时间
            public float Period = 3f;
            public bool HasRpm;
            public bool Warn;
            public bool Air;
            public bool Seen;            // 本轮扫描是否仍能侦测到
        }
        private static readonly Dictionary<ObjectBase, Track> _tracks = new Dictionary<ObjectBase, Track>();
        private static readonly List<ObjectBase> _deadTracks = new List<ObjectBase>();
        private static ObjectBase _trackHost;

        // ---- 配色 ----
        private static readonly Color ColRing = new Color(0.35f, 1f, 0.45f, 0.95f);
        private static readonly Color ColDim = new Color(0.3f, 0.9f, 0.4f, 0.3f);
        private static readonly Color ColLock = new Color(0.35f, 1f, 0.45f, 0.95f);   // 告警=绿色
        private static readonly Color ColSearch = new Color(0.45f, 0.9f, 0.55f, 0.85f);
        private static readonly Color ColBg = new Color(0.02f, 0.09f, 0.07f, 0.62f);
        private static readonly Color ColMaws = new Color(0.72f, 0.32f, 1f, 0.95f);   // 与 MAWS mod 的紫色一致
        private static readonly Color ColMawsDim = new Color(0.72f, 0.32f, 1f, 0.35f);

        // ---- MAWS 联动（ModernSensors mod，反射；没有/该机没开 MAWS 时不画外圈）----
        private static bool _mawsResolved;       // 已成功解析到 MAWS API
        private static bool _mawsLoggedFail;     // 失败只打一次日志
        private static float _nextMawsResolve;   // 未找到时定期重试（MAWS mod 可能后加载）
        private static MethodInfo _mawsTryGet;
        private static FieldInfo _mawsSnapshotField;
        private static readonly List<float> _mawsBearings = new List<float>();  // 相对机头方位
        private static bool _hasMaws;

        private static Texture2D _px;
        private static Texture2D _circleTex;

        /// <summary>当前是否有三类信号（RWR 音效用）。</summary>
        internal static bool HasSearchSignal { get; private set; }
        internal static bool HasLockSignal { get; private set; }
        internal static bool HasMissileSignal { get; private set; }
        internal static bool HasMawsSignal { get; private set; }
        private static float _prevScanBright;   // 上一帧最大搜索亮度（检测 RPM 脉冲上升沿）

        /// <summary>每帧（驾驶中）：保证信号按扫描周期刷新，并驱动 RWR 提示音（不依赖 HUD 是否显示）。</summary>
        internal static void Tick()
        {
            try
            {
                if (!DirectFlightState.IsActive) return;
                var host = DirectFlightState.Piloted;
                if (host == null || host.transform == null) return;
                EnsureScanned(host);
                bool missileLocked = DirectFlightIr.Phase == IrPhase.Locked ||
                                     DirectFlightNonIr.Phase == NonIrPhase.Locked;
                // 搜索音：跟着对方 RPM 的“波束扫过本机”脉冲（上升沿）响，而不是只要有信号就响
                float now = Time.unscaledTime;
                float maxBright = 0f;
                for (int i = 0; i < _signals.Count; i++)
                {
                    var s = _signals[i];
                    if (s.Missile || s.Lock) continue;
                    float b = SearchBrightness(s, now);
                    if (b > maxBright) maxBright = b;
                }
                bool scanPulse = maxBright > _prevScanBright + 0.05f;
                _prevScanBright = maxBright;

                DirectFlightAudio.Update(host, scanPulse, HasLockSignal, HasMissileSignal,
                    HasMawsSignal, missileLocked);
            }
            catch { }
        }

        private static void EnsureScanned(ObjectBase host)
        {
            float now = Time.unscaledTime;
            if (now < _nextScan) return;
            _nextScan = now + ScanInterval;
            Scan(host);
            RefreshAudioFlags();
        }

        private static void RefreshAudioFlags()
        {
            bool search = false, lockSig = false, missile = false;
            for (int i = 0; i < _signals.Count; i++)
            {
                var s = _signals[i];
                if (s.Missile || s.LaunchLock) missile = true;
                else if (s.Lock) lockSig = true;
                else if (s.Warn) search = true;   // 只有 RWR 频段内的搜索辐射才响告警音
            }
            HasSearchSignal = search;
            HasLockSignal = lockSig;
            HasMissileSignal = missile;
            HasMawsSignal = _hasMaws && _mawsBearings.Count > 0;
        }

        internal static void Draw()
        {
            try
            {
                if (!DirectFlightState.IsActive) return;
                if (!DirectFlightConfig.Loaded.ShowHud) return;
                var host = DirectFlightState.Piloted;
                if (host == null || host.transform == null) return;

                EnsureScanned(host);
                float now = Time.unscaledTime;
                int gen = DirectFlightAudio.RwrGeneration; // 1=8向扇形 2=小扇区 3=当前

                // 圆形 RWR：大小与地面 mod 第三人称雷达小图一致（直径 min(260, H*0.26)）
                float size = Mathf.Min(260f, Screen.height * 0.26f);
                float R = size * 0.47f;
                float cx = 18f + R;
                float cy = Screen.height * 0.5f;
                Vector2 c = new Vector2(cx, cy);

                // 底色（暗色圆盘，和地面雷达小图一样）；有 MAWS 时外圈也铺一层底色
                if (_hasMaws) FillCircle(c, MawsOuterR(R), ColBg);
                FillCircle(c, R, ColBg);

                Circle(c, R, 56, 1.6f, ColRing);
                float ch = 6f;
                Seg(new Vector2(cx - ch, cy), new Vector2(cx + ch, cy), 1.6f, ColRing);
                Seg(new Vector2(cx, cy - ch), new Vector2(cx, cy + ch), 1.6f, ColRing);

                // MAWS：RWR 外圈再加一圈 + 向心三角（有 MAWS 的单位才画）
                DrawMawsRing(c, R, now);

                if (gen == 1)
                {
                    // 1代：8向扇形（不画线、不显示名字）
                    Draw8Sectors(c, R, now);
                }
                else
                {
                    // 分三层绘制（导弹告警在最上层，锁定/照射图案照常显示）：
                    // 0=搜索，1=锁定/照射，2=导弹告警（含由在飞导弹导致的平台锁定）
                    for (int pass = 0; pass <= 2; pass++)
                    {
                        for (int i = 0; i < _signals.Count; i++)
                        {
                            var s = _signals[i];
                            if (SignalLayer(s) != pass) continue;
                            DrawSignal(s, c, R, now);
                        }
                    }

                    if (gen == 2) DrawSmallSectors(c, R, now); // 2代：名字/导弹M → 向外小扇区
                    else DrawLabels(c, R, now);                // 3代：当前（文字标签）
                }
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: RWR 绘制异常: " + e);
            }
        }

        /// <summary>0=搜索，1=锁定/照射，2=导弹告警（最高层）。</summary>
        private static int SignalLayer(Signal s)
        {
            if (s == null) return 0;
            if (s.Missile || s.LaunchLock) return 2;
            if (s.Lock) return 1;
            return 0;
        }

        /// <summary>信号颜色/透明度（线、名字、扇形共用同一套规则）：
        /// 搜索按脉冲淡出；普通锁定/照射（含炮控雷达）绿色加粗**常亮**；
        /// 导弹/发射锁定才 0.25s 闪烁。</summary>
        private static Color SignalColor(Signal s, float now)
        {
            if (s != null && (s.Missile || s.LaunchLock))
            {
                Color c = ColLock;
                bool on = ((int)(now / 0.25f) & 1) == 0;
                if (!on) c.a *= 0.18f;
                return c;
            }
            if (s != null && s.Lock) return ColLock; // 持续锁定（炮控/跟踪雷达）
            Color cs = ColSearch;
            if (s != null)
            {
                float bright = SearchBrightness(s, now);
                cs.a *= 0.16f + 0.84f * bright;
            }
            return cs;
        }

        private static void DrawSignal(Signal s, Vector2 c, float R, float now)
        {
            if (s == null) return;
            // 脉冲搜索信号不再画径向连线（只保留名字），锁定/导弹告警照旧
            if (!s.Missile && !s.Lock) return;
            Vector2 dir = DirOf(s.Rel);
            float distNorm = Mathf.Clamp01(s.DistU * DirectFlightGeo.MeterPerUnit / MaxRangeMeters);
            float rIn, rOut;
            CalcSpan(s, R, distNorm, out rIn, out rOut);
            // 连线只连到标签处（锁定标签的空心圆边缘），不要穿进名字里；
            // 没有空心圆的搜索标签也按同样的半径截断，保持视觉一致
            // （远距离时标签锚点被压到 R-22，线端 rOut 会比标签更靠外）
            // 3代有文字标签：线端要给文字/空心圆留位；2代用小扇区替代文字，线保持原长度。
            if (DirectFlightAudio.RwrGeneration == 3 && !string.IsNullOrEmpty(s.Label))
            {
                float lpR = Mathf.Min(rOut + 16f, R - 22f);
                rOut = Mathf.Min(rOut, Mathf.Max(rIn, lpR - 16f));
            }
            float thick = (s.Missile || s.Lock) ? 3.4f : 1.6f;
            Color col = SignalColor(s, now);
            Seg(c + dir * rIn, c + dir * rOut, thick, col);
        }

        // ---- 显示代数（2026-12-05 用户：rwr_audio.ini 的 RwrGeneration）----
        private static readonly bool[] _secHit = new bool[8];   // 有搜索脉冲
        private static readonly bool[] _secCw = new bool[8];    // 有连续波（锁定/导弹）→ 常亮
        private static readonly float[] _secBright = new float[8];

        /// <summary>8 向扇区索引：0=正前，顺时针每 45° 一个。</summary>
        private static int SectorOf(float relDeg)
        {
            return Mathf.FloorToInt(Mathf.Repeat(relDeg + 22.5f, 360f) / 45f) % 8;
        }

        /// <summary>填充环形扇区（密排径向短线近似实心）；角度单位度，0=机头朝上。</summary>
        private static void FillSector(Vector2 c, float centerDeg, float halfAngleDeg,
                                       float rIn, float rOut, Color col)
        {
            if (rOut <= rIn || halfAngleDeg <= 0f) return;
            int steps = Mathf.Clamp(Mathf.CeilToInt(halfAngleDeg * 1.2f), 8, 64);
            float thick = Mathf.Max(2f, (rOut - rIn) * 0.22f);
            for (int i = 0; i <= steps; i++)
            {
                float a = centerDeg - halfAngleDeg + 2f * halfAngleDeg * i / steps;
                Vector2 d = DirOf(a);
                Seg(c + d * rIn, c + d * rOut, thick, col);
            }
        }

        /// <summary>1代：8向扇形。搜索脉冲按脉冲淡出；锁定/导弹也是连续波，**常亮不闪**。
        /// 每个 45° 扇区有连续波信号时取常亮，否则按搜索信号最大亮度淡出；
        /// 在最外侧 0.70~0.94R 与最内侧 0.07~0.28R 各填一段扇形；不画线/名字。</summary>
        private static void Draw8Sectors(Vector2 c, float R, float now)
        {
            for (int i = 0; i < 8; i++) { _secHit[i] = false; _secCw[i] = false; _secBright[i] = 0f; }
            for (int i = 0; i < _signals.Count; i++)
            {
                var s = _signals[i];
                if (s == null) continue;
                int idx = SectorOf(s.Rel);
                if (SignalLayer(s) >= 1)
                {
                    _secCw[idx] = true; // 锁定/导弹=连续波，常亮
                    continue;
                }
                _secHit[idx] = true;
                float b = SearchBrightness(s, now);
                if (b > _secBright[idx]) _secBright[idx] = b;
            }

            float oIn = R * 0.70f, oOut = R * 0.94f; // 最外
            float iIn = R * 0.07f, iOut = R * 0.28f; // 最内
            for (int i = 0; i < 8; i++)
            {
                if (!_secHit[i] && !_secCw[i]) continue;
                Color col;
                if (_secCw[i]) col = ColLock;             // 常亮（不闪）
                else
                {
                    col = ColSearch;
                    col.a *= 0.16f + 0.84f * _secBright[i]; // 搜索脉冲淡出
                }
                float center = i * 45f;
                FillSector(c, center, 20f, oIn, oOut, col);
                FillSector(c, center, 20f, iIn, iOut, col);
            }
        }

        /// <summary>2代：保留径向线，把名字/导弹 M 换成向外的小扇区；分三层保证高层覆盖。</summary>
        private static void DrawSmallSectors(Vector2 c, float R, float now)
        {
            for (int pass = 0; pass <= 2; pass++)
            {
                for (int i = 0; i < _signals.Count; i++)
                {
                    var s = _signals[i];
                    if (s == null || SignalLayer(s) != pass) continue;
                    if (string.IsNullOrEmpty(s.Label)) continue;
                    float distNorm = Mathf.Clamp01(s.DistU * DirectFlightGeo.MeterPerUnit / MaxRangeMeters);
                    float rIn, rOut;
                    CalcSpan(s, R, distNorm, out rIn, out rOut);
                    float lpR = Mathf.Min(rOut + 16f, R - 22f);
                    float r1 = Mathf.Max(rIn + 2f, lpR - 3f);
                    float r2 = Mathf.Min(R - 6f, lpR + 9f);
                    if (r2 <= r1) continue;
                    FillSector(c, s.Rel, 7f, r1, r2, SignalColor(s, now));
                }
            }
        }

        private static readonly List<Signal> _labelWarn = new List<Signal>();
        private static readonly List<Signal> _labelOther = new List<Signal>();
        private static readonly Comparison<Signal> ByDistance = (a, b) => a.DistU.CompareTo(b.DistU);
        private static float _labelCursor, _warnCursor;
        private static float _nextLabelAdvance;
        private const float LabelCycleSec = 1.5f;   // 排队轮换周期

        /// <summary>
        /// 标签限流：告警（导弹/锁定照射）永远优先，超过上限时也只轮换告警；
        /// 剩余名额给搜索信号，未显示的按 1.5s 周期排队轮换。
        /// </summary>
        private static void DrawLabels(Vector2 c, float R, float now)
        {
            _labelWarn.Clear();
            _labelOther.Clear();
            for (int i = 0; i < _signals.Count; i++)
            {
                var s = _signals[i];
                if (string.IsNullOrEmpty(s.Label)) continue;
                if (s.Missile || s.Lock) _labelWarn.Add(s);
                else _labelOther.Add(s);
            }
            int max = DirectFlightConfig.Loaded.RwrMaxLabels;
            if (max <= 0) return;
            _labelWarn.Sort(ByDistance);
            _labelOther.Sort(ByDistance);

            if (now >= _nextLabelAdvance)
            {
                _nextLabelAdvance = now + LabelCycleSec;
                _labelCursor += 1f;
                _warnCursor += 1f;
            }

            int shown = 0;
            if (_labelWarn.Count <= max)
            {
                for (int i = 0; i < _labelWarn.Count; i++) { DrawLabel(c, R, _labelWarn[i]); shown++; }
            }
            else
            {
                int start = ((int)_warnCursor) % _labelWarn.Count;
                for (int k = 0; k < max; k++) { DrawLabel(c, R, _labelWarn[(start + k) % _labelWarn.Count]); shown++; }
            }
            if (shown >= max || _labelOther.Count == 0) return;

            int slots = max - shown;
            int start2 = ((int)_labelCursor * Mathf.Max(1, slots)) % _labelOther.Count;
            for (int k = 0; k < slots && k < _labelOther.Count; k++)
                DrawLabel(c, R, _labelOther[(start2 + k) % _labelOther.Count]);
        }

        private static void DrawLabel(Vector2 c, float R, Signal s)
        {
            Vector2 dir = DirOf(s.Rel);
            float distNorm = Mathf.Clamp01(s.DistU * DirectFlightGeo.MeterPerUnit / MaxRangeMeters);
            float rIn, rOut;
            CalcSpan(s, R, distNorm, out rIn, out rOut);
            // 文字和空心圆都必须留在圆内：锚点半径上限 R-22（空心圆 r=16）
            float lpR = Mathf.Min(rOut + 16f, R - 22f);
            Vector2 lp = c + dir * Mathf.Max(rIn + 6f, lpR);
            // 闪烁/淡出：文字/空心圆与线同相位、同亮度
            Color lc = SignalColor(s, Time.unscaledTime);
            int fs = 16;                            // 13 × 1.2
            Text(new Rect(lp.x - 25f, lp.y - 10f, 50f, 20f), s.Label, lc, fs, TextAnchor.MiddleCenter);
            // 锁定：字外面套一个空心圆
            if (s.Lock && !string.IsNullOrEmpty(s.Label))
                Circle(lp, 16f, 18, 1.3f, lc);
        }

        private static void CalcSpan(Signal s, float R, float distNorm, out float rIn, out float rOut)
        {
            // 内端固定贴近圆心（不接触）；
            // 外端用“第二版”的位置：0.29R（近）→ 0.78R（最远，>=20km 压在这里）。
            rIn = R * 0.05f;
            rOut = Mathf.Lerp(R * 0.29f, R * 0.78f, Mathf.Clamp01(distNorm));
        }

        private static Vector2 DirOf(float relDeg)
        {
            float a = relDeg * Mathf.Deg2Rad;
            return new Vector2(Mathf.Sin(a), -Mathf.Cos(a)); // 机头朝上
        }

        /// <summary>
        /// 世界方向 → 机体坐标方位（度，右正，机头=0）。
        /// 用姿态矩阵（InverseTransformDirection）换算，计入机体俯仰/滚转（不只是航向）。
        /// </summary>
        private static float RelBearing(ObjectBase host, Vector3 worldDir)
        {
            try
            {
                Vector3 local = host.transform.InverseTransformDirection(worldDir);
                return Mathf.Atan2(local.x, local.z) * Mathf.Rad2Deg;
            }
            catch { return 0f; }
        }

        /// <summary>
        /// 只按航向换算的方位：脉冲搜索信号用（固定朝向）。
        /// 不含俯仰/滚转，所以压坡度时不会跟着机体姿态歪。
        /// </summary>
        private static float RelBearingYawOnly(ObjectBase host, Vector3 worldDir)
        {
            try
            {
                float yaw = host.transform.eulerAngles.y;
                float world = Mathf.Atan2(worldDir.x, worldDir.z) * Mathf.Rad2Deg;
                return Mathf.DeltaAngle(yaw, world);
            }
            catch { return 0f; }
        }

        /// <summary>被搜索亮度 0..1：收到脉冲后 0.5s 内线性变淡；下一次脉冲再亮起。</summary>
        private static float SearchBrightness(Signal s, float now)
        {
            float dt = now - s.LastPulse;
            if (dt < 0f) return 1f;
            return dt < FadeSeconds ? 1f - dt / FadeSeconds : 0f;
        }

        // ================= MAWS 联动 =================

        /// <summary>
        /// 解析 ModernSensors mod 的 MAWS 数据（反射，避免编译期依赖）：
        ///   ModernSensorsMod.MawsRegistry.TryGet(ObjectBase) → MawsState.Snapshot（真航向，float[]）。
        /// 没装 MAWS mod / 该机没有 MAWS → 不画外圈。
        /// </summary>
        private static void ResolveMaws()
        {
            if (_mawsResolved || _mawsTryGet != null) return;
            // 没装 MAWS mod 时每 30s 才再找一次（不刷屏，且 MAWS 后加载也能接上）
            float now = Time.unscaledTime;
            if (now < _nextMawsResolve) return;
            _nextMawsResolve = now + 30f;
            try
            {
                var t = AccessTools.TypeByName("ModernSensorsMod.MawsRegistry");
                if (t == null) { FailMaws("未检测到 MAWS mod（可选），RWR 不画 MAWS 外圈"); return; }
                var mi = AccessTools.Method(t, "TryGet", new[] { typeof(ObjectBase) });
                if (mi == null) { FailMaws("MAWS mod 版本不匹配（无 MawsRegistry.TryGet）"); return; }
                var fi = AccessTools.Field(mi.ReturnType, "Snapshot");
                if (fi == null) { FailMaws("MAWS mod 版本不匹配（无 MawsState.Snapshot）"); return; }
                _mawsTryGet = mi;
                _mawsSnapshotField = fi;
                _mawsResolved = true;
                DirectFlightDebug.Info("DirectFlight: 已联动 MAWS mod（RWR 外圈显示 MAWS 告警）");
            }
            catch (Exception e)
            {
                FailMaws("MAWS 联动不可用（不影响运行）: " + e.Message);
            }
        }

        private static void FailMaws(string why)
        {
            _mawsTryGet = null;
            _mawsSnapshotField = null;
            if (_mawsLoggedFail) return;
            _mawsLoggedFail = true;
            DirectFlightDebug.Info("DirectFlight: " + why);
        }

        private static void ScanMaws(ObjectBase host, float hostYaw)
        {
            _hasMaws = false;
            _mawsBearings.Clear();
            ResolveMaws();
            if (_mawsTryGet == null || _mawsSnapshotField == null) return;
            try
            {
                object state = _mawsTryGet.Invoke(null, new object[] { host });
                if (state == null) return;
                _hasMaws = true;
                var arr = _mawsSnapshotField.GetValue(state) as float[];
                if (arr == null) return;
                // MAWS Snapshot 是真航向：转回 Unity 偏航造一个水平世界方向，再按机体姿态换算
                for (int i = 0; i < arr.Length; i++)
                {
                    float unityYaw = Utils.TrueHeadingToUnityYaw(arr[i], host._geoPosition);
                    Vector3 wd = Quaternion.Euler(0f, unityYaw, 0f) * Vector3.forward;
                    _mawsBearings.Add(RelBearing(host, wd));
                }
            }
            catch { }
        }

        /// <summary>外圈 + 向心三角（顶点朝圆心、底边贴外圈），0.5s 亮/灭，颜色与 MAWS mod 的紫色一致。</summary>
        // MAWS 外圈：原来在 R+12；用户要求宽度×2 → R+24
        private const float MawsBand = 24f;
        private static float MawsOuterR(float R) { return R + MawsBand; }

        private static void DrawMawsRing(Vector2 c, float R, float now)
        {
            if (!_hasMaws) return;
            float ro = MawsOuterR(R);
            Circle(c, ro, 72, 1.6f, ColRing);   // 绿圈（与 RWR 同色）
            bool on = ((int)(now / 0.5f) & 1) == 0;
            if (!on) return;
            for (int i = 0; i < _mawsBearings.Count; i++)
            {
                Vector2 dir = DirOf(_mawsBearings[i]);
                Vector2 apex = c + dir * (R + MawsBand * 0.25f);
                Vector2 baseC = c + dir * (R + MawsBand - 2f);
                FilledTriangle(apex, baseC, 9f, ColMaws);
            }
        }

        /// <summary>实心三角形（顶点 apex、底边中点 baseCenter）；按“横向扫描线”填充。</summary>
        private static void FilledTriangle(Vector2 apex, Vector2 baseCenter, float halfW, Color col)
        {
            Vector2 axis = baseCenter - apex;
            float len = axis.magnitude;
            if (len < 1f) return;
            Vector2 d = axis / len;
            Vector2 t = new Vector2(-d.y, d.x);
            const int N = 6;
            float thick = len / N + 0.8f;
            for (int i = 1; i <= N; i++)
            {
                float f = i / (float)N;
                Vector2 center = apex + axis * f;
                float w = halfW * f;
                Seg(center - t * w, center + t * w, thick, col);
            }
        }

        // ================= 扫描 =================

        /// <summary>
        /// 导弹威胁的分类：
        ///  · 主动雷达弹（ARH）：辐射来自弹体自己 → 显示弹体、标 M；
        ///  · 无线电指令 / 半主动等：辐射（照射/指令）来自载具 → 显示“锁定/制导我的那个载具”，
        ///    用单位代码，不把弹体标成 M。
        /// </summary>
        private static void AddMissileThreat(ObjectBase host, Vector3 hp, float hostYaw, Missile m)
        {
            try
            {
                if (m == null || m.IsDestroyed || m.transform == null) return;
                Vector3 dm = m.transform.position - hp;
                float mBearing = Mathf.Atan2(dm.x, dm.z) * Mathf.Rad2Deg;   // 世界方位（脉冲相位用）
                _threatBearings.Add(RelBearing(host, dm));                   // 与告警方位同坐标系（姿态换算后）

                var ap = m._ap;
                if (ap == null) return;
                var mcc = ap._midCourseCorrection;
                bool radio = mcc != null && mcc.IsRadioCommand;
                bool sarh = ap._guidanceType == AmmunitionParameters.GuidanceType.SemiActiveRadarHoming;
                // 主动雷达导引头已开机：辐射来自弹体
                bool seekerOn = false;
                try
                {
                    seekerOn = m._seeker != null && m._seeker.isActive() &&
                               m._seeker._guidanceType == AmmunitionParameters.GuidanceType.ActiveRadarHoming;
                }
                catch { }
                if (seekerOn)
                {
                    // 导弹导引头范围：FOV 内 + 有效距离内才告警（2026-12-05 用户）
                    if (!InMissileSeeker(m, host, dm.magnitude)) return;
                    float rel = RelBearing(host, dm);
                    if (NearMissile(rel, 6f)) return;
                    _signals.Add(new Signal
                    {
                        Rel = rel, DistU = dm.magnitude, Missile = true, Lock = true,
                        Emitter = m, WorldBearing = mBearing, Air = false, Label = "M"
                    });
                    return;
                }
                // 线导无辐射；IR/TV/无制导的来袭弹 RWR 也听不到
                if (mcc != null && mcc.IsWireGuided) return;
                if (!radio && !sarh) return;
                // 半主动/无线电指令：也要求导弹导引头当前能覆盖本机（FOV + 距离）
                if (!InMissileSeeker(m, host, dm.magnitude)) return;

                // 无线电指令/半主动：威胁源是正在照射/指令它的平台
                ObjectBase src = m._launchPlatform;
                try { if (m._guidingRadarSystem != null) src = m._guidingRadarSystem._baseObject; } catch { }
                if (src == null || src.IsDestroyed || src.transform == null) return;
                Vector3 d = src.transform.position - hp;
                float b = Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg;   // 世界方位（脉冲相位用）
                float rel2 = RelBearing(host, d);                  // 机体姿态换算后的显示方位
                if (NearSignalWorld(b, 8f)) return;
                _signals.Add(new Signal
                {
                    Rel = rel2, DistU = d.magnitude, Missile = false, Lock = true, LaunchLock = true,
                    Emitter = src, WorldBearing = b, Air = DirectFlightHud.IsAir(src),
                    Period = PeriodOf(src), Label = CodeOf(src)
                });
            }
            catch { }
        }

        /// <summary>导弹导引头是否能看到本机（FOV + 有效距离）。没有 seeker/距离数据时不过滤。</summary>
        private static bool InMissileSeeker(Missile m, ObjectBase host, float distU)
        {
            try
            {
                if (m == null || m.transform == null || host == null) return true;
                var sk = m._seeker;
                if (sk == null) return true;
                if (!sk.isInSensorFOV(m.transform.position, m.transform.forward, host)) return false;
                var ap = m._ap;
                if (ap == null) return true;
                float r = ap._seekerActiveRange;
                if (r <= 0.1f) r = ap._seekerPassiveRange;
                if (r > 0.1f && distU > r) return false;
                return true;
            }
            catch { return true; }
        }

        private static bool NearThreatMissile(float rel, float tolDeg)
        {
            for (int i = 0; i < _threatBearings.Count; i++)
                if (Mathf.Abs(Mathf.DeltaAngle(_threatBearings[i], rel)) <= tolDeg) return true;
            return false;
        }

        private static void Scan(ObjectBase host)
        {
            _signals.Clear();
            _emitters.Clear();
            _candidates.Clear();
            float now = Time.unscaledTime;
            float hostYaw = host.transform.eulerAngles.y;
            Vector3 hp = host.transform.position;
            if (!ReferenceEquals(_trackHost, host)) { _tracks.Clear(); _trackHost = host; }
            foreach (var tr in _tracks.Values) tr.Seen = false;
            HostRwrBands(host);
            ScanMaws(host, hostYaw);

            // ① 威胁导弹（原版/MAWS 维护）
            _threatBearings.Clear();
            var dangers = host._dangerousMissiles;
            if (dangers != null)
                for (int i = 0; i < dangers.Count; i++) AddMissileThreat(host, hp, hostYaw, dangers[i]);

            // ①b 已在来袭列表里的导弹也补上（可能还没进 _dangerousMissiles）
            var incoming = host._incomingWeapons;
            if (incoming != null)
            {
                for (int i = 0; i < incoming.Count; i++)
                {
                    var m = incoming[i] as Missile;
                    if (m == null || m.IsDestroyed) continue;
                    Vector3 d = m.transform.position - hp;
                    if (d.magnitude * DirectFlightGeo.MeterPerUnit > ScanRangeMeters) continue;
                    AddMissileThreat(host, hp, hostYaw, m);
                }
            }

            // ③ 搜索辐射源：与本机 RWR 同波段、雷达开机、非火控雷达
            CollectEmitters(host, hostYaw, hp, now);

            // 10s 没再收到脉冲（或目标已毁）→ 彻底消失
            _deadTracks.Clear();
            foreach (var kv in _tracks)
            {
                var t = kv.Value;
                // 10s 没回波消失；慢速雷达（周期本身接近/超过 10s，如 6RPM=10s）多留一个周期，避免闪烁
                float timeout = Mathf.Max(MemorySeconds, t != null ? t.Period + 1f : MemorySeconds);
                if (kv.Key == null || kv.Key.IsDestroyed || t == null || now - t.LastPulse > timeout)
                    _deadTracks.Add(kv.Key);
            }
            for (int i = 0; i < _deadTracks.Count; i++) _tracks.Remove(_deadTracks[i]);

            // 由跟踪表生成搜索信号：方位/距离直接用“最后一次脉冲”时算好的值。
            // 两次脉冲之间完全固定在 RWR 屏幕上，不随本机姿态或辐射源移动变化。
            foreach (var t in _tracks.Values)
            {
                if (t == null || t.Obj == null) continue;
                _emitters.Add(new Emitter
                {
                    Obj = t.Obj,
                    Rel = t.RelPulse,
                    RelPulse = t.RelPulse,
                    DistU = t.DistU,
                    WorldBearing = t.WorldBearing,
                    Period = t.Period,
                    HasRpm = t.HasRpm,
                    LastPulse = t.LastPulse,
                    Air = t.Air,
                    Warn = t.Warn
                });
            }

            // ② 原版 RWR 锁定/照射告警方位（已由原版按波段过滤；能配对到发射源时用其距离）
            var bearings = host._rwrBearings;
            if (bearings != null)
            {
                for (int i = 0; i < bearings.Count; i++)
                {
                    float worldBearing = bearings[i];
                    Vector3 wd = Quaternion.Euler(0f, worldBearing, 0f) * Vector3.forward;
                    float rel = RelBearing(host, wd);
                    if (NearMissile(rel, 8f)) continue;
                    // 原版对“武器”也记一个方位（无线电指令弹会记弹体方位）；
                    // 这类已按发射/制导载具显示，弹体方位的告警条目丢掉。
                    if (NearThreatMissile(rel, 8f)) continue;
                    if (NearSignalWorld(worldBearing, 8f)) continue;
                    ObjectBase src;
                    float dist = MatchCandidate(rel, 10f, out src);
                    _signals.Add(new Signal
                    {
                        Rel = rel,
                        DistU = dist,
                        Missile = false,
                        Lock = true,
                        Emitter = src,
                        WorldBearing = worldBearing,
                        Period = PeriodOf(src),
                        Air = src != null && DirectFlightHud.IsAir(src),
                        Warn = true,   // 原版锁定/照射告警本身就按 RWR 频段过滤
                        Label = src != null ? CodeOf(src) : "?"
                    });
                }
            }

            // ③ 未被锁定告警覆盖的搜索辐射源
            for (int i = 0; i < _emitters.Count; i++)
            {
                var e = _emitters[i];
                if (NearSignalWorld(e.WorldBearing, 8f)) continue;
                _signals.Add(new Signal
                {
                    Rel = e.RelPulse,   // 脉冲搜索信号：固定朝向（只随航向转，不随俯仰滚转）
                    DistU = e.DistU,
                    Missile = false,
                    Lock = false,
                    Emitter = e.Obj,
                    WorldBearing = e.WorldBearing,
                    Period = e.Period,
                    HasRpm = e.HasRpm,
                    LastPulse = e.LastPulse,
                    Air = e.Air,
                    Warn = e.Warn,
                    Label = CodeOf(e.Obj)
                });
            }
        }

        /// <summary>本机 RWR/ESM 可接收的波段；没有专门 RWR 时退用所有 ESM 波段。</summary>
        private static void HostRwrBands(ObjectBase host)
        {
            _bands.Clear();
            try
            {
                if (host == null || host._obp == null || host._obp._esmSystems == null) return;
                AddBands(host, onlyRwr: true);
                if (_bands.Count == 0) AddBands(host, onlyRwr: false);
            }
            catch { }
        }

        private static void AddBands(ObjectBase host, bool onlyRwr)
        {
            for (int i = 0; i < host._obp._esmSystems.Count; i++)
            {
                var esm = host._obp._esmSystems[i];
                if (esm == null || esm._esm == null || esm._esm._ep == null) continue;
                if (onlyRwr && !esm._esm._ep._isRWR) continue;
                var fs = esm._esm._ep._frequencies;
                if (fs == null) continue;
                for (int k = 0; k < fs.Count; k++)
                    if (!_bands.Contains(fs[k])) _bands.Add(fs[k]);
            }
        }

        private static void CollectEmitters(ObjectBase host, float hostYaw, Vector3 hp, float now)
        {
            var om = Singleton<ObjectsManager>.Instance;
            if (om == null) return;
            // 辐射源用更远的侦测距离：预警机（E-2C/Yak-44）常在 45km 之外，
            // 超出 20km 的仍按最外圈显示。
            float maxU = EmitterRangeMeters / DirectFlightGeo.MeterPerUnit;
            AddUnits(om.ListOfAllAIUnits, host, hostYaw, hp, maxU, now);
            AddUnits(om.ListOfAllNonAIUnits, host, hostYaw, hp, maxU, now);
        }

        private static void AddUnits(List<ObjectBase> list, ObjectBase host, float hostYaw, Vector3 hp, float maxU, float now)
        {
            if (list == null) return;
            for (int i = 0; i < list.Count; i++)
            {
                var o = list[i];
                if (o == null || o.IsDestroyed || o.transform == null) continue;
                if (ReferenceEquals(o, host)) continue;
                if (IsFriendly(host, o)) continue;

                Vector3 d = o.transform.position - hp;
                float dist = d.magnitude;
                if (dist > maxU) continue;
                float b = Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg;
                var em = new Emitter
                {
                    Obj = o,
                    Rel = RelBearing(host, d),       // 机体姿态换算后的方位（连续波/配对）
                    RelPulse = RelBearingYawOnly(host, d), // 搜索脉冲：只按航向
                    DistU = dist,
                    WorldBearing = b,
                    Period = 3f,
                    Air = DirectFlightHud.IsAir(o)
                };
                _candidates.Add(em);                 // 所有非友军单位（告警配对用）
                float period; bool warn; bool hasRpm;
                if (!HasDetectableRadar(o, hp, out period, out warn, out hasRpm)) continue;

                // 只有“防空雷达波束正好扫过本机”的那一下才更新方位/距离；
                // 其余时间保持上一次脉冲的值，直到下一次脉冲（或 10s 后消失）。
                Track t;
                if (!_tracks.TryGetValue(o, out t))
                {
                    t = new Track { Obj = o, LastPulse = now };
                    _tracks[o] = t;
                    // 首次发现立即按当前姿态算一次屏幕方位
                    t.WorldBearing = b; t.RelPulse = em.RelPulse; t.DistU = dist;
                }
                else if (PulseNow(o, b, period, hasRpm, now))
                {
                    // 每转一圈只更新一次：用“这一瞬间”的本机姿态算屏幕方位，然后固定
                    t.WorldBearing = b;
                    t.RelPulse = em.RelPulse;
                    t.DistU = dist;
                    t.LastPulse = now;
                }
                t.Period = period;
                t.HasRpm = hasRpm;
                t.Warn = warn;
                t.Air = em.Air;
                t.Seen = true;
            }
        }

        /// <summary>本次扫描是否恰好是“波束扫过本机”的脉冲时刻。</summary>
        private static bool PulseNow(ObjectBase o, float worldBearing, float period, bool hasRpm, float now)
        {
            float ph;
            if (hasRpm)
            {
                float yaw;
                if (TryAntennaYaw(o, out yaw))
                {
                    float toMe = Mathf.Repeat(worldBearing + 180f, 360f);
                    float a = Mathf.Repeat(yaw - toMe, 360f) / 360f * period;
                    float b = Mathf.Repeat(toMe - yaw, 360f) / 360f * period;
                    ph = Mathf.Min(a, b);
                }
                else
                {
                    ph = Mathf.Repeat(now + worldBearing * 0.017f, period);
                }
            }
            else
            {
                ph = Mathf.Repeat(now + worldBearing * 0.017f, AirPulseSeconds);
            }
            return ph < ScanInterval;
        }

        /// <summary>
        /// 该单位是否有能被侦测到的雷达在开机：
        /// 侦测范围 = 本机 RWR 频段 ∪ Ku/X/C/S（宽频侦测）；
        /// 其中只有本机 RWR 频段内的辐射源算“告警”（触发告警音），其余只显示。
        /// 火控雷达在 RWR 频段内交给原版 _rwrBearings 告警，避免重复。
        /// </summary>
        private static bool HasDetectableRadar(ObjectBase o, Vector3 hostPos, out float period, out bool warn, out bool hasRpm)
        {
            period = AirPulseSeconds;
            warn = false;
            hasRpm = false;
            if (_bands.Count == 0) return false;   // 本机没有 RWR/ESM → 不显示辐射源
            try
            {
                if (o._obp == null || o._obp._sensorSystems == null) return false;
                for (int i = 0; i < o._obp._sensorSystems.Count; i++)
                {
                    var r = o._obp._sensorSystems[i] as SensorSystemRadar;
                    if (r == null || !r.IsOn.Value || r.Inoperable.Value) continue;
                    if (r._radar == null || r._radar._rp == null) continue;
                    var f = r._radar._rp._frequency;
                    if (!IsDetectBand(f)) continue;
                    bool rwrBand = IsRwrBand(f);
                    if (r._radar is FireControlRadar && rwrBand) continue; // 原版 RWR 告警已覆盖
                    // 定向/扇扫雷达：本机必须在它的扫描扇区、且天线朝向覆盖本机时才会被照射到。
                    // 全向旋转搜索雷达 ViewArcs 默认 ±180°，这个检查恒通过，不受影响。
                    if (!RadarPaintsUs(r, o, hostPos)) continue;
                    // 有 RPM → 按转速周期；没有 RPM（含定向搜索雷达）→ 固定 3s 一亮
                    hasRpm = r.ScanPeriodSeconds > 0.02f;
                    period = hasRpm ? r.ScanPeriodSeconds : AirPulseSeconds;
                    warn = rwrBand;
                    return true;
                }
            }
            catch { }
            return false;
        }

        /// <summary>雷达当前的天线朝向/扫描扇区是否覆盖本机（定向雷达的核心判断）。</summary>
        private static bool RadarPaintsUs(SensorSystemRadar r, ObjectBase emitter, Vector3 hostPos)
        {
            try
            {
                if (r == null || emitter == null) return false;
                // 全向（ViewArcs 默认 ±180）直接通过
                if (r._horizontalViewArc.x < -180f && r._horizontalViewArc.y > 180f) return true;
                GameObject mo = null;
                try { mo = r.getRadarMountObject(); } catch { }
                Vector3 fwd = mo != null && mo.transform != null ? mo.transform.forward : emitter.transform.forward;
                Vector3 sensorPos = r.SensorPosition;
                return r.IsObjectInFOV(sensorPos, fwd, hostPos);
            }
            catch { return true; }
        }

        /// <summary>
        /// 侦测扩频：除 Undefined 外的所有雷达频段（Ku/X/C/S 以及预警机的 UHF 等）。
        /// 告警仍只认本机 RWR 频段。
        /// </summary>
        private static bool IsWideBand(Globals.Frequency f)
        {
            return f != Globals.Frequency.Undefined;
        }

        private static bool IsRwrBand(Globals.Frequency f)
        {
            return _bands.Count > 0 && _bands.Contains(f);
        }

        private static bool IsDetectBand(Globals.Frequency f)
        {
            return IsRwrBand(f) || IsWideBand(f);
        }

        private static bool TryAntennaYaw(ObjectBase o, out float yaw)
        {
            yaw = 0f;
            try
            {
                if (o == null || o._obp == null || o._obp._sensorSystems == null) return false;
                for (int i = 0; i < o._obp._sensorSystems.Count; i++)
                {
                    var r = o._obp._sensorSystems[i] as SensorSystemRadar;
                    if (r == null || !r.IsOn.Value) continue;
                    if (r._radar == null || r._radar._rp == null) continue;
                    if (!r._radar._rp._mountRotatable && !r._radar._rp._radarRotatable) continue;
                    var mo = r.getRadarMountObject();
                    if (mo != null) { yaw = mo.transform.eulerAngles.y; return true; }
                }
            }
            catch { }
            return false;
        }

        private static float PeriodOf(ObjectBase o)
        {
            try
            {
                if (o != null && o._obp != null && o._obp._sensorSystems != null)
                    for (int i = 0; i < o._obp._sensorSystems.Count; i++)
                    {
                        var r = o._obp._sensorSystems[i] as SensorSystemRadar;
                        if (r != null && r.IsOn.Value && r.ScanPeriodSeconds > 0.02f) return r.ScanPeriodSeconds;
                    }
            }
            catch { }
            return 3f;
        }

        /// <summary>该单位是否有带 RPM（真实扫描周期）的雷达在开机。</summary>
        private static bool HasRpmRadar(ObjectBase o)
        {
            try
            {
                if (o != null && o._obp != null && o._obp._sensorSystems != null)
                    for (int i = 0; i < o._obp._sensorSystems.Count; i++)
                    {
                        var r = o._obp._sensorSystems[i] as SensorSystemRadar;
                        if (r != null && r.IsOn.Value && r.ScanPeriodSeconds > 0.02f) return true;
                    }
            }
            catch { }
            return false;
        }

        private static bool IsFriendly(ObjectBase host, ObjectBase o)
        {
            try
            {
                if (host == null || o == null || host._taskforce == null || o._taskforce == null) return false;
                return host._taskforce.RelationshipTo(o._taskforce) == RelationsState.Friendly;
            }
            catch { return false; }
        }

        // ---- 自定义 RWR 显示名（ui/rwr/rwr_txt.ini，2026-12-05 用户）----
        // [RWR_Name] 段：单位名片段=显示名；单位名（ini/短名/英文名）包含该片段即直接显示显示名，
        // 优先级高于自动生成的 CodeOf。多个片段命中时取最长（最具体）的一条。
        private static bool _nameMapLoaded;
        private static DateTime _nameMapStamp;
        private static float _nameMapNextCheck;
        private static readonly List<KeyValuePair<string, string>> _nameOverrides =
            new List<KeyValuePair<string, string>>();

        private static void EnsureNameOverrides()
        {
            // 文件可能被玩家直接编辑：每 2s 检查一次时间戳，改动后无需重启即可生效
            if (_nameMapLoaded && Time.unscaledTime < _nameMapNextCheck) return;
            _nameMapNextCheck = Time.unscaledTime + 2f;
            try
            {
                string dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? "";
                string file = Path.Combine(dir, "ui", "rwr", "rwr_txt.ini");
                if (!File.Exists(file))
                {
                    if (_nameOverrides.Count > 0) _nameOverrides.Clear();
                    _nameMapLoaded = true;
                    return;
                }
                DateTime stamp = File.GetLastWriteTime(file);
                if (_nameMapLoaded && stamp == _nameMapStamp) return;
                _nameMapStamp = stamp;
                _nameMapLoaded = true;

                bool hasSection = false;
                bool inNameSection = false;
                var tmp = new List<KeyValuePair<string, string>>();
                foreach (string raw in File.ReadAllLines(file))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line[0] == ';' || line[0] == '#') continue;
                    if (line[0] == '[' && line[line.Length - 1] == ']')
                    {
                        string sec = line.Substring(1, line.Length - 2).Trim();
                        hasSection = true;
                        inNameSection = sec.Equals("RWR_Name", StringComparison.OrdinalIgnoreCase);
                        continue;
                    }
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    if (hasSection && !inNameSection) continue; // 有段头时只认 [RWR_Name]；无段头则全收
                    string k = line.Substring(0, eq).Trim();
                    string v = line.Substring(eq + 1).Trim();
                    int sem = v.IndexOf(';');
                    if (sem >= 0) v = v.Substring(0, sem).Trim();
                    if (k.Length == 0 || v.Length == 0) continue;
                    tmp.Add(new KeyValuePair<string, string>(k, v));
                }
                tmp.Sort((a, b) =>
                {
                    int c = b.Key.Length.CompareTo(a.Key.Length);
                    return c != 0 ? c : string.CompareOrdinal(a.Key, b.Key);
                }); // 最长（最具体）优先，同长按名称稳定排序
                _nameOverrides.Clear();
                _nameOverrides.AddRange(tmp);
                DirectFlightDebug.Info("DirectFlight: RWR 名称表已加载 " + _nameOverrides.Count + " 条 (" + file + ")");
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: RWR 名称表读取异常: " + e.Message);
            }
        }

        /// <summary>按 ui/rwr/rwr_txt.ini 覆盖单位显示名；没有命中返回 null。</summary>
        private static string NameOverrideOf(ObjectBase o)
        {
            EnsureNameOverrides();
            if (o == null || _nameOverrides.Count == 0) return null;
            var cands = new List<string>(4);
            try { string s = o.getObjectIniName(); if (!string.IsNullOrEmpty(s)) cands.Add(s); } catch { }
            try { string s = o._obp != null ? o._obp._shortName : null; if (!string.IsNullOrEmpty(s)) cands.Add(s); } catch { }
            try { string s = EnglishShortName(o); if (!string.IsNullOrEmpty(s)) cands.Add(s); } catch { }
            try { string s = o.DisplayNameShort; if (!string.IsNullOrEmpty(s)) cands.Add(s); } catch { }

            for (int i = 0; i < _nameOverrides.Count; i++)
            {
                string key = _nameOverrides[i].Key;
                string bare = key.TrimStart('_', '-'); // 允许单位名没有前缀下划线（如 Su-27）
                for (int c = 0; c < cands.Count; c++)
                {
                    string cand = cands[c];
                    if (string.IsNullOrEmpty(cand)) continue;
                    if (cand.IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0
                        || (bare.Length > 0 && cand.IndexOf(bare, StringComparison.OrdinalIgnoreCase) >= 0))
                        return _nameOverrides[i].Value;
                }
            }
            return null;
        }

        /// <summary>单位代码：优先 ui/rwr/rwr_txt.ini 自定义名，否则取名称首字母 + 数字
        /// （MiG-29→M29、F-15→F15、S-300→S300）；无数字则取前 4 个字母数字。</summary>
        internal static string CodeOf(ObjectBase o)
        {
            try
            {
                if (o == null) return "?";
                string custom = NameOverrideOf(o);
                if (!string.IsNullOrEmpty(custom)) return custom;
                // 优先取英文名（中文环境下的“歼-11B”→“J-11B”→J11），
                // 避免按本地化短名取字母时把中文机型拼成 B11 之类。
                string s = EnglishShortName(o);
                if (string.IsNullOrEmpty(s)) s = o._obp != null ? o._obp._shortName : null;
                if (string.IsNullOrEmpty(s)) s = o.DisplayNameShort;
                if (string.IsNullOrEmpty(s)) return "?";
                char letter = '\0';
                string digits = "";
                for (int i = 0; i < s.Length; i++)
                {
                    char ch = s[i];
                    if (ch >= 'a' && ch <= 'z') ch = (char)(ch - 32);
                    if (ch >= 'A' && ch <= 'Z')
                    {
                        if (letter == '\0') letter = ch;
                    }
                    else if (ch >= '0' && ch <= '9')
                    {
                        if (digits.Length < 5) digits += ch;
                    }
                }
                if (letter != '\0' && digits.Length > 0) return letter + digits;
                string alnum = "";
                for (int i = 0; i < s.Length && alnum.Length < 4; i++)
                {
                    char ch = s[i];
                    if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))
                        alnum += char.ToUpperInvariant(ch);
                }
                return alnum.Length > 0 ? alnum : "?";
            }
            catch { return "?"; }
        }

        private static readonly Dictionary<string, string> _nameEnCache = new Dictionary<string, string>();

        /// <summary>从 language_en 名称文件取单位的英文短名（中文环境下也取英文）。</summary>
        private static string EnglishShortName(ObjectBase o)
        {
            try
            {
                string file;
                switch (o._type)
                {
                    case ObjectBase.ObjectType.Aircraft:
                    case ObjectBase.ObjectType.Helicopter: file = "aircraft_names.ini"; break;
                    case ObjectBase.ObjectType.Vessel:
                    case ObjectBase.ObjectType.Submarine: file = "vessel_names.ini"; break;
                    case ObjectBase.ObjectType.LandUnit: file = "land_units_names.ini"; break;
                    default: return null;
                }
                string iniName = null;
                try { iniName = o.getObjectIniName(); } catch { }
                if (string.IsNullOrEmpty(iniName)) return null;
                string key = file + "|" + iniName;
                string cached;
                if (_nameEnCache.TryGetValue(key, out cached)) return cached;

                string result = null;
                try
                {
                    EnsureEnNameFiles();
                    for (int i = 0; i < _enNameFiles.Count; i++)
                    {
                        string path = _enNameFiles[i];
                        if (!string.Equals(Path.GetFileName(path), file, StringComparison.OrdinalIgnoreCase)) continue;
                        try
                        {
                            var ini = Utils.openIniFile(path, false, true);
                            if (ini == null) continue;
                            string v = ini.readValue(iniName, "Default", "", false);
                            if (!string.IsNullOrEmpty(v))
                            {
                                int c = v.IndexOf(',');
                                result = (c >= 0 ? v.Substring(c + 1) : v).Trim();
                                break;
                            }
                        }
                        catch { }
                    }
                }
                catch { }
                _nameEnCache[key] = result;
                DirectFlightDebug.Info("DirectFlight: 英文名 " + iniName + " → " + (result ?? "(无)"));
                return result;
            }
            catch { return null; }
        }

        private static List<string> _enNameFiles;

        /// <summary>一次性扫描 StreamingAssets 下所有 language_en 的 *_names.ini（绕过 FileManager 的语言过滤）。</summary>
        private static void EnsureEnNameFiles()
        {
            if (_enNameFiles != null) return;
            _enNameFiles = new List<string>();
            try
            {
                string root = Application.streamingAssetsPath;
                if (string.IsNullOrEmpty(root)) return;
                string[] names = { "aircraft_names.ini", "vessel_names.ini", "land_units_names.ini" };
                foreach (string nm in names)
                {
                    string[] files;
                    try { files = Directory.GetFiles(root, nm, SearchOption.AllDirectories); }
                    catch { continue; }
                    foreach (string f in files)
                    {
                        string dir = Path.GetFileName(Path.GetDirectoryName(f));
                        if (string.Equals(dir, "language_en", StringComparison.OrdinalIgnoreCase))
                            _enNameFiles.Add(f);
                    }
                }
            }
            catch { }
            DirectFlightDebug.Info("DirectFlight: 英文名称文件 " + _enNameFiles.Count + " 个");
        }

        /// <summary>按方位在扫描范围内的非友军单位里找最近的发射源；找不到返外圈距离。</summary>
        private static float MatchCandidate(float rel, float tolDeg, out ObjectBase src)
        {
            src = null;
            float best = float.MaxValue;
            for (int i = 0; i < _candidates.Count; i++)
            {
                var e = _candidates[i];
                if (Mathf.Abs(Mathf.DeltaAngle(e.Rel, rel)) > tolDeg) continue;
                if (e.DistU < best) { best = e.DistU; src = e.Obj; }
            }
            return src != null ? best : MaxRangeMeters * DirectFlightGeo.MeterPerUnit * 1.5f;
        }

        private static bool NearSignal(float rel, float tolDeg)
        {
            for (int i = 0; i < _signals.Count; i++)
                if (Mathf.Abs(Mathf.DeltaAngle(_signals[i].Rel, rel)) <= tolDeg) return true;
            return false;
        }

        /// <summary>按世界方位去重：搜索信号（只随航向）与锁定/连续波（随姿态）显示坐标系不同，
        /// 但世界方位是统一的，避免压坡度时同一辐射源重复出现。</summary>
        private static bool NearSignalWorld(float worldBearing, float tolDeg)
        {
            for (int i = 0; i < _signals.Count; i++)
                if (Mathf.Abs(Mathf.DeltaAngle(_signals[i].WorldBearing, worldBearing)) <= tolDeg) return true;
            return false;
        }

        private static bool NearMissile(float rel, float tolDeg)
        {
            for (int i = 0; i < _signals.Count; i++)
                if (_signals[i].Missile && Mathf.Abs(Mathf.DeltaAngle(_signals[i].Rel, rel)) <= tolDeg) return true;
            return false;
        }

        // ================= IMGUI 图元 =================

        private static Texture2D Px()
        {
            if (_px == null)
            {
                _px = new Texture2D(1, 1, TextureFormat.RGBA32, false);
                _px.SetPixel(0, 0, Color.white);
                _px.Apply();
            }
            return _px;
        }

        private static Texture2D _lineTex;

        /// <summary>线用软边纹理（上下沿 alpha 渐变 + Bilinear），减轻 1px 贴图拉伸的锯齿。</summary>
        private static Texture2D LineTex()
        {
            if (_lineTex != null) return _lineTex;
            const int H = 8;
            _lineTex = new Texture2D(1, H, TextureFormat.RGBA32, false);
            _lineTex.wrapMode = TextureWrapMode.Clamp;
            _lineTex.filterMode = FilterMode.Bilinear;
            float[] a = { 0.08f, 0.30f, 0.70f, 1f, 1f, 0.70f, 0.30f, 0.08f };
            for (int y = 0; y < H; y++) _lineTex.SetPixel(0, y, new Color(1f, 1f, 1f, a[y]));
            _lineTex.Apply();
            return _lineTex;
        }

        private static void Seg(Vector2 a, Vector2 b, float thick, Color col)
        {
            Vector2 d = b - a;
            float len = d.magnitude;
            if (len < 0.01f) return;
            Color prev = GUI.color;
            GUI.color = col;
            Vector2 mid = (a + b) * 0.5f;
            float ang = Mathf.Atan2(d.y, d.x) * Mathf.Rad2Deg;
            Matrix4x4 old = GUI.matrix;
            GUIUtility.RotateAroundPivot(ang, mid);
            GUI.DrawTexture(new Rect(mid.x - len * 0.5f, mid.y - thick * 0.5f, len, thick), LineTex(), ScaleMode.StretchToFill);
            GUI.matrix = old;
            GUI.color = prev;
        }

        /// <summary>圆形底色纹理（带 1px 软边）。</summary>
        private static Texture2D CircleTex()
        {
            if (_circleTex != null) return _circleTex;
            const int N = 128;
            _circleTex = new Texture2D(N, N, TextureFormat.RGBA32, false);
            _circleTex.wrapMode = TextureWrapMode.Clamp;
            float half = N * 0.5f;
            for (int y = 0; y < N; y++)
            {
                for (int x = 0; x < N; x++)
                {
                    float dx = x + 0.5f - half;
                    float dy = y + 0.5f - half;
                    float d = Mathf.Sqrt(dx * dx + dy * dy) / half;
                    float a = Mathf.Clamp01((1f - d) * half);
                    _circleTex.SetPixel(x, y, new Color(1f, 1f, 1f, a));
                }
            }
            _circleTex.Apply();
            return _circleTex;
        }

        private static void FillCircle(Vector2 c, float r, Color col)
        {
            Color prev = GUI.color;
            GUI.color = col;
            GUI.DrawTexture(new Rect(c.x - r, c.y - r, r * 2f, r * 2f), CircleTex(), ScaleMode.StretchToFill);
            GUI.color = prev;
        }

        private static void Circle(Vector2 c, float r, int segs, float thick, Color col)
        {
            Vector2 prev = c + new Vector2(r, 0f);
            for (int i = 1; i <= segs; i++)
            {
                float a = Mathf.PI * 2f * i / segs;
                Vector2 p = c + new Vector2(Mathf.Cos(a) * r, Mathf.Sin(a) * r);
                Seg(prev, p, thick, col);
                prev = p;
            }
        }

        private static void Text(Rect r, string s, Color c, int size, TextAnchor align)
        {
            var st = new GUIStyle(GUI.skin.label)
            {
                fontSize = Mathf.Max(8, size),
                alignment = align,
                clipping = TextClipping.Clip
            };
            st.normal.textColor = c;
            GUI.Label(r, s, st);
        }
    }
}
