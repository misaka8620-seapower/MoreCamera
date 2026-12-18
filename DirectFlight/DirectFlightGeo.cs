namespace DirectFlightMod
{
    /// <summary>
    /// 游戏世界坐标单位换算（2026-09-06）。海图/场景坐标为"压缩单位"，1 单位≈67.200066m（≈220.47ft，
    /// =1/0.0148809375）。**别再拿 transform 距离 /1852 当米**——3PAC 锁定距离同款：
    /// Vector3.Distance(被驾机, 目标)×67.200066/1852 → nm（_3pac_targetlock_il 730-742 行）；
    /// SubAmmunition 也用它修过 Spread/CEP（Utils.heightInMeterToUnity=0.0148809375，记忆 #63/#161）。
    /// </summary>
    internal static class DirectFlightGeo
    {
        internal const float MeterPerUnit = 67.200066f;

        /// <summary>机炮 AIM 前置引导有效距离（4km，换算世界单位；超出不激活瞄准角，只直线，2026-09-06）。</summary>
        internal static float GunAimMaxUnity() => 4000f / MeterPerUnit;

        /// <summary>nm → 游戏压缩单位（供与 transform 距离比较/求距）。</summary>
        internal static float NmToUnity(float nm) => nm * 1852f / MeterPerUnit;

        /// <summary>游戏压缩单位（transform 距离）→ nm。</summary>
        internal static float UnityToNm(float u) => u * MeterPerUnit / 1852f;
    }
}
