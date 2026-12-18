using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

namespace AceCombatMod
{
    /// <summary>
    /// 面板文字多语言（照 DirectFlightUI 模式）：
    /// mod 目录 language_en / language_cn 的 AceCombat_ui.ini（key=value）。
    /// 首次使用一次性缓存两套；中文缺失 key 用英文补全；默认中文（可由 cfg.ChineseUi 改）。
    /// </summary>
    internal static class AceCombatUI
    {
        private const string UiIniName = "AceCombat_ui.ini";
        private const string EnDir = "language_en";
        private const string CnDir = "language_cn";

        private static readonly Dictionary<string, string> EnTexts = new Dictionary<string, string>();
        private static readonly Dictionary<string, string> CnTexts = new Dictionary<string, string>();
        private static bool _loaded;

        public static bool IsCn { get; private set; } = true;

        public static void Init()
        {
            var cfg = AceCombatConfig.Loaded;
            IsCn = cfg == null || cfg.ChineseUi;
        }

        public static void ToggleLanguage()
        {
            IsCn = !IsCn;
            AceCombatConfig.Loaded.ChineseUi = IsCn;
            AceCombatDebug.Info("AceCombat: 面板语言 = " + (IsCn ? "中文" : "English"));
        }

        public static string Get(string key, string fallback)
        {
            EnsureLoaded();
            return GetIn(IsCn ? CnTexts : EnTexts, key, fallback);
        }

        public static string GetOther(string key, string fallback)
        {
            EnsureLoaded();
            return GetIn(IsCn ? EnTexts : CnTexts, key, fallback);
        }

        private static string GetIn(Dictionary<string, string> texts, string key, string fallback)
        {
            return texts.TryGetValue(key, out string v) && v.Length > 0 ? v : fallback;
        }

        public static void EnsureLoaded()
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                string dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? "";
                string enIni = Path.Combine(dir, EnDir, UiIniName);
                if (File.Exists(enIni)) ReadIni(enIni, EnTexts);

                string cnIni = Path.Combine(dir, CnDir, UiIniName);
                if (File.Exists(cnIni)) ReadIni(cnIni, CnTexts);
                foreach (KeyValuePair<string, string> kv in EnTexts)
                {
                    if (!CnTexts.ContainsKey(kv.Key)) CnTexts[kv.Key] = kv.Value;
                }
                AceCombatDebug.Info($"AceCombat: UI 语言已缓存 en={EnTexts.Count} cn={CnTexts.Count}");
            }
            catch (Exception e)
            {
                AceCombatDebug.Info("AceCombat: UI 语言缓存失败: " + e);
            }
        }

        private static void ReadIni(string ini, Dictionary<string, string> target)
        {
            foreach (string rawLine in File.ReadAllLines(ini))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line[0] == ';' || line[0] == '#' || line[0] == '[') continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string k = line.Substring(0, eq).Trim();
                string v = line.Substring(eq + 1).Trim();
                int sem = v.IndexOf(';');
                if (sem >= 0) v = v.Substring(0, sem).Trim();
                if (k.Length > 0) target[k] = v;
            }
        }
    }
}
