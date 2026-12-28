using System;
using System.Reflection;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// 常驻 MonoBehaviour：Update 键位分发 / LateUpdate 兜底 / OnGUI 管理面板。
    /// 第一里程碑骨架：面板开关（F11）+ 状态显示。进/退驾驶与飞控由后续阶段（DirectFlightPilot/Input/Patches）填入。
    /// </summary>
    internal class DirectFlightDriver : MonoBehaviour
    {
        private bool _showPanel;
        private Rect _rect = new Rect(0f, 0f, 420f, 520f);
        private bool _spawned;
        private Vector2 _scroll; // 面板内容滚动位置（内容比窗口高，没有滚动条会看不全）
        private bool _showKeybinds;
        private int _rebindIdx = -1;
        private int _rebindFrame;
        private float _nextAACheck;

        private void Awake()
        {
            DontDestroyOnLoad(gameObject);
            // 渲染前最后一道光标重申：别的脚本在本帧 Update/LateUpdate/GUI 里把光标显示出来后，
            // 这里还能在真正渲染前再压一次，避免“光标每秒闪一下”。
            Application.onBeforeRender += CursorBeforeRender;
        }

        private void OnDestroy()
        {
            try { Application.onBeforeRender -= CursorBeforeRender; } catch { }
        }

        private static void CursorBeforeRender()
        {
            try { DirectFlightMouseFlight.RefreshCursor(); } catch { }
        }

        private void Update()
        {
            try
            {
                var cfg = DirectFlightConfig.Loaded;
                // 热键约定（2026-12-11 用户）：**单独按才生效**。
                // 设计带修饰键的组合（直升机控制台 Ctrl+F11）要求修饰键状态**严格匹配**；
                // 其余管理键用 `KeyDownAlone`（按着别的 Ctrl/Alt/Shift 时一律不响应），
                // 避免 F11 与别的 mod 的 Ctrl+F11 同时触发。
                bool ctrlHeld = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
                bool altHeld = Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt);
                bool shiftHeld = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
                bool heliConsoleDown = cfg.HeliConsoleKey != KeyCode.None
                    && Input.GetKeyDown(cfg.HeliConsoleKey)
                    && (cfg.HeliConsoleCtrl ? (ctrlHeld && !altHeld && !shiftHeld)
                                            : DirectFlightConfig.NoOtherModifier(cfg.HeliConsoleKey));
                if (heliConsoleDown) DirectFlightHeliConsole.Toggle();
                if (!heliConsoleDown && DirectFlightConfig.KeyDownAlone(cfg.TogglePanel))
                {
                    _showPanel = !_showPanel;
                    if (_showPanel && !_spawned)
                    {
                        _rect.x = (Screen.width - _rect.width) * 0.5f;
                        _rect.y = 30f;
                        _spawned = true;
                    }
                    if (_showPanel) _scroll = Vector2.zero; // 每次打开回顶部
                    DirectFlightDebug.Info("DirectFlight: 面板 " + (_showPanel ? "开" : "关"));
                }

                // 抗锯齿：游戏换画质/关卡后可能被重置，定时重申（用户要求所有 UI 抗锯齿）
                if (Time.unscaledTime >= _nextAACheck)
                {
                    _nextAACheck = Time.unscaledTime + 5f;
                    try { if (QualitySettings.antiAliasing < 4) QualitySettings.antiAliasing = 4; } catch { }
                }

                // 进/退驾驶（F9；单独按才生效，Ctrl+F9 留给地面 mod 的面板）
                if (DirectFlightConfig.KeyDownAlone(cfg.EnterExitPilot))
                    DirectFlightPilot.Toggle();

                // 鼠标自动飞控开关（F8/面板，仅驾驶中有效；单独按才生效）
                if (DirectFlightConfig.KeyDownAlone(cfg.MouseFlightToggle))
                    ToggleMouseFlight();

                // 锁定：X 切换方式（循环/头瞄/游标，2026-09-08 游标新增），Mouse3 按当前方式执行（循环=切敌/头瞄=视线锥/游标=由小键盘移动自动吸附）
                if (cfg.RadarLockModeKey != KeyCode.None && Input.GetKeyDown(cfg.RadarLockModeKey))
                {
                    DirectFlightState.LockMode = (DirectFlightState.LockMode + 1) % 3;
                    string nm = DirectFlightState.LockMode == 0 ? "循环"
                              : DirectFlightState.LockMode == 1 ? "头瞄" : "游标";
                    DirectFlightDebug.Info("DirectFlight: 锁定方式 = " + nm);
                }
                if (cfg.RadarLockKey != KeyCode.None && Input.GetKeyDown(cfg.RadarLockKey))
                {
                    if (DirectFlightState.LockMode == 0) DirectFlightHud.CycleLock();
                    else if (DirectFlightState.LockMode == 1) DirectFlightHud.HeadLock();
                    // 游标方式：无需按键，移近图标自动吸附
                }

                // 游标选择（LockMode=2）：小键盘移动 + 吸附更新（2026-09-08 用户）
                DirectFlightHud.TickCursor();

                // 战术地图自动以本机居中（地图打开时，2026-09-08 用户）
                DirectFlightHud.AutoCenterTacticalMap();

                // HUD 显示模式循环：无→HUD→+头瞄→+头显（直升机不再用 H 切 HUD，H=悬停）
                if (cfg.HudCycleKey != KeyCode.None && Input.GetKeyDown(cfg.HudCycleKey))
                {
                    if (DirectFlightState.Heli != null)
                    {
                        if (cfg.HeliHoverKey == cfg.HudCycleKey) DirectFlightHeli.ToggleHover();
                    }
                    else
                    {
                        DirectFlightState.HudMode = (DirectFlightState.HudMode + 1) % 4;
                        DirectFlightDebug.Info("DirectFlight: HUD 模式 = " + HudModeName(DirectFlightState.HudMode));
                    }
                }
                if (cfg.HeliHoverKey != KeyCode.None && cfg.HeliHoverKey != cfg.HudCycleKey
                    && DirectFlightState.Heli != null && Input.GetKeyDown(cfg.HeliHoverKey))
                    DirectFlightHeli.ToggleHover();

                // 第三人称独立夜视：直升机/战斗机都用 N；光学打开时 N 归光学模式；MITL 视角内 N 归导引头
                if (cfg.ThirdPersonNightVisionKey != KeyCode.None
                    && Input.GetKeyDown(cfg.ThirdPersonNightVisionKey)
                    && !DirectFlightMissileView.ViewActive
                    && !(DirectFlightState.Heli != null && DirectFlightFocus.OpticalActive))
                    DirectFlightNightVision.Toggle();
                DirectFlightNightVision.Tick();

                // 飞控第三人称游戏画面滤镜（J，独立档）
                if (cfg.CinemaFilterKey != KeyCode.None && Input.GetKeyDown(cfg.CinemaFilterKey))
                    DirectFlightCinema.Toggle();
                DirectFlightCinema.Tick();

                // 直升机：V = 光学视角（2026-12-06 用户；不控制机头）；固定翼：V = 切武器
                if (DirectFlightState.Heli != null)
                {
                    if (cfg.HeliOpticalKey != KeyCode.None && Input.GetKeyDown(cfg.HeliOpticalKey))
                        DirectFlightHeli.ToggleOptical();
                    // 光学模式：白光（无滤镜）→ 白热(WHOT) → 夜视(LLLTV) → 白光
                    if (DirectFlightFocus.OpticalActive && cfg.HeliOpticalModeKey != KeyCode.None
                        && Input.GetKeyDown(cfg.HeliOpticalModeKey))
                        DirectFlightOpticalCamera.CycleFilterMode();
                    // RightShift：激光照射开关
                    if (cfg.LaserToggleKey != KeyCode.None && Input.GetKeyDown(cfg.LaserToggleKey))
                        DirectFlightWeapons.ToggleLaser(DirectFlightState.Piloted);
                    // R：直升机对地导弹导引头（开关/搜索/锁定）；B=发射
                    if (cfg.IrLockKey != KeyCode.None && Input.GetKeyDown(cfg.IrLockKey))
                        DirectFlightGroundSeeker.HandleSeekerKey(
                            DirectFlightState.Piloted, DirectFlightWeapons.CurrentSelAmmo());
                    // M：MITL 导弹导引头视角（人在回路）
                    if (cfg.HeliMissileViewKey != KeyCode.None && Input.GetKeyDown(cfg.HeliMissileViewKey))
                        DirectFlightMissileView.ToggleView();
                    if (DirectFlightMissileView.ViewActive)
                        DirectFlightMissileView.HandleInput();
                }
                else if (cfg.WeaponCycleKey != KeyCode.None && Input.GetKeyDown(cfg.WeaponCycleKey))
                {
                    DirectFlightWeapons.CycleWeapon();
                }

                // 数字键 1-9：底部弹药条选武器（直升机/固定翼通用，2026-12-09）
                if (DirectFlightState.IsActive && !_showPanel && _rebindIdx < 0)
                {
                    for (int i = 0; i < 9; i++)
                    {
                        if (Input.GetKeyDown(KeyCode.Alpha1 + i))
                        {
                            DirectFlightWeapons.SelectBarSlot(i);
                            break;
                        }
                    }
                }

                // 干扰弹（L，2026-09-07 用户；2026-12-05 重新接入原版 chaff/flare 接口）
                if (cfg.CountermeasuresKey != KeyCode.None && Input.GetKeyDown(cfg.CountermeasuresKey))
                {
                    var cobj = DirectFlightState.Piloted;
                    if (DirectFlightState.IsActive && cobj != null)
                    {
                        string err;
                        if (DirectFlightCountermeasures.Launch(cobj, out err))
                        {
                            DirectFlightDebug.Info("DirectFlight: 干扰弹发射");
                            // 39 条件成立时，手动干扰弹额外按概率让来袭弹改追箔条（2026-12-05 用户）
                            DirectFlightNotch.OnManualChaff(cobj);
                        }
                        else
                        {
                            DirectFlightDebug.Info("DirectFlight: 干扰弹失败: " + err);
                        }
                    }
                }

                // 数据链显示（O 键仍按三档循环；PPI 的 DL 按钮只做 关⇄敌友，两者共用同一挡位）
                if (cfg.DatalinkKey != KeyCode.None && Input.GetKeyDown(cfg.DatalinkKey))
                    DirectFlightHud.CycleDatalink();

                // 本机雷达开关（T，2026-09-12 用户："T 开关雷达（原版有这个）"）——走原版 ToggleAirSearchRadars
                if (cfg.RadarToggleKey != KeyCode.None && Input.GetKeyDown(cfg.RadarToggleKey)
                    && DirectFlightState.IsActive && DirectFlightState.Piloted != null)
                    DirectFlightRadar.Toggle(DirectFlightState.Piloted);

                // 每帧：自动退检查 + 键盘/油门采样 → ActiveCommand/ActiveThrottle（由 OnUpdate postfix 写进物理）
                DirectFlightPilot.Tick();

                // RWR 信号刷新 + 提示音（不依赖 HUD 是否显示）
                DirectFlightRwr.Tick();

                // 39 机动：横切弹目线时概率性干扰来袭导弹的目标更新
                DirectFlightNotch.Tick();

                // IR 空空弹发射前锁定（R：扫描/锁定，导引头视界内跟踪）
                DirectFlightIr.Tick();

                // 非 IR 导弹发射前锁定（2026-09-07 用户：状态机同 IR 弹，雷达目标锁定）
                DirectFlightNonIr.Tick();

                // 直升机 Focus 制导导弹：指令线/点目标持续喂给在飞导弹；激光 Loft 每 0.1s 统一喂 Focus
                DirectFlightFocusMissiles.Tick();
                DirectFlightFocusMissiles.TickLaserLoft();
                DirectFlightGroundSeeker.Tick();

                // 副武器炮塔每帧跟随 Focus/镜头（不是开火瞬间才转）
                if (DirectFlightState.Heli != null)
                    DirectFlightWeapons.TickSecondaryAim(DirectFlightState.Piloted);
                // 驾驶开火：选中武器 R / 固定翼 Mouse4；直升机 CIWS/Gun 副武器 Mouse0
                DirectFlightWeapons.UpdateFire();
                DirectFlightWeapons.UpdateSecondaryFire();

                // 第一人称出现时强制关鼠标操控（第3问题）
                if (DirectFlightState.MouseFlightActive && DirectFlightMoreCamera.IsFirstPerson())
                {
                    DirectFlightState.MouseFlightActive = false;
                    DirectFlightDebug.Info("DirectFlight: 进入第一人称，关闭鼠标操控");
                }

                // 鼠标自动飞控光标：仅激活时锁定隐藏；否则不干预（避免覆盖 MoreCamera 光标管理）
                DirectFlightMouseFlight.RefreshCursor();

                // 驾驶第三人称追尾（UseDfChase=true 时 DF 接管）——输入处理
                DirectFlightCamera.UpdateChase();

                // 飞行姿态日志（2026-09-10 用户要求：记录姿态/控制律内部量，供离线自查）
                LogFlightState(cfg);
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: Update 异常: " + e);
            }
        }

        private void LateUpdate()
        {
            // 帧尾重申引擎/加力音量衰减：游戏可能在 Update 期（如 AircraftAnimation 加力音量写入）把音量设回，
            // LateUpdate 后写保证本帧终值是我们压过的值。
            try { DirectFlightPilot.ApplyCockpitAudio(); } catch { }
            // 攻角/航迹：帧末再把速度矢量同步回游戏（Aircraft.OnUpdateEveryFrame 会按机头重算覆盖掉）
            try { DirectFlightAero.LateSync(); } catch { }
            // 帧尾写相机：光学镜头优先，否则第三人称追尾
            if (DirectFlightFocus.OpticalActive && DirectFlightState.Heli != null)
                DirectFlightOpticalCamera.Apply();
            else
                DirectFlightCamera.ApplyChase();
            // 驾驶中强制隐藏光标：帧尾再压一次，防止其它系统本帧又把光标显示出来
            try { DirectFlightMouseFlight.RefreshCursor(); } catch { }
        }

        private void OnApplicationFocus(bool focus)
        {
            // 切出/切回窗口时 Unity 会恢复光标；切回后立即重申隐藏
            if (focus) { try { DirectFlightMouseFlight.RefreshCursor(); } catch { } }
        }

        private void OnApplicationQuit()
        {
            // 退出游戏时无条件解锁光标：驾驶中开鼠标飞控时光标 Locked，Alt+F4 退出若没恢复会导致进程挂起
            // （Steam 仍显示"运行中"）。之前只在"关鼠标飞控/退驾驶"时解锁，退出瞬间 want 仍 true 没触发。
            try { Cursor.lockState = CursorLockMode.None; Cursor.visible = true; } catch { }

            // 强制退出兜底（2026-09-07 用户：关 TacView + 移除 mod 仍卡进程 → 坐实是游戏/BepInEx 层）：
            // 退出流程若卡在某个线程/await（进程僵尸、Steam 显示"运行中"），延迟 2s 强制 Environment.Exit 杀进程。
            // 正常退出时进程先走，这个后台线程随进程一起终止，无副作用。
            try
            {
                var t = new System.Threading.Thread(() =>
                {
                    System.Threading.Thread.Sleep(2000);
                    System.Environment.Exit(0);
                });
                t.IsBackground = true;
                t.Start();
            }
            catch { }
        }

        private static string HudModeName(int m)
        {
            return m == 0 ? DirectFlightUI.Get("HudModeNone", "无")
                 : m == 1 ? DirectFlightUI.Get("HudModeHud", "HUD")
                 : m == 2 ? DirectFlightUI.Get("HudModeHms", "HUD+头瞄")
                 : m == 3 ? DirectFlightUI.Get("HudModeHmsHmd", "HUD+头瞄+头显") : "?";
        }

        internal void ToggleMouseFlight()
        {
            // 第一人称下不允许鼠标操控（第3问题）
            if (DirectFlightMoreCamera.IsFirstPerson())
            {
                DirectFlightDebug.Info("DirectFlight: 第一人称下不允许启动鼠标操控（用鼠标转头/键盘飞）");
                return;
            }
            if (!DirectFlightState.IsActive)
            {
                // 没驾驶：F8 直接进驾驶并启用鼠标操纵模式（不再依赖先按 F9）
                DirectFlightPilot.TryEnter();
                if (DirectFlightState.IsActive)
                {
                    DirectFlightState.MouseFlightActive = true;
                    DirectFlightMouseFlight.ResetState();
                    DirectFlightDebug.Info("DirectFlight: F8 进驾驶并启用鼠标操纵模式");
                }
                return;
            }
            // 已驾驶（鼠标操纵模式）：F8 完全退出驾驶（不是退到键盘操纵）
            DirectFlightDebug.Info("DirectFlight: F8 退出鼠标操纵模式（完全退出驾驶）");
            DirectFlightPilot.Exit();
        }

        private void OnGUI()
        {
            // IMGUI 阶段再压一次光标（这是本帧最后能改光标的地方）
            try { DirectFlightMouseFlight.RefreshCursor(); } catch { }
            // 弹药条 hover 每帧由绘制重置；HUD 关闭/弹药条没画时也要清零，
            // 否则残留 true 会让 Mouse0 副武器（机炮）永远不开火。
            DirectFlightWeapons.AmmoBarHover = false;

            if (_showPanel)
            {
                _rect.height = Mathf.Clamp(_rect.height, 200f, Mathf.Max(240f, Screen.height - 60f));
                _rect = GUI.Window(410, _rect, DrawPanel, DirectFlightUI.Get("PanelTitle", "Direct Flight Control"));
            }

            // 直升机控制台（Ctrl+F11）：与 F11 管理面板并存
            try { DirectFlightHeliConsole.Draw(); }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 直升机控制台异常: " + e.Message); }

            // 驾驶 HUD：雷达接触符号 + 锁定框（与面板无关，随时画）
            if (DirectFlightConfig.Loaded.ShowTargetIcons && DirectFlightState.IsActive)
            {
                try { DirectFlightHud.DrawTargets(); }
                catch (Exception e) { DirectFlightDebug.Info("DirectFlight: HUD OnGUI 异常: " + e); }
                // 弹道结算圆（txt#5）：枪炮/机炮锁定目标时的瞄准引导
                try { DirectFlightHud.DrawBallisticRing(); }
                catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 结算圆异常: " + e); }
                // CCIP 炸弹落点标记（炸弹挂架当前选中时）
                try { DirectFlightHud.DrawCcipMark(); }
                catch (Exception e) { DirectFlightDebug.Info("DirectFlight: CCIP 标记异常: " + e); }
                // IR 空空弹发射前锁定圈（选 IR 弹时）
                try { DirectFlightHud.DrawIrRing(); }
                catch (Exception e) { DirectFlightDebug.Info("DirectFlight: IR 圈异常: " + e); }
                // 非 IR 导弹锁定：绿框+绿菱形 + 第三人称红色双空心圈
                try { DirectFlightHud.DrawNonIrMissileLock(); }
                catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 非IR锁定视觉异常: " + e); }
            }
            // Focus 标记（直升机/光学；红色 1:2 细框）
            if (DirectFlightState.IsActive)
            {
                try { DirectFlightHud.DrawFocusMark(); }
                catch (Exception e) { DirectFlightDebug.Info("DirectFlight: Focus 标记异常: " + e); }
            }
            // HUD 读数 + 中心准星
            if (DirectFlightConfig.Loaded.ShowHud && DirectFlightState.IsActive)
            {
                try { DirectFlightHud.DrawHud(); }
                catch (Exception e) { DirectFlightDebug.Info("DirectFlight: HUD 读数异常: " + e); }
                // 直升机绿色 HUD：第三人称常显状态；V 光学视角再叠加窗口/航向带/准星/发射射界
                if (DirectFlightState.Heli != null)
                {
                    try { DirectFlightOpticalHud.Draw(); }
                    catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 直升机 HUD 异常: " + e); }
                }
                else if (!DirectFlightMissileView.ViewActive)
                {
                    // 固定翼：底部弹药条（与直升机同款，数字/点击选武器；CIWS 为 Mouse0 副武器）
                    try { DirectFlightOpticalHud.DrawAmmoBar(false); }
                    catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 弹药条异常: " + e); }
                }
            }
            // 换弹提示（2026-09-07 用户：任意弹药切换后短暂 "Change to <弹药>"；不随 HUD 开关门控）
            if (DirectFlightState.IsActive)
            {
                try { DirectFlightHud.DrawAmmoChangeHint(); } catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 换弹提示异常: " + e); }
                // 左下角攻角限制器状态（AOA L ON 绿 / OFF 红）
                try { DirectFlightHud.DrawAoaLimiterTag(); } catch { }
            }
            // 第三人称方形雷达 PPI（2026-12-04 用户）：任意飞行模式通用，雷达扇区投影成方形
            if (DirectFlightState.IsActive)
            {
                try { DirectFlightPpi.Draw(); }
                catch (Exception e) { DirectFlightDebug.Info("DirectFlight: PPI 异常: " + e); }
                // 左侧圆形 RWR（2026-12-04 用户）：按朝向投影、半径表示距离、最外圈 15km
                try { DirectFlightRwr.Draw(); }
                catch (Exception e) { DirectFlightDebug.Info("DirectFlight: RWR 异常: " + e); }
            }
            // 第三人称目标指示圈（仅 F8 鼠标操纵；F9 键盘不用 aim 圆，2026-09-07 用户）：类战雷中心准星甩杆
            if (DirectFlightConfig.Loaded.ShowTpAim && DirectFlightState.IsActive && DirectFlightState.MouseFlightActive
                && !DirectFlightMoreCamera.IsFirstPerson() && !DirectFlightFocus.OpticalActive)
            {
                try { DirectFlightHud.DrawMouseAimMark(); }
                catch (Exception e) { DirectFlightDebug.Info("DirectFlight: TP 目标圈异常: " + e); }
            }
            // 第三人称雷达视场锥（2026-09-09 用户：选中半主动雷达弹时，F8/F9 第三人称都画）
            if (DirectFlightState.IsActive)
            {
                try { DirectFlightHud.DrawRadarViewCone(); }
                catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 雷达视场锥异常: " + e); }
            }
            // 飞行员过载黑视画面 + 血条（最后画，盖在 HUD 上模拟视野变暗）
            if (DirectFlightState.IsActive)
            {
                try { DirectFlightHud.DrawPilotG(); }
                catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 黑视画面异常: " + e); }
            }
        }

        private void DrawPanel(int id)
        {
            // 内容比窗口高 → 用滚动视图（鼠标滚轮 / 拖动滚动条都能看全；标题栏仍可拖动窗口）
            _scroll = GUILayout.BeginScrollView(_scroll);
            // 最顶端：键位表按钮
            if (GUILayout.Button(DirectFlightUI.Get("KeyEditButton", "键位表") + (_showKeybinds ? "  ▲" : "  ▼")))
                _showKeybinds = !_showKeybinds;
            if (_showKeybinds) DrawKeybinds();
            GUILayout.Space(6);

            string pilot = DirectFlightState.Piloted != null ? Describe(DirectFlightState.Piloted) : "-";
            GUILayout.Label(DirectFlightUI.Get("PanelState", "状态") + DirectFlightUI.Sep() +(DirectFlightState.IsActive
                ? DirectFlightUI.Get("StatePiloting", "驾驶中")
                : DirectFlightUI.Get("StateNotPiloting", "未驾驶")) + " | " + pilot);
            if (DirectFlightState.IsActive)
            {
                if (GUILayout.Button(DirectFlightUI.Get("ExitPilot", "退出驾驶") + " · F9")) DirectFlightPilot.Toggle();
            }
            else
            {
                if (GUILayout.Button(DirectFlightUI.Get("EnterPilot", "进入驾驶") + " · F9")) DirectFlightPilot.Toggle();
            }
            if (DirectFlightState.IsActive && GUILayout.Button(
                    DirectFlightUI.Get("MouseFlightOnState", "鼠标自动飞控：%STATE%")
                        .Replace("%STATE%", DirectFlightState.MouseFlightActive
                            ? DirectFlightUI.Get("OnState", "开")
                            : DirectFlightUI.Get("OffState", "关")) + " · F8"))
                ToggleMouseFlight();
            if (DirectFlightState.IsActive)
            {
                float pc = DirectFlightState.ActiveThrottle * 100f;
                string tp;
                if (DirectFlightState.BrakeActive) tp = "0% · " + DirectFlightUI.Get("ThrottleBrake", "减速板");
                else if (pc > 100.1f) tp = $"{pc:0}% · " + DirectFlightUI.Get("ThrottleAfterburner", "加力");
                else tp = $"{pc:0}%";
                GUILayout.Label(DirectFlightUI.Get("ThrottleLabel", "油门") + ": " + tp);
            }
            if (DirectFlightState.IsActive)
                GUILayout.Label(DirectFlightUI.Get("WeaponLabel", "武器: %NAME%   V 切弹 / Mouse4 开火")
                    .Replace("%NAME%", DirectFlightWeapons.CurrentLabel()));
            if (DirectFlightState.IsActive)
            {
                GUILayout.Space(4);
                GUILayout.Label(DirectFlightUI.Get("MouseSensSection", "鼠标灵敏度"));
                var mc = DirectFlightConfig.Loaded;
                mc.MouseStickGain = GUILayout.HorizontalSlider(mc.MouseStickGain, 1f, 20f);
                GUILayout.Label("  " + DirectFlightUI.Get("AimGain", "瞄准增益") + " " + mc.MouseStickGain.ToString("0.0"));
                mc.MousePitchGain = GUILayout.HorizontalSlider(mc.MousePitchGain, 0.5f, 10f);
                GUILayout.Label("  " + DirectFlightUI.Get("PitchGain", "俯仰增益") + " " + mc.MousePitchGain.ToString("0.0"));
                mc.MouseBankHold = GUILayout.HorizontalSlider(mc.MouseBankHold, 0.01f, 0.3f);
                GUILayout.Label("  " + DirectFlightUI.Get("RollGain", "滚转增益") + " " + mc.MouseBankHold.ToString("0.00"));
            }
            if (!DirectFlightState.IsActive)
                GUILayout.Label(DirectFlightUI.Get("PilotTip", "需选中本方固定翼飞机（直升机/VTOL 暂未支持）"));

            // 气动模拟总开关（2026-09-10 用户："将气动模型部分（包括专门制作的飞控）作为《气动模拟》
            // 在面板中作为可开启选项，默认使用之前备份的旧直接操控"）——整套气动模型的总闸。
            GUILayout.Space(8);
            string aeroOn = DirectFlightConfig.Loaded.AeroSimEnabled
                ? DirectFlightUI.Get("OnState", "开")
                : DirectFlightUI.Get("OffState", "关");
            if (GUILayout.Button(DirectFlightUI.Get("AeroSimToggle", "气动模拟") + DirectFlightUI.Sep() +aeroOn))
            {
                var c = DirectFlightConfig.Loaded;
                c.AeroSimEnabled = !c.AeroSimEnabled;
                // 关掉时立刻清掉气动状态（航迹/攻角/角速率读数），免得残留值喂给限制器等消费者
                if (!c.AeroSimEnabled) DirectFlightAero.Reset(DirectFlightState.Piloted);
            }
            GUILayout.Label(DirectFlightUI.Get("AeroSimNote",
                "关 = 原版物理 + 本 mod 控制律写杆量（旧直接操控）；开 = 完整气动模型（速度矢量/升力/失速/舵效随动压）"));

            // 襟翼（2026-09-12 用户：F 键开关；动画 Flaps_Takeoff / Flaps_Takeoff_Retract）
            GUILayout.Space(8);
            string flapOn = DirectFlightFlaps.Deployed
                ? DirectFlightUI.Get("OnState", "开") : DirectFlightUI.Get("OffState", "关");
            if (GUILayout.Button(DirectFlightUI.Get("FlapsToggle", "襟翼：%STATE%").Replace("%STATE%", flapOn)
                + " · " + DirectFlightConfig.Loaded.FlapsKey))
                DirectFlightFlaps.ToggleByPanel();
            GUILayout.Label(DirectFlightUI.Get("FlapsNote",
                    "放襟翼：增升（∝ 动压 → 速度越高增升越大）/ 失速速度 ×%STALLSPD% / 诱导阻力 ×%INDD%；超速自动收（%RET%×失速速度）")
                .Replace("%STALLSPD%", DirectFlightConfig.Loaded.FlapsStallSpeedFactor.ToString("0.00"))
                .Replace("%INDD%", DirectFlightConfig.Loaded.FlapsInducedDragScale.ToString("0.00"))
                .Replace("%RET%", DirectFlightConfig.Loaded.FlapsAutoRetractFactor.ToString("0.0")));

            // 本机雷达开关（2026-09-12 用户：T 键；原版 ToggleAirSearchRadars）
            string radarKey = DirectFlightConfig.Loaded.RadarToggleKey.ToString();
            bool? radarOn = DirectFlightRadar.IsOn(DirectFlightState.Piloted);
            string radarState = radarOn == null ? DirectFlightUI.Get("RadarNone", "无")
                : (radarOn.Value ? DirectFlightUI.Get("OnState", "开") : DirectFlightUI.Get("OffState", "关"));
            if (GUILayout.Button(DirectFlightUI.Get("RadarToggle", "雷达：%STATE%").Replace("%STATE%", radarState)
                + " · " + radarKey))
                DirectFlightRadar.Toggle(DirectFlightState.Piloted);

            GUILayout.Space(8);
            GUILayout.Label(DirectFlightUI.Get("HudSection", "HUD 设置"));
            string hudOn = DirectFlightConfig.Loaded.ShowHud
                ? DirectFlightUI.Get("OnState", "开")
                : DirectFlightUI.Get("OffState", "关");
            if (GUILayout.Button(DirectFlightUI.Get("HudToggle", "HUD 读数：%STATE%").Replace("%STATE%", hudOn)))
                DirectFlightConfig.Loaded.ShowHud = !DirectFlightConfig.Loaded.ShowHud;
            if (GUILayout.Button(DirectFlightUI.Get("HudMode", "显示模式") + DirectFlightUI.Sep() +HudModeName(DirectFlightState.HudMode)
                + DirectFlightUI.Get("HudModeKeyHint", " · 键 H")))
                DirectFlightState.HudMode = (DirectFlightState.HudMode + 1) % 4;
            string tgt = DirectFlightConfig.Loaded.ShowTargetIcons
                ? DirectFlightUI.Get("OnState", "开")
                : DirectFlightUI.Get("OffState", "关");
            if (GUILayout.Button(DirectFlightUI.Get("TargetIconsToggle", "目标符号：%STATE%").Replace("%STATE%", tgt)))
                DirectFlightConfig.Loaded.ShowTargetIcons = !DirectFlightConfig.Loaded.ShowTargetIcons;
            string rr = DirectFlightConfig.Loaded.RadarOnlyTargetIcons
                ? DirectFlightUI.Get("OnState", "开")
                : DirectFlightUI.Get("OffState", "关");
            if (GUILayout.Button(DirectFlightUI.Get("RadarOnlyToggle", "目标符号仅雷达(黄菱形)：%STATE%").Replace("%STATE%", rr)))
                DirectFlightConfig.Loaded.RadarOnlyTargetIcons = !DirectFlightConfig.Loaded.RadarOnlyTargetIcons;
            string ace = DirectFlightConfig.Loaded.AceMode
                ? DirectFlightUI.Get("OnState", "开")
                : DirectFlightUI.Get("OffState", "关");
            if (GUILayout.Button(DirectFlightUI.Get("AceToggle", "皇牌空战彩蛋") + DirectFlightUI.Sep() +ace))
                DirectFlightPilot.ToggleAce();
            if (DirectFlightConfig.Loaded.AceMode)
            {
                // 本机血条计价权重（2026-09-11 用户："本机的 CIWS 抗性也应该是导弹×2"）
                float gunFrac = GUILayout.HorizontalSlider(
                    DirectFlightConfig.Loaded.AceGunHitFraction, 0f, 1f);
                if (!Mathf.Approximately(gunFrac, DirectFlightConfig.Loaded.AceGunHitFraction))
                    DirectFlightConfig.Loaded.AceGunHitFraction = gunFrac;
                GUILayout.Label(DirectFlightUI.Get("AceGunFracNote",
                        "  机炮/CIWS 一次命中 = %V% 发导弹（0.5 = 两发机炮顶一发导弹，CIWS 抗性 = 导弹×2；0 = 机炮打不掉血条）")
                    .Replace("%V%", DirectFlightConfig.Loaded.AceGunHitFraction.ToString("0.00")));
            }
            // 失速模拟（2026-09-10 用户：失速速度以下能继续减速、低于后强制低头，速度越低越狠）
            string stallOn = DirectFlightConfig.Loaded.StallEnabled ? DirectFlightUI.Get("OnState", "开") : DirectFlightUI.Get("OffState", "关");
            if (GUILayout.Button(DirectFlightUI.Get("StallToggle", "失速模拟：%STATE%").Replace("%STATE%", stallOn)))
                DirectFlightConfig.Loaded.StallEnabled = !DirectFlightConfig.Loaded.StallEnabled;
            DirectFlightConfig.Loaded.StallPitchRateDeg = GUILayout.HorizontalSlider(
                DirectFlightConfig.Loaded.StallPitchRateDeg, 0f, 90f);
            GUILayout.Label(DirectFlightUI.Get("StallPitchNote",
                    "  失速强制低头 %V% °/s（满严重度时直接转机体；0=不强制低头）")
                .Replace("%V%", DirectFlightConfig.Loaded.StallPitchRateDeg.ToString("0")));
            DirectFlightConfig.Loaded.StallMaxSinkMps = GUILayout.HorizontalSlider(
                DirectFlightConfig.Loaded.StallMaxSinkMps, 0f, 40f);
            GUILayout.Label(DirectFlightUI.Get("StallSinkNote",
                    "  失速额外下沉 %V% m/s（满严重度时航迹下偏）+ 额外减速 %V2% m/s²")
                .Replace("%V%", DirectFlightConfig.Loaded.StallMaxSinkMps.ToString("0"))
                .Replace("%V2%", DirectFlightConfig.Loaded.StallMaxDecelMps2.ToString("0")));
            GUILayout.Label(DirectFlightUI.Get("CounterHint", "干扰弹：按 L"));
            GUILayout.Label(DirectFlightUI.Get("LangHint", "语言切换：面板底部按钮"));

            // 语言切换行（当前语言显示"另一语言"，点击互换）
            string other = DirectFlightUI.GetOther("LangSwitch", DirectFlightUI.IsCn ? "English" : "中文");
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(other, GUILayout.Width(90f))) DirectFlightUI.ToggleLanguage();
            GUILayout.Label(DirectFlightUI.GetOther("LangSwitchNote",
                DirectFlightUI.IsCn ? "界面当前为英文，点击切中文" : "界面当前为中文，点击切英文"));
            GUILayout.EndHorizontal();

            GUILayout.EndScrollView();
            GUI.DragWindow();
        }

        /// <summary>键位表：点按键→按新键/鼠标键重绑；Esc 取消；保存到 directflight.cfg。</summary>
        private void DrawKeybinds()
        {
            GUILayout.Label(DirectFlightUI.Get("KeyEditTitle", "键位表：点右侧按键，再按新键（Esc 取消）"));
            for (int i = 0; i < DirectFlightKeybinds.Rows.Count; i++)
            {
                var r = DirectFlightKeybinds.Rows[i];
                GUILayout.BeginHorizontal();
                GUILayout.Label(DirectFlightUI.Get("Key_" + r.IniKey, r.Label), GUILayout.Width(150f));
                string btn = _rebindIdx == i
                    ? DirectFlightUI.Get("KeyPressHint", "请按键…")
                    : r.Get().ToString();
                if (GUILayout.Button(btn, GUILayout.Width(110f)))
                {
                    _rebindIdx = i;
                    _rebindFrame = Time.frameCount;
                }
                GUILayout.EndHorizontal();
            }
            if (_rebindIdx >= 0 && _rebindIdx < DirectFlightKeybinds.Rows.Count && Time.frameCount > _rebindFrame)
            {
                var e = Event.current;
                if (e != null && e.type == EventType.KeyDown && e.keyCode != KeyCode.None)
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
                else if (e != null && e.type == EventType.MouseDown)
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
            GUILayout.Space(6);
        }

        private float _fltLogT = float.NegativeInfinity;

        /// <summary>
        /// 飞行姿态日志（一行一条，字段固定顺序，便于离线分析）：
        /// V=空速kt AOA/β=攻角侧滑 n=升力载荷 pitch/bank=姿态 pqr=实测角速率（滚/俯/偏）
        /// cmd=本机杆量(pitch,yaw,roll) off=aim误差 f45=大角度混合系数 face=朝向意图权重
        /// dampP/dampR=律里那两个阻尼项 lim=攻角限制(是否夹/上限) ylim=偏航上限 gc=G钳平滑系数 hold=姿态保持
        /// </summary>
        private void LogFlightState(DirectFlightConfig cfg)
        {
            try
            {
                if (cfg == null || !cfg.FlightLog || !DirectFlightDebug.Enabled) return;
                if (!DirectFlightState.IsActive) return;
                float hz = Mathf.Max(1f, cfg.FlightLogHz);
                if (Time.unscaledTime - _fltLogT < 1f / hz) return;
                _fltLogT = Time.unscaledTime;

                var obj = DirectFlightState.Piloted;
                var fw = DirectFlightState.Fw;
                if (obj == null || fw == null) return;
                Vector3 c = DirectFlightState.ActiveCommand;
                Transform t = obj.transform;
                DirectFlightDebug.Diag(string.Format(
                    "FLT t={0:0.00} V={1:0}kt AOA={2:0.0} B={3:0.0} n={4:0.00} pit={5:0.0} bnk={6:0.0} "
                    + "pqr={7:0}/{8:0}/{9:0} cmd=({10:0.00},{11:0.00},{12:0.00}) off={13:0.0} "
                    + "f45={14:0.00} face={15:0.00} dampP={16:0.00} dampR={17:0.00} "
                    + "lim={18}/{19:0.0} ylim={20:0.0} gc={21:0.00} hold={22} mouse={23} cman={24}",
                    Time.unscaledTime, DirectFlightPilot.VelocityMps(fw) * 1.94384f,
                    DirectFlightAero.AoADeg, DirectFlightAero.SideslipDeg, DirectFlightAero.LoadFactorN,
                    Mathf.Asin(Mathf.Clamp(t.forward.y, -1f, 1f)) * Mathf.Rad2Deg, fw.BankAngle,
                    DirectFlightAero.RollRateDeg, DirectFlightAero.PitchRateDeg, DirectFlightAero.YawRateDeg,
                    c.x, c.y, c.z, DirectFlightMouseFlight.DiagOffAng,
                    DirectFlightMouseFlight.DiagF45, DirectFlightMouseFlight.DiagFaceIntent,
                    DirectFlightMouseFlight.DiagPitchDampTerm, DirectFlightMouseFlight.DiagRollDampTerm,
                    DirectFlightAero.LimitActive ? 1 : 0, DirectFlightAero.LimitDeg, DirectFlightAero.YawLimitDeg,
                    DirectFlightPilot.GClampScale, DirectFlightAero.HoldActive ? 1 : 0,
                    DirectFlightState.MouseFlightActive ? 1 : 0,
                    DirectFlightMouseFlight.IsCManual ? 1 : 0));
            }
            catch { }
        }

        private static string Describe(SeaPower.ObjectBase o)
        {
            try { return o.DisplayNameShort; }
            catch { return "?"; }
        }
    }
}
