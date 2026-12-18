using System;
using System.IO;
using System.Reflection;
using BepInEx.Logging;

namespace DirectFlightMod
{
    /// <summary>
    /// Debug 日志：mod 目录放 debug.ini（含 Enabled=1）开启。关键事件进 BepInEx 日志 + debug 文件。
    /// </summary>
    internal static class DirectFlightDebug
    {
        public static bool Enabled { get; private set; }

        private static string _file;
        private static readonly object Sync = new object();
        private static readonly ManualLogSource Log = Logger.CreateLogSource("DirectFlight");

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
                    _file = Path.Combine(dir ?? "", "DirectFlight_debug.log");
                    File.WriteAllText(_file, "=== DirectFlight debug " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ===\n");
                    Log.LogInfo("DirectFlight debug ON -> " + _file);
                }
            }
            catch (Exception e)
            {
                Log.LogWarning("DirectFlightDebug.Init threw: " + e);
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
