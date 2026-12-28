using System;
using SeaPower;
using UnityEngine;

namespace DirectGroundMod
{
    /// <summary>常驻驱动：输入、按键重映射面板、HUD。</summary>
    internal sealed class DirectGroundDriver : MonoBehaviour
    {
        private Rect _panel = new Rect(20f, 20f, 640f, 620f);
        private Vector2 _scroll;
        private bool _panelPosInit;
        private float _laseHold;
        private bool _laseLongDone;

        private void Awake() { DontDestroyOnLoad(gameObject); }

        private void Update()
        {
            try
            {
                var cfg = DirectGroundConfig.Loaded;

                // 面板：Ctrl + TogglePanel（修饰键严格匹配：Ctrl 按下、且没按 Alt/Shift；
                // 单独按 TogglePanel 不开面板 —— 2026-12-11 热键"单独按才生效"约定）
                bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
                bool alt = Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt);
                bool shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
                bool panelKey = cfg.TogglePanel != KeyCode.None && Input.GetKeyDown(cfg.TogglePanel);
                if (panelKey && ctrl && !alt && !shift && DirectGroundState.CfgRebind == null)
                {
                    DirectGroundState.ShowPanel = !DirectGroundState.ShowPanel;
                    Cursor.lockState = CursorLockMode.None;
                    Cursor.visible = true;
                    return;
                }

                // F8 进入/退出（只过滤 LandUnit；单独按才生效）
                if (DirectGroundConfig.KeyDownAlone(cfg.EnterExit) && DirectGroundState.CfgRebind == null)
                {
                    DirectGroundPilot.Toggle();
                    return;
                }

                if (!DirectGroundState.IsActive)
                {
                    DirectGroundScopeWindow.Close();
                    UpdateCursor(false, false);
                    return;
                }
                if (!DirectGroundState.RadarViewOpen) DirectGroundScopeWindow.Close();
                // 本车导弹曳光拖尾（所有视角/雷达页都更新）
                DirectGroundMissileTrail.Tick();

                // 热成像导弹高亮 / 白光炮镜导弹红光：只在操控中生效
                DirectGroundThermal.TickScopeHighlight(DirectGroundState.ScopeOpen && !DirectGroundMissiles.ViewActive);

                // Alt+C：雷达图视角（放大居中）
                if (DirectGroundState.CfgRebind == null &&
                    (Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt)) &&
                    Input.GetKeyDown(KeyCode.C))
                {
                    DirectGroundContacts.ToggleRadarView();
                    return;
                }
                if (DirectGroundState.RadarViewOpen)
                {
                    UpdateCursor(true, true);
                    DirectGroundAim.TickRanging();
                    DirectGroundThermal.Tick();
                    // 雷达页滚轮：鼠标在目标列表上时滚列表，否则档位式缩放标尺
                    float radarWheel = Input.GetAxis("Mouse ScrollWheel");
                    if (Mathf.Abs(radarWheel) > 0.001f && !DirectGroundHud.TryListWheel(radarWheel))
                        DirectGroundHud.RadarWheelZoom(radarWheel);
                    // 炮镜窗口：右键变倍（需鼠标在窗口上）、N 切滤镜（白光/白热/夜视）
                    if (cfg.ScopeZoom != KeyCode.None && Input.GetKeyDown(cfg.ScopeZoom) &&
                        DirectGroundScopeWindow.MouseOverWindow)
                        DirectGroundScopeWindow.ToggleZoom();
                    if (cfg.ThermalKey != KeyCode.None && Input.GetKeyDown(cfg.ThermalKey))
                        DirectGroundScopeWindow.CycleFilter();
                    // 雷达操控界面：Alt+R 开/关搜索雷达
                    if ((Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt)) &&
                        Input.GetKeyDown(KeyCode.R))
                    {
                        DirectGroundContacts.ToggleSearchRadars();
                        return;
                    }

                    // 雷达界面：直接复用“锁定后火炮提前量”那套显示逻辑（TryGetAimSolution），
                    // 把炮塔自动转到它算出的提前量方向。
                    ObjectBase radarTgt = DirectGroundContacts.RadarSelectedTarget;
                    if (radarTgt != null)
                    {
                        Vector3 circle, intercept;
                        if (DirectGroundWeapons.TryGetAimSolution(radarTgt, out circle, out intercept))
                        {
                            Camera cam = DirectGroundCamera.MainCam;
                            Vector3 origin = cam != null ? cam.transform.position : DirectGroundWeapons.MainMuzzle;
                            Vector3 dir = circle - origin;
                            if (dir.sqrMagnitude > 1e-8f)
                            {
                                dir.Normalize();
                                DirectGroundCamera.SetAimFromDir(dir);
                                DirectGroundWeapons.AimAll(dir, intercept, false, 0f);
                            }
                        }
                        else
                        {
                            Vector3 d = radarTgt.transform.position - DirectGroundState.Host.transform.position;
                            if (d.sqrMagnitude > 1e-6f)
                            {
                                DirectGroundCamera.SetAimFromDir(d);
                                DirectGroundWeapons.AimAll(d.normalized, radarTgt.transform.position, false, 0f);
                            }
                        }
                    }

                    // 雷达界面内：AIM 始终跟随炮管（炮塔/发射架）实际指向，
                    // 提前量只用于驱动炮塔转向，不再作为 AIM 显示方向。
                    {
                        var mainG = DirectGroundWeapons.Main;
                        Vector3 barrelDir = mainG != null
                            ? DirectGroundWeapons.ForwardOf(mainG)
                            : DirectGroundState.Host.transform.forward;
                        if (barrelDir.sqrMagnitude > 1e-6f)
                            DirectGroundCamera.SetAimFromDir(barrelDir);
                    }

                    // 雷达界面内键位：X 瞄准标尺、LCtrl 导引头、R 特殊武器（自动提前量）
                    if (cfg.Lase != KeyCode.None && Input.GetKeyDown(cfg.Lase)) DirectGroundAim.Lase();
                    if (cfg.MissileLock != KeyCode.None && Input.GetKeyDown(cfg.MissileLock)) DirectGroundMissiles.ToggleLock();
                    if (cfg.MissileFire != KeyCode.None && Input.GetKeyDown(cfg.MissileFire))
                        DirectGroundMissiles.TryFireRadar(radarTgt);

                    // 火控界面“主炮开火”按住时持续开火
                    DirectGroundWeapons.TickFire(DirectGroundHud.RadarPrimaryHeld, false);
                    // 炮镜窗口：在武器转到位后更新离屏相机并渲染一帧
                    DirectGroundScopeWindow.Tick();
                    DirectGroundContacts.Tick(Time.unscaledDeltaTime);
                    DirectGroundPilot.Tick(Time.unscaledDeltaTime);
                    return;
                }

                // 导弹导引头视角（H）：进/出；视角内只处理球头转动/指定/变倍
                if (cfg.MissileView != KeyCode.None && Input.GetKeyDown(cfg.MissileView) && DirectGroundState.CfgRebind == null)
                {
                    DirectGroundMissiles.ToggleView();
                    return;
                }
                if (DirectGroundMissiles.ViewActive)
                {
                    UpdateCursor(true, false);
                    float mw = Input.GetAxis("Mouse ScrollWheel");
                    if (Mathf.Abs(mw) > 0.001f) DirectGroundMissiles.AdjustZoom(mw);
                    if (cfg.ScopeZoom != KeyCode.None && Input.GetKeyDown(cfg.ScopeZoom))
                        DirectGroundMissiles.ToggleViewZoom(); // 右键 8x ⇄ 24x
                    if (cfg.ThermalKey != KeyCode.None && Input.GetKeyDown(cfg.ThermalKey))
                        DirectGroundMissiles.ToggleViewThermal(); // IR 导引头：FLIR-TV ⇄ 热像
                    if (Input.GetMouseButtonDown(0)) DirectGroundMissiles.OnClick();
                    DirectGroundThermal.Tick(); // 保持热像滤镜不被游戏重置
                    if (!DirectGroundMissiles.AimLocked)
                        DirectGroundMissiles.Pan(Input.GetAxis("Mouse X"), Input.GetAxis("Mouse Y"));
                    DirectGroundMissiles.Tick(Time.unscaledDeltaTime, DirectGroundCamera.AimLineDir);
                    DirectGroundPilot.Tick(Time.unscaledDeltaTime);
                    return;
                }

                DirectGroundAim.TickRanging();
                DirectGroundThermal.Tick();

                bool cursorFree = DirectGroundState.ShowPanel || DirectGroundState.CfgRebind != null ||
                                  DirectGroundState.RadarViewOpen ||
                                  (cfg.FreeCursor != KeyCode.None && Input.GetKey(cfg.FreeCursor));
                UpdateCursor(true, cursorFree);

                if (cursorFree)
                {
                    DirectGroundWeapons.TickFire(false, false);
                    DirectGroundContacts.Tick(Time.unscaledDeltaTime);
                    DirectGroundPilot.Tick(Time.unscaledDeltaTime);
                    return;
                }

                // 鼠标视角（第三人称/炮镜）
                // 炮镜灵敏度 = 基础灵敏度 × 倍率系数 / 倍率（屏幕位移与第三人称一致，不再“一碰就跳”）
                float sens = cfg.MouseSensitivity;
                if (DirectGroundState.ScopeOpen)
                    sens = cfg.MouseSensitivity * cfg.ScopeMouseSensitivity / Mathf.Max(1f, DirectGroundState.ScopeZoom);
                else
                    sens /= Mathf.Max(1f, DirectGroundCamera.ThirdPersonZoom); // 第三人称 3x 时保持屏幕灵敏度
                bool freeLook = cfg.FreeLook != KeyCode.None && Input.GetKey(cfg.FreeLook);
                if (freeLook)
                {
                    if (!DirectGroundState.FreeLook)
                    {
                        DirectGroundState.FreeLook = true;
                        DirectGroundState.FreeLookYaw = DirectGroundState.AimYaw;
                        DirectGroundState.FreeLookPitch = DirectGroundState.AimPitch;
                    }
                    DirectGroundState.FreeLookYaw += Input.GetAxis("Mouse X") * sens;
                    DirectGroundState.FreeLookPitch -= Input.GetAxis("Mouse Y") * sens;
                    DirectGroundState.FreeLookPitch = Mathf.Clamp(DirectGroundState.FreeLookPitch, -80f, 70f);
                    DirectGroundState.FreeLookYaw = Mathf.Repeat(DirectGroundState.FreeLookYaw + 180f, 360f) - 180f;
                }
                else
                {
                    DirectGroundState.FreeLook = false;
                    if (DirectGroundState.Lock == DirectGroundState.LockPhase.Locked &&
                        DirectGroundState.LockTarget != null && DirectGroundState.LockAimFollow)
                    {
                        // 锁定后：目标运动被动带动 AIM；鼠标只改变 AIM 相对目标的偏移
                        DirectGroundState.LockAimOffsetYaw += Input.GetAxis("Mouse X") * sens;
                        DirectGroundState.LockAimOffsetPitch -= Input.GetAxis("Mouse Y") * sens;
                        DirectGroundState.LockAimOffsetYaw = Mathf.Repeat(DirectGroundState.LockAimOffsetYaw + 180f, 360f) - 180f;
                        DirectGroundState.LockAimOffsetPitch = Mathf.Clamp(DirectGroundState.LockAimOffsetPitch, -120f, 120f);
                        DirectGroundState.AimGoalValid = false;
                    }
                    else if (DirectGroundState.ScopeOpen)
                    {
                        // 炮镜平滑：鼠标改目标角，AIM 按时间常数逼近，鼠标的像素级跳变被铺开
                        float mx = Input.GetAxis("Mouse X") * sens;
                        float my = Input.GetAxis("Mouse Y") * sens;
                        if (!DirectGroundState.AimGoalValid)
                        {
                            DirectGroundState.AimYawGoal = DirectGroundState.AimYaw;
                            DirectGroundState.AimPitchGoal = DirectGroundState.AimPitch;
                            DirectGroundState.AimGoalValid = true;
                        }
                        DirectGroundState.AimYawGoal = Mathf.Repeat(DirectGroundState.AimYawGoal + mx + 180f, 360f) - 180f;
                        DirectGroundState.AimPitchGoal = Mathf.Clamp(DirectGroundState.AimPitchGoal - my, -80f, 70f);
                        float tau = Mathf.Max(0f, cfg.ScopeAimSmoothTime);
                        float k = tau <= 0.0005f ? 1f : 1f - Mathf.Exp(-Time.unscaledDeltaTime / tau);
                        DirectGroundState.AimYaw = Mathf.Repeat(
                            Mathf.LerpAngle(DirectGroundState.AimYaw, DirectGroundState.AimYawGoal, k) + 180f, 360f) - 180f;
                        DirectGroundState.AimPitch = Mathf.Lerp(DirectGroundState.AimPitch, DirectGroundState.AimPitchGoal, k);
                    }
                    else
                    {
                        DirectGroundState.AimYaw += Input.GetAxis("Mouse X") * sens;
                        DirectGroundState.AimPitch -= Input.GetAxis("Mouse Y") * sens;
                        DirectGroundState.AimPitch = Mathf.Clamp(DirectGroundState.AimPitch, -80f, 70f);
                        DirectGroundState.AimYaw = Mathf.Repeat(DirectGroundState.AimYaw + 180f, 360f) - 180f;
                        DirectGroundState.AimGoalValid = false;
                    }
                }

                // 炮镜：切换式（按一下开/关）
                if (cfg.Scope != KeyCode.None && Input.GetKeyDown(cfg.Scope))
                {
                    if (DirectGroundState.ScopeOpen) DirectGroundCamera.CloseScope();
                    else DirectGroundCamera.OpenScope();
                }
                if (DirectGroundState.ScopeOpen && cfg.ScopeZoom != KeyCode.None && Input.GetKeyDown(cfg.ScopeZoom))
                    DirectGroundCamera.ToggleScopeZoom();
                else if (!DirectGroundState.ScopeOpen && cfg.ScopeZoom != KeyCode.None && Input.GetKeyDown(cfg.ScopeZoom))
                    DirectGroundCamera.ToggleThirdPersonZoom(); // 第三人称右键 1x/3x

                // 滚轮：炮镜倍率 / 第三人称 FOV
                float wheel = Input.GetAxis("Mouse ScrollWheel");
                if (Mathf.Abs(wheel) > 0.001f) DirectGroundCamera.Wheel(wheel);

                // 测距键：短按=测距；长按(≥0.5s)=归零
                if (cfg.Lase != KeyCode.None)
                {
                    if (Input.GetKeyDown(cfg.Lase)) { _laseHold = 0f; _laseLongDone = false; }
                    if (Input.GetKey(cfg.Lase))
                    {
                        _laseHold += Time.unscaledDeltaTime;
                        if (!_laseLongDone && _laseHold >= 0.5f)
                        {
                            _laseLongDone = true;
                            DirectGroundAim.ResetRange();
                        }
                    }
                    if (Input.GetKeyUp(cfg.Lase))
                    {
                        if (!_laseLongDone) DirectGroundAim.Lase();
                        _laseHold = 0f; _laseLongDone = false;
                    }
                }
                if (cfg.LockAcquire != KeyCode.None && Input.GetKeyDown(cfg.LockAcquire)) DirectGroundContacts.StartLock();
                if (cfg.LockClear != KeyCode.None && Input.GetKeyDown(cfg.LockClear))
                {
                    DirectGroundContacts.ClearLock();
                    DirectGroundContacts.ClearRadarTarget();
                }
                if (cfg.RadarTargetCycle != KeyCode.None && Input.GetKeyDown(cfg.RadarTargetCycle))
                    DirectGroundContacts.CycleRadarTarget();
                if (cfg.ThermalKey != KeyCode.None && Input.GetKeyDown(cfg.ThermalKey)) DirectGroundThermal.Toggle();

                for (int i = 0; i < cfg.AmmoKeys.Length; i++)
                {
                    if (cfg.AmmoKeys[i] != KeyCode.None && Input.GetKeyDown(cfg.AmmoKeys[i]))
                        DirectGroundWeapons.SelectBarSlot(i);
                }

                // 导弹：Ctrl 搜索/锁定；R 发射（线导/无线电指令不需要锁定）
                bool missileLockDown = cfg.MissileLock != KeyCode.None &&
                    (Input.GetKeyDown(cfg.MissileLock) ||
                     (cfg.MissileLock == KeyCode.LeftControl && Input.GetKeyDown(KeyCode.RightControl)) ||
                     (cfg.MissileLock == KeyCode.RightControl && Input.GetKeyDown(KeyCode.LeftControl)));
                if (missileLockDown) DirectGroundMissiles.ToggleLock();
                if (cfg.LeadToggle != KeyCode.None && Input.GetKeyDown(cfg.LeadToggle))
                {
                    DirectGroundState.ManualLead = !DirectGroundState.ManualLead;
                    DirectGroundState.Message(DirectGroundUiText.T(
                        DirectGroundState.ManualLead ? "msg_lead_on" : "msg_lead_off",
                        DirectGroundState.ManualLead ? "指令线：自动提前量" : "指令线：全人工"));
                }
                if (cfg.MissileFire != KeyCode.None && Input.GetKeyDown(cfg.MissileFire))
                    DirectGroundMissiles.TryFire();

                bool firePrimary = cfg.FirePrimary != KeyCode.None && Input.GetKey(cfg.FirePrimary);
                bool fireSecondary = cfg.FireSecondary != KeyCode.None && Input.GetKey(cfg.FireSecondary);

                DirectGroundAim.Update();
                Vector3 aimDir = DirectGroundAim.AimDir;
                DirectGroundWeapons.AimAll(aimDir, DirectGroundAim.AimPoint,
                    DirectGroundState.HasSight, DirectGroundState.SightRangeMeters);
                DirectGroundWeapons.TickFire(firePrimary, fireSecondary);
                // 主武器就是导弹（发射组为 Main）时：主武器开火 = 导弹开火（与 R 同一套搜索/锁定/发射逻辑）
                if (DirectGroundWeapons.Main != null && DirectGroundWeapons.Main.Priority == 2 &&
                    cfg.FirePrimary != KeyCode.None && Input.GetKeyDown(cfg.FirePrimary))
                    DirectGroundMissiles.TryFire();
                DirectGroundMissiles.Tick(Time.unscaledDeltaTime, DirectGroundCamera.AimLineDir);
                DirectGroundContacts.Tick(Time.unscaledDeltaTime);
                DirectGroundPilot.Tick(Time.unscaledDeltaTime);
            }
            catch (Exception e) { DirectGroundDebug.Warn("Driver.Update 异常: " + e.Message); }
        }

        private static void UpdateCursor(bool active, bool free)
        {
            if (!active)
            {
                if (Cursor.lockState != CursorLockMode.None) Cursor.lockState = CursorLockMode.None;
                if (!Cursor.visible) Cursor.visible = true;
                return;
            }
            Cursor.lockState = free ? CursorLockMode.None : CursorLockMode.Locked;
            Cursor.visible = free;
        }

        private void OnGUI()
        {
            try
            {
                HandleRebindEvent();
                if (DirectGroundState.ShowPanel) DrawPanel();
                DirectGroundHud.HandleRadarInput();
                DirectGroundHud.Draw();
            }
            catch (Exception e) { DirectGroundDebug.Warn("Driver.OnGUI 异常: " + e.Message); }
        }

        // ---------------- 改键 ----------------

        private void HandleRebindEvent()
        {
            if (DirectGroundState.CfgRebind == null || Event.current == null) return;
            if (Event.current.type == EventType.KeyDown)
            {
                KeyCode k = Event.current.keyCode;
                if (k == KeyCode.Escape) { DirectGroundState.CfgRebind = null; Event.current.Use(); return; }
                if (k != KeyCode.None)
                {
                    AssignKey(k);
                    Event.current.Use();
                }
            }
            else if (Event.current.type == EventType.MouseDown)
            {
                KeyCode k = Event.current.button == 0 ? KeyCode.Mouse0
                          : Event.current.button == 1 ? KeyCode.Mouse1
                          : Event.current.button == 2 ? KeyCode.Mouse2 : KeyCode.None;
                if (k != KeyCode.None) { AssignKey(k); Event.current.Use(); }
            }
        }

        private void AssignKey(KeyCode k)
        {
            string a = DirectGroundState.CfgRebind;
            DirectGroundState.CfgRebind = null;
            var cfg = DirectGroundConfig.Loaded;
            switch (a)
            {
                case "EnterExit": cfg.EnterExit = k; break;
                case "TogglePanel": cfg.TogglePanel = k; break;
                case "Scope": cfg.Scope = k; break;
                case "ScopeZoom": cfg.ScopeZoom = k; break;
                case "FreeLook": cfg.FreeLook = k; break;
                case "ThermalKey": cfg.ThermalKey = k; break;
                case "Lase": cfg.Lase = k; break;
                case "FirePrimary": cfg.FirePrimary = k; break;
                case "FireSecondary": cfg.FireSecondary = k; break;
                case "MissileFire": cfg.MissileFire = k; break;
                case "MissileLock": cfg.MissileLock = k; break;
                case "LeadToggle": cfg.LeadToggle = k; break;
                case "WeaponCycle": cfg.WeaponCycle = k; break;
                case "LockAcquire": cfg.LockAcquire = k; break;
                case "LockClear": cfg.LockClear = k; break;
                case "RadarTargetCycle": cfg.RadarTargetCycle = k; break;
                case "HudToggle": cfg.HudToggle = k; break;
                case "MissileView": cfg.MissileView = k; break;
                case "FreeCursor": cfg.FreeCursor = k; break;
                case "ThrottleUp": cfg.ThrottleUp = k; break;
                case "ThrottleDown": cfg.ThrottleDown = k; break;
                case "SteerLeft": cfg.SteerLeft = k; break;
                case "SteerRight": cfg.SteerRight = k; break;
                default:
                    if (a.StartsWith("Ammo"))
                    {
                        int idx;
                        if (int.TryParse(a.Substring(4), out idx) && idx >= 1 && idx <= cfg.AmmoKeys.Length)
                            cfg.AmmoKeys[idx - 1] = k;
                    }
                    break;
            }
            cfg.Save();
            DirectGroundState.Message(DirectGroundUiText.T("msg_key_saved"));
        }

        private static KeyCode GetKey(string a)
        {
            var c = DirectGroundConfig.Loaded;
            switch (a)
            {
                case "EnterExit": return c.EnterExit;
                case "TogglePanel": return c.TogglePanel;
                case "Scope": return c.Scope;
                case "ScopeZoom": return c.ScopeZoom;
                case "FreeLook": return c.FreeLook;
                case "ThermalKey": return c.ThermalKey;
                case "Lase": return c.Lase;
                case "FirePrimary": return c.FirePrimary;
                case "FireSecondary": return c.FireSecondary;
                case "MissileFire": return c.MissileFire;
                case "MissileLock": return c.MissileLock;
                case "LeadToggle": return c.LeadToggle;
                case "WeaponCycle": return c.WeaponCycle;
                case "LockAcquire": return c.LockAcquire;
                case "LockClear": return c.LockClear;
                case "RadarTargetCycle": return c.RadarTargetCycle;
                case "HudToggle": return c.HudToggle;
                case "MissileView": return c.MissileView;
                case "FreeCursor": return c.FreeCursor;
                case "ThrottleUp": return c.ThrottleUp;
                case "ThrottleDown": return c.ThrottleDown;
                case "SteerLeft": return c.SteerLeft;
                case "SteerRight": return c.SteerRight;
                default:
                    if (a.StartsWith("Ammo"))
                    {
                        int idx;
                        if (int.TryParse(a.Substring(4), out idx) && idx >= 1 && idx <= c.AmmoKeys.Length)
                            return c.AmmoKeys[idx - 1];
                    }
                    return KeyCode.None;
            }
        }

        // ---------------- 面板 ----------------

        private void DrawPanel()
        {
            if (!_panelPosInit) { _panel.x = (Screen.width - _panel.width) * 0.5f; _panel.y = 30f; _panelPosInit = true; }
            _panel = GUI.Window(731001, _panel, PanelWindow, DirectGroundUiText.T("panel_title"));
        }

        private void PanelWindow(int id)
        {
            var cfg = DirectGroundConfig.Loaded;
            GUILayout.BeginVertical();
            GUILayout.Label(DirectGroundUiText.T("panel_status") + ": " +
                (DirectGroundState.IsActive ? (DirectGroundState.Host != null ? DirectGroundState.Host.DisplayNameShort : "?") : DirectGroundUiText.T("panel_idle")));
            if (GUILayout.Button(DirectGroundState.IsActive ? DirectGroundUiText.T("panel_exit") : DirectGroundUiText.T("panel_enter")))
                DirectGroundPilot.Toggle();
            if (GUILayout.Button(DirectGroundUiText.T("panel_lang") + ": " + (DirectGroundUiText.IsCn ? "中文" : "EN")))
                DirectGroundUiText.ToggleLanguage();
            string tm = DirectGroundThermal.Current == DirectGroundThermal.Mode.Off ? DirectGroundUiText.T("thermal_off")
                      : DirectGroundThermal.Current == DirectGroundThermal.Mode.WhiteHot ? DirectGroundUiText.T("thermal_whot", "白热")
                      : DirectGroundUiText.T("thermal_green");
            if (GUILayout.Button(DirectGroundUiText.T("panel_thermal") + ": " + tm))
                DirectGroundThermal.Cycle();

            _scroll = GUILayout.BeginScrollView(_scroll, GUILayout.Height(430));
            GUILayout.Label(DirectGroundUiText.T("panel_keys"));
            DrawKeyRow("EnterExit", "panel_key_enter", cfg);
            DrawKeyRow("TogglePanel", "panel_key_panel", cfg);
            DrawKeyRow("Scope", "panel_key_scope", cfg);
            DrawKeyRow("ScopeZoom", "panel_key_scopezoom", cfg);
            DrawKeyRow("FreeLook", "panel_key_freelook", cfg);
            DrawKeyRow("ThermalKey", "panel_key_thermal", cfg);
            DrawKeyRow("Lase", "panel_key_lase", cfg);
            DrawKeyRow("FirePrimary", "panel_key_fire1", cfg);
            DrawKeyRow("FireSecondary", "panel_key_fire2", cfg);
            DrawKeyRow("MissileFire", "panel_key_missile", cfg);
            DrawKeyRow("MissileLock", "panel_key_missilelock", cfg);
            DrawKeyRow("LeadToggle", "panel_key_leadtoggle", cfg);
            DrawKeyRow("LockAcquire", "panel_key_lock", cfg);
            DrawKeyRow("LockClear", "panel_key_clearlock", cfg);
            DrawKeyRow("RadarTargetCycle", "panel_key_radartarget", cfg);
            DrawKeyRow("MissileView", "panel_key_missileview", cfg);
            DrawKeyRow("FreeCursor", "panel_key_cursor", cfg);
            DrawKeyRow("ThrottleUp", "panel_key_throttleup", cfg);
            DrawKeyRow("ThrottleDown", "panel_key_throttledown", cfg);
            DrawKeyRow("SteerLeft", "panel_key_left", cfg);
            DrawKeyRow("SteerRight", "panel_key_right", cfg);
            for (int i = 0; i < cfg.AmmoKeys.Length; i++)
                DrawKeyRow("Ammo" + (i + 1), "panel_key_ammo", cfg, " " + (i + 1));

            GUILayout.Space(8);
            GUILayout.Label(DirectGroundUiText.T("panel_settings"));
            cfg.MouseSensitivity = Slider(DirectGroundUiText.T("set_mouse"), cfg.MouseSensitivity, 0.5f, 10f);
            cfg.ScopeMouseSensitivity = Slider(DirectGroundUiText.T("set_scopemouse", "炮镜灵敏度"), cfg.ScopeMouseSensitivity, 0.1f, 3f);
            cfg.ScopeAimSmoothTime = Slider(DirectGroundUiText.T("set_scopesmooth", "炮镜平滑"), cfg.ScopeAimSmoothTime, 0f, 0.2f);
            cfg.ScopeReticleScale = Slider(DirectGroundUiText.T("set_reticlescale", "炮镜分划大小"), cfg.ScopeReticleScale, 0.3f, 3f);
            cfg.ScopeReticleThickness = Slider(DirectGroundUiText.T("set_reticletthick", "炮镜分划线宽"), cfg.ScopeReticleThickness, 0.1f, 2f);
            cfg.CameraDistance = Slider(DirectGroundUiText.T("set_camdist"), cfg.CameraDistance, 8f, 80f);
            cfg.CameraHeight = Slider(DirectGroundUiText.T("set_camheight"), cfg.CameraHeight, 1f, 30f);
            cfg.StopToFire = GUILayout.Toggle(cfg.StopToFire, DirectGroundUiText.T("set_stoptofire"));
            cfg.BallisticElevation = GUILayout.Toggle(cfg.BallisticElevation, DirectGroundUiText.T("set_ballisticelev", "测距弹道抬高"));
            cfg.MouseSteer = GUILayout.Toggle(cfg.MouseSteer, DirectGroundUiText.T("set_mousesteer"));
            cfg.HideVehicleInScope = GUILayout.Toggle(cfg.HideVehicleInScope, DirectGroundUiText.T("set_hidebody"));
            if (GUILayout.Button(DirectGroundUiText.T("panel_save"))) cfg.Save();
            GUILayout.EndScrollView();
            GUILayout.EndVertical();
            GUI.DragWindow(new Rect(0, 0, 10000, 24));
        }

        private void DrawKeyRow(string action, string labelKey, DirectGroundConfig cfg, string suffix = "")
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(DirectGroundUiText.T(labelKey) + suffix, GUILayout.Width(210));
            string k = DirectGroundState.CfgRebind == action
                ? DirectGroundUiText.T("panel_press_key")
                : (action == "TogglePanel" ? "Ctrl+" : "") + DirectGroundHud.KeyLabel(GetKey(action));
            if (GUILayout.Button(k, GUILayout.Width(150)))
            {
                DirectGroundState.CfgRebind = action;
                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
            }
            GUILayout.EndHorizontal();
        }

        private static float Slider(string label, float v, float min, float max)
        {
            GUILayout.Label(label + ": " + v.ToString("0.##"));
            return GUILayout.HorizontalSlider(v, min, max);
        }
    }
}
