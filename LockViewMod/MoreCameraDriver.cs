using System.Globalization;
using SeaPower;
using UnityEngine;

namespace MoreCameraMod
{
    /// <summary>
    /// 常驻驱动：Update 里检测管理面板开关（F6）与锁定视角目标失效自动退出；
    /// OnGUI 里绘制管理面板（IMGUI，参考游戏 F10 管理员面板的 GUI.Window 模式）。
    /// 面板分块显示五个独立功能：锁定视角、第一人称、线性摄像机、旋转锁定、鼠标平滑旋转。
    /// 全部叠加在原版相机模式上，不切换模式；锁定视角/第一人称/线性摄像机/旋转锁定由面板开关，
    /// 鼠标平滑旋转由 F7 切换。面板 UI 文字默认英文（language_en），可点面板底部按钮切换中英
    /// （语言文件 language_cn/en 的 LockViewMod_ui.ini，两种语言同时缓存，切换不读盘）。
    /// </summary>
    public sealed class MoreCameraDriver : MonoBehaviour
    {
        private bool _showPanel;
        private bool _spawned;       // 本次运行是否已摆放过默认位置（之后保留用户拖动位置）
        private Rect _panelRect;
        private Vector2 _scroll;
        private bool _pacLevelChecked;   // 是否已对"进入关卡"做过一次 3PAC 惰性检查
        private static string _rmbZoomFactorText; // 右键放大倍数输入框当前文本（初次显示用 cfg 值填充）

        private void Awake()
        {
            // 默认尺寸（稍大便于阅读，标题栏可拖动窗口位置）。
            // 位置不在 Awake 算：启动时 Screen 分辨率可能还没就绪（读到 0 → 面板偏到左上），
            // 改到首次打开面板时按当时屏幕实时居中（见 PlaceAtTopCenter）。
            _panelRect = new Rect(0f, 0f, 440f, 560f);
        }

        /// <summary>把面板摆到屏幕正上方（水平居中、顶部留 30，不超屏）。</summary>
        private void PlaceAtTopCenter()
        {
            float w = _panelRect.width;
            float x = (Screen.width - w) / 2f;
            if (x < 0f) x = 0f;
            float top = 30f;
            if (top + _panelRect.height > Screen.height) top = Mathf.Max(0f, Screen.height - _panelRect.height);
            _panelRect.x = x;
            _panelRect.y = top;
        }

        private void Update()
        {
            var cfg = MoreCameraConfig.Loaded;

            // 惰性 3PAC 兼容：进关卡（首次出现选中单位）才检查挂钩。AnchorChain 启动已加载全部插件 DLL，
            // 此刻 3PAC 必然就绪——装了才挂钩，没装则静默跳过（PacType 不触发 TypeByName 的 Warning）。
            // 不再像旧版那样启动即每秒 TypeByName 轮询：那会让没装 3PAC 的用户刷 "Could not find type" 警告。
            if (!_pacLevelChecked)
            {
                var rp = Singleton<RenderPosition>.Instance;
                if (rp != null && rp.getSelectedObject() != null)
                {
                    _pacLevelChecked = true;
                    try { MoreCameraMod.Instance.EnsurePacCompat(); }
                    catch { /* 忽略，首次第一人称触发点会再兜底 */ }
                }
            }

            // 锁定视角的视线目标被销毁（命中/坠海等）→ 自动关闭
            if (MoreCameraState.IsActive && MoreCameraState.A == null)
                MoreCameraCore.Exit();

            // ===== 各可开关功能快捷键（未设置 None 不响应；**单独按才生效**，2026-12-11） =====
            if (MoreCameraConfig.KeyDownAlone(cfg.ToggleMoreCamera)) MoreCameraCore.ToggleLock();
            if (MoreCameraConfig.KeyDownAlone(cfg.ToggleFirstPerson)) FirstPersonCore.Toggle();
            if (MoreCameraConfig.KeyDownAlone(cfg.ToggleLinearCamera)) LinearCameraCore.Toggle();
            if (MoreCameraConfig.KeyDownAlone(cfg.ToggleMouseLook)) MouseLookCore.Toggle();
            if (MoreCameraConfig.KeyDownAlone(cfg.JoystickToggle)) MouseJoystickCore.Toggle();
            if (MoreCameraConfig.KeyDownAlone(cfg.ToggleMeshOrigin)) MeshOriginCore.Toggle();
            if (MoreCameraConfig.KeyDownAlone(cfg.ToggleAutoFov)) MoreCameraCore.ToggleAutoFov();
            if (MoreCameraConfig.KeyDownAlone(cfg.ToggleDrift)) MoreCameraCore.ToggleDrift();
            if (MoreCameraConfig.KeyDownAlone(cfg.RecenterView)) MouseLookCore.RequestRecenter();
            // 3PAC 视觉锁（3PAC 判定通过 + 驾驶中才生效；按键粘住，再按释放——内部自理门控）
            if (cfg.PacLookLock && MoreCameraConfig.KeyDownAlone(cfg.PacLookLockKey))
                PacVisualLock.HandleKey();

            // ===== 鼠标操作禁用仲裁：锁定+第一人称同开 → 强制关闭并禁用鼠标旋转/摇杆（座舱镜头已在链末同步主相机，无撕裂）
            // 关闭锁定模式（解除禁用）时，把之前被强制关掉的鼠标操作自动恢复。
            bool blocked = MoreCameraState.IsActive && FirstPersonState.Active;
            if (blocked != MoreCameraState.MouseOpsBlocked)
            {
                MoreCameraState.MouseOpsBlocked = blocked;
                if (blocked)
                {
                    // 记下哪些在强制关闭前是开着的 → 解除后恢复
                    MoreCameraState.SavedMouseLook = MouseLookState.Active;
                    MoreCameraState.SavedMouseJoystick = MouseJoystickState.Active;
                    if (MouseLookState.Active) MouseLookCore.Toggle();
                    if (MouseJoystickState.Active) MouseJoystickCore.Toggle();
                    MoreCameraDebug.Info("MoreCamera: 锁定+第一人称同开，鼠标旋转/摇杆已强制关闭并禁用");
                }
                else
                {
                    bool restoreLook = MoreCameraState.SavedMouseLook && !MouseLookState.Active;
                    bool restoreJoy = MoreCameraState.SavedMouseJoystick && !MouseJoystickState.Active;
                    MoreCameraState.SavedMouseLook = false;
                    MoreCameraState.SavedMouseJoystick = false;
                    if (restoreLook) MouseLookCore.Toggle();
                    if (restoreJoy) MouseJoystickCore.Toggle();
                    MoreCameraDebug.Info(restoreLook || restoreJoy
                        ? "MoreCamera: 解除锁定+第一人称禁用，自动恢复鼠标旋转/摇杆"
                        : "MoreCamera: 解除鼠标操作禁用");
                }
            }

            // 第一人称观察点移动（LeftShift+WASDRF 基于飞机移动）
            FirstPersonCore.UpdateWalk();

            // 3PAC 锁定目标 → 同步为本 mod 视线目标 A（cfg Follow3PacLock；每帧，3PAC 无锁不动）
            MoreCameraCore.TrySyncPacLockTarget();

            // 管理面板开关（F6；单独按才生效）
            if (MoreCameraConfig.KeyDownAlone(cfg.TogglePanel))
            {
                _showPanel = !_showPanel;
                // 首次打开时按当前屏幕分辨率摆到屏幕正上方；之后保留用户拖动位置直到本次运行结束
                if (_showPanel && !_spawned)
                {
                    PlaceAtTopCenter();
                    _spawned = true;
                }
                MoreCameraDebug.Info($"MoreCamera: 面板 {(_showPanel ? "开" : "关")} | 锁定视角={MoreCameraState.IsActive} 第一人称={FirstPersonState.Active} 线性={LinearCameraState.Active} 鼠标旋转={MouseLookState.Active} 摇杆={MouseJoystickState.Active} 原点={MeshOriginState.Active}");
            }
        }

        private void LateUpdate()
        {
            // 3PAC 视觉锁保持观察：Unity 保证 LateUpdate 晚于一切 Update（含 3PAC PilotController.Update），
            // 在此看 CurrentTarget 被 3PAC clear/cycle/reset/退驾驶清掉或切走 → 释放 override（放行 3PAC）。
            PacVisualLock.CheckKeepOverride();
        }

        private void OnGUI()
        {
            // 3PAC 视觉锁范围圈：视线中心细空心圆（= cfg.PacLookLockConeDeg 对应屏幕半径，随缩放 FOV 实时变）。
            // 只在 3PAC 判定通过 + 驾驶中绘制；面板无关，恒先画（面板 Window 后画盖在上面）。
            PacVisualLock.DrawRangeCircle();

            if (!_showPanel) return;
            // 保险：即便面板由其他路径打开，首次绘制前也按当前屏幕摆到正上方
            if (!_spawned)
            {
                PlaceAtTopCenter();
                _spawned = true;
            }
            _panelRect = GUI.Window(400, _panelRect, DrawPanel, MoreCameraUI.Get("PanelTitle", "MoreCamera 相机功能"));
        }

        /// <summary>功能快捷键显示：未绑定（None）返回空串，不显示。</summary>
        private static string KeyHint(KeyCode k)
        {
            return k == KeyCode.None ? "" : " · 键 " + k;
        }

        private void DrawPanel(int windowId)
        {
            var cfg = MoreCameraConfig.Loaded;
            string on = MoreCameraUI.Get("OnSuffix", "（已开启）");

            GUILayout.BeginVertical();
            _scroll = GUILayout.BeginScrollView(_scroll);

            // ===== 锁定视角（叠加，视觉锁 A，位置原版） =====
            GUILayout.Label(MoreCameraUI.Get("MoreCameraTitle", "锁定视角") + (MoreCameraState.IsActive ? on : ""));
            GUILayout.Label(MoreCameraUI.Get("MoreCameraDesc", "视觉锁A · 位置用原版F1/F2 · 滚轮FOV") + KeyHint(cfg.ToggleMoreCamera));
            if (GUILayout.Button(MoreCameraUI.Get("SetA", "设为视线目标 A（当前选中）")))
                MoreCameraCore.SetAFromSelection();
            GUILayout.Label(MoreCameraUI.Get("LabelViewA", "视线目标 A") + ": " + MoreCameraCore.Describe(MoreCameraState.A));
            if (MoreCameraState.IsActive)
            {
                if (GUILayout.Button(MoreCameraUI.Get("ExitMoreCamera", "关闭锁定视角"))) MoreCameraCore.Exit();
            }
            else
            {
                if (GUILayout.Button(MoreCameraUI.Get("EnterMoreCamera", "开启锁定视角"))) MoreCameraCore.Enter();
            }
            // 自动 FOV 局内开关（初始跟随 cfg 的 DynamicFov）
            string af = MoreCameraState.AutoFov
                ? MoreCameraUI.Get("OnState", "开")
                : MoreCameraUI.Get("OffState", "关");
            if (GUILayout.Button(MoreCameraUI.Get("AutoFovToggle", "自动FOV（保持目标角大小）：%STATE%")
                    .Replace("%STATE%", af) + KeyHint(cfg.ToggleAutoFov)))
                MoreCameraCore.ToggleAutoFov();

            // 随机漂移局内开关（初始跟随 cfg 的 Drift；仍锁定，中心点在目标附近漂移）
            string df = MoreCameraState.Drift
                ? MoreCameraUI.Get("OnState", "开")
                : MoreCameraUI.Get("OffState", "关");
            if (GUILayout.Button(MoreCameraUI.Get("DriftToggle", "随机漂移（中心点在目标附近漂移）：%STATE%")
                    .Replace("%STATE%", df) + KeyHint(cfg.ToggleDrift)))
                MoreCameraCore.ToggleDrift();

            // 漂移角度/速度滑条（局内可调，方便试效果）
            GUILayout.BeginHorizontal();
            GUILayout.Label(MoreCameraUI.Get("DriftAngle", "漂移角度") + ": " + cfg.DriftAngle.ToString("0.00") + "°", GUILayout.Width(190f));
            cfg.DriftAngle = GUILayout.HorizontalSlider(cfg.DriftAngle, 0.02f, 3f);
            GUILayout.EndHorizontal();
            GUILayout.BeginHorizontal();
            GUILayout.Label(MoreCameraUI.Get("DriftSpeed", "漂移速度") + ": " + cfg.DriftSpeed.ToString("0.00"), GUILayout.Width(190f));
            cfg.DriftSpeed = GUILayout.HorizontalSlider(cfg.DriftSpeed, 0.02f, 3f);
            GUILayout.EndHorizontal();

            // 距离比例缩放开关（漂移角度/速度随"距离/自动FOV参考距离"缩放，局内可切；同步自动FOV）
            string ds = cfg.DriftDistScale
                ? MoreCameraUI.Get("OnState", "开")
                : MoreCameraUI.Get("OffState", "关");
            if (GUILayout.Button(MoreCameraUI.Get("DriftDistScale", "漂移距离缩放（随距离变化，与自动FOV同步）：%STATE%")
                    .Replace("%STATE%", ds)))
                cfg.DriftDistScale = !cfg.DriftDistScale;
            // 显示当前缩放系数（距离/参考距离封顶值），方便观察同步效果
            if (cfg.DriftDistScale && MoreCameraState.Drift)
                GUILayout.Label(MoreCameraUI.Get("DriftDistFactor", "当前缩放系数") + ": " + MoreCameraCore.LastDriftScale.ToString("0.00") + "×");

            // 滚轮 FOV 灵敏度滑条（面板可调，锁定跟踪/第一人称滚轮共用）
            GUILayout.BeginHorizontal();
            GUILayout.Label(MoreCameraUI.Get("FovSens", "滚轮FOV灵敏度") + ": " + cfg.FovScrollSensitivity.ToString("0.00"), GUILayout.Width(190f));
            cfg.FovScrollSensitivity = GUILayout.HorizontalSlider(cfg.FovScrollSensitivity, 1.0f, 3.0f);
            GUILayout.EndHorizontal();

            // 第一人称锁定平滑转向开关（仅 FP+锁定生效；平滑转到目标，取消锁定继承当前朝向）
            string sl = cfg.LockSmooth
                ? MoreCameraUI.Get("OnState", "开")
                : MoreCameraUI.Get("OffState", "关");
            if (GUILayout.Button(MoreCameraUI.Get("LockSmoothToggle", "锁定平滑转向目标（第一人称）：%STATE%")
                    .Replace("%STATE%", sl)))
                cfg.LockSmooth = !cfg.LockSmooth;
            if (cfg.LockSmooth)
            {
                // 平滑时长滑条（越小转得越快越干脆，0.05≈一点点防跳；局内可调）
                GUILayout.BeginHorizontal();
                GUILayout.Label(MoreCameraUI.Get("LockSmoothTime", "平滑时长") + ": " + cfg.LockSmoothTime.ToString("0.00") + "s", GUILayout.Width(190f));
                cfg.LockSmoothTime = GUILayout.HorizontalSlider(cfg.LockSmoothTime, 0.05f, 3f);
                GUILayout.EndHorizontal();
            }

            GUILayout.Space(12);

            // ===== 线性摄像机（旋转惯性） =====
            GUILayout.Label(MoreCameraUI.Get("LinearTitle", "线性摄像机") + (LinearCameraState.Active ? on : ""));
            GUILayout.Label(MoreCameraUI.Get("LinearDesc", "旋转惯性（鼠标停后漂移+阻尼）") + KeyHint(cfg.ToggleLinearCamera));
            if (GUILayout.Button(LinearCameraState.Active
                    ? MoreCameraUI.Get("ExitLinear", "关闭线性摄像机")
                    : MoreCameraUI.Get("EnterLinear", "开启线性摄像机")))
                LinearCameraCore.Toggle();

            // 线性旋转灵敏度滑条（惯性驱动强度，局内可调，0.01~40）
            GUILayout.BeginHorizontal();
            GUILayout.Label(MoreCameraUI.Get("LinearSens", "线性旋转灵敏度") + ": " + cfg.LinearCameraSensitivity.ToString("0.00"), GUILayout.Width(190f));
            cfg.LinearCameraSensitivity = GUILayout.HorizontalSlider(cfg.LinearCameraSensitivity, 0.01f, 40f);
            GUILayout.EndHorizontal();

            GUILayout.Space(12);

            // ===== 第一人称（面板开关，复制原版锁定+头部旋转） =====
            GUILayout.Label(MoreCameraUI.Get("FpsTitle", "第一人称") + (FirstPersonState.Active ? on : ""));
            GUILayout.Label(MoreCameraUI.Get("FpsDesc", "相机跟随宿主三轴 · 鼠标转头 · Shift+WASDRF 移动观察点") + KeyHint(cfg.ToggleFirstPerson));
            if (GUILayout.Button(FirstPersonState.Active
                    ? MoreCameraUI.Get("ExitFps", "关闭第一人称")
                    : MoreCameraUI.Get("EnterFps", "开启第一人称")))
                FirstPersonCore.Toggle();

            // 近景相机开关（座舱 + 中景双相机方案；用户 2026-10-17）
            string nc = cfg.NearCameraEnabled
                ? MoreCameraUI.Get("OnState", "开")
                : MoreCameraUI.Get("OffState", "关");
            if (GUILayout.Button(MoreCameraUI.Get("NearCamToggle", "近景相机（座舱/中景双相机）：%STATE%")
                    .Replace("%STATE%", nc)))
                FirstPersonCore.SetNearCamera(!cfg.NearCameraEnabled);
            GUILayout.Label(MoreCameraUI.Get("NearCamDesc",
                "关闭后主相机直接渲染机体（机内近处细节可能被近裁剪面裁掉）"));

            // 观察点移动速度滑条（0.01~5 米/秒，局内调整）
            GUILayout.BeginHorizontal();
            GUILayout.Label(MoreCameraUI.Get("FpsWalkSpeed", "观察点移动速度") + ": " + cfg.FpsWalkSpeed.ToString("0.00") + " m/s", GUILayout.Width(190f));
            cfg.FpsWalkSpeed = GUILayout.HorizontalSlider(cfg.FpsWalkSpeed, 0.01f, 5f);
            GUILayout.EndHorizontal();

            // 第一人称隐藏飞行员子模型开关（局内可切，初始 cfg FpsHidePilot；名列表在 cfg FpsHidePilotNames）
            string hp = FirstPersonState.HidePilot
                ? MoreCameraUI.Get("OnState", "开")
                : MoreCameraUI.Get("OffState", "关");
            if (GUILayout.Button(MoreCameraUI.Get("FpsHidePilotToggle", "隐藏飞行员子模型（第一人称）：%STATE%")
                    .Replace("%STATE%", hp)))
                FirstPersonCore.SetHidePilot(!FirstPersonState.HidePilot);

            // 右键放大开关（按右键切换放大 FpsRmbZoomFactor 倍 / 还原）
            string rz = cfg.FpsRmbZoom
                ? MoreCameraUI.Get("OnState", "开")
                : MoreCameraUI.Get("OffState", "关");
            if (GUILayout.Button(MoreCameraUI.Get("FpsRmbZoomToggle", "右键放大（第一人称，按右键切换）：%STATE%")
                    .Replace("%STATE%", rz)))
                cfg.FpsRmbZoom = !cfg.FpsRmbZoom;
            if (cfg.FpsRmbZoom)
            {
                // 放大倍数可手动输入（>1 有效，如 3 / 5 / 10；局内改动立即生效）
                GUILayout.BeginHorizontal();
                GUILayout.Label(MoreCameraUI.Get("FpsRmbZoomFactor", "右键放大倍数") + ":", GUILayout.Width(150f));
                if (string.IsNullOrEmpty(_rmbZoomFactorText))
                    _rmbZoomFactorText = cfg.FpsRmbZoomFactor.ToString("0.##");
                string nt = GUILayout.TextField(_rmbZoomFactorText, GUILayout.Width(64f));
                GUILayout.Label("×", GUILayout.ExpandWidth(false));
                if (nt != _rmbZoomFactorText)
                {
                    _rmbZoomFactorText = nt;
                    if (float.TryParse(nt, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) && v > 1f)
                        cfg.FpsRmbZoomFactor = Mathf.Clamp(v, 1.1f, 90f); // 上限 90：基准 FOV÷90≈≥1（Unity 相机构造下限约 1）
                }
                GUILayout.EndHorizontal();
            }

            GUILayout.Space(12);

            // ===== 鼠标旋转（快捷键切换，独立功能） =====
            bool mouseBlocked = MoreCameraState.MouseOpsBlocked;
            GUILayout.Label(MoreCameraUI.Get("MouseTitle", "鼠标旋转") + (MouseLookState.Active ? on : "")
                + (mouseBlocked ? MoreCameraUI.Get("Disabled", "（禁用）") : ""));
            GUILayout.Label(MoreCameraUI.Get("MouseToggle", "按键 %KEY% 切换")
                .Replace("%KEY%", cfg.ToggleMouseLook.ToString()));
            GUILayout.Label(MoreCameraUI.Get("MouseDesc", "鼠标控制旋转 · 隐藏光标"));
            GUI.enabled = !mouseBlocked;
            if (GUILayout.Button(MouseLookState.Active
                    ? MoreCameraUI.Get("ExitMouse", "关闭鼠标旋转")
                    : MoreCameraUI.Get("EnterMouse", "开启鼠标旋转")))
                MouseLookCore.Toggle();
            GUI.enabled = true;
            if (mouseBlocked)
                GUILayout.Label(MoreCameraUI.Get("MouseBlocked", "锁定+第一人称同开，已禁用"));

            // 鼠标旋转灵敏度滑条（非惯性分支：MouseLookCore 直接乘鼠标轴，局内可调）
            GUILayout.BeginHorizontal();
            GUILayout.Label(MoreCameraUI.Get("MouseSens", "鼠标旋转灵敏度") + ": " + cfg.MouseLookSensitivity.ToString("0.00"), GUILayout.Width(190f));
            cfg.MouseLookSensitivity = GUILayout.HorizontalSlider(cfg.MouseLookSensitivity, 0.1f, 40f);
            GUILayout.EndHorizontal();

            // 平滑回中（RecenterView 键 / 按钮触发：把当前视角平滑带回正前方）
            if (GUILayout.Button(MoreCameraUI.Get("MouseRecenter", "平滑回中（回正前方）") + KeyHint(cfg.RecenterView)))
                MouseLookCore.RequestRecenter();

            GUILayout.Space(12);

            // ===== 鼠标摇杆（线性，独立功能） =====
            bool joyBlocked = MoreCameraState.MouseOpsBlocked;
            GUILayout.Label(MoreCameraUI.Get("JoyTitle", "鼠标摇杆") + (MouseJoystickState.Active ? on : "")
                + (joyBlocked ? MoreCameraUI.Get("Disabled", "（禁用）") : ""));
            GUILayout.Label(MoreCameraUI.Get("JoyDesc", "鼠标偏中心持续旋转 · 回中停止") + KeyHint(cfg.JoystickToggle));
            GUI.enabled = !joyBlocked;
            if (GUILayout.Button(MouseJoystickState.Active
                    ? MoreCameraUI.Get("ExitJoy", "关闭鼠标摇杆")
                    : MoreCameraUI.Get("EnterJoy", "开启鼠标摇杆")))
                MouseJoystickCore.Toggle();
            GUI.enabled = true;
            if (joyBlocked)
                GUILayout.Label(MoreCameraUI.Get("MouseBlocked", "锁定+第一人称同开，已禁用"));

            GUILayout.Space(12);

            GUILayout.EndScrollView();

            GUILayout.Space(6);

            // ===== 语言切换（默认英文；切换按钮/注释始终用“另一语言”显示——点击切到该语言，点击即中英互换） =====
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(MoreCameraUI.GetOther("LangSwitch", MoreCameraUI.IsCn ? "English" : "中文"), GUILayout.ExpandWidth(false)))
                MoreCameraUI.ToggleLanguage();
            GUILayout.Label(MoreCameraUI.GetOther("LangSwitchNote",
                MoreCameraUI.IsCn ? "Click to switch the panel to English" : "界面当前为英文，点击切换为中文"));
            GUILayout.EndHorizontal();

            if (GUILayout.Button(MoreCameraUI.Get("HidePanel", "隐藏面板")))
                _showPanel = false;

            GUILayout.EndVertical();
            GUI.DragWindow();
        }
    }
}
