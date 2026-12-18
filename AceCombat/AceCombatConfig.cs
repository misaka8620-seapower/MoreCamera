using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace AceCombatMod
{
    /// <summary>
    /// 读取 mod 目录下的 acecombat.cfg（简单 key=value，同 DirectFlight/MoreCamera 模式）。
    /// 本 mod 的全部功能都挂在"控制 mod（DirectFlight）的皇牌空战模式"开关上：
    /// 控制 mod 一开皇牌空战 → 本 mod 的面板可用 + 全场飞机规则生效；一关 → 全部还原。
    /// </summary>
    internal sealed class AceCombatConfig
    {
        /// <summary>全局已加载配置。</summary>
        public static AceCombatConfig Loaded { get; private set; } = new AceCombatConfig();

        // ---- 键位 ----
        public KeyCode TogglePanel = KeyCode.F11;  // 功能面板独立开关（FollowControlPanel=1 时不用它）
        public bool FollowControlPanel = true;     // 面板跟着控制 mod 的 F11 管理面板一起显示/消失（1=跟随，0=自己按 TogglePanel 开关）

        // ---- 全场规则（皇牌空战模式下，除被控制 mod 操纵的那一架外，全场飞机生效） ----
        public float AceTurnMultiplier = 1.2f;     // 最大转向率倍数（乘在 _maxTurnRates：pitch/yaw/roll 同乘）
        public float AceAccelMultiplier = 1f;      // 转向加速度倍数（乘在 _maxTurnAccelerations；1=不动）
        public float AceThrustMultiplier = 1.5f;   // 发动机推力倍数（乘在 _maxDryThrust/_maxWetThrust；1=不动）
        public float AceThreatMultiplier = 2f;     // AI 仇恨值倍数（乘 _missilesToSaturateValue/_torpedoesToSaturateValue；越大越招打，1=不动）
        public int AceAircraftHp = 2;               // 血条（以"发导弹"计价）：导弹打光整条、机炮按 GunHitFraction 折算
        public float GunHitFraction = 0.5f;         // 机炮/CIWS 一次命中 = 多少发导弹（0=机炮打不掉血条；默认 0.5）
        public float AceReloadSec = 15f;            // 重装填间隔（秒）：弹药缺额后隔这么久原位补回（同控制 mod 的 15s 装填）
        public bool AceReloadEnabled = true;        // 全场重装填总开关
        public bool ApplyToPilotedUnit = false;     // 是否也作用于"控制 mod 正在操纵的那一架"（默认否：那一架由控制 mod 自己改）
        public bool BossOverrideEnabled = true;     // BOSS 单机设置是否生效
        public float BossBoostSec = 1.5f;           // BOSS 转向爆发：每次持续秒数
        public float BossBoostMul = 5f;             // BOSS 转向爆发：爆发期转向率倍数（2026-09-10 用户：×5）
        public float BossBoostDragK = 0.0058f;      // BOSS 超机动掉速系数 k：dv/dt = −k·v·(G−1)（同控制 mod 的 TurnDecelCoef；0=不掉速）

        // ---- 面板/语言 ----
        public bool ChineseUi = true;               // 面板默认中文

        private static string CfgPath
        {
            get
            {
                string dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? "";
                return Path.Combine(dir, "acecombat.cfg");
            }
        }

        public void Load()
        {
            try
            {
                string p = CfgPath;
                if (!File.Exists(p))
                {
                    AceCombatDebug.Info("AceCombat: 未找到 acecombat.cfg（用默认值）: " + p);
                    return;
                }
                Dictionary<string, string> kv = Parse(File.ReadAllLines(p));
                TogglePanel = ReadKey(kv, "TogglePanel", TogglePanel);
                FollowControlPanel = ReadBool(kv, "FollowControlPanel", FollowControlPanel);
                AceTurnMultiplier = ReadFloat(kv, "AceTurnMultiplier", AceTurnMultiplier);
                AceAccelMultiplier = ReadFloat(kv, "AceAccelMultiplier", AceAccelMultiplier);
                AceThrustMultiplier = ReadFloat(kv, "AceThrustMultiplier", AceThrustMultiplier);
                AceThreatMultiplier = ReadFloat(kv, "AceThreatMultiplier", AceThreatMultiplier);
                AceAircraftHp = ReadInt(kv, "AceAircraftHp", AceAircraftHp);
                GunHitFraction = ReadFloat(kv, "GunHitFraction", GunHitFraction);
                AceReloadSec = ReadFloat(kv, "AceReloadSec", AceReloadSec);
                AceReloadEnabled = ReadBool(kv, "AceReloadEnabled", AceReloadEnabled);
                ApplyToPilotedUnit = ReadBool(kv, "ApplyToPilotedUnit", ApplyToPilotedUnit);
                BossOverrideEnabled = ReadBool(kv, "BossOverrideEnabled", BossOverrideEnabled);
                BossBoostSec = ReadFloat(kv, "BossBoostSec", BossBoostSec);
                BossBoostMul = ReadFloat(kv, "BossBoostMul", BossBoostMul);
                BossBoostDragK = ReadFloat(kv, "BossBoostDragK", BossBoostDragK);
                ChineseUi = ReadBool(kv, "ChineseUi", ChineseUi);
                AceCombatDebug.Info("AceCombat: cfg 已加载 转向×" + AceTurnMultiplier.ToString("0.00")
                    + " 加速度×" + AceAccelMultiplier.ToString("0.00")
                    + " 扛弹" + AceAircraftHp + " 装填" + AceReloadSec.ToString("0") + "s");
            }
            catch (Exception e)
            {
                AceCombatDebug.Info("AceCombat: cfg 加载异常: " + e);
            }
        }

        /// <summary>把当前值写回 acecombat.cfg（面板改过的全局参数落盘）。</summary>
        public void Save()
        {
            try
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine("# Ace Combat（皇牌空战扩展）配置 —— 改动后写回本文件");
                sb.AppendLine("# 本 mod 全部功能挂在控制 mod(DirectFlight) 的「皇牌空战模式」开关上：控制 mod 一关，本 mod 全部还原。");
                sb.AppendLine();
                sb.AppendLine("[Keys]");
                sb.AppendLine("TogglePanel=" + TogglePanel);
                sb.AppendLine("FollowControlPanel=" + FollowControlPanel + "   # 1=面板跟着控制 mod 的 F11 面板一起显示/消失（推荐）");
                sb.AppendLine();
                sb.AppendLine("[Ace]");
                sb.AppendLine("AceTurnMultiplier=" + AceTurnMultiplier.ToString("0.###", CultureInfo.InvariantCulture) + "   # 全场飞机最大转向率倍数");
                sb.AppendLine("AceAccelMultiplier=" + AceAccelMultiplier.ToString("0.###", CultureInfo.InvariantCulture) + "  # 全场飞机转向加速度倍数（1=不改）");
                sb.AppendLine("AceThrustMultiplier=" + AceThrustMultiplier.ToString("0.###", CultureInfo.InvariantCulture) + "  # 全场飞机发动机推力倍数（干推/加力同乘）");
                sb.AppendLine("AceThreatMultiplier=" + AceThreatMultiplier.ToString("0.###", CultureInfo.InvariantCulture) + "  # 全场飞机 AI 仇恨值倍数（越大越招打）");
                sb.AppendLine("AceAircraftHp=" + AceAircraftHp + "                 # 全场飞机血条（以发导弹计价：2 = 挨 2 发导弹）");
                sb.AppendLine("GunHitFraction=" + GunHitFraction.ToString("0.###", CultureInfo.InvariantCulture) + "          # 机炮/CIWS 一次命中 = 多少发导弹（共用同一条血条）");
                sb.AppendLine("AceReloadSec=" + AceReloadSec.ToString("0.#", CultureInfo.InvariantCulture) + "            # 缺弹后重装填间隔（秒）");
                sb.AppendLine("AceReloadEnabled=" + AceReloadEnabled);
                sb.AppendLine("ApplyToPilotedUnit=" + ApplyToPilotedUnit + "     # 是否也作用于控制 mod 操纵的那一架（默认否）");
                sb.AppendLine("BossOverrideEnabled=" + BossOverrideEnabled + "   # BOSS 单机设置是否生效（BOSS 是局内设置，不落盘）");
                sb.AppendLine("BossBoostSec=" + BossBoostSec.ToString("0.###", CultureInfo.InvariantCulture) + "            # BOSS 转向爆发：每次持续秒数");
                sb.AppendLine("BossBoostMul=" + BossBoostMul.ToString("0.###", CultureInfo.InvariantCulture) + "            # BOSS 转向爆发：爆发期转向率倍数");
                sb.AppendLine("BossBoostDragK=" + BossBoostDragK.ToString("0.####", CultureInfo.InvariantCulture) + "         # BOSS 超机动掉速系数：dv/dt=-k*v*(G-1)（同控制 mod TurnDecelCoef；0=不掉速）");
                sb.AppendLine();
                sb.AppendLine("[UI]");
                sb.AppendLine("ChineseUi=" + ChineseUi);
                File.WriteAllText(CfgPath, sb.ToString());
            }
            catch (Exception e)
            {
                AceCombatDebug.Info("AceCombat: cfg 保存异常: " + e);
            }
        }

        // ---- 简单 ini 解析 ----

        internal static Dictionary<string, string> Parse(string[] lines)
        {
            var kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in lines)
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == ';' || line[0] == '#' || line[0] == '[') continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string k = line.Substring(0, eq).Trim();
                string v = line.Substring(eq + 1);
                int c = v.IndexOf('#');           // 行内注释
                if (c >= 0) v = v.Substring(0, c);
                int s = v.IndexOf(';');
                if (s >= 0) v = v.Substring(0, s);
                v = v.Trim();
                if (k.Length > 0) kv[k] = v;
            }
            return kv;
        }

        internal static KeyCode ReadKey(Dictionary<string, string> kv, string key, KeyCode def)
        {
            try
            {
                if (kv.TryGetValue(key, out string v) && v.Length > 0)
                    return (KeyCode)Enum.Parse(typeof(KeyCode), v, true);
            }
            catch { }
            return def;
        }

        internal static float ReadFloat(Dictionary<string, string> kv, string key, float def)
        {
            if (kv.TryGetValue(key, out string v)
                && float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out float f)) return f;
            return def;
        }

        internal static int ReadInt(Dictionary<string, string> kv, string key, int def)
        {
            if (kv.TryGetValue(key, out string v) && int.TryParse(v, out int i)) return i;
            return def;
        }

        internal static bool ReadBool(Dictionary<string, string> kv, string key, bool def)
        {
            if (kv.TryGetValue(key, out string v) && v.Length > 0)
            {
                v = v.Trim().ToLowerInvariant();
                if (v == "1" || v == "true" || v == "on" || v == "yes") return true;
                if (v == "0" || v == "false" || v == "off" || v == "no") return false;
            }
            return def;
        }

        /// <summary>
        /// 热键"单独按才生效"（用户 2026-12-11）：没配修饰键的键，按住其它 Ctrl/Alt/Shift 时不触发
        /// （例如 F11 不再被 Ctrl+F11 连带触发）。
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
