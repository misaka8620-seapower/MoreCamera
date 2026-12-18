using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

namespace MoreCameraMod
{
    /// <summary>面板界面语言：英文 / 中文。</summary>
    internal enum UiLanguage
    {
        En,
        Cn
    }

    /// <summary>
    /// 管理面板 UI 文字：多语言支持。
    /// 语言文件为 mod 目录下 language_en / language_cn 的 LockViewMod_ui.ini（[UI] 段 key=value，可自行修改）。
    /// 两种语言文件首次使用时一次性缓存到内存，之后点击切换只换用另一套，不重新读盘（避免即时 IO / 加载问题）。
    /// 默认英文（en）；不再读取游戏 usersettings.ini，删除了“自动跟随用户语言”的功能。
    /// 文件缺失或某 key 缺失时回退：中文用英文补全，仍缺则用代码里的 fallback（英文）。
    /// </summary>
    internal static class MoreCameraUI
    {
        private const string UiIniName = "LockViewMod_ui.ini";
        private const string EnDir = "language_en";
        private const string CnDir = "language_cn";

        private static readonly Dictionary<string, string> EnTexts = new Dictionary<string, string>();
        private static readonly Dictionary<string, string> CnTexts = new Dictionary<string, string>();
        private static bool _loaded;

        /// <summary>当前界面语言，默认英文。</summary>
        public static UiLanguage Current { get; private set; } = UiLanguage.En;

        /// <summary>当前是否为中文。</summary>
        public static bool IsCn => Current == UiLanguage.Cn;

        /// <summary>点击切换语言：中↔英直接换用另一套已缓存文字，不重读文件。</summary>
        public static void ToggleLanguage()
        {
            Current = IsCn ? UiLanguage.En : UiLanguage.Cn;
            MoreCameraDebug.Info("MoreCamera: 面板语言切换 = " + (IsCn ? CnDir : EnDir));
        }

        /// <summary>取当前语言 UI 文字；缺失用 fallback（英文默认）。</summary>
        public static string Get(string key, string fallback)
        {
            EnsureLoaded();
            return GetIn(IsCn ? CnTexts : EnTexts, key, fallback);
        }

        /// <summary>
        /// 取“另一语言”的文字（语言切换按钮/注释专用）：当前英文时给中文、当前中文时给英文，
        /// 使切换控件始终显示要切到的那个语言。
        /// </summary>
        public static string GetOther(string key, string fallback)
        {
            EnsureLoaded();
            return GetIn(IsCn ? EnTexts : CnTexts, key, fallback);
        }

        private static string GetIn(Dictionary<string, string> texts, string key, string fallback)
        {
            return texts.TryGetValue(key, out string v) && v.Length > 0 ? v : fallback;
        }

        /// <summary>首次取文字时一次性缓存中英两套（含只改一次的懒加载）。</summary>
        public static void EnsureLoaded()
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                string dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? "";

                // 1. 英文文件 → EnTexts
                string enIni = Path.Combine(dir, EnDir, UiIniName);
                if (File.Exists(enIni)) ReadIni(enIni, EnTexts);

                // 2. 中文文件 → CnTexts，缺失 key 用英文补全（不覆盖已有值）
                string cnIni = Path.Combine(dir, CnDir, UiIniName);
                if (File.Exists(cnIni)) ReadIni(cnIni, CnTexts);
                foreach (KeyValuePair<string, string> kv in EnTexts)
                {
                    if (!CnTexts.ContainsKey(kv.Key)) CnTexts[kv.Key] = kv.Value;
                }

                MoreCameraDebug.Info($"MoreCamera: UI 语言已缓存 en={EnTexts.Count} cn={CnTexts.Count}（默认英文，面板可切换）");
            }
            catch (Exception e)
            {
                MoreCameraDebug.Info("MoreCamera: UI 语言缓存失败: " + e);
            }
        }

        /// <summary>解析 LockViewMod_ui.ini 的 [UI] 段内容（'；'/'#' 注释、'key=value' 行、行尾 ';' 注释）。</summary>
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
