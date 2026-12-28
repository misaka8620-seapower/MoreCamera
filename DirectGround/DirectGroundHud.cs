using System;
using SeaPower;
using UnityEngine;

namespace DirectGroundMod
{
    /// <summary>HUD：准星、浅黄色炮口指向、雷达/锁定、底部弹药条、状态。</summary>
    internal static class DirectGroundHud
    {
        private static Texture2D _white;
        private static Texture2D _circle;
        private static GUIStyle _text;
        private static GUIStyle _small;

        private struct RadarTrace
        {
            public ObjectBase Obj;
            public Vector2 Pos;
            public float Radius;
        }
        private static readonly System.Collections.Generic.List<RadarTrace> _radarTraces =
            new System.Collections.Generic.List<RadarTrace>();
        private static readonly System.Collections.Generic.List<Missile> _hostMissiles =
            new System.Collections.Generic.List<Missile>();

        private static readonly Color Yellow = new Color(1f, 0.93f, 0.55f, 0.95f);
        private static readonly Color Green = new Color(0.3f, 1f, 0.4f, 0.95f);
        private static readonly Color Red = new Color(1f, 0.35f, 0.3f, 0.95f);
        private static readonly Color White = new Color(0.95f, 0.96f, 0.97f, 0.95f);
        private static readonly Color Dim = new Color(0.75f, 0.78f, 0.8f, 0.55f);

        private static void Ensure()
        {
            if (_white == null)
            {
                _white = new Texture2D(1, 1);
                _white.SetPixel(0, 0, Color.white);
                _white.Apply();
            }
            if (_text == null) _text = new GUIStyle(GUI.skin.label) { fontSize = 15, alignment = TextAnchor.MiddleCenter };
            if (_small == null) _small = new GUIStyle(GUI.skin.label) { fontSize = 12, alignment = TextAnchor.MiddleLeft };
            if (_circle == null)
            {
                const int N = 128;
                _circle = new Texture2D(N, N, TextureFormat.RGBA32, false);
                float rc = (N - 1) * 0.5f;
                for (int y = 0; y < N; y++)
                    for (int x = 0; x < N; x++)
                    {
                        float d = Mathf.Sqrt((x - rc) * (x - rc) + (y - rc) * (y - rc));
                        float a = Mathf.Clamp01(rc - d + 0.5f);
                        _circle.SetPixel(x, y, new Color(1f, 1f, 1f, a));
                    }
                _circle.Apply();
            }
            if (_lineTex == null)
            {
                const int H = 8;
                _lineTex = new Texture2D(1, H, TextureFormat.RGBA32, false);
                _lineTex.wrapMode = TextureWrapMode.Clamp;
                _lineTex.filterMode = FilterMode.Bilinear;
                float[] a = { 0.08f, 0.30f, 0.70f, 1f, 1f, 0.70f, 0.30f, 0.08f };
                for (int y = 0; y < H; y++) _lineTex.SetPixel(0, y, new Color(1f, 1f, 1f, a[y]));
                _lineTex.Apply();
            }
        }

        private static Texture2D _lineTex;

        internal static void Draw()
        {
            if (!DirectGroundState.IsActive || !DirectGroundState.HudEnabled || DirectGroundState.ShowPanel) return;
            if (Event.current == null || Event.current.type != EventType.Repaint) return;
            try
            {
                Ensure();
                if (DirectGroundMissiles.ViewActive) { DrawMissileViewHud(); return; }
                // 雷达图视角：整页雷达界面（PPI + 目标列表 + 高度-方位角 + 操控/火控面板）
                if (DirectGroundState.RadarViewOpen) { DrawRadarPage(); DrawMessage(); return; }
                DrawStatus();
                // 炮镜分划先画，AIM/炮管圈后画 → AIM 图层压在炮镜分划之上
                DrawScopeReticle();
                DrawAimAndTurrets();
                DrawScopeRange();
                DrawContacts();
                DrawLock();
                DrawMissileLock();
                DrawRadarPanel();
                DrawAmmoBar();
                DrawMessage();
            }
            catch (Exception e) { DirectGroundDebug.Warn("HUD 异常: " + e.Message); }
        }

        private static void DrawStatus()
        {
            var h = DirectGroundState.Host;
            if (h == null) return;
            float kmh = Mathf.Abs(h._velocityInKnots) * 1.852f;
            string s1 = string.Format(DirectGroundUiText.T("hud_speed"), kmh.ToString("0"));
            string s2 = string.Format(DirectGroundUiText.T("hud_damage"), h._landUnitOverallDamage.ToString("0"));
            Label(new Rect(18, 18, 260, 22), s1, White, 15, TextAnchor.MiddleLeft);
            Label(new Rect(18, 42, 260, 22), s2, White, 15, TextAnchor.MiddleLeft);
            if (DirectGroundState.HasSight)
            {
                string r = string.Format(DirectGroundUiText.T("hud_range"), DirectGroundState.SightRangeMeters.ToString("0"))
                           + "  " + string.Format(DirectGroundUiText.T("hud_mil"), DirectGroundWeapons.LastMil.ToString("0.0"));
                Label(new Rect(18, 66, 380, 22), r, Green, 15, TextAnchor.MiddleLeft);
            }
            else
            {
                Label(new Rect(18, 66, 300, 22), DirectGroundUiText.T("hud_range_zero"), Dim, 15, TextAnchor.MiddleLeft);
            }
            if (DirectGroundState.ScopeOpen)
            {
                string z = string.Format(DirectGroundUiText.T("hud_zoom"), DirectGroundState.ScopeZoom.ToString("0.#"));
                Label(new Rect(18, 90, 300, 22), z, White, 15, TextAnchor.MiddleLeft);
            }
            var g = DirectGroundWeapons.Main;
            if (g != null)
            {
                Label(new Rect(18, 114, 360, 22), DirectGroundUiText.T("hud_main") + " " + g.Name, Dim, 13, TextAnchor.MiddleLeft);
            }
        }

        private static void DrawAimAndTurrets()
        {
            // AIM：白圈（视觉中心= AIM，炮镜内也画）
            Vector3 aimOrigin = DirectGroundState.ScopeOpen && DirectGroundWeapons.Main != null
                ? DirectGroundWeapons.MainMuzzle
                : (DirectGroundCamera.MainCam != null ? DirectGroundCamera.MainCam.transform.position : Vector3.zero);
            Vector2 aimSp;
            if (DirectGroundAim.Project(aimOrigin + DirectGroundAim.AimDir.normalized * 600f, out aimSp))
            {
                // 主武器装填中（Gun/CIWS/导弹发射器）：白圈换红圈 + 绿色顺时针进度弧
                var reloadWs = DirectGroundWeapons.MainReloadingSystem();
                if (reloadWs != null)
                {
                    float prog = DirectGroundWeapons.ReloadProgress(reloadWs);
                    DrawCircle(aimSp, 22f, Red, 2.2f);
                    DrawArc(aimSp, 27f, 90f, -360f * Mathf.Clamp01(prog), Green, 3f);
                }
                else
                {
                    DrawCircle(aimSp, Mathf.Max(8f, 22f), White, 2.2f);
                }
            }

            // 浅黄色小圆 = 主武器实际指向
            var main = DirectGroundWeapons.Main;
            if (main != null)
            {
                Vector3 fwd = DirectGroundWeapons.ForwardOf(main);
                Vector3 muzzle = DirectGroundWeapons.MuzzleOf(main);
                Vector2 sp;
                if (DirectGroundAim.Project(muzzle + fwd.normalized * (1000f * DirectGroundState.MetersToUnit), out sp))
                    DrawCircle(sp, 7f, Yellow, 1.6f);
            }
        }

        // ---------------- 导弹导引头视角 HUD ----------------
        private static void DrawMissileViewHud()
        {
            Vector2 center = new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);

            // 当前目标位置：中空 X
            Vector3 tp = DirectGroundMissiles.DesignatedUnit != null && !DirectGroundMissiles.DesignatedUnit.IsDestroyed
                ? DirectGroundMissiles.DesignatedUnit.transform.position
                : DirectGroundMissiles.DesignatedPos;
            Vector2 sp;
            bool onScreen = DirectGroundAim.Project(tp, out sp);
            if (onScreen)
            {
                DrawHollowX(sp, 7f, 16f, Yellow, 2.2f);
            }

            // AIM 点：锁定状态与目标点重合；解锁后回到屏幕中心（球头轴）
            Vector2 aimPos = center;
            if (DirectGroundMissiles.AimLocked && onScreen) aimPos = sp;
            DrawSquareCorners(aimPos, 26f, White, 2.2f);
            DrawHollowCross(aimPos, 7f, 20f, White, 2.2f);

            string st = DirectGroundMissiles.AimLocked
                ? DirectGroundUiText.T("mv_locked", "已锁定")
                : DirectGroundUiText.T("mv_unlocked", "解锁 · 移动视角");
            Label(new Rect(center.x - 160, center.y + 40, 320, 22), st,
                DirectGroundMissiles.AimLocked ? Green : Yellow, 14, TextAnchor.MiddleCenter);

            string hint = DirectGroundUiText.T("mv_hint", "左键 解锁/锁定 · 滚轮 变倍 · H 退出");
            Label(new Rect(Screen.width * 0.5f - 260, Screen.height - 96, 520, 22), hint, Dim, 13, TextAnchor.MiddleCenter);
            Label(new Rect(Screen.width * 0.5f - 260, Screen.height - 120, 520, 22),
                string.Format(DirectGroundUiText.T("mv_zoom", "倍率 {0:0.#}x"), DirectGroundMissiles.ViewZoom),
                White, 14, TextAnchor.MiddleCenter);
        }

        private static void DrawHollowX(Vector2 c, float r1, float r2, Color col, float w)
        {
            Vector2 d = new Vector2(0.7071f, 0.7071f);
            Vector2 e = new Vector2(0.7071f, -0.7071f);
            DrawLine(c + d * r1, c + d * r2, w, col);
            DrawLine(c - d * r1, c - d * r2, w, col);
            DrawLine(c + e * r1, c + e * r2, w, col);
            DrawLine(c - e * r1, c - e * r2, w, col);
        }

        private static void DrawHollowCross(Vector2 c, float gap, float len, Color col, float w)
        {
            DrawLine(new Vector2(c.x, c.y - gap), new Vector2(c.x, c.y - len), w, col);
            DrawLine(new Vector2(c.x, c.y + gap), new Vector2(c.x, c.y + len), w, col);
            DrawLine(new Vector2(c.x - gap, c.y), new Vector2(c.x - len, c.y), w, col);
            DrawLine(new Vector2(c.x + gap, c.y), new Vector2(c.x + len, c.y), w, col);
        }

        // ---------------- 炮镜矢量分划 ----------------
        // 几何按用户提供的 512×184 瞄镜图矢量化：单位=图像像素，中心 (257, 90.5)。
        private static readonly Color RetBlack = new Color(0f, 0f, 0f, 0.92f);
        private static readonly Color RetRed = new Color(1f, 0.28f, 0.2f, 0.95f);
        private static readonly Color RetWhite = new Color(0.97f, 0.98f, 1f, 0.95f);
        private static readonly Color RetGreen = new Color(0.35f, 1f, 0.45f, 0.95f);

        private static void DrawScopeReticle()
        {
            if (!DirectGroundState.ScopeOpen) return;
            var cfg = DirectGroundConfig.Loaded;
            float cx = Screen.width * 0.5f;
            float cy = Screen.height * 0.5f;
            // 炮镜分划中心 = 炮管方向/密位（黄圈 X + 射角 Y）；镜头中心仍是 AIM
            try
            {
                Vector3 origin = DirectGroundWeapons.MainMuzzle;
                Vector2 sp;
                if (DirectGroundAim.Project(origin + DirectGroundCamera.SightDirNow() * 600f, out sp))
                {
                    cx = sp.x;
                    cy = sp.y;
                }
            }
            catch { }
            // 分划随倍率缩放：最小倍率=2/7，最大倍率=0.65（缩小一些，避免高倍时挡视野）
            float zmin = cfg.ScopeZoomMin;
            float zmax = Mathf.Max(zmin + 0.01f, DirectGroundCamera.MaxZoom());
            float zt = Mathf.Clamp01((DirectGroundState.ScopeZoom - zmin) / (zmax - zmin));
            float zoomScale = Mathf.Lerp(2f / 7f, 0.65f, zt);
            float k = Mathf.Max(0.3f, Screen.height / 1080f) * 2.0f * Mathf.Max(0.2f, cfg.ScopeReticleScale) * zoomScale;

            Color main, accent;
            switch (DirectGroundThermal.Current)
            {
                case DirectGroundThermal.Mode.Green:
                case DirectGroundThermal.Mode.WhiteHot:
                    // 热成像分划 = 绿色
                    main = accent = RetGreen;
                    break;
                default:
                    // 白光：中心方框与其余分划同色（白天黑、夜晚红），不再单独上色
                    if (IsNight()) main = accent = RetRed;
                    else main = accent = RetBlack;
                    break;
            }

            // 完全镜像对称；中环为正方形（外框 22×22，线宽 3）
            const float H = 11f;      // 中环外半宽
            const float T = 3f;       // 线宽(图像像素)
            float lx = 257f - H, rx = 257f + H;
            float ty = 90.5f - H, by = 90.5f + H;
            float ix = 257f - (H - T * 0.5f), ix2 = 257f + (H - T * 0.5f);
            float ity = 90.5f - (H - T * 0.5f), iby = 90.5f + (H - T * 0.5f);
            RH(cx, cy, k, lx, rx, ity, T, accent);
            RH(cx, cy, k, lx, rx, iby, T, accent);
            RV(cx, cy, k, ix, ty, by, T, accent);
            RV(cx, cy, k, ix2, ty, by, T, accent);
            DotAt(cx, cy, k, 257f, 90.5f, 3.2f, accent);

            // 左右炮臂（从中环外沿到 ±48）
            RH(cx, cy, k, 209f, lx, 90.5f, 2.4f, main);
            RH(cx, cy, k, rx, 305f, 90.5f, 2.4f, main);
            // 最外侧水平两段（±145..±195）
            RH(cx, cy, k, 62f, 112f, 90.5f, 2.4f, main);
            RH(cx, cy, k, 402f, 452f, 90.5f, 2.4f, main);
            // 上下各两段（y=±19，x=±48..±97）
            RH(cx, cy, k, 160f, 209f, 71.5f, 3.2f, main);
            RH(cx, cy, k, 305f, 354f, 71.5f, 3.2f, main);
            RH(cx, cy, k, 160f, 209f, 109.5f, 3.2f, main);
            RH(cx, cy, k, 305f, 354f, 109.5f, 3.2f, main);
            // 上下短竖线：内 ±11..±20，外 ±36..±57
            RV(cx, cy, k, 257f, 70.5f, 79.5f, 3.2f, main);
            RV(cx, cy, k, 257f, 101.5f, 110.5f, 3.2f, main);
            RV(cx, cy, k, 257f, 33.5f, 54.5f, 3.2f, main);
            RV(cx, cy, k, 257f, 126.5f, 147.5f, 3.2f, main);
        }

        private static void RH(float cx, float cy, float k, float x0, float x1, float y, float t, Color c)
        {
            float sx = cx + (x0 - 257f) * k;
            float ex = cx + (x1 - 257f) * k;
            float sy = cy + (y - 90.5f) * k;
            // 线宽倍率走配置（面板“炮镜分划线宽”），默认 0.5：高倍时不再糊成一片
            float ts = Mathf.Max(0.05f, DirectGroundConfig.Loaded.ScopeReticleThickness);
            float th = Mathf.Max(1f, t * k * ts);
            Fill(new Rect(sx, sy - th * 0.5f, Mathf.Max(1f, ex - sx), th), c);
        }

        private static void RV(float cx, float cy, float k, float x, float y0, float y1, float t, Color c)
        {
            float sx = cx + (x - 257f) * k;
            float sy = cy + (y0 - 90.5f) * k;
            float ey = cy + (y1 - 90.5f) * k;
            float ts = Mathf.Max(0.05f, DirectGroundConfig.Loaded.ScopeReticleThickness);
            float th = Mathf.Max(1f, t * k * ts);
            Fill(new Rect(sx - th * 0.5f, sy, th, Mathf.Max(1f, ey - sy)), c);
        }

        private static void DotAt(float cx, float cy, float k, float x, float y, float s, Color c)
        {
            float sx = cx + (x - 257f) * k;
            float sy = cy + (y - 90.5f) * k;
            float wh = Mathf.Max(1f, s * k);
            Fill(new Rect(sx - wh * 0.5f, sy - wh * 0.5f, wh, wh), c);
        }

        /// <summary>夜晚判断（白光分划默认黑，夜里改红白）。</summary>
        private static bool IsNight()
        {
            try
            {
                var sun = RenderSettings.sun;
                if (sun != null && sun.intensity < 0.25f) return true;
                if (sun != null && sun.transform.forward.y > 0.05f) return true; // 太阳在地平线下
                if (RenderSettings.ambientIntensity < 0.35f) return true;
                Color amb = RenderSettings.ambientLight;
                if (amb.r + amb.g + amb.b < 0.45f) return true;
            }
            catch { }
            return false;
        }

        private static void DrawScopeRange()
        {
            if (!DirectGroundState.ScopeOpen) return;
            // 炮镜中心偏右上，而不是屏幕角落
            float w = 210f;
            float x = Screen.width * 0.5f + 70f;
            float y = Screen.height * 0.5f - 190f;
            Label(new Rect(x, y, w, 20), DirectGroundUiText.T("hud_ranging_title"), Green, 13, TextAnchor.MiddleLeft);
            if (DirectGroundState.Ranging)
            {
                float p = Mathf.Clamp01((Time.unscaledTime - DirectGroundState.RangeStart) /
                                        Mathf.Max(0.01f, DirectGroundState.RangeDuration));
                Rect bg = new Rect(x, y + 24f, w, 7f);
                Fill(bg, new Color(0.1f, 0.12f, 0.13f, 0.8f));
                Fill(new Rect(bg.x, bg.y, bg.width * p, bg.height), Green);
                DrawRectOutline(bg, Green, 1f);
                Label(new Rect(x, y + 34f, w, 20), DirectGroundUiText.T("hud_ranging"), Green, 12, TextAnchor.MiddleLeft);
            }
            else if (DirectGroundState.HasSight)
            {
                Label(new Rect(x, y + 26f, w, 22),
                    string.Format(DirectGroundUiText.T("hud_range"), DirectGroundState.SightRangeMeters.ToString("0")),
                    Green, 14, TextAnchor.MiddleLeft);
                Label(new Rect(x, y + 48f, w, 20),
                    string.Format(DirectGroundUiText.T("hud_mil"), DirectGroundWeapons.LastMil.ToString("0.0")),
                    Green, 12, TextAnchor.MiddleLeft);
            }
            else
            {
                Label(new Rect(x, y + 26f, w, 20), DirectGroundUiText.T("hud_range_zero"), Dim, 13, TextAnchor.MiddleLeft);
            }
        }

        private static void DrawContacts()
        {
            var host = DirectGroundState.Host;
            if (host == null || !DirectGroundContacts.HasSearchRadar) return;
            foreach (var o in DirectGroundContacts.RadarContacts)
            {
                if (o == null || o.IsDestroyed) continue;
                Vector2 sp;
                if (!DirectGroundAim.Project(o.transform.position, out sp)) continue;
                bool air = false;
                try { air = o.isAirTarget(); } catch { }
                bool ammo = false;
                try { var wb = o as WeaponBase; ammo = wb != null; } catch { }
                Color c = Red;
                if (ammo) MarkTriangle(sp, 6f, c);
                else if (air) MarkDiamond(sp, 7f, c);
                else MarkSquare(sp, 7f, c);
                if (ReferenceEquals(o, DirectGroundState.RadarTarget))
                {
                    DrawSquareCorners(sp, 16f, Green, 2f);
                    Label(new Rect(sp.x - 90, sp.y + 12, 180, 20), DirectGroundContacts.Name(o), Green, 12, TextAnchor.MiddleCenter);
                }
            }
        }

        // ---------------- 雷达图（右上角小图 / Alt+C 居中放大） ----------------
        /// <summary>
        /// 圆形雷达图：北朝上，按世界坐标绘制；外圈=该雷达作用距离。
        /// 接触=向心短横线（长度随 RCS）；另有炮塔指向线与雷达 RPM 扫描线。
        /// </summary>
        private static void DrawRadarPanel()
        {
            DrawRadarPpi(false);
        }

        private static void DrawRadarPpi(bool big)
        {
            var host = DirectGroundState.Host;
            if (host == null || !DirectGroundContacts.HasSearchRadar) return;
            float rangeM = DirectGroundContacts.RadarRangeMeters;
            if (rangeM <= 1f) return;
            // 雷达页滚轮档位缩放只作用于放大页；右上角小图始终显示全距离
            if (big) rangeM *= RadarZoomFactors[Mathf.Clamp(_radarZoomIndex, 0, RadarZoomFactors.Length - 1)];

            float size = big ? _pgR * 2f : Mathf.Min(260f, Screen.height * 0.26f);
            // 未打开雷达页时：PPI 显示在右上角
            float cx = big ? _pgCx : Screen.width - 16f - size * 0.5f;
            float cy = big ? _pgCy : 28f + size * 0.5f;
            float R = big ? _pgR : size * 0.47f;

            Color green = new Color(0.35f, 1f, 0.45f, 0.95f);
            Color dimGreen = new Color(0.3f, 0.9f, 0.4f, 0.35f);
            Color faint = new Color(0.3f, 0.9f, 0.4f, 0.18f);

            // 背景
            if (big)
            {
                Fill(new Rect(cx - R - 14f, cy - R - 34f, R * 2f + 28f, R * 2f + 52f),
                    new Color(0.02f, 0.04f, 0.05f, 0.84f));
                Label(new Rect(cx - R - 14f, cy - R - 30f, R * 2f + 28f, 22f),
                    DirectGroundUiText.T("radar_ppi_title", "平面位置指示器"), green, 18, TextAnchor.MiddleCenter);
            }
            else
            {
                Label(new Rect(cx - R, cy - R - 20f, R * 2f, 18f),
                    DirectGroundUiText.T("radar_title", "雷达"), dimGreen, 14, TextAnchor.MiddleCenter);
            }
            FillCircle(cx, cy, R, new Color(0.02f, 0.09f, 0.07f, big ? 0.62f : 0.5f));

            // 距离环 + 十字
            for (int i = 1; i <= 4; i++)
                DrawCircle(new Vector2(cx, cy), R * i / 4f, faint, 1f);
            DrawLine(new Vector2(cx - R, cy), new Vector2(cx + R, cy), 1f, faint);
            DrawLine(new Vector2(cx, cy - R), new Vector2(cx, cy + R), 1f, faint);
            DrawCircle(new Vector2(cx, cy), R, green, 2f);

            // 方位刻度
            float labOff = R + 12f;
            Label(new Rect(cx - 24, cy - labOff - 10, 48, 16), "0°", dimGreen, 12, TextAnchor.MiddleCenter);
            Label(new Rect(cx + labOff - 24, cy - 8, 48, 16), "90°", dimGreen, 12, TextAnchor.MiddleCenter);
            Label(new Rect(cx - 24, cy + labOff - 6, 48, 16), "180°", dimGreen, 12, TextAnchor.MiddleCenter);
            Label(new Rect(cx - labOff - 24, cy - 8, 48, 16), "270°", dimGreen, 12, TextAnchor.MiddleCenter);

            float rangeU = rangeM * DirectGroundState.MetersToUnit;
            Vector3 hp = host.transform.position;

            // 接触：向心短横线，长度按 RCS
            if (big) _radarTraces.Clear();
            foreach (var o in DirectGroundContacts.RadarContacts)
            {
                if (o == null || o.IsDestroyed) continue;
                // 扫描绘制：只显示上次旋转线扫过该方位时的位置
                Vector3 wp;
                if (!DirectGroundContacts.TryGetPaint(o, out wp)) continue;
                Vector3 d = wp - hp;
                float flat = new Vector2(d.x, d.z).magnitude;
                if (flat > rangeU || flat < 1e-4f) continue;
                float px = cx + (d.x / rangeU) * R;
                float py = cy - (d.z / rangeU) * R;
                float rcs = DirectGroundContacts.RcsOf(o);
                float t = Mathf.Clamp01((Mathf.Log10(Mathf.Max(0.01f, rcs)) + 3f) / 8f);
                float tick = Mathf.Lerp(5f, 20f, t) * (big ? 1.5f : 1f);
                Vector2 pos = new Vector2(px, py);
                Vector2 toCenter = new Vector2(cx, cy) - pos;
                if (toCenter.sqrMagnitude < 1e-6f) continue;
                Vector2 dir = toCenter.normalized;
                // 接触短横线相对径向转 90°：切线方向，线腹（长边）朝向圆心
                Vector2 tangent = new Vector2(-dir.y, dir.x);
                bool lockedContact = ReferenceEquals(o, DirectGroundState.LockTarget);
                Color col = green;
                if (lockedContact) col = Yellow;
                else if (ReferenceEquals(o, DirectGroundState.RadarTarget)) col = White;
                DrawLine(pos - tangent * (tick * 0.5f), pos + tangent * (tick * 0.5f), big ? 2.2f : 1.7f, col);
                if (lockedContact)
                {
                    // 锁定显示：横线两端加一对不接触的小竖线（竖线沿径向，与横线垂直，留 gap）
                    float gap = big ? 4f : 3f;
                    float cap = big ? 8f : 5.5f;
                    Vector2 a = pos - tangent * (tick * 0.5f + gap);
                    Vector2 b = pos + tangent * (tick * 0.5f + gap);
                    DrawLine(a - dir * (cap * 0.5f), a + dir * (cap * 0.5f), big ? 2f : 1.4f, col);
                    DrawLine(b - dir * (cap * 0.5f), b + dir * (cap * 0.5f), big ? 2f : 1.4f, col);
                }
                if (big)
                {
                    _radarTraces.Add(new RadarTrace { Obj = o, Pos = pos, Radius = tick });
                    int num = EntryNum(o);
                    if (num >= 0)
                        Label(new Rect(pos.x + 4f, pos.y - 17f, 24f, 16f), num.ToString(), col, 12, TextAnchor.MiddleLeft);
                }
            }

            // 炮塔指向线（世界朝向，北=0）
            Vector3 fwd = host.transform.forward;
            try
            {
                var main = DirectGroundWeapons.Main;
                if (main != null)
                {
                    Vector3 f = DirectGroundWeapons.ForwardOf(main);
                    if (f.sqrMagnitude > 1e-6f) fwd = f;
                }
            }
            catch { }
            float turretYaw = Mathf.Atan2(fwd.x, fwd.z) * Mathf.Rad2Deg;
            Vector2 tdir = new Vector2(Mathf.Sin(turretYaw * Mathf.Deg2Rad), -Mathf.Cos(turretYaw * Mathf.Deg2Rad));
            DrawLine(new Vector2(cx, cy), new Vector2(cx, cy) + tdir * (R * 0.98f), big ? 2.2f : 1.6f, White);

            // 雷达 RPM 扫描线（取天线实际朝向）
            if (DirectGroundContacts.TryGetSweepYaw(out float sweepYaw))
            {
                float rad = sweepYaw * Mathf.Deg2Rad;
                Vector2 sdir = new Vector2(Mathf.Sin(rad), -Mathf.Cos(rad));
                for (int k = -2; k <= 2; k++)
                {
                    Vector2 d = new Vector2(Mathf.Sin(rad + k * 0.6f * Mathf.Deg2Rad), -Mathf.Cos(rad + k * 0.6f * Mathf.Deg2Rad));
                    float a = k == 0 ? 0.95f : 0.12f;
                    DrawLine(new Vector2(cx, cy), new Vector2(cx, cy) + d * (R * 0.985f),
                        k == 0 ? (big ? 2.4f : 1.8f) : 1f,
                        new Color(0.45f, 1f, 0.55f, a));
                }
                DrawLine(new Vector2(cx, cy), new Vector2(cx, cy) + sdir * (R * 0.985f), big ? 2.4f : 1.8f, green);
            }

            // 距离读数
            string rangeTxt = string.Format(DirectGroundUiText.T("radar_range", "{0} km"), (rangeM / 1000f).ToString("0.#"));
            Label(new Rect(cx + R * 0.35f, cy + R * 0.74f, R * 0.62f, 20f), rangeTxt, green, big ? 15 : 12, TextAnchor.MiddleRight);

            // 本车导弹飞行位置：很小的红色空心圆，最后画（压在扫描线/所有接触之上）
            DirectGroundMissiles.CollectHostMissiles(_hostMissiles);
            if (_hostMissiles.Count > 0)
            {
                float mr = big ? 3.2f : 2.2f;
                foreach (var ms in _hostMissiles)
                {
                    if (ms == null || ms.IsDestroyed) continue;
                    Vector3 d = ms.transform.position - hp;
                    float flat = new Vector2(d.x, d.z).magnitude;
                    if (flat > rangeU) continue;
                    Vector2 p = new Vector2(cx + (d.x / rangeU) * R, cy - (d.z / rangeU) * R);
                    DrawCircle(p, mr, Red, 1.2f);
                }
            }
        }

        // ---------------- 雷达整页（参考战雷结构） ----------------
        private struct RadarEntry
        {
            public ObjectBase Obj;
            public int Num;
            public float Bearing;
            public float DistM;
            public float AltM;
            public float SpeedKmh;
            public float Heading;
        }
        private struct RadarRow
        {
            public Rect Rect;
            public ObjectBase Obj;
        }

        private static readonly System.Collections.Generic.List<RadarEntry> _entries =
            new System.Collections.Generic.List<RadarEntry>();
        private static readonly System.Collections.Generic.Dictionary<ObjectBase, int> _entryNum =
            new System.Collections.Generic.Dictionary<ObjectBase, int>();
        private static readonly System.Collections.Generic.List<RadarRow> _radarRows =
            new System.Collections.Generic.List<RadarRow>();
        // 目标列表滚动条状态
        private static Rect _listView, _listTrack, _listThumb;
        private static float _listScroll, _listContentH, _listMaxScroll;
        private static bool _listDragging;
        private static float _listDragOffset;
        private static readonly Comparison<RadarEntry> ByDistance = CompareByDistance;

        private static int CompareByDistance(RadarEntry a, RadarEntry b)
        {
            return a.DistM.CompareTo(b.DistM);
        }

        private static float _pgCx, _pgCy, _pgR;
        private static Rect _btnSearch, _btnSight, _btnPrimary, _btnSeeker, _btnSpecial;
        internal static bool RadarPrimaryHeld { get; private set; }

        // 雷达标尺档位（相对雷达最大距离的比例；档位式切换，1=全距离）
        private static readonly float[] RadarZoomFactors = { 0.125f, 0.25f, 0.5f, 1f };
        private static int _radarZoomIndex = RadarZoomFactors.Length - 1;

        /// <summary>雷达页滚轮：档位式放大/缩小显示的雷达距离标尺。</summary>
        internal static void RadarWheelZoom(float wheel)
        {
            if (wheel > 0.001f) _radarZoomIndex = Mathf.Max(0, _radarZoomIndex - 1);
            else if (wheel < -0.001f) _radarZoomIndex = Mathf.Min(RadarZoomFactors.Length - 1, _radarZoomIndex + 1);
            else return;
            float km = DirectGroundContacts.RadarRangeMeters * RadarZoomFactors[_radarZoomIndex] / 1000f;
            DirectGroundState.Message(string.Format(
                DirectGroundUiText.T("msg_radar_scale", "雷达标尺 {0} km"), km.ToString("0.#")));
        }

        private static int EntryNum(ObjectBase o)
        {
            if (o == null) return -1;
            int n;
            return _entryNum.TryGetValue(o, out n) ? n : -1;
        }

        private static void BuildEntries(float rangeM)
        {
            _entries.Clear();
            _entryNum.Clear();
            var host = DirectGroundState.Host;
            if (host == null) return;
            float rangeU = rangeM * DirectGroundState.MetersToUnit;
            foreach (var o in DirectGroundContacts.RadarContacts)
            {
                if (o == null || o.IsDestroyed) continue;
                Vector3 d = o.transform.position - host.transform.position;
                if (new Vector2(d.x, d.z).magnitude > rangeU) continue;
                _entries.Add(new RadarEntry
                {
                    Obj = o,
                    Bearing = DirectGroundContacts.BearingTo(o),
                    DistM = DirectGroundContacts.DistanceToMeters(o),
                    AltM = DirectGroundContacts.AltitudeToMeters(o),
                    SpeedKmh = DirectGroundContacts.SpeedKmhOf(o),
                    Heading = DirectGroundContacts.HeadingOf(o)
                });
            }
            _entries.Sort(ByDistance);
            for (int i = 0; i < _entries.Count; i++)
            {
                var e = _entries[i];
                e.Num = i;
                _entries[i] = e;
                if (!_entryNum.ContainsKey(e.Obj)) _entryNum[e.Obj] = i;
            }
        }

        /// <summary>整页雷达界面：中间 PPI，右侧目标列表，左侧高度-方位角，底部操控/火控面板。</summary>
        private static void DrawRadarPage()
        {
            var host = DirectGroundState.Host;
            if (host == null || !DirectGroundContacts.HasSearchRadar) return;
            float rangeM = DirectGroundContacts.RadarRangeMeters;
            if (rangeM <= 1f) return;

            Color green = new Color(0.35f, 1f, 0.45f, 0.95f);
            Color dimGreen = new Color(0.3f, 0.9f, 0.4f, 0.45f);

            const float margin = 16f;
            float rightW = Mathf.Clamp(Screen.width * 0.24f, 300f, 760f);
            float leftW = Mathf.Clamp(Screen.width * 0.20f, 260f, 520f);
            float ppiSize = Mathf.Max(260f, Mathf.Min(Screen.width - leftW - rightW - 4f * margin, Screen.height * 0.66f));
            _pgR = ppiSize * 0.5f;
            _pgCx = margin + leftW + margin + _pgR;
            float bottomTop = Screen.height - 108f;
            _pgCy = Mathf.Clamp(Mathf.Min(Screen.height * 0.44f, bottomTop - 12f - _pgR), 46f + _pgR, Screen.height);

            float rightX = _pgCx + _pgR + 18f;
            float rightWidth = Screen.width - rightX - margin;
            float bscopeY = Mathf.Max(66f, _pgCy - 140f);
            float bscopeH = Mathf.Min(290f, Screen.height * 0.30f);

            BuildEntries(rangeM);

            // 顶栏提示
            Label(new Rect(Screen.width * 0.5f - 300f, 20f, 600f, 20f),
                DirectGroundUiText.T("radar_hint", "滚轮 标尺 · 双击目标线锁定 · Alt+C 退出"), dimGreen, 13, TextAnchor.MiddleCenter);

            DrawRadarPpi(true);
            // 右栏上半 = 可滚动目标列表，下半 = 炮镜实时窗口
            Rect rightPanel = new Rect(rightX, 56f, rightWidth, bottomTop - 64f);
            const float splitGap = 8f;
            float halfH = Mathf.Max(90f, (rightPanel.height - splitGap) * 0.5f);
            DrawTargetList(new Rect(rightPanel.x, rightPanel.y, rightPanel.width, halfH));
            DrawScopeWindow(new Rect(rightPanel.x, rightPanel.y + halfH + splitGap,
                rightPanel.width, Mathf.Max(70f, rightPanel.height - halfH - splitGap)));
            DrawHeightAzimuth(new Rect(margin, bscopeY, leftW, bscopeH));
            // 两个操作界面移到 PPI 圆盘正下方（蓝框位置），并排铺满 PPI 宽度
            // 指令栏（雷达操控/火控面板）整体下移半个栏高（当前栏高 96）
            float panelsTop = Mathf.Min(_pgCy + _pgR - 16f + 48f, Screen.height - 100f);
            DrawRadarBottomPanels(_pgCx, _pgR, panelsTop);
        }

        private static void DrawTargetList(Rect r)
        {
            if (r.width < 120f || r.height < 80f) return;
            Color green = new Color(0.35f, 1f, 0.45f, 0.95f);
            Color dimGreen = new Color(0.3f, 0.9f, 0.4f, 0.45f);
            Fill(r, new Color(0.02f, 0.04f, 0.04f, 0.82f));
            DrawRectOutline(r, dimGreen, 1f);
            Label(new Rect(r.x + 10f, r.y + 4f, r.width - 20f, 22f),
                DirectGroundUiText.T("radar_target_list", "目标列表"), green, 17, TextAnchor.MiddleLeft);

            const float sbW = 8f;
            float innerW = Mathf.Max(40f, r.width - 16f - sbW - 2f);
            float[] colW = { 0.07f, 0.12f, 0.14f, 0.13f, 0.13f, 0.10f, 0.21f, 0.10f };
            string[] heads =
            {
                DirectGroundUiText.T("radar_col_no", "#"),
                DirectGroundUiText.T("radar_col_bearing", "方位"),
                DirectGroundUiText.T("radar_col_range", "距离"),
                DirectGroundUiText.T("radar_col_alt", "高度"),
                DirectGroundUiText.T("radar_col_speed", "速度"),
                DirectGroundUiText.T("radar_col_path", "路径"),
                DirectGroundUiText.T("radar_col_type", "类型"),
                DirectGroundUiText.T("radar_col_iff", "敌我")
            };
            float hy = r.y + 32f;
            float hx = r.x + 8f;
            for (int i = 0; i < heads.Length; i++)
            {
                Label(new Rect(hx, hy, innerW * colW[i], 18f), heads[i], dimGreen, 12, TextAnchor.MiddleLeft);
                hx += innerW * colW[i];
            }
            Fill(new Rect(r.x + 8f, hy + 18f, innerW, 1f), new Color(0.3f, 0.9f, 0.4f, 0.25f));

            const float rowH = 24f;
            float viewY = hy + 22f;
            float viewH = Mathf.Max(20f, r.yMax - 6f - viewY);
            Rect view = new Rect(r.x + 8f, viewY, innerW, viewH);
            Rect track = new Rect(view.xMax + 2f, viewY, sbW, viewH);
            _listView = view;
            _listTrack = track;
            _listContentH = _entries.Count * rowH;
            _listMaxScroll = Mathf.Max(0f, _listContentH - view.height);
            _listScroll = Mathf.Clamp(_listScroll, 0f, _listMaxScroll);

            _radarRows.Clear();
            if (_entries.Count == 0)
            {
                Label(new Rect(view.x + 2f, view.y, view.width - 4f, 20f),
                    DirectGroundUiText.T("radar_no_contacts", "无接触"), dimGreen, 13, TextAnchor.MiddleLeft);
                _listThumb = new Rect();
                Fill(track, new Color(0.3f, 0.9f, 0.4f, 0.08f));
                return;
            }

            Vector2 mouse = Event.current != null ? Event.current.mousePosition : Vector2.zero;
            float rowW = view.width - 8f;

            // 行内容裁剪在 view 内（列表可滚动）
            GUI.BeginClip(view);
            try
            {
            for (int n = 0; n < _entries.Count; n++)
            {
                float cy = n * rowH - _listScroll;
                if (cy + rowH <= 0f || cy >= view.height) continue;
                var e = _entries[n];
                if (e.Obj == null || e.Obj.IsDestroyed) continue;
                Rect rr = new Rect(2f, cy, view.width - 4f, rowH);
                // 命中框（屏幕坐标，裁掉滚出窗口的部分）
                Rect abs = new Rect(view.x + rr.x, view.y + rr.y, rr.width, rr.height);
                float top = Mathf.Max(abs.y, view.y);
                float bottom = Mathf.Min(abs.yMax, view.yMax);
                if (bottom - top < 4f) continue;
                Rect hit = new Rect(abs.x, top, abs.width, bottom - top);

                bool locked = ReferenceEquals(e.Obj, DirectGroundState.LockTarget);
                bool hover = hit.Contains(mouse);
                if (locked) Fill(rr, new Color(0.38f, 0.34f, 0.10f, 0.35f));
                else if (hover) Fill(rr, new Color(0.20f, 0.32f, 0.26f, 0.30f));

                Color c = locked ? Yellow : White;
                float x = 4f;
                Label(new Rect(x, cy, rowW * colW[0], rowH), e.Num.ToString(), c, 13, TextAnchor.MiddleLeft);
                x += rowW * colW[0];
                Label(new Rect(x, cy, rowW * colW[1], rowH), e.Bearing.ToString("0") + "°", c, 13, TextAnchor.MiddleLeft);
                x += rowW * colW[1];
                Label(new Rect(x, cy, rowW * colW[2], rowH), (e.DistM / 1000f).ToString("0.0"), c, 13, TextAnchor.MiddleLeft);
                x += rowW * colW[2];
                Label(new Rect(x, cy, rowW * colW[3], rowH), (e.AltM / 1000f).ToString("0.0"), c, 13, TextAnchor.MiddleLeft);
                x += rowW * colW[3];
                Label(new Rect(x, cy, rowW * colW[4], rowH), e.SpeedKmh.ToString("0"), c, 13, TextAnchor.MiddleLeft);
                x += rowW * colW[4];
                DrawHeadingArrow(x + rowW * colW[5] * 0.5f, cy + rowH * 0.5f, e.Heading, c);
                x += rowW * colW[5];
                Label(new Rect(x, cy, rowW * colW[6], rowH), DirectGroundContacts.UnitKindName(e.Obj), c, 13, TextAnchor.MiddleLeft);
                x += rowW * colW[6];
                Color rel = Red;
                string rl = DirectGroundContacts.RelationLabel(e.Obj);
                if (rl == DirectGroundUiText.T("rel_friend", "友")) rel = Green;
                else if (rl == DirectGroundUiText.T("rel_neutral", "中立")) rel = Dim;
                Label(new Rect(x, cy, rowW * colW[7], rowH), rl, rel, 13, TextAnchor.MiddleLeft);

                _radarRows.Add(new RadarRow { Rect = hit, Obj = e.Obj });
            }
            }
            finally { GUI.EndClip(); }

            // 滚动条
            if (_listMaxScroll > 0.5f)
            {
                Fill(track, new Color(0.08f, 0.12f, 0.10f, 0.85f));
                float thumbH = Mathf.Clamp(view.height * (view.height / _listContentH), 24f, view.height);
                float t = _listScroll / _listMaxScroll;
                _listThumb = new Rect(track.x, track.y + t * (track.height - thumbH), track.width, thumbH);
                bool hot = _listDragging || _listThumb.Contains(mouse);
                Fill(_listThumb, hot ? new Color(0.55f, 1f, 0.6f, 0.85f) : new Color(0.35f, 1f, 0.45f, 0.5f));
                DrawRectOutline(track, new Color(0.3f, 0.9f, 0.4f, 0.3f), 1f);
            }
            else
            {
                _listThumb = new Rect();
                Fill(track, new Color(0.3f, 0.9f, 0.4f, 0.08f));
            }
        }

        /// <summary>鼠标停在目标列表上时滚轮滚列表；返回 true 表示已消费（不再缩雷达标尺）。</summary>
        internal static bool TryListWheel(float wheel)
        {
            if (Mathf.Abs(wheel) < 0.0001f) return false;
            if (_listView.width <= 0f) return false;
            Vector2 m = new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y);
            if (!_listView.Contains(m)) return false;
            if (_listMaxScroll > 0.5f)
                _listScroll = Mathf.Clamp(_listScroll - wheel * 72f, 0f, _listMaxScroll);
            return true;
        }

        private static void ScrollThumbTo(float thumbY)
        {
            float span = Mathf.Max(1f, _listTrack.height - _listThumb.height);
            float t = Mathf.Clamp01((thumbY - _listTrack.y) / span);
            _listScroll = t * _listMaxScroll;
        }

        /// <summary>雷达页右栏下半：炮镜实时画面窗口。</summary>
        private static void DrawScopeWindow(Rect r)
        {
            if (r.width < 120f || r.height < 70f) return;
            Color green = new Color(0.35f, 1f, 0.45f, 0.95f);
            Color dimGreen = new Color(0.3f, 0.9f, 0.4f, 0.45f);
            Fill(r, new Color(0.02f, 0.04f, 0.04f, 0.82f));
            DrawRectOutline(r, dimGreen, 1f);
            Label(new Rect(r.x + 10f, r.y + 4f, r.width - 20f, 22f),
                DirectGroundUiText.T("radar_scope_window", "炮镜"), green, 17, TextAnchor.MiddleLeft);

            Rect view = new Rect(r.x + 4f, r.y + 30f, r.width - 8f, Mathf.Max(20f, r.height - 38f));
            DirectGroundScopeWindow.SetViewRect(view);
            Fill(view, new Color(0f, 0f, 0f, 0.92f));
            DirectGroundScopeWindow.EnsureTarget(Mathf.RoundToInt(view.width), Mathf.RoundToInt(view.height));
            Texture tex = DirectGroundScopeWindow.Texture;
            if (tex != null)
            {
                GUI.DrawTexture(view, tex, ScaleMode.StretchToFill, false);
                DrawScopeWindowReticle(view);
            }
            else
            {
                Label(view, DirectGroundUiText.T("radar_scope_offline", "无炮镜画面"), dimGreen, 13, TextAnchor.MiddleCenter);
            }
            DrawRectOutline(view, new Color(0.3f, 0.9f, 0.4f, 0.35f), 1f);
        }

        private static void DrawScopeWindowReticle(Rect view)
        {
            Vector2 c = view.center;
            float arm = Mathf.Min(view.width, view.height) * 0.16f;
            const float gap = 4f;
            Color col = new Color(0.35f, 1f, 0.45f, 0.9f);
            DrawLine(new Vector2(c.x - gap - arm, c.y), new Vector2(c.x - gap, c.y), 1f, col);
            DrawLine(new Vector2(c.x + gap, c.y), new Vector2(c.x + gap + arm, c.y), 1f, col);
            DrawLine(new Vector2(c.x, c.y - gap - arm), new Vector2(c.x, c.y - gap), 1f, col);
            DrawLine(new Vector2(c.x, c.y + gap), new Vector2(c.x, c.y + gap + arm), 1f, col);
            Fill(new Rect(c.x - 1f, c.y - 1f, 2f, 2f), col);
        }

        private static void DrawHeadingArrow(float x, float y, float headingDeg, Color c)
        {
            float rad = headingDeg * Mathf.Deg2Rad;
            Vector2 d = new Vector2(Mathf.Sin(rad), -Mathf.Cos(rad));
            Vector2 p = new Vector2(x, y);
            Vector2 tip = p + d * 6f;
            DrawLine(p - d * 6f, tip, 1.4f, c);
            float a1 = rad + Mathf.PI * 150f / 180f;
            float a2 = rad - Mathf.PI * 150f / 180f;
            Vector2 e1 = new Vector2(Mathf.Sin(a1), -Mathf.Cos(a1));
            Vector2 e2 = new Vector2(Mathf.Sin(a2), -Mathf.Cos(a2));
            DrawLine(tip, tip - e1 * 4f, 1.2f, c);
            DrawLine(tip, tip - e2 * 4f, 1.2f, c);
        }

        /// <summary>高度-方位角指示器（B 显）：横轴世界方位，纵轴高度 km。</summary>
        private static void DrawHeightAzimuth(Rect r)
        {
            if (r.width < 140f || r.height < 100f) return;
            Color green = new Color(0.35f, 1f, 0.45f, 0.95f);
            Color dimGreen = new Color(0.3f, 0.9f, 0.4f, 0.45f);
            Color faint = new Color(0.3f, 0.9f, 0.4f, 0.16f);
            Fill(r, new Color(0.02f, 0.04f, 0.04f, 0.82f));
            DrawRectOutline(r, dimGreen, 1f);
            Label(new Rect(r.x + 10f, r.y + 4f, r.width - 20f, 22f),
                DirectGroundUiText.T("radar_scope_title", "高度-方位角指示器"), green, 16, TextAnchor.MiddleLeft);

            float left = r.x + 40f, right = r.xMax - 12f;
            float top = r.y + 30f, bottom = r.yMax - 24f;
            if (right - left < 40f || bottom - top < 30f) return;

            float altMaxKm = 3f;
            for (int i = 0; i < _entries.Count; i++)
                altMaxKm = Mathf.Max(altMaxKm, _entries[i].AltM / 1000f);
            altMaxKm = Mathf.Clamp(Mathf.Ceil(altMaxKm / 3f) * 3f, 3f, 18f);
            float altStep = altMaxKm <= 9f ? 3f : 6f;

            Label(new Rect(r.x + 4f, r.y + 24f, 32f, 14f), "km", dimGreen, 11, TextAnchor.MiddleRight);
            for (float b = 0f; b <= 360.01f; b += 60f)
            {
                float x = Mathf.Lerp(left, right, b / 360f);
                DrawLine(new Vector2(x, top), new Vector2(x, bottom), 1f, faint);
                Label(new Rect(x - 18f, bottom + 2f, 36f, 14f), b.ToString("0"), dimGreen, 11, TextAnchor.MiddleCenter);
            }
            for (float a = 0f; a <= altMaxKm + 0.01f; a += altStep)
            {
                float y = Mathf.Lerp(bottom, top, a / altMaxKm);
                DrawLine(new Vector2(left, y), new Vector2(right, y), 1f, faint);
                Label(new Rect(r.x + 4f, y - 8f, 32f, 14f), a.ToString("0"), dimGreen, 11, TextAnchor.MiddleRight);
            }
            Label(new Rect(right - 60f, bottom + 2f, 60f, 14f), DirectGroundUiText.T("radar_col_bearing", "方位"), dimGreen, 11, TextAnchor.MiddleRight);

            for (int i = 0; i < _entries.Count; i++)
            {
                var e = _entries[i];
                if (e.Obj == null || e.Obj.IsDestroyed) continue;
                float x = Mathf.Lerp(left, right, Mathf.Repeat(e.Bearing, 360f) / 360f);
                float t = Mathf.Clamp01(Mathf.Max(0f, e.AltM / 1000f) / altMaxKm);
                float y = Mathf.Lerp(bottom, top, t);
                bool locked = ReferenceEquals(e.Obj, DirectGroundState.LockTarget);
                Color c = locked ? Yellow : green;
                MarkSquare(new Vector2(x, y), 3.5f, c);
                Label(new Rect(x + 4f, y - 14f, 24f, 13f), e.Num.ToString(), c, 11, TextAnchor.MiddleLeft);
            }
        }

        private static void DrawRadarBottomPanels(float ppiCx, float ppiR, float y)
        {
            float totalW = ppiR * 2f + 28f;
            float x0 = ppiCx - ppiR - 14f;
            const float gap = 8f;
            float w1 = Mathf.Max(180f, totalW * 0.40f);
            float w2 = totalW - w1 - gap;
            if (w2 < 220f) { w1 = totalW * 0.36f; w2 = totalW - w1 - gap; }
            Rect a = new Rect(x0, y, w1, 96f);
            Rect b = new Rect(x0 + w1 + gap, y, w2, 96f);

            Color green = new Color(0.35f, 1f, 0.45f, 0.95f);
            Color dimGreen = new Color(0.3f, 0.9f, 0.4f, 0.45f);
            Fill(a, new Color(0.02f, 0.04f, 0.04f, 0.85f));
            Fill(b, new Color(0.02f, 0.04f, 0.04f, 0.85f));
            DrawRectOutline(a, dimGreen, 1f);
            DrawRectOutline(b, dimGreen, 1f);
            Label(new Rect(a.x + 8f, a.y + 4f, a.width - 16f, 20f),
                DirectGroundUiText.T("radar_control_title", "雷达操控界面"), green, 15, TextAnchor.MiddleLeft);
            Label(new Rect(b.x + 8f, b.y + 4f, b.width - 16f, 20f),
                DirectGroundUiText.T("radar_fire_title", "火控界面"), green, 15, TextAnchor.MiddleLeft);

            var cfg = DirectGroundConfig.Loaded;
            _btnSearch = new Rect(a.x + 8f, a.y + 28f, a.width - 16f, 20f);
            _btnSight = new Rect(a.x + 8f, a.y + 52f, a.width - 16f, 20f);
            _btnPrimary = new Rect(b.x + 8f, b.y + 28f, b.width - 16f, 20f);
            _btnSeeker = new Rect(b.x + 8f, b.y + 50f, b.width - 16f, 20f);
            _btnSpecial = new Rect(b.x + 8f, b.y + 72f, b.width - 16f, 20f);

            bool radarOn = DirectGroundContacts.AnySearchRadarOn;
            DrawKeyButton(_btnSearch, "Alt+R",
                DirectGroundUiText.T(radarOn ? "radar_btn_search_off" : "radar_btn_search",
                    radarOn ? "关闭搜索雷达" : "打开搜索雷达"), radarOn);
            DrawKeyButton(_btnSight, KeyLabel(cfg.Lase),
                DirectGroundUiText.T("radar_btn_sight", "瞄准标尺"), false);
            DrawKeyButton(_btnPrimary, KeyLabel(cfg.FirePrimary),
                DirectGroundUiText.T("radar_btn_primary", "主炮开火"), RadarPrimaryHeld);
            DrawKeyButton(_btnSeeker, KeyLabel(cfg.MissileLock),
                DirectGroundUiText.T("radar_btn_seeker", "导引头"), false);
            DrawKeyButton(_btnSpecial, KeyLabel(cfg.MissileFire),
                DirectGroundUiText.T("radar_btn_special", "特殊武器开火"), false);
        }

        private static void DrawKeyButton(Rect r, string key, string label, bool active)
        {
            Color border = active ? Yellow : new Color(0.3f, 0.8f, 0.4f, 0.55f);
            Fill(r, active ? new Color(0.28f, 0.30f, 0.10f, 0.92f) : new Color(0.08f, 0.11f, 0.11f, 0.92f));
            DrawRectOutline(r, border, 1f);
            float kw = Mathf.Min(76f, r.width * 0.34f);
            Rect kr = new Rect(r.x + 3f, r.y + 3f, kw, r.height - 6f);
            Fill(kr, new Color(0.14f, 0.17f, 0.16f, 0.95f));
            Label(kr, key, White, 11, TextAnchor.MiddleCenter);
            Label(new Rect(r.x + kw + 8f, r.y, r.width - kw - 10f, r.height), label,
                active ? Yellow : White, 13, TextAnchor.MiddleLeft);
        }

        /// <summary>雷达页输入：按钮、目标行、双击目标线锁定。</summary>
        internal static void HandleRadarInput()
        {
            if (!DirectGroundState.IsActive || DirectGroundState.ShowPanel) return;
            if (!DirectGroundState.RadarViewOpen)
            {
                RadarPrimaryHeld = false;
                return;
            }
            var e = Event.current;
            if (e == null) return;

            // 目标列表滚动条拖动
            if (e.type == EventType.MouseDrag && e.button == 0 && _listDragging)
            {
                ScrollThumbTo(e.mousePosition.y - _listDragOffset);
                e.Use();
                return;
            }
            if (e.type == EventType.MouseUp && e.button == 0)
            {
                _listDragging = false;
                RadarPrimaryHeld = false;
                e.Use();
                return;
            }
            if (e.type != EventType.MouseDown || e.button != 0) return;

            Vector2 m = e.mousePosition;
            if (_listThumb.width > 0f && _listThumb.Contains(m))
            {
                _listDragging = true;
                _listDragOffset = m.y - _listThumb.y;
                e.Use();
                return;
            }
            if (_listTrack.width > 0f && _listTrack.Contains(m))
            {
                float span = Mathf.Max(1f, _listTrack.height - _listThumb.height);
                float t = Mathf.Clamp01((m.y - _listTrack.y - _listThumb.height * 0.5f) / span);
                _listScroll = t * _listMaxScroll;
                _listDragging = true;
                _listDragOffset = _listThumb.height * 0.5f;
                e.Use();
                return;
            }
            if (_btnPrimary.Contains(m))
            {
                // 纯导弹车：主按钮等同发射导弹；否则按住主炮持续开火
                if (DirectGroundWeapons.Main != null && DirectGroundWeapons.Main.Priority == 2)
                    DirectGroundMissiles.TryFireRadar(DirectGroundContacts.RadarSelectedTarget);
                else
                    RadarPrimaryHeld = true;
                e.Use();
                return;
            }
            if (_btnSearch.Contains(m)) { DirectGroundContacts.ToggleSearchRadars(); e.Use(); return; }
            if (_btnSight.Contains(m)) { DirectGroundAim.Lase(); e.Use(); return; }
            if (_btnSeeker.Contains(m)) { DirectGroundMissiles.ToggleLock(); e.Use(); return; }
            if (_btnSpecial.Contains(m)) { DirectGroundMissiles.TryFireRadar(DirectGroundContacts.RadarSelectedTarget); e.Use(); return; }

            for (int i = 0; i < _radarRows.Count; i++)
            {
                if (!_radarRows[i].Rect.Contains(m)) continue;
                if (_radarRows[i].Obj != null && !_radarRows[i].Obj.IsDestroyed)
                {
                    DirectGroundContacts.LockFromRadar(_radarRows[i].Obj);
                    e.Use();
                }
                return;
            }

            if (e.clickCount < 2) return;
            ObjectBase best = null;
            float bestD = float.MaxValue;
            for (int i = 0; i < _radarTraces.Count; i++)
            {
                var t = _radarTraces[i];
                if (t.Obj == null || t.Obj.IsDestroyed) continue;
                float d = Vector2.Distance(m, t.Pos);
                if (d <= Mathf.Max(12f, t.Radius + 6f) && d < bestD) { bestD = d; best = t.Obj; }
            }
            if (best != null)
            {
                DirectGroundContacts.LockFromRadar(best);
                e.Use();
            }
        }

        private static void DrawLock()
        {
            
            if (DirectGroundState.Lock == DirectGroundState.LockPhase.Acquiring)
            {
                float half = DirectGroundConfig.Loaded.LockBoxSize * 0.5f;
                Vector2 c = new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);
                bool on = Mathf.Repeat(Time.unscaledTime, 0.2f) < 0.1f;
                if (on) DrawSquareCorners(c, half, Green, 2.5f);
            }
            else if (DirectGroundState.Lock == DirectGroundState.LockPhase.Locked && DirectGroundState.LockTarget != null)
            {
                Vector2 sp;
                if (DirectGroundAim.Project(DirectGroundState.LockTarget.transform.position, out sp))
                {
                    // 锁定目标：绿色粗方框（文字显示单位类型：战斗机/直升机/导弹…）
                    const float half = 24f;
                    DrawRectOutline(new Rect(sp.x - half, sp.y - half, half * 2f, half * 2f), Green, 4f);
                    Label(new Rect(sp.x - 100, sp.y - 52, 200, 20),
                        DirectGroundContacts.UnitKindName(DirectGroundState.LockTarget), Green, 13, TextAnchor.MiddleCenter);
                    float km = Vector3.Distance(DirectGroundState.Host.transform.position, DirectGroundState.LockTarget.transform.position) * DirectGroundState.UnitToMeters / 1000f;
                    Label(new Rect(sp.x - 80, sp.y + 30, 160, 20), km.ToString("0.0") + " km", Green, 13, TextAnchor.MiddleCenter);

                    // Gun/CIWS 主武器预瞄圈：绿色小圈 + 到方框的绿色连线（线不进入框内）
                    var main = DirectGroundWeapons.Main;
                    if (main != null && main.Priority <= 1)
                    {
                        Vector3 pred, intercept;
                        if (!DirectGroundWeapons.TryGetAimSolution(DirectGroundState.LockTarget, out pred, out intercept))
                        {
                            Vector3 muzzle = DirectGroundWeapons.MainMuzzle;
                            Vector3 bore = DirectGroundWeapons.ForwardOf(main).normalized;
                            float dist = Vector3.Distance(muzzle, DirectGroundState.LockTarget.transform.position);
                            pred = muzzle + bore * dist;
                            intercept = DirectGroundState.LockTarget.transform.position;
                        }
                        // 只在交汇点在机炮直线射程内时才画预瞄圈
                        if (DirectGroundWeapons.InGunRange(intercept))
                        {
                            Vector2 cp;
                            if (DirectGroundAim.Project(pred, out cp))
                            {
                                DrawCircle(cp, 7f, Green, 2f);
                                DrawClipLine(cp, 8f, sp, half + 3f, Green, 2f);
                            }
                        }
                    }
                }
            }
        }

        private static void DrawSmallBoxCross(Vector2 c, float half, Color col)
        {
            DrawRectOutline(new Rect(c.x - half, c.y - half, half * 2f, half * 2f), col, 1.8f);
            float gap = Mathf.Max(2f, half * 0.35f);
            float len = half;
            DrawLine(new Vector2(c.x, c.y - gap), new Vector2(c.x, c.y - len), 1.8f, col);
            DrawLine(new Vector2(c.x, c.y + gap), new Vector2(c.x, c.y + len), 1.8f, col);
            DrawLine(new Vector2(c.x - gap, c.y), new Vector2(c.x - len, c.y), 1.8f, col);
            DrawLine(new Vector2(c.x + gap, c.y), new Vector2(c.x + len, c.y), 1.8f, col);
        }

        private static void DrawMissileLock()
        {
            var ammo = DirectGroundMissiles.ActiveAmmo;
            if (ammo == null || ammo._ap == null) return;
            var ph = DirectGroundMissiles.State;
            bool irGuid = ammo._ap._guidanceType == AmmunitionParameters.GuidanceType.IRHoming;
            bool tvGuid = ammo._ap._guidanceType == AmmunitionParameters.GuidanceType.TVHoming;
            bool radar = DirectGroundMissiles.IsRadarCurrent;
            bool ground = DirectGroundMissiles.IsGroundIrTvCurrent;
            if (!irGuid && !tvGuid && !radar) return;

            Camera cm = DirectGroundCamera.MainCam;
            float fov = cm != null ? Mathf.Max(1f, cm.fieldOfView) : 60f;
            Vector2 center = new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);
            float conePx = Mathf.Max(8f, DirectGroundMissiles.SearchConeDeg * (Screen.height / fov));

            // 对地 IR/TV：外小方框 + 空心十字；锁定后贴住目标，搜索时在屏幕中心闪烁
            if (ground && (irGuid || tvGuid))
            {
                bool locked = ph == DirectGroundMissiles.Phase.Locked &&
                              (DirectGroundMissiles.Locked != null || DirectGroundMissiles.GroundPointLocked);
                string gstatus;
                Color gsc;
                if (locked)
                {
                    gstatus = irGuid ? DirectGroundUiText.T("hud_ir_locked") : DirectGroundUiText.T("hud_tv_locked", "TV 已锁定 · R 发射");
                    gsc = Red;
                }
                else if (ph == DirectGroundMissiles.Phase.Warming)
                {
                    gstatus = irGuid ? DirectGroundUiText.T("hud_ir_warm", "IR 预热中…") : DirectGroundUiText.T("hud_tv_warm", "TV 预热中…");
                    gsc = Green;
                }
                else if (ph == DirectGroundMissiles.Phase.Searching)
                {
                    gstatus = irGuid ? DirectGroundUiText.T("hud_ir_search") : DirectGroundUiText.T("hud_tv_search", "TV 搜索中…");
                    gsc = Green;
                }
                else
                {
                    gstatus = irGuid ? DirectGroundUiText.T("hud_ir_idle") : DirectGroundUiText.T("hud_tv_idle", "TV 待机 · R 锁定");
                    gsc = Dim;
                }
                Vector2 mp = center;
                if (locked)
                {
                    Vector3 tp = DirectGroundMissiles.Locked != null && !DirectGroundMissiles.Locked.IsDestroyed
                        ? DirectGroundMissiles.Locked.transform.position
                        : DirectGroundMissiles.GroundPoint;
                    Vector2 sp;
                    if (DirectGroundAim.Project(tp, out sp)) mp = sp;
                }
                // 未启用导引头（Off）时不画/不闪；预热/搜索才闪，锁定常亮
                bool seekerOn = ph == DirectGroundMissiles.Phase.Warming || ph == DirectGroundMissiles.Phase.Searching;
                bool on = locked || (seekerOn && (((int)(Time.unscaledTime / 0.35f)) % 2 == 0));
                if (on) DrawSmallBoxCross(mp, 11f, gsc);
                Label(new Rect(center.x - 260, Screen.height - 168, 520, 24), gstatus, gsc, 15, TextAnchor.MiddleCenter);
                return;
            }

            bool ir = irGuid;
            if (ir) conePx *= 0.4f; // IR 圈缩小到 2/5

            string status;
            Color sc;
            if (ph == DirectGroundMissiles.Phase.Locked && DirectGroundMissiles.Locked != null)
            {
                status = ir ? DirectGroundUiText.T("hud_ir_locked") : DirectGroundUiText.T("hud_radar_locked");
                sc = Red;
                Vector2 sp;
                if (DirectGroundAim.Project(DirectGroundMissiles.Locked.transform.position, out sp))
                {
                    if (ir)
                    {
                        // IR 锁定：红圈跟随目标
                        DrawCircle(sp, conePx, Red, 2f);
                    }
                    else
                    {
                        // 雷达弹：绿框 + 绿菱形；红色双空心圈（闪烁）
                        MarkSquare(sp, 18f, Green);
                        MarkDiamond(sp, 15f, Green);
                        bool on = ((int)(Time.unscaledTime / 0.25f)) % 2 == 0;
                        if (on)
                        {
                            float rr = Mathf.Max(6f, 1.05f * (Screen.height / fov));
                            DrawCircle(sp, rr, Red, 2.2f);
                            DrawCircle(sp, rr * 0.85f, Red, 2.2f);
                        }
                    }
                }
            }
            else if (ph == DirectGroundMissiles.Phase.Searching || ph == DirectGroundMissiles.Phase.Warming)
            {
                bool warming = ph == DirectGroundMissiles.Phase.Warming;
                status = warming
                    ? (ir ? DirectGroundUiText.T("hud_ir_warm", "IR 预热中…") : DirectGroundUiText.T("hud_radar_warm", "导引头预热中…"))
                    : (ir ? DirectGroundUiText.T("hud_ir_search") : DirectGroundUiText.T("hud_radar_search"));
                sc = Green;
                bool on = ((int)(Time.unscaledTime / 0.35f)) % 2 == 0;
                if (on)
                {
                    Vector2 ringCenter = center;
                    if (ir)
                    {
                        // IR 搜索圈跟随炮塔实际指向（不是屏幕中心）
                        var main = DirectGroundWeapons.Main;
                        Vector3 origin = DirectGroundState.Host != null ? DirectGroundState.Host.transform.position : Vector3.zero;
                        Vector3 dir = DirectGroundState.Host != null ? DirectGroundState.Host.transform.forward : Vector3.forward;
                        if (main != null)
                        {
                            origin = DirectGroundWeapons.MainMuzzle;
                            dir = DirectGroundWeapons.ForwardOf(main);
                        }
                        Vector2 sp;
                        if (DirectGroundAim.Project(origin + dir.normalized * 600f, out sp)) ringCenter = sp;
                    }
                    DrawCircle(ringCenter, conePx, Green, 2f);
                }
            }
            else
            {
                status = ir ? DirectGroundUiText.T("hud_ir_idle") : DirectGroundUiText.T("hud_radar_idle");
                sc = Dim;
            }
            Label(new Rect(center.x - 260, Screen.height - 168, 520, 24), status, sc, 15, TextAnchor.MiddleCenter);
        }

        private static void DrawAmmoBar()
        {
            Ensure();
            var main = DirectGroundWeapons.Main;
            if (main == null) return;
            var cfg = DirectGroundConfig.Loaded;
            var slots = DirectGroundWeapons.BarSlots;
            int n = slots.Count;
            if (n == 0) return;

            // 所有格子固定为同样大小的正方形
            float cw = 56f, ch = 56f, gap = 6f;
            float total = n * cw + (n - 1) * gap;
            float x0 = Screen.width * 0.5f - total * 0.5f;
            float y = Screen.height - 96f;
            // Gun / CIWS / 纯导弹发射器都走同一套装填状态（WeaponSystem 基类字段）
            var reloadWs = DirectGroundWeapons.MainReloadingSystem();
            bool reloading = reloadWs != null;
            float prog = reloading ? DirectGroundWeapons.ReloadProgress(reloadWs) : 1f;
            float reloadRemain = reloading ? DirectGroundWeapons.ReloadRemaining(reloadWs) : 0f;

            for (int i = 0; i < n; i++)
            {
                var s = slots[i];
                Rect cell = new Rect(x0 + i * (cw + gap), y, cw, ch);
                string key = i < cfg.AmmoKeys.Length ? KeyLabel(cfg.AmmoKeys[i]) : (i + 1).ToString();
                bool sel = DirectGroundWeapons.IsBarSlotSelected(i);

                string name, count;
                bool cellReloading = false;
                float cellProg = 1f, cellRemain = 0f;
                if (s.Ammo != null)
                {
                    name = DirectGroundWeapons.AmmoName(s.Ammo);
                    count = DirectGroundWeapons.AmmoCount(s.Ammo).ToString();
                    // 主武器 / 导弹组各自显示装填状态（SharesReloadWith 联动方装填也会亮）
                    var cellWs = s.IsMain
                        ? reloadWs
                        : DirectGroundWeapons.ReloadingSystemOf(s.Group);
                    if (sel && cellWs != null)
                    {
                        cellReloading = true;
                        cellProg = s.IsMain ? prog : DirectGroundWeapons.ReloadProgress(cellWs);
                        cellRemain = s.IsMain ? reloadRemain : DirectGroundWeapons.ReloadRemaining(cellWs);
                    }
                }
                else
                {
                    var a = DirectGroundWeapons.CurrentAmmoOf(s.Group);
                    name = a != null ? DirectGroundWeapons.AmmoName(a) : (s.Group != null ? s.Group.Name : "?");
                    count = a != null ? DirectGroundWeapons.AmmoCount(a).ToString() : "0";
                }
                DrawCell(cell, key, name, count, sel, cellReloading, cellProg, cellRemain);
            }

            // 指令线制导模式（仅当导弹组是线导/无线电指令时显示）
            try
            {
                var ma = DirectGroundMissiles.ActiveAmmo;
                if (ma != null && ma._ap != null && DirectGroundMissiles.IsManualLine(ma._ap))
                {
                    Rect cell = new Rect(x0 + n * (cw + gap) + 8f, y, cw, ch);
                    string key = cfg.LeadToggle != KeyCode.None ? KeyLabel(cfg.LeadToggle) : "-";
                    string txt = DirectGroundState.ManualLead
                        ? DirectGroundUiText.T("lead_auto", "自动提前量")
                        : DirectGroundUiText.T("lead_manual", "人工指令线");
                    DrawCell(cell, key, txt, "", DirectGroundState.ManualLead, false, 1f, 0f);
                }
            }
            catch { }

            // 副武器开火提示（所有非导弹副武器同时开火，不再切组）
            if (DirectGroundWeapons.HasNonMissileSecondary)
            {
                string vk = cfg.FireSecondary != KeyCode.None ? " [" + KeyLabel(cfg.FireSecondary) + "]" : "";
                Label(new Rect(Screen.width * 0.5f - 260, y - 24, 520, 20),
                    DirectGroundUiText.T("hud_secondary") + vk, Dim, 12, TextAnchor.MiddleCenter);
            }
        }

        private static void DrawCell(Rect r, string key, string name, string count, bool selected, bool reloading, float progress, float reloadRemain)
        {
            // 选中的底部方块用深黑背景
            Fill(r, selected ? new Color(0.005f, 0.005f, 0.005f, 0.95f) : new Color(0.08f, 0.09f, 0.10f, 0.62f));
            Color border = selected ? White : new Color(0.35f, 0.37f, 0.4f, 0.7f);
            if (reloading) border = Red;
            DrawRectOutline(r, border, selected ? 2f : 1f);
            if (!string.IsNullOrEmpty(key))
            {
                Rect kr = new Rect(r.x, r.y - 17f, r.width, 15f);
                Fill(kr, new Color(0.16f, 0.17f, 0.18f, 0.9f));
                Label(kr, key, White, 10, TextAnchor.MiddleCenter);
            }
            Color c = reloading ? Red : White;
            // 名称自适应换行（最多两行），不再截断
            LabelWrap(new Rect(r.x + 2, r.y + 5, r.width - 4, 28), name, c, 9, TextAnchor.MiddleCenter);
            // 装填中第二行显示具体剩余秒数，其它情况显示数量
            string lower = reloading && reloadRemain > 0.01f
                ? reloadRemain.ToString("0.0") + "s"
                : count;
            Label(new Rect(r.x + 3, r.y + 34, r.width - 6, 16), lower, c, 11, TextAnchor.MiddleCenter);
            if (reloading)
                DrawArc(new Vector2(r.center.x, r.center.y), 22f, 90f, -360f * Mathf.Clamp01(progress), Green, 3f);
        }

        private static void DrawMessage()
        {
            string m = DirectGroundState.CurrentMessage;
            if (string.IsNullOrEmpty(m)) return;
            Label(new Rect(Screen.width * 0.5f - 300, Screen.height - 130f, 600, 24), m, Yellow, 16, TextAnchor.MiddleCenter);
        }

        // ---------- 图元 ----------

        private static void Fill(Rect r, Color c)
        {
            Color old = GUI.color; GUI.color = c; GUI.DrawTexture(r, _white); GUI.color = old;
        }

        private static void FillCircle(float cx, float cy, float r, Color c)
        {
            Color old = GUI.color; GUI.color = c;
            GUI.DrawTexture(new Rect(cx - r, cy - r, r * 2f, r * 2f), _circle);
            GUI.color = old;
        }

        private static void Label(Rect r, string text, Color c, int size, TextAnchor align)
        {
            var st = new GUIStyle(_text) { fontSize = size, alignment = align, clipping = TextClipping.Clip };
            Color old = GUI.color; GUI.color = c; GUI.Label(r, text, st); GUI.color = old;
        }

        /// <summary>自动换行的文字（用于底部弹药格名称等窄区域）。</summary>
        private static void LabelWrap(Rect r, string text, Color c, int size, TextAnchor align)
        {
            var st = new GUIStyle(_text) { fontSize = size, alignment = align, clipping = TextClipping.Clip, wordWrap = true };
            Color old = GUI.color; GUI.color = c; GUI.Label(r, text, st); GUI.color = old;
        }

        private static string Fit(string s, float width, int size)
        {
            if (string.IsNullOrEmpty(s)) return "";
            try { return s.Length > 18 ? s.Substring(0, 17) + "…" : s; }
            catch { return s; }
        }

        private static void DrawRectOutline(Rect r, Color c, float w)
        {
            Fill(new Rect(r.x, r.y, r.width, w), c);
            Fill(new Rect(r.x, r.yMax - w, r.width, w), c);
            Fill(new Rect(r.x, r.y, w, r.height), c);
            Fill(new Rect(r.xMax - w, r.y, w, r.height), c);
        }

        private static void DrawLine(Vector2 a, Vector2 b, float thickness, Color c)
        {
            Vector2 d = b - a; float len = d.magnitude;
            if (len < 0.01f) return;
            Matrix4x4 old = GUI.matrix;
            float ang = Mathf.Atan2(d.y, d.x) * Mathf.Rad2Deg;
            GUIUtility.RotateAroundPivot(ang, a);
            // 软边纹理 + Bilinear，缓和 1px 白贴图拉伸的锯齿
            Color oc = GUI.color; GUI.color = c;
            GUI.DrawTexture(new Rect(a.x, a.y, len, thickness), _lineTex, ScaleMode.StretchToFill);
            GUI.color = oc;
            GUI.matrix = old;
        }

        /// <summary>从小圆边缘画到方框边缘，线段不进入方框内部。</summary>
        private static void DrawClipLine(Vector2 a, float aRadius, Vector2 b, float bHalf, Color col, float w)
        {
            Vector2 d = b - a;
            float len = d.magnitude;
            if (len < 1e-3f) return;
            d /= len;
            float start = aRadius + 1f;
            float edge = bHalf / Mathf.Max(0.0001f, Mathf.Max(Mathf.Abs(d.x), Mathf.Abs(d.y)));
            float end = len - edge - 1f;
            if (end <= start + 1f) return;
            DrawLine(a + d * start, a + d * end, w, col);
        }

        private static void DrawCircle(Vector2 c, float radius, Color col, float w)
        {
            int n = 24;
            Vector2 prev = c + new Vector2(radius, 0);
            for (int i = 1; i <= n; i++)
            {
                float a = i * Mathf.PI * 2f / n;
                Vector2 p = c + new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * radius;
                DrawLine(prev, p, w, col);
                prev = p;
            }
        }

        private static void DrawArc(Vector2 c, float radius, float startDeg, float sweepDeg, Color col, float w)
        {
            int n = 24;
            float s = startDeg * Mathf.Deg2Rad;
            float e = (startDeg + sweepDeg) * Mathf.Deg2Rad;
            Vector2 prev = c + new Vector2(Mathf.Cos(s), -Mathf.Sin(s)) * radius;
            for (int i = 1; i <= n; i++)
            {
                float a = Mathf.Lerp(s, e, (float)i / n);
                Vector2 p = c + new Vector2(Mathf.Cos(a), -Mathf.Sin(a)) * radius;
                DrawLine(prev, p, w, col);
                prev = p;
            }
        }

        private static void DrawSquareCorners(Vector2 c, float half, Color col, float w)
        {
            float arm = Mathf.Min(18f, half * 0.6f);
            // 左上
            DrawLine(new Vector2(c.x - half, c.y - half), new Vector2(c.x - half + arm, c.y - half), w, col);
            DrawLine(new Vector2(c.x - half, c.y - half), new Vector2(c.x - half, c.y - half + arm), w, col);
            // 右上
            DrawLine(new Vector2(c.x + half, c.y - half), new Vector2(c.x + half - arm, c.y - half), w, col);
            DrawLine(new Vector2(c.x + half, c.y - half), new Vector2(c.x + half, c.y - half + arm), w, col);
            // 左下
            DrawLine(new Vector2(c.x - half, c.y + half), new Vector2(c.x - half + arm, c.y + half), w, col);
            DrawLine(new Vector2(c.x - half, c.y + half), new Vector2(c.x - half, c.y + half - arm), w, col);
            // 右下
            DrawLine(new Vector2(c.x + half, c.y + half), new Vector2(c.x + half - arm, c.y + half), w, col);
            DrawLine(new Vector2(c.x + half, c.y + half), new Vector2(c.x + half, c.y + half - arm), w, col);
        }

        private static void MarkSquare(Vector2 c, float s, Color col)
        {
            DrawLine(new Vector2(c.x - s, c.y - s), new Vector2(c.x + s, c.y - s), 1.5f, col);
            DrawLine(new Vector2(c.x + s, c.y - s), new Vector2(c.x + s, c.y + s), 1.5f, col);
            DrawLine(new Vector2(c.x + s, c.y + s), new Vector2(c.x - s, c.y + s), 1.5f, col);
            DrawLine(new Vector2(c.x - s, c.y + s), new Vector2(c.x - s, c.y - s), 1.5f, col);
        }

        private static void MarkDiamond(Vector2 c, float s, Color col)
        {
            DrawLine(c + new Vector2(0, -s), c + new Vector2(s, 0), 1.5f, col);
            DrawLine(c + new Vector2(s, 0), c + new Vector2(0, s), 1.5f, col);
            DrawLine(c + new Vector2(0, s), c + new Vector2(-s, 0), 1.5f, col);
            DrawLine(c + new Vector2(-s, 0), c + new Vector2(0, -s), 1.5f, col);
        }

        private static void MarkTriangle(Vector2 c, float s, Color col)
        {
            DrawLine(c + new Vector2(0, -s), c + new Vector2(s, s), 1.5f, col);
            DrawLine(c + new Vector2(s, s), c + new Vector2(-s, s), 1.5f, col);
            DrawLine(c + new Vector2(-s, s), c + new Vector2(0, -s), 1.5f, col);
        }

        internal static string KeyLabel(KeyCode k)
        {
            string s = k.ToString();
            if (s.StartsWith("Alpha")) return s.Substring(5);
            if (s.StartsWith("Keypad")) return "Num" + s.Substring(6);
            if (s == "Mouse0") return "LMB";
            if (s == "Mouse1") return "RMB";
            if (s == "Mouse2") return "MMB";
            if (s == "LeftShift") return "LShift";
            if (s == "LeftControl") return "LCtrl";
            if (s == "LeftAlt") return "LAlt";
            if (s == "None") return "-";
            return s;
        }
    }
}
