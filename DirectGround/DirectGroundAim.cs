using System;
using System.Collections.Generic;
using SeaPower;
using UnityEngine;

namespace DirectGroundMod
{
    /// <summary>AIM 点：镜头中心射线 → 世界交点；测距与投影辅助。</summary>
    internal static class DirectGroundAim
    {
        private static readonly RaycastHit[] Hits = new RaycastHit[64];

        internal static Vector3 AimDir
        {
            get { return Quaternion.Euler(DirectGroundState.AimPitch, DirectGroundState.AimYaw, 0f) * Vector3.forward; }
        }

        internal static ObjectBase AimObject { get; private set; }
        internal static Vector3 AimPoint { get; private set; }
        internal static Collider AimCollider { get; private set; }

        internal static void Update()
        {
            var host = DirectGroundState.Host;
            if (host == null) return;
            float maxUnity = Mathf.Max(100f, DirectGroundConfig.Loaded.LaseMaxRange * DirectGroundState.MetersToUnit);
            Camera cam = DirectGroundCamera.MainCam;
            Vector3 origin = DirectGroundState.ScopeOpen && DirectGroundWeapons.Main != null
                ? DirectGroundWeapons.MainMuzzle
                : (cam != null ? cam.transform.position : host.transform.position);
            // 视觉中心/瞄准线始终是 AIM（炮镜只是放大视图）
            Vector3 dir = AimDir.normalized;
            Ray ray = new Ray(origin, dir);

            int n = Physics.RaycastNonAlloc(ray, Hits, maxUnity, ~0, QueryTriggerInteraction.Ignore);
            float best = float.MaxValue; RaycastHit bestHit = default(RaycastHit); bool found = false;
            for (int i = 0; i < n; i++)
            {
                var h = Hits[i];
                if (h.collider == null) continue;
                if (IsHostCollider(h.collider, host)) continue;
                if (h.distance < best)
                {
                    best = h.distance; bestHit = h; found = true;
                }
            }
            if (found)
            {
                AimPoint = bestHit.point;
                AimCollider = bestHit.collider;
                AimObject = bestHit.collider.transform.root.GetComponentInChildren<ObjectBase>();
                DirectGroundState.AimHit = true;
            }
            else
            {
                // 无碰撞体时按地形高度步进求交（地表/海面）
                bool terrainHit = false;
                float step = 100f * DirectGroundState.MetersToUnit;
                for (float d = step; d <= maxUnity; d += step)
                {
                    Vector3 p = origin + dir * d;
                    float h = 0f;
                    try { h = TerrainUtils.GetHeightAt(new GeoPosition(p)); } catch { h = 0f; }
                    if (p.y <= h)
                    {
                        AimPoint = new Vector3(p.x, Mathf.Max(0f, h), p.z);
                        terrainHit = true;
                        break;
                    }
                    if (p.y <= 0f)
                    {
                        AimPoint = new Vector3(p.x, 0f, p.z);
                        terrainHit = true;
                        break;
                    }
                }
                AimObject = null;
                AimCollider = null;
                DirectGroundState.AimHit = terrainHit;
                if (!terrainHit) AimPoint = origin + dir * maxUnity;
            }
            DirectGroundState.AimPointWorld = AimPoint;
        }

        internal static void Lase()
        {
            var host = DirectGroundState.Host;
            if (host == null) return;
            Update();
            Vector3 muzzle = DirectGroundWeapons.MainMuzzle;
            float meters = 0f;
            bool valid = false;
            bool air = false;

            if (DirectGroundState.AimHit)
            {
                meters = Vector3.Distance(muzzle, AimPoint) * DirectGroundState.UnitToMeters;
                valid = meters > 0.5f;
                air = IsAirLike(AimObject);
            }
            if (!valid)
            {
                // 对空：射线没命中（空中目标碰撞体小/超出地面射线长度）→ 在视线小锥角内找空中目标
                ObjectBase airObj = FindAirNearSight(1.5f, Mathf.Max(100f, DirectGroundConfig.Loaded.LaseMaxRange));
                if (airObj != null)
                {
                    meters = Vector3.Distance(muzzle, airObj.transform.position) * DirectGroundState.UnitToMeters;
                    valid = meters > 0.5f;
                    if (valid) { AimObject = airObj; air = true; }
                }
            }

            if (valid)
            {
                // 记录测距对象类别：空中目标 → 不抬炮管，只把炮镜分划下压（见 AimAll / SightDirNow）
                DirectGroundState.SightOnAir = air;
                DirectGroundState.PendingRange = meters;
                DirectGroundState.PendingValid = true;
                DirectGroundState.PendingHasHit = true;
            }
            else
            {
                // 无命中：保留上次；从未测到则 0
                DirectGroundState.PendingRange = DirectGroundState.SightRangeMeters;
                DirectGroundState.PendingValid = DirectGroundState.HasSight;
                DirectGroundState.PendingHasHit = false;
            }
            DirectGroundState.Ranging = true;
            DirectGroundState.RangeStart = Time.unscaledTime;
            DirectGroundState.RangeDuration = Mathf.Max(0.1f, DirectGroundConfig.Loaded.RangeTime);
            DirectGroundState.Message(DirectGroundUiText.T("msg_ranging"));
        }

        /// <summary>长按测距键：测距归零（HasSight=false，距离=0）。</summary>
        internal static void ResetRange()
        {
            DirectGroundState.SightRangeMeters = 0f;
            DirectGroundState.HasSight = false;
            DirectGroundState.SightOnAir = false;
            DirectGroundState.Ranging = false;
            DirectGroundState.PendingValid = false;
            DirectGroundState.PendingRange = 0f;
            DirectGroundState.PendingHasHit = false;
            DirectGroundState.Message(DirectGroundUiText.T("msg_range_cleared", "测距已归零"));
        }

        private static readonly List<ObjectBase> AirScratch = new List<ObjectBase>();

        /// <summary>在瞄准线附近的小锥角内找最近的空中目标/弹药，用于对空测距。</summary>
        private static ObjectBase FindAirNearSight(float coneDeg, float maxMeters)
        {
            var host = DirectGroundState.Host;
            if (host == null) return null;
            Vector3 origin = DirectGroundWeapons.MainMuzzle;
            Vector3 dir = AimDir.normalized; // 视觉中心始终 = AIM（炮镜内也是）
            float cos = Mathf.Cos(coneDeg * Mathf.Deg2Rad);
            float maxU = Mathf.Max(1f, maxMeters * DirectGroundState.MetersToUnit);
            AirScratch.Clear();
            try
            {
                var om = Singleton<ObjectsManager>.Instance;
                if (om == null) return null;
                if (om._listOfAllObjects != null) AirScratch.AddRange(om._listOfAllObjects);
                if (om._listOfAllUnits != null)
                    foreach (var u in om._listOfAllUnits) if (u != null && !AirScratch.Contains(u)) AirScratch.Add(u);
            }
            catch { return null; }

            ObjectBase best = null;
            float bestAng = float.MaxValue;
            foreach (var o in AirScratch)
            {
                if (o == null || o.IsDestroyed || o == host) continue;
                bool air = false;
                try { air = o.isAirTarget(); } catch { }
                if (!air && !(o is WeaponBase)) continue;
                Vector3 d = o.transform.position - origin;
                float mag = d.magnitude;
                if (mag < 1f || mag > maxU) continue;
                if (Vector3.Dot(dir, d / mag) < cos) continue;
                float ang = Vector3.Angle(dir, d);
                if (ang < bestAng) { bestAng = ang; best = o; }
            }
            AirScratch.Clear();
            return best;
        }

        internal static void TickRanging()
        {
            if (!DirectGroundState.Ranging) return;
            if (Time.unscaledTime - DirectGroundState.RangeStart < DirectGroundState.RangeDuration) return;
            DirectGroundState.Ranging = false;
            if (DirectGroundState.PendingValid)
            {
                DirectGroundState.SightRangeMeters = DirectGroundState.PendingRange;
                DirectGroundState.HasSight = true;
                DirectGroundState.Message(string.Format(DirectGroundUiText.T("msg_range"),
                    DirectGroundState.SightRangeMeters.ToString("0")));
            }
            else
            {
                if (!DirectGroundState.HasSight) DirectGroundState.SightRangeMeters = 0f;
                DirectGroundState.Message(DirectGroundUiText.T("msg_no_return"));
            }
        }

        /// <summary>是否为空中目标/弹药（判断“对空测距”用）。</summary>
        internal static bool IsAirLike(ObjectBase o)
        {
            try { return o != null && !o.IsDestroyed && (o.isAirTarget() || o is WeaponBase); }
            catch { return false; }
        }

        internal static bool Project(Vector3 world, out Vector2 gui)
        {
            gui = Vector2.zero;
            Camera cam = DirectGroundCamera.MainCam;
            if (cam == null) return false;
            Vector3 sp = cam.WorldToScreenPoint(world);
            if (sp.z <= 0f) return false;
            gui = new Vector2(sp.x, Screen.height - sp.y);
            return true;
        }

        private static bool IsHostCollider(Collider c, LandUnit host)
        {
            try { return c.transform.root == host.transform.root; }
            catch { return false; }
        }
    }
}
