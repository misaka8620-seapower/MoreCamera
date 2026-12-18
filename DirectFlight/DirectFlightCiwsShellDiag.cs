using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace DirectFlightMod
{
    /// <summary>
    /// 直升机 CIWS 实体弹丸“为什么爆炸”诊断（2026-12-06 用户要求）。
    ///
    /// 对玩家驾驶单位发射的实体机炮/CIWS 弹丸记录完整生命周期：
    ///   fire → 首次/每次 ProcessCollision → MoveProjectile 把状态改成 ToBeDestroyed 的那一帧
    /// 并打印：出生点、方向、距本机距离、命中碰撞体/对象/是否本机、存活时间、销毁原因
    /// （命中自己 / 命中单位或地形 / 落水 / 空目标 5s 自毁 / 无爆炸销毁）。
    ///
    /// 另外记录原版 `CIWS.CtrateTraces`（模拟曳光）是否还在为本机 CIWS 生成——
    /// 旧代码每发都 startFire，模拟曳光会在落水/最大射程处刷空爆。
    ///
    /// 日志进 BepInEx 的 LogOutput.log（[Info :DirectFlight]），带限流，不会刷爆。
    /// </summary>
    internal static class DirectFlightCiwsShellDiag
    {
        private class Rec
        {
            public Vector3 Spawn;
            public Vector3 Dir;
            public float RealTime;
            public double SimTime;
            public string LastHit = "";
            public bool LastHitSelf;
            public bool LoggedDestroy;
        }

        private static readonly Dictionary<Projectile, Rec> _recs = new Dictionary<Projectile, Rec>();
        private static FieldInfo _stateF, _createBlastF, _currentPosF, _newPosF, _hitShipF;
        private static FieldInfo _ciwsBaseObjectF;
        private static bool _hooked;
        private static float _nextFireLog;
        private static float _nextTraceLog;
        private static int _destroyLogs;

        internal static void ApplyAll(Harmony harmony)
        {
            if (_hooked) return;
            _hooked = true;

            try
            {
                _stateF = AccessTools.Field(typeof(Projectile), "_state");
                _createBlastF = AccessTools.Field(typeof(Projectile), "_createBlastzone");
                _currentPosF = AccessTools.Field(typeof(Projectile), "_currentPos");
                _newPosF = AccessTools.Field(typeof(Projectile), "_newPos");
                _hitShipF = AccessTools.Field(typeof(Projectile), "_hitShip");
                _ciwsBaseObjectF = AccessTools.Field(typeof(CIWS), "_baseObject");
            }
            catch { }

            Guard(harmony, AccessTools.Method(typeof(Projectile), "fire", new[] { typeof(Vector3), typeof(Vector3) }),
                nameof(FirePostfix), null, "Projectile.fire");
            Guard(harmony, AccessTools.Method(typeof(Projectile), "ProcessCollision", new[] { typeof(RaycastHit) }),
                nameof(CollisionPrefix), null, "Projectile.ProcessCollision");
            Guard(harmony, AccessTools.Method(typeof(Projectile), "MoveProjectile", Type.EmptyTypes),
                null, nameof(MovePostfix), "Projectile.MoveProjectile");
            Guard(harmony, AccessTools.Method(typeof(CIWS), "CtrateTraces", Type.EmptyTypes),
                nameof(TracePrefix), null, "CIWS.CtrateTraces");

            DirectFlightDebug.Info("DirectFlight: 实体弹丸爆炸诊断已挂载（日志看 LogOutput.log 的 [弹丸诊断]）");
        }

        private static void Guard(Harmony h, MethodInfo target, string prefix, string postfix, string label)
        {
            try
            {
                if (target == null)
                {
                    DirectFlightDebug.Info("DirectFlight: 未找到 " + label + "，诊断跳过");
                    return;
                }
                h.Patch(target,
                    prefix: prefix != null ? new HarmonyMethod(typeof(DirectFlightCiwsShellDiag), prefix) : null,
                    postfix: postfix != null ? new HarmonyMethod(typeof(DirectFlightCiwsShellDiag), postfix) : null);
            }
            catch (Exception e)
            {
                DirectFlightDebug.Info("DirectFlight: 挂 " + label + " 诊断异常: " + e.Message);
            }
        }

        private static bool IsOurs(Projectile p)
        {
            return p != null && DirectFlightState.IsActive
                && ReferenceEquals(p._launchPlatform, DirectFlightState.Piloted)
                && (p._ws is WeaponSystemCIWS || p._ws is WeaponSystemGun);
        }

        private static void FirePostfix(Projectile __instance, Vector3 startPosition, Vector3 direction)
        {
            try
            {
                if (!IsOurs(__instance)) return;
                if (_recs.Count > 256) _recs.Clear();
                _recs[__instance] = new Rec
                {
                    Spawn = startPosition,
                    Dir = direction,
                    RealTime = Time.unscaledTime,
                    SimTime = Projectile.FlightClock
                };

                if (Time.unscaledTime < _nextFireLog) return;
                _nextFireLog = Time.unscaledTime + 0.5f;
                ObjectBase host = __instance._launchPlatform;
                float d = host != null && host.transform != null
                    ? Vector3.Distance(startPosition, host.transform.position) : -1f;
                DirectFlightDebug.Info("[弹丸诊断] 发射 spawn=" + startPosition
                    + " dir=" + direction
                    + " 距本机=" + d.ToString("0.00") + "u(" + (d * 67.2f).ToString("0") + "m)"
                    + " 弹=" + (__instance._pp != null ? __instance._pp._ammunitionFileName : "?")
                    + " 目标=" + (__instance._targetObject != null ? __instance._targetObject.name : "-")
                    + " air=" + __instance._isAirTarget);
            }
            catch { }
        }

        private static void CollisionPrefix(Projectile __instance, RaycastHit actualHit)
        {
            try
            {
                if (!IsOurs(__instance) || !_recs.TryGetValue(__instance, out Rec rec)) return;
                if (actualHit.transform == null) return;

                Transform root = actualHit.transform.root;
                ObjectBase hit = root.GetComponentInChildren<ObjectBase>();
                ObjectBase host = __instance._launchPlatform;
                bool self = ReferenceEquals(hit, host)
                    || (host != null && root.gameObject == host.transform.root.gameObject);
                float d = host != null && host.transform != null
                    ? Vector3.Distance(actualHit.point, host.transform.position) : -1f;
                rec.LastHit = (hit != null ? hit.name : "(无ObjectBase)") + " collider=" + actualHit.collider?.name
                    + " root=" + (root != null ? root.name : "?");
                rec.LastHitSelf = self;

                // 命中日志：本机命中必打；其它命中限流（每 0.25s 一条）
                if (self || Time.unscaledTime >= _nextFireLog)
                {
                    _nextFireLog = Time.unscaledTime + 0.25f;
                    DirectFlightDebug.Info("[弹丸诊断] 碰撞 hit=" + rec.LastHit
                        + " self=" + self + " 距本机=" + d.ToString("0.00") + "u(" + (d * 67.2f).ToString("0") + "m)"
                        + " 存活=" + (Projectile.FlightClock - rec.SimTime).ToString("0.00") + "s");
                }
            }
            catch { }
        }

        private static void MovePostfix(Projectile __instance)
        {
            try
            {
                if (!IsOurs(__instance) || !_recs.TryGetValue(__instance, out Rec rec) || rec.LoggedDestroy) return;
                object st = _stateF?.GetValue(__instance);
                int state = st != null ? Convert.ToInt32(st) : -1;
                if (state != 2) return; // State.ToBeDestroyed

                rec.LoggedDestroy = true;
                _recs.Remove(__instance);

                bool createBlast = _createBlastF != null && (bool)_createBlastF.GetValue(__instance);
                bool hitShip = _hitShipF != null && (bool)_hitShipF.GetValue(__instance);
                Vector3 pos = _newPosF != null ? (Vector3)_newPosF.GetValue(__instance) : Vector3.zero;
                ObjectBase host = __instance._launchPlatform;
                float d = host != null && host.transform != null ? Vector3.Distance(pos, host.transform.position) : -1f;
                double age = Projectile.FlightClock - rec.SimTime;

                string reason;
                if (rec.LastHitSelf) reason = "命中本机!!!";
                else if (!string.IsNullOrEmpty(rec.LastHit)) reason = "命中对象/地形";
                else if (hitShip) reason = "落水(海平面)";
                else if (__instance._isAirTarget && age > __instance._toTargetTime + 4.9)
                    reason = "空目标5s自毁";
                else if (!createBlast) reason = "销毁但无爆炸(未击落/跳过)";
                else reason = "其它无碰撞销毁";

                _destroyLogs++;
                if (_destroyLogs > 200 && Time.unscaledTime < _nextFireLog) return;
                _nextFireLog = Time.unscaledTime + (_destroyLogs > 200 ? 1f : 0.1f);
                DirectFlightDebug.Info("[弹丸诊断] 爆炸 原因=" + reason
                    + " pos=" + pos + " 距本机=" + d.ToString("0.00") + "u(" + (d * 67.2f).ToString("0") + "m)"
                    + " 存活=" + age.ToString("0.00") + "s"
                    + " createBlast=" + createBlast + " hitShip=" + hitShip
                    + " air=" + __instance._isAirTarget
                    + " hit=" + (string.IsNullOrEmpty(rec.LastHit) ? "-" : rec.LastHit));
            }
            catch { }
        }

        private static void TracePrefix(CIWS __instance)
        {
            try
            {
                if (!DirectFlightState.IsActive || __instance == null) return;
                ObjectBase host = _ciwsBaseObjectF != null ? _ciwsBaseObjectF.GetValue(__instance) as ObjectBase : null;
                if (!ReferenceEquals(host, DirectFlightState.Piloted)) return;
                if (Time.unscaledTime < _nextTraceLog) return;
                _nextTraceLog = Time.unscaledTime + 0.5f;
                DirectFlightDebug.Info("[弹丸诊断] 原版模拟曳光生成（本机 CIWS）isFiring=" + __instance._isFiring);
            }
            catch { }
        }
    }
}
