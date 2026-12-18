using System;
using System.Linq;
using System.Reflection;
using AnchorChain;
using HarmonyLib;
using UnityEngine;

namespace AceCombatMod
{
    /// <summary>
    /// Ace Combat（皇牌空战扩展）mod 入口。
    ///
    /// 与控制 mod（DirectFlightMod）的关系：**单向只读**——反射读它的"皇牌空战模式"开关与被操纵单位，
    /// 不引用其程序集（没装控制 mod 时本 mod 全部功能静默关闭）。
    /// 控制 mod 一开皇牌空战：本 mod 给全场飞机加 转向率×倍数 / 扛弹次数 / 打完再装填；
    /// 被控制 mod 操纵的那一架跳过（由控制 mod 自己改）。一关：全部还原。
    /// </summary>
    [ACPlugin("io.github.yourname.ace-combat", "Ace Combat", "1.0.0")]
    public class AceCombatMod : IAnchorChainMod
    {
        public static AceCombatMod Instance { get; private set; }
        private static Harmony _harmony;

        public void TriggerEntryPoint()
        {
            Instance = this;
            AceCombatDebug.Init();

            try { AceCombatConfig.Loaded.Load(); }
            catch (Exception e) { AceCombatDebug.Info("AceCombat: 配置加载异常: " + e); }

            try { AceCombatUI.Init(); }
            catch (Exception e) { AceCombatDebug.Info("AceCombat: UI 初始化异常: " + e); }

            try { AceCombatBoss.Clear(); }   // BOSS 单机设置是纯局内的，启动时清空
            catch (Exception e) { AceCombatDebug.Info("AceCombat: BOSS 设置初始化异常: " + e); }

            _harmony = new Harmony("io.github.yourname.ace-combat");
            try
            {
                _harmony.PatchAll(Assembly.GetExecutingAssembly());
                AceCombatDebug.Info("AceCombat: PatchAll done, patched methods = " + _harmony.GetPatchedMethods().Count());
            }
            catch (Exception e)
            {
                AceCombatDebug.Info("AceCombat: PatchAll 异常: " + e);
            }

            // 命中来源标记（弹丸/爆炸）：手动挂，方法缺失只跳过这一条
            try { AceCombatHitSourcePatches.ApplyAll(_harmony); }
            catch (Exception e) { AceCombatDebug.Info("AceCombat: 命中来源补丁异常: " + e); }

            // CIWS 对空拦截（原版走 InterceptAirTarget，不经 notifyOfHit → 单独拦一道）
            try { AceCombatCiwsPatch.ApplyAll(_harmony); }
            catch (Exception e) { AceCombatDebug.Info("AceCombat: CIWS 拦截补丁异常: " + e); }

            // 桥接自检（没装控制 mod 会在这里明确记一条日志）
            try { AceCombatDebug.Info("AceCombat: 控制 mod 桥接 " + (AceCombatBridge.Available ? "可用" : "不可用")); }
            catch { }

            try
            {
                var go = new GameObject("AceCombatDriver");
                UnityEngine.Object.DontDestroyOnLoad(go);
                go.AddComponent<AceCombatDriver>();
                AceCombatDebug.Info("AceCombat: Driver GameObject created");
            }
            catch (Exception e)
            {
                AceCombatDebug.Info("AceCombat: Driver 创建异常: " + e);
            }
        }
    }
}
