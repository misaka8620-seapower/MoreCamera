using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// RWR/导弹提示音（2026-12-04 用户）：
    /// 配置文件 <mod目录>/audio/rwr_audio.ini，五个音频项为空则跳过：
    ///   Scan        RWR 被搜索：检测一次播放一次，播放期间的新检测忽略
    ///   Lock        雷达锁定/照射告警：循环（丢告警即停）
    ///   Missile     导弹来袭告警：循环；优先级高于 Lock（导弹告警时不放 Lock）
    ///   Maws        MAWS 逼近告警：循环
    ///   MissileLock 我方导弹导引头保持锁定：循环
    ///
    /// 音频路径支持：游戏内置资源名；或以 mod 目录为根的相对路径（如 audio/rwr/xxx.wav）。
    /// 先按文件自己解析（PCM8/16/24/32、IEEE float32），再走原版 getAudioClipResource。
    /// </summary>
    internal static class DirectFlightAudio
    {
        private const string ConfigRel = "audio/rwr_audio.ini";
        private static bool _cfgLoaded;

        /// <summary>一个 RWR 音频配置段：[RWR] 默认、[国籍_RWR] 按国籍、[RWR_传感器名] 按 RWR 型号。</summary>
        private sealed class RwrSet
        {
            public string Scan, Lock, Missile, Maws, MissileLock;
            public string UseRWRUnit;   // 集团命名：逗号分隔的机体 ini 名片段（如 wp_mig-29,plaaf_j-11）
            public float Volume = 0.8f;
            public bool VolumeSet;
            public int Generation;      // RWR 显示代数：0=未设置，1=8向扇形，2=小扇区，3=当前
            public AudioClip ScanClip, LockClip, MissileClip, MawsClip, MissileLockClip;
            public bool ClipsLoaded;
        }

        private static readonly Dictionary<string, RwrSet> _sets =
            new Dictionary<string, RwrSet>(StringComparer.OrdinalIgnoreCase);
        private static RwrSet _fallback;
        private static RwrSet _active;
        private static SeaPower.ObjectBase _activeHost;

        private static float _volume = 0.8f;

        private static AudioClip _scanClip, _lockClip, _missileClip, _mawsClip, _missileLockClip;
        private static GameObject _go;
        private static AudioSource _scanSrc, _lockSrc, _missileSrc, _mawsSrc, _missileLockSrc;
        private static bool _warnedMissing;

        // ================= 对外 =================

        /// <summary>
        /// 每帧（驾驶中）：
        ///   Scan        检测到一次就播一次；播放期间的新检测忽略（播完之前不再触发）。
        ///   Lock        锁定/照射告警：循环。
        ///   Missile     导弹来袭：循环；优先于 Lock（Missile 时 Lock 不放）。
        ///   Maws        MAWS 告警：循环。
        ///   MissileLock 我方导弹导引头保持锁定：循环。
        /// </summary>
        /// <summary>RWR 显示代数（rwr_audio.ini 的 RwrGeneration/Generation，默认 3）。
        /// 1=8向扇形；2=径向线+向外小扇区（无文字）；3=当前（线+名字/导弹M）。</summary>
        internal static int RwrGeneration
        {
            get
            {
                try
                {
                    if (!_cfgLoaded) LoadConfig();
                    RwrSet s = _active ?? _fallback;
                    int g = s != null && s.Generation > 0 ? s.Generation
                          : (_fallback != null ? _fallback.Generation : 0);
                    return g >= 1 && g <= 3 ? g : 3;
                }
                catch { return 3; }
            }
        }

        internal static void Update(ObjectBase host, bool scan, bool lockSig, bool missile, bool maws, bool missileLock)
        {
            EnsureReady(host);
            if (_scanClip == null && _lockClip == null && _missileClip == null && _mawsClip == null && _missileLockClip == null) return;

            // Scan：检测一次播放一次，播放时段内的新信号忽略
            if (_scanClip != null && scan && _scanSrc != null && !_scanSrc.isPlaying)
            {
                _scanSrc.loop = false;
                _scanSrc.clip = _scanClip;
                _scanSrc.volume = _volume;
                _scanSrc.Play();
            }

            // Missile 优先于 Lock
            SetLoop(_missileSrc, _missileClip, missile, _volume);
            SetLoop(_lockSrc, _lockClip, lockSig && !missile, _volume);
            SetLoop(_mawsSrc, _mawsClip, maws, _volume);
            SetLoop(_missileLockSrc, _missileLockClip, missileLock, _volume);
        }

        /// <summary>退出操控/换机时停掉所有音。</summary>
        internal static void StopAll()
        {
            try
            {
                if (_scanSrc != null) { _scanSrc.Stop(); _scanSrc.volume = 0f; }
                if (_lockSrc != null) { _lockSrc.Stop(); _lockSrc.volume = 0f; }
                if (_missileSrc != null) { _missileSrc.Stop(); _missileSrc.volume = 0f; }
                if (_mawsSrc != null) { _mawsSrc.Stop(); _mawsSrc.volume = 0f; }
                if (_missileLockSrc != null) { _missileLockSrc.Stop(); _missileLockSrc.volume = 0f; }
            }
            catch { }
        }

        // ================= 内部 =================

        private static void EnsureReady(ObjectBase host)
        {
            if (!_cfgLoaded) LoadConfig();
            // 换机/首次：按 [RWR_传感器名] → [国籍_RWR] → [RWR] 选配置段
            if (!ReferenceEquals(_activeHost, host) || _active == null)
            {
                _activeHost = host;
                _active = SelectSet(host);
                if (_active != null && !_active.ClipsLoaded)
                {
                    _active.ClipsLoaded = true;
                    _active.ScanClip = LoadClip(_active.Scan);
                    _active.LockClip = LoadClip(_active.Lock);
                    _active.MissileClip = LoadClip(_active.Missile);
                    _active.MawsClip = LoadClip(_active.Maws);
                    _active.MissileLockClip = LoadClip(_active.MissileLock);
                }
                _scanClip = _active != null ? _active.ScanClip : null;
                _lockClip = _active != null ? _active.LockClip : null;
                _missileClip = _active != null ? _active.MissileClip : null;
                _mawsClip = _active != null ? _active.MawsClip : null;
                _missileLockClip = _active != null ? _active.MissileLockClip : null;
                _volume = _active != null ? _active.Volume : 0.8f;
            }
            if (_go == null && (_scanClip != null || _lockClip != null || _missileClip != null ||
                                _mawsClip != null || _missileLockClip != null))
                CreateSources();
        }

        /// <summary>
        /// 选配置段：RWR_集团段（UseRWRUnit 匹配机体 ini 名）优先，
        /// 其次 国籍_RWR，最后默认 [RWR]；缺项按默认段补齐。
        /// </summary>
        private static RwrSet SelectSet(ObjectBase host)
        {
            RwrSet def = _fallback;
            try
            {
                string iniName = "";
                try { iniName = host != null ? host.getObjectIniName() : null; } catch { }
                string sensorName = RwrSensorName(host);

                // 1) [RWR_任意集团名] + UseRWRUnit=...
                // 所有段都比较，取命中的**最长片段**（最具体）：
                // 例 _mig-29k_94/_mig-29k，MiG-29K 9.41 应命中 _mig-29k_94 而不是更泛的 _mig-29k。
                RwrSet best = null;
                string bestKey = null, bestToken = null;
                RwrSet sensorMatch = null;
                string sensorKey = null;
                foreach (var kv in _sets)
                {
                    if (kv.Key == null || kv.Value == null) continue;
                    if (!kv.Key.StartsWith("RWR_", StringComparison.OrdinalIgnoreCase)) continue;
                    RwrSet s = kv.Value;
                    if (!string.IsNullOrEmpty(s.UseRWRUnit) && !string.IsNullOrEmpty(iniName))
                    {
                        // 支持逗号/斜杠/分号/竖线/空白分隔（例：_mig-29k_94/_mig-29k）
                        foreach (string tok in s.UseRWRUnit.Split(
                                     new[] { ',', '/', ';', '|', ' ' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            string t = tok.Trim();
                            if (t.Length == 0) continue;
                            string bare = t.TrimStart('_', '-');
                            bool hit = iniName.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0
                                    || (bare.Length > 0 && iniName.IndexOf(bare, StringComparison.OrdinalIgnoreCase) >= 0);
                            if (!hit) continue;
                            if (best == null || t.Length > bestToken.Length)
                            {
                                best = s; bestKey = kv.Key; bestToken = t;
                            }
                        }
                    }
                    else if (string.IsNullOrEmpty(s.UseRWRUnit) && !string.IsNullOrEmpty(sensorName)
                             && kv.Key.Length > 4
                             && kv.Key.Substring(4).Equals(sensorName, StringComparison.OrdinalIgnoreCase))
                    {
                        // 兼容旧写法：段名后缀 = RWR 传感器 SystemName（仅在没有 UseRWRUnit 命中时兜底）
                        if (sensorMatch == null) { sensorMatch = s; sensorKey = kv.Key; }
                    }
                }
                if (best != null)
                {
                    DirectFlightDebug.Info("DirectFlight: RWR 音频使用 [" + bestKey + "]（UseRWRUnit 最契合 " + bestToken + "）");
                    return Merge(best, def);
                }
                if (sensorMatch != null)
                {
                    DirectFlightDebug.Info("DirectFlight: RWR 音频使用 [" + sensorKey + "]（传感器名命中）");
                    return Merge(sensorMatch, def);
                }

                // 2) [国籍_RWR]
                string nation = host != null && host._obp != null ? host._obp._nation : null;
                if (!string.IsNullOrEmpty(nation))
                {
                    RwrSet s;
                    if (_sets.TryGetValue(nation.Trim() + "_RWR", out s) && s != null)
                    {
                        DirectFlightDebug.Info("DirectFlight: RWR 音频使用 [" + nation.Trim() + "_RWR]");
                        return Merge(s, def);
                    }
                }
            }
            catch { }
            return def ?? new RwrSet();
        }

        private static string RwrSensorName(ObjectBase host)
        {
            try
            {
                if (host == null || host._obp == null || host._obp._esmSystems == null) return null;
                for (int i = 0; i < host._obp._esmSystems.Count; i++)
                {
                    var esm = host._obp._esmSystems[i];
                    if (esm == null || esm._esm == null || esm._esm._ep == null) continue;
                    if (!esm._esm._ep._isRWR) continue;
                    return esm._esm._ep._systemName;
                }
            }
            catch { }
            return null;
        }

        /// <summary>具体段缺项时用默认 [RWR] 补齐。</summary>
        private static RwrSet Merge(RwrSet s, RwrSet def)
        {
            if (s == null) return def;
            if (def == null) return s;
            return new RwrSet
            {
                Scan = !string.IsNullOrEmpty(s.Scan) ? s.Scan : def.Scan,
                Lock = !string.IsNullOrEmpty(s.Lock) ? s.Lock : def.Lock,
                Missile = !string.IsNullOrEmpty(s.Missile) ? s.Missile : def.Missile,
                Maws = !string.IsNullOrEmpty(s.Maws) ? s.Maws : def.Maws,
                MissileLock = !string.IsNullOrEmpty(s.MissileLock) ? s.MissileLock : def.MissileLock,
                Volume = s.VolumeSet ? s.Volume : def.Volume,
                Generation = s.Generation > 0 ? s.Generation : def.Generation
            };
        }

        private static void LoadConfig()
        {
            _cfgLoaded = true;
            try
            {
                string path = Path.Combine(ModDir(), ConfigRel);
                if (!File.Exists(path))
                {
                    DirectFlightDebug.Info("DirectFlight: 未找到音频配置 " + path + "（RWR 提示音关闭）");
                    return;
                }
                _sets.Clear();
                RwrSet cur = null;
                foreach (string raw in File.ReadAllLines(path))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line[0] == ';' || line[0] == '#') continue;
                    if (line[0] == '[')
                    {
                        int end = line.IndexOf(']');
                        string sec = end > 1 ? line.Substring(1, end - 1).Trim() : "";
                        if (string.IsNullOrEmpty(sec)) { cur = null; continue; }
                        if (!_sets.TryGetValue(sec, out cur) || cur == null)
                        {
                            cur = new RwrSet();
                            _sets[sec] = cur;
                        }
                        continue;
                    }
                    if (cur == null) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim();
                    string v = line.Substring(eq + 1).Trim();
                    int sem = v.IndexOf(';');
                    if (sem >= 0) v = v.Substring(0, sem).Trim();
                    switch (k.ToLowerInvariant())
                    {
                        case "scan": cur.Scan = v; break;
                        case "lock": cur.Lock = v; break;
                        case "missile": cur.Missile = v; break;
                        case "maws": cur.Maws = v; break;
                        case "missilelock": cur.MissileLock = v; break;
                        case "userwrunit": cur.UseRWRUnit = v; break;
                        case "rwrgeneration":
                        case "generation":
                            int git;
                            if (int.TryParse(v, out git)) cur.Generation = Mathf.Clamp(git, 1, 3);
                            break;
                        case "volume":
                            float f;
                            if (float.TryParse(v, out f)) { cur.Volume = Mathf.Clamp01(f); cur.VolumeSet = true; }
                            break;
                    }
                }
                if (!_sets.TryGetValue("RWR", out _fallback) || _fallback == null)
                {
                    _fallback = new RwrSet();
                    _sets["RWR"] = _fallback;
                }
                DirectFlightDebug.Info("DirectFlight: RWR 音频配置加载（" + path + "）段数=" + _sets.Count);
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: RWR 音频配置读取异常: " + e.Message);
            }
        }

        private static string ModDir()
        {
            try
            {
                string d = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                if (!string.IsNullOrEmpty(d) && Directory.Exists(d)) return d;
            }
            catch { }
            return Path.Combine(Application.dataPath, "StreamingAssets", "More Camera");
        }

        private static AudioClip LoadClip(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;

            // ① 自己按文件读（本 mod 目录下的 WAV；支持 PCM8/16/24/32 与 IEEE float32）
            foreach (string p in Candidates(path))
            {
                try
                {
                    if (!File.Exists(p)) continue;
                    AudioClip c = Pcm16Wave.Load(p);
                    if (c != null)
                    {
                        DirectFlightDebug.Info("DirectFlight: 已加载自定义音频 " + p);
                        return c;
                    }
                }
                catch (Exception e)
                {
                    DirectFlightDebug.Info("DirectFlight: 音频加载失败 " + p + ": " + e.Message);
                }
            }

            // ② 原版资源接口（内置资源名；装了 CustomAudioLoader 时可找其它 mod 的 WAV）
            try
            {
                var rl = Singleton<ResourceLoader>.Instance;
                if (rl != null)
                {
                    AudioClip c = rl.getAudioClipResource(path);
                    if (c != null) return c;
                }
            }
            catch { }

            if (!_warnedMissing)
            {
                _warnedMissing = true;
                DirectFlightDebug.Info("DirectFlight: 音频未找到（已跳过）: " + path);
            }
            return null;
        }

        private static IEnumerable<string> Candidates(string path)
        {
            yield return path; // 绝对路径原样
            if (Path.IsPathRooted(path)) yield break;
            string root = ModDir();
            yield return Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
            yield return Path.Combine(root, "audio", path.Replace('/', Path.DirectorySeparatorChar));
            yield return Path.Combine(Application.dataPath, "StreamingAssets", "More Camera",
                path.Replace('/', Path.DirectorySeparatorChar));
        }

        private static void CreateSources()
        {
            try
            {
                _go = new GameObject("DirectFlightAudio");
                UnityEngine.Object.DontDestroyOnLoad(_go);
                _scanSrc = MakeOneShot();
                _lockSrc = MakeLoop();
                _missileSrc = MakeLoop();
                _mawsSrc = MakeLoop();
                _missileLockSrc = MakeLoop();
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 创建音频源失败: " + e.Message);
            }
        }

        private static AudioSource MakeLoop()
        {
            var src = MakeSource();
            if (src != null) src.loop = true;
            return src;
        }

        private static AudioSource MakeOneShot()
        {
            var src = MakeSource();
            if (src != null) src.loop = false;
            return src;
        }

        private static AudioSource MakeSource()
        {
            try
            {
                var go = new GameObject("src");
                go.transform.SetParent(_go.transform, false);
                var s = go.AddComponent<AudioSource>();
                s.playOnAwake = false;
                s.spatialBlend = 0f;       // 座舱提示音：2D
                s.dopplerLevel = 0f;
                s.volume = 0f;
                s.priority = 64;
                try
                {
                    var mixer = Singleton<EnvironmentAudioManager>.Instance.getMixer();
                    var g = mixer.FindMatchingGroups("Sfx");
                    if (g != null && g.Length > 0) s.outputAudioMixerGroup = g[0];
                }
                catch { }
                return s;
            }
            catch { return null; }
        }

        private static void SetLoop(AudioSource s, AudioClip c, bool active, float vol)
        {
            if (s == null) return;
            if (c == null) { if (s.isPlaying) s.Stop(); s.volume = 0f; return; }
            if (s.clip != c) s.clip = c;
            if (active)
            {
                s.volume = vol;
                if (!s.isPlaying) s.Play();
            }
            else
            {
                s.volume = 0f;
                if (s.isPlaying) s.Stop();
            }
        }

        /// <summary>最小 WAV 解析（RIFF/WAVE、fmt、data）：支持 PCM 8/16/24/32 位与 IEEE float32。</summary>
        private static class Pcm16Wave
        {
            internal static AudioClip Load(string path)
            {
                byte[] a = File.ReadAllBytes(path);
                if (a.Length < 12 || FourCC(a, 0) != "RIFF" || FourCC(a, 8) != "WAVE") return null;
                int format = 0, channels = 0, rate = 0, bits = 0, data = -1, dataLen = 0;
                int off = 12;
                while (off <= a.Length - 8)
                {
                    string id = FourCC(a, off);
                    int len = BitConverter.ToInt32(a, off + 4);
                    int body = off + 8;
                    if (len < 0 || body + len > a.Length) break;
                    if (id == "fmt ")
                    {
                        if (len < 16) return null;
                        format = BitConverter.ToInt16(a, body);
                        channels = BitConverter.ToInt16(a, body + 2);
                        rate = BitConverter.ToInt32(a, body + 4);
                        bits = BitConverter.ToInt16(a, body + 14);
                    }
                    else if (id == "data" && data < 0)
                    {
                        data = body;
                        dataLen = len;
                    }
                    off = body + len + (len & 1);
                }
                if (data < 0 || channels < 1 || rate < 1) return null;
                if (format != 1 && format != 3) return null; // PCM / IEEE float
                int bytes = bits / 8;
                if (bytes < 1 || bytes > 4) return null;
                if (format == 3 && bits != 32) return null;

                int frameBytes = channels * bytes;
                dataLen -= dataLen % frameBytes;
                int samples = dataLen / bytes;
                int frames = samples / channels;
                if (frames < 1) return null;

                float[] buf = new float[samples];
                for (int i = 0; i < samples; i++)
                {
                    int o = data + i * bytes;
                    if (format == 3)
                    {
                        buf[i] = BitConverter.ToSingle(a, o);
                    }
                    else if (bits == 16)
                    {
                        buf[i] = BitConverter.ToInt16(a, o) / 32768f;
                    }
                    else if (bits == 24)
                    {
                        int v = a[o] | (a[o + 1] << 8) | (a[o + 2] << 16);
                        if ((v & 0x800000) != 0) v |= unchecked((int)0xFF000000);
                        buf[i] = v / 8388608f;
                    }
                    else if (bits == 32)
                    {
                        buf[i] = BitConverter.ToInt32(a, o) / 2147483648f;
                    }
                    else // 8-bit PCM
                    {
                        buf[i] = (a[o] - 128) / 128f;
                    }
                }
                AudioClip clip = AudioClip.Create(Path.GetFileNameWithoutExtension(path), frames, channels, rate, false);
                if (clip == null || !clip.SetData(buf, 0)) return null;
                return clip;
            }

            private static string FourCC(byte[] a, int off)
            {
                return new string(new[] { (char)a[off], (char)a[off + 1], (char)a[off + 2], (char)a[off + 3] });
            }
        }
    }
}
