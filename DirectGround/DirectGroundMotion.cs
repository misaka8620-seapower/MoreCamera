using System;
using System.Reflection;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace DirectGroundMod
{
    /// <summary>
    /// 驾驶：直接接管 LandUnit.ApplyMovement（Prefix 返回 false），
    /// 自己处理油门/转向/位移/地形；原版 ApplyVelocity 仍用于加减速。
    /// </summary>
    internal static class DirectGroundMotion
    {
        private static MethodInfo _applyVelocity;

        internal static void ApplyAll(Harmony h)
        {
            try
            {
                _applyVelocity = AccessTools.Method(typeof(LandUnit), "ApplyVelocity", new[] { typeof(float) });
                MethodInfo m = AccessTools.Method(typeof(LandUnit), "ApplyMovement");
                if (m == null) { DirectGroundDebug.Warn("未找到 LandUnit.ApplyMovement"); return; }
                h.Patch(m, prefix: new HarmonyMethod(typeof(DirectGroundMotion), nameof(Prefix)));
                DirectGroundDebug.Info("已挂载 LandUnit.ApplyMovement 驾驶接管");
            }
            catch (Exception e) { DirectGroundDebug.Warn("驾驶补丁挂载失败: " + e.Message); }
        }

        private static bool Prefix(LandUnit __instance)
        {
            if (!DirectGroundState.IsActive || !ReferenceEquals(__instance, DirectGroundState.Host)) return true;
            try { Tick(__instance); }
            catch (Exception e) { DirectGroundDebug.Warn("驾驶 Tick 异常: " + e.Message); }
            return false;
        }

        private static void Tick(LandUnit u)
        {
            if (GameTime.IsPaused()) return;

            // 尘土
            var lp = u.LandUnitParams;
            if (lp != null && lp._dustEffectPS != null)
            {
                if (Mathf.Abs(u._velocityInKnots) > lp._minVelocityForDust)
                {
                    if (!lp._dustEffectPS.isPlaying) lp._dustEffectPS.Play();
                }
                else if (lp._dustEffectPS.isPlaying) lp._dustEffectPS.Stop();
            }

            if (u.IsDestroyed)
            {
                SetVelocity(u, 0f);
                u.transform.Translate(u._velocityVecInUnity * GameTime.fixedDeltaTime, Space.World);
                return;
            }
            if (u.RigidBody == null) return;

            var cfg = DirectGroundConfig.Loaded;
            // 导弹导引头视角期间：WASD 归导弹，车辆输入屏蔽（自动收油）
            bool viewActive = DirectGroundMissiles.ViewActive;
            float wanted = 0f;
            bool up = !viewActive && cfg.ThrottleUp != KeyCode.None && Input.GetKey(cfg.ThrottleUp);
            bool down = !viewActive && cfg.ThrottleDown != KeyCode.None && Input.GetKey(cfg.ThrottleDown);
            if (up) wanted = u.MaxForwardSpeedInKnots;
            else if (down) wanted = -u.MaxBackwardSpeedInKnots;
            if (!u._isMobileAndCanMove) wanted = 0f;
            if (cfg.StopToFire && DirectGroundWeapons.PrimaryFiringNow) wanted = 0f;

            if (up || down)
            {
                // 前方水面/海面：原版逻辑，禁止下水
                float yaw = u.transform.eulerAngles.y;
                if (TerrainUtils.GetHeightAt(u._geoPosition.GeoOffsetByDistanceOnHeading(0.027f, yaw)) < 0f)
                    wanted = 0f;
            }

            SetVelocity(u, wanted);

            float turnRate = lp != null ? lp._turnRate : 20f;
            float turn = 0f;
            if (!viewActive && cfg.SteerRight != KeyCode.None && Input.GetKey(cfg.SteerRight)) turn += 1f;
            if (!viewActive && cfg.SteerLeft != KeyCode.None && Input.GetKey(cfg.SteerLeft)) turn -= 1f;
            if (!viewActive && cfg.MouseSteer && !DirectGroundState.ScopeOpen)
                turn += Mathf.Clamp(Input.GetAxis("Mouse X") * cfg.MouseSteerGain * 0.1f, -1f, 1f);
            if (Mathf.Abs(turn) > 0.001f)
                u.transform.RotateAround(u.transform.position, u.transform.up, turn * turnRate * GameTime.fixedDeltaTime);

            if (Mathf.Abs(u._velocityInKnots) > float.Epsilon)
            {
                if (!u.RigidBody.useGravity) u.RigidBody.useGravity = true;
                // 旋转后立即按新朝向重算速度矢量，避免一帧延迟
                u._velocityVecInUnity = u.transform.forward * (u._velocityInKnots * 0.0076554087f);
                u.transform.Translate(u._velocityVecInUnity * GameTime.fixedDeltaTime, Space.World);
            }
            else if (u.RigidBody.useGravity)
            {
                u.RigidBody.useGravity = false;
                u.DesiredAltitude.Value = TerrainUtils.GetHeightAt(u._geoPosition) + u._groundOffset;
                if (u.transform.position.y < u.DesiredAltitude.Value + u._groundOffset)
                    u.transform.position = new Vector3(u.transform.position.x,
                        u.DesiredAltitude.Value + u._groundOffset + 0.001f, u.transform.position.z);
            }

            // 地形/海面钳制（原版 OnFixedUpdate 同款）
            if (u.RigidBody.useGravity && u.transform.position.y < u.TerrainHeightInUnity + u._groundOffset)
                u.transform.position = new Vector3(u.transform.position.x,
                    u.TerrainHeightInUnity + u._groundOffset + 0.001f, u.transform.position.z);

            if (Mathf.Abs(u.transform.eulerAngles.z) > 80f)
                u.transform.eulerAngles = new Vector3(u.transform.eulerAngles.x, u.transform.eulerAngles.y, 0f);
            if (Mathf.Abs(u.transform.eulerAngles.x) > 80f)
                u.transform.eulerAngles = new Vector3(0f, u.transform.eulerAngles.y, u.transform.eulerAngles.z);
        }

        private static void SetVelocity(LandUnit u, float wanted)
        {
            if (_applyVelocity == null) return;
            try { _applyVelocity.Invoke(u, new object[] { wanted }); }
            catch (Exception e) { DirectGroundDebug.Warn("ApplyVelocity 调用失败: " + e.Message); }
        }
    }
}
