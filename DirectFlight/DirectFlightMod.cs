using System;
using System.Linq;
using System.Reflection;
using AnchorChain;
using HarmonyLib;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// 直接驾驶（飞控）mod 入口。纯飞控，不做相机（第三人称相机由 MoreCameraMod 侧新增功能承担，
    /// 通过反射读 DirectFlightStatus 契约）。所有步骤 try-catch：任何异常不能阻断插件加载。
    /// </summary>
    [ACPlugin("io.github.yourname.direct-flight", "Direct Flight", "1.0.0")]
    public class DirectFlightMod : IAnchorChainMod
    {
        public static DirectFlightMod Instance { get; private set; }
        private static Harmony _harmony;

        public void TriggerEntryPoint()
        {
            Instance = this;
            // 启动时打印实际加载的程序集路径/时间：防止 Keel 误加载 mod 目录 backups 里的旧 DLL
            try
            {
                string loc = Assembly.GetExecutingAssembly().Location;
                string stamp = "";
                try { stamp = System.IO.File.GetLastWriteTime(loc).ToString("yyyy-MM-dd HH:mm:ss"); } catch { }
                DirectFlightDebug.Info("DirectFlight: 程序集 " + loc + " 时间 " + stamp);
            }
            catch { }
            DirectFlightDebug.Init();

            // UI 抗锯齿（用户 2026-12-06：看不清，以后所有 mod UI 都照做）
            try
            {
                if (QualitySettings.antiAliasing < 4) QualitySettings.antiAliasing = 4;
                DirectFlightDebug.Info("DirectFlight: 抗锯齿 MSAA = " + QualitySettings.antiAliasing);
            }
            catch { }

            try { DirectFlightConfig.Loaded.Load(); }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 配置加载异常: " + e); }

            try { DirectFlightDebug.Info("DirectFlight: debug Enabled=" + DirectFlightDebug.Enabled); } catch { }

            try { DirectFlightUI.EnsureLoaded(); }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: UI 语言预载异常: " + e); }
            // 插件加载时尝试按游戏语言选择一次（失败则开始驾驶时再试）
            try { DirectFlightUI.TryDetectLanguageOnce(); } catch { }

            _harmony = new Harmony("io.github.yourname.direct-flight");
            try
            {
                _harmony.PatchAll(Assembly.GetExecutingAssembly());
                int patched = _harmony.GetPatchedMethods().Count();
                DirectFlightDebug.Info("DirectFlight: PatchAll done, patched methods = " + patched);
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: PatchAll 异常: " + e);
            }

            // 驾驶输入独占 + Esc 吞键退驾驶（方法逐个动态解析，任一缺失不阻断加载）
            try { DrivingInputGuard.ApplyAll(_harmony); }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 驾驶输入独占补丁异常: " + e); }

            // 命中来源标记（弹丸/爆炸 → 分辨机炮与导弹，供皇牌空战本机血条按权重扣血）
            try { DirectFlightHitSourcePatches.ApplyAll(_harmony); }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 命中来源标记补丁异常: " + e); }

            // CIWS 对空拦截（原版走 InterceptAirTarget，不经 notifyOfHit → 单独拦一道）
            try { DirectFlightCiwsInterceptPatch.ApplyAll(_harmony); }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: CIWS 拦截补丁异常: " + e); }

            // 直升机实体机炮/CIWS 打地面移动单位：按系统装甲重算穿深 + 伤害缩放（防 20mm 秒杀坦克）
            try { DirectFlightCiwsGroundDamage.ApplyAll(_harmony); }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 对地装甲伤害补丁异常: " + e); }

            // 玩家火箭近距离撞地：原版初始阶段/1s 内不检测碰撞 → 补地形/水面撞击爆炸（飞控+直升机）
            try { DirectFlightRocketGroundImpactPatch.ApplyAll(_harmony); }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 火箭撞地补丁异常: " + e); }

            // 弹丸爆炸诊断：用户未选（保留文件但不挂载，日志不会出现 [弹丸诊断]）

            // 直升机 setFlightControls 操纵覆盖（手动挂载，签名不匹配不影响其它补丁）
            try { DirectFlightHeliControlsPatch.ApplyPatch(_harmony); }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 直升机补丁异常: " + e); }

            // 直升机 Focus 制导：指令线导弹人工操舵补丁（地面 mod 同款）
            try { DirectFlightFocusMissiles.ApplyPatch(_harmony); }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: Focus 制导补丁异常: " + e); }

            // 光学相机：像相机 mod 一样在 CameraManager.OnLateUpdate 之后写，防止被游戏相机覆盖
            try { DirectFlightOpticalCamera.ApplyPatch(_harmony); }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 光学相机补丁异常: " + e); }

            // 光学白热(WHOT)：照搬 FK-3000，拦截 AmplifyColorBase.OnRenderImage 临时换 LUT
            try { DirectFlightWhiteHot.ApplyPatch(_harmony); }
            catch (Exception e) { DirectFlightDebug.Info("DirectFlight: 白热 LUT 补丁异常: " + e); }

            try
            {
                var go = new GameObject("DirectFlightDriver");
                UnityEngine.Object.DontDestroyOnLoad(go);
                go.AddComponent<DirectFlightDriver>();
                DirectFlightDebug.Info("DirectFlight: Driver GameObject created");
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: Driver create threw: " + e);
            }
        }
    }
}
