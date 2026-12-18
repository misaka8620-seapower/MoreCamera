using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace DirectGroundMod
{
    /// <summary>
    /// directground.cfg：键位 + 参数。支持游戏内改键并写回。
    /// 面板固定 Ctrl+T​ogglePanel（默认 Ctrl+F9）。
    /// </summary>
    internal sealed class DirectGroundConfig
    {
        public static DirectGroundConfig Loaded { get; private set; } = new DirectGroundConfig();

        // ---- 键位 ----
        public KeyCode EnterExit = KeyCode.F8;
        public KeyCode TogglePanel = KeyCode.F9;       // 需按住 Ctrl
        public KeyCode Scope = KeyCode.LeftShift;      // 切换开镜
        public KeyCode ScopeZoom = KeyCode.Mouse1;     // 炮镜大小切换（平滑）
        public KeyCode FreeLook = KeyCode.C;           // 按住自由视角，不动 AIM
        public KeyCode ThermalKey = KeyCode.N;         // 正常 ⇄ 热成像
        public KeyCode Lase = KeyCode.X;
        public KeyCode FirePrimary = KeyCode.Mouse0;
        public KeyCode FireSecondary = KeyCode.V;       // 副武器开火（所有非导弹副武器同时开火）
        public KeyCode MissileFire = KeyCode.R;
        public KeyCode MissileLock = KeyCode.LeftControl; // IR/雷达弹搜索/锁定
        public KeyCode LeadToggle = KeyCode.B;          // 指令线导弹：全人工 ⇄ 自动提前量
        public KeyCode MissileView = KeyCode.H;         // 导弹导引头视角（进/出）
        public KeyCode WeaponCycle = KeyCode.None;     // 已停用（副武器全部同时开火，不再循环）
        public KeyCode LockAcquire = KeyCode.Z;
        public KeyCode LockClear = KeyCode.Y;
        public KeyCode RadarTargetCycle = KeyCode.T;
        public KeyCode HudToggle = KeyCode.H;
        public KeyCode FreeCursor = KeyCode.LeftAlt;
        public KeyCode ThrottleUp = KeyCode.W;
        public KeyCode ThrottleDown = KeyCode.S;
        public KeyCode SteerLeft = KeyCode.A;
        public KeyCode SteerRight = KeyCode.D;
        public KeyCode[] AmmoKeys =
        {
            KeyCode.Alpha1, KeyCode.Alpha2, KeyCode.Alpha3, KeyCode.Alpha4, KeyCode.Alpha5,
            KeyCode.Alpha6, KeyCode.Alpha7, KeyCode.Alpha8, KeyCode.Alpha9
        };

        // ---- 参数 ----
        public float MouseSensitivity = 3.0f;
        public float ScopeMouseSensitivity = 1.0f;     // 炮镜灵敏度倍率（再除以镜内倍率）
        public float ScopeAimSmoothTime = 0f;          // AIM 平滑时间常数（秒），0=不平滑（炮镜已由机构限速）
        public float ScopeReticleScale = 1.0f;         // 炮镜矢量分划大小倍率
        public float ScopeReticleThickness = 0.5f;     // 炮镜矢量分划线宽倍率（1=原始粗细）
        public float CameraDistance = 14f;             // 米
        public float CameraHeight = 2.5f;                // 米
        public float CameraFov = 55f;
        public float ScopeZoomMin = 4f;
        public float ScopeZoomMax = 12f;
        public float ScopeZoomAaaMax = 16f;
        public float ScopeZoomStep = 1f;
        public float LaseMaxRange = 10000f;            // 米（激光测距上限 10km）
        public float LockRangeKm = 25f;                // Z 锁定半径
        public float LockBoxSize = 260f;               // 方形角标边长（像素）
        public float LockTime = 1.0f;                  // 1 秒锁定
        public float RangeTime = 0.8f;                 // 测距读条时长（秒）
        public bool StopToFire = false;                // 开火时自动停车（默认关：边跑边打）
        public bool MouseSteer = false;                // 鼠标水平转向（第三人称）
        public float MouseSteerGain = 20f;             // 鼠标转向速率倍率
        public bool BallisticElevation = true;         // 测距后自动装订密位（炮管比瞄准线高一个射角；瞄准线仍在 AIM 上）
        public bool HideVehicleInScope = true;
        public bool ShowHelp = true;
        public bool AimDebugLog = true;                // 每秒输出俯仰诊断日志

        private static string FilePath
        {
            get { return DirectGroundPaths.FileIn("directground.cfg"); }
        }

        public static void Load()
        {
            var c = new DirectGroundConfig();
            try
            {
                if (File.Exists(FilePath))
                {
                    foreach (string raw in File.ReadAllLines(FilePath))
                    {
                        string line = raw.Trim();
                        if (line.Length == 0 || line[0] == ';' || line[0] == '#') continue;
                        int eq = line.IndexOf('=');
                        if (eq <= 0) continue;
                        string k = line.Substring(0, eq).Trim();
                        string v = line.Substring(eq + 1).Trim();
                        int semi = v.IndexOf(';');
                        if (semi >= 0) v = v.Substring(0, semi).Trim();
                        c.ApplyKey(k, v);
                    }
                    DirectGroundDebug.Info("配置已加载: " + FilePath);
                }
                else
                {
                    DirectGroundDebug.Info("未找到 directground.cfg，使用默认配置");
                    c.Save();
                }
            }
            catch (Exception e)
            {
                DirectGroundDebug.Warn("配置读取失败，使用默认: " + e.Message);
            }
            Loaded = c;
        }

        private void ApplyKey(string k, string v)
        {
            float f;
            bool b;
            switch (k)
            {
                case "EnterExit": EnterExit = ParseKey(v, EnterExit); break;
                case "TogglePanel": TogglePanel = ParseKey(v, TogglePanel); break;
                case "Scope": Scope = ParseKey(v, Scope); break;
                case "ScopeZoom": ScopeZoom = ParseKey(v, ScopeZoom); break;
                case "FreeLook": FreeLook = ParseKey(v, FreeLook); break;
                case "ThermalKey": ThermalKey = ParseKey(v, ThermalKey); break;
                case "Lase": Lase = ParseKey(v, Lase); break;
                case "FirePrimary": FirePrimary = ParseKey(v, FirePrimary); break;
                case "FireSecondary": FireSecondary = ParseKey(v, FireSecondary); break;
                case "MissileFire": MissileFire = ParseKey(v, MissileFire); break;
                case "MissileLock": MissileLock = ParseKey(v, MissileLock); break;
                case "LeadToggle": LeadToggle = ParseKey(v, LeadToggle); break;
                case "MissileView": MissileView = ParseKey(v, MissileView); break;
                case "WeaponCycle": WeaponCycle = ParseKey(v, WeaponCycle); break;
                case "LockAcquire": LockAcquire = ParseKey(v, LockAcquire); break;
                case "LockClear": LockClear = ParseKey(v, LockClear); break;
                case "RadarTargetCycle": RadarTargetCycle = ParseKey(v, RadarTargetCycle); break;
                case "HudToggle": HudToggle = ParseKey(v, HudToggle); break;
                case "FreeCursor": FreeCursor = ParseKey(v, FreeCursor); break;
                case "ThrottleUp": ThrottleUp = ParseKey(v, ThrottleUp); break;
                case "ThrottleDown": ThrottleDown = ParseKey(v, ThrottleDown); break;
                case "SteerLeft": SteerLeft = ParseKey(v, SteerLeft); break;
                case "SteerRight": SteerRight = ParseKey(v, SteerRight); break;
                case "Ammo1": AmmoKeys[0] = ParseKey(v, AmmoKeys[0]); break;
                case "Ammo2": AmmoKeys[1] = ParseKey(v, AmmoKeys[1]); break;
                case "Ammo3": AmmoKeys[2] = ParseKey(v, AmmoKeys[2]); break;
                case "Ammo4": AmmoKeys[3] = ParseKey(v, AmmoKeys[3]); break;
                case "Ammo5": AmmoKeys[4] = ParseKey(v, AmmoKeys[4]); break;
                case "Ammo6": AmmoKeys[5] = ParseKey(v, AmmoKeys[5]); break;
                case "Ammo7": AmmoKeys[6] = ParseKey(v, AmmoKeys[6]); break;
                case "Ammo8": AmmoKeys[7] = ParseKey(v, AmmoKeys[7]); break;
                case "Ammo9": AmmoKeys[8] = ParseKey(v, AmmoKeys[8]); break;
                case "MouseSensitivity": if (float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out f)) MouseSensitivity = f; break;
                case "ScopeMouseSensitivity": if (float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out f)) ScopeMouseSensitivity = f; break;
                case "ScopeAimSmoothTime": if (float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out f)) ScopeAimSmoothTime = f; break;
                case "ScopeReticleScale": if (float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out f)) ScopeReticleScale = f; break;
                case "ScopeReticleThickness": if (float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out f)) ScopeReticleThickness = Mathf.Max(0.05f, f); break;
                case "CameraDistance": if (float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out f)) CameraDistance = f; break;
                case "CameraHeight": if (float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out f)) CameraHeight = f; break;
                case "CameraFov": if (float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out f)) CameraFov = f; break;
                case "ScopeZoomMin": if (float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out f)) ScopeZoomMin = f; break;
                case "ScopeZoomMax": if (float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out f)) ScopeZoomMax = f; break;
                case "ScopeZoomAaaMax": if (float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out f)) ScopeZoomAaaMax = f; break;
                case "ScopeZoomStep": if (float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out f)) ScopeZoomStep = f; break;
                case "LaseMaxRange": if (float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out f)) LaseMaxRange = f; break;
                case "LockRangeKm": if (float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out f)) LockRangeKm = f; break;
                case "LockBoxSize": if (float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out f)) LockBoxSize = f; break;
                case "LockTime": if (float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out f)) LockTime = f; break;
                case "RangeTime": if (float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out f)) RangeTime = f; break;
                case "StopToFire": if (bool.TryParse(v, out b)) StopToFire = b; break;
                case "MouseSteer": if (bool.TryParse(v, out b)) MouseSteer = b; break;
                case "MouseSteerGain": if (float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out f)) MouseSteerGain = f; break;
                case "BallisticElevation": if (bool.TryParse(v, out b)) BallisticElevation = b; break;
                case "HideVehicleInScope": if (bool.TryParse(v, out b)) HideVehicleInScope = b; break;
                case "ShowHelp": if (bool.TryParse(v, out b)) ShowHelp = b; break;
                case "AimDebugLog": if (bool.TryParse(v, out b)) AimDebugLog = b; break;
            }
        }

        private static KeyCode ParseKey(string s, KeyCode fallback)
        {
            if (string.IsNullOrEmpty(s)) return fallback;
            if (s.Equals("None", StringComparison.OrdinalIgnoreCase)) return KeyCode.None;
            KeyCode k;
            return Enum.TryParse(s, true, out k) ? k : fallback;
        }

        /// <summary>写回完整配置（改键后调用）。</summary>
        public void Save()
        {
            try
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine("; ===== Direct Ground 地面直接操控配置 =====");
                sb.AppendLine("; 面板：Ctrl+F9（Ctrl 固定）");
                sb.AppendLine("[Keys]");
                sb.AppendLine("EnterExit=" + EnterExit);
                sb.AppendLine("TogglePanel=" + TogglePanel);
                sb.AppendLine("Scope=" + Scope);
                sb.AppendLine("ScopeZoom=" + ScopeZoom);
                sb.AppendLine("FreeLook=" + FreeLook);
                sb.AppendLine("ThermalKey=" + ThermalKey);
                sb.AppendLine("Lase=" + Lase);
                sb.AppendLine("FirePrimary=" + FirePrimary);
                sb.AppendLine("FireSecondary=" + FireSecondary);
                sb.AppendLine("MissileFire=" + MissileFire);
                sb.AppendLine("MissileLock=" + MissileLock);
                sb.AppendLine("LeadToggle=" + LeadToggle);
                sb.AppendLine("MissileView=" + MissileView);
                sb.AppendLine("WeaponCycle=" + WeaponCycle);
                sb.AppendLine("LockAcquire=" + LockAcquire);
                sb.AppendLine("LockClear=" + LockClear);
                sb.AppendLine("RadarTargetCycle=" + RadarTargetCycle);
                sb.AppendLine("HudToggle=" + HudToggle);
                sb.AppendLine("FreeCursor=" + FreeCursor);
                sb.AppendLine("ThrottleUp=" + ThrottleUp);
                sb.AppendLine("ThrottleDown=" + ThrottleDown);
                sb.AppendLine("SteerLeft=" + SteerLeft);
                sb.AppendLine("SteerRight=" + SteerRight);
                for (int i = 0; i < AmmoKeys.Length; i++) sb.AppendLine("Ammo" + (i + 1) + "=" + AmmoKeys[i]);
                sb.AppendLine();
                sb.AppendLine("[Settings]");
                sb.AppendLine("MouseSensitivity=" + F(MouseSensitivity));
                sb.AppendLine("ScopeMouseSensitivity=" + F(ScopeMouseSensitivity));
                sb.AppendLine("ScopeAimSmoothTime=" + F(ScopeAimSmoothTime));
                sb.AppendLine("ScopeReticleScale=" + F(ScopeReticleScale));
                sb.AppendLine("ScopeReticleThickness=" + F(ScopeReticleThickness));
                sb.AppendLine("CameraDistance=" + F(CameraDistance));
                sb.AppendLine("CameraHeight=" + F(CameraHeight));
                sb.AppendLine("CameraFov=" + F(CameraFov));
                sb.AppendLine("ScopeZoomMin=" + F(ScopeZoomMin));
                sb.AppendLine("ScopeZoomMax=" + F(ScopeZoomMax));
                sb.AppendLine("ScopeZoomAaaMax=" + F(ScopeZoomAaaMax));
                sb.AppendLine("ScopeZoomStep=" + F(ScopeZoomStep));
                sb.AppendLine("LaseMaxRange=" + F(LaseMaxRange));
                sb.AppendLine("LockRangeKm=" + F(LockRangeKm));
                sb.AppendLine("LockBoxSize=" + F(LockBoxSize));
                sb.AppendLine("LockTime=" + F(LockTime));
                sb.AppendLine("RangeTime=" + F(RangeTime));
                sb.AppendLine("StopToFire=" + StopToFire);
                sb.AppendLine("MouseSteer=" + MouseSteer);
                sb.AppendLine("MouseSteerGain=" + F(MouseSteerGain));
                sb.AppendLine("BallisticElevation=" + BallisticElevation);
                sb.AppendLine("HideVehicleInScope=" + HideVehicleInScope);
                sb.AppendLine("ShowHelp=" + ShowHelp);
                sb.AppendLine("AimDebugLog=" + AimDebugLog);
                File.WriteAllText(FilePath, sb.ToString());
            }
            catch (Exception e)
            {
                DirectGroundDebug.Warn("配置写回失败: " + e.Message);
            }
        }

        private static string F(float v) => v.ToString("0.###", CultureInfo.InvariantCulture);

        /// <summary>
        /// 热键"单独按才生效"（用户 2026-12-11）：没配修饰键的开关类热键，
        /// 按住其它 Ctrl/Alt/Shift 时一律不触发（例如 F8 不被 Ctrl+F8 连带触发）。
        /// 热键本身若是修饰键（Shift 等），它自己不算"其它修饰键"。
        /// </summary>
        public static bool KeyDownAlone(KeyCode k)
        {
            if (k == KeyCode.None || !Input.GetKeyDown(k)) return false;
            bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            bool alt = Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt);
            bool shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            if (k == KeyCode.LeftControl || k == KeyCode.RightControl) ctrl = false;
            if (k == KeyCode.LeftAlt || k == KeyCode.RightAlt) alt = false;
            if (k == KeyCode.LeftShift || k == KeyCode.RightShift) shift = false;
            return !ctrl && !alt && !shift;
        }
    }
}
