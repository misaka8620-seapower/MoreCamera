using SeaPower;
using UnityEngine;

namespace MoreCameraMod
{
    /// <summary>
    /// 只读状态契约（供 DirectFlight 等外部 mod 反射读取，勿重命名）：
    /// 让驾驶 HUD 知道当前相机是否第一人称，从而分开布局（第一人称 HUD 按贴屏平显画）。
    /// 2026-09-07：第三人称已归 DirectFlight（MoreCameraStatus 删除 ThirdPersonActive/OrbitViewActive）。
    /// </summary>
    public static class MoreCameraStatus
    {
        /// <summary>当前是否第一人称视角激活。</summary>
        public static bool FirstPersonActive => FirstPersonState.Active;

        /// <summary>主相机当前 FOV（度，垂直）；读取失败回 60。</summary>
        public static float MainFov
        {
            get
            {
                try
                {
                    var cm = Singleton<CameraManager>.Instance;
                    if (cm != null && cm.getCurrentCamera() != null)
                    {
                        var c = cm.getCurrentCamera().getCamera();
                        if (c != null) return c.fieldOfView;
                    }
                }
                catch { }
                return 60f;
            }
        }
    }
}
