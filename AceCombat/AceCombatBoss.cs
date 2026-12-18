using System.Collections.Generic;
using SeaPower;

namespace AceCombatMod
{
    /// <summary>单机（BOSS）设置：0 = 不设置（用全场值）。</summary>
    internal sealed class BossEntry
    {
        public float TurnMul;       // 最大转向率倍数
        public float AccelMul;      // 转向加速度倍数
        public float ThrustMul;     // 发动机推力倍数（0=用全场值）
        public float ThreatMul;     // AI 仇恨值倍数（0=用全场值）
        public float MaxG;          // 结构 G 上限（0=不改）
        public int Hp;              // 扛导弹发数（0=用全场值）
        // 转向爆发：每次爆发后，在 [BoostIntervalMin, BoostIntervalMax] 秒之间**随机**取一个间隔，
        // 到点来一次 BossBoostSec 秒的 ×BossBoostMul 转向。两者都为 0 = 关（只填一个也能用，等价于固定间隔）。
        public float BoostIntervalMin;
        public float BoostIntervalMax;
    }

    /// <summary>
    /// BOSS 单机设置：**纯局内**——面板滑块调好按"应用给这架飞机"，只对当前选中的那一架（实例）生效，
    /// 不落盘、不影响同型其它机；那架飞机没了设置也就没了（2026-09-10 用户口径）。
    /// </summary>
    internal static class AceCombatBoss
    {
        private static readonly Dictionary<ObjectBase, BossEntry> Map = new Dictionary<ObjectBase, BossEntry>();

        public static int Count { get { return Map.Count; } }

        public static BossEntry Get(ObjectBase o)
        {
            if (o == null) return null;
            return Map.TryGetValue(o, out BossEntry e) ? e : null;
        }

        public static void Set(ObjectBase o, BossEntry e)
        {
            if (o == null || e == null) return;
            Map[o] = e;
        }

        public static void Remove(ObjectBase o)
        {
            if (o != null) Map.Remove(o);
        }

        public static void Clear() { Map.Clear(); }

        /// <summary>清掉已毁/消失单位的设置（避免字典越用越大）。</summary>
        public static void PurgeStale()
        {
            List<ObjectBase> dead = null;
            foreach (KeyValuePair<ObjectBase, BossEntry> kv in Map)
            {
                if (kv.Key == null || kv.Key.transform == null || kv.Key.IsDestroyed)
                    (dead ?? (dead = new List<ObjectBase>())).Add(kv.Key);
            }
            if (dead == null) return;
            for (int i = 0; i < dead.Count; i++) Map.Remove(dead[i]);
        }
    }
}
