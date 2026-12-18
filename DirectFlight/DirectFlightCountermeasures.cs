using System;
using System.Collections.Generic;
using System.Reflection;
using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// 原版干扰弹（chaff）桥接（2026-12-05 用户：接口改过，需要重新接入）。
    /// 原版入口是 <c>ObjectBase.LaunchChaff(bool message)</c>；测试版曾改成
    /// <c>LaunchChaff(bool, DecoyBand)</c>，所以按运行时实际签名反射解析，
    /// 避免 JIT 期 MissingMethodException 把整个 Update 卡死。
    /// 另提供“刚释放的箔条”查找，供 39 机动让来袭弹改追箔条。
    /// </summary>
    internal static class DirectFlightCountermeasures
    {
        private static MethodInfo _launch;
        private static object[] _args;
        private static bool _resolved;

        /// <summary>调用原版 LaunchChaff（发射所有就绪的机载干扰弹系统）。</summary>
        internal static bool Launch(ObjectBase host, out string err)
        {
            err = null;
            if (host == null) { err = "本机为空"; return false; }
            try
            {
                if (!_resolved) { _resolved = true; Resolve(); }
                if (_launch == null) { err = "未找到 LaunchChaff"; return false; }
                _launch.Invoke(host, _args);
                return true;
            }
            catch (Exception e)
            {
                Exception inner = (e as TargetInvocationException)?.InnerException ?? e;
                err = inner.Message;
                return false;
            }
        }

        private static void Resolve()
        {
            Type t = typeof(ObjectBase);
            const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;

            // 常规：LaunchChaff(bool message = false)
            MethodInfo m = t.GetMethod("LaunchChaff", flags, null, new[] { typeof(bool) }, null);
            if (m != null) { _launch = m; _args = new object[] { true }; return; }

            // 无参重载（若某个版本去掉可选参数）
            m = t.GetMethod("LaunchChaff", flags, null, Type.EmptyTypes, null);
            if (m != null) { _launch = m; _args = null; return; }

            // 测试版：LaunchChaff(bool message, DecoyBand band)
            Type band = t.Assembly.GetType("SeaPower.DecoyBand");
            if (band == null) return;
            m = t.GetMethod("LaunchChaff", flags, null, new[] { typeof(bool), band }, null);
            if (m == null) return;
            object all = null;
            try
            {
                string[] names = { "All", "Both", "Every", "Any", "AllBands", "ChaffAndFlare" };
                foreach (string n in names)
                {
                    if (Enum.IsDefined(band, n)) { all = Enum.Parse(band, n); break; }
                }
                if (all == null)
                {
                    Array vals = Enum.GetValues(band);
                    if (vals.Length > 0) all = vals.GetValue(vals.Length - 1);
                }
            }
            catch { }
            if (all != null) { _launch = m; _args = new object[] { true, all }; }
        }

        /// <summary>本机在 since（GameTime.missionElapsedTime）之后释放的箔条云；into 会被清空并复用。</summary>
        internal static List<ChaffCloud> FreshChaff(ObjectBase host, double since, List<ChaffCloud> into)
        {
            if (into == null) into = new List<ChaffCloud>();
            into.Clear();
            if (host == null) return into;
            try
            {
                var om = Singleton<ObjectsManager>.Instance;
                if (om == null) return into;
                // 注意：原版 AddObjectToItsTaskforce 会把 ObjectType.Chaff 排除在
                // _listOfAllWeapons 之外（Chaff/Noisemaker 不进武器表），所以必须扫
                // _listOfAllObjects，否则永远找不到刚释放的箔条（2026-12-14 修复）。
                var all = om._listOfAllObjects;
                if (all != null)
                {
                    for (int i = 0; i < all.Count; i++)
                    {
                        ChaffCloud c = all[i] as ChaffCloud;
                        if (c == null || c.IsDestroyed || c.gameObject == null || !c.isLaunched()) continue;
                        if (!ReferenceEquals(c._launchPlatform, host)) continue;
                        if (c._launchTime + 0.1 < since) continue;
                        into.Add(c);
                    }
                }
                else
                {
                    // 旧版本兜底：万一没有 _listOfAllObjects 再从武器表碰运气
                    var weapons = om._listOfAllWeapons;
                    if (weapons == null) return into;
                    for (int i = 0; i < weapons.Count; i++)
                    {
                        ChaffCloud c = weapons[i] as ChaffCloud;
                        if (c == null || c.IsDestroyed || c.gameObject == null || !c.isLaunched()) continue;
                        if (!ReferenceEquals(c._launchPlatform, host)) continue;
                        if (c._launchTime + 0.1 < since) continue;
                        into.Add(c);
                    }
                }
            }
            catch { }
            return into;
        }
    }
}
