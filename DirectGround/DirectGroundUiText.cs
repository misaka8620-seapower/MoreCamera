using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using SeaPower;

namespace DirectGroundMod
{
    internal enum UiLanguage { En, Cn }

    /// <summary>
    /// 游戏内文案：language_cn / language_en 下 directground_ui.ini。
    /// 缺失 key 时用英文补全，仍缺失用调用处 fallback。
    /// 语言选择：插件加载时尝试按游戏语言选择一次；失败则开始驾驶时再试一次；
    /// 仍失败或游戏语言不是中文 → 默认英文；面板手动切换后本次运行不再自动选择。
    /// </summary>
    internal static class DirectGroundUiText
    {
        private const string UiIniName = "directground_ui.ini";
        private const string EnDir = "language_en";
        private const string CnDir = "language_cn";

        private static readonly Dictionary<string, string> En = new Dictionary<string, string>();
        private static readonly Dictionary<string, string> Cn = new Dictionary<string, string>();
        private static bool _loaded;
        private static bool _userOverride;
        private static bool _langDetected;

        internal static UiLanguage Current { get; private set; } = UiLanguage.En;
        internal static bool IsCn => Current == UiLanguage.Cn;

        internal static void ToggleLanguage()
        {
            _userOverride = true;
            Current = IsCn ? UiLanguage.En : UiLanguage.Cn;
        }

        /// <summary>尝试读取游戏语言一次：cn/zh/chinese → 中文，其它语言 → 英文。</summary>
        internal static void TryDetectLanguageOnce()
        {
            if (_langDetected || _userOverride) return;
            try
            {
                if (!LanguageResourceHandler.InstanceExists()) return;
                string lang = LanguageResourceHandler.Instance.Language;
                if (string.IsNullOrEmpty(lang)) return;
                _langDetected = true;
                bool cn = lang.StartsWith("cn", StringComparison.OrdinalIgnoreCase)
                       || lang.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
                       || lang.IndexOf("chinese", StringComparison.OrdinalIgnoreCase) >= 0;
                Current = cn ? UiLanguage.Cn : UiLanguage.En;
                DirectGroundDebug.Info("UI 语言按游戏语言选择 = " + (cn ? "cn" : "en")
                    + "（游戏语言 " + lang + "）");
            }
            catch { }
        }

        internal static string T(string key, string fallback)
        {
            EnsureLoaded();
            Dictionary<string, string> d = IsCn ? Cn : En;
            string v;
            return d.TryGetValue(key, out v) && !string.IsNullOrEmpty(v) ? v : fallback;
        }

        internal static string T(string key)
        {
            return T(key, key);
        }

        internal static void EnsureLoaded()
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                string enPath = DirectGroundPaths.FileIn(Path.Combine(EnDir, UiIniName));
                string cnPath = DirectGroundPaths.FileIn(Path.Combine(CnDir, UiIniName));
                if (File.Exists(enPath)) ReadIni(enPath, En);
                if (File.Exists(cnPath)) ReadIni(cnPath, Cn);
                foreach (var kv in En)
                    if (!Cn.ContainsKey(kv.Key)) Cn[kv.Key] = kv.Value;
                DirectGroundDebug.Info($"UI 文案已缓存 en={En.Count} cn={Cn.Count}");
            }
            catch (Exception e)
            {
                DirectGroundDebug.Warn("UI 文案读取失败: " + e.Message);
            }
        }

        private static void ReadIni(string path, Dictionary<string, string> target)
        {
            foreach (string raw in File.ReadAllLines(path))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == ';' || line[0] == '#') continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string k = line.Substring(0, eq).Trim();
                string v = line.Substring(eq + 1).Trim();
                int semi = v.IndexOf(';');
                if (semi >= 0) v = v.Substring(0, semi).Trim();
                if (k.Length > 0) target[k] = v;
            }
        }
    }
}
