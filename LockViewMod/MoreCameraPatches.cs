using HarmonyLib;
using SeaPower;

namespace MoreCameraMod
{
    /// <summary>
    /// 统一补丁：CameraManager.OnLateUpdate Postfix 内部按固定顺序调度三个功能
    /// （避免多个独立 patch 类挂同一方法时被漏掉——之前只有锁定视角生效的根因）。
    /// 顺序：第一人称（基础=宿主朝向）→ 锁定视角（视线锁 A）→ 鼠标旋转（头部）。
    /// 各功能内部按状态（Active）自行决定是否生效。
    /// </summary>
    [HarmonyPatch(typeof(CameraManager), "OnLateUpdate")]
    internal static class MoreCameraPatches
    {
        [HarmonyPostfix]
        static void Postfix(CameraManager __instance)
        {
            FirstPersonCore.Apply(__instance);     // 基础：宿主朝向
            MoreCameraCore.ApplyOverride(__instance); // 视线锁 A + 自动 FOV
            MouseLookCore.Apply(__instance);        // 头部旋转
            MouseJoystickCore.Apply(__instance);    // 鼠标摇杆（线性）
            MeshOriginCore.Apply(__instance);       // 动态 mesh 原点（飞机显示在原点）
            FirstPersonCore.ApplyOpticalStabilizer(__instance); // 光学镜头惯性定轴（FP+光学时，覆盖最终旋转；此时头部增量已结算）
            FirstPersonCore.SyncCockpitCam(__instance);  // 末尾同步座舱镜头（跟随主相机最终旋转，贴脸局部）
            FirstPersonCore.SyncOverviewCam(__instance); // 同步中景飞机镜头（与主视角一致，仅 near/far 不同）
            MoreCameraCore.HandleOpticalFov(__instance); // 光学镜头 FOV 记录/还原（打开前记录、关闭还原）
            MoreCameraCore.FovSmoothStep(__instance);    // 滚轮/自动 FOV 平滑步进（最后，写最终 FOV）
        }
    }

    /// <summary>
    /// 3PAC FOV 兼容守卫：由 MoreCameraMod 启动时检测到 _3PAC.PilotCamera 后，用 harmony.Patch
    /// 动态挂到其 UpdateCamera(Camera) 之后。3PAC 每帧只在 UpdateCamera 里直写 camera.fieldOfView，
    /// 我们紧随其后执行——接管期间（mod 锁定/第一人称已滚轮/自动请求过 FOV）立即把当前主相机 FOV 改回我们的值。
    /// 优点：不 patch 引擎 setter、不依赖全局渲染钩子/优先级/加载顺序，也不动 3PAC 相机位置。
    /// 无 3PAC 时不挂载（ApplyOwnedFov 内部也会因接管为 false 直接返回）。
    /// </summary>
    internal static class MoreCamera3PacFovGuard
    {
        internal static void Postfix()
        {
            MoreCameraCore.ApplyOwnedFov();
        }
    }

    /// <summary>跟随锁定时关闭摄像机抖动（拦截 CameraBase.handleShaking）。</summary>
    [HarmonyPatch(typeof(CameraBase), "handleShaking")]
    internal static class MoreCameraDisableShakePatch
    {
        [HarmonyPrefix]
        static bool Prefix(CameraBase __instance)
        {
            return !MoreCameraState.IsActive;
        }
    }

    /// <summary>
    /// 锁定视角 / 第一人称激活时禁用游戏 FOV 缩放管理（CameraBase.handleFOVZoomOverride 每帧无条件执行
    /// `CameraFOV = Clamp(CameraFOV + _fovZoomSpeed, 5, 120)`，会把 mod 写入的 &lt;5 FOV 拉回 5，
    /// 导致滚轮放大到 ~5 度就放不大）。mod 模式下 FOV 由 mod 滚轮/自动 FOV 全权控制。
    /// </summary>
    [HarmonyPatch(typeof(CameraBase), "handleFOVZoomOverride")]
    internal static class MoreCameraDisableFovZoomPatch
    {
        [HarmonyPrefix]
        static bool Prefix()
        {
            return !MoreCameraState.IsActive && !FirstPersonState.Active && !ThirdPersonState.Active;
        }
    }
}
