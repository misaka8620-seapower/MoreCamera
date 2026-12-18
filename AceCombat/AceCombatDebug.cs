using System;
using System.IO;
using System.Reflection;
using BepInEx.Logging;

namespace AceCombatMod
{
    /// <summary>
    /// Debug 日志：mod 目录放 debug.ini（含 Enabled=1）开启。关键事件进 BepInEx 日志 + debug 文件。
    /// 与 DirectFlight 同套路，便于两个 mod 并排排查。
    /// </summary>
    internal static class AceCombatDebug
    {
        public static bool Enabled { get; private set; }

        private static string _file;
        private static readonly object Sync = new object();
        private static readonly ManualLogSource Log = Logger.CreateLogSource("AceCombat");

        public static void Init()
        {
            try
            {
                string dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                string ini = Path.Combine(dir ?? "", "debug.ini");
                Enabled = File.Exists(ini)
                          && File.ReadAllText(ini).IndexOf("Enabled=1", StringComparison.OrdinalIgnoreCase) >= 0;
                if (Enabled)
                {
                    _file = Path.Combine(dir ?? "", "AceCombat_debug.log");
                    File.WriteAllText(_file, "=== AceCombat debug " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ===\n");
                    Log.LogInfo("AceCombat debug ON -> " + _file);
                }
            }
            catch (Exception e)
            {
                Log.LogWarning("AceCombatDebug.Init threw: " + e);
            }
        }

        /// <summary>只写 debug 文件（启用时），不进 BepInEx 日志。</summary>
        public static void Diag(string msg)
        {
            if (!Enabled) return;
            lock (Sync)
            {
                try { File.AppendAllText(_file, msg + "\n"); }
                catch { /* 忽略写文件失败 */ }
            }
        }

        /// <summary>进 BepInEx 日志 + debug 文件。</summary>
        public static void Info(string msg)
        {
            Log.LogInfo(msg);
            if (Enabled)
            {
                lock (Sync)
                {
                    try { File.AppendAllText(_file, msg + "\n"); }
                    catch { /* 忽略 */ }
                }
            }
        }
    }
}
