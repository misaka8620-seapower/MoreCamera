using System;
using AnchorChain;
using HarmonyLib;
using UnityEngine;

namespace DirectGroundMod
{
    /// <summary>
    /// 地面单位直接操控 mod 入口（与 DirectFlight 同属 More Camera 目录）。
    /// F8 进入/退出；Ctrl+F9 面板；所有文案走 language ini。
    /// </summary>
    [ACPlugin("io.github.yourname.direct-ground", "Direct Ground", "1.0.0")]
    public class DirectGroundMod : IAnchorChainMod
    {
        public static DirectGroundMod Instance { get; private set; }
        private static Harmony _harmony;

        public void TriggerEntryPoint()
        {
            Instance = this;
            DirectGroundDebug.Init();
            try { DirectGroundConfig.Load(); }
            catch (Exception e) { DirectGroundDebug.Warn("配置加载异常: " + e); }
            try { DirectGroundUiText.EnsureLoaded(); }
            catch (Exception e) { DirectGroundDebug.Warn("语言加载异常: " + e); }
            // 插件加载时尝试按游戏语言选择一次（失败则开始驾驶时再试）
            try { DirectGroundUiText.TryDetectLanguageOnce(); } catch { }

            _harmony = new Harmony("io.github.yourname.direct-ground");
            try { DirectGroundMotion.ApplyAll(_harmony); }
            catch (Exception e) { DirectGroundDebug.Warn("驾驶补丁异常: " + e); }
            try { DirectGroundCamera.ApplyPatch(_harmony); }
            catch (Exception e) { DirectGroundDebug.Warn("相机补丁异常: " + e); }
            try { DirectGroundWeapons.ApplyCiwsPatches(_harmony); }
            catch (Exception e) { DirectGroundDebug.Warn("CIWS 补丁异常: " + e); }
            try { DirectGroundWeapons.ApplyProjectilePatches(_harmony); }
            catch (Exception e) { DirectGroundDebug.Warn("弹丸补丁异常: " + e); }
            try { DirectGroundMissiles.ApplyPatches(_harmony); }
            catch (Exception e) { DirectGroundDebug.Warn("导弹补丁异常: " + e); }
            try { DirectGroundLaunchers.ApplyPatches(_harmony); }
            catch (Exception e) { DirectGroundDebug.Warn("发射器装载补丁异常: " + e); }
            try { DirectGroundInputGuard.ApplyAll(_harmony); }
            catch (Exception e) { DirectGroundDebug.Warn("输入补丁异常: " + e); }
            try { DirectGroundThermal.ApplyPatch(_harmony); }
            catch (Exception e) { DirectGroundDebug.Warn("热像 LUT 补丁异常: " + e); }

            try
            {
                var go = new GameObject("DirectGroundDriver");
                UnityEngine.Object.DontDestroyOnLoad(go);
                go.AddComponent<DirectGroundDriver>();
                DirectGroundDebug.Info("DirectGround 已加载");
            }
            catch (Exception e)
            {
                DirectGroundDebug.Error("创建 Driver 失败: " + e);
            }
        }
    }
}
