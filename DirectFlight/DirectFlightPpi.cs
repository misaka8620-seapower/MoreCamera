using System;
using System.Collections.Generic;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// 第三人称方形 PPI（任意飞行模式通用，2026-12-04 用户）：
    /// 把本机搜索雷达的扇区投影成方形（方位左右、距离上下，本机在底边中点），
    /// 显示规则沿用地面 mod 的第三人称雷达图：RCS 决定接触线长度、锁定端帽、扫描线、距离环、距离读数。
    ///
    /// 扫描模式（方形外上沿显示，下沿方形按键切换）：
    ///   SRC PD：0.75s 刷新，不计算目标运动矢量；
    ///   TWS   ：2s 刷新，目标画小方形 + 一条运动方向短线（长度随速度）；
    ///   TWS SEA：TWS 的对地/对海模式（用对海搜索雷达的接触，只显示海面/地面目标）。
    ///
    /// 交互（第三人称）：双击目标锁定；鼠标在方形内滚轮局部放大/缩小；
    /// 下沿方形按键：扫描模式 / 友军标记 / 雷达开关。友军目标在符号右上角加一个小原点。
    /// </summary>
    internal static class DirectFlightPpi
    {
        internal enum ScanMode { SrcPd = 0, Tws = 1, TwsSea = 2 }

        internal static ScanMode Mode = ScanMode.SrcPd;
        internal static bool ShowFriendlies;

        private const float ZoomStep = 0.8f;      // 每格滚轮缩放比例（上滚放大）

        private static readonly Color ColGreen = new Color(0.35f, 1f, 0.45f, 0.95f);
        private static readonly Color ColDim = new Color(0.3f, 0.9f, 0.4f, 0.35f);
        private static readonly Color ColFaint = new Color(0.3f, 0.9f, 0.4f, 0.16f);
        private static readonly Color ColYellow = new Color(1f, 0.85f, 0.2f, 0.95f);
        private static readonly Color ColRed = new Color(1f, 0.3f, 0.25f, 0.95f);
        private static readonly Color ColBg = new Color(0.02f, 0.09f, 0.07f, 0.55f);
        private static readonly Color ColText = new Color(0.35f, 1f, 0.45f, 1f);     // 顶部文字：不透明
        private static readonly Color ColMissile = new Color(0.95f, 0.95f, 1f, 0.95f); // 自身导弹/连线
        private static readonly Color ColMissileDash = new Color(0.85f, 0.9f, 1f, 0.55f);

        private sealed class Track
        {
            public ObjectBase Obj;
            public Vector3 Pos;
            public Vector3 Vel;      // 世界单位/秒（平滑后的位置差）
            public bool Painted;
            public float LastPaint;
        }

        private struct Trace
        {
            public ObjectBase Obj;
            public Vector2 Pos;
            public float Radius;
        }

        private static readonly Dictionary<ObjectBase, Track> _tracks = new Dictionary<ObjectBase, Track>();
        private static readonly List<ObjectBase> _detected = new List<ObjectBase>();
        private static readonly List<ObjectBase> _dead = new List<ObjectBase>();
        private static readonly List<Trace> _traces = new List<Trace>();
        private static float _nextRefresh;
        private static Texture2D _px;

        private static Rect _rect;
        private static Rect _btnMode, _btnFriend, _btnData, _btnRange, _btnRadar;
        // 显示距离档位（km；最后一项 = 雷达最大距离）
        private static readonly float[] RangeStepsKm = { 40f, 80f, 120f, 0f };
        private static int _rangeStep = RangeStepsKm.Length - 1;
        // 雷达扇区（相对机头，度）与当前视图（可缩放/平移，鼠标处为缩放中心）
        private static float _arcHalf = 60f;
        private static float _arcCenter;
        private static float _viewHalf = 60f;
        private static float _viewCenter;
        private static float _viewMin, _viewMax;    // 当前视图距离范围（世界单位）
        private static float _fullRangeU = 1f;
        private static ScanMode _viewMode = (ScanMode)(-1);
        private static float _k = 1f;
        // 雷达关机 + 数据链开启：PPI 显示友军数据链画面，不做本机扫描（2026-12-05 用户）
        private static bool _dlOnly;
        // 雷达开关状态跟踪：DL 开着时开雷达直接进 TWS，并保留距离/缩放/运动线
        private static bool _lastRadarOn;
        private static bool _radarStateInit;
        private static ObjectBase _lastPpiHost;

        // ================= 入口 =================

        /// <summary>Driver.OnGUI 调用（只在第三人称绘制）。</summary>
        internal static void Draw()
        {
            try
            {
                if (!DirectFlightState.IsActive) return;
                if (DirectFlightMoreCamera.IsFirstPerson()) return;
                if (!DirectFlightConfig.Loaded.ShowHud) return;
                var host = DirectFlightState.Piloted;
                if (host == null || host.transform == null) return;
                if (!HasSearchRadar(host)) return;   // 没有雷达 → 不显示

                if (!Layout(host)) return;
                HandleInput(host);

                var e = Event.current;
                if (e == null || e.type != EventType.Repaint) return;
                DrawPanel(host);
            }
            catch (Exception ex)
            {
                DirectFlightDebug.Info("DirectFlight: PPI 绘制异常: " + ex);
            }
        }

        /// <summary>
        /// PPI 方形面板当前是否占住屏幕右侧（供其它 HUD 避让，2026-12-06 用户：
        /// 直升机右侧高度显示器在 PPI 打开时被盖住 → 左移）。
        /// 只有雷达开机或数据链画面时才画方形底图；雷达关且 DL 关时只有下沿两个按钮，不占右侧。
        /// </summary>
        internal static bool TryGetSquareRect(ObjectBase host, out Rect rect)
        {
            rect = Rect.zero;
            try
            {
                if (!DirectFlightState.IsActive) return false;
                if (DirectFlightMoreCamera.IsFirstPerson()) return false;
                var cfg = DirectFlightConfig.Loaded;
                if (cfg == null || !cfg.ShowHud) return false;
                if (host == null || host.transform == null) return false;
                if (!HasSearchRadar(host)) return false;
                if (!Layout(host)) return false;
                if (!AnyRadarOn(host) && !_dlOnly) return false;
                rect = _rect;
                return true;
            }
            catch { return false; }
        }

        /// <summary>鼠标是否在雷达面板或下沿按键上（第三人称相机滚轮变倍时避让）。</summary>
        internal static bool MouseOverPpi()
        {
            try
            {
                if (!DirectFlightState.IsActive || DirectFlightMoreCamera.IsFirstPerson()) return false;
                if (!DirectFlightConfig.Loaded.ShowHud) return false;
                var host = DirectFlightState.Piloted;
                if (host == null || !HasSearchRadar(host)) return false;
                if (!Layout(host)) return false;
                Vector2 mp = new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y);
                if ((AnyRadarOn(host) || _dlOnly)
                    && (_rect.Contains(mp) || _btnMode.Contains(mp) || _btnFriend.Contains(mp)
                        || _btnData.Contains(mp) || _btnRange.Contains(mp)))
                    return true;
                // 雷达关机时 DL/RADAR 按钮也要拦截滚轮（否则会变成相机变倍）
                return _btnRadar.Contains(mp) || _btnData.Contains(mp);
            }
            catch { return false; }
        }

        /// <summary>重新进入驾驶时重置（2026-12-05 用户）：雷达关、DL 关、模式 SRC PD、
        /// 友军关、距离默认、清航迹/视图。避免沿用上一次驾驶的开关和显示状态。</summary>
        internal static void ResetOnEnter(ObjectBase host)
        {
            Mode = ScanMode.SrcPd;
            ShowFriendlies = false;
            _rangeStep = RangeStepsKm.Length - 1;
            _viewMode = (ScanMode)(-1);
            _tracks.Clear();
            _detected.Clear();
            _traces.Clear();
            _nextRefresh = 0f;
            _dlOnly = false;
            _lastRadarOn = false;
            _radarStateInit = false;
            _lastPpiHost = null;
            try
            {
                if (host != null)
                {
                    int n = 0;
                    foreach (var r in AllSearchRadars(host))
                    {
                        try
                        {
                            if (r == null || r.Inoperable.Value || !r.IsOn.Value) continue;
                            r.Disable();
                            n++;
                        }
                        catch { }
                    }
                    SyncRadarFlag(host, false);
                    if (n > 0) DirectFlightDebug.Info("DirectFlight: 进入驾驶重置雷达，已关 " + n);
                }
            }
            catch { }
            try { DirectFlightHud.ResetDatalink(); } catch { }
            DirectFlightDebug.Info("DirectFlight: 进入驾驶 → PPI/DL/雷达已重置（雷达关、DL 关、SRC PD、友军关）");
        }

        // ================= 布局 / 雷达数据 =================

        private static bool Layout(ObjectBase host)
        {
            // 地面 mod 第三人称小图：直径 = min(260, H*0.26)；这里方形边长放大 30%
            float ground = Mathf.Min(260f, Screen.height * 0.26f);
            float side = Mathf.Round(ground * 1.3f);
            float margin = 18f;
            float x = Screen.width - margin - side;
            float y = (Screen.height - side) * 0.5f;
            _rect = new Rect(x, y, side, side);
            _k = Mathf.Max(0.6f, side / 260f);

            // 方形按键：缩小到原来的一半。
            // 雷达开机 = 5 键；雷达关机 + 数据链开 = DL/友军/距离/雷达 4 键；都关 = DL/雷达 2 键。
            float bs = Mathf.Round(side * 0.1f);
            float gap = Mathf.Round(side * 0.03f);
            float by = _rect.yMax + 8f;
            bool radarOn = AnyRadarOn(host);
            _dlOnly = !radarOn && DirectFlightHud.DatalinkOn;

            // DL 开着时开雷达：直接进 TWS；不清航迹，_viewMode 同步为 TWS 以免 ResetView
            // → 继承数据链画面的显示距离/缩放/运动线（2026-12-05 用户）。
            if (!ReferenceEquals(_lastPpiHost, host))
            {
                _lastPpiHost = host;
                _lastRadarOn = radarOn;
                _radarStateInit = true;
            }
            else if (_radarStateInit && radarOn != _lastRadarOn)
            {
                if (radarOn && DirectFlightHud.DatalinkOn)
                {
                    Mode = ScanMode.Tws;
                    _viewMode = ScanMode.Tws;
                }
                _lastRadarOn = radarOn;
            }

            float n = radarOn ? 5f : (_dlOnly ? 4f : 2f);
            float total = bs * n + gap * (n - 1f);
            float bx = _rect.center.x - total * 0.5f;
            _btnMode = Rect.zero;
            _btnFriend = Rect.zero;
            _btnRange = Rect.zero;
            if (radarOn)
            {
                _btnMode = new Rect(bx, by, bs, bs);
                _btnFriend = new Rect(bx + (bs + gap), by, bs, bs);
                _btnData = new Rect(bx + (bs + gap) * 2f, by, bs, bs);
                _btnRange = new Rect(bx + (bs + gap) * 3f, by, bs, bs);
                _btnRadar = new Rect(bx + (bs + gap) * 4f, by, bs, bs);
            }
            else if (_dlOnly)
            {
                _btnData = new Rect(bx, by, bs, bs);
                _btnFriend = new Rect(bx + (bs + gap), by, bs, bs);
                _btnRange = new Rect(bx + (bs + gap) * 2f, by, bs, bs);
                _btnRadar = new Rect(bx + (bs + gap) * 3f, by, bs, bs);
            }
            else
            {
                _btnData = new Rect(bx, by, bs, bs);
                _btnRadar = new Rect(bx + (bs + gap), by, bs, bs);
            }

            // 扇区：有明确水平视场角就用它，否则默认前向 ±60°
            _arcHalf = 60f;
            _arcCenter = 0f;
            try
            {
                if (DirectFlightWeapons.TryGetRadarViewArcs(host, out Vector2 hArc, out Vector2 _))
                {
                    float span = Mathf.Abs(hArc.y - hArc.x);
                    if (span > 20f && span < 350f)
                    {
                        _arcHalf = Mathf.Clamp(span * 0.5f, 10f, 90f);
                        _arcCenter = (hArc.x + hArc.y) * 0.5f;
                    }
                }
            }
            catch { }

            float radarU = MaxRangeOf(ModeRadars(host));
            if (radarU <= 0.01f) radarU = MaxRangeOf(AllSearchRadars(host));
            if (radarU <= 0.01f) return false;
            float stepKm = RangeStepsKm[Mathf.Clamp(_rangeStep, 0, RangeStepsKm.Length - 1)];
            _fullRangeU = stepKm > 0.5f
                ? Mathf.Min(radarU, stepKm * 1000f / DirectFlightGeo.MeterPerUnit)
                : radarU;
            if (_viewMode != Mode) { _viewMode = Mode; ResetView(); }
            return _viewMax > 0.01f;
        }

        private static void ResetView()
        {
            _viewCenter = _arcCenter;
            _viewHalf = _arcHalf;
            _viewMin = 0f;
            _viewMax = Mathf.Max(1f, _fullRangeU);
        }

        /// <summary>以鼠标位置为中心缩放（屏幕上鼠标指的那一点保持不动）。</summary>
        private static void ZoomAt(Vector2 mouse, bool zoomIn)
        {
            float m = _rect.width * 0.06f;
            float cx = _rect.center.x;
            float bottom = _rect.yMax - m;
            float top = _rect.y + m;
            float halfW = _rect.width * 0.5f - m;
            float u0 = Mathf.Clamp((mouse.x - cx) / Mathf.Max(1f, halfW), -1f, 1f);
            float v0 = Mathf.Clamp((bottom - mouse.y) / Mathf.Max(1f, bottom - top), 0f, 1f);

            float k = zoomIn ? ZoomStep : 1f / ZoomStep;

            // 方位：以鼠标横向位置为锚
            float newHalf = Mathf.Clamp(_viewHalf * k, 0.5f, _arcHalf);
            float newCenter = _viewCenter + u0 * (_viewHalf - newHalf);
            float lim = Mathf.Max(0f, _arcHalf - newHalf);
            newCenter = Mathf.Clamp(newCenter, _arcCenter - lim, _arcCenter + lim);

            // 距离：以鼠标纵向位置为锚
            float spanOld = Mathf.Max(0.01f, _viewMax - _viewMin);
            float d0 = _viewMin + v0 * spanOld;
            float newSpan = Mathf.Clamp(spanOld * k, _fullRangeU * 0.01f, _fullRangeU);
            float newMin = d0 - v0 * newSpan;
            if (newMin < 0f) newMin = 0f;
            float newMax = newMin + newSpan;
            if (newMax > _fullRangeU) { newMax = _fullRangeU; newMin = Mathf.Max(0f, newMax - newSpan); }

            _viewHalf = newHalf;
            _viewCenter = newCenter;
            _viewMin = newMin;
            _viewMax = newMax;
            // 局部放大只是显示变换：不清航迹、不强制刷新。
            // 否则缩放会重置 t.Pos/t.Vel，速度矢量要重新累积（甚至用很短间隔算出抖动值）。
        }

        private static bool HasSearchRadar(ObjectBase host)
        {
            try
            {
                if (host == null || host._obp == null) return false;
                if (host._obp._airSearchRadars != null && host._obp._airSearchRadars.Count > 0) return true;
                if (host._obp._surfaceSearchRadars != null && host._obp._surfaceSearchRadars.Count > 0) return true;
            }
            catch { }
            return false;
        }

        private static List<SensorSystemRadar> AllSearchRadars(ObjectBase host)
        {
            var list = new List<SensorSystemRadar>();
            try
            {
                if (host._obp == null) return list;
                if (host._obp._airSearchRadars != null) list.AddRange(host._obp._airSearchRadars);
                if (host._obp._surfaceSearchRadars != null) list.AddRange(host._obp._surfaceSearchRadars);
            }
            catch { }
            return list;
        }

        private static List<SensorSystemRadar> ModeRadars(ObjectBase host)
        {
            try
            {
                if (host._obp == null) return new List<SensorSystemRadar>();
                var air = host._obp._airSearchRadars;
                var sea = host._obp._surfaceSearchRadars;
                // TWS SEA 优先对海搜索雷达；没有就用对空雷达的接触（Role=SurfaceAndAir 的雷达只在 air 表里）
                if (Mode == ScanMode.TwsSea)
                    return sea != null && sea.Count > 0 ? sea : (air ?? new List<SensorSystemRadar>());
                return air != null && air.Count > 0 ? air : (sea ?? new List<SensorSystemRadar>());
            }
            catch { return new List<SensorSystemRadar>(); }
        }

        private static float MaxRangeOf(List<SensorSystemRadar> radars)
        {
            float best = 0f;
            if (radars == null) return best;
            foreach (var r in radars)
            {
                try
                {
                    if (r == null || r._radar == null || r._radar._rp == null) continue;
                    float u = r._radar._rp._maxRange;
                    if (u > best) best = u;
                }
                catch { }
            }
            return best;
        }

        private static bool AnyRadarOn(ObjectBase host)
        {
            foreach (var r in AllSearchRadars(host))
            {
                try { if (r != null && r.IsOn.Value && !r.Inoperable.Value) return true; }
                catch { }
            }
            return false;
        }

        private static void ToggleRadars(ObjectBase host)
        {
            bool turnOff = AnyRadarOn(host);
            int n = 0;
            foreach (var r in AllSearchRadars(host))
            {
                try
                {
                    if (r == null || r.Inoperable.Value) continue;
                    if (turnOff) { if (r.IsOn.Value) r.Disable(); }
                    else { if (!r.IsOn.Value) r.Enable(false); }
                    n++;
                }
                catch { }
            }
            bool airOn = false;
            try
            {
                if (host._obp != null && host._obp._airSearchRadars != null)
                    foreach (var r in host._obp._airSearchRadars)
                        if (r != null && r.IsOn.Value && !r.Inoperable.Value) { airOn = true; break; }
            }
            catch { }
            SyncRadarFlag(host, airOn);
            DirectFlightDebug.Info("DirectFlight: PPI 雷达 " + (turnOff ? "关闭" : "开启") + " (" + n + ")");
        }

        private static System.Reflection.PropertyInfo _isRadarOnProp;
        private static System.Reflection.PropertyInfo _rpValueProp;

        /// <summary>直接开关雷达后同步 ObjectBase.IsAirSearchRadarsOn（面板显示用，原版由 ViewModel 维护）。</summary>
        private static void SyncRadarFlag(ObjectBase host, bool on)
        {
            try
            {
                if (host == null) return;
                if (_isRadarOnProp == null) _isRadarOnProp = AccessTools.Property(typeof(ObjectBase), "IsAirSearchRadarsOn");
                object rp = _isRadarOnProp != null ? _isRadarOnProp.GetValue(host, null) : null;
                if (rp == null) return;
                if (_rpValueProp == null) _rpValueProp = AccessTools.Property(rp.GetType(), "Value");
                if (_rpValueProp != null) _rpValueProp.SetValue(rp, on, null);
            }
            catch { }
        }

        // ================= 刷新（按模式刷新率） =================

        private static float RefreshInterval
        {
            // 数据链画面：友军数据每 2s 更新一次，PPI 同步即可（不做本机扫描，2026-12-05 用户）
            get { return _dlOnly ? 2f : (Mode == ScanMode.SrcPd ? 0.75f : 2f); }
        }

        private static float _refreshStart;      // 本次刷新时刻（扫描线相位基准）
        private static float _refreshInterval = 0.75f;
        private static int _refreshIndex;        // 刷新序号（奇偶决定扫描线方向：左→右 / 右→左）

        private static void TickRefresh(ObjectBase host)
        {
            float now = Time.unscaledTime;
            bool radarOn = AnyRadarOn(host);
            _dlOnly = !radarOn && DirectFlightHud.DatalinkOn;

            if (now < _nextRefresh) return;
            _refreshInterval = Mathf.Max(0.05f, RefreshInterval);
            _nextRefresh = now + _refreshInterval;
            _refreshStart = now;
            _refreshIndex++;

            _detected.Clear();
            // 本机雷达开机才读雷达接触；雷达关机时 PPI 不做本机扫描，
            // 只显示友军数据链目标（2026-12-05 用户）。
            if (radarOn)
            {
                foreach (var r in ModeRadars(host))
                {
                    try
                    {
                        if (r == null || r._detectedObjects == null) continue;
                        foreach (var o in r._detectedObjects)
                        {
                            if (o == null || o.IsDestroyed || ReferenceEquals(o, host)) continue;
                            if (!_detected.Contains(o)) _detected.Add(o);
                        }
                    }
                    catch { }
                }
            }

            // 数据链目标也进 PPI（2026-12-05 用户）：敌方（DL 2 档）常显。
            // 友方数据链接触**始终**进 _detected，FRIEND 开关只在绘制时隐藏——
            // 这样切 FRIEND 不会删航迹、不会重置 TWS 运动线。
            try
            {
                if (DirectFlightHud.DatalinkMode >= 2)
                {
                    var dl = DirectFlightHud.DatalinkHostiles();
                    if (dl != null)
                        for (int i = 0; i < dl.Count; i++)
                        {
                            var o = dl[i];
                            if (o != null && !o.IsDestroyed && !ReferenceEquals(o, host) && !_detected.Contains(o))
                                _detected.Add(o);
                        }
                }
                var dlf = DirectFlightHud.DatalinkFriendlies();
                if (dlf != null)
                    for (int i = 0; i < dlf.Count; i++)
                    {
                        var o = dlf[i];
                        if (o != null && !o.IsDestroyed && !ReferenceEquals(o, host) && !_detected.Contains(o))
                            _detected.Add(o);
                    }
            }
            catch { }

            for (int i = 0; i < _detected.Count; i++)
            {
                var o = _detected[i];
                if (!Wanted(host, o)) { _tracks.Remove(o); continue; }   // 模式/友军开关切走后立即消失
                Track t;
                if (!_tracks.TryGetValue(o, out t)) { t = new Track { Obj = o }; _tracks[o] = t; }
                float dt = t.Painted ? now - t.LastPaint : 0f;
                Vector3 np = o.transform.position;
                if (_dlOnly || Mode != ScanMode.SrcPd)
                {
                    // 直接用本次刷新间隔内的位置差算速度（不做额外平滑）
                    if (t.Painted && dt > 0.05f) t.Vel = (np - t.Pos) / dt;
                }
                else t.Vel = Vector3.zero;     // SRC PD：不计算运动矢量
                t.Pos = np;
                t.Painted = true;
                t.LastPaint = now;
            }

            // 清掉不在本次探测列表里的航迹
            _dead.Clear();
            foreach (var kv in _tracks)
            {
                if (kv.Key == null || kv.Key.IsDestroyed || !_detected.Contains(kv.Key)) _dead.Add(kv.Key);
            }
            for (int i = 0; i < _dead.Count; i++) _tracks.Remove(_dead[i]);
        }

        /// <summary>该目标在当前扫描模式下是否要处理（空/海模式）。
        /// 友军显示、视图扇区/距离都只在绘制时过滤，不在这里删航迹——否则改距离档/滚轮缩放/友军开关会把运动线清掉。</summary>
        private static bool Wanted(ObjectBase host, ObjectBase o)
        {
            try
            {
                if (o == null || o.IsDestroyed || o.transform == null || ReferenceEquals(o, host)) return false;

                // TWS/TWS SEA / 数据链画面忽视箔条
                if ((_dlOnly || Mode != ScanMode.SrcPd) && o._type == ObjectBase.ObjectType.Chaff) return false;
                // 数据链画面不按扫描模式的空/海过滤，显示友军更新的全部目标
                if (!_dlOnly)
                {
                    bool air = DirectFlightHud.IsAir(o);
                    if (Mode == ScanMode.TwsSea && air) return false;
                    if (Mode == ScanMode.Tws && !air) return false;
                }

                // 仅在正上/正下（水平距离≈0）无法画位置时丢弃；视图范围由 DrawTracks 过滤
                Vector3 d = o.transform.position - host.transform.position;
                return new Vector2(d.x, d.z).magnitude >= 0.01f;
            }
            catch { return false; }
        }

        // ================= 绘制 =================

        private static void DrawPanel(ObjectBase host)
        {
            TickRefresh(host);
            bool radarOn = AnyRadarOn(host);
            // 雷达关机：DL 按钮始终显示（便于开数据链）；DL 未开时只留 DL/RADAR 两个按钮。
            // DL 开启后继续画 PPI（数据链画面：不做本机扫描，目标由友军更新，2026-12-05 用户）。
            if (!radarOn && !_dlOnly)
            {
                DrawButton(_btnData, DirectFlightUI.Get("PpiDatalink", "DL"),
                    DirectFlightHud.DatalinkOn, DatalinkColor());
                DrawButton(_btnRadar, DirectFlightUI.Get("PpiRadar", "RADAR"), false, ColRed);
                return;
            }
            Rect r = _rect;
            float m = 0f;                       // 不留白：网格铺满方框
            float cx = r.center.x;
            float bottom = r.yMax;
            float top = r.y;
            float halfW = r.width * 0.5f;
            Color green = ColGreen;

            // 上沿：左外沿顶部=距离，左/右=视图角度，中间=扫描模式（都用不透明文字）
            float leftDeg = _viewCenter - _viewHalf;
            float rightDeg = _viewCenter + _viewHalf;
            int angSize = Mathf.Clamp(Mathf.RoundToInt(12f * _k), 8, 14);
            float topY = r.y - 26f * _k;
            Text(new Rect(r.x, topY, 56f * _k, 22f * _k),
                string.Format(DirectFlightUI.Get("PpiRange", "{0} km"), (_viewMax * DirectFlightGeo.MeterPerUnit / 1000f).ToString("0.#")),
                ColText, angSize, TextAnchor.MiddleLeft);
            Text(new Rect(r.x + 56f * _k, topY, 66f * _k, 22f * _k),
                leftDeg.ToString("+0;-0;0") + "°", ColText, angSize, TextAnchor.MiddleLeft);
            Text(new Rect(r.x, topY, r.width, 22f * _k),
                _dlOnly ? DirectFlightUI.Get("PpiModeDlTwsOff", "DL TWS OFF") : ModeName(Mode),
                ColText, Mathf.RoundToInt(14f * _k), TextAnchor.MiddleCenter);
            Text(new Rect(r.xMax - 2f - 70f * _k, topY, 70f * _k, 22f * _k),
                rightDeg.ToString("+0;-0;0") + "°", ColText, angSize, TextAnchor.MiddleRight);

            Fill(r, ColBg);
            Outline(r, 2f, green);

            // 网格：横向 4 等分（距离）、纵向 3 等分（方位），不单独标 0°/朝向
            for (int i = 1; i <= 4; i++)
            {
                float y = bottom - (bottom - top) * i / 4f;
                Seg(new Vector2(r.x + m, y), new Vector2(r.xMax - m, y), 1f, ColFaint);
            }
            for (int j = 1; j <= 3; j++)
            {
                float x = r.x + m + (r.xMax - r.x - m * 2f) * j / 4f;
                Seg(new Vector2(x, top), new Vector2(x, bottom), 1f, ColFaint);
            }

            // 本机符号（底边中点；视图已放大到不含 0 距离时隐藏）
            if (_viewMin < 0.5f)
            {
                Seg(new Vector2(cx, bottom), new Vector2(cx - 5f * _k, bottom + 8f * _k), 1.8f, green);
                Seg(new Vector2(cx, bottom), new Vector2(cx + 5f * _k, bottom + 8f * _k), 1.8f, green);
                Seg(new Vector2(cx, bottom), new Vector2(cx, bottom + 9f * _k), 1.8f, green);
            }

            // 雷达扫描线（方位角投影成竖线）——数据链画面不做本机扫描
            if (radarOn) DrawSweep(cx, halfW, top, bottom);

            // 局部放大时左下角显示倍数
            float zoomX = Mathf.Max(1f, _fullRangeU / Mathf.Max(1f, _viewMax));
            if (zoomX > 1.05f)
                Text(new Rect(r.x + 4f, bottom - 18f * _k, 80f * _k, 18f * _k),
                    "x" + zoomX.ToString("0.#"), ColDim, 11, TextAnchor.MiddleLeft);

            // 接触（锁定目标最后画，压在最上面）
            _traces.Clear();
            ObjectBase locked = DirectFlightState.Locked;
            DrawTracks(host, locked, false, cx, bottom, halfW, top);
            DrawTracks(host, locked, true, cx, bottom, halfW, top);

            // TWS：自身导弹位置 + 到目标的连线（导引头距离内实线、其余虚线）；数据链画面也按 TWS 页显示
            if (_dlOnly || Mode != ScanMode.SrcPd) DrawHostMissiles(host, cx, bottom, halfW, top);

            // 右侧射程显示器：最大射程/最小射程短横线、目标距离长横线（与目标位置平齐）、不可逃逸区匚型
            DrawRangeScale(host, r, bottom, top);

            // 下沿方形按键
            Color dlCol = DatalinkColor();
            if (radarOn)
            {
                DrawButton(_btnMode, DirectFlightUI.Get("PpiScanToggle", "SCAN"), true, green);
                DrawButton(_btnFriend, DirectFlightUI.Get("PpiFriendlies", "FRIEND"), ShowFriendlies, ShowFriendlies ? ColYellow : ColDim);
                DrawButton(_btnData, DirectFlightUI.Get("PpiDatalink", "DL"), DirectFlightHud.DatalinkOn, dlCol);
                DrawButton(_btnRange, DirectFlightUI.Get("PpiDist", "Dist"), _rangeStep < RangeStepsKm.Length - 1, green);
                DrawButton(_btnRadar, DirectFlightUI.Get("PpiRadar", "RADAR"), true, green);
            }
            else
            {
                // 数据链画面：没有本机扫描，不显示 SCAN 按钮
                DrawButton(_btnData, DirectFlightUI.Get("PpiDatalink", "DL"), DirectFlightHud.DatalinkOn, dlCol);
                DrawButton(_btnFriend, DirectFlightUI.Get("PpiFriendlies", "FRIEND"), ShowFriendlies, ShowFriendlies ? ColYellow : ColDim);
                DrawButton(_btnRange, DirectFlightUI.Get("PpiDist", "Dist"), _rangeStep < RangeStepsKm.Length - 1, green);
                DrawButton(_btnRadar, DirectFlightUI.Get("PpiRadar", "RADAR"), false, ColRed);
            }
        }

        private static void DrawTracks(ObjectBase host, ObjectBase locked, bool lockedPass,
            float cx, float bottom, float halfW, float top)
        {
            float now = Time.unscaledTime;
            foreach (var kv in _tracks)
            {
                var o = kv.Key;
                var t = kv.Value;
                if (o == null || !t.Painted) continue;
                bool isLocked = ReferenceEquals(o, locked);
                if (isLocked != lockedPass) continue;

                // 友军显示开关只影响绘制，不删航迹（切 FRIEND 不重置运动线）
                bool friendly = !DirectFlightHud.IsHostileTo(host, o);
                if (friendly && !ShowFriendlies) continue;

                bool tws = _dlOnly || Mode != ScanMode.SrcPd; // 数据链画面用 TWS 样式（实心小方块 + 运动线）
                Vector3 wp = t.Pos;
                if (tws)
                {
                    float dt = now - t.LastPaint;
                    if (dt > 0f) wp += t.Vel * Mathf.Min(dt, 2.5f);
                }
                Vector3 d = wp - host.transform.position;
                float flat = new Vector2(d.x, d.z).magnitude;
                if (flat < 0.01f || flat < _viewMin || flat > _viewMax) continue;
                float bearing = Mathf.Repeat(Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg + 360f, 360f);
                float rel = Mathf.DeltaAngle(host.transform.eulerAngles.y, bearing);
                if (Mathf.Abs(Mathf.DeltaAngle(rel, _viewCenter)) > _viewHalf) continue;

                Vector2 pos = Map(rel, flat, cx, bottom, halfW, top);
                Color col = isLocked ? ColYellow : ColGreen;
                float rcs = RcsOf(o);
                float tick = Mathf.Lerp(5f, 20f, Mathf.Clamp01((Mathf.Log10(Mathf.Max(0.01f, rcs)) + 3f) / 8f)) * _k;

                if (!tws)
                {
                    // SRC：横向短线，长度按 RCS（锁定加两端竖线帽）
                    Seg(new Vector2(pos.x - tick * 0.5f, pos.y), new Vector2(pos.x + tick * 0.5f, pos.y), 1.8f, col);
                    if (isLocked) DrawCaps(pos, new Vector2(1f, 0f), new Vector2(0f, 1f), tick, col);
                }
                else
                {
                    // TWS：实心小方形 + 运动方向短线（长度随速度）
                    float s = Mathf.Max(3f, 3.5f * _k);
                    Fill(new Rect(pos.x - s, pos.y - s, s * 2f, s * 2f), col);
                    DrawVelocityLine(host, o, t, wp, pos, col, cx, bottom, halfW, top);
                    if (isLocked)
                    {
                        // 锁定：目标两侧两条竖线（不框住）
                        float hh = s * 2.4f;
                        float dx = s * 2.4f;
                        Seg(new Vector2(pos.x - dx, pos.y - hh), new Vector2(pos.x - dx, pos.y + hh), 2f, ColYellow);
                        Seg(new Vector2(pos.x + dx, pos.y - hh), new Vector2(pos.x + dx, pos.y + hh), 2f, ColYellow);
                    }
                }

                if (friendly)
                {
                    // 友军：符号右上角一个小原点
                    Vector2 dp = new Vector2(pos.x + 7f * _k, pos.y - 7f * _k);
                    Dot(dp, 2.6f * _k, col);
                }

                _traces.Add(new Trace { Obj = o, Pos = pos, Radius = Mathf.Max(10f, tick * 0.5f + 4f) });
            }
        }

        private static void DrawVelocityLine(ObjectBase host, ObjectBase o, Track t, Vector3 wp,
            Vector2 pos, Color col, float cx, float bottom, float halfW, float top)
        {
            try
            {
                Vector3 vel = t.Vel;
                float speedMps = new Vector2(vel.x, vel.z).magnitude * DirectFlightGeo.MeterPerUnit;
                if (speedMps < 1f) return;

                // 关键：端点必须从“画面上目标所在的同一个世界点 wp”出发。
                // 之前用 t.Pos + vel，而目标显示在 t.Pos + vel*dt；TWS 刷新 2s 时 dt>1s，
                // 端点会落在显示位置后方，方向随 dt 变化来回翻转（上下抽动）。
                Vector3 p2 = wp + vel * 1.0f;
                Vector3 d2 = p2 - host.transform.position;
                float flat2 = new Vector2(d2.x, d2.z).magnitude;
                float bearing2 = Mathf.Repeat(Mathf.Atan2(d2.x, d2.z) * Mathf.Rad2Deg + 360f, 360f);
                float rel2 = Mathf.DeltaAngle(host.transform.eulerAngles.y, bearing2);
                Vector2 pos2 = MapRaw(rel2, flat2, cx, bottom, halfW, top);
                Vector2 dir = pos2 - pos;
                if (dir.sqrMagnitude < 1e-6f) return;
                dir.Normalize();
                float len = Mathf.Clamp(speedMps * 0.45f, 7f, 32f) * _k * (2f / 3f);   // 长度缩短 1/3
                Seg(pos, pos + dir * len, 1.8f, col);
            }
            catch { }
        }

        private static void DrawCaps(Vector2 pos, Vector2 tangent, Vector2 dir, float tick, Color col)
        {
            float gap = 3f * _k;
            float cap = Mathf.Max(4f, tick * 0.35f);
            Vector2 a = pos - tangent * (tick * 0.5f + gap);
            Vector2 b = pos + tangent * (tick * 0.5f + gap);
            Seg(a - dir * cap, a + dir * cap, 1.6f, col);
            Seg(b - dir * cap, b + dir * cap, 1.6f, col);
        }

        /// <summary>
        /// 扫描线：定向搜索雷达没有 RPM，不能跟天线转。
        /// 改为按当前模式的刷新率扫——每次刷新从左边扫到右边，扫到右边即下一次刷新。
        /// </summary>
        private static void DrawSweep(float cx, float halfW, float top, float bottom)
        {
            // 左右往复：刷序号为偶从左扫到右，为奇从右扫回左
            bool rev = (_refreshIndex & 1) == 1;
            float t = Mathf.Clamp01((Time.unscaledTime - _refreshStart) / Mathf.Max(0.05f, _refreshInterval));
            float rel = rev
                ? Mathf.Lerp(_viewCenter + _viewHalf, _viewCenter - _viewHalf, t)
                : Mathf.Lerp(_viewCenter - _viewHalf, _viewCenter + _viewHalf, t);
            for (int k = 0; k <= 2; k++)
            {
                float rr = rev ? rel + k * 2.5f : rel - k * 2.5f;   // 尾迹在运动方向后方
                if (Mathf.Abs(rr - _viewCenter) > _viewHalf) continue;
                float x = cx + ((rr - _viewCenter) / Mathf.Max(0.001f, _viewHalf)) * halfW;
                float a = k == 0 ? 0.9f : 0.12f;
                Seg(new Vector2(x, top), new Vector2(x, bottom), k == 0 ? 1.8f : 1f,
                    new Color(0.45f, 1f, 0.55f, a));
            }
        }

        // ================= 自身导弹（TWS） =================

        private static readonly List<Missile> _hostMissiles = new List<Missile>();

        private static void CollectHostMissiles(ObjectBase host)
        {
            _hostMissiles.Clear();
            try
            {
                if (host == null || host._obp == null || host._obp._weaponSystems == null) return;
                var systems = host._obp._weaponSystems;
                for (int i = 0; i < systems.Count; i++)
                {
                    var ws = systems[i];
                    if (ws == null || ws._launchedWeapons == null) continue;
                    for (int k = 0; k < ws._launchedWeapons.Count; k++)
                    {
                        var m = ws._launchedWeapons[k] as Missile;
                        if (m == null || m.IsDestroyed) continue;
                        if (!ReferenceEquals(m._launchPlatform, host)) continue;
                        if (!_hostMissiles.Contains(m)) _hostMissiles.Add(m);
                    }
                }
            }
            catch { }
        }

        private static void DrawHostMissiles(ObjectBase host, float cx, float bottom, float halfW, float top)
        {
            CollectHostMissiles(host);
            if (_hostMissiles.Count == 0) return;
            Vector3 hp = host.transform.position;
            float hostYaw = host.transform.eulerAngles.y;
            for (int i = 0; i < _hostMissiles.Count; i++)
            {
                var m = _hostMissiles[i];
                if (m == null || m.transform == null) continue;
                Vector3 mp = m.transform.position;
                Vector3 d = mp - hp;
                float dist = new Vector2(d.x, d.z).magnitude;
                float bearing = Mathf.Repeat(Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg + 360f, 360f);
                float rel = Mathf.DeltaAngle(hostYaw, bearing);
                if (dist < _viewMin || dist > _viewMax) continue;
                if (Mathf.Abs(Mathf.DeltaAngle(rel, _viewCenter)) > _viewHalf) continue;
                Vector2 p = Map(rel, dist, cx, bottom, halfW, top);

                // 导弹符号（菱形）始终画
                Diamond(p, Mathf.Max(5f, 6f * _k), 1.6f, ColMissile);

                // 连线末端 = 导弹的实际目标点：
                // 已锁定 → 锁定目标位置；未锁定 → 当前已知目标点/装订点（末端画空心圆圈）。
                bool locked = false;
                ObjectBase lockedT = null;
                try { lockedT = m.CurrentIntendedTargetObject; } catch { }
                Vector3 tp;
                if (lockedT != null && !lockedT.IsDestroyed && lockedT.transform != null)
                {
                    locked = true;
                    tp = lockedT.transform.position;
                }
                else if (!TryMissilePoint(m, out tp))
                {
                    continue;   // 连目标点都还没有：只画导弹
                }

                Vector3 dt = tp - hp;
                float tdist = new Vector2(dt.x, dt.z).magnitude;
                float tbearing = Mathf.Repeat(Mathf.Atan2(dt.x, dt.z) * Mathf.Rad2Deg + 360f, 360f);
                float trel = Mathf.DeltaAngle(hostYaw, tbearing);
                Vector2 q = Map(trel, Mathf.Clamp(tdist, _viewMin, _viewMax), cx, bottom, halfW, top);
                float worldDist = Vector3.Distance(mp, tp);
                float seeker = SeekerRangeU(m);
                float f = worldDist > 0.01f ? Mathf.Clamp01(seeker / worldDist) : 1f;
                Vector2 mid = Vector2.Lerp(p, q, f);
                Seg(p, mid, 1.5f, ColMissile);                          // 导引头距离内：实线
                DashedSeg(mid, q, 4f, 3f, 1.2f, ColMissileDash);        // 剩余到目标：虚线
                if (!locked)                                            // 未锁定：目标点画空心圆圈
                    CircleOutline(q, Mathf.Max(4f, 5f * _k), 14, 1.5f, ColMissile);
            }
        }

        /// <summary>未锁定目标时导弹的“目标点”：当前已知目标位置，否则装订的瞄准点。</summary>
        private static bool TryMissilePoint(Missile m, out Vector3 tp)
        {
            tp = Vector3.zero;
            try
            {
                Vector3 known = m._currentKnownTargetPosition;
                if (known.sqrMagnitude > 1f) { tp = known; return true; }
                tp = m.AimPointGeoPosition.ToUnity();
                return tp.sqrMagnitude > 1f;
            }
            catch { return false; }
        }

        private static float SeekerRangeU(Missile m)
        {
            try
            {
                var ap = m._ap;
                if (ap == null) return 0f;
                if (ap._seekerActiveRange > 0.1f) return ap._seekerActiveRange;
                if (ap._seekerPassiveRange > 0.1f) return ap._seekerPassiveRange;
                if (ap._launchRangesInUnity.y > 1f) return ap._launchRangesInUnity.y;
            }
            catch { }
            return 0f;
        }

        private static void DashedSeg(Vector2 a, Vector2 b, float dash, float gap, float thick, Color col)
        {
            Vector2 d = b - a;
            float len = d.magnitude;
            if (len < 0.01f) return;
            Vector2 dir = d / len;
            for (float t = 0f; t < len; t += dash + gap)
            {
                float e = Mathf.Min(t + dash, len);
                Seg(a + dir * t, a + dir * e, thick, col);
            }
        }

        private static Vector2 Map(float relDeg, float distU, float cx, float bottom, float halfW, float top)
        {
            float u = (relDeg - _viewCenter) / Mathf.Max(0.001f, _viewHalf);
            float v = Mathf.Clamp01((distU - _viewMin) / Mathf.Max(1f, _viewMax - _viewMin));
            return new Vector2(cx + Mathf.Clamp(u, -1.2f, 1.2f) * halfW, bottom - v * (bottom - top));
        }

        /// <summary>不做距离/角度夹取的映射（速度线端点用，保证方向是线性的）。</summary>
        private static Vector2 MapRaw(float relDeg, float distU, float cx, float bottom, float halfW, float top)
        {
            float u = (relDeg - _viewCenter) / Mathf.Max(0.001f, _viewHalf);
            float v = (distU - _viewMin) / Mathf.Max(1f, _viewMax - _viewMin);
            return new Vector2(cx + u * halfW, bottom - v * (bottom - top));
        }

        // ================= 右侧射程显示器 =================
        // 四个构造：最大射程（短横线）、最小射程（短横线）、目标距离（长横线，y 与 PPI 目标位置平齐）、
        // 不可逃逸区（匚型，下端与最小射程平齐）。距离轴与 PPI 一致：下近上远。
        private static ObjectBase _rsHost, _rsTgt;
        private static AmmunitionParameters _rsAp;
        private static float _rsLastT;
        private static float _rsMaxU = -1f, _rsMinU = -1f, _rsNezU = -1f;

        private static void DrawRangeScale(ObjectBase host, Rect r, float bottom, float top)
        {
            try
            {
                AmmunitionParameters ap = DirectFlightWeapons.CurrentSelAmmo();
                if (ap == null || ap._type != Ammunition.Type.Missile) return; // 只对导弹显示（射程包线/不可逃逸区）
                UpdateRangeScale(host, ap);
                float k = _k;
                float xR = r.xMax - 1f * k;             // 右端贴住面板右边线
                float shortLen = 10f * k;
                float longLen = 26f * k;
                float nezDepth = 14f * k;
                float Den = Mathf.Max(1f, _viewMax - _viewMin);

                float YOf(float u)
                {
                    float v = Mathf.Clamp01((u - _viewMin) / Den);
                    return bottom - v * (bottom - top);
                }

                // 最大射程（短横线）
                if (_rsMaxU > 0.01f)
                {
                    float y = YOf(_rsMaxU);
                    Seg(new Vector2(xR - shortLen, y), new Vector2(xR, y), 1.6f * k, ColGreen);
                }
                // 最小射程（短横线）
                if (_rsMinU >= 0f)
                {
                    float y = YOf(_rsMinU);
                    Seg(new Vector2(xR - shortLen, y), new Vector2(xR, y), 1.6f * k, ColGreen);
                }
                // 不可逃逸区（匚型：上横 + 左竖 + 下横；下横与最小射程平齐）
                if (_rsNezU > 0.01f && _rsMinU >= 0f && _rsNezU > _rsMinU + 0.01f)
                {
                    float yTop = YOf(_rsNezU);
                    float yBot = YOf(_rsMinU);
                    float xL = xR - nezDepth;
                    Seg(new Vector2(xL, yTop), new Vector2(xR, yTop), 1.4f * k, ColGreen);
                    Seg(new Vector2(xL, yTop), new Vector2(xL, yBot), 1.4f * k, ColGreen);
                    Seg(new Vector2(xL, yBot), new Vector2(xR, yBot), 1.4f * k, ColGreen);
                }
                // 目标距离（长横线；y 与目标在 PPI 上的位置一致）
                ObjectBase tgt = DirectFlightState.Locked;
                if (tgt != null && tgt.transform != null && !tgt.IsDestroyed)
                {
                    Vector3 d = tgt.transform.position - host.transform.position;
                    float flat = new Vector2(d.x, d.z).magnitude;
                    if (flat > 0.01f)
                    {
                        float y = YOf(flat);
                        Seg(new Vector2(xR - longLen, y), new Vector2(xR, y), 1.8f * k, ColYellow);
                    }
                }
            }
            catch { }
        }

        /// <summary>射程数据（动态最大射程/最小射程/不可逃逸区）1s 节流缓存；NoEscapeRangePrecise 是二分解算，别每帧算。</summary>
        private static void UpdateRangeScale(ObjectBase host, AmmunitionParameters ap)
        {
            float now = Time.unscaledTime;
            ObjectBase tgt = DirectFlightState.Locked;
            if (ReferenceEquals(host, _rsHost) && ReferenceEquals(ap, _rsAp) && ReferenceEquals(tgt, _rsTgt)
                && now - _rsLastT < 1f) return;
            _rsHost = host; _rsAp = ap; _rsTgt = tgt; _rsLastT = now;

            _rsMinU = Mathf.Max(0f, ap._launchRangesInUnity.x);
            _rsMaxU = -1f;
            try
            {
                if (tgt != null && tgt.transform != null && !tgt.IsDestroyed)
                    _rsMaxU = ap.MaxRangeRough(host, tgt.transform.position, tgt._velocityVecInUnity, ap.AssumeEvasiveTarget(tgt));
                else
                    _rsMaxU = ap.MaxRangeRough(host);
            }
            catch { _rsMaxU = -1f; }
            if (_rsMaxU <= 0.01f) _rsMaxU = ap._launchRangesInUnity.y;

            _rsNezU = -1f;
            try
            {
                if (tgt != null && tgt.transform != null && !tgt.IsDestroyed && tgt.IsAirUnit)
                {
                    float search = Mathf.Max(_rsMaxU, ap._launchRangesInUnity.y);
                    float n = ap.NoEscapeRangePrecise(host, tgt, search);
                    if (n > 0.01f) _rsNezU = n;
                }
            }
            catch { _rsNezU = -1f; }
        }

        private static float RcsOf(ObjectBase o)
        {
            try
            {
                if (o == null || o._sensorData == null) return 1f;
                float rcs = o._sensorData._maxRCS;
                if (rcs <= 0f) rcs = o._sensorData._minRCS;
                return rcs > 0f ? rcs : 1f;
            }
            catch { return 1f; }
        }

        private static string RangeStepLabel()
        {
            if (_rangeStep >= RangeStepsKm.Length - 1) return DirectFlightUI.Get("PpiRangeMax", "MAX");
            return RangeStepsKm[Mathf.Clamp(_rangeStep, 0, RangeStepsKm.Length - 1)].ToString("0");
        }

        private static string ModeName(ScanMode m)
        {
            if (m == ScanMode.SrcPd) return DirectFlightUI.Get("PpiModeSrcPd", "SRC PD");
            if (m == ScanMode.Tws) return DirectFlightUI.Get("PpiModeTws", "TWS");
            return DirectFlightUI.Get("PpiModeTwsSea", "TWS SEA");
        }

        private static Color DatalinkColor()
        {
            // DL 第三档（友军+数据链敌方）= 绿色；第二档（只友军）= 黄色；关 = 暗
            return DirectFlightHud.DatalinkMode >= 2 ? ColGreen
                 : DirectFlightHud.DatalinkMode == 1 ? ColYellow : ColDim;
        }

        // ================= 输入 =================

        private static void HandleInput(ObjectBase host)
        {
            var e = Event.current;
            if (e == null) return;
            Vector2 mp = e.mousePosition;

            bool radarOn = AnyRadarOn(host);
            _dlOnly = !radarOn && DirectFlightHud.DatalinkOn;

            // 雷达关机 + 数据链关：只允许 DL（开数据链）和 RADAR 两个按钮
            if (!radarOn && !_dlOnly)
            {
                if (e.type == EventType.MouseDown && e.button == 0)
                {
                    if (_btnData.Contains(mp))
                    {
                        DirectFlightHud.ToggleDatalink();
                        _nextRefresh = 0f;
                        Layout(host); // 开关 DL 会改变下沿按钮数量/位置，立即重排避免一帧错位
                        e.Use();
                    }
                    else if (_btnRadar.Contains(mp))
                    {
                        ToggleRadars(host);
                        _nextRefresh = 0f;
                        _tracks.Clear();
                        Layout(host);
                        e.Use();
                    }
                }
                return;
            }

            if (e.type == EventType.ScrollWheel && _rect.Contains(mp))
            {
                // IMGUI：滚轮向下 delta.y > 0；以鼠标指处为中心放大/缩小
                if (e.delta.y < 0f) ZoomAt(mp, true);
                else if (e.delta.y > 0f) ZoomAt(mp, false);
                e.Use();
                return;
            }

            if (e.type != EventType.MouseDown || e.button != 0) return;

            if (_btnMode.Contains(mp))
            {
                Mode = (ScanMode)(((int)Mode + 1) % 3);
                _nextRefresh = 0f;
                _tracks.Clear();
                _viewMode = (ScanMode)(-1);   // 换模式：视图恢复全扇区/全距离
                DirectFlightDebug.Info("DirectFlight: PPI 扫描模式 = " + ModeName(Mode));
                e.Use();
                return;
            }
            if (_btnRange.Contains(mp))
            {
                _rangeStep = (_rangeStep + 1) % RangeStepsKm.Length;
                _viewMode = (ScanMode)(-1);   // 强制按新档位重置视图（仅显示变换，不清航迹/运动线）
                _nextRefresh = 0f;
                float stepKm = RangeStepsKm[_rangeStep];
                DirectFlightDebug.Info("DirectFlight: PPI 显示距离 = " +
                    (stepKm > 0.5f ? stepKm.ToString("0") + " km" : "雷达最大"));
                e.Use();
                return;
            }
            if (_btnFriend.Contains(mp))
            {
                ShowFriendlies = !ShowFriendlies;
                _nextRefresh = 0f;
                DirectFlightDebug.Info("DirectFlight: PPI 友军显示 = " + (ShowFriendlies ? "开" : "关"));
                e.Use();
                return;
            }
            if (_btnData.Contains(mp))
            {
                // DL 按钮：关 ⇄ 友军+数据链敌方（与 O 键三档共用状态）
                DirectFlightHud.ToggleDatalink();
                _nextRefresh = 0f;
                Layout(host); // 立即重排按钮（雷达关机时会切换 2/4 键布局）
                e.Use();
                return;
            }
            if (_btnRadar.Contains(mp))
            {
                ToggleRadars(host);
                _nextRefresh = 0f;
                // DL 开着时开关雷达不清航迹/运动线（Layout 会把开雷达转成 TWS 并保留显示距离）
                if (!DirectFlightHud.DatalinkOn) _tracks.Clear();
                Layout(host);
                e.Use();
                return;
            }

            if (e.clickCount < 2 || !_rect.Contains(mp)) return;
            ObjectBase best = null;
            float bestD = float.MaxValue;
            for (int i = 0; i < _traces.Count; i++)
            {
                var t = _traces[i];
                if (t.Obj == null || t.Obj.IsDestroyed) continue;
                float d = Vector2.Distance(mp, t.Pos);
                if (d <= Mathf.Max(14f, t.Radius) && d < bestD) { bestD = d; best = t.Obj; }
            }
            if (best != null)
            {
                DirectFlightState.Locked = best;
                DirectFlightFocus.ClearPoint(); // 创建飞机锁定 → 删除 Focus（2026-12-06 用户）
                DirectFlightDebug.Info("DirectFlight: PPI 双击锁定 -> " + Name(best));
                e.Use();
            }
        }

        private static string Name(ObjectBase o)
        {
            try { return o != null ? o.DisplayNameShort : "?"; }
            catch { return "?"; }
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

        private static void Fill(Rect r, Color c)
        {
            Color prev = GUI.color;
            GUI.color = c;
            GUI.DrawTexture(r, Px(), ScaleMode.StretchToFill);
            GUI.color = prev;
        }

        private static void Seg(Vector2 a, Vector2 b, float thick, Color c)
        {
            Vector2 d = b - a;
            float len = d.magnitude;
            if (len < 0.01f) return;
            Color prev = GUI.color;
            GUI.color = c;
            Vector2 mid = (a + b) * 0.5f;
            float ang = Mathf.Atan2(d.y, d.x) * Mathf.Rad2Deg;
            Matrix4x4 old = GUI.matrix;
            GUIUtility.RotateAroundPivot(ang, mid);
            GUI.DrawTexture(new Rect(mid.x - len * 0.5f, mid.y - thick * 0.5f, len, thick), LineTex(), ScaleMode.StretchToFill);
            GUI.matrix = old;
            GUI.color = prev;
        }

        private static void CircleOutline(Vector2 c, float r, int segs, float thick, Color col)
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

        private static void Diamond(Vector2 c, float size, float thick, Color col)
        {
            float h = Mathf.Max(2f, size * 0.5f);
            Vector2 n = new Vector2(c.x, c.y - h), e = new Vector2(c.x + h, c.y);
            Vector2 s = new Vector2(c.x, c.y + h), w = new Vector2(c.x - h, c.y);
            Seg(n, e, thick, col); Seg(e, s, thick, col);
            Seg(s, w, thick, col); Seg(w, n, thick, col);
        }

        private static void Outline(Rect r, float thick, Color c)
        {
            Seg(new Vector2(r.x, r.y), new Vector2(r.xMax, r.y), thick, c);
            Seg(new Vector2(r.xMax, r.y), new Vector2(r.xMax, r.yMax), thick, c);
            Seg(new Vector2(r.xMax, r.yMax), new Vector2(r.x, r.yMax), thick, c);
            Seg(new Vector2(r.x, r.yMax), new Vector2(r.x, r.y), thick, c);
        }

        private static void Dot(Vector2 c, float rad, Color col)
        {
            const int n = 8;
            Vector2 prev = c + new Vector2(rad, 0f);
            for (int i = 1; i <= n; i++)
            {
                float a = Mathf.PI * 2f * i / n;
                Vector2 p = c + new Vector2(Mathf.Cos(a) * rad, Mathf.Sin(a) * rad);
                Seg(prev, p, 1.6f, col);
                prev = p;
            }
        }

        private static void DrawButton(Rect r, string label, bool active, Color col)
        {
            Fill(r, new Color(0.03f, 0.06f, 0.06f, active ? 0.9f : 0.65f));
            Outline(r, active ? 2f : 1f, col);
            Text(r, label, col, Mathf.Clamp(Mathf.RoundToInt(r.height * 0.32f), 7, 13), TextAnchor.MiddleCenter);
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
