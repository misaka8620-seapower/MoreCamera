using System;
using System.Collections.Generic;
using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// 直升机控制台（2026-12-07 用户：Ctrl+F11 打开）：
    ///   - 状态：RPM / 总距 / 速度 / 高度 / 离地 / 升降速度 / Focus / 当前武器；
    ///   - 控制：悬停、光学视角/模式、Focus、夜视、导弹视角、雷达、数据链、激光、切武器；
    ///   - 键位：直升机相关键位就地编辑（写回 directflight.cfg）。
    /// 与 F11 的 DirectFlight 管理面板并存；Ctrl+F11 只开这个控制台，F11 仍开管理面板。
    /// </summary>
    internal static class DirectFlightHeliConsole
    {
        internal static bool Visible { get; private set; }

        private static Rect _rect = new Rect(40f, 120f, 390f, 640f);
        private static Vector2 _scroll;

        /// <summary>控制台里可编辑的直升机键位（IniKey，对应 DirectFlightKeybinds.Rows）。</summary>
        private static readonly string[] HeliKeyRows =
        {
            "FocusKey", "HeliSelectedFireKey", "HeliSecondaryFireKey", "LaserToggleKey",
            "HeliOpticalKey", "HeliOpticalModeKey", "ThirdPersonNightVisionKey",
            "HeliMissileViewKey", "HeliHoverKey", "CinemaFilterKey"
        };

        private static int _rebindIdx = -1;   // DirectFlightKeybinds.Rows 的下标
        private static int _rebindFrame;

        internal static void Toggle()
        {
            Visible = !Visible;
            if (Visible) _scroll = Vector2.zero;
            DirectFlightDebug.Info("DirectFlight: 直升机控制台 " + (Visible ? "开" : "关"));
        }

        internal static void Draw()
        {
            if (!Visible) return;
            try
            {
                _rect = GUI.Window(413, _rect, DrawWindow,
                    DirectFlightUI.Get("HeliConsoleTitle", "直升机控制台"));
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 直升机控制台绘制异常: " + e.Message);
            }
        }

        private static string T(string key, string cn)
        {
            return DirectFlightUI.Get(key, cn);
        }

        private static string OnOff(bool on)
        {
            return on ? DirectFlightUI.Get("OnState", "开") : DirectFlightUI.Get("OffState", "关");
        }

        private static string Sep()
        {
            return DirectFlightUI.Sep();
        }

        private static void DrawWindow(int id)
        {
            _scroll = GUILayout.BeginScrollView(_scroll);

            Helicopter h = DirectFlightState.Heli;
            ObjectBase host = DirectFlightState.Piloted;

            GUILayout.Label(T("HeliConsoleStatus", "状态"));
            if (h == null || host == null || host.transform == null)
            {
                GUILayout.Label(T("HeliConsoleNoHeli", "未驾驶直升机"));
            }
            else
            {
                float rpm = 0f;
                try { if (h._hfcs != null) rpm = h._hfcs.GetRelativeRPM(0) * 100f; } catch { }
                float coll = DirectFlightHeli.Collective01 * 100f;
                float spdKt = 0f;
                try { spdKt = Mathf.Abs(host.getVelocityInKnots()); } catch { }
                float spdKmh = spdKt * 1.852f;
                float altMsl = host.transform.position.y * DirectFlightGeo.MeterPerUnit;
                float agl = 0f;
                try
                {
                    agl = Mathf.Max(0f,
                        (host.transform.position.y - host.SurfaceHeightInUnity) * DirectFlightGeo.MeterPerUnit);
                }
                catch { }
                float vs = DirectFlightHeli.VerticalSpeedMps;

                GUILayout.Label(T("HeliConsoleRpm", "RPM") + Sep() + rpm.ToString("0") + "%");
                GUILayout.Label(T("HeliConsoleCollective", "总距") + Sep() + coll.ToString("0") + "%");
                GUILayout.Label(T("HeliConsoleSpeed", "速度") + Sep()
                    + spdKmh.ToString("0") + " km/h (" + spdKt.ToString("0") + " kt)");
                GUILayout.Label(T("HeliConsoleAlt", "高度") + Sep() + altMsl.ToString("0") + " m");
                GUILayout.Label(T("HeliConsoleAgl", "离地") + Sep() + agl.ToString("0") + " m");
                GUILayout.Label(T("HeliConsoleVs", "升降速度") + Sep() + vs.ToString("0.0") + " m/s");

                string focus;
                if (!DirectFlightFocus.Valid)
                    focus = T("HeliFocusNone", "无焦点");
                else
                {
                    string mode;
                    if (DirectFlightFocus.Mode == FocusMode.MovingTarget)
                        mode = T("HeliFocusMoving", "动目标");
                    else if (DirectFlightFocus.Mode == FocusMode.PointLock)
                        mode = T("HeliFocusPoint", "点锁定");
                    else if (DirectFlightFocus.Mode == FocusMode.NoStabilizer)
                        mode = T("HeliFocusFree", "无稳定器");
                    else
                        mode = T("HeliFocusNone", "无焦点");
                    string unit = "";
                    try
                    {
                        if (DirectFlightFocus.Unit != null)
                            unit = " · " + DirectFlightFocus.Unit.DisplayNameShort;
                    }
                    catch { }
                    focus = mode + unit;
                }
                GUILayout.Label(T("HeliConsoleFocusState", "Focus") + Sep() + focus);

                string wpn = DirectFlightWeapons.CurrentWeaponName();
                int rem = DirectFlightWeapons.CurrentAmmoRemaining();
                GUILayout.Label(T("HeliConsoleWeaponState", "武器") + Sep() + wpn
                    + (rem >= 0 ? "  ×" + rem : ""));
            }

            GUILayout.Space(8);
            GUILayout.Label(T("HeliConsoleControl", "控制"));
            if (h != null && host != null && host.transform != null)
            {
                if (GUILayout.Button(T("HeliConsoleHover", "悬停模式") + Sep() + OnOff(DirectFlightHeli.HoverMode)))
                    DirectFlightHeli.ToggleHover();

                if (GUILayout.Button(T("HeliConsoleOptical", "光学视角") + Sep()
                        + OnOff(DirectFlightFocus.OpticalActive)))
                    DirectFlightHeli.ToggleOptical();

                if (DirectFlightFocus.OpticalActive)
                {
                    string fm = DirectFlightOpticalCamera.FilterMode == DirectFlightOpticalCamera.OpticalFilterMode.WhiteHot
                        ? T("HeliOpticalWhiteHot", "白热")
                        : DirectFlightOpticalCamera.FilterMode == DirectFlightOpticalCamera.OpticalFilterMode.Night
                            ? T("HeliOpticalNight", "夜视")
                            : T("HeliOpticalWhite", "白光");
                    if (GUILayout.Button(T("HeliConsoleOpticalMode", "光学模式") + Sep() + fm))
                        DirectFlightOpticalCamera.CycleFilterMode();
                }

                if (GUILayout.Button(T("HeliConsoleFocus", "设置/循环 Focus")))
                {
                    if (DirectFlightFocus.OpticalActive) DirectFlightFocus.CycleOpticalF(h);
                    else DirectFlightFocus.ThirdPersonF(h);
                }
                if (GUILayout.Button(T("HeliConsoleFocusClear", "清除 Focus")))
                    DirectFlightFocus.ClearPoint();

                if (GUILayout.Button(T("HeliConsoleNightVision", "夜视") + Sep()
                        + OnOff(DirectFlightNightVision.On)))
                    DirectFlightNightVision.Toggle();

                if (GUILayout.Button(T("HeliConsoleMissileView", "导弹导引头视角") + Sep()
                        + OnOff(DirectFlightMissileView.ViewActive)))
                    DirectFlightMissileView.ToggleView();

                bool? radar = DirectFlightRadar.IsOn(host);
                string radarState = radar == null
                    ? T("RadarNone", "无") : OnOff(radar.Value);
                if (GUILayout.Button(T("HeliConsoleRadar", "雷达开关") + Sep() + radarState))
                    DirectFlightRadar.Toggle(host);

                if (GUILayout.Button(T("HeliConsoleDatalink", "数据链") + Sep()
                        + OnOff(DirectFlightHud.DatalinkOn)))
                    DirectFlightHud.CycleDatalink();

                if (GUILayout.Button(T("HeliConsoleLaser", "激光照射") + Sep()
                        + OnOff(DirectFlightWeapons.LaserOn)))
                    DirectFlightWeapons.ToggleLaser(host);

                if (GUILayout.Button(T("HeliConsoleWeapon", "切换武器")))
                    DirectFlightWeapons.CycleWeapon();
            }

            GUILayout.Space(8);
            GUILayout.Label(T("HeliConsoleKeys", "直升机键位"));
            DrawHeliKeybinds();

            GUILayout.Space(6);
            GUILayout.Label(T("HeliConsoleHint", "Ctrl+F11 开关本控制台"));

            GUILayout.EndScrollView();
            GUI.DragWindow();
        }

        /// <summary>直升机键位就地编辑（与 F11 面板《键位表》同一份 Rows / 同一个 cfg）。</summary>
        private static void DrawHeliKeybinds()
        {
            for (int k = 0; k < HeliKeyRows.Length; k++)
            {
                int idx = FindRow(HeliKeyRows[k]);
                if (idx < 0) continue;
                KeyRow r = DirectFlightKeybinds.Rows[idx];
                GUILayout.BeginHorizontal();
                GUILayout.Label(DirectFlightUI.Get("Key_" + r.IniKey, r.Label), GUILayout.Width(190f));
                string btn = _rebindIdx == idx
                    ? DirectFlightUI.Get("KeyPressHint", "请按键…")
                    : r.Get().ToString();
                if (GUILayout.Button(btn, GUILayout.Width(110f)))
                {
                    _rebindIdx = idx;
                    _rebindFrame = Time.frameCount;
                }
                GUILayout.EndHorizontal();
            }

            if (_rebindIdx < 0 || _rebindIdx >= DirectFlightKeybinds.Rows.Count
                || Time.frameCount <= _rebindFrame) return;
            Event e = Event.current;
            if (e == null) return;
            if (e.type == EventType.KeyDown && e.keyCode != KeyCode.None)
            {
                if (e.keyCode == KeyCode.Escape)
                    _rebindIdx = -1;
                else
                {
                    DirectFlightKeybinds.Rows[_rebindIdx].Set(e.keyCode);
                    DirectFlightKeybinds.Save();
                    _rebindIdx = -1;
                }
                e.Use();
            }
            else if (e.type == EventType.MouseDown)
            {
                KeyCode kc = KeyCode.None;
                if (e.button == 0) kc = KeyCode.Mouse0;
                else if (e.button == 1) kc = KeyCode.Mouse1;
                else if (e.button == 2) kc = KeyCode.Mouse2;
                else if (e.button == 3) kc = KeyCode.Mouse3;
                else if (e.button == 4) kc = KeyCode.Mouse4;
                if (kc != KeyCode.None)
                {
                    DirectFlightKeybinds.Rows[_rebindIdx].Set(kc);
                    DirectFlightKeybinds.Save();
                    _rebindIdx = -1;
                }
                e.Use();
            }
        }

        private static int FindRow(string iniKey)
        {
            for (int i = 0; i < DirectFlightKeybinds.Rows.Count; i++)
                if (string.Equals(DirectFlightKeybinds.Rows[i].IniKey, iniKey,
                        StringComparison.OrdinalIgnoreCase)) return i;
            return -1;
        }
    }
}
