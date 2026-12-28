using HarmonyLib;
using SeaPower;

namespace MoreCameraMod
{
    /// <summary>
    /// 解开自由相机的高度上限。
    /// 原版 FreeCamera.lateUpdate 末尾：
    ///   num2 = camera.position.y - _maxHeightAboveGround * 0.0148809375
    ///   if (num2 &gt; 0) 把相机高度压回去（默认 MaxHeightAboveGround=26880m ≈ 400 世界单位）。
    /// 每帧在 lateUpdate 前把 _maxHeightAboveGround 改成一个极大值，钳制自然失效；
    /// 贴地最小高度（_minHeightAboveGround）不受影响。
    /// </summary>
    [HarmonyPatch(typeof(FreeCamera), "lateUpdate")]
    internal static class FreeCameraHeightPatch
    {
        // 1e9 m * 0.0148809375 ≈ 1.49e7 世界单位，远超可到达范围且不会溢出
        private const float UnlockedMaxHeight = 1e9f;

        private static readonly AccessTools.FieldRef<CameraBase, float> MaxHeightRef =
            AccessTools.FieldRefAccess<CameraBase, float>("_maxHeightAboveGround");

        [HarmonyPrefix]
        static void Prefix(FreeCamera __instance)
        {
            MaxHeightRef(__instance) = UnlockedMaxHeight;
        }
    }
}
