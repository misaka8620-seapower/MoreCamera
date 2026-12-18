using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// 驾驶 HUD：被探测目标符号 + 目标锁定（2026-09-05，txt#2，自实现不依赖 3PAC）。
    /// 显示条件：目标被本机**任意传感器**（雷达/视觉/红外等 SensorSystem._detectedObjects）探测到。
    /// 符号（敌我颜色 + 空/水面形状，用户拍板）：
    ///   敌方：空中 = 黄空心菱形(四角方框)；水面 = 黄叉。
    ///   友/中立：空中 = 绿空心圆；水面 = 绿叉。
    /// 锁定：循环键仅循环锁定敌方"探测源"目标——有雷达类传感器时只切雷达源；无雷达时在已画黄菱形的目视/光电/红外等视觉接触里切（2026-09-08 用户）；
    /// 头瞄可锁视线锥内任意单位（含友/中立）。
    /// 锁定目标叠绿框包 X。
    /// </summary>
    internal static class DirectFlightHud
    {
        // ---- 颜色（黄=敌/警示，绿=友/中立，锁定绿框） ----
        private static readonly Color ColYellow = new Color(1f, 0.85f, 0.2f, 0.95f);
        private static readonly Color ColGreen = new Color(0.3f, 1f, 0.4f, 0.95f);
        private static readonly Color ColRed = new Color(1f, 0.28f, 0.22f, 0.95f); // 敌方导弹警示红

        // 2026-09-07 用户：第三人称 HUD 白字字体（20→30 = 放大 1.5 倍）；换弹提示 "Change to <弹药>" 同字号
        private const int TpHudFont = 30;

        private static Texture2D _pixel;
        private static GUIStyle _ccipTtiStyle; // CCIP 预计落弹时间标签样式（第一象限）
        // ---- 数据链（O 开关，2026-09-08 用户）：显示友方/中立发现的目标 ----
        internal static int DatalinkMode; // 数据链档位（O 循环）：0=关 1=只额外显示友军 2=友军+数据链敌方（2026-09-09 用户）
        internal static bool DatalinkOn { get { return DatalinkMode > 0; } }
        private static readonly List<ObjectBase> _dlContacts = new List<ObjectBase>();   // 敌（黄标）
        private static readonly List<ObjectBase> _dlFriendly = new List<ObjectBase>();  // 友/中立（绿标，2026-09-08 用户）
        private static float _dlT = float.NegativeInfinity;
        // ---- 游标选择（LockMode=2，2026-09-08 用户）：小键盘 5上/2下/1左/3右，靠近图标吸附为绿框，移动即脱离 ----
        private const float CursorSpeedPx = 595f; // 850×0.7（2026-09-08 用户：速度 0.7x）
        private const float CursorAdoptPx = 22f;
        private const float CursorBarHalf = 24f;
        private const float CursorBarGap = 20f; // 半间隔 > 绿框 half(18)
        private static Vector2 _curPos;
        private static bool _curInit;
        private static ObjectBase _curSnap;
        private static bool _curSnapped;
        private static float _curCd = -1f; // 脱离吸附后 0.5s 冷却（防立刻复锁原单位）
        private static FieldInfo _obpField;
        private static FieldInfo _sensorField;
        private static FieldInfo _detectedField;

        // ---- 矢量标(FPM)：速度方向平滑 + 离地高度反射 ----
        private static Vector3 _smVel;
        private static Vector3 _lastPos;
        private static float _lastT = -1f;
        private static bool _aglTried;
        private static PropertyInfo _aglProp;
        private static float _ballDiagT = -100f; // 弹道解算圈诊断节流
        private static bool _ringSmOk;
        private static Vector2 _ringSm; // 解算环位置指数平滑（防抖）

        // 换弹提示（2026-09-07 用户：切任意弹后短暂显示 "Change to <弹药>"，字号同第三人称 HUD；不限 IR）
        private static string _ammoChangeId;   // 上次选弹身份（CurrentLabel 含序号，任何切换都变）
        private static string _ammoChangeName; // 上次切换后弹药名（用于显示）
        private static float _ammoChangeT = -99f;

        private static Texture2D Pixel()
        {
            if (_pixel == null)
            {
                _pixel = new Texture2D(1, 1, TextureFormat.RGBA32, false);
                _pixel.SetPixel(0, 0, Color.white);
                _pixel.Apply();
            }
            return _pixel;
        }

        private static Texture2D _lineTex;

        /// <summary>线段用软边纹理（上下沿 alpha 渐变 + Bilinear），减轻 1px 贴图拉伸的锯齿。</summary>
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

        /// <summary>画全部雷达接触 + 锁定框（OnGUI 调用）。</summary>
        internal static void DrawTargets()
        {
            try
            {
                if (!DirectFlightState.IsActive) return;
                var host = DirectFlightState.Piloted;
                if (host == null || host.transform == null) return;

                // 锁定框：无论是否在雷达接触里都用世界坐标画（绿框包X）。
                // 2026-09-07 用户：使用对地弹药(炸弹/激光制导)锁定目标 → 专用锁定框=大一圈白框 + 中心不连白十字
                var lockT = DirectFlightState.Locked;
                if (lockT != null && lockT.transform != null)
                {
                    // 绿框目标：屏内用真实投影（保持不动）；真正出界/贴边/相机后方才钳到屏幕边缘指示方向
                    // （2026-09-08 用户修正：之前屏内也钳边导致还没出屏就跟着乱动）
                    Vector2? lsp = Project(lockT);
                    Camera cm0 = MainCam();
                    const float edgeM = 26f;
                    bool needsEdge = !lsp.HasValue;
                    if (!needsEdge && cm0 != null)
                    {
                        Vector2 pv = lsp.Value;
                        needsEdge = pv.x < edgeM || pv.x > Screen.width - edgeM
                                    || pv.y < edgeM || pv.y > Screen.height - edgeM;
                    }
                    if (needsEdge && cm0 != null)
                    {
                        Vector2 ep;
                        if (ClampToScreenEdge(lockT.transform.position, cm0, edgeM, out ep)) lsp = ep;
                    }
                    // 通用锁定框始终画（绿框包X）；对地/对海制导弹 已启用+锁定非空中目标 时，像非IR双红圈那样**叠套**白框挖空十字
                    DrawLockMark(lsp);
                    // 对地锁定：0.5s 锁定延迟期间白框闪烁提示（2026-09-08 用户），锁上后常亮；白框只第三人称
                    if (DirectFlightWeapons.IsCurrentAntiSurfaceGuided()
                        && !DirectFlightHud.IsAir(lockT)
                        && !DirectFlightMoreCamera.IsFirstPerson()
                        && (DirectFlightWeapons.IsSurfGuidedLocked()
                            || (DirectFlightWeapons.IsSurfGuidedLocking()
                                && ((int)(Time.unscaledTime * 5f) & 1) == 0)))
                        DrawGroundDesignatorMark(lsp);
                    // CCRP：目标方向绿柱（垂直海平面；顶端取很大的值贯穿整个屏幕，固定不动，2026-09-08 用户）
                    if (DirectFlightWeapons.CcrpActive && !DirectFlightHud.IsAir(lockT))
                    {
                        Camera cm = MainCam();
                        if (cm != null)
                        {
                            Vector3 a = lockT.transform.position;
                            Vector3 b = new Vector3(a.x, host.transform.position.y, a.z);
                            Vector3 sa = cm.WorldToScreenPoint(a);
                            Vector3 sb = cm.WorldToScreenPoint(b);
                            if (sa.z > 0f && sb.z > 0f)
                            {
                                Vector2 pa = new Vector2(sa.x, Screen.height - sa.y);
                                Vector2 pb = new Vector2(sb.x, Screen.height - sb.y);
                                // ---- 绿柱（贯穿屏幕参考，固定不随大圆/漏斗动；2026-09-08 用户）----
                                // 顶端取一个很大的值把绿柱贯穿到屏顶之外：柱从目标(pa)沿垂直海平面直通屏顶，
                                // 不再把顶收到大圆/漏斗处（此前漏斗时 Seg(pa,big) 使柱顶随大圆伸缩）。
                                Vector2 dP = pb - pa;
                                Vector2 upEnd = pb; // 兜底：柱投影近水平(<0.5px)时顶端退化为本机高线
                                if (Mathf.Abs(dP.y) > 0.5f)
                                {
                                    float ty = Mathf.Min(pa.y, pb.y) - 1.5f * Screen.height; // 高出屏顶 1.5 屏
                                    upEnd = pa + dP * ((ty - pa.y) / dP.y); // 沿柱方向外延到屏顶外
                                }

                                // ---- 大圆（漏斗大圈，永远在绿柱上）----
                                // ★ 鼠标模式：用**世界水平投影**定大圆在柱上的高度（2026-09-08 用户）：把 aim 视作本机出发的射线，
                                //   取"aim 水平分量指向目标柱的水平距离(distH)处，射线到达的高度"作为柱上锚点：
                                //     P=(tx, host.y + (AimDir.y/|AimDir_h|)·distH, tz)，再投影回屏幕 → 大圆在绿柱上；
                                //   纯世界几何不受第三人称镜头 1.5° 下俯影响。aim 正对目标时 P 落目标、白圈压大圆 → 重合。
                                // ★ 键盘/第一人称：大圆=屏心沿贯穿绿柱的投影（兜底）。
                                float ttr = DirectFlightWeapons.CcrpTTs;
                                bool funnel = ttr >= 0f && ttr <= 15f;
                                Vector2 big;
                                if (!DirectFlightMoreCamera.IsFirstPerson() && DirectFlightState.MouseFlightActive)
                                {
                                    Vector3 ad = DirectFlightState.AimDir.normalized;
                                    Vector2 ah = new Vector2(ad.x, ad.z);
                                    float hMag = ah.magnitude;
                                    Vector3 hpv = host.transform.position;
                                    float distH = new Vector2(a.x - hpv.x, a.z - hpv.z).magnitude;
                                    float bigY = hpv.y;
                                    if (hMag > 0.01f && distH > 0.01f)
                                        bigY = hpv.y + (ad.y / hMag) * distH; // aim 射线在目标水平距离处的高度
                                    bigY = Mathf.Clamp(bigY, a.y, Mathf.Max(a.y, hpv.y)); // 限制在绿柱段内
                                    Vector3 onCol = new Vector3(a.x, bigY, a.z);
                                    Vector2? colScr = ProjectPoint(cm, onCol);
                                    big = colScr.HasValue
                                        ? colScr.Value
                                        : new Vector2(-10f * Screen.width, -10f * Screen.height); // 出屏/柱在相机后：很大的值滚出
                                }
                                else
                                {
                                    Vector2 cc = new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);
                                    Vector2 ab = upEnd - pa; // 沿贯穿绿柱投影屏心
                                    big = upEnd;
                                    if (ab.sqrMagnitude > 1f)
                                    {
                                        float tt = Mathf.Clamp01(Vector2.Dot(cc - pa, ab) / ab.sqrMagnitude);
                                        big = pa + ab * tt;
                                    }
                                }
                                // 绿柱恒贯穿（pa→屏顶外 upEnd）；大圆常显，小圆(下方 230px 爬升)仅 ≤15s（2026-09-08 用户）
                                Seg(pa, upEnd, 2.5f, ColGreen);
                                DrawCcrpRing(big, 5f, ColGreen, 1.4f);           // 大圆：CCRP 激活即常显
                                if (funnel)
                                {
                                    float off = Mathf.Clamp01(ttr / 15f) * 230f; // 15s 时小圆在下方 230px
                                    Vector2 small = new Vector2(big.x, big.y + off);
                                    DrawCcrpRing(small, 3.5f, ColGreen, 1.4f);   // 小圆：仅 ≤15s
                                }
                            }
                        }
                    }
                }

                // 选中反辐射武器：只显示"导引头范围内 + 敌方雷达开机"的辐射源（2026-09-09 用户）
                // 否则：被传感器探测到的目标符号（cfg RadarOnlyTargetIcons=true 时仅"雷达类传感器"源——目视/红外等不画，头瞄/锁定不受影响）
                bool armMode = DirectFlightWeapons.IsCurrentArmMissile();
                var contacts = armMode
                    ? DirectFlightWeapons.ArmRadarTargets(host)
                    : GetSensorContacts(host, DirectFlightConfig.Loaded.RadarOnlyTargetIcons);
                if (contacts == null) return;
                foreach (ObjectBase t in contacts)
                {
                    if (t == null || t.transform == null) continue;
                    if (ReferenceEquals(t, host)) continue;
                    bool enemy = IsHostileTo(host, t);
                    bool missile = IsMissile(t);
                    bool air = IsAir(t);
                    Vector3? sp = Project(t);
                    if (sp == null) continue;
                    DrawContact(sp.Value, enemy, air, missile);
                }

                // 数据链：O 开启时显示友方/中立传感器发现的目标（距本机 ≤250nm，2026-09-08 用户）
                DrawDatalinkContacts(host);

                // 反辐射武器 + 数据链开：额外标记敌方 SAM 阵地 / 雷达平台（即使雷达没开机，2026-09-09 用户）
                if (armMode && DatalinkOn)
                {
                    foreach (ObjectBase t in _dlContacts)
                    {
                        if (t == null || t.transform == null) continue;
                        if (!DirectFlightWeapons.IsSamOrRadarSite(t)) continue;
                        Vector2? sp = Project(t);
                        if (sp == null) continue;
                        RectOutline(new Rect(sp.Value.x - 22f, sp.Value.y - 22f, 44f, 44f), 2.2f, ColYellow);
                    }
                }

                // 游标选择标记（LockMode=2）：两条绿色竖线
                DrawCursorMarker();

                // 皇牌空战：偏右下角显示 DMG 百分比（损伤=(1-HP/8)；2026-09-08 用户）
                if (DirectFlightConfig.Loaded.AceMode)
                {
                    int maxHp = 8;
                    float dmgPct = Mathf.Clamp01(1f - DirectFlightState.PilotHp / (float)maxHp) * 100f;
                    GUIStyle dmg = new GUIStyle(GUI.skin.label)
                    {
                        fontSize = 26,
                        fontStyle = FontStyle.Bold,
                        alignment = TextAnchor.LowerRight
                    };
                    dmg.normal.textColor = Color.yellow;
                    LabelOutlined(new Rect(Screen.width - 210f, Screen.height - 60f, 190f, 44f),
                        "DMG " + Mathf.RoundToInt(dmgPct) + "%", dmg, Color.black, 2);

                    // 来袭导弹（红，闪烁 ~6Hz）——中偏上部（2026-09-08 用户：Missile 要闪）
                    try
                    {
                        var threat = host.ThreateningMissile;
                        if (threat != null && !threat.IsDestroyed && ((int)(Time.unscaledTime * 6f) & 1) == 0)
                        {
                            GUIStyle ms = new GUIStyle(GUI.skin.label)
                            {
                                fontSize = 30, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter
                            };
                            ms.normal.textColor = Color.red;
                            GUI.Label(new Rect(0f, Screen.height * 0.19f, Screen.width, 40f), "MISSILE", ms);
                        }
                    }
                    catch { }
                    // 击毁（绿 Destroyed，2s 内）
                    if (DirectFlightWeapons.AceKillCueActive)
                    {
                        GUIStyle dk = new GUIStyle(GUI.skin.label)
                        {
                            fontSize = 32, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter
                        };
                        dk.normal.textColor = new Color(0.3f, 1f, 0.4f, 1f);
                        GUI.Label(new Rect(0f, Screen.height * 0.24f, Screen.width, 46f), "DESTROYED", dk);
                    }
                }
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: HUD 目标绘制异常: " + e);
            }
        }

        /// <summary>PPI 的 DL 按钮：关 ⇄ 敌友全部显示（2026-12-05 用户：按钮只保留两档）。</summary>
        internal static void ToggleDatalink()
        {
            if (!DirectFlightState.IsActive) return;
            SetDatalinkMode(DatalinkMode >= 2 ? 0 : 2);
        }

        /// <summary>重新进入驾驶时把数据链复位到关（2026-12-05 用户）。</summary>
        internal static void ResetDatalink()
        {
            SetDatalinkMode(0);
        }

        /// <summary>O 键：保持原来的三档循环（关 → 只友军 → 敌友全部 → 关），与 DL 按钮共用同一挡位。</summary>
        internal static void CycleDatalink()
        {
            if (!DirectFlightState.IsActive) return;
            SetDatalinkMode((DatalinkMode + 1) % 3);
        }

        private static void SetDatalinkMode(int mode)
        {
            DatalinkMode = mode;
            _dlT = float.NegativeInfinity; // 强制下次采集
            if (_dlContacts.Count > 0) _dlContacts.Clear();
            if (_dlFriendly.Count > 0) _dlFriendly.Clear();
            DirectFlightDebug.Info("DirectFlight: 数据链 " + DatalinkModeName());
        }

        private static string DatalinkModeName()
        {
            switch (DatalinkMode)
            {
                case 1: return "1/2 只额外显示友军（≤250nm 绿标）";
                case 2: return "2/2 友军 + 数据链敌方目标（≤250nm）";
                default: return "关";
            }
        }

        /// <summary>数据链敌方目标（DL 2 档；雷达 PPI 共用，2026-12-05 用户）。</summary>
        internal static List<ObjectBase> DatalinkHostiles()
        {
            try { var h = DirectFlightState.Piloted; if (h != null) RefreshDatalink(h); } catch { }
            return _dlContacts;
        }

        /// <summary>数据链友军/中立目标（DL ≥1 档；雷达 PPI 共用）。</summary>
        internal static List<ObjectBase> DatalinkFriendlies()
        {
            try { var h = DirectFlightState.Piloted; if (h != null) RefreshDatalink(h); } catch { }
            return _dlFriendly;
        }

        /// <summary>每 ≤2s 采集一次：AI+非AI 全部友/中立单位的传感器接触中的敌对方单位（≤250nm）作屏幕标记。
        /// （PlottingTable 路线实测不显示→改直扫传感器，含 NonAI 友军，2026-09-08 用户）</summary>
        private static void RefreshDatalink(ObjectBase host)
        {
            float now = Time.unscaledTime;
            if (now - _dlT < 2f) return;
            _dlT = now;
            _dlContacts.Clear();
            _dlFriendly.Clear();
            if (host == null || host.transform == null) return;
            float maxSq = DirectFlightGeo.NmToUnity(250f);
            maxSq *= maxSq;
            Vector3 hp = host.transform.position;
            var om = Singleton<ObjectsManager>.Instance;
            // 友军可能不在 AI 列表（自有/玩家侧在 NonAI）→ 两表合并当探测源
            var all = new List<ObjectBase>();
            if (om != null)
            {
                if (om.ListOfAllAIUnits != null) all.AddRange(om.ListOfAllAIUnits);
                if (om.ListOfAllNonAIUnits != null) all.AddRange(om.ListOfAllNonAIUnits);
            }
            foreach (ObjectBase o in all)
            {
                if (o == null || o.transform == null) continue;
                if (ReferenceEquals(o, host)) continue; // 本机自己上面那段已画过
                if (o.IsDestroyed) continue;
                if (IsHostileTo(host, o)) continue;      // 源只用友/中立
                // 友/中立单位本身也作绿标（≤250nm：空中=绿圆、水面=绿叉；2026-09-08 用户）
                if ((o.transform.position - hp).sqrMagnitude <= maxSq && !_dlFriendly.Contains(o))
                    _dlFriendly.Add(o);
                if (DatalinkMode < 2) continue; // 只友军档：不扫数据链敌方（2026-09-09 用户）
                var det = GetSensorContacts(o, false);  // 任意传感器（雷达/目视/光电）
                if (det == null) continue;
                foreach (ObjectBase t in det)
                {
                    if (t == null || t.transform == null) continue;
                    if (ReferenceEquals(t, host) || ReferenceEquals(t, o)) continue;
                    if (t.IsDestroyed) continue;
                    if (!IsHostileTo(host, t)) continue; // 只画敌方
                    if (IsMissile(t)) continue;          // 只画单位
                    if ((t.transform.position - hp).sqrMagnitude > maxSq) continue; // ≤250nm
                    if (!_dlContacts.Contains(t)) _dlContacts.Add(t);
                }
            }
        }

        /// <summary>画数据链目标（O 开；读原版 PlottingTable 共享数据）。</summary>
        private static void DrawDatalinkContacts(ObjectBase host)
        {
            try
            {
                if (!DatalinkOn) return;
                if (host == null || host.transform == null) return;
                RefreshDatalink(host);
                // 友/中立（绿标：空中=绿圆，水面=绿叉；2026-09-08 用户）
                foreach (ObjectBase t in _dlFriendly)
                {
                    if (t == null || t.transform == null) continue;
                    Vector3? sp = Project(t);
                    if (sp == null) continue;
                    DrawContact(sp.Value, false, IsAir(t), false);
                }
                // 敌方发现目标（黄标）
                foreach (ObjectBase t in _dlContacts)
                {
                    if (t == null || t.transform == null) continue;
                    Vector3? sp = Project(t);
                    if (sp == null) continue;
                    DrawContact(sp.Value, true, IsAir(t), false);
                }
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 数据链绘制异常: " + e);
            }
        }

        /// <summary>游标吸附候选扫描：任一显示的目标(敌我友单位，排除在途导弹)按屏幕投影就近更新 best。</summary>
        private static void CursorAdoptScan(List<ObjectBase> list, ref float bestSq, ref ObjectBase best)
        {
            if (list == null) return;
            foreach (ObjectBase t in list)
            {
                if (t == null || t.transform == null) continue;
                if (t.IsDestroyed) continue;
                if (IsMissile(t)) continue; // 导弹是警示，不作为锁定目标
                Vector3? p = Project(t);
                if (!p.HasValue) continue;
                Vector2 pv = new Vector2(p.Value.x, p.Value.y);
                float d = (pv - _curPos).sqrMagnitude;
                if (d < bestSq) { bestSq = d; best = t; }
            }
        }

        // ---- 战术地图自动以本机居中（2026-09-08 用户：仅中心跟随本机，保留视口大小/缩放） ----
        private static SeaPower.LiveMap.MapScene _mapScene;
        private static float _mapSceneFindT = -99f;

        internal static void AutoCenterTacticalMap()
        {
            try
            {
                if (!DirectFlightState.IsActive) return;
                var host = DirectFlightState.Piloted;
                if (host == null || host.transform == null) return;
                float now = Time.unscaledTime;
                var ms = _mapScene;
                if (ms == null || now - _mapSceneFindT > 0.5f)
                {
                    _mapSceneFindT = now;
                    ms = UnityEngine.Object.FindObjectOfType<SeaPower.LiveMap.MapScene>(true);
                    _mapScene = ms;
                }
                if (ms == null) return;
                if (ms.gameObject == null || !ms.gameObject.activeInHierarchy) return; // 地图未打开
                var mc = ms.Camera;
                if (mc == null) return;
                var bb = ms.Viewport;
                if (bb == null) return;
                if (bb.Width <= 0.0001 || bb.Height <= 0.0001) return;
                var geo = new SeaPower.GeoPosition(host.transform.position); // 世界→经纬（GeoPosition(Vector3)）
                // 0.8.7：ChangeBounds 新增第 5 个参数 cameraSize（写入 camera.orthographicSize）。
                // 跟随本机时保持当前地图缩放比例，不要每帧强行改视距。
                float cameraSize = mc.RenderCamera != null ? mc.RenderCamera.orthographicSize : 1f;
                if (cameraSize <= 0.0001f) cameraSize = 1f;
                mc.ChangeBounds(geo, bb.Height, bb.Width, ms.ZoomLevel, cameraSize);
            }
            catch { /* 地图未开/场景缺失时静默（不干扰驾驶） */ }
        }

        /// <summary>游标选择每帧（Driver 调用；仅 LockMode=2）。小键盘 5上/2下/1左/3右 移动，
        /// 靠近屏幕单位图标即吸附设绿框；移动即脱离并清绿框（2026-09-08 用户）。</summary>
        internal static void TickCursor()
        {
            try
            {
                if (!DirectFlightState.IsActive || DirectFlightState.LockMode != 2)
                {
                    if (_curSnap != null && ReferenceEquals(DirectFlightState.Locked, _curSnap))
                        DirectFlightState.Locked = null;
                    _curInit = false; _curSnap = null; _curSnapped = false;
                    return;
                }
                ObjectBase host = DirectFlightState.Piloted;
                if (host == null || host.transform == null) return;
                Camera cm = MainCam();
                if (cm == null) return;
                if (!_curInit)
                {
                    _curInit = true;
                    _curCd = -1f;
                    Vector2 start = new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);
                    ObjectBase ex = DirectFlightState.Locked; // 默认落在当前绿框目标上；无锁才屏中
                    if (ex != null && ex.transform != null && !ex.IsDestroyed)
                    {
                        Vector3? p = Project(ex);
                        if (p.HasValue)
                        {
                            start = new Vector2(p.Value.x, p.Value.y);
                            _curSnap = ex; _curSnapped = true;
                        }
                    }
                    _curPos = start;
                    if (!_curSnapped) { _curSnap = null; }
                }
                float dt = Time.unscaledDeltaTime;
                float sp = CursorSpeedPx * dt;
                float dx = 0f, dy = 0f;
                if (Input.GetKey(KeyCode.Keypad1)) dx -= sp;
                if (Input.GetKey(KeyCode.Keypad3)) dx += sp;
                if (Input.GetKey(KeyCode.Keypad5)) dy -= sp; // 上（屏坐标 y 减小）
                if (Input.GetKey(KeyCode.Keypad2)) dy += sp; // 下
                if (dx != 0f || dy != 0f)
                {
                    if (_curSnapped)
                    {
                        _curSnapped = false; _curSnap = null;
                        if (DirectFlightState.Locked != null) DirectFlightState.Locked = null; // 移动即脱离吸附并清绿框
                        _curCd = Time.unscaledTime + 0.5f; // 0.5s 冷却：防立刻复锁原单位（2026-09-08 用户）
                    }
                    _curPos = new Vector2(Mathf.Clamp(_curPos.x + dx, 0f, Screen.width),
                                          Mathf.Clamp(_curPos.y + dy, 0f, Screen.height));
                }
                if (!_curSnapped && Time.unscaledTime >= _curCd) // cd 内不吸附（防复锁原单位）
                {
                    float bestSq = CursorAdoptPx * CursorAdoptPx;
                    ObjectBase best = null;
                    // 候选=屏幕上显示的单位图标：本机接触（敌我友都显示）+ 数据链目标（O 开时）
                    var contacts = GetSensorContacts(host, DirectFlightConfig.Loaded.RadarOnlyTargetIcons);
                    CursorAdoptScan(contacts, ref bestSq, ref best);
                    if (DatalinkOn)
                    {
                        CursorAdoptScan(_dlFriendly, ref bestSq, ref best); // 友/中立绿标也可锁
                        CursorAdoptScan(_dlContacts, ref bestSq, ref best);
                    }
                    if (best != null)
                    {
                        _curSnap = best; _curSnapped = true;
                        DirectFlightState.Locked = best;
                        DirectFlightFocus.ClearPoint(); // 创建飞机锁定 → 删除 Focus（2026-12-06 用户）
                        string n; try { n = best.DisplayNameShort; } catch { n = "?"; }
                        DirectFlightDebug.Info("DirectFlight: 游标吸附 -> " + n);
                    }
                }
                else
                {
                    if (_curSnap == null || _curSnap.IsDestroyed || _curSnap.transform == null)
                    {
                        _curSnapped = false; _curSnap = null;
                        if (DirectFlightState.Locked != null) DirectFlightState.Locked = null;
                    }
                }
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 游标选择异常: " + e); }
        }

        /// <summary>画游标：两条绿色竖线（间隔大于绿框），吸附时贴目标图标位置（2026-09-08 用户）。</summary>
        private static void DrawCursorMarker()
        {
            try
            {
                if (!DirectFlightState.IsActive || DirectFlightState.LockMode != 2) return;
                if (MainCam() == null) return;
                Vector2 c = _curPos;
                if (_curSnapped && _curSnap != null && _curSnap.transform != null)
                {
                    Vector3? p = Project(_curSnap);
                    if (p.HasValue) c = new Vector2(p.Value.x, p.Value.y);
                }
                Color col = new Color(0.35f, 1f, 0.55f, 0.95f);
                float x0 = c.x - CursorBarGap;
                float x1 = c.x + CursorBarGap;
                Seg(new Vector2(x0, c.y - CursorBarHalf), new Vector2(x0, c.y + CursorBarHalf), 2.5f, col);
                Seg(new Vector2(x1, c.y - CursorBarHalf), new Vector2(x1, c.y + CursorBarHalf), 2.5f, col);
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 游标绘制异常: " + e); }
        }

        /// <summary>空心圆（CCRP 漏斗大小圈用，2026-09-08 用户）。</summary>
        private static void DrawCcrpRing(Vector2 c, float r, Color col, float w = 2f)
        {
            const int n = 22;
            for (int i = 0; i < n; i++)
            {
                float a0 = i * Mathf.PI * 2f / n;
                float a1 = (i + 1) * Mathf.PI * 2f / n;
                Seg(c + new Vector2(Mathf.Cos(a0), Mathf.Sin(a0)) * r,
                    c + new Vector2(Mathf.Cos(a1), Mathf.Sin(a1)) * r, w, col);
            }
        }

        /// <summary>
        /// 弹道结算圆（txt#5，2026-09-06+）：仅直瞄武器(机炮/CIWS)+第一人称时画，机头/HUD 锚定。
        /// 有锁定且目标在机头前方 180° 内 → 画瞄准角指示环（以 AIM 为前轴投影目标视线，机头对准解算提前点=环绿）；
        /// 无锁定 / 目标在机头后方 → 环固定在机头正前方（当准星参考）。
        /// </summary>
        internal static void DrawBallisticRing()
        {
            try
            {
                if (!DirectFlightState.IsActive) return;
                ObjectBase host = DirectFlightState.Piloted;
                if (host == null || host.transform == null) return;
                // 机炮/CIWS：CIWS 改为副武器后不参与选择，只要本机装有机炮就继续显示结算圆/瞄准辅助
                if (!DirectFlightWeapons.HasDirectFireWeapon()) return;
                Camera cm = MainCam();
                if (cm == null) return;

                // 机头(HUD)锚点：机头方向屏幕投影（2026-09-07 用户：相对机头十字，同 DrawMouseAimMark 取 200m）
                Vector3 nwp = host.transform.position + host.transform.forward * (200f / 67.2f);
                Vector3 nsp = cm.WorldToScreenPoint(nwp);
                if (nsp.z <= 0f) return;
                Vector2 baseP = new Vector2(nsp.x, Screen.height - nsp.y);
                if (baseP.x < 0f || baseP.x > Screen.width || baseP.y < 0f || baseP.y > Screen.height) return;

                float halfFov = Mathf.Max(0.01f, cm.fieldOfView * 0.5f * Mathf.Deg2Rad);
                float fovPx = (Screen.height * 0.5f) / Mathf.Tan(halfFov);
                // 2026-12-10 用户：飞机解算圆直径调低一倍（半径 3°/1.5° → 1.5°/0.75°）
                // 与“圈内自动瞄准”门限共用 DirectFireRingDeg，保证圈外不吸附
                float gearDeg = DirectFlightWeapons.DirectFireRingDeg();
                float rGear = Mathf.Max(8f, Mathf.Tan(gearDeg * Mathf.Deg2Rad) * fovPx);

                // 结算圆出现条件（2026-12-09 用户）：① 已锁定目标；② 拦截点在副武器（机炮/CIWS）射程内。
                // 不满足时整个不画（不再画机头前方的参考环）。
                ObjectBase tgt = DirectFlightState.Locked;
                if (tgt == null || tgt.transform == null || tgt.IsDestroyed) return;

                Vector3 toT = tgt.transform.position - host.transform.position;
                float md = toT.magnitude;
                if (md <= 1e-4f) return;
                // 之前的角度限制：目标必须在机炮锥内（机头 ±DirectFireConeDeg=20°，与喂原版结算一致）
                if (Vector3.Angle(host.transform.forward, toT) > DirectFlightWeapons.DirectFireConeDeg) return;

                if (!DirectFlightWeapons.TryDirectFireAim(host, out Vector3 aim)) return;
                if (!DirectFlightWeapons.AimLeadValid()) return; // 没有解出拦截点：不画
                float gunMax = DirectFlightWeapons.CurrentDirectFireMaxRangeUnity();
                float aimDist = DirectFlightWeapons.AimPointDistUnity();
                if (gunMax > 0.01f && aimDist > gunMax) return; // 拦截点超出副武器射程

                toT /= md;
                // 2026-09-07 用户：第三人称飞机滚转，角度圆不应绕机头十字转——偏移基准用"世界 up"（稳定）而非机体 up；
                // 第一人称座舱相机随机体滚转，环与 HUD 同滚无观感问题，仍用机体 up。
                Vector3 basisUp = DirectFlightMoreCamera.IsFirstPerson()
                    ? host.transform.up
                    : Vector3.up;
                Vector3 rv = Vector3.Cross(basisUp, aim);
                if (rv.sqrMagnitude < 1e-6f) rv = host.transform.right;
                rv.Normalize();
                Vector3 uv = Vector3.Cross(aim, rv);
                float fz = Vector3.Dot(toT, aim);
                if (fz < 0.03f) return;
                float fx = Vector3.Dot(toT, rv);
                float fy = Vector3.Dot(toT, uv);
                Vector2 cc = baseP + new Vector2(fx / fz * fovPx, -fy / fz * fovPx);
                // 环位置指数平滑（aim 已低通；此层视觉平滑 2026-09-06 降到 8/s 更稳防抖）
                float sdt = Time.unscaledDeltaTime;
                if (!_ringSmOk) { _ringSm = cc; _ringSmOk = true; }
                else { float sk = 1f - Mathf.Exp(-8f * sdt); _ringSm = Vector2.Lerp(_ringSm, cc, sk); }
                Vector2 c = _ringSm;
                bool aligned = Vector3.Angle(host.transform.forward, aim) <= gearDeg; // 机头对 AIM=进环（与门限同口径）

                if (c.x < -40f || c.x > Screen.width + 40f || c.y < -40f || c.y > Screen.height + 40f) return;

                Color ringCol = aligned ? ColGreen : ColYellow;
                GearRing(c, rGear, 24, 1.8f, ringCol); // 2026-12-10 用户：线条调粗一点点
                // 圈心小点（便于对齐）
                float rr = Mathf.Max(4f, rGear * 0.22f);
                Seg(c - new Vector2(rr, 0f), c + new Vector2(rr, 0f), 2f, ringCol);
                Seg(c - new Vector2(0f, rr), c + new Vector2(0f, rr), 2f, ringCol);
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 结算圆绘制异常: " + e);
            }
        }

        /// <summary>CCIP 炸弹落点标记：第一/第三人称统一的绿色十字落点（2026-09-08 用户：准星改绿），
        /// 并在十字右上（第一象限）标注预计落弹时间秒。</summary>
        internal static void DrawCcipMark()
        {
            try
            {
                if (!DirectFlightState.IsActive) return;
                ObjectBase host = DirectFlightState.Piloted;
                if (host == null || host.transform == null) return;
                if (!DirectFlightWeapons.TryGetCcipImpact(out Vector3 impact, out float tti)) return;
                Camera cm = MainCam();
                if (cm == null) return;
                Vector3 sp = cm.WorldToScreenPoint(impact);
                if (sp.z < 0f) return;
                Vector2 p = new Vector2(sp.x, Screen.height - sp.y);
                if (p.x < -20f || p.x > Screen.width + 20f || p.y < -20f || p.y > Screen.height + 20f) return;

                const float arm = 13f; // 绿十字落点（统一尺寸，2026-09-08 用户）
                Seg(p - new Vector2(arm, 0f), p + new Vector2(arm, 0f), 2.5f, ColGreen);
                Seg(p - new Vector2(0f, arm), p + new Vector2(0f, arm), 2.5f, ColGreen);

                // 十字第一象限(右上)标注预计落弹时间
                if (tti >= 0f)
                {
                    if (_ccipTtiStyle == null)
                    {
                        _ccipTtiStyle = new GUIStyle(GUI.skin.label);
                        _ccipTtiStyle.fontSize = 18;
                        _ccipTtiStyle.alignment = TextAnchor.MiddleLeft;
                    }
                    _ccipTtiStyle.normal.textColor = ColGreen;
                    var rc = new Rect(p.x + arm + 6f, p.y - arm - 24f, 90f, 22f);
                    GUI.Label(rc, tti.ToString("0.0") + "s", _ccipTtiStyle);
                }
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: CCIP 标记绘制异常: " + e);
            }
        }

        /// <summary>
        /// IR 空空弹发射前锁定圈/状态字（txt#3）：选 IR 弹时（第一/第三人称都画，2026-09-07 用户：F8 第三人称也要）——
        /// 未启用：底部灰字"IR 待机 · 开火键开始搜索"；
        /// 预热(WarmingUp)：搜索轴位置 黄(预热中)/灰(关闭中) 慢闪圈 + 黄字；
        /// 未锁定/搜索：搜索轴位置 绿色闪烁圈（头瞄 HUD 模式≥2 且第一人称=屏中心跟视线；否则固定机头、画在机头前方投影点）+ 绿字"IR 搜索中…"；
        /// 锁定：红圈跟随热源目标 + 红字"IR 已锁定 · 开火键发射"（出导引头视界由 DirectFlightIr 自动丢锁）。
        /// </summary>
        internal static void DrawIrRing()
        {
            try
            {
                if (!DirectFlightState.IsActive) return;
                ObjectBase host = DirectFlightState.Piloted;
                if (host == null || host.transform == null) return;
                if (!DirectFlightWeapons.IsCurrentIrAmmo()) return;
                Camera cm = MainCam();
                if (cm == null) return;
                IrPhase ph = DirectFlightIr.Phase;

                // 底部状态字
                string st;
                Color stCol;
                switch (ph)
                {
                    case IrPhase.Idle:
                        st = DirectFlightUI.Get("IrIdle", "IR 待机 · 开火键开始搜索");
                        stCol = new Color(0.8f, 0.8f, 0.8f, 0.9f);
                        break;
                    case IrPhase.WarmingUp:
                        st = DirectFlightIr.WarmingToSearch
                            ? DirectFlightUI.Get("IrWarming", "IR 预热中…")
                            : DirectFlightUI.Get("IrCooling", "IR 关闭中…");
                        stCol = new Color(0.95f, 0.72f, 0.25f, 0.95f);
                        break;
                    case IrPhase.Searching:
                        st = DirectFlightUI.Get("IrSearching", "IR 搜索中…");
                        stCol = ColGreen;
                        break;
                    default:
                        st = DirectFlightUI.Get("IrLocked", "IR 已锁定 · 开火键发射");
                        stCol = ColRed;
                        break;
                }
                GUIStyle sts = new GUIStyle(GUI.skin.label)
                {
                    fontSize = 14,
                    fontStyle = FontStyle.Bold,
                    alignment = TextAnchor.MiddleCenter
                };
                sts.normal.textColor = stCol;
                GUI.Label(new Rect(Screen.width * 0.5f - 200f, Screen.height - 70f, 400f, 24f), st, sts);

                // 搜索绿圈：圈心 = IR 搜索轴(SearchAxis)方向的屏幕投影。搜索轴=头瞄(HUD 模式≥2)启用跟视线(屏中心)，
                // 关固定机头(飞机前方)，且相对机头偏移不超导引头万向节角 gimbal(2026-09-06 用户口径)——
                // 出画面(机头/超限视线不可见)则不画圈，只留状态字；与锁定判定同用 SearchAxis，两者一致。
                float conePx = Mathf.Max(8f, DirectFlightIr.EffectiveConeNow() // 视图有效锥（第三人称 ÷3）
                    * (Screen.height / Mathf.Max(1f, cm.fieldOfView)));
                // 搜索轴闪烁圈：预热(WarmingUp)=黄(预热中)/灰(关闭)闪，搜索(Searching)=绿闪。
                // 第一/第三人称都画（2026-09-07 用户 F8：第三人称也要）；圈心=SearchAxis 投影。
                if (ph == IrPhase.WarmingUp || ph == IrPhase.Searching)
                {
                    Vector3 axis = DirectFlightIr.SearchAxis(host);
                    Vector3 far = host.transform.position + axis * 600f;
                    Vector3 sp = cm.WorldToScreenPoint(far);
                    if (sp.z > 0f)
                    {
                        Vector2 c = new Vector2(sp.x, Screen.height - sp.y);
                        if (c.x >= -10f && c.x <= Screen.width + 10f
                            && c.y >= -10f && c.y <= Screen.height + 10f)
                        {
                            Color col;
                            if (ph == IrPhase.Searching) col = ColGreen;
                            else col = DirectFlightIr.WarmingToSearch
                                ? new Color(0.95f, 0.72f, 0.25f, 0.95f) // 预热中：黄
                                : new Color(0.8f, 0.8f, 0.8f, 0.9f);    // 关闭中：灰
                            bool on = ((int)(Time.unscaledTime / 0.35f)) % 2 == 0; // 慢闪（约 0.7s 一周期）
                            CircleOutline(c, conePx, 40, 2f, on ? col : new Color(col.r, col.g, col.b, 0.18f));
                        }
                    }
                }
                // 锁定：同一个绿圈直接变红（实心不闪），跟随目标屏幕位置（不是小红点）
                if (ph == IrPhase.Locked && DirectFlightIr.Locked != null)
                {
                    Vector2? p = Project(DirectFlightIr.Locked);
                    if (p == null) return;
                    CircleOutline(p.Value, conePx, 40, 2f, ColRed);
                }
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: IR 圈绘制异常: " + e);
            }
        }

        /// <summary>换弹提示（2026-09-07 用户，所有弹药通用）：当前选弹身份(CurrentLabel)变化后 3s 内，
        /// 在屏幕下方(IR 状态字上方同位置)显示 "Change to <弹药>"，字号同第三人称 HUD(TpHudFont)。</summary>
        internal static void DrawAmmoChangeHint()
        {
            try
            {
                if (!DirectFlightState.IsActive) return;
                string id = DirectFlightWeapons.CurrentLabel();   // 含序号：任何切换(V)都会变
                string name = DirectFlightWeapons.CurrentAmmoDisplay();
                if (id != _ammoChangeId)
                {
                    _ammoChangeId = id;
                    _ammoChangeName = name;
                    _ammoChangeT = Time.unscaledTime;
                }
                if (string.IsNullOrEmpty(_ammoChangeName)) return;
                if (Time.unscaledTime - _ammoChangeT > 3f) return;
                int chSz = Mathf.Max(10, TpHudFont / 2); // 2026-09-07 用户：切弹提示字号比第三人称HUD 小一倍
                GUIStyle ch = new GUIStyle(GUI.skin.label)
                {
                    fontSize = chSz,
                    fontStyle = FontStyle.Bold,
                    alignment = TextAnchor.MiddleCenter
                };
                ch.normal.textColor = Color.white;
                LabelOutlined(new Rect(Screen.width * 0.5f - 350f, Screen.height - 108f, 700f, chSz + 10f),
                    "Change to " + _ammoChangeName, ch, Color.black, 1);
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 换弹提示绘制异常: " + e);
            }
        }

        /// <summary>飞行员过载血条 + 画面随血条变暗（2026-09-07 用户）。血条 80% 起暗、20% 达最暗（2026-09-09 用户）；底部显示血条。</summary>
        internal static void DrawPilotG()
        {
            try
            {
                if (!DirectFlightState.IsActive) return;
                float bar = DirectFlightPilot.PilotBar;
                var cfg = DirectFlightConfig.Loaded;

                // 画面随血条降低而变暗：血条 80% 开始变暗，20% 达最暗（2026-09-09 用户：80%→20% 线性到全黑），最暗透明度 PilotGMaxDark 不 100% 全黑
                float a = Mathf.Clamp01((0.8f - bar) / 0.6f) * Mathf.Clamp(cfg.PilotGMaxDark, 0f, 0.95f);
                if (a > 0.005f)
                {
                    Color prev = GUI.color;
                    GUI.color = new Color(0f, 0f, 0f, a);
                    GUI.DrawTexture(new Rect(0f, 0f, Screen.width, Screen.height), Pixel(), ScaleMode.StretchToFill);
                    GUI.color = prev;
                }

                // 血条：屏幕底部居中
                float bw = 260f, bh = 10f;
                float bx = (Screen.width - bw) * 0.5f;
                float by = Screen.height - 26f;
                Rect bg = new Rect(bx, by, bw, bh);
                Color prevC = GUI.color;
                GUI.color = new Color(0f, 0f, 0f, 0.6f);
                GUI.DrawTexture(bg, Pixel(), ScaleMode.StretchToFill);
                if (bar > 0.003f)
                {
                    Color fill = DirectFlightPilot.IsBlackedOut
                        ? new Color(1f, 0.25f, 0.2f, 0.95f)
                        : new Color(0.25f, 1f, 0.7f, 0.95f);
                    GUI.color = fill;
                    GUI.DrawTexture(new Rect(bx, by, bw * Mathf.Clamp01(bar), bh), Pixel(), ScaleMode.StretchToFill);
                }
                GUI.color = prevC;
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 黑视画面绘制异常: " + e);
            }
        }

        /// <summary>第三人称雷达视场锥（2026-09-09 用户：角度范围，"看有没有超出角度"）：选中半主动雷达弹时，
        /// 从本机沿机头方向画出雷达视场角(_horizontalViewArc/_verticalViewArc)的四条棱 + 末端四边形，全部虚线。
        /// 仅 F8/F9 第三人称画。</summary>
        internal static void DrawRadarViewCone()
        {
            try
            {
                if (!DirectFlightState.IsActive) return;
                if (DirectFlightMoreCamera.IsFirstPerson()) return;
                if (!DirectFlightWeapons.IsCurrentSarhMissile()) return;
                ObjectBase host = DirectFlightState.Piloted;
                if (host == null || host.transform == null) return;
                Camera cm = MainCam();
                if (cm == null) return;
                Vector2 hArc, vArc;
                if (!DirectFlightWeapons.TryGetRadarViewArcs(host, out hArc, out vArc)) return;

                float len = DirectFlightWeapons.HostRadarMaxRangeUnity(host);
                if (len <= 1f) len = 5000f;      // 无距离数据：视觉长度兜底
                len = Mathf.Min(len, 20000f);    // 上限，避免端点坐标过大

                Vector3 o = host.transform.position;
                Vector3 fwd = host.transform.forward;
                Vector3 up = host.transform.up;
                Vector3 right = host.transform.right;
                Color col = new Color(0.45f, 1f, 0.6f, 0.5f);

                // 四角方向 = 水平 hArc.x/y × 垂直 vArc.x/y（水平正=右、垂直正=上）
                float[] hs = { hArc.x, hArc.y };
                float[] vs = { vArc.x, vArc.y };
                Vector3[] c = new Vector3[4];
                for (int i = 0; i < 4; i++)
                {
                    float h = hs[i & 1];
                    float v = vs[(i >> 1) & 1];
                    Vector3 d = Quaternion.AngleAxis(h, up) * (Quaternion.AngleAxis(-v, right) * fwd);
                    c[i] = o + d * len;
                }
                // 只画远端四边形（2026-09-09 用户：不要从本机拉延长线），虚线更密 = 段数加大
                DashedSeg(cm, c[0], c[1], 32, 1.5f, col);
                DashedSeg(cm, c[1], c[3], 32, 1.5f, col);
                DashedSeg(cm, c[3], c[2], 32, 1.5f, col);
                DashedSeg(cm, c[2], c[0], 32, 1.5f, col);
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 雷达视场锥绘制异常: " + e); }
        }

        /// <summary>世界空间虚线线段：两端点间按 n 段采样投影，隔段画。</summary>
        private static void DashedSeg(Camera cm, Vector3 a, Vector3 b, int n, float thick, Color col)
        {
            Vector2? prev = null;
            for (int i = 0; i <= n; i++)
            {
                Vector3 w = Vector3.Lerp(a, b, (float)i / n);
                Vector2? p = ProjectPointLoose(cm, w);
                if (i > 0 && i % 2 == 1 && prev.HasValue && p.HasValue)
                    Seg(prev.Value, p.Value, thick, col);
                prev = p;
            }
        }

        /// <summary>非 IR 导弹锁定视觉（2026-09-07 用户）：锁定目标画绿框+绿菱形；第三人称额外红色双空心圈套住（和 IR 圈差不多）。</summary>
        internal static void DrawNonIrMissileLock()
        {
            try
            {
                if (!DirectFlightState.IsActive) return;
                if (!DirectFlightWeapons.IsCurrentNonIrMissile()) return;
                ObjectBase t = DirectFlightNonIr.Locked;
                if (t == null || t.transform == null) return;
                Camera cm = MainCam();
                if (cm == null) return;
                Vector2? p = Project(t);
                if (p == null) return;
                Vector2 c = p.Value;

                // 绿框 + 绿菱形（锁定框，第一/第三人称都画）
                float half = 18f;
                Rect r = new Rect(c.x - half, c.y - half, half * 2f, half * 2f);
                RectOutline(r, 2.5f, ColGreen);
                Diamond(c, 30f, 2.4f, ColGreen);

                // 第三人称导引头圈（2026-09-09 用户）：目标在导弹导引头角内=双红圈（内外圈间隙改小）、
                // 导引头角外=白色单圈；一律 0.25s 亮/0.25s 灭闪烁
                if (!DirectFlightMoreCamera.IsFirstPerson())
                {
                    bool inSeeker = true;
                    ObjectBase host = DirectFlightState.Piloted;
                    if (host != null && host.transform != null)
                    {
                        // 雷达弹无万向节（2026-09-09 用户）：直接用导引头 FOV，不走 _seekerGimbalFOV
                        float gim = DirectFlightWeapons.CurrentSeekerSearchFovDeg();
                        if (gim <= 0f) gim = 30f;                                      // 弹数据全无 → 兜底 30°
                        Vector3 to = t.transform.position - host.transform.position;
                        inSeeker = Vector3.Angle(to, host.transform.forward) <= gim;
                    }
                    bool on = ((int)(Time.unscaledTime / 0.25f)) % 2 == 0;
                    if (on)
                    {
                        float conePx = Mathf.Max(6f, 1.05f * (Screen.height / Mathf.Max(1f, cm.fieldOfView))); // 1.5×0.7：圈缩小到 70%（2026-09-09 用户）
                        if (inSeeker)
                        {
                            CircleOutline(c, conePx, 40, 2.2f, ColRed);          // 外圈
                            CircleOutline(c, conePx * 0.85f, 40, 2.2f, ColRed); // 内圈（间隙 0.66→0.85 改小）
                        }
                        else
                        {
                            CircleOutline(c, conePx, 40, 2.2f, Color.white);     // 导引头角外：白色单圈
                        }
                    }
                }
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 非IR导弹锁定视觉异常: " + e);
            }
        }

        /// <summary>循环锁定：仅敌方"探测目标"（有雷达类传感器=只切雷达源，2026-09-07 用户；无雷达=退视觉接触，
        /// 在已画黄菱形的目视/光电/红外等目标里切，2026-09-08 用户），按列表顺序切下一个；无锁时锁第一个。</summary>
        internal static void CycleLock()
        {
            try
            {
                if (!DirectFlightState.IsActive) return;
                var host = DirectFlightState.Piloted;
                if (host == null) return;
                // 选中反辐射武器：循环锁定对象 = 导引头范围内的敌方雷达辐射源（2026-09-09 用户）
                bool armMode = DirectFlightWeapons.IsCurrentArmMissile();
                bool hasRadar = HostHasRadarSensor(host); // 无雷达类传感器 → 循环退到视觉接触（已画黄菱形的目标里切，2026-09-08 用户）
                var contacts = armMode
                    ? DirectFlightWeapons.ArmRadarTargets(host)
                    : GetSensorContacts(host, hasRadar); // 有雷达只切雷达源；无雷达收全部传感器（目视/光电/红外等）
                if (contacts == null || contacts.Count == 0)
                {
                    DirectFlightState.Locked = null;
                    DirectFlightDebug.Info("DirectFlight: 循环锁定——无" + (armMode ? "反辐射导引头内开机雷达目标"
                        : (hasRadar ? "雷达" : "视觉传感器") + "探测目标"));
                    return;
                }
                // 敌对方候选
                var enemies = new List<ObjectBase>();
                foreach (ObjectBase t in contacts)
                {
                    if (t == null || t.transform == null || ReferenceEquals(t, host)) continue;
                    if (t.IsDestroyed) continue;
                    if (armMode || IsHostileTo(host, t)) enemies.Add(t); // 反辐射：不筛阵营（2026-09-09 用户）
                }
                if (enemies.Count == 0)
                {
                    DirectFlightState.Locked = null;
                    DirectFlightDebug.Info("DirectFlight: 循环锁定——无可锁敌方");
                    return;
                }
                int idx = -1;
                if (DirectFlightState.Locked != null)
                {
                    for (int i = 0; i < enemies.Count; i++)
                        if (ReferenceEquals(enemies[i], DirectFlightState.Locked)) { idx = i; break; }
                }
                idx = (idx + 1) % enemies.Count;
                DirectFlightState.Locked = enemies[idx];
                DirectFlightFocus.ClearPoint(); // 创建 Mouse4/飞机锁定 → 删除 Focus（2026-12-06 用户）
                DirectFlightDebug.Info("DirectFlight: 锁定(循环) -> " + Name(DirectFlightState.Locked));
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 循环锁定异常: " + e);
            }
        }

        /// <summary>头瞄锁定：视线锥(RadarLockConeDeg 半角 + RadarLockRangeNm)内最近单位（任意敌/友/中立）。</summary>
        internal static void HeadLock()
        {
            try
            {
                if (!DirectFlightState.IsActive) return;
                var host = DirectFlightState.Piloted;
                if (host == null) return;
                var cfg = DirectFlightConfig.Loaded;

                Camera cam = MainCam();
                if (cam == null) return;
                Vector3 camPos = cam.transform.position;
                Vector3 fwd = cam.transform.forward;
                float maxDeg = Mathf.Clamp(cfg.RadarLockConeDeg, 0.05f, 60f) * 0.7f; // 2026-09-07 鼠标操纵下头瞄视场缩 0.7 倍
                bool armMode = DirectFlightWeapons.IsCurrentArmMissile();
                // nm→压缩单位（勿×1852）；反辐射武器：头瞄锁定取消距离限制（2026-09-09 用户）
                float range = armMode ? float.MaxValue : DirectFlightGeo.NmToUnity(cfg.RadarLockRangeNm);

                ObjectBase best = null;
                float bestScore = float.MaxValue;
                var om = Singleton<ObjectsManager>.Instance;
                var list = new List<ObjectBase>();
                if (om != null)
                {
                    if (om.ListOfAllAIUnits != null) list.AddRange(om.ListOfAllAIUnits);
                    // 反辐射：候选并入非 AI 单位（ARM 显示列表同源含友/中立，2026-09-09 用户）
                    if (armMode && om.ListOfAllNonAIUnits != null) list.AddRange(om.ListOfAllNonAIUnits);
                }
                if (list.Count == 0) return;
                foreach (ObjectBase t in list)
                {
                    if (t == null || t.transform == null) continue;
                    if (ReferenceEquals(t, host)) continue;
                    if (t.IsDestroyed) continue;
                    Vector3 d = t.transform.position - camPos;
                    float dist = d.magnitude;
                    if (dist < 1f || dist > range) continue;
                    if (Vector3.Angle(fwd, d / dist) > maxDeg) continue;
                    // 综合评分：角度为主、距离为辅（越小越近）
                    float ang = Vector3.Angle(fwd, d / dist);
                    float score = ang * 1000f + dist;
                    if (score < bestScore) { bestScore = score; best = t; }
                }
                DirectFlightState.Locked = best;
                if (best != null) DirectFlightFocus.ClearPoint(); // 创建飞机锁定 → 删除 Focus（2026-12-06 用户）
                DirectFlightDebug.Info("DirectFlight: 头瞄锁定 -> " + (best != null ? Name(best) : "无（锥内无单位）"));
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 头瞄锁定异常: " + e);
            }
        }

        /// <summary>HUD 读数 + 中心准星（速度/高度/航向/俯仰/坡度；鼠标飞控开时中心十字）。</summary>
        internal static void DrawHud()
        {
            try
            {
                if (!DirectFlightState.IsActive) return;
                var host = DirectFlightState.Piloted;
                if (host == null || host.transform == null) return;
                // 直升机光学镜头：只画绿色光学 HUD，不叠白色固定翼/第一人称 HUD
                if (DirectFlightState.Heli != null && DirectFlightFocus.OpticalActive) return;

                // 显示模式：0 无 / 1 HUD / 2 HUD+头瞄 / 3 HUD+头瞄+头显
                int mode = DirectFlightState.HudMode;
                if (mode <= 0) return;
                Vector2 center = new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);

                // 视线偏离机头角（仅第一人称有意义；供头显内容 >30° 门控）
                float devGlobal = 0f;
                if (DirectFlightMoreCamera.IsFirstPerson())
                {
                    Camera _cm = MainCam();
                    if (_cm != null)
                        devGlobal = Vector3.Angle(host.transform.forward, _cm.transform.forward);
                }

                // 头显：视线中心十字。第一人称下仅当偏离>20°（头显内容门控）；非第一人称模式3保持显示（2026-09-06 30→20）
                if (mode >= 3 && (!DirectFlightMoreCamera.IsFirstPerson() || devGlobal > 20f))
                {
                    float a = 7f;
                    Seg(center - new Vector2(a, 0f), center + new Vector2(a, 0f), 2f, ColGreen);
                    Seg(center - new Vector2(0f, a), center + new Vector2(0f, a), 2f, ColGreen);
                }

                // 头瞄：视线中心圆（mode>=2）。按 MoreCamera/PacVisualLock 那套：半径 = 锁定锥角 × 屏高 / FOV
                // （随 FOV 缩放、随 RadarLockConeDeg 变化），细空心环；锁目标则叠"绿框包 X"。
                // 2026-09-06 用户：加与头显相同的角度门控——第一人称仅偏离机头 >20° 时显示（第三人称常显；30→20）。
                if (mode >= 2 && (!DirectFlightMoreCamera.IsFirstPerson() || devGlobal > 20f))
                {
                    float cone = Mathf.Clamp(DirectFlightConfig.Loaded.RadarLockConeDeg, 0.1f, 60f) * 0.7f; // 2026-09-07 头瞄视场缩 0.7 倍
                    Camera cmf = MainCam();
                    float fov = cmf != null ? cmf.fieldOfView : DirectFlightMoreCamera.MainFov();
                    float r = Mathf.Clamp(cone * (Screen.height / Mathf.Max(1f, fov)), 5f,
                        Mathf.Min(Screen.width, Screen.height) * 0.5f - 2f);
                    CircleOutline(center, r, 26, 1.5f, new Color(0.45f, 1f, 0.55f, 0.9f));
                }

                // 读数
                float kts = 0f;
                try { kts = host.getVelocityInKnots(); } catch { }
                float altFt = host.transform.position.y * 67.2f * 3.28084f;
                float hdg = ((host.transform.eulerAngles.y % 360f) + 360f) % 360f;
                float pitch = host.transform.eulerAngles.x; if (pitch > 180f) pitch -= 360f;
                float roll = host.transform.eulerAngles.z; if (roll > 180f) roll -= 360f;

                Color prev = GUI.color;
                if (DirectFlightMoreCamera.IsFirstPerson())
                {
                    // ===== 第一人称 HUD / 头盔显示器(HMD) =====
                    // 视线偏离机头 ≤30° → 机头锚定 HUD（绿色、整体半尺寸、含矢量标 FPM）；
                    // 偏离 >30° → HMD：同款内容（除矢量标）固定在屏幕中央跟随视线，绿色字。
                    Camera cm = MainCam();
                    float fov = cm != null ? cm.fieldOfView : DirectFlightMoreCamera.MainFov();
                    float halfFov = fov * 0.5f * Mathf.Deg2Rad;
                    float halfH = Screen.height * 0.5f;
                    float yOff = halfFov > 0.001f
                        ? Mathf.Tan(4f * Mathf.Deg2Rad) / Mathf.Tan(halfFov) * halfH
                        : 0f;

                    // 机头方向是否在画面内（在才算 noseOn）
                    bool noseOn = false;
                    float ax = Screen.width * 0.5f;
                    float ay = Screen.height * 0.5f;
                    try
                    {
                        Vector3 wp = host.transform.position + host.transform.forward * 600f; // 机头前方远点
                        Vector3 sp = cm.WorldToScreenPoint(wp);
                        if (sp.z > 0f)
                        {
                            float px = sp.x;
                            float py = Screen.height - sp.y;
                            if (px >= 0f && px <= Screen.width && py >= 0f && py <= Screen.height)
                            {
                                ax = px; ay = py; noseOn = true;
                            }
                        }
                    }
                    catch { }

                    float dev = devGlobal; // 视线偏离机头角度（已在上面统一算好）

                    float gv = 0f;
                    try
                    {
                        var pi = AccessTools.Property(typeof(MotionController), "GLoad");
                        if (pi != null && DirectFlightState.Fw != null)
                        {
                            object o = pi.GetValue(DirectFlightState.Fw, null);
                            if (o is float ff) gv = ff;
                        }
                    }
                    catch { }
                    float? aglF = GetAglFt(host);

                    // 随 FOV 保持"角大小"：HUD 在视野中占固定角度（放大/缩小 FOV 时字随之等比），参考 30° 半角
                    //（上限放开到 8：不再出现放大到一定地步图标就停住不变的问题）
                    float fovK = halfFov > 0.001f ? Mathf.Tan(30f * Mathf.Deg2Rad) / Mathf.Tan(halfFov) : 1f;
                    fovK = Mathf.Clamp(fovK, 0.35f, 8f);

                    // ===== HUD（独立系统，与角度无关）：机头在画面内就显示 =====
                    if (noseOn)
                    {
                        float s1 = 0.5f * fovK;
                        float baseY = ay + yOff - 6f;
                        // 矢量标显示在 SPD 与 ALT 两框之间的中间（水平=锚点 ax，垂直=两框中心）
                        // 姿态仪(2026-09-06)：中点同样对齐 SPD/ALT 两框之间（与矢量标同中心，矢量标叠于其上）
                        // 姿态仪横线不滚转；滚转由矢量标倾斜体现
                        DrawAdi(new Vector2(ax, baseY + 19f * s1), 0.96f * fovK, pitch);
                        DrawVelocityMarker(new Vector2(ax, baseY + 19f * s1), fovK, roll);
                        // LOCK 字样：非IR空空弹有锁 或 有导引头对海弹锁定水面目标（2026-09-07 用户）
                        bool lockShown =
                            (DirectFlightWeapons.IsCurrentNonIrMissile() && DirectFlightNonIr.Locked != null)
                            || (DirectFlightWeapons.IsCurrentAntiSurfaceGuided()
                                && DirectFlightWeapons.IsSurfGuidedLocked()
                                && DirectFlightState.Locked != null && DirectFlightState.Locked.transform != null
                                && !DirectFlightHud.IsAir(DirectFlightState.Locked));
                        if (lockShown)
                        {
                            float ly = baseY + 19f * s1 - 42f * fovK; // 2026-09-07 用户：LOCK 往上移一点
                            GUIStyle lk = new GUIStyle(GUI.skin.label)
                            {
                                fontSize = (int)Mathf.Max(10f, 13f * fovK),
                                fontStyle = FontStyle.Bold,
                                alignment = TextAnchor.MiddleCenter
                            };
                            // LOCK 闪烁（2026-09-07 用户）：亮/淡交替 ~0.8s 周期
                            bool blinkOn = ((int)(Time.unscaledTime / 0.4f)) % 2 == 0;
                            lk.normal.textColor = blinkOn
                                ? ColGreen
                                : new Color(ColGreen.r, ColGreen.g, ColGreen.b, 0.25f);
                            GUI.Label(new Rect(ax - 70f * fovK, ly, 140f * fovK, 20f * fovK), "LOCK", lk);
                        }
                        // OVER G：实测过载 >6G 时在 LOCK 上方提示（2026-09-07 用户）
                        if (gv > 6f)
                        {
                            float oy = baseY + 19f * s1 - 66f * fovK;
                            GUIStyle og = new GUIStyle(GUI.skin.label)
                            {
                                fontSize = (int)Mathf.Max(10f, 14f * fovK),
                                fontStyle = FontStyle.Bold,
                                alignment = TextAnchor.MiddleCenter
                            };
                            bool ogOn = ((int)(Time.unscaledTime / 0.35f)) % 2 == 0;
                            og.normal.textColor = ogOn
                                ? ColRed
                                : new Color(ColRed.r, ColRed.g, ColRed.b, 0.25f);
                            GUI.Label(new Rect(ax - 80f * fovK, oy, 160f * fovK, 20f * fovK), "OVER G", og);
                        }
                        DrawSpdAltHud(ax, baseY, s1, kts, altFt, aglF, gv, DirectFlightWeapons.CurrentAmmoDisplay(),
                            ThrottleBarText(), ThrottleBarColor());
                        // 航向罗盘：高度对齐姿态仪上界（2026-09-06 用户）——ADI 中心=SPD/ALT 双框中心，上界=中心-AdiClipHalf；HUD 高 ×1.1
                        DrawHeadingTape(ax, (baseY + 19f * s1) - AdiClipHalf(fovK), hdg, s1, 1.1f);
                    }

                    // ===== HMD（独立系统，仅开启头显且偏离机头>20° 时显示，跟随视线；2026-09-06 30→20）=====
                    if (dev > 20f && DirectFlightState.HudMode >= 3)
                    {
                        float s2 = 1.2f * fovK; // HMD 整体放大
                        Vector2 cc = new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);
                        // 2026-09-06 用户：SPD/ALT 高度居中于屏幕中间；HMD 姿态仪已取消（不再画 ADI）
                        float rowC = cc.y; // SPD/ALT 双框垂直中心 = 屏幕正中间
                        float baseYC = rowC - 19f * s2; // 框顶（使双框垂直中心=rowC）
                        DrawSpdAltHud(cc.x, baseYC, s2, kts, altFt, aglF, gv, DirectFlightWeapons.CurrentAmmoDisplay(),
                            ThrottleBarText(), ThrottleBarColor());
                        // HMD 航向罗盘：居中姿态仪上界再上移 1.5 倍（2026-09-06 用户）；HMD 高 ×1.4
                        DrawHeadingTape(cc.x, cc.y - AdiClipHalf(fovK) * 1.5f, hdg, s2, 1.4f);
                    }
                    GUI.color = prev;
                }
                else if (DirectFlightState.Heli == null)
                {
                    // ===== 第三人称/普通：白色大字（速度/高度/离地/节流阀/弹药/油量），无黑底 =====
                    // 直升机改用绿色状态 HUD（DirectFlightOpticalHud），不叠白色读数
                    // 2026-09-07 用户：字体放大 1.5 倍（20→30），矩形相应加大
                    GUIStyle st = new GUIStyle(GUI.skin.label)
                    {
                        fontSize = TpHudFont,
                        fontStyle = FontStyle.Bold,
                        alignment = TextAnchor.UpperLeft
                    };
                    st.normal.textColor = Color.white;
                    float? agl = GetAglFt(host);
                    string txt = $"SPD  {kts:0} kt\nALT  {altFt:0} ft";
                    if (agl.HasValue)
                        txt += $"\nAGL  {agl.Value:0} ft";
                    txt += $"\nTHR  {ThrottleBarText()}";
                    string ammo = DirectFlightWeapons.CurrentAmmoDisplay();
                    if (!string.IsNullOrEmpty(ammo))
                        txt += $"\nAMMO {ammo}";
                    // 机炮：剩余弹药 + 名称（写在 AMMO 下面，2026-12-09 用户）
                    string gunLine = DirectFlightWeapons.GunStatusLine();
                    if (!string.IsNullOrEmpty(gunLine))
                        txt += "\n" + gunLine;
                    string fuel = FuelText();
                    if (!string.IsNullOrEmpty(fuel))
                        txt += $"\n{fuel}";
                    // 攻角/推力矢量读数（2026-09-10 加攻角模型，便于实测）
                    // 门控（2026-09-12 用户："只有开启气动模拟时，UI 才显示那些必要参数"）：
                    // 这一行全是气动模型的量，关掉《气动模拟》（或关掉其下 AeroEnabled 细分开关）时
                    // 气动模型根本不跑、这些数是上一帧的残值 → 一律不显示。
                    var aeroCfg = DirectFlightConfig.Loaded;
                    if (aeroCfg.AeroSimEnabled && aeroCfg.AeroEnabled && DirectFlightAero.Active)
                        txt += $"\nAOA  {DirectFlightAero.AoADeg:0}°"
                             + (DirectFlightConfig.Loaded.AoaLimiterEnabled && DirectFlightAero.LimitDeg > 0.5f
                                 ? $"/{DirectFlightAero.LimitDeg:0}°{(DirectFlightAero.LimitActive ? " LIM" : "")}"
                                   + $"   β {DirectFlightAero.SideslipDeg:0}°/{DirectFlightAero.YawLimitDeg:0}°"
                                 : "")
                             + $"   FPA {DirectFlightAero.PathPitchDeg:0}°"
                             + (DirectFlightConfig.Loaded.AeroPitchMomentEnabled
                                 ? $"   pqr {DirectFlightAero.RollRateDeg:0}/{DirectFlightAero.PitchRateDeg:0}/{DirectFlightAero.YawRateDeg:0}°/s"
                                   + $"   Rcmd {DirectFlightAero.RollCmd:0.00} 实测p {DirectFlightAero.MeasuredRollRateDeg:0}°/s" : "")
                             + $"   n {DirectFlightAero.LoadFactorN:0.00}"
                             + $"   DRG+{DirectFlightAero.LastExtraDragMps2:0.0}m/s²"
                             + (DirectFlightConfig.Loaded.TvcEnabled
                                 ? $"   TVC {DirectFlightAero.TvcPitchDeg:0}/{DirectFlightAero.TvcYawDeg:0}°"
                                   + ((Mathf.Abs(DirectFlightAero.TvcPitchRateDeg)
                                       + Mathf.Abs(DirectFlightAero.TvcYawRateDeg)
                                       + Mathf.Abs(DirectFlightAero.TvcRollRateDeg)) > 0.5f
                                       ? $"   a{DirectFlightAero.TvcPitchRateDeg:0}/"
                                         + $"{DirectFlightAero.TvcYawRateDeg:0}/"
                                         + $"{DirectFlightAero.TvcRollRateDeg:0}°/s" : "")
                                 : "");
                    if (DirectFlightStall.LastSeverity > 0.01f)
                        txt += $"\nSTALL {DirectFlightStall.LastSeverity * 100f:0}%";
                    LabelOutlined(new Rect(18f, 14f, 460f, 400f), txt, st, Color.black, 2); // 白色描黑边
                    GUI.color = prev;
                }
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: HUD 读数绘制异常: " + e);
            }
        }

        /// <summary>平滑速度方向（位置差分 + 指数平滑，3PAC FlightPathMarker 式）。</summary>
        private static Vector3 SmVel(ObjectBase host)
        {
            float now = Time.unscaledTime;
            Vector3 p = host.transform.position;
            if (_lastT < 0f)
            {
                _lastT = now; _lastPos = p; _smVel = host.transform.forward;
                return _smVel;
            }
            float dt = now - _lastT;
            Vector3 v = (dt > 1e-4f) ? (p - _lastPos) / dt : _smVel;
            _lastT = now; _lastPos = p;
            _smVel = Vector3.Lerp(_smVel, v, 1f - Mathf.Exp(-8f * dt));
            return _smVel;
        }

        /// <summary>矢量标(FPM)：圆环 + 左右机翼 + 顶部短杆；scale 随 FOV 保持角大小。
        /// 2026-09-06：滚转指示改由矢量标承担 —— 翼/顶杆绕中心随 bankDeg 倾斜（姿态仪横线不滚转）。</summary>
        private static void DrawVelocityMarker(Vector2 c, float scale, float bankDeg)
        {
            float s = Mathf.Clamp(scale, 0.3f, 3f);
            float g9 = 9f * s, wl = 14f * s, up = 7f * s;
            float th = Mathf.Max(1f, 2f * s);
            CircleOutline(c, g9, 16, th, ColGreen); // 中心圆对称，无需旋转

            float rad = -bankDeg * Mathf.Deg2Rad; // 2026-09-06 用户：矢量标滚转疑似反了，翻转一试
            float cs = Mathf.Cos(rad), sn = Mathf.Sin(rad);
            Vector2 a = Rot(c, c.x - g9 - wl, c.y, cs, sn);
            Vector2 b = Rot(c, c.x - g9, c.y, cs, sn);
            Vector2 d = Rot(c, c.x + g9, c.y, cs, sn);
            Vector2 e = Rot(c, c.x + g9 + wl, c.y, cs, sn);
            Vector2 f = Rot(c, c.x, c.y - g9 - up, cs, sn);
            Vector2 g = Rot(c, c.x, c.y - g9, cs, sn);
            Seg(a, b, th, ColGreen);
            Seg(d, e, th, ColGreen);
            Seg(f, g, th, ColGreen);
        }

        /// <summary>以 c 为中心、cos/sin 旋转 (px,py)。</summary>
        private static Vector2 Rot(Vector2 c, float px, float py, float cs, float sn)
        {
            float dx = px - c.x, dy = py - c.y;
            return new Vector2(c.x + dx * cs - dy * sn, c.y + dx * sn + dy * cs);
        }

        /// <summary>离地高度(英尺)：读宿主 SurfaceHeightInUnity（找不到则 null，不显示 AGL）。</summary>
        private static float? GetAglFt(ObjectBase host)
        {
            try
            {
                if (!_aglTried)
                {
                    _aglTried = true;
                    _aglProp = AccessTools.Property(host.GetType(), "SurfaceHeightInUnity");
                    if (_aglProp == null)
                        _aglProp = AccessTools.Property(typeof(Aircraft), "SurfaceHeightInUnity");
                }
                if (_aglProp == null) return null;
                object val = _aglProp.GetValue(host, null);
                if (!(val is float g)) return null;
                return (host.transform.position.y - g) * 67.2f * 3.28084f;
            }
            catch { return null; }
        }

        /// <summary>第一人称 HUD：左 SPD / 右 ALT 双框（3PAC 风格船型箭头朝中），SPD 下 G、ALT 下对地高度，G 下方当前选择弹药。
        /// scale 缩放全部几何与字号（0.5=整体半尺寸）；文字绿色（用户：全部绿色字）；FOV 缩放并入 scale。</summary>
        /// <summary>节流阀读数文本（值部分；标题 "THR" 由两行绘制的第一行负责。显示在 AGL 下方，
        /// 2026-09-06 用户：0-100 干推力 / 100-110 加力）。</summary>
        private static string ThrottleBarText()
        {
            float p = DirectFlightState.ActiveThrottle * 100f;
            if (DirectFlightState.BrakeActive) return "0% · BRK";
            return p > 100.1f ? $"{p:0}% · AB" : $"{p:0}%";
        }

        /// <summary>节流阀读数颜色：减速板=橙、加力区=红、干区=绿（2026-09-06 用户：加力红色）。</summary>
        private static Color ThrottleBarColor()
        {
            if (DirectFlightState.BrakeActive) return new Color(1f, 0.6f, 0.25f, 0.95f);
            if (DirectFlightState.ActiveThrottle > 1.001f) return new Color(1f, 0.28f, 0.28f, 0.95f);
            return ColGreen;
        }

        /// <summary>油量百分比文本（读 AircraftParameters._currentFuelMass/_maxFuel）。</summary>
        private static string FuelText()
        {
            try
            {
                var fw = DirectFlightState.Fw;
                if (fw == null) return "";
                var ap = fw._ap as AircraftParameters;
                if (ap == null || ap._maxFuel <= 1e-4f) return "";
                float pct = ap._currentFuelMass / ap._maxFuel * 100f;
                return $"FUEL {Mathf.Clamp(pct, 0f, 100f):0}%";
            }
            catch { return ""; }
        }

        /// <summary>第三人称鼠标飞控（类战雷）目标指示圈（2026-09-06 用户）：屏幕中心=回中基准（机头前方），
        /// 绿圈=当前 AimDir 相对相机视轴的投影——甩鼠标圈离开中心、飞机滚转+拉杆追圈；松手回中圈归心改平。
        /// 相机局部投影，与 chase 相机视差/机体在画面中的位置无关。</summary>
        /// <summary>第三人称鼠标飞控标记（2026-09-06 用户）：机头前方投影画【十字】，aim 投影画【空心圆】，
        /// 一眼看出机头与 aim 的偏差（重合=已对准）。</summary>
        internal static void DrawMouseAimMark()
        {
            try
            {
                if (!DirectFlightState.MouseFlightActive) return; // 仅 F8 鼠标操纵画 aim 圆；F9 键盘不用（2026-09-07 用户）
                Camera cm = MainCam();
                if (cm == null) return;

                // 标记均取"机头前方 200m 的世界点"投影（2026-09-06 用户）：机头十字=机头方向200m、
                // aim 圆=aim 方向200m；同向时同点重叠，偏一点即真实视差。
                const float r200 = 200f / 67.2f; // 世界压缩单位(米≈1/67.2)
                var host = DirectFlightState.Piloted;
                if (host == null || host.transform == null) return;

                // aim 200m 点：空心圆（绿；与机头接近时亮绿）
                Vector2? aimP = ProjectPoint(cm, host.transform.position + DirectFlightState.AimDir.normalized * r200);
                if (aimP.HasValue)
                {
                    CircleOutline(aimP.Value, Mathf.Max(8f, 22f), 26, 2.2f, Color.white); // 空心圆（2026-09-07 改大 + 白色）
                }

                // 机头 200m 点：十字（白亮），确认机头指向
                Vector2? noseP = ProjectPoint(cm, host.transform.position + host.transform.forward * r200);
                if (noseP.HasValue)
                {
                    Vector2 c = noseP.Value;
                    Color nCol = new Color(1f, 0.98f, 0.85f, 0.95f);
                    float a = 9f, t = 2f;
                    Seg(c - new Vector2(a, 0f), c + new Vector2(a, 0f), t, nCol);
                    Seg(c - new Vector2(0f, a), c + new Vector2(0f, a), t, nCol);
                }
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 鼠标飞控标记异常: " + e); }
        }

        /// <summary>把世界点投影并钳到屏幕边缘（目标出屏时给方向指示；含目标在相机后方时的镜像边缘）。
        /// 用相机基的归一化方位，出界时径向缩到 margin 边框圈内。2026-09-08 用户（参考 3PAC）。</summary>
        private static bool ClampToScreenEdge(Vector3 world, Camera cm, float margin, out Vector2 p)
        {
            p = Vector2.zero;
            if (cm == null) return false;
            float halfW = Screen.width * 0.5f;
            float halfH = Screen.height * 0.5f;
            float fovV = Mathf.Tan(cm.fieldOfView * 0.5f * Mathf.Deg2Rad);
            if (fovV < 0.01f) fovV = 0.01f;
            float aspect = Screen.width / Mathf.Max(1f, Screen.height);
            float hScale = halfW / (fovV * aspect);
            float vScale = halfH / fovV;

            Vector3 dir = world - cm.transform.position;
            dir.Normalize();
            float f = Vector3.Dot(dir, cm.transform.forward);
            float r = Vector3.Dot(dir, cm.transform.right);
            float u = Vector3.Dot(dir, cm.transform.up);

            float absF = Mathf.Max(1e-4f, Mathf.Abs(f));
            float ox = (r / absF) * hScale;
            float oy = (u / absF) * vScale;
            // 屏幕 y 向下：目标在上(u>0)应显示在上方(小 y) → oy 取负
            if (f < 0f) { ox = -ox; oy = -oy; } // 目标在相机后：镜像到正面同侧
            Vector2 off = new Vector2(ox, -oy);
            float nx = Mathf.Abs(ox) / Mathf.Max(1f, halfW - margin);
            float ny = Mathf.Abs(oy) / Mathf.Max(1f, halfH - margin);
            if (nx > 1f || ny > 1f)
                off /= Mathf.Max(nx, ny); // 径向缩回屏幕边缘圈
            p = new Vector2(halfW, halfH) + off;
            return true;
        }

        /// <summary>世界点 → 屏幕投影（相机 WorldToScreen）。在相机后/出屏返回 null。</summary>
        private static Vector2? ProjectPoint(Camera cm, Vector3 wp)
        {
            if (cm == null) return null;
            Vector3 sp = cm.WorldToScreenPoint(wp);
            if (sp.z <= 0.05f) return null;
            Vector2 p = new Vector2(sp.x, Screen.height - sp.y);
            if (p.x < -60f || p.x > Screen.width + 60f || p.y < -60f || p.y > Screen.height + 60f) return null;
            return p;
        }

        /// <summary>世界点 → 屏幕投影（宽松版：只剔除相机后方点，出屏仍返回坐标并夹到 ±20000，供跨屏长线用）。</summary>
        private static Vector2? ProjectPointLoose(Camera cm, Vector3 wp)
        {
            if (cm == null) return null;
            Vector3 sp = cm.WorldToScreenPoint(wp);
            if (sp.z <= 0.05f) return null;
            return new Vector2(Mathf.Clamp(sp.x, -20000f, 20000f),
                               Mathf.Clamp(Screen.height - sp.y, -20000f, 20000f));
        }

        /// <summary>世界方向 → 屏幕投影（相机局部，z 前）。出屏/朝后返回 null。</summary>
        private static Vector2? ProjectDir(Camera cm, Vector3 dir)
        {
            if (cm == null || dir.sqrMagnitude < 0.0001f) return null;
            Vector3 ld = cm.transform.InverseTransformDirection(dir.normalized);
            if (ld.z < 0.05f) return null;
            float halfFov = Mathf.Max(0.01f, cm.fieldOfView * 0.5f * Mathf.Deg2Rad);
            float fovPx = (Screen.height * 0.5f) / Mathf.Tan(halfFov);
            Vector2 m = new Vector2(Screen.width * 0.5f + ld.x / ld.z * fovPx,
                                    Screen.height * 0.5f - ld.y / ld.z * fovPx);
            if (m.x < -60f || m.x > Screen.width + 60f || m.y < -60f || m.y > Screen.height + 60f) return null;
            return m;
        }

        private static void DrawSpdAltHud(float cx, float baseY, float scale, float kts, float altFt, float? agl, float g, string ammoLabel, string thrTxt, Color thrCol)
        {
            float s = Mathf.Max(0.2f, scale);
            float w = 118f * s * 0.8f, h = 38f * s; // SPD/ALT 框宽缩到 ×0.8（2026-09-06 用户）
            float spread = 150f * s;
            Rect l = new Rect(cx - spread - w, baseY, w, h);
            Rect r = new Rect(cx + spread, baseY, w, h);
            Color col = ColGreen;
            float thick = Mathf.Max(1f, 2f * s);

            RectOutline(l, thick, col);
            RectOutline(r, thick, col);

            // 内缘箭头（SPD 向右 / ALT 向左，指向两框之间）——"船型空心"箭头
            float cyL = l.center.y, cyR = r.center.y;
            float arm = 11f * s, len = 12f * s;
            Seg(new Vector2(l.xMax, cyL - arm), new Vector2(l.xMax + len, cyL), thick, col);
            Seg(new Vector2(l.xMax, cyL + arm), new Vector2(l.xMax + len, cyL), thick, col);
            Seg(new Vector2(r.x, cyR - arm), new Vector2(r.x - len, cyR), thick, col);
            Seg(new Vector2(r.x, cyR + arm), new Vector2(r.x - len, cyR), thick, col);

            GUIStyle cap = new GUIStyle(GUI.skin.label) { fontSize = (int)(16f * s), fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
            cap.normal.textColor = col;
            GUIStyle val = new GUIStyle(GUI.skin.label) { fontSize = (int)(21f * s), fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
            val.normal.textColor = col;
            GUIStyle sub = new GUIStyle(GUI.skin.label) { fontSize = (int)(19f * s), fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
            sub.normal.textColor = col;

            GUI.Label(new Rect(l.x, baseY - 22f * s, w, 18f * s), "SPD", cap);
            GUI.Label(new Rect(r.x, baseY - 22f * s, w, 18f * s), "ALT", cap);
            GUI.Label(new Rect(l.x, baseY, w, h), $"{kts:0}", val);
            GUI.Label(new Rect(r.x, baseY, w, h), $"{altFt:0}", val);
            GUI.Label(new Rect(l.x, baseY + h + 4f * s, w, 20f * s), $"G {g:0.0}", sub);
            // 对地高度拆两行显示（标题 AGL 一行、数值一行），避免单行穿模/过挤（2026-09-06 用户）
            GUI.Label(new Rect(r.x, baseY + h + 2f * s, w, 15f * s), "AGL", cap);
            GUIStyle agv = new GUIStyle(GUI.skin.label)
            {
                fontSize = (int)(18f * s),
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter
            };
            agv.normal.textColor = col;
            GUI.Label(new Rect(r.x, baseY + h + 16f * s, w, 20f * s), agl.HasValue ? $"{agl.Value:0} ft" : "--", agv);

            // 节流阀读数（AGL 下方，2026-09-06 用户：分两行 THR 标题 + 数值，配色同节流状态）
            if (!string.IsNullOrEmpty(thrTxt))
            {
                GUIStyle th = new GUIStyle(GUI.skin.label)
                {
                    fontSize = (int)(16f * s),
                    fontStyle = FontStyle.Bold,
                    alignment = TextAnchor.MiddleCenter
                };
                th.normal.textColor = thrCol;
                GUI.Label(new Rect(r.x, baseY + h + 38f * s, w, 15f * s), "THR", th);
                GUIStyle tv = new GUIStyle(GUI.skin.label)
                {
                    fontSize = (int)(18f * s),
                    fontStyle = FontStyle.Bold,
                    alignment = TextAnchor.MiddleCenter
                };
                tv.normal.textColor = thrCol;
                GUI.Label(new Rect(r.x, baseY + h + 52f * s, w, 20f * s), thrTxt, tv);
            }

            // 当前选择弹药显示在 G 数下方（左框；2026-09-06 用户：字号放大到与 G 一样、加宽单行不换行）
            if (!string.IsNullOrEmpty(ammoLabel))
            {
                GUIStyle am = new GUIStyle(GUI.skin.label)
                {
                    fontSize = (int)Mathf.Max(10f, 19f * s), // 与 G 数同号（sub 19s）
                    fontStyle = FontStyle.Bold,
                    alignment = TextAnchor.MiddleCenter,
                    wordWrap = false
                };
                am.normal.textColor = col;
                float aw = Mathf.Max(w, 260f * s); // 加宽画布，避免放大后换行/截断
                GUI.Label(new Rect(l.center.x - aw * 0.5f, baseY + h + 26f * s, aw, 22f * s), ammoLabel, am);
            }
        }

        /// <summary>线条状航向罗盘（参考 3PAC InstrumentHud.DrawHeadingTape）：刻度随航向左右移动，
        /// 每 30° 主刻度标注（0/90/180/270 显示 N/E/S/W，其余显示度数），中心固定标记 + 下方当前三位数读数。
        /// hMul=航向带纵向高度倍率（HUD 1.1 / HMD 1.4，2026-09-06 用户）。</summary>
        private static void DrawHeadingTape(float cx, float topY, float heading, float s, float hMul = 1f)
        {
            Color col = ColGreen;
            float h = 18f * s * hMul;        // 刻度带高度
            const float span = 60f;         // 可视半角（度）
            float pxDeg = 3.2f * s;         // 每度像素
            float th = Mathf.Max(1f, 1.6f * s);
            float cur = ((heading % 360f) + 360f) % 360f;
            topY = Mathf.Max(6f, topY);

            // 主刻度标注（画在带上方）
            GUIStyle lab = new GUIStyle(GUI.skin.label)
            {
                fontSize = (int)Mathf.Max(8f, 12f * s),
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter
            };
            lab.normal.textColor = col;
            GUIStyle num = new GUIStyle(GUI.skin.label)
            {
                fontSize = (int)Mathf.Max(9f, 13f * s),
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter
            };
            num.normal.textColor = Color.white;

            int first = Mathf.FloorToInt((cur - span) / 10f) * 10;
            for (int h0 = first; h0 <= (int)(cur + span) + 10; h0 += 10)
            {
                float deg = ((h0 % 360) + 360) % 360;
                float d = Mathf.DeltaAngle(cur, deg);
                if (Mathf.Abs(d) > span) continue;
                // 主刻度 = 30° 的倍数（含 360≈0）
                float m30 = deg >= 358.5f ? 0f : deg;
                bool major = Mathf.Abs(m30 - Mathf.Round(m30 / 30f) * 30f) < 0.5f;
                float x = cx + d * pxDeg;
                float tickH = (major ? 13f : 7f) * s * hMul;
                Color c = major ? col : new Color(0.45f, 1f, 0.55f, 0.7f);
                Seg(new Vector2(x, topY + h - tickH), new Vector2(x, topY + h), th, c);
                if (major)
                {
                    string txt;
                    if (Mathf.Abs(deg - 0f) < 0.5f || Mathf.Abs(deg - 360f) < 0.5f) txt = "N";
                    else if (Mathf.Abs(deg - 90f) < 0.5f) txt = "E";
                    else if (Mathf.Abs(deg - 180f) < 0.5f) txt = "S";
                    else if (Mathf.Abs(deg - 270f) < 0.5f) txt = "W";
                    else txt = Mathf.RoundToInt(deg).ToString();
                    GUI.Label(new Rect(x - 30f * s, Mathf.Max(1f, topY - 16f * s), 60f * s, 14f * s), txt, lab);
                }
            }

            // 中心固定标记（基准）+ 下方当前航向
            float cy = topY + h;
            Seg(new Vector2(cx, cy), new Vector2(cx, cy + 4f * s * hMul), Mathf.Max(1f, 2f * s), Color.white);
            GUI.Label(new Rect(cx - 70f * s, cy + 2f, 140f * s, 18f * s),
                Mathf.RoundToInt(cur).ToString("000"), num);
        }

        /// <summary>姿态仪(ADI)：俯仰梯仅随 pitch 上下平移、横线保持水平不随 roll 滚转（滚转由矢量标体现）。
        /// 2026-09-06：去外圈；线细；宽 ×1.5 / 高 ×2.4；无中心符号；每 10° 两端角度字（无 +/-）。
        /// 2026-09-06 追加：主刻度之间 +5/15/25/35°… 短细横线（不标注）；每条横线中央留缺口（约矢量标宽，不压 FPM）；
        /// 俯仰符号修正（上仰→地平线下移）。</summary>
        private static float AdiClipHalf(float fovK)
        {
            return 44f * (0.96f * fovK) * 1.15f * 2.4f; // 与 DrawAdi 内 clipY 同式（scale=0.96×fovK，ah=2.4）
        }

        private static void DrawAdi(Vector2 c, float scale, float pitchDeg)
        {
            float s = Mathf.Max(0.25f, scale);

            // 俯仰读数方向（2026-09-06 用户纠偏）：上仰应显示为 +（如 10）且地平线下移 —— 把读数改为"上仰为正"，
            // 但**不**反转轴线方向（原先 ly=(pitch-d) 的反轴是错的；此前读数 -10 是读值符号问题）。
            pitchDeg = -pitchDeg;
            // ±90 上下界折返：做筋斗(loop)过顶/过底时读值从 +90/-90 折返循环，俯仰梯不因越界丢画面
            if (pitchDeg > 90f) pitchDeg = 180f - pitchDeg;
            else if (pitchDeg < -90f) pitchDeg = -180f - pitchDeg;

            const float aw = 1.5f; // 宽向倍率
            const float ah = 2.4f; // 高向倍率
            Color col = ColGreen;
            float thickLine = Mathf.Max(1f, 1.1f * s);      // 俯仰主刻度线（细）
            float thickMinor = Mathf.Max(0.6f, 0.6f * s);    // 次级刻度线（更细）

            float ppd = 5f * s * ah;          // 俯仰→像素（纵向 ×2.4）
            float clipY = 44f * s * 1.15f * ah; // 纵向可见裁剪随高度放大（去外圈后不再按圆裁剪）
            float cut = 11f * s;              // 横线中央缺口半宽（≈矢量标中心宽度，2026-09-06 用户）

            GUIStyle deg = new GUIStyle(GUI.skin.label)
            {
                fontSize = (int)Mathf.Max(9f, 11f * s),
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter
            };
            deg.normal.textColor = new Color(0.6f, 1f, 0.65f, 0.95f);
            float pad = 11f * s;              // 字到线端间隙（加长线后加大，避免数字压线，2026-09-06 用户）
            float lw = 44f * s, lh = 15f * s; // 字矩形

            // 次级刻度（±5/15/25…85° 在主刻度之间，±90 内补全）：更细、不标注；长度 ×3（2026-09-06 用户）
            Color minorCol = new Color(0.5f, 1f, 0.6f, 0.55f);
            float minorHw = 60f * s;
            for (int b = -90; b <= 80; b += 10)
            {
                int dm = b + 5;
                float ly = (pitchDeg - dm) * ppd;
                if (Mathf.Abs(ly) > clipY) continue;
                float y = c.y + ly;
                if (minorHw > cut + 1f)
                {
                    Seg(new Vector2(c.x - minorHw, y), new Vector2(c.x - cut, y), thickMinor, minorCol);
                    Seg(new Vector2(c.x + cut, y), new Vector2(c.x + minorHw, y), thickMinor, minorCol);
                }
            }

            // 主刻度 -90°..+90°（每 10°；±90 上下界，做筋斗时折返循环）：横线水平、按 pitch 上下平移；
            // 0° 地平线加宽加亮；10° 刻度长 ×1.5（2026-09-06 用户）；线中央留缺口不压 FPM
            for (int d = -90; d <= 90; d += 10)
            {
                float ly = (pitchDeg - d) * ppd; // 上仰(+读数)→地平线下移
                if (Mathf.Abs(ly) > clipY) continue;
                float hw = (d == 0 ? 46f : 39f) * s * aw; // 非 0 刻度 = 26×1.5=39
                float y = c.y + ly;
                Color lc = d == 0 ? col : new Color(0.5f, 1f, 0.6f, 0.85f);
                if (hw > cut + 1f)
                {
                    Seg(new Vector2(c.x - hw, y), new Vector2(c.x - cut, y), thickLine, lc);
                    Seg(new Vector2(c.x + cut, y), new Vector2(c.x + hw, y), thickLine, lc);
                }
                else
                {
                    Seg(new Vector2(c.x - hw, y), new Vector2(c.x + hw, y), thickLine, lc);
                }

                // 非 0°：左右两端外侧写角度
                if (d != 0)
                {
                    string txt = d.ToString(); // 不带 +/- 前缀（2026-09-06 用户：数字标识不要符号）
                    float lxC = c.x - hw - pad; // 左字中心
                    float rxC = c.x + hw + pad; // 右字中心
                    GUI.Label(new Rect(lxC - lw * 0.5f, y - lh * 0.5f, lw, lh), txt, deg);
                    GUI.Label(new Rect(rxC - lw * 0.5f, y - lh * 0.5f, lw, lh), txt, deg);
                }
            }
        }

        // ---- 符号绘制 ----

        private static void DrawContact(Vector2 sp, bool enemy, bool air, bool missile)
        {
            // 敌方导弹（2026-09-06 用户）：红色菱形 + 中央 M（无论空中/水面，优先导弹）
            if (missile && enemy)
            {
                Diamond(sp, 24f, 2.2f, ColRed);
                LetterM(sp);
                return;
            }
            if (air)
            {
                if (enemy) Diamond(sp, 24f, 2f, ColYellow);          // 敌空：黄空心菱形
                else CircleOutline(sp, 13f, 18, 2f, ColGreen);        // 友/中立空：绿空心圆
            }
            else
            {
                X(sp, 22f, 2.5f, enemy ? ColYellow : ColGreen);       // 水面：叉（黄/绿按敌我）
            }
        }

        /// <summary>导弹图元中央写白色粗体 M。</summary>
        private static void LetterM(Vector2 c)
        {
            GUIStyle ms = new GUIStyle(GUI.skin.label)
            {
                fontSize = 16,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter
            };
            ms.normal.textColor = Color.white;
            GUI.Label(new Rect(c.x - 20f, c.y - 14f, 40f, 28f), "M", ms);
        }

        private static void DrawLockMark(Vector2? sp)
        {
            if (sp == null) return;
            Vector2 c = sp.Value;
            float half = 18f;
            ObjectBase host = DirectFlightState.Piloted;
            ObjectBase tgt = DirectFlightState.Locked;
            Rect r = new Rect(c.x - half, c.y - half, half * 2f, half * 2f);

            // 可射击性：拦截解算每秒采样（2026-09-06 用户改）——允许发射=静态实线方框；不允许=方框+叉闪烁
            bool fireable = false;
            if (host != null && host.transform != null && tgt != null && tgt.transform != null)
            {
                try { fireable = DirectFlightWeapons.LockCanFire(host); } catch { }
            }
            if (fireable)
            {
                RectOutline(r, 2.5f, ColGreen);   // 允许发射：方框（不闪）
            }
            else
            {
                bool on = ((int)(Time.unscaledTime / 0.5f)) % 2 == 0;
                Color blinkCol = on ? ColGreen : new Color(0.3f, 1f, 0.4f, 0.22f);
                RectOutline(r, 2.5f, blinkCol);
                X(c, 24f, 2f, blinkCol);          // 不允许发射：方框+叉 一起闪烁
            }

            // 锁定信息（2026-09-06 用户）：框上方=单位名，框下方=距离 nm（斜距，3PAC 同款换算）
            if (host == null || host.transform == null || tgt == null || tgt.transform == null) return;

            GUIStyle lt = new GUIStyle(GUI.skin.label)
            {
                fontSize = 13,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter
            };
            lt.normal.textColor = Color.white;
            float w = 340f;
            string name = Name(tgt);
            GUI.Label(new Rect(c.x - w * 0.5f, c.y - half - 24f, w, 18f), name, lt);

            // 斜距 nm：3PAC 同款 Vector3.Distance×67.200066/1852（世界坐标是压缩单位≈67.2m/单位，勿当米/1852）
            float nm = DirectFlightGeo.UnityToNm(Vector3.Distance(tgt.transform.position, host.transform.position));
            GUIStyle dt = new GUIStyle(GUI.skin.label)
            {
                fontSize = 13,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter
            };
            dt.normal.textColor = ColGreen;
            GUI.Label(new Rect(c.x - w * 0.5f, c.y + half + 6f, w, 18f), nm.ToString("0.0") + " nm", dt);
        }

        /// <summary>对地弹药锁定框（2026-09-07 用户）：大一圈白色方框 + 白色十字**臂连方框、中间挖空**（从每边中点伸入到中心孔边缘）。</summary>
        private static void DrawGroundDesignatorMark(Vector2? sp)
        {
            if (sp == null) return;
            Vector2 c = sp.Value;
            const float half = 24f;          // 比通用锁定框(18)大一圈
            const float hole = 7f;           // 中心挖空半径（十字中间留空）
            Rect r = new Rect(c.x - half, c.y - half, half * 2f, half * 2f);
            RectOutline(r, 2.5f, Color.white);
            // 十字臂连接方框、内端到中心孔边缘为止
            Seg(new Vector2(c.x, c.y - half), new Vector2(c.x, c.y - hole), 2.5f, Color.white);
            Seg(new Vector2(c.x, c.y + half), new Vector2(c.x, c.y + hole), 2.5f, Color.white);
            Seg(new Vector2(c.x - half, c.y), new Vector2(c.x - hole, c.y), 2.5f, Color.white);
            Seg(new Vector2(c.x + half, c.y), new Vector2(c.x + hole, c.y), 2.5f, Color.white);
        }

        /// <summary>带黑色描边的文本（2026-09-07 用户：HUD 白色字体加黑描边）。在四周偏移处先画黑字垫底，再叠主色字。</summary>
        private static void LabelOutlined(Rect rect, string text, GUIStyle style, Color stroke, int off = 2)
        {
            GUIStyle bg = new GUIStyle(style);
            var state = bg.normal;
            state.textColor = stroke;
            for (int dx = -off; dx <= off; dx++)
            {
                for (int dy = -off; dy <= off; dy++)
                {
                    if (dx == 0 && dy == 0) continue;
                    GUI.Label(new Rect(rect.x + dx, rect.y + dy, rect.width, rect.height), text, bg);
                }
            }
            GUI.Label(rect, text, style);
        }

        /// <summary>左下角攻角限制器状态：AOA L ON（绿）/ AOA L OFF（红，2026-09-10 用户"关闭时为红色"）。</summary>
        internal static void DrawAoaLimiterTag()
        {
            try
            {
                if (!DirectFlightState.IsActive) return;
                // 攻角限制器是气动模型的一部分（ApplyAoaLimiter 在气动模拟关闭时直接早退）→
                // 关掉《气动模拟》时这个标签没有意义，不显示（2026-09-12 用户："只有开启气动模拟时…"）
                if (!DirectFlightConfig.Loaded.AeroSimEnabled) return;
                if (!DirectFlightConfig.Loaded.AoaLimiterEnabled) return;
                bool on = DirectFlightPilot.AoaLimiterOn;
                var st = new GUIStyle(GUI.skin.label);
                st.fontSize = 26;
                st.fontStyle = FontStyle.Bold;
                st.normal.textColor = on ? new Color(0.3f, 1f, 0.35f) : new Color(1f, 0.25f, 0.2f);
                LabelOutlined(new Rect(18f, Screen.height - 46f, 320f, 32f),
                    on ? "AOA L ON" : "AOA L OFF", st, Color.black, 2);
            }
            catch { }
        }

        // ---- 图元（IMGUI：用 1×1 白纹理 tint 成线段） ----

        private static readonly Color OutlineLine = new Color(0.005f, 0.075f, 0.025f, 0.92f);
        private static readonly Color OutlineText = new Color(0.005f, 0.06f, 0.02f, 0.95f);

        private static void SegRaw(Vector2 a, Vector2 b, float thick, Color col)
        {
            Vector2 d = b - a;
            float len = d.magnitude;
            if (len < 0.01f) return;
            Color prev = GUI.color;
            GUI.color = col;
            Vector2 c = (a + b) * 0.5f;
            float ang = Mathf.Atan2(d.y, d.x) * Mathf.Rad2Deg;
            Matrix4x4 old = GUI.matrix;
            GUIUtility.RotateAroundPivot(ang, c);
            GUI.DrawTexture(new Rect(c.x - len * 0.5f, c.y - thick * 0.5f, len, thick), LineTex(), ScaleMode.StretchToFill);
            GUI.matrix = old;
            GUI.color = prev;
        }

        private static void Seg(Vector2 a, Vector2 b, float thick, Color col)
        {
            // 主 HUD（目标框/锁定/Focus）不描边；描边只给绿色直升机光学 UI
            SegRaw(a, b, thick, col);
        }

        private static void RectOutline(Rect r, float thick, Color col)
        {
            Vector2 tl = new Vector2(r.x, r.y), tr = new Vector2(r.xMax, r.y);
            Vector2 bl = new Vector2(r.x, r.yMax), br = new Vector2(r.xMax, r.yMax);
            Seg(tl, tr, thick, col); Seg(tr, br, thick, col);
            Seg(br, bl, thick, col); Seg(bl, tl, thick, col);
        }

        private static void Text(Vector2 c, string s, Color col, int size, TextAnchor anchor)
        {
            var st = new GUIStyle(GUI.skin.label)
            {
                fontSize = Mathf.Max(8, size),
                alignment = anchor
            };
            st.normal.textColor = col;
            var stOut = new GUIStyle(st);
            stOut.normal.textColor = OutlineText;
            Rect r = new Rect(c.x - 120f, c.y - 12f, 240f, 24f);
            GUI.Label(r, s, st);
        }

        private static void Diamond(Vector2 c, float size, float thick, Color col)
        {
            float h = size * 0.5f;
            Vector2 n = new Vector2(c.x, c.y - h), e = new Vector2(c.x + h, c.y);
            Vector2 s = new Vector2(c.x, c.y + h), w = new Vector2(c.x - h, c.y);
            Seg(n, e, thick, col); Seg(e, s, thick, col); Seg(s, w, thick, col); Seg(w, n, thick, col);
        }

        private static void X(Vector2 c, float size, float thick, Color col)
        {
            float h = size * 0.5f;
            Seg(c - new Vector2(h, h), c + new Vector2(h, h), thick, col);
            Seg(c - new Vector2(h, -h), c + new Vector2(h, -h), thick, col);
        }

        /// <summary>空心齿轮状圆（2026-09-06 用户：解算容错圆）：细环 + 外缘**细线齿**（径向短线），中心空心。</summary>
        private static void GearRing(Vector2 c, float rOut, int teeth, float thick, Color col)
        {
            // 主体细环（齿根）
            float rBase = rOut * 0.9f;
            CircleOutline(c, rBase, Mathf.Max(24, teeth * 3), Mathf.Max(1f, thick * 0.5f), col);
            // 齿 = 细径向短线（外圈齿尖），不改宽齿
            for (int i = 0; i < teeth; i++)
            {
                float a = Mathf.PI * 2f * i / teeth;
                Vector2 p0 = c + new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * rBase;
                Vector2 p1 = c + new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * rOut;
                Seg(p0, p1, thick, col);
            }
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

        // ---- 世界→屏幕投影 ----

        private static Vector2? Project(Vector3 world)
        {
            try
            {
                Camera cam = MainCam();
                if (cam == null) return null;
                Vector3 sp = cam.WorldToScreenPoint(world);
                if (sp.z < 0f) return null; // 相机背后
                return new Vector2(sp.x, Screen.height - sp.y);
            }
            catch { return null; }
        }

        /// <summary>Focus 标记（2026-12-06 用户定稿）：
        ///   - 红色 1:2 横向细框 = Focus（图6）；
        ///   - 动目标锁定：外框内十字（图7）；
        ///   - 激光照射：中心小同比例框（图7）；
        ///   - 光学视角另叠绿色目标框 + 内切圆（图3/图4）。</summary>
        internal static void DrawFocusMark()
        {
            try
            {
                if (!DirectFlightState.IsActive || !DirectFlightFocus.Valid) return;
                if (DirectFlightState.Heli == null && !DirectFlightFocus.OpticalActive) return;
                float s = Mathf.Max(0.6f, Screen.height / 1080f);
                Color green = new Color(0.2f, 1f, 0.3f, 0.95f);
                Color red = new Color(1f, 0.25f, 0.25f, 0.95f);
                float thick = Mathf.Max(1.2f, 1.7f * s);

                bool optical = DirectFlightFocus.OpticalActive;
                ObjectBase unit = DirectFlightFocus.Unit;
                Vector3 world = DirectFlightFocus.WorldPos;
                Vector2? sp = unit != null && unit.transform != null
                    ? Project(unit.transform.position)
                    : Project(world);
                if (sp == null) return;
                Vector2 c = sp.Value;
                Camera cam = MainCam();
                ObjectBase host = DirectFlightState.Piloted;
                float distU = host != null ? Vector3.Distance(host.transform.position, world) : 1f;
                float focal = cam != null
                    ? Screen.height / (2f * Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad))
                    : Screen.height;

                // 光学视角的动目标锁定：绿色目标框 + 内切圆（图3/图4），仅作目标本体框；
                // 红色 Focus 框/十字/激光框仍照画（图6/图7）。
                if (optical && DirectFlightFocus.Mode == FocusMode.MovingTarget && unit != null)
                {
                    float lenU = 0f;
                    try { if (unit._obp != null) lenU = unit._obp._length * 0.0148809375f; } catch { }
                    float size = lenU > 0.001f
                        ? Mathf.Clamp(lenU * 1.6f / Mathf.Max(0.01f, distU) * focal, 16f, 240f)
                        : Mathf.Clamp(40f * s, 16f, 240f);
                    float half = size * 0.5f;
                    RectOutline(new Rect(c.x - half, c.y - half, size, size), thick, green);
                    CircleOutline(c, half, 28, thick, green);
                    float distM = distU * Mathf.Max(1f, DirectFlightGeo.MeterPerUnit);
                    Text(new Vector2(c.x, c.y + half + 16f * s), distM.ToString("0") + " m", green,
                        Mathf.Clamp(Mathf.RoundToInt(15f * s), 9, 22), TextAnchor.MiddleCenter);
                }

                // 光学镜头里不显示红色 Focus 框（2026-12-06 用户）；第三人称保留
                if (!optical)
                {
                    // 红色 Focus 框（图6）：有绑定单位时按目标视大小给高度，宽=2×高；固定点用固定尺寸
                    float hh = 13f * s, hw = 26f * s;
                    if (unit != null)
                    {
                        float lenU = 0f;
                        try { if (unit._obp != null) lenU = unit._obp._length * 0.0148809375f; } catch { }
                        float targetH = lenU > 0.001f
                            ? Mathf.Clamp(lenU * 1.6f / Mathf.Max(0.01f, distU) * focal, 24f, 360f)
                            : 52f * s;
                        hh = targetH * 0.5f;
                        hw = targetH; // 2:1
                    }
                    RectOutline(new Rect(c.x - hw, c.y - hh, hw * 2f, hh * 2f), thick, red);

                    // 激光照射：中心小同比例框（图7）
                    bool laser = DirectFlightWeapons.IsCurrentLaserGuided();
                    float lw = hw * 0.28f, lh = hh * 0.28f;
                    if (laser)
                        RectOutline(new Rect(c.x - lw, c.y - lh, lw * 2f, lh * 2f), thick, red);

                    // 动目标：外框内空心十字（四臂内缩、中心留缺口；不连成整条线）
                    if (DirectFlightFocus.Mode == FocusMode.MovingTarget)
                    {
                        float pad = 3f * s;
                        float cgapX = laser ? lw + 3f * s : 5f * s;
                        float cgapY = laser ? lh + 3f * s : 5f * s;
                        Seg(new Vector2(c.x - hw + pad, c.y), new Vector2(c.x - cgapX, c.y), thick, red);
                        Seg(new Vector2(c.x + cgapX, c.y), new Vector2(c.x + hw - pad, c.y), thick, red);
                        Seg(new Vector2(c.x, c.y - hh + pad), new Vector2(c.x, c.y - cgapY), thick, red);
                        Seg(new Vector2(c.x, c.y + cgapY), new Vector2(c.x, c.y + hh - pad), thick, red);
                    }
                }
            }
            catch { }
        }

        private static Vector2? Project(ObjectBase o)
        {
            try
            {
                Camera cam = MainCam();
                if (cam == null) return null;
                Vector3 p = o.transform.position;
                Vector3 sp = cam.WorldToScreenPoint(p);
                if (sp.z < 0f) return null; // 在相机背后
                return new Vector2(sp.x, Screen.height - sp.y);
            }
            catch { return null; }
        }

        internal static Camera MainCam()
        {
            try
            {
                var cm = Singleton<CameraManager>.Instance;
                if (cm != null && cm.getCurrentCamera() != null)
                {
                    var c = cm.getCurrentCamera().getCamera();
                    if (c != null) return c;
                }
            }
            catch { }
            return Camera.main;
        }

        // ---- 数据 ----

        /// <summary>宿主被"任意传感器"探测到的目标（反射读 _obp._sensorSystems 各 SensorSystem 的 _detectedObjects，跨传感器去重）。
        /// radarOnly=true 时只收"雷达类"传感器(SensorSystemRadar 系)的接触，排除目视/红外等源（2026-09-07 循环锁定用）。
        /// 显示条件：被任意传感器探测（用户 2026-09-05）。</summary>
        internal static List<ObjectBase> GetSensorContacts(ObjectBase host, bool radarOnly = false)
        {
            var res = new List<ObjectBase>();
            try
            {
                if (_obpField == null) _obpField = AccessTools.Field(typeof(ObjectBase), "_obp");
                if (_obpField == null) return res;
                object obp = _obpField.GetValue(host);
                if (obp == null) return res;
                if (_sensorField == null) _sensorField = AccessTools.Field(obp.GetType(), "_sensorSystems");
                if (_sensorField == null) return res;
                IEnumerable systems = _sensorField.GetValue(obp) as IEnumerable;
                if (systems == null) return res;
                foreach (object sys in systems)
                {
                    if (sys == null) continue;
                    if (radarOnly && !IsRadarSensor(sys)) continue; // 只收雷达源
                    if (_detectedField == null) _detectedField = AccessTools.Field(sys.GetType(), "_detectedObjects");
                    if (_detectedField == null) continue;
                    IEnumerable det = _detectedField.GetValue(sys) as IEnumerable;
                    if (det == null) continue;
                    foreach (object o in det)
                    {
                        if (!(o is ObjectBase ob)) continue;
                        bool dup = false;
                        for (int i = 0; i < res.Count; i++)
                            if (ReferenceEquals(res[i], ob)) { dup = true; break; }
                        if (!dup) res.Add(ob);
                    }
                }
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 读传感器探测目标异常: " + e);
            }
            return res;
        }

        /// <summary>宿主是否有**搜索雷达**（不是任意火控雷达）。供循环锁定选源：
        /// 有搜索雷达只切雷达源；没有搜索雷达（包括"只有火控雷达"的飞机）退到视觉/光电/红外接触，
        /// 与完全没有雷达的飞机同口径（用户 2026-11-09）。
        ///
        /// 判据用 `_obp._airSearchRadars`：原版 T 键/ToggleAirSearchRadars 用的就是这张表；
        /// 只有火控雷达（FireControl）的飞机这张表为空，但 `_sensorSystems` 里仍有 SensorSystemRadar，
        /// 旧实现 `IsRadarSensor` 会误判为"有雷达"，导致目视目标永远进不了锁定候选。</summary>
        internal static bool HostHasRadarSensor(ObjectBase host)
        {
            try
            {
                if (host == null || host._obp == null) return false;
                var airSearch = host._obp._airSearchRadars;
                return airSearch != null && airSearch.Count > 0;
            }
            catch { return false; }
        }

        /// <summary>是否"雷达类"传感器：运行时类名含 Radar（SensorSystemRadar 及其子类）。循环锁定限雷达源用（2026-09-07）。</summary>
        private static bool IsRadarSensor(object sys)
        {
            try
            {
                if (sys == null) return false;
                return sys.GetType().Name.IndexOf("Radar", StringComparison.Ordinal) >= 0;
            }
            catch { return false; }
        }

        internal static bool IsHostileTo(ObjectBase a, ObjectBase b)
        {
            try
            {
                if (a == null || b == null) return false;
                if (a._taskforce == null || b._taskforce == null) return false;
                return a._taskforce.RelationshipTo(b._taskforce) == RelationsState.Hostile;
            }
            catch { return false; }
        }

        internal static bool IsAir(ObjectBase o)
        {
            try { return o != null && o.isAirTarget(); }
            catch { return false; }
        }

        /// <summary>是否导弹（沿运行时类型继承链查类名含 "Missile"，避免编译期依赖具体导弹子类）。</summary>
        private static bool IsMissile(ObjectBase o)
        {
            if (o == null) return false;
            try
            {
                for (Type t = o.GetType(); t != null; t = t.BaseType)
                    if (t.Name.IndexOf("Missile", StringComparison.Ordinal) >= 0) return true;
                return false;
            }
            catch { return false; }
        }

        private static string Name(ObjectBase o)
        {
            try { return o.DisplayNameShort; }
            catch { return "?"; }
        }
    }
}
