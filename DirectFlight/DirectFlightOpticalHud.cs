using System;
using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// 直升机绿色 HUD（2026-12-06 用户，仿图1/图2/图5/图6）：
    ///   - 第三人称与光学视角都显示左侧状态（RPM/COLL/SPD/AGM/AAM/FLR/FireRate）
    ///     和右侧垂直速度/雷达高度（图6）；
    ///   - 仅光学视角（V）显示窗口四角括号、顶部航向带、中心角标准星、中心距离（图1/图2）、
    ///     底部发射射界：外角括号 + 竖长方形（允许发射射界）+ 十字（光学指向相对位置）+ MSL READY（图5）。
    /// 全部细线绿色，尺寸按 1080p 缩放。
    /// </summary>
    internal static class DirectFlightOpticalHud
    {
        private static Color Green { get { return new Color(0.2f, 1f, 0.3f, 0.95f); } }
        private static Color GreenDim { get { return new Color(0.2f, 1f, 0.3f, 0.55f); } }
        private static Color Red { get { return new Color(1f, 0.3f, 0.3f, 0.95f); } }
        // 绿色 UI 的浅深绿底（用户 2026-12-06：看不清，加抗锯齿 + 淡深绿底）
        private static Color PanelBg { get { return new Color(0.015f, 0.10f, 0.035f, 0.42f); } }

        private static Texture2D _lineTex;
        private static Texture2D _px;

        private static float S { get { return Mathf.Max(0.6f, Screen.height / 1080f); } }

        internal static void Draw()
        {
            try
            {
                if (!DirectFlightState.IsActive) return;
                Helicopter h = DirectFlightState.Heli;
                if (h == null || h.transform == null) return;
                if (DirectFlightMissileView.ViewActive) { DrawMissileViewHud(); return; }
                // 左侧状态：第三人称与光学显示；第一人称沿用原白色 HUD，避免叠字
                if (DirectFlightFocus.OpticalActive || !DirectFlightMoreCamera.IsFirstPerson())
                    DrawStatus(h);
                DrawAmmoBar(true);
                DrawGroundSeekerLock(h);
                if (DirectFlightFocus.OpticalActive) DrawOptical(h);
                else if (!DirectFlightMoreCamera.IsFirstPerson()) DrawThirdPersonCenter(h);
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 光学 HUD 异常: " + e);
            }
        }

        // ================= 左侧状态 / 右侧垂直速度（常显） =================

        private static void DrawStatus(Helicopter h)
        {
            float s = S;
            int fs = Mathf.Clamp(Mathf.RoundToInt(24f * s), 10, 34);
            float lineH = 30f * s;
            // 对齐图11左侧红框区域（避开 RWR 圆盘）
            // 左栏 x 与右栏镜像；垂直居中（下面按行数算 y）
            float x = Screen.width * 0.22f;

            float rpm = 0f;
            try { if (h._hfcs != null) rpm = h._hfcs.GetRelativeRPM(0) * 100f; } catch { }
            float coll = DirectFlightHeli.Collective01 * 100f;
            float spd = 0f;
            try { spd = Mathf.Abs(h.getVelocityInKnots()) * 1.852f; } catch { }

            string curName = DirectFlightWeapons.CurrentWeaponName();
            int curRem = DirectFlightWeapons.CurrentAmmoRemaining();
            string cur = "> " + curName + (curRem >= 0 ? "  " + curRem : "");
            int aam = DirectFlightWeapons.AirToAirRemaining();
            string aamName = DirectFlightWeapons.AirToAirName();
            int flr = DirectFlightWeapons.ChaffRemaining(h);

            float climbPct = DirectFlightHeli.HoverClimb * 100f;
            string climbTxt = (climbPct > 0.5f ? "+" : "") + climbPct.ToString("0") + "%";
            string hoverLine = DirectFlightHeli.HoverMode
                ? "HOVER  CLIMB " + climbTxt
                : "COLL " + coll.ToString("0") + "%";
            string[] lines =
            {
                "RPM " + rpm.ToString("0") + "%",
                hoverLine,
                "SPD " + spd.ToString("0") + " km/h",
                cur,
                "AAM " + aam + (string.IsNullOrEmpty(aamName) ? "" : "  " + aamName),
                "FLR " + flr,
                "FireRate HIGH",
            };
            // 左栏整体在屏幕垂直中间
            float y = Screen.height * 0.5f - (lines.Length - 1) * lineH * 0.5f;
            for (int i = 0; i < lines.Length; i++)
                Label(new Vector2(x, y + i * lineH), lines[i], fs, TextAnchor.MiddleLeft, Green, 560f * s);

            // 右侧：垂直速度标尺 + 雷达高度；与左栏镜像（x=78%）并同样垂直居中
            float cx = Screen.width * 0.78f;
            // 雷达 PPI 方形面板打开时占住屏幕右侧 → 整块高度显示器左移，避免被面板盖住（2026-12-06 用户）。
            // 右缘 = cx + 16*s（文字起点）+ 220*s（文字宽度），预留 12px 间距；左移后不越过屏幕中线太多。
            try
            {
                Rect ppi;
                if (DirectFlightPpi.TryGetSquareRect(h, out ppi))
                {
                    float rightExtent = 236f * s;
                    cx = Mathf.Min(cx, ppi.x - 12f - rightExtent);
                    cx = Mathf.Max(cx, Screen.width * 0.55f);
                }
            }
            catch { }
            float cy = Screen.height * 0.5f;
            float half = 130f * s;
            float vs = DirectFlightHeli.VerticalSpeedMps;
            Seg(new Vector2(cx, cy - half), new Vector2(cx, cy + half), 1.4f * s, GreenDim);
            for (int i = -4; i <= 4; i++)
            {
                float yy = cy + half * i / 4f;
                float len = (i % 2 == 0) ? 10f * s : 6f * s;
                Seg(new Vector2(cx - len, yy), new Vector2(cx + len, yy), 1.4f * s, GreenDim);
            }
            float my = cy - Mathf.Clamp(vs, -10f, 10f) / 10f * half;
            Seg(new Vector2(cx - 6f * s, my), new Vector2(cx + 6f * s, my), 2.2f * s, Green);
            Label(new Vector2(cx + 16f * s, my), vs.ToString("0.0") + " m/s",
                fs, TextAnchor.MiddleLeft, Green, 220f * s);

            float alt = 0f;
            try { alt = Mathf.Max(0f, (h.transform.position.y - h.SurfaceHeightInUnity) * DirectFlightGeo.MeterPerUnit); } catch { }
            Label(new Vector2(cx - 16f * s, cy), alt.ToString("0") + " m",
                fs, TextAnchor.MiddleRight, Green, 220f * s);
        }

        // ================= MITL 导弹导引头视角 HUD =================

        private static void DrawMissileViewHud()
        {
            try
            {
                float s = S;
                float hgt = Screen.height;
                Vector2 center = new Vector2(Screen.width * 0.5f, hgt * 0.5f);
                Camera cam = DirectFlightHud.MainCam();
                Vector3 tp = DirectFlightMissileView.DesignatedUnit != null
                    && !DirectFlightMissileView.DesignatedUnit.IsDestroyed
                    ? DirectFlightMissileView.DesignatedUnit.transform.position
                    : DirectFlightMissileView.DesignatedPos;
                Vector2 sp = center;
                bool onScreen = false;
                if (cam != null)
                {
                    Vector3 p = cam.WorldToScreenPoint(tp);
                    if (p.z > 0f) { sp = new Vector2(p.x, hgt - p.y); onScreen = true; }
                }
                if (onScreen)
                {
                    // 空心 X
                    float r1 = 7f * s, r2 = 16f * s;
                    Vector2 d = new Vector2(0.7071f, 0.7071f), e = new Vector2(0.7071f, -0.7071f);
                    Color y = new Color(1f, 0.9f, 0.25f, 0.95f);
                    Seg(sp + d * r1, sp + d * r2, 1.8f * s, y);
                    Seg(sp - d * r1, sp - d * r2, 1.8f * s, y);
                    Seg(sp + e * r1, sp + e * r2, 1.8f * s, y);
                    Seg(sp - e * r1, sp - e * r2, 1.8f * s, y);
                }
                Vector2 aim = DirectFlightMissileView.AimLocked && onScreen ? sp : center;
                float half = 26f * s, gap = 7f * s;
                RectOutline(new Rect(aim.x - half, aim.y - half, half * 2f, half * 2f), 1.8f * s, Color.white);
                Seg(new Vector2(aim.x, aim.y - gap), new Vector2(aim.x, aim.y - half), 1.8f * s, Color.white);
                Seg(new Vector2(aim.x, aim.y + gap), new Vector2(aim.x, aim.y + half), 1.8f * s, Color.white);
                Seg(new Vector2(aim.x - gap, aim.y), new Vector2(aim.x - half, aim.y), 1.8f * s, Color.white);
                Seg(new Vector2(aim.x + gap, aim.y), new Vector2(aim.x + half, aim.y), 1.8f * s, Color.white);
                int fs = Mathf.Clamp(Mathf.RoundToInt(16f * s), 10, 26);
                Label(new Vector2(center.x, center.y + 46f * s),
                    DirectFlightMissileView.AimLocked ? "已锁定" : "解锁 · 移动视角",
                    fs, TextAnchor.MiddleCenter,
                    DirectFlightMissileView.AimLocked ? Green : new Color(1f, 0.9f, 0.25f), 320f * s);
                Label(new Vector2(center.x, hgt - 96f * s),
                    "左键 解锁/锁定   滚轮 变倍   右键 8x/24x   N 热像/TV   M 退出",
                    fs, TextAnchor.MiddleCenter, new Color(0.75f, 0.78f, 0.8f, 0.9f), 760f * s);
                Label(new Vector2(center.x, hgt - 124f * s),
                    "倍率 " + DirectFlightMissileView.ViewZoom.ToString("0.#") + "x   " +
                    (DirectFlightMissileView.ViewThermal ? "热像" : "FLIR-TV"),
                    fs, TextAnchor.MiddleCenter, Green, 420f * s);
            }
            catch { }
        }

        // ================= 对地导引头锁定标识（IR/TV/雷达，地面 mod 同款流程） =================

        private static void DrawGroundSeekerLock(Helicopter h)
        {
            try
            {
                if (!DirectFlightGroundSeeker.IsCurrentSelectedGroundSeeker) return;
                float s = S;
                float hgt = Screen.height;
                int fs = Mathf.Clamp(Mathf.RoundToInt(15f * s), 9, 24);
                var ph = DirectFlightGroundSeeker.State;
                Color col;
                string txt;
                bool locked = ph == DirectFlightGroundSeeker.Phase.Locked;
                bool blink = ((int)(Time.unscaledTime / 0.35f)) % 2 == 0;
                if (locked)
                {
                    col = Red;
                    txt = "SEEKER LOCKED · B 发射";
                }
                else if (ph == DirectFlightGroundSeeker.Phase.Warming)
                {
                    col = Green;
                    txt = "SEEKER WARM…";
                }
                else if (ph == DirectFlightGroundSeeker.Phase.Searching)
                {
                    col = Green;
                    txt = "SEEKER SEARCH · R 锁定";
                }
                else
                {
                    col = GreenDim;
                    txt = "SEEKER OFF · R 搜索";
                    blink = true;
                }

                Label(new Vector2(Screen.width * 0.5f, hgt - 168f * s), txt, fs,
                    TextAnchor.MiddleCenter, col, 520f * s);

                if (locked)
                {
                    Vector2 mp = new Vector2(Screen.width * 0.5f, hgt * 0.5f);
                    Vector3 world = DirectFlightGroundSeeker.LockedUnit != null
                        && !DirectFlightGroundSeeker.LockedUnit.IsDestroyed
                        ? DirectFlightGroundSeeker.LockedUnit.transform.position
                        : DirectFlightGroundSeeker.LockedPoint;
                    Camera cam = DirectFlightHud.MainCam();
                    if (cam != null)
                    {
                        Vector3 sp = cam.WorldToScreenPoint(world);
                        if (sp.z > 0f) mp = new Vector2(sp.x, hgt - sp.y);
                    }
                    // 白色空心十字在方框内部（不是框外短标）
                    float half = 11f * s;
                    float pad = 3f * s;
                    float gap = 2.5f * s;
                    Color icon = Color.white;
                    RectOutline(new Rect(mp.x - half, mp.y - half, half * 2f, half * 2f), 1.6f * s, icon);
                    Seg(new Vector2(mp.x - half + pad, mp.y), new Vector2(mp.x - gap, mp.y), 1.6f * s, icon);
                    Seg(new Vector2(mp.x + gap, mp.y), new Vector2(mp.x + half - pad, mp.y), 1.6f * s, icon);
                    Seg(new Vector2(mp.x, mp.y - half + pad), new Vector2(mp.x, mp.y - gap), 1.6f * s, icon);
                    Seg(new Vector2(mp.x, mp.y + gap), new Vector2(mp.x, mp.y + half - pad), 1.6f * s, icon);
                }
                else if (ph == DirectFlightGroundSeeker.Phase.Searching && blink)
                {
                    float half = 11f * s;
                    Vector2 mp = new Vector2(Screen.width * 0.5f, hgt * 0.5f);
                    RectOutline(new Rect(mp.x - half, mp.y - half, half * 2f, half * 2f), 1.4f * s, Green);
                }
            }
            catch { }
        }

        // ================= 底部方形弹药条（地面 mod 同款；直升机/固定翼通用） =================

        internal static void DrawAmmoBar(bool heli)
        {
            try
            {
                DirectFlightWeapons.AmmoBarHover = false;
                int n = DirectFlightWeapons.BarSlotCount();
                if (n <= 0) return;
                float s = S;
                float cw = 56f * s, ch = 56f * s, gap = 6f * s;
                float total = n * cw + (n - 1) * gap;
                float x0 = Screen.width * 0.5f - total * 0.5f;
                float y = Screen.height - 96f * s;
                Color white = new Color(0.95f, 0.96f, 0.98f, 0.95f);
                Color dim = new Color(0.35f, 0.37f, 0.4f, 0.75f);
                Vector2 mouse = new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y);
                // 鼠标被锁定/隐藏时（鼠标飞控）Input.mousePosition 停在锁定前的位置，
                // 可能正好压在弹药条上 → 会一直判定 hover，导致 Mouse0 副武器永远被抑制开不了火。
                bool cursorUsable = Cursor.visible && Cursor.lockState != CursorLockMode.Locked;
                bool hoverAny = false;
                for (int i = 0; i < n; i++)
                {
                    Rect cell = new Rect(x0 + i * (cw + gap), y, cw, ch);
                    bool ciws = DirectFlightWeapons.BarSlotIsCiws(i); // CIWS 常黑、不可手动选
                    bool sel = !ciws && DirectFlightWeapons.BarSlotSelected(i);
                    bool hover = cursorUsable && cell.Contains(mouse);
                    if (hover) hoverAny = true;
                    Fill(cell, ciws ? new Color(0.01f, 0.01f, 0.01f, 0.92f)
                                   : sel ? new Color(0.005f, 0.005f, 0.005f, 0.95f)
                                         : new Color(0.08f, 0.09f, 0.10f, 0.62f));
                    RectOutline(cell, ciws ? 1f : (sel ? 2f : 1f), ciws ? dim : (sel ? white : dim));
                    // 键位号（CIWS 不显示数字）
                    Label(new Vector2(cell.x + 4f * s, cell.y + 2f * s), ciws ? "—" : (i + 1).ToString(),
                        Mathf.Clamp(Mathf.RoundToInt(10f * s), 8, 16), TextAnchor.UpperLeft, ciws ? dim : white, 24f * s);
                    // 名称自适应换行（与地面 mod 弹药格一致，最多两行，不截断）
                    string name = DirectFlightWeapons.BarSlotName(i);
                    int rem = DirectFlightWeapons.BarSlotAmmo(i);
                    LabelWrap(new Rect(cell.x + 1f * s, cell.y + 12f * s, cw - 2f * s, 22f * s), name,
                        Mathf.Clamp(Mathf.RoundToInt(9f * s), 8, 14), TextAnchor.MiddleCenter,
                        ciws ? dim : (sel ? white : dim));
                    Label(new Vector2(cell.center.x, cell.y + 42f * s), rem >= 0 ? rem.ToString() : "-",
                        Mathf.Clamp(Mathf.RoundToInt(11f * s), 8, 16), TextAnchor.MiddleCenter,
                        ciws ? dim : (sel ? white : dim), cw - 6f * s);
                    if (!ciws && hover && Event.current != null
                        && Event.current.type == EventType.MouseDown && Event.current.button == 0)
                    {
                        DirectFlightWeapons.SelectBarSlot(i);
                        Event.current.Use();
                    }
                }
                DirectFlightWeapons.AmmoBarHover = hoverAny;
                // 底部提示：数字键/点击选武器 · Mouse0 副武器
                Label(new Vector2(Screen.width * 0.5f, y - 14f * s),
                    heli ? DirectFlightUI.Get("AmmoBarHintHeli", "B 选中武器   R 导引头   Mouse0 副武器")
                         : DirectFlightUI.Get("AmmoBarHintFw", "数字键/点击 选武器   Mouse0 机炮   V 切换"),
                    Mathf.Clamp(Mathf.RoundToInt(11f * s), 8, 16), TextAnchor.MiddleCenter, dim, 560f * s);
            }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 弹药条异常: " + e.Message); }
        }

        private static void Fill(Rect r, Color c)
        {
            Color old = GUI.color;
            GUI.color = c;
            GUI.DrawTexture(r, Pixel(), ScaleMode.StretchToFill);
            GUI.color = old;
        }

        // ================= 第三人称中心：姿态指示器 + 速度矢量（图8） =================

        private static void DrawThirdPersonCenter(Helicopter h)
        {
            float s = S;
            float thick = Mathf.Max(1.1f, 1.5f * s);
            float cx = Screen.width * 0.5f;
            float cy = Screen.height * 0.5f;

            // ---- 姿态指示器（图12）：不做俯仰，只随滚转；中央 W + 左右两段延伸后裁剪 ----
            float bank = Mathf.Atan2(h.transform.right.y, h.transform.up.y) * Mathf.Rad2Deg;
            float ang = bank * Mathf.Deg2Rad;
            Vector2 dir = new Vector2(Mathf.Cos(ang), Mathf.Sin(ang));
            Vector2 perp = new Vector2(-dir.y, dir.x); // 屏幕坐标，dir 水平时 perp 向下
            Vector2 c = new Vector2(cx, cy);           // 固定高度，不做俯仰
            float hw = 55f * s;                        // W 半宽
            float depth = 14f * s;                     // W 上下折深
            float gap = 8f * s;                        // W 与两侧线之间的缺口
            float sideLen = 55f * s;                   // 两侧延伸段长度（到此外裁剪）

            // 中央 W（水线）
            Vector2 p0 = c - dir * hw - perp * depth;               // 左端（上）
            Vector2 p1 = c - dir * (hw * 0.5f) + perp * depth;      // 左谷
            Vector2 p2 = c - perp * depth;                          // 中央峰（上）
            Vector2 p3 = c + dir * (hw * 0.5f) + perp * depth;      // 右谷
            Vector2 p4 = c + dir * hw - perp * depth;               // 右端（上）
            Seg(p0, p1, thick, Green);
            Seg(p1, p2, thick, Green);
            Seg(p2, p3, thick, Green);
            Seg(p3, p4, thick, Green);

            // W 两端向外延伸一点，再裁剪（图12 左右两段平线）
            Vector2 qL0 = c - dir * (hw + gap) - perp * depth;
            Vector2 qR0 = c + dir * (hw + gap) - perp * depth;
            Seg(qL0, qL0 - dir * sideLen, thick, Green);
            Seg(qR0, qR0 + dir * sideLen, thick, Green);

            // ---- 速度矢量：从中心沿地面速度方向；长度按地速（60kt 满量程，前=上）----
            float kt = 0f;
            try { kt = Mathf.Abs(h.getVelocityInKnots()); } catch { }
            if (kt > 0.5f)
            {
                Vector3 loc = h.transform.InverseTransformDirection(DirectFlightHeli.VelocityVec);
                float vAng = Mathf.Atan2(loc.x, loc.z); // 0=向前
                Vector2 vdir = new Vector2(Mathf.Sin(vAng), -Mathf.Cos(vAng));
                Vector2 vperp = new Vector2(-vdir.y, vdir.x);
                float len = Mathf.Clamp(kt / 60f, 0.08f, 1f) * 95f * s;
                Vector2 o = new Vector2(cx, cy);
                Vector2 tip = o + vdir * len;
                Seg(o, tip, thick, Green);
                // 尾部 V（图8 线末端的 V）
                Vector2 back = -vdir;
                Seg(o, o + back * (7f * s) + vperp * (5f * s), thick, Green);
                Seg(o, o + back * (7f * s) - vperp * (5f * s), thick, Green);
                // 箭头（尖端）
                Seg(tip, tip + back * (9f * s) + vperp * (6f * s), thick, Green);
                Seg(tip, tip + back * (9f * s) - vperp * (6f * s), thick, Green);
            }
        }

        private static float NormEuler(float a)
        {
            a %= 360f;
            if (a > 180f) a -= 360f;
            return a;
        }

        // ================= 光学视角专属 =================

        private static void DrawOptical(Helicopter h)
        {
            float s = S;
            float w = Screen.width, hgt = Screen.height;
            float cx = w * 0.5f, cy = hgt * 0.5f;
            float thick = Mathf.Max(1.1f, 1.5f * s);

            // ---- 窗口四角括号 ----
            float l = w * 0.10f, r = w * 0.90f, t = hgt * 0.14f, b = hgt * 0.86f;
            float arm = 26f * s;
            // 左上
            Seg(new Vector2(l, t), new Vector2(l + arm, t), thick, Green);
            Seg(new Vector2(l, t), new Vector2(l, t + arm), thick, Green);
            // 右上
            Seg(new Vector2(r, t), new Vector2(r - arm, t), thick, Green);
            Seg(new Vector2(r, t), new Vector2(r, t + arm), thick, Green);
            // 左下
            Seg(new Vector2(l, b), new Vector2(l + arm, b), thick, Green);
            Seg(new Vector2(l, b), new Vector2(l, b - arm), thick, Green);
            // 右下
            Seg(new Vector2(r, b), new Vector2(r - arm, b), thick, Green);
            Seg(new Vector2(r, b), new Vector2(r, b - arm), thick, Green);

            // ---- 顶部航向带（图1）----
            float ty = hgt * 0.105f;
            float tapeHalf = 190f * s;
            // 光学镜头下航向带显示光学视线方位（自由视角），否则显示机体航向
            float hdg = DirectFlightOpticalCamera.IsOpen
                ? DirectFlightOpticalCamera.HeadingDeg
                : ((h.transform.eulerAngles.y % 360f) + 360f) % 360f;
            int baseTick = Mathf.FloorToInt((hdg - 60f) / 5f) * 5;
            for (int deg = baseTick; deg <= baseTick + 120; deg += 5)
            {
                float off = Mathf.DeltaAngle(hdg, deg);
                if (Mathf.Abs(off) > 60f) continue;
                float xx = cx + off / 60f * tapeHalf;
                bool major = (deg % 30 == 0);
                bool mid = (deg % 10 == 0);
                float len = major ? 13f * s : (mid ? 9f * s : 5f * s);
                Seg(new Vector2(xx, ty), new Vector2(xx, ty + len), major ? thick : 1.1f * s, Green);
                if (major)
                {
                    int d = ((deg % 360) + 360) % 360;
                    Label(new Vector2(xx, ty + 24f * s), d.ToString("000"),
                        Mathf.Clamp(Mathf.RoundToInt(14f * s), 9, 22), TextAnchor.MiddleCenter, Green, 70f * s);
                }
            }
            // 当前航向倒三角
            Seg(new Vector2(cx - 7f * s, ty - 12f * s), new Vector2(cx + 7f * s, ty - 12f * s), thick, Green);
            Seg(new Vector2(cx - 7f * s, ty - 12f * s), new Vector2(cx, ty - 2f * s), thick, Green);
            Seg(new Vector2(cx + 7f * s, ty - 12f * s), new Vector2(cx, ty - 2f * s), thick, Green);
            // 外十字的竖线已从屏顶贯穿到屏底（见下方中心十字段），此处不再重复画航向带竖线
            float retHalf = 34f * s;

            // ---- 外十字标识（用户 2026-12-06）：竖线只在光学 UI 窗口内，且中心断开 ----
            float crossBottom = Mathf.Min(b, hgt * 0.70f);
            float sq = 7f * s;
            float vGap = sq + 4f * s; // 与横线在中心小方框处留同样的缺口
            Seg(new Vector2(cx, t), new Vector2(cx, cy - vGap), 1.2f * s, Green);
            Seg(new Vector2(cx, cy + vGap), new Vector2(cx, crossBottom), 1.2f * s, Green);
            RectOutline(new Rect(cx - sq, cy - sq, sq * 2f, sq * 2f), thick, Green);
            float hArm = 150f * s;
            Seg(new Vector2(cx - hArm, cy), new Vector2(cx - sq - 4f * s, cy), thick, Green);
            Seg(new Vector2(cx + sq + 4f * s, cy), new Vector2(cx + hArm, cy), thick, Green);
            // 外 X 字只在有 Focus 时显示（2026-12-06 用户）
            if (DirectFlightFocus.Valid)
            {
                float r1 = 18f * s, r2 = 34f * s;
                Seg(new Vector2(cx - r1, cy - r1), new Vector2(cx - r2, cy - r2), thick, Green);
                Seg(new Vector2(cx + r1, cy - r1), new Vector2(cx + r2, cy - r2), thick, Green);
                Seg(new Vector2(cx - r1, cy + r1), new Vector2(cx - r2, cy + r2), thick, Green);
                Seg(new Vector2(cx + r1, cy + r1), new Vector2(cx + r2, cy + r2), thick, Green);
            }
            Seg(new Vector2(cx - 1.5f * s, cy), new Vector2(cx + 1.5f * s, cy), thick, Green);
            Seg(new Vector2(cx, cy - 1.5f * s), new Vector2(cx, cy + 1.5f * s), thick, Green);

            // ---- 角标方框 = 光学吸附范围（固定角宽，随 FOV/倍率缩放；宽视场缩小）----
            Camera camBox = DirectFlightHud.MainCam();
            float fovBox = camBox != null ? Mathf.Max(0.1f, camBox.fieldOfView) : 60f;
            float snapDeg = DirectFlightConfig.Loaded != null ? DirectFlightConfig.Loaded.FocusSnapDeg : 1f;
            float boxHalf = Mathf.Tan(Mathf.Max(0.05f, snapDeg) * 0.5f * Mathf.Deg2Rad)
                          / Mathf.Tan(fovBox * 0.5f * Mathf.Deg2Rad) * Screen.height * 0.5f;
            boxHalf = Mathf.Clamp(boxHalf, 6f * s, Screen.height * 0.45f);
            float boxArm = Mathf.Min(boxHalf * 0.35f, 18f * s);
            // 四角 L 形角标
            Seg(new Vector2(cx - boxHalf, cy - boxHalf), new Vector2(cx - boxHalf + boxArm, cy - boxHalf), thick, Green);
            Seg(new Vector2(cx - boxHalf, cy - boxHalf), new Vector2(cx - boxHalf, cy - boxHalf + boxArm), thick, Green);
            Seg(new Vector2(cx + boxHalf, cy - boxHalf), new Vector2(cx + boxHalf - boxArm, cy - boxHalf), thick, Green);
            Seg(new Vector2(cx + boxHalf, cy - boxHalf), new Vector2(cx + boxHalf, cy - boxHalf + boxArm), thick, Green);
            Seg(new Vector2(cx - boxHalf, cy + boxHalf), new Vector2(cx - boxHalf + boxArm, cy + boxHalf), thick, Green);
            Seg(new Vector2(cx - boxHalf, cy + boxHalf), new Vector2(cx - boxHalf, cy + boxHalf - boxArm), thick, Green);
            Seg(new Vector2(cx + boxHalf, cy + boxHalf), new Vector2(cx + boxHalf - boxArm, cy + boxHalf), thick, Green);
            Seg(new Vector2(cx + boxHalf, cy + boxHalf), new Vector2(cx + boxHalf, cy + boxHalf - boxArm), thick, Green);

            // ---- 中心距离（Focus 或准星射线命中点，从光学相机位置量）----
            float dm = 0f;
            Camera camD = DirectFlightHud.MainCam();
            Vector3 from = camD != null ? camD.transform.position : h.transform.position;
            if (DirectFlightFocus.Valid)
                dm = Vector3.Distance(from, DirectFlightFocus.WorldPos) * DirectFlightGeo.MeterPerUnit;
            else if (camD != null)
            {
                try
                {
                    var hits = Physics.RaycastAll(new Ray(camD.transform.position, camD.transform.forward),
                        Mathf.Max(1f, DirectFlightFocus.MaxRangeUnity), ~0, QueryTriggerInteraction.Ignore);
                    if (hits != null && hits.Length > 0)
                    {
                        Array.Sort(hits, (a, b) => a.distance.CompareTo(b.distance));
                        for (int i = 0; i < hits.Length; i++)
                        {
                            ObjectBase ob = hits[i].collider != null
                                ? hits[i].collider.GetComponentInParent<ObjectBase>() : null;
                            if (ob != null && ReferenceEquals(ob, h)) continue;
                            dm = hits[i].distance * DirectFlightGeo.MeterPerUnit;
                            break;
                        }
                    }
                }
                catch { }
            }
            if (dm > 0.5f)
            {
                string ds = dm >= 1000f ? (dm / 1000f).ToString("0.00") + " km" : dm.ToString("0") + " m";
                Label(new Vector2(cx, cy + 68f * s), ds,
                    Mathf.Clamp(Mathf.RoundToInt(16f * s), 10, 26), TextAnchor.MiddleCenter, Green, 240f * s);
            }

            // ---- 底部（图11）：外层有角标长方形 = 光学镜头限界；内层竖长方形 = Focus 发射射界 ----
            // 光学限界：方位 ±80°（总 160°），上 35° / 下 60°；Focus 发射射界：左右 ±13°，投影到同一显示
            float limYaw = DirectFlightFocus.OpticalYawDeg;
            float limUp = DirectFlightFocus.OpticalUpDeg;
            float limDown = DirectFlightFocus.OpticalDownDeg;
            float fireYaw = DirectFlightFocus.FocusFireYawDeg;
            float zeroY = hgt * 0.782f;             // 俯仰 0° 的屏幕高度（图11 十字位置）
            float boxHalfW = w * 0.117f;            // 半宽（总宽约 450@1920）
            float boxH = hgt * 0.181f;              // 总高（约 195@1080）
            float hUp = boxH * limUp / (limUp + limDown);
            float hDown = boxH * limDown / (limUp + limDown);
            float topY = zeroY - hUp;
            float botY = zeroY + hDown;
            float limArm = 14f * s;
            // 四角角标（不是整框）
            Seg(new Vector2(cx - boxHalfW, topY), new Vector2(cx - boxHalfW + limArm, topY), thick, Green);
            Seg(new Vector2(cx - boxHalfW, topY), new Vector2(cx - boxHalfW, topY + limArm), thick, Green);
            Seg(new Vector2(cx + boxHalfW, topY), new Vector2(cx + boxHalfW - limArm, topY), thick, Green);
            Seg(new Vector2(cx + boxHalfW, topY), new Vector2(cx + boxHalfW, topY + limArm), thick, Green);
            Seg(new Vector2(cx - boxHalfW, botY), new Vector2(cx - boxHalfW + limArm, botY), thick, Green);
            Seg(new Vector2(cx - boxHalfW, botY), new Vector2(cx - boxHalfW, botY - limArm), thick, Green);
            Seg(new Vector2(cx + boxHalfW, botY), new Vector2(cx + boxHalfW - limArm, botY), thick, Green);
            Seg(new Vector2(cx + boxHalfW, botY), new Vector2(cx + boxHalfW, botY - limArm), thick, Green);

            // 内层竖长方形 = Focus 发射射界（±13° 投影到光学限界宽度上，高度取光学上下限）
            float innerHalf = boxHalfW * (fireYaw / limYaw);
            RectOutline(new Rect(cx - innerHalf, topY, innerHalf * 2f, botY - topY), thick, Green);

            // 光学镜头相对机体的实际偏置（稳定时不是鼠标输入值）：方位 ±80°、上 +35°/下 -60° 映射
            Vector3 optDir = DirectFlightOpticalCamera.Dir;
            if (optDir.sqrMagnitude < 1e-6f) optDir = h.transform.forward;
            Vector3 optLoc = h.transform.InverseTransformDirection(optDir);
            float yawOff = Mathf.Atan2(optLoc.x, Mathf.Max(0.001f, optLoc.z)) * Mathf.Rad2Deg;
            float pitchOff = Mathf.Asin(Mathf.Clamp(optLoc.y, -1f, 1f)) * Mathf.Rad2Deg;
            // 发射门控用内层射界（±13°），不是外层光学限界（±80°）
            bool inField = Mathf.Abs(yawOff) <= fireYaw && pitchOff <= limUp && pitchOff >= -limDown;
            Color fieldCol = inField ? Green : Red;
            float mx = cx + Mathf.Clamp(yawOff / limYaw, -1.25f, 1.25f) * boxHalfW;
            float my = pitchOff >= 0f
                ? zeroY - Mathf.Clamp(pitchOff / limUp, 0f, 1.25f) * hUp
                : zeroY + Mathf.Clamp(-pitchOff / limDown, 0f, 1.25f) * hDown;
            Seg(new Vector2(mx - 7f * s, my), new Vector2(mx + 7f * s, my), thick, fieldCol);
            Seg(new Vector2(mx, my - 7f * s), new Vector2(mx, my + 7f * s), thick, fieldCol);

            Label(new Vector2(cx, botY - 16f * s),
                inField ? "MSL READY" : "OUT OF FIELD",
                Mathf.Clamp(Mathf.RoundToInt(16f * s), 10, 26), TextAnchor.MiddleCenter, fieldCol, 260f * s);
        }

        // ================= 图元 =================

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

        private static Texture2D Pixel()
        {
            if (_px == null)
            {
                _px = new Texture2D(1, 1, TextureFormat.RGBA32, false);
                _px.SetPixel(0, 0, Color.white);
                _px.Apply();
            }
            return _px;
        }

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

        private static bool IsGreenUi(Color c)
        {
            return c.g > 0.5f && c.g > c.r * 1.4f + 0.08f && c.g > c.b * 1.4f + 0.08f;
        }

        private static void Seg(Vector2 a, Vector2 b, float thick, Color col)
        {
            // 只有绿色直升机 UI 线加薄描边；白/红等不加
            if (IsGreenUi(col)) SegRaw(a, b, thick + 0.8f * S, OutlineLine);
            SegRaw(a, b, thick, col);
        }

        private static void RectOutline(Rect r, float thick, Color col)
        {
            Vector2 tl = new Vector2(r.x, r.y), tr = new Vector2(r.xMax, r.y);
            Vector2 bl = new Vector2(r.x, r.yMax), br = new Vector2(r.xMax, r.yMax);
            Seg(tl, tr, thick, col); Seg(tr, br, thick, col);
            Seg(br, bl, thick, col); Seg(bl, tl, thick, col);
        }

        /// <summary>窄区域自动换行文字（弹药格名称；与地面 mod 的 LabelWrap 同口径）。</summary>
        private static void LabelWrap(Rect r, string s, int size, TextAnchor anchor, Color col)
        {
            var st = new GUIStyle(GUI.skin.label)
            {
                fontSize = Mathf.Max(8, size),
                alignment = anchor,
                wordWrap = true,
                clipping = TextClipping.Clip
            };
            st.normal.textColor = col;
            GUI.Label(r, s, st);
        }

        private static void Label(Vector2 p, string s, int size, TextAnchor anchor, Color col, float width)
        {
            var st = new GUIStyle(GUI.skin.label)
            {
                fontSize = Mathf.Max(8, size),
                alignment = anchor
            };
            st.normal.textColor = col;
            var stOut = new GUIStyle(st);
            stOut.normal.textColor = OutlineText;
            float x = anchor == TextAnchor.MiddleLeft ? p.x
                    : anchor == TextAnchor.MiddleRight ? p.x - width
                    : p.x - width * 0.5f;
            Rect r = new Rect(x, p.y - size * 0.8f, width, size * 1.9f);
            if (IsGreenUi(col))
            {
                float off = Mathf.Max(0.6f, 0.7f * S);
                GUI.Label(new Rect(r.x - off, r.y - off, r.width, r.height), s, stOut);
                GUI.Label(new Rect(r.x + off, r.y - off, r.width, r.height), s, stOut);
                GUI.Label(new Rect(r.x - off, r.y + off, r.width, r.height), s, stOut);
                GUI.Label(new Rect(r.x + off, r.y + off, r.width, r.height), s, stOut);
            }
            GUI.Label(r, s, st);
        }
    }
}
