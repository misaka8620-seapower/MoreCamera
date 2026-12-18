using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using SeaPower;

namespace DirectFlightMod
{
    /// <summary>
    /// 按机型读 ini：`StreamingAssets/More Camera/aircraft/&lt;机型 ini 名&gt;.ini` 的 [MoreCamera] 段
    /// ——与 MoreCamera（LockViewMod）的 FirstPersonReferencePoint 同一份文件、同一段，只是键不同。
    /// 气动模型用它决定**这架飞机有没有推力矢量**、以及**喷口能绕哪些轴偏转**。
    ///
    /// <code>
    /// [MoreCamera]
    /// HaveTVC=True          ; 空/缺省 = False（这架没有推力矢量）
    /// TVCAxis=X,Y,Z         ; 可矢量化的轴（机体坐标）：X=俯仰(绕机右轴) Y=偏航(绕机上轴) Z=滚转(绕机头轴)
    ///                       ; 空/缺省 = X；可只写一部分，如 "X,Y"
    /// </code>
    ///
    /// 每个轴的偏转上限 = cfg.TvcMaxDeg，且**硬上限 20°**（2026-09-10 用户定的）。
    /// ⚠ Z（绕机头轴）与推力方向平行 —— 旋转它**不改变推力方向**（质点模型里表现为无效果），
    ///   真机上那是"差动喷口产生滚转力矩"，本模型不含力矩项，所以只记日志提示、不做动作。
    /// 结果按 ini 名缓存（一次会话每个机型只读一次盘）。
    /// </summary>
    internal static class DirectFlightAircraftIni
    {
        /// <summary>一架飞机的 TVC 说明（从 ini 读来）。</summary>
        internal struct TvcSpec
        {
            public bool HaveTvc;   // 有没有推力矢量
            public bool AxisX;     // 绕机右轴（俯仰偏转）
            public bool AxisY;     // 绕机上轴（偏航偏转）
            public bool AxisZ;     // 绕机头轴（与推力平行，当前模型无效果）
        }

        private static readonly FieldInfo ObjectIniNameField =
            AccessTools.Field(typeof(ObjectBase), "_objectIniName");

        private static readonly Dictionary<string, TvcSpec> Cache = new Dictionary<string, TvcSpec>();

        /// <summary>取该机的 TVC 说明（按 ini 名缓存）。查不到 ini / 没配 HaveTVC → 没有 TVC。</summary>
        public static TvcSpec TvcOf(ObjectBase obj)
        {
            // 默认：没有 TVC；TVCAxis 缺省 = X
            var fallback = new TvcSpec { HaveTvc = false, AxisX = true };
            try
            {
                if (obj == null || ObjectIniNameField == null) return fallback;
                string iniName = ObjectIniNameField.GetValue(obj) as string;
                if (string.IsNullOrEmpty(iniName)) return fallback;
                if (Cache.TryGetValue(iniName, out TvcSpec cached)) return cached;

                TvcSpec spec = ReadTvc(iniName);
                Cache[iniName] = spec;
                DirectFlightDebug.Info($"DirectFlight: 机型 ini {iniName} → HaveTVC={spec.HaveTvc}"
                    + $" TVCAxis={(spec.AxisX ? "X" : "")}{(spec.AxisY ? "Y" : "")}{(spec.AxisZ ? "Z" : "")}");
                return spec;
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 读机型 ini 异常: " + e.Message);
                return fallback;
            }
        }

        private static TvcSpec ReadTvc(string iniName)
        {
            var spec = new TvcSpec { HaveTvc = false, AxisX = true };
            try
            {
                foreach (var dir in FileManager.Instance.Directories)
                {
                    try
                    {
                        string path = Path.Combine(dir.DirectoryInfo.FullName, "aircraft", iniName + ".ini");
                        if (!File.Exists(path)) continue;
                        // 0.9.0：绝对路径 4 参重载被删，改走 (rootPath, name) 重载
                        var ini = Utils.openIniFile(Path.GetDirectoryName(path), Path.GetFileName(path), false, false);
                        if (ini == null) break;
                        if (!ini.doesSectionExist("MoreCamera")) break;

                        if (ini.doesKeyExist("MoreCamera", "HaveTVC"))
                            spec.HaveTvc = ParseBool(ini.readValue("MoreCamera", "HaveTVC", "", false), iniName);

                        if (ini.doesKeyExist("MoreCamera", "TVCAxis"))
                        {
                            string axes = ini.readValue("MoreCamera", "TVCAxis", "", false);
                            if (!ParseAxes(axes, ref spec))
                                spec.AxisX = true;   // 写了但没解析出轴 → 回到缺省 X
                        }
                        break;   // 找到文件就不再看后面的目录
                    }
                    catch (Exception e)
                    {
                        DirectFlightDebug.Info("DirectFlight: 解析机型 ini 失败: " + e.Message);
                    }
                }
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 遍历 ini 目录异常: " + e.Message);
            }
            return spec;
        }

        /// <summary>宽容解析布尔（用户界面里手写，容忍常见拼写/大小写）。</summary>
        private static bool ParseBool(string raw, string iniName)
        {
            string s = (raw ?? "").Trim().ToLowerInvariant();
            switch (s)
            {
                case "true": case "ture": case "t": case "1":
                case "yes": case "y": case "on": case "enable": case "enabled":
                    return true;
                case "": case "false": case "f": case "0":
                case "no": case "n": case "off": case "disable": case "disabled":
                    return false;
                default:
                    DirectFlightDebug.Info($"DirectFlight: {iniName} 的 HaveTVC=\"{raw}\" 不是布尔值 → 按 False");
                    return false;
            }
        }

        /// <summary>解析 TVCAxis：逗号/空格分隔的 X/Y/Z（大小写不限，也容忍连写 "XYZ"）。解析出至少一个轴返回 true。</summary>
        private static bool ParseAxes(string raw, ref TvcSpec spec)
        {
            if (string.IsNullOrEmpty(raw)) return false;
            bool any = false;
            foreach (string tok in raw.Split(',', ';', '|', ' ', '\t'))
            {
                string s = tok.Trim().ToLowerInvariant();
                if (s.Length == 0) continue;
                bool ok = true;
                foreach (char ch in s)
                    if (ch != 'x' && ch != 'y' && ch != 'z') { ok = false; break; }
                if (!ok) continue;                 // 整个 token 必须只由 X/Y/Z 组成，避免 "axis" 之类误命中
                foreach (char ch in s)
                {
                    if (ch == 'x') spec.AxisX = true;
                    else if (ch == 'y') spec.AxisY = true;
                    else spec.AxisZ = true;
                }
                any = true;
            }
            return any;
        }
    }
}
