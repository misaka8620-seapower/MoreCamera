using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using SeaPower;

namespace DirectFlightMod
{
    /// <summary>面板界面语言：英文 / 中文。</summary>
    internal enum UiLanguage
    {
        En,
        Cn
    }

    /// <summary>
    /// 管理面板 UI 文字多语言（照 MoreCameraUI 模式）：
    /// mod 目录 language_en / language_cn 的 DirectFlight_ui.ini（[UI] 段 key=value）。
    /// 首次使用一次性缓存两套，切换不读盘；中文缺失 key 用英文补全。
    /// 语言选择：**插件加载时尝试按游戏语言选择一次**；失败则**开始驾驶时再试一次**；
    /// 仍失败或游戏语言不是中文 → 默认英文；面板手动切换后本次运行不再自动选择。
    /// </summary>
    internal static class DirectFlightUI
    {
        private const string UiIniName = "DirectFlight_ui.ini";
        private const string EnDir = "language_en";
        private const string CnDir = "language_cn";

        private static readonly Dictionary<string, string> EnTexts = new Dictionary<string, string>();
        private static readonly Dictionary<string, string> CnTexts = new Dictionary<string, string>();
        private static bool _loaded;
        private static bool _userOverride;   // 面板手动切过语言：本次运行不再自动选择
        private static bool _langDetected;   // 已成功读取过游戏语言（成功/不支持都算完成）

        public static UiLanguage Current { get; private set; } = UiLanguage.En;

        public static bool IsCn => Current == UiLanguage.Cn;

        /// <summary>“标签：值”之间的分隔符（中文全角"："、英文": "）——面板上看得见的标点也跟随语言。</summary>
        public static string Sep() { return IsCn ? "：" : ": "; }

        public static void ToggleLanguage()
        {
            _userOverride = true;
            Current = IsCn ? UiLanguage.En : UiLanguage.Cn;
            DirectFlightDebug.Info("DirectFlight: 面板语言切换 = " + (IsCn ? CnDir : EnDir));
        }

        /// <summary>尝试读取游戏语言一次：cn/zh/chinese → 中文，其它语言 → 英文。
        /// 插件加载时调一次；若当时游戏语言单例还没建好，开始驾驶时再调一次。</summary>
        public static void TryDetectLanguageOnce()
        {
            if (_langDetected || _userOverride) return;
            try
            {
                if (!LanguageResourceHandler.InstanceExists()) return; // 单例未建好：留给驾驶时再试
                string lang = LanguageResourceHandler.Instance.Language;
                if (string.IsNullOrEmpty(lang)) return;
                _langDetected = true;
                bool cn = lang.StartsWith("cn", StringComparison.OrdinalIgnoreCase)
                       || lang.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
                       || lang.IndexOf("chinese", StringComparison.OrdinalIgnoreCase) >= 0;
                Current = cn ? UiLanguage.Cn : UiLanguage.En;
                DirectFlightDebug.Info("DirectFlight: UI 语言按游戏语言选择 = " + (cn ? "cn" : "en")
                    + "（游戏语言 " + lang + "）");
            }
            catch { }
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

                DirectFlightDebug.Info($"DirectFlight: UI 语言已缓存 en={EnTexts.Count} cn={CnTexts.Count}");
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: UI 语言缓存失败: " + e);
            }
        }

        private static void ReadIni(string ini, Dictionary<string, string> target)
        {
            foreach (string rawLine in File.ReadAllLines(ini))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line[0] == ';' || line[0] == '#') continue;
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
