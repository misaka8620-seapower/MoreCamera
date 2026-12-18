using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace DirectFlightMod
{
    internal sealed class KeyRow
    {
        public string IniKey;
        public string Label;      // 回退中文名
        public Func<KeyCode> Get;
        public Action<KeyCode> Set;
    }

    /// <summary>
    /// 面板《键位表》（2026-12-05 用户）：可编辑键位并写回 mod 目录 directflight.cfg。
    /// 读取仍由 DirectFlightConfig.Load 统一完成（cfg 里后出现的键覆盖前面的）。
    /// </summary>
    internal static class DirectFlightKeybinds
    {
        internal static readonly List<KeyRow> Rows = new List<KeyRow>();

        static DirectFlightKeybinds()
        {
            Add("TogglePanel", "打开面板", "TogglePanel");
            Add("EnterExitPilot", "进/退驾驶", "EnterExitPilot");
            Add("MouseFlightToggle", "鼠标飞控", "MouseFlightToggle");
            Add("PitchUp", "抬头", "PitchUp");
            Add("PitchDown", "低头", "PitchDown");
            Add("RollLeft", "左滚", "RollLeft");
            Add("RollRight", "右滚", "RollRight");
            Add("YawLeft", "左偏航", "YawLeft");
            Add("YawRight", "右偏航", "YawRight");
            Add("ThrottleUp", "油门 +", "ThrottleUp");
            Add("ThrottleDown", "油门 -", "ThrottleDown");
            Add("ThrottleUpAlt", "油门 + 备用", "ThrottleUpAlt");
            Add("ThrottleDownAlt", "油门 - 备用", "ThrottleDownAlt");
            Add("LookFreezeKey", "视角冻结", "LookFreezeKey");
            Add("RadarLockModeKey", "锁定方式", "RadarLockModeKey");
            Add("RadarLockKey", "执行锁定", "RadarLockKey");
            Add("HudCycleKey", "HUD 循环", "HudCycleKey");
            Add("FireKey", "开火", "FireKey");
            Add("WeaponCycleKey", "切换武器", "WeaponCycleKey");
            Add("IrLockKey", "IR 锁定", "IrLockKey");
            Add("CountermeasuresKey", "干扰弹", "CountermeasuresKey");
            Add("CcrpKey", "CCRP", "CcrpKey");
            Add("DatalinkKey", "数据链", "DatalinkKey");
            Add("FlapsKey", "襟翼", "FlapsKey");
            Add("FocusKey", "焦点（直升机）", "FocusKey");
            Add("HeliSelectedFireKey", "直升机选中武器开火", "HeliSelectedFireKey");
            Add("HeliSecondaryFireKey", "副武器（CIWS/Gun）开火（直升机/固定翼）", "HeliSecondaryFireKey");
            Add("LaserToggleKey", "激光照射开关", "LaserToggleKey");
            Add("HeliOpticalKey", "光学视角（直升机）", "HeliOpticalKey");
            Add("HeliOpticalModeKey", "光学模式（白光/热像/夜视）", "HeliOpticalModeKey");
            Add("ThirdPersonNightVisionKey", "第三人称夜视（直升机/飞控）", "ThirdPersonNightVisionKey");
            Add("HeliMissileViewKey", "导弹导引头视角（MITL）", "HeliMissileViewKey");
            Add("CinemaFilterKey", "游戏画面滤镜（第三人称）", "CinemaFilterKey");
            Add("HeliHoverKey", "悬停模式（直升机）", "HeliHoverKey");
            Add("RadarToggleKey", "雷达开关", "RadarToggleKey");
            Add("AoaLimiterOffKey", "攻角限制器", "AoaLimiterOffKey");
            Add("ChaseLookKey", "追尾视角", "ChaseLookKey");
            Add("ChaseRmbZoomKey", "追尾缩放", "ChaseRmbZoomKey");
        }

        private static void Add(string iniKey, string label, string field)
        {
            var fi = typeof(DirectFlightConfig).GetField(field, BindingFlags.Instance | BindingFlags.Public);
            if (fi == null || fi.FieldType != typeof(KeyCode)) return;
            Rows.Add(new KeyRow
            {
                IniKey = iniKey,
                Label = label,
                Get = () => (KeyCode)fi.GetValue(DirectFlightConfig.Loaded),
                Set = v => fi.SetValue(DirectFlightConfig.Loaded, v)
            });
        }

        /// <summary>把键位写回 mod 目录 directflight.cfg（保留其它行，覆盖同名键）。</summary>
        internal static void Save()
        {
            try
            {
                string dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                string path = Path.Combine(dir ?? "", "directflight.cfg");
                var keep = new List<string>();
                if (File.Exists(path))
                {
                    var managed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var r in Rows) managed.Add(r.IniKey);
                    foreach (string raw in File.ReadAllLines(path))
                    {
                        string t = raw.Trim();
                        if (t.Length == 0 || t[0] == ';' || t[0] == '#') { keep.Add(raw); continue; }
                        int eq = t.IndexOf('=');
                        if (eq <= 0) { keep.Add(raw); continue; }
                        string k = t.Substring(0, eq).Trim();
                        if (managed.Contains(k)) continue;   // 旧键行丢掉，下面统一追加
                        keep.Add(raw);
                    }
                }
                if (keep.Count > 0 && keep[keep.Count - 1].Trim().Length > 0) keep.Add("");
                keep.Add("; ==== 键位（面板《键位表》保存） ====");
                foreach (var r in Rows) keep.Add(r.IniKey + "=" + r.Get());
                File.WriteAllLines(path, keep);
                DirectFlightDebug.Info("DirectFlight: 键位已保存 → " + path);
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 保存键位失败: " + e.Message);
            }
        }
    }
}
