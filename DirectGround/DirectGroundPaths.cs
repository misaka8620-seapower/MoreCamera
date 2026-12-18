using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace DirectGroundMod
{
    /// <summary>
    /// 模块数据目录解析：Keel/AnchorChain 某些情况下从内存加载程序集，
    /// Assembly.Location 为空，导致 cfg / language_* 找不到（界面全变键名）。
    /// 这里按 DLL 目录 → StreamingAssets\More Camera 依次探测。
    /// </summary>
    internal static class DirectGroundPaths
    {
        private static string _baseDir;

        internal static string BaseDir
        {
            get
            {
                if (!string.IsNullOrEmpty(_baseDir)) return _baseDir;
                var cands = new List<string>();
                try
                {
                    string loc = Assembly.GetExecutingAssembly().Location;
                    if (!string.IsNullOrEmpty(loc)) cands.Add(Path.GetDirectoryName(loc));
                }
                catch { }
                try
                {
                    cands.Add(Path.Combine(Application.dataPath, "StreamingAssets", "More Camera"));
                }
                catch { }
                try
                {
                    cands.Add(Directory.GetCurrentDirectory());
                }
                catch { }

                foreach (string d in cands)
                {
                    if (string.IsNullOrEmpty(d)) continue;
                    try
                    {
                        if (File.Exists(Path.Combine(d, "directground.cfg")) ||
                            Directory.Exists(Path.Combine(d, "language_cn")) ||
                            File.Exists(Path.Combine(d, "DirectGroundMod.dll")))
                        {
                            _baseDir = d;
                            return _baseDir;
                        }
                    }
                    catch { }
                }
                _baseDir = cands.Count > 0 && !string.IsNullOrEmpty(cands[0]) ? cands[0] : ".";
                return _baseDir;
            }
        }

        internal static string FileIn(string relative)
        {
            try { return Path.Combine(BaseDir, relative); }
            catch { return relative; }
        }
    }
}
