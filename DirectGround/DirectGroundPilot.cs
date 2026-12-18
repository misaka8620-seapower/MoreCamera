using System;
using SeaPower;
using UnityEngine;

namespace DirectGroundMod
{
    /// <summary>进入/退出地面单位直接操控（只过滤 LandUnit）。</summary>
    internal static class DirectGroundPilot
    {
        internal static void Toggle()
        {
            if (DirectGroundState.IsActive) { Exit(); return; }
            Enter();
        }

        internal static void Enter()
        {
            // 插件加载时没读到游戏语言（单例未建好）→ 开始驾驶时再试一次
            try { DirectGroundUiText.TryDetectLanguageOnce(); } catch { }

            var rp = Singleton<RenderPosition>.Instance;
            ObjectBase sel = rp != null ? rp.getSelectedObject() : null;
            var lu = sel as LandUnit;
            if (lu == null)
            {
                DirectGroundState.Message(DirectGroundUiText.T("msg_select_landunit"));
                return;
            }
            if (lu.IsDestroyed)
            {
                DirectGroundState.Message(DirectGroundUiText.T("msg_destroyed"));
                return;
            }

            DirectGroundState.Host = lu;
            DirectGroundState.IsActive = true;
            DirectGroundState.OldPlayerOverride = lu._playerCommandOverride;
            DirectGroundState.HadCommand = lu.CommandPosition.HasValue;
            DirectGroundState.OldCommand = lu.CommandPosition.HasValue ? lu.CommandPosition.Value : default(GeoPosition);
            DirectGroundState.HadCourse = lu.CourseCommand.Value != null;
            DirectGroundState.OldCourse = lu.CourseCommand.Value;

            if (lu._ai != null)
            {
                DirectGroundState.OldAttack = lu._ai._objectToAttack;
                DirectGroundState.OldDestroy = lu._ai._objectToDestroy;
                lu._ai._objectToAttack = null;
                lu._ai._objectToDestroy = null;
            }
            try { lu.ClearEngageTasks(); } catch { }

            // 进入驾驶：自动切“限制开火”（阻止原版 AI 自主交战；mod 手动开火不受影响）
            DirectGroundState.OldWeaponStatus = lu._weaponStatus;
            try { lu.SetWeaponStatus(ObjectBase.WeaponStatus.Hold, false); } catch { }

            lu._playerCommandOverride = true;
            lu.CommandPosition = null;
            try { lu.CourseCommand.Value = null; } catch { }

            DirectGroundWeapons.Build(lu);
            DirectGroundContacts.EnsureSearchRadarsOn();
            DirectGroundCamera.OnEnter();
            DirectGroundState.AimYaw = lu.transform.eulerAngles.y; // AIM 世界方向
            DirectGroundState.AimPitch = 0f;
            DirectGroundWeapons.SnapToAim(DirectGroundAim.AimDir);
            DirectGroundState.Ranging = false;
            DirectGroundState.SightRangeMeters = 0f;
            DirectGroundState.HasSight = false;
            DirectGroundState.SightOnAir = false;
            DirectGroundWeapons.LastMil = 0f;
            DirectGroundState.Lock = DirectGroundState.LockPhase.Idle;
            DirectGroundState.LockTarget = null;
            DirectGroundState.LockAimFollow = true;
            DirectGroundState.RadarTarget = null;
            DirectGroundState.RadarTargetIndex = -1;
            DirectGroundState.ScopeOpen = false;
            DirectGroundState.RadarViewOpen = false;
            DirectGroundState.SecondaryIndex = DirectGroundWeapons.InitialSecondaryIndex();
            DirectGroundMissiles.Reset();
            DirectGroundDebug.Info("进入地面操控: " + SafeName(lu) + " 类型=" + lu.GetType().Name);
            DirectGroundState.Message(string.Format(DirectGroundUiText.T("msg_entered"), SafeName(lu)));
        }

        internal static void Exit()
        {
            var lu = DirectGroundState.Host;
            DirectGroundWeapons.StopAll();
            DirectGroundMissileTrail.Clear();
            DirectGroundScopeWindow.Close();
            DirectGroundThermal.Disable();
            DirectGroundCamera.OnExit();
            DirectGroundMissiles.Reset();

            if (lu != null)
            {
                try
                {
                    lu._playerCommandOverride = DirectGroundState.OldPlayerOverride;
                    if (DirectGroundState.HadCommand) lu.CommandPosition = DirectGroundState.OldCommand;
                    else lu.CommandPosition = null;
                    if (DirectGroundState.HadCourse) lu.CourseCommand.Value = DirectGroundState.OldCourse;
                    else lu.CourseCommand.Value = null;
                    if (lu._ai != null)
                    {
                        lu._ai._objectToAttack = DirectGroundState.OldAttack;
                        lu._ai._objectToDestroy = DirectGroundState.OldDestroy;
                    }
                    // 恢复进入前的武器权限
                    lu.SetWeaponStatus(DirectGroundState.OldWeaponStatus, false);
                }
                catch (Exception e) { DirectGroundDebug.Warn("退出恢复异常: " + e.Message); }
                DirectGroundDebug.Info("退出地面操控: " + SafeName(lu));
            }

            DirectGroundState.IsActive = false;
            DirectGroundState.Host = null;
            DirectGroundState.LockTarget = null;
            DirectGroundState.RadarTarget = null;
            DirectGroundState.RadarViewOpen = false;
            DirectGroundState.LastMessage = "";
            DirectGroundState.CfgRebind = null;
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
        }

        private static float _nextAiClear;

        internal static void Tick(float dt)
        {
            if (!DirectGroundState.IsActive) return;
            var host = DirectGroundState.Host;
            if (host == null || host.IsDestroyed)
            {
                DirectGroundState.Message(DirectGroundUiText.T("msg_host_lost"));
                Exit();
                return;
            }
            var rp = Singleton<RenderPosition>.Instance;
            if (rp != null && rp.getSelectedObject() != null && !ReferenceEquals(rp.getSelectedObject(), host))
            {
                DirectGroundDebug.Info("选中单位改变，退出地面操控");
                Exit();
                return;
            }

            // 导弹发射器装填周期（所有视角都跑，保证装载动画/状态机持续推进）
            DirectGroundLaunchers.Tick();

            // 防止原版 AI 自动交战：清除它新加的攻击任务/目标
            if (Time.unscaledTime >= _nextAiClear)
            {
                _nextAiClear = Time.unscaledTime + 0.5f;
                try
                {
                    if (host._ai != null)
                    {
                        host._ai._objectToAttack = null;
                        host._ai._objectToDestroy = null;
                    }
                    if (host._currentEngageTasks != null && host._currentEngageTasks.Count > 0)
                        host.ClearEngageTasks();
                    // 保持“限制开火”：防止原版 AI/任务把状态改回自由开火
                    if (host._weaponStatus != ObjectBase.WeaponStatus.Hold)
                        host.SetWeaponStatus(ObjectBase.WeaponStatus.Hold, false);
                }
                catch { }
            }
        }

        private static string SafeName(ObjectBase o)
        {
            try { return o.DisplayNameShort; }
            catch { return "?"; }
        }
    }
}
