using System;
using System.Linq;
using System.Reflection;
using AnchorChain;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace MoreCameraMod
{
    /// <summary>
    /// 锁定视角 mod 入口。所有步骤 try-catch：任何异常都不能阻断插件加载
    /// （否则 AnchorChain 会中止加载全部插件，导致游戏打不开）。
    /// </summary>
    [ACPlugin("io.github.yourname.more-camera", "Lock View", "1.0.0")]
    public class MoreCameraMod : IAnchorChainMod
    {
        public static MoreCameraMod Instance { get; private set; }
        private static Harmony _harmony;
        private static bool _pacFovHooked;       // 3PAC FOV 兼容（postfix）是否已挂钩
        private static bool _pacOpticalHooked;   // 3PAC 相机光学暂停（prefix）是否已挂钩
        private static bool _pacLookLockHooked;  // 3PAC 视觉锁（TargetLock.RescanCandidates postfix）是否已挂钩

        /// <summary>
        /// 反射 3PAC 类型，仅当 3PAC 程序集已由 AnchorChain 加载时才查找。
        /// 不直接 AccessTools.TypeByName：那会在类型不存在时（用户没装 3PAC）打一条
        /// "Could not find type named ..." 的 HarmonyX Warning，启动/反复探测时刷屏。这里按已加载程序集静默返回 null。
        /// </summary>
        internal static Type PacType(string fullName)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                if (asm.GetName().Name == "3PAC")
                    return asm.GetType(fullName, false);
            return null;
        }

        public void TriggerEntryPoint()
        {
            Instance = this;
            MoreCameraDebug.Init();

            try { MoreCameraConfig.Loaded.Load(); }
            catch (Exception e) { MoreCameraDebug.Info("MoreCamera: 配置加载异常: " + e); }

            try { MoreCameraDebug.Info("MoreCamera: debug Enabled=" + MoreCameraDebug.Enabled); } catch { }

            // 面板语言：默认英文，游戏内面板底部按钮切换中/英（不再读游戏用户语言设置）。
            // 启动即一次性缓存中英两套语言文件，之后点击切换不读盘。
            try { MoreCameraUI.EnsureLoaded(); }
            catch (Exception e) { MoreCameraDebug.Info("MoreCamera: UI 语言预载异常: " + e); }

            _harmony = new Harmony("io.github.yourname.more-camera");
            try
            {
                // 显式指定程序集：AnchorChain 反射调用入口时 PatchAll() 无参会拿到错误程序集
                _harmony.PatchAll(Assembly.GetExecutingAssembly());
                int patched = _harmony.GetPatchedMethods().Count();
                MoreCameraDebug.Info("MoreCamera: PatchAll done, patched methods = " + patched);
                foreach (var m in _harmony.GetPatchedMethods())
                    MoreCameraDebug.Info("MoreCamera: patched " + m.Name);
            }
            catch (Exception e)
            {
                MoreCameraDebug.Info("MoreCamera: PatchAll 异常: " + e);
            }

            // 按键覆盖（2026-10-02 用户要求）：本 mod 绑定的键让原版同名热键失效（F6/F7/小键盘 Enter/鼠标侧键 3…），
            // 与 DirectFlight 的驾驶隔离并存。动态挂法（=DirectFlight），签名不符时只跳过、不阻断加载。
            try { ModKeyGuard.ApplyAll(_harmony); }
            catch (Exception e) { MoreCameraDebug.Info("MoreCamera: 按键覆盖挂载异常: " + e); }

            // 3PAC 兼容挂钩（FOV postfix / 光学暂停 prefix / 锁定目标同步）不再在启动时做：
            // AnchorChain 插件加载顺序不定，启动时 3PAC 可能还没加载，逐个探测还会对没装 3PAC 的用户刷
            // "Could not find type" 警告。改为惰性——进关卡（首次有选中单位）或首次开启第一人称时
            // 调 EnsurePacCompat()：那时 3PAC 必然已加载完毕，装了才挂钩，没装则全程静默。

            try
            {
                var go = new GameObject("MoreCameraDriver");
                UnityEngine.Object.DontDestroyOnLoad(go);
                go.AddComponent<MoreCameraDriver>();
                MoreCameraDebug.Info("MoreCamera: Driver GameObject created");
            }
            catch (Exception e)
            {
                MoreCameraDebug.Info("MoreCamera: Driver create threw: " + e);
            }
        }

        /// <summary>
        /// 惰性 3PAC 兼容挂钩（幂等）：进关卡首次有选中单位、或首次开启第一人称时调用。
        /// 此刻 AnchorChain 已把含 3PAC 在内的全部插件 DLL 加载完——装了 3PAC 就一次挂上全部三项
        /// （PilotCamera FOV postfix、PilotCamera 光学暂停 prefix、TargetLock 锁定目标同步）；
        /// 没装 3PAC 则各 TryHook / 解析经 PacType 静默跳过，不打 Warning、不空转。
        /// 重复调用无害：已挂钩 / 已解析的项各自幂等返回。
        /// </summary>
        public void EnsurePacCompat()
        {
            TryHookPacFov();
            TryHookPacOpticalGuard();
            MoreCameraCore.ResolvePacTargetLockIfNeeded();
            TryHookPacLookLock(); // 3PAC 视觉锁：判定通过才启用（见 PacVisualLock）
        }

        /// <summary>
        /// 挂钩 3PAC PilotCamera.UpdateCamera(Camera) 的紧随 postfix。
        /// 调用时机已由启动改到进关卡 / 首次第一人称（EnsurePacCompat），此时 3PAC 必然已加载；
        /// 若类型仍解析不到（没装 3PAC 或版本不匹配），PacType 静默返回 null，不再重试刷屏。
        /// </summary>
        public void TryHookPacFov()
        {
            if (_pacFovHooked) return;
            try
            {
                var type = PacType("_3PAC.PilotCamera");
                if (type == null) return; // 3PAC 未装 / 未加载 → 静默跳过
                var method = AccessTools.Method(type, "UpdateCamera", new[] { typeof(Camera) });
                if (method == null)
                {
                    MoreCameraDebug.Info("MoreCamera: 3PAC PilotCamera.UpdateCamera 未找到，跳过 FOV 兼容");
                    _pacFovHooked = true; // 不要再试（3PAC 版本不匹配）
                    return;
                }
                _harmony.Patch(method, postfix: new HarmonyMethod(typeof(MoreCamera3PacFovGuard), nameof(MoreCamera3PacFovGuard.Postfix)));
                _pacFovHooked = true;
                MoreCameraDebug.Info("MoreCamera: 已挂钩 3PAC PilotCamera.UpdateCamera（接管期间 FOV 由本 mod 覆盖）");
            }
            catch (Exception e)
            {
                MoreCameraDebug.Info("MoreCamera: 挂钩 3PAC 失败: " + e);
            }
        }

        /// <summary>
        /// 挂钩 3PAC PilotCamera.UpdateCamera(Camera) 的 prefix：光学视角激活期间让 3PAC 停写相机。
        /// 与 TryHookPacFov 共用同一时机（EnsurePacCompat）与方法解析（版本不匹配时同样只试一次）。
        /// </summary>
        public void TryHookPacOpticalGuard()
        {
            if (_pacOpticalHooked) return;
            try
            {
                var type = PacType("_3PAC.PilotCamera");
                if (type == null) return; // 3PAC 未装 / 未加载 → 静默跳过
                var method = AccessTools.Method(type, "UpdateCamera", new[] { typeof(Camera) });
                if (method == null)
                {
                    MoreCameraDebug.Info("MoreCamera: 3PAC PilotCamera.UpdateCamera 未找到，跳过光学暂停");
                    _pacOpticalHooked = true; // 不要再试（3PAC 版本不匹配）
                    return;
                }
                _harmony.Patch(method, prefix: new HarmonyMethod(typeof(PacCameraSuppressForOptical), nameof(PacCameraSuppressForOptical.Prefix)));
                _pacOpticalHooked = true;
                MoreCameraDebug.Info("MoreCamera: 已挂钩 3PAC PilotCamera.UpdateCamera（光学视角激活时暂停其相机接管）");
            }
            catch (Exception e)
            {
                MoreCameraDebug.Info("MoreCamera: 挂钩 3PAC 光学暂停失败: " + e);
            }
        }

        /// <summary>
        /// 3PAC 视觉锁挂钩（进关卡/首次第一人称时 EnsurePacCompat 调用，与其它 3PAC 兼容项同批）：
        /// ① 只有 3PAC 判定通过（PacVisualLock.EnsureResolved）才允许启用——没装 3PAC / 版本不匹配 → 全程禁用、静默；
        /// ② 判定通过后把 postfix 挂到 _3PAC.TargetLock.RescanCandidates(ObjectBase)：视觉锁粘住期间，3PAC 每 0.5s
        ///    雷达重扫把非雷达目标清掉前由我们同方法内写回 → 无空帧、无开火顿挫。幂等，重复调用无害。
        /// </summary>
        public void TryHookPacLookLock()
        {
            if (_pacLookLockHooked) return;
            _pacLookLockHooked = true; // 只尝试一次（结果在 PacVisualLock.EnsureResolved 里一次性定）
            try
            {
                if (!PacVisualLock.EnsureResolved()) return; // 3PAC 判定未通过 / cfg 关 → 不挂钩
                var tl = PacType("_3PAC.TargetLock");
                if (tl == null) return;
                var method = AccessTools.Method(tl, "RescanCandidates", new[] { typeof(ObjectBase) });
                if (method == null)
                {
                    MoreCameraDebug.Info("MoreCamera: 3PAC TargetLock.RescanCandidates 未找到（3PAC 版本不匹配），视觉锁写回已跳过");
                    return;
                }
                _harmony.Patch(method, postfix: new HarmonyMethod(typeof(PacVisualLock), nameof(PacVisualLock.RescanPostfix)));
                MoreCameraDebug.Info("MoreCamera: 已挂钩 3PAC TargetLock.RescanCandidates（3PAC 视觉锁可保持非雷达目标）");
            }
            catch (Exception e)
            {
                MoreCameraDebug.Info("MoreCamera: 挂钩 3PAC 视觉锁失败: " + e);
            }
        }
    }
}
