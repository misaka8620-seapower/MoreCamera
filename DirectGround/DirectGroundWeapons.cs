using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SeaPower;
using UnityEngine;

namespace DirectGroundMod
{
    internal sealed class WeaponGroup
    {
        public int Priority;                 // 0 Gun, 1 CIWS, 2 MSL
        public readonly List<WeaponSystem> Members = new List<WeaponSystem>();
        public Vector3 SolvedDir;
        public Vector3 SolvedTarget;
        public float SolvedTof;
        public float SolvedGravity;
        public WeaponSystem Rep { get { return Members.Count > 0 ? Members[0] : null; } }
        public bool HasSensors
        {
            get
            {
                foreach (var m in Members)
                    if (m != null && m._vwp != null && m._vwp._associatedSensors != null && m._vwp._associatedSensors.Count > 0)
                        return true;
                return false;
            }
        }
        public string Name
        {
            get { return Rep != null && Rep._vwp != null ? Rep._vwp._systemName : "?"; }
        }
    }

    /// <summary>
    /// 主/副武器组：分组、朝向 AIM、弹道解算、开火、弹种切换。
    /// </summary>
    internal static class DirectGroundWeapons
    {
        internal static readonly List<WeaponGroup> Groups = new List<WeaponGroup>();
        internal static WeaponGroup Main;
        internal static readonly List<WeaponGroup> Secondary = new List<WeaponGroup>();

        /// <summary>底部弹药条格子：主武器每个弹种一格；副武器导弹每个弹种一格；其它副武器组一组一格。</summary>
        internal sealed class BarSlot
        {
            public Ammunition Ammo;
            public WeaponGroup Group;
            public bool IsMain;
            public int SecondaryIndex = -1;
        }
        internal static readonly List<BarSlot> BarSlots = new List<BarSlot>();
        private static readonly List<Ammunition> _barAmmo = new List<Ammunition>();
        internal static readonly List<Ammunition> MainAmmo = new List<Ammunition>();
        internal static int MainAmmoIndex;
        internal static bool PrimaryFiringNow;
        internal static bool SecondaryFiringNow;
        internal static float LastMil;

        // 定时引信弹：弹丸 → 计划空爆时间（missionElapsedTime）。由 mod 计时引爆，不走原版引信。
        private static readonly Dictionary<Projectile, double> TimedBurstAt = new Dictionary<Projectile, double>();
        // 近炸/近炸门限引信弹：自由抛体期间由 mod 每帧做球形近炸检测（原版逻辑依赖 toTargetTime，不适用于纯抛体）
        private static readonly HashSet<Projectile> ProximityShells = new HashSet<Projectile>();
        private static readonly Dictionary<Projectile, double> ProximityFiredAt = new Dictionary<Projectile, double>();
        private static readonly Collider[] ProxBuf = new Collider[64];
        private static FieldInfo _projNewPosField;
        private static FieldInfo _projCreateBlastzoneField;
        private static FieldInfo _projStateField;
        private static object _projStateToBeDestroyed;

        private static bool _prevPrimary;
        private static bool _prevSecondary;
        private static FieldInfo _gunBurstCountField;
        private static FieldInfo _gunShellReloadField;
        private static readonly Dictionary<WeaponSystem, Transform> VirtualElev = new Dictionary<WeaponSystem, Transform>();
        private static float _nextRebuild;
        private static Vector3 _lastAimDir;
        private static float _lastSolutionTime;
        private static float _nextFireLog;
        private static float _nextCiwsLog;
        private static float _nextTofLog;
        private static float _nextAimLog;
        private static float _nextRotLog;
        private static string _lastSolveBranch = "-";
        private static float _lastSolveW;

        // 每帧去重：同一炮架只 yaw 一次、同一高低机只 pitch 一次。
        // 否则同炮架多武器组会叠加转速；共享 ContainerBase 的导弹组会覆盖主炮的弹道仰角。
        private static readonly HashSet<Transform> YawedThisFrame = new HashSet<Transform>();
        private static readonly HashSet<Transform> PitchedThisFrame = new HashSet<Transform>();
        private static readonly List<WeaponGroup> _order = new List<WeaponGroup>();

        // 炮口测量：按模型 Mesh 包围盒沿炮管轴线求出真正炮口（炮管对象本地坐标）。
        // 只在进入操控 Build 时测一次；炮口仍随炮管变换每帧变换。
        private static readonly Dictionary<GunBarrel, Vector3> BarrelMuzzleLocal = new Dictionary<GunBarrel, Vector3>();
        private static readonly Dictionary<CIWS, Vector3> CiwsMuzzleLocal = new Dictionary<CIWS, Vector3>();
        // CIWS 炮口特效：持续按住时重复播放（原版 startFire 只 Play 一次）
        private static readonly Dictionary<CIWS, ParticleSystem[]> CiwsMuzzlePs = new Dictionary<CIWS, ParticleSystem[]>();
        private static readonly Dictionary<CIWS, float> CiwsMuzzleNext = new Dictionary<CIWS, float>();

        internal static void Build(LandUnit host)
        {
            foreach (var kv in VirtualElev)
                if (kv.Value != null) { try { UnityEngine.Object.Destroy(kv.Value.gameObject); } catch { } }
            VirtualElev.Clear();
            YawedThisFrame.Clear(); PitchedThisFrame.Clear();
            BarrelMuzzleLocal.Clear(); CiwsMuzzleLocal.Clear(); CiwsMuzzlePs.Clear(); CiwsMuzzleNext.Clear();
            Groups.Clear(); Secondary.Clear(); Main = null; MainAmmo.Clear(); MainAmmoIndex = 0;
            if (host == null || host._obp == null || host._obp._weaponSystems == null) return;

            foreach (WeaponSystem ws in host._obp._weaponSystems)
            {
                if (ws == null || ws._vwp == null) continue;
                int pr;
                if (ws is WeaponSystemGun) pr = 0;
                else if (ws is WeaponSystemCIWS) pr = 1;
                else if (ws is WeaponSystemLauncher) pr = 2;
                else continue;

                GameObject mount = ws._vwp._mountObject;
                WeaponGroup g = null;
                foreach (var x in Groups)
                {
                    if (x.Priority != pr) continue;
                    GameObject gm = x.Rep != null && x.Rep._vwp != null ? x.Rep._vwp._mountObject : null;
                    if (gm == mount) { g = x; break; }
                }
                if (g == null)
                {
                    g = new WeaponGroup { Priority = pr };
                    Groups.Add(g);
                }
                g.Members.Add(ws);
            }

            // 主武器：Gun > CIWS > MSL
            for (int p = 0; p < 3 && Main == null; p++)
                foreach (var g in Groups)
                    if (g.Priority == p) { Main = g; break; }

            foreach (var g in Groups)
                if (g != Main) Secondary.Add(g);

            // Gun/CIWS 不计入连射/burst 限制：Gun 的 _burstCount 置 0，CIWS 每帧刷新 _fireStartTime
            try
            {
                if (_gunBurstCountField == null) _gunBurstCountField = AccessTools.Field(typeof(WeaponSystemGun), "_burstCount");
                if (_gunShellReloadField == null) _gunShellReloadField = AccessTools.Field(typeof(WeaponSystemGun), "_shellReloadTime");
                foreach (var g in Groups)
                    foreach (var ws in g.Members)
                    {
                        var gun = ws as WeaponSystemGun;
                        if (gun == null) continue;
                        if (_gunBurstCountField != null)
                            _gunBurstCountField.SetValue(gun, 0);
                        if (_gunShellReloadField == null) continue;
                        float interval;
                        var rec = SystemLibraries.Weapon(gun._vwp._systemName);
                        int barrels = gun._barrels != null ? Mathf.Max(1, gun._barrels.Count) : 1;
                        // BurstCount 是“单根炮管”的连发数；WS 有 N 根炮管时系统一次连发是 N 倍。
                        // 顺序开火(FireSequential)时每次 fire() 只打一根、轮流打，所以系统事件间隔要除以 N，
                        // 每根炮管才达到额定射速。齐射时每次 fire() 已经打全部炮管，不再乘。
                        int rateMul = gun._fireSequential ? barrels : 1;
                        if (rec != null && rec.BurstCount > 0 && rec.BurstDelay > 0.0001f)
                        {
                            float effBurst = rec.BurstCount * rateMul;
                            interval = rec.BurstDelay / effBurst;
                            DirectGroundDebug.Info("Gun 射速: " + gun._vwp._systemName + " 间隔=" + interval.ToString("0.###") +
                                "s（BurstCount=" + rec.BurstCount + "×" + rateMul + " / BurstDelay=" + rec.BurstDelay +
                                "，炮管=" + barrels + (gun._fireSequential ? " 顺序" : " 齐射") + "）");
                        }
                        else
                        {
                            interval = 60f / Mathf.Max(1f, gun._vwp._fireRatePerMinute * rateMul);
                            DirectGroundDebug.Info("Gun 射速: " + gun._vwp._systemName + " 间隔=" + interval.ToString("0.###") +
                                "s（RPM=" + gun._vwp._fireRatePerMinute + "×" + rateMul + "，炮管=" + barrels + "）");
                        }
                        _gunShellReloadField.SetValue(gun, interval);
                    }
            }
            catch (Exception e) { DirectGroundDebug.Warn("取消 Gun burst 限制失败: " + e.Message); }

            // 取消 LandUnit 行驶中开火限制（Gun/CIWS/导弹发射器）：原版按 MaxVelocityToFire 判定，
            // CIWS.OnUpdate 超速会直接 StopFire，Gun/Launcher 的交战分支也会跳过开火/发射。
            // 导弹发射器默认 MaxVelocityToFire 只有 0.1 节，必须一并放开，行驶中发射才不会丢速度。
            try
            {
                int cnt = 0;
                foreach (var g in Groups)
                    foreach (var ws in g.Members)
                    {
                        if (ws == null || ws._vwp == null) continue;
                        ws._vwp._maxVelocityForLandUnitKn = 9999f;
                        cnt++;
                    }
                DirectGroundDebug.Info("取消行驶开火速度限制: " + cnt + " 个武器系统（含导弹发射器）");
            }
            catch (Exception e) { DirectGroundDebug.Warn("取消速度限制失败: " + e.Message); }

            RebuildAmmo(host);
            MeasureMuzzles();
            // 发射器装填：统一装填角（LoadAngles=Any/未定义 → RestAngles），并清空上次周期
            DirectGroundLaunchers.Reset();
            DirectGroundLaunchers.ConfigureLoadAngles(host);
            DirectGroundDebug.Info($"武器组: 总 {Groups.Count}, 主={Main?.Name ?? "无"}, 副={Secondary.Count}");
        }

        internal static void RebuildAmmo(LandUnit host)
        {
            MainAmmo.Clear();
            BarSlots.Clear();
            if (Main == null) return;
            foreach (var ws in Main.Members)
            {
                if (ws == null) continue;
                if (ws._vwp != null && ws._vwp._associatedMagazine != null &&
                    ws._vwp._associatedMagazine._ammunitionList != null)
                {
                    foreach (var a in ws._vwp._associatedMagazine._ammunitionList)
                        AddAmmo(a);
                }
                else if (ws._vwp != null && !string.IsNullOrEmpty(ws._vwp._ammunitionFileName))
                {
                    var a = host.getAmmunitionByName(ws._vwp._ammunitionFileName);
                    if (a != null) AddAmmo(a);
                }
                if (MainAmmo.Count == 0 && ws._ammoForEngage != null) AddAmmo(ws._ammoForEngage);
            }
            // 当前弹种索引
            if (Main.Rep != null && Main.Rep._ammoForEngage != null)
            {
                for (int i = 0; i < MainAmmo.Count; i++)
                    if (MainAmmo[i] != null && MainAmmo[i]._ap != null &&
                        MainAmmo[i]._ap._ammunitionFileName == Main.Rep._ammoForEngage._ap._ammunitionFileName)
                    { MainAmmoIndex = i; break; }
            }
            BuildBarSlots();
        }

        /// <summary>重建底部条：主武器每弹种一组格；副武器导弹每弹种一组格，其它副武器组一组一格。</summary>
        private static void BuildBarSlots()
        {
            BarSlots.Clear();
            if (Main == null) return;
            if (MainAmmo.Count > 0)
            {
                foreach (var a in MainAmmo)
                    BarSlots.Add(new BarSlot { Ammo = a, IsMain = true });
            }
            else
            {
                var a = CurrentAmmoOf(Main);
                if (a != null) BarSlots.Add(new BarSlot { Ammo = a, IsMain = true, Group = Main });
            }
            for (int si = 0; si < Secondary.Count; si++)
            {
                var g = Secondary[si];
                if (g == null) continue;
                // 非导弹副武器（CIWS 等）改用 V 键循环，不占数字格
                if (g.Priority != 2) continue;
                // 导弹组：每个弹种单独一格，数字键直接选弹种
                CollectGroupAmmo(g, _barAmmo);
                if (_barAmmo.Count > 0)
                {
                    foreach (var a in _barAmmo)
                        BarSlots.Add(new BarSlot { Group = g, Ammo = a, SecondaryIndex = si });
                }
                else
                {
                    BarSlots.Add(new BarSlot { Group = g, SecondaryIndex = si });
                }
            }
        }

        /// <summary>收集某个武器组的全部可用弹种（按杂志顺序去重）。</summary>
        internal static void CollectGroupAmmo(WeaponGroup g, List<Ammunition> into)
        {
            into.Clear();
            if (g == null) return;
            foreach (var m in g.Members)
            {
                if (m == null) continue;
                bool added = false;
                if (m._vwp != null && m._vwp._associatedMagazine != null &&
                    m._vwp._associatedMagazine._ammunitionList != null)
                {
                    foreach (var a in m._vwp._associatedMagazine._ammunitionList)
                    {
                        if (a == null || a._ap == null || ContainsAmmo(into, a)) continue;
                        into.Add(a);
                        added = true;
                    }
                }
                if (!added && m._vwp != null && !string.IsNullOrEmpty(m._vwp._ammunitionFileName) &&
                    DirectGroundState.Host != null)
                {
                    var a = DirectGroundState.Host.getAmmunitionByName(m._vwp._ammunitionFileName);
                    if (a != null && !ContainsAmmo(into, a)) into.Add(a);
                }
                if (into.Count == 0 && m._ammoForEngage != null) into.Add(m._ammoForEngage);
            }
        }

        private static bool ContainsAmmo(List<Ammunition> list, Ammunition a)
        {
            if (a == null || a._ap == null) return false;
            foreach (var x in list)
                if (x != null && x._ap != null && x._ap._ammunitionFileName == a._ap._ammunitionFileName)
                    return true;
            return false;
        }

        private static void AddAmmo(Ammunition a)
        {
            if (a == null || a._ap == null) return;
            foreach (var x in MainAmmo)
                if (x != null && x._ap != null && x._ap._ammunitionFileName == a._ap._ammunitionFileName) return;
            MainAmmo.Add(a);
        }

        internal static Ammunition CurrentAmmo
        {
            get
            {
                if (Main != null && Main.Rep != null && Main.Rep._ammoForEngage != null) return Main.Rep._ammoForEngage;
                return MainAmmo.Count > 0 ? MainAmmo[MainAmmoIndex] : null;
            }
        }

        /// <summary>某个武器组当前弹种（底部副武器条用）。</summary>
        internal static Ammunition CurrentAmmoOf(WeaponGroup g)
        {
            if (g == null) return null;
            foreach (var m in g.Members)
            {
                if (m == null) continue;
                if (m._ammoForEngage != null) return m._ammoForEngage;
                if (m._ammunitionOnWeapon != null) return m._ammunitionOnWeapon;
                if (m._vwp != null && m._vwp._associatedMagazine != null &&
                    m._vwp._associatedMagazine._ammunitionList != null &&
                    m._vwp._associatedMagazine._ammunitionList.Count > 0)
                    return m._vwp._associatedMagazine._ammunitionList[0];
                if (m._vwp != null && !string.IsNullOrEmpty(m._vwp._ammunitionFileName) && DirectGroundState.Host != null)
                {
                    var a = DirectGroundState.Host.getAmmunitionByName(m._vwp._ammunitionFileName);
                    if (a != null) return a;
                }
            }
            return null;
        }

        /// <summary>底部弹药条中主武器占的格数（无弹种列表但有弹时也占 1 格）。</summary>
        internal static int MainBarCount
        {
            get
            {
                if (MainAmmo.Count > 0) return MainAmmo.Count;
                return Main != null && CurrentAmmoOf(Main) != null ? 1 : 0;
            }
        }

        /// <summary>底部弹药条总格数（主武器 + 副武器导弹按弹种展开 + 其它副武器组）。</summary>
        internal static int BarSlotCount { get { return BarSlots.Count; } }

        /// <summary>按底部条序号选择：主武器格=切弹种；副武器导弹格=切到该组并选弹种；普通副武器格=切组。</summary>
        internal static void SelectBarSlot(int idx)
        {
            if (idx < 0 || idx >= BarSlots.Count) return;
            var s = BarSlots[idx];
            if (s.IsMain)
            {
                if (s.Ammo != null) SelectAmmo(s.Ammo);
                return;
            }
            if (s.Group == null) return;
            if (s.Ammo != null)
            {
                ApplyAmmoToGroup(s.Group, s.Ammo, true);
                DirectGroundState.Message(DirectGroundUiText.T("msg_ammo_switch") + " " + AmmoName(s.Ammo));
            }
            else
            {
                DirectGroundState.Message(DirectGroundUiText.T("msg_secondary") + " " + s.Group.Name);
            }
        }

        /// <summary>该弹药格当前是否选中（HUD 背景显示用）。</summary>
        internal static bool IsBarSlotSelected(int idx)
        {
            if (idx < 0 || idx >= BarSlots.Count) return false;
            var s = BarSlots[idx];
            if (s.IsMain)
            {
                if (MainAmmo.Count == 0) return true;
                if (MainAmmoIndex < 0 || MainAmmoIndex >= MainAmmo.Count) return false;
                return SameAmmo(MainAmmo[MainAmmoIndex], s.Ammo);
            }
            if (s.Ammo == null) return false; // 无弹种列表的导弹组格不显示选中
            return SameAmmo(CurrentAmmoOf(s.Group), s.Ammo);
        }

        internal static void SelectAmmo(int idx)
        {
            if (Main == null || idx < 0 || idx >= MainAmmo.Count) return;
            var a = MainAmmo[idx];
            if (a == null) return;
            bool changed = MainAmmoIndex != idx;
            MainAmmoIndex = idx;
            if (!changed) return;
            ApplyAmmoToGroup(Main, a, true);
            DirectGroundState.Message(DirectGroundUiText.T("msg_ammo_switch") + " " + AmmoName(a));
        }

        internal static void SelectAmmo(Ammunition a)
        {
            if (a == null) return;
            for (int i = 0; i < MainAmmo.Count; i++)
                if (ReferenceEquals(MainAmmo[i], a) || SameAmmo(MainAmmo[i], a))
                { SelectAmmo(i); return; }
        }

        private static bool SameAmmo(Ammunition x, Ammunition y)
        {
            return x != null && y != null && x._ap != null && y._ap != null &&
                   x._ap._ammunitionFileName == y._ap._ammunitionFileName;
        }

        /// <summary>把选中弹种应用到武器组（Gun 触发装填；CIWS/发射器直接换 _ammoForEngage）。</summary>
        private static void ApplyAmmoToGroup(WeaponGroup g, Ammunition a, bool reloadGun)
        {
            if (g == null || a == null) return;
            foreach (var ws in g.Members)
            {
                if (ws == null) continue;
                var gun = ws as WeaponSystemGun;
                if (gun != null)
                {
                    gun.SwapEngageRound(a);
                    if (reloadGun)
                    {
                        gun._sharedLoadedAmmoCount = 0;
                        gun.StartReload();
                    }
                    continue;
                }
                var ciws = ws as WeaponSystemCIWS;
                if (ciws != null) { ciws._ammoForEngage = a; continue; }
                var launcher = ws as WeaponSystemLauncher;
                if (launcher != null) launcher._ammoForEngage = a;
            }
        }

        internal static string AmmoName(Ammunition a)
        {
            try { return a != null && a._ap != null ? a._ap._displayedName : "?"; }
            catch { return "?"; }
        }

        internal static int AmmoCount(Ammunition a)
        {
            try
            {
                if (a == null || a._ap == null || DirectGroundState.Host == null) return 0;
                return DirectGroundState.Host.getAmmunitionAmountByName(a._ap._ammunitionFileName);
            }
            catch { return 0; }
        }

        internal static float ReloadProgress(WeaponSystem ws)
        {
            if (ws == null || !ws._isReloading) return 1f;
            float total = ws._vwp != null ? Mathf.Max(0.01f, ws._vwp._magazineReloadTime) : 5f;
            float remain = Mathf.Max(0f, ws._remainingReloadTime);
            return Mathf.Clamp01(1f - remain / total);
        }

        /// <summary>装填剩余秒数（UI 显示用）。</summary>
        internal static float ReloadRemaining(WeaponSystem ws)
        {
            if (ws == null || !ws._isReloading) return 0f;
            return Mathf.Max(0f, ws._remainingReloadTime);
        }

        /// <summary>
        /// 系统是否处于装填状态（含 SharesReloadWith 联动）。
        /// 原版 StartReload 会把共享装填方一起置为 _isReloading；这里再兜底检查联动方，
        /// 覆盖原版内部单独置位（如发射器 updateLoadSystem）没有传播的情况。
        /// </summary>
        internal static bool IsReloadingShared(WeaponSystem ws)
        {
            if (ws == null) return false;
            if (ws._isReloading) return true;
            var vwp = ws._vwp;
            if (vwp == null || vwp._sharesReloadWithSystems == null) return false;
            foreach (var s in vwp._sharesReloadWithSystems)
                if (s != null && !ReferenceEquals(s, ws) && s._isReloading) return true;
            return false;
        }

        /// <summary>该武器组是否装填中（组员自身或 SharesReloadWith 联动方）。</summary>
        internal static bool IsGroupReloading(WeaponGroup g)
        {
            return ReloadingSystemOf(g) != null;
        }

        /// <summary>组内装填中的系统；组员都不在装填但共享联动方在装填时返回联动方（用于 HUD 倒计时）。</summary>
        internal static WeaponSystem ReloadingSystemOf(WeaponGroup g)
        {
            if (g == null) return null;
            foreach (var m in g.Members)
                if (m != null && m._isReloading) return m;
            foreach (var m in g.Members)
            {
                var vwp = m != null ? m._vwp : null;
                if (vwp == null || vwp._sharesReloadWithSystems == null) continue;
                foreach (var s in vwp._sharesReloadWithSystems)
                    if (s != null && s._isReloading) return s;
            }
            return null;
        }

        /// <summary>主武器组里正在装填的系统（Gun/CIWS/导弹发射器都适用，含共享装填）；没有则 null。</summary>
        internal static WeaponSystem MainReloadingSystem()
        {
            return ReloadingSystemOf(Main);
        }

        internal static WeaponSystemGun FirstGunInMain()
        {
            if (Main == null) return null;
            foreach (var m in Main.Members)
            {
                var g = m as WeaponSystemGun;
                if (g != null) return g;
            }
            return null;
        }

        /// <summary>进入操控时把炮塔/高低机直接对准 AIM，避免第一发还停在 rest angle 朝天。</summary>
        internal static void SnapToAim(Vector3 aimDir)
        {
            if (DirectGroundState.Host == null) return;
            aimDir = aimDir.normalized;
            foreach (var g in Groups) SnapGroupTo(g, aimDir);
        }

        /// <summary>把一个武器组瞬间对准指定世界方向（开火前用，消除高低机追赶造成的垂直偏差）。</summary>
        internal static void SnapGroupTo(WeaponGroup g, Vector3 dir)
        {
            if (g == null || g.Rep == null || g.Rep._vwp == null || g.Rep._vwp._mountObject == null) return;
            dir = dir.normalized;
            Transform mount = g.Rep._vwp._mountObject.transform;
            Vector3 flat = new Vector3(dir.x, 0f, dir.z);
            if (flat.sqrMagnitude > 1e-6f)
            {
                try { mount.rotation = Quaternion.LookRotation(flat.normalized, mount.up); } catch { }
            }
            foreach (var ws in g.Members) SnapElevation(ws, dir);
            foreach (var m in g.Members) if (m != null) m._isInRestPosition = false;
        }

        /// <summary>瞬间把一个武器的高低机设到目标方向（逐成员，容器基座=炮架时在父空间算，避免半角反馈）。</summary>
        private static void SnapElevation(WeaponSystem ws, Vector3 dir)
        {
            if (ws == null || ws._vwp == null) return;
            var vwp = ws._vwp;
            Transform elev = ElevationTransformOf(ws);
            if (elev == null) return;
            Transform mount = vwp._mountObject != null ? vwp._mountObject.transform : null;
            Transform refSpace = elev.parent;
            Vector3 local = refSpace != null ? refSpace.InverseTransformDirection(dir) : dir;
            float pitch = ClampArc(vwp, Mathf.Asin(Mathf.Clamp(local.y, -1f, 1f)) * Mathf.Rad2Deg);
            Vector3 e = elev.localEulerAngles;
            if (ReferenceEquals(elev, mount))
            {
                float yaw = Mathf.Atan2(local.x, local.z) * Mathf.Rad2Deg;
                elev.localEulerAngles = new Vector3(-pitch, yaw, e.z);
            }
            else
            {
                elev.localEulerAngles = new Vector3(-pitch, e.y, e.z);
            }
        }

        internal static Vector3 MuzzleOf(WeaponGroup g)
        {
            if (g == null || g.Members.Count == 0) return DirectGroundState.Host != null ? DirectGroundState.Host.transform.position : Vector3.zero;
            Vector3 sum = Vector3.zero; int n = 0;
            foreach (var ws in g.Members)
            {
                var gun = ws as WeaponSystemGun;
                if (gun != null)
                {
                    foreach (var b in gun._barrels)
                    {
                        if (b == null || b._gunObject == null) continue;
                        sum += b._gunObject.transform.TransformPoint(b._spawnPosition); n++;
                    }
                }
                else
                {
                    var ciws = ws as WeaponSystemCIWS;
                    var launcher = ws as WeaponSystemLauncher;
                    if (ciws != null && ciws._ciws != null && ciws._ciws._gunObject != null)
                    {
                        sum += ciws._ciws._gunObject.transform.position; n++;
                    }
                    else if (launcher != null && launcher._containers != null && launcher._containers.Count > 0)
                    {
                        // 发射器：取 Containers（发射单元）的位置，不用 ContainerBase
                        int lc = 0;
                        for (int i = 0; i < launcher._containers.Count; i++)
                        {
                            var c = launcher._containers[i];
                            if (c == null || c._gunObject == null) continue;
                            sum += c._gunObject.transform.position; lc++;
                        }
                        if (lc > 0) n += lc;
                        else if (ws._vwp != null && ws._vwp._mountObject != null) { sum += ws._vwp._mountObject.transform.position; n++; }
                    }
                    else if (ws._vwp != null && ws._vwp._mountObject != null)
                    {
                        sum += ws._vwp._mountObject.transform.position; n++;
                    }
                }
            }
            return n > 0 ? sum / n : DirectGroundState.Host.transform.position;
        }

        internal static Vector3 MainMuzzle { get { return MuzzleOf(Main); } }

        /// <summary>
        /// 开火/炮镜原点：以高低机（Gun）的轴线为准，取炮管长度在高低机 forward 上的投影，
        /// 忽略 Barrel 模型自身的 Y/Z 偏移。这样开火位置严格在高低机中轴上，不再“按 Barrel 模型”偏。
        /// </summary>
        internal static Vector3 FireOriginOf(WeaponGroup g)
        {
            if (g == null) return MainMuzzle;
            Transform elev = ElevationOf(g);
            if (elev == null) return MuzzleOf(g);
            float forwardLen = 0f;
            int n = 0;
            foreach (var ws in g.Members)
            {
                var gun = ws as WeaponSystemGun;
                if (gun != null && gun._barrels != null)
                {
                    foreach (var b in gun._barrels)
                    {
                        if (b == null || b._gunObject == null) continue;
                        Vector3 local = elev.InverseTransformPoint(b._gunObject.transform.TransformPoint(b._spawnPosition));
                        forwardLen += local.z;
                        n++;
                    }
                }
                else
                {
                    var ciws = ws as WeaponSystemCIWS;
                    if (ciws != null && ciws._ciws != null && ciws._ciws._gunObject != null)
                    {
                        Vector3 local = elev.InverseTransformPoint(ciws._ciws._gunObject.transform.position);
                        forwardLen += local.z;
                        n++;
                    }
                }
            }
            if (n == 0) return elev.position;
            return elev.TransformPoint(new Vector3(0f, 0f, forwardLen / n));
        }

        /// <summary>炮镜位置：炮管实际炮口中点（多炮管取中间）；炮口优先用网格测量值。</summary>
        internal static Vector3 SightPositionOf(WeaponGroup g)
        {
            if (g == null) return MainMuzzle;
            Vector3 sum = Vector3.zero;
            int n = 0;
            foreach (var ws in g.Members)
            {
                var gun = ws as WeaponSystemGun;
                if (gun != null && gun._barrels != null)
                {
                    foreach (var b in gun._barrels)
                    {
                        if (b == null || b._gunObject == null) continue;
                        Vector3 local;
                        if (!BarrelMuzzleLocal.TryGetValue(b, out local)) local = b._spawnPosition;
                        sum += b._gunObject.transform.TransformPoint(local);
                        n++;
                    }
                }
                else
                {
                    var ciws = ws as WeaponSystemCIWS;
                    var launcher = ws as WeaponSystemLauncher;
                    if (ciws != null && ciws._ciws != null && ciws._ciws._gunObject != null)
                    {
                        var c = ciws._ciws;
                        Vector3 local;
                        if (!CiwsMuzzleLocal.TryGetValue(c, out local)) local = c._effectPosition;
                        sum += c._gunObject.transform.TransformPoint(local);
                        n++;
                    }
                    else if (launcher != null && launcher._containers != null && launcher._containers.Count > 0)
                    {
                        // 炮镜位置取发射单元（Containers）的中点，而不是 ContainerBase/炮架
                        int lc = 0;
                        for (int i = 0; i < launcher._containers.Count; i++)
                        {
                            var c = launcher._containers[i];
                            if (c == null || c._gunObject == null) continue;
                            sum += c._gunObject.transform.position; lc++;
                        }
                        if (lc > 0) n += lc;
                    }
                }
            }
            if (n > 0) return sum / n;
            return MuzzleOf(g);
        }

        /// <summary>
        /// 发射器两发之间的间隔（原版 FirerateDelay = 60/FireRatePerMinute，以及 SharedLaunchInterval）。
        /// 返回剩余秒数；0 = 可以发射。原版只在 AI 交战链路里检查这两个间隔，
        /// 玩家直控的 mod 发射路径必须自己补上，否则可以瞬间把发射架打空。
        /// </summary>
        internal static float LaunchCooldownRemaining(WeaponSystemLauncher l)
        {
            if (l == null || l._vwp == null) return 0f;
            float remain = 0f;
            try
            {
                double now = GameTime.missionElapsedTime;
                float rpm = l._vwp._fireRatePerMinute;
                if (rpm > 0.01f)
                {
                    float interval = 60f / rpm;
                    remain = Mathf.Max(remain, interval - (float)(now - l._lastLaunchTime));
                }
                var host = l._baseObject;
                string sys = l._vwp._systemName;
                if (host != null && host._sharedLaunchIntervals != null &&
                    !string.IsNullOrEmpty(sys) && host._sharedLaunchIntervals.ContainsKey(sys))
                {
                    float iv = host._sharedLaunchIntervals[sys];
                    double timer = host._sharedLaunchTimers != null && host._sharedLaunchTimers.ContainsKey(sys)
                        ? host._sharedLaunchTimers[sys] : -1000.0;
                    remain = Mathf.Max(remain, iv - (float)(now - timer));
                }
            }
            catch { }
            return Mathf.Max(0f, remain);
        }

        /// <summary>发射成功后刷新该系统的发射计时（原版 engage 链路在 launch 后做）。</summary>
        internal static void NoteLauncherFired(WeaponSystemLauncher l)
        {
            if (l == null) return;
            try
            {
                double now = GameTime.missionElapsedTime;
                l._lastLaunchTime = now;
                var host = l._baseObject;
                string sys = l._vwp != null ? l._vwp._systemName : null;
                if (host != null && host._sharedLaunchTimers != null && host._sharedLaunchIntervals != null &&
                    !string.IsNullOrEmpty(sys) && host._sharedLaunchIntervals.ContainsKey(sys))
                    host._sharedLaunchTimers[sys] = now;
            }
            catch { }
        }

        internal static WeaponGroup GroupOfBarrel(GunBarrel barrel)
        {
            if (barrel == null) return null;
            foreach (var g in Groups)
                foreach (var ws in g.Members)
                {
                    var gun = ws as WeaponSystemGun;
                    if (gun != null && gun._barrels != null && gun._barrels.Contains(barrel)) return g;
                }
            return null;
        }

        internal static Vector3 ForwardOf(WeaponGroup g)
        {
            if (g == null || g.Members.Count == 0)
                return DirectGroundState.Host != null ? DirectGroundState.Host.transform.forward : Vector3.forward;

            // Gun：用炮管 Mesh 的 forward，确保开火方向与玩家看到的炮管完全一致。
            // Gepard 这类 ContainerBase=Gun（炮架）与 Barrel 是不同对象，炮架 forward 不等于炮管。
            var gun = g.Rep as WeaponSystemGun;
            if (gun != null && gun._barrels != null && gun._barrels.Count > 0 &&
                gun._barrels[0] != null && gun._barrels[0]._gunObject != null)
                return gun._barrels[0]._gunObject.transform.forward;

            var ciws = g.Rep as WeaponSystemCIWS;
            if (ciws != null && ciws._ciws != null && ciws._ciws._gunObject != null)
                return ciws._ciws._gunObject.transform.forward;

            Transform elev = ElevationOf(g);
            if (elev != null) return elev.forward;
            if (g.Rep != null && g.Rep._vwp != null && g.Rep._vwp._mountObject != null)
                return g.Rep._vwp._mountObject.transform.forward;
            return DirectGroundState.Host != null ? DirectGroundState.Host.transform.forward : Vector3.forward;
        }

        internal static Transform ElevationOf(WeaponGroup g)
        {
            return g != null && g.Rep != null ? ElevationTransformOf(g.Rep) : null;
        }

        /// <summary>
        /// 单个武器系统真正的“高低机”Transform。
        /// 注意：很多单位（CIWS/部分 MBT）的 ContainerBase 与 Mount 是同一个对象，
        /// 直接在它身上做 yaw+pitch 会把自己的俯仰重复算进目标角，稳定在“一半仰角”。
        /// 这种情形优先改用真正的俯仰子对象（炮管/MG 枪身/发射管）。
        /// </summary>
        internal static Transform ElevationTransformOf(WeaponSystem ws)
        {
            if (ws == null || ws._vwp == null) return null;
            var vwp = ws._vwp;
            Transform mount = vwp._mountObject != null ? vwp._mountObject.transform : null;

            if (vwp._areContainersRotatable)
            {
                Transform cb = vwp._containerBaseObject != null ? vwp._containerBaseObject.transform : null;
                if (cb != null && !ReferenceEquals(cb, mount)) return cb;

                // ContainerBase 就是炮架本体：找同轴上真正的俯仰子对象
                Transform child = FindPitchChild(ws, mount);
                if (child != null) return child;

                if (!vwp._areContainersJoinedTogether && ws._containers != null && ws._containers.Count > 0 &&
                    ws._containers[0] != null && ws._containers[0]._gunObject != null)
                {
                    Transform t = ws._containers[0]._gunObject.transform;
                    if (!ReferenceEquals(t, mount)) return t;
                }
                return cb != null ? cb : mount;
            }

            // 高低机不允许旋转的 Launcher：虚拟高低机跟随 AIM
            if (ws is WeaponSystemLauncher) return VirtualElevation(ws);
            return mount;
        }

        private static Transform FindPitchChild(WeaponSystem ws, Transform mount)
        {
            var gun = ws as WeaponSystemGun;
            if (gun != null && gun._barrels != null)
            {
                for (int i = 0; i < gun._barrels.Count; i++)
                {
                    var b = gun._barrels[i];
                    if (b == null || b._gunObject == null) continue;
                    Transform t = b._gunObject.transform;
                    if (!ReferenceEquals(t, mount)) return t;
                }
            }
            var ciws = ws as WeaponSystemCIWS;
            if (ciws != null && ciws._ciws != null && ciws._ciws._gunObject != null)
            {
                Transform t = ciws._ciws._gunObject.transform;
                if (!ReferenceEquals(t, mount)) return t;
            }
            var launcher = ws as WeaponSystemLauncher;
            if (launcher != null && launcher._containers != null)
            {
                for (int i = 0; i < launcher._containers.Count; i++)
                {
                    var c = launcher._containers[i];
                    if (c == null || c._gunObject == null) continue;
                    Transform t = c._gunObject.transform;
                    if (!ReferenceEquals(t, mount)) return t;
                }
            }
            return null;
        }

        private static Transform VirtualElevation(WeaponSystem ws)
        {
            if (ws == null || ws._vwp == null || ws._vwp._mountObject == null) return null;
            Transform t;
            if (VirtualElev.TryGetValue(ws, out t) && t != null) return t;
            var go = new GameObject("DG_VirtualElev");
            go.transform.SetParent(ws._vwp._mountObject.transform, false);
            go.transform.localPosition = Vector3.zero;
            go.transform.localRotation = Quaternion.identity;
            VirtualElev[ws] = go.transform;
            return go.transform;
        }

        private static float ClampArc(WeaponParameters vwp, float pitch)
        {
            if (vwp != null && vwp._elevationArc != Vector2.zero)
                pitch = Mathf.Clamp(pitch, vwp._elevationArc.x, vwp._elevationArc.y);
            return pitch;
        }

        private static float Norm180(float a)
        {
            a %= 360f;
            if (a > 180f) a -= 360f;
            return a;
        }

        /// <summary>每帧：所有组朝向 AIM；主组按测距做弹道抬高。</summary>
        internal static void AimAll(Vector3 aimDir, Vector3 aimPoint, bool haveSight, float sightMeters)
        {
            if (DirectGroundState.Host == null) return;
            _lastAimDir = aimDir;
            // 默认不做测距弹道抬高：炮口全程平于 AIM（战雷手感）；
            // 想要“测距后自动抬炮”可在面板/配置里开 BallisticElevation。
            bool ballistic = DirectGroundConfig.Loaded.BallisticElevation;
            // 每帧重置密位：只有主武器成功解算才重新赋值，避免换车/无解算时残留旧密位
            LastMil = 0f;
            if (!ballistic) { _lastSolveBranch = "关(炮管与炮镜平行)"; _lastSolveW = 0f; }
            float now = Time.unscaledTime;
            if (now >= _nextRebuild) { _nextRebuild = now + 1.0f; } // 预留：武器损毁重算
            YawedThisFrame.Clear();
            PitchedThisFrame.Clear();

            // Main 优先：共享同一高低机的导弹组不能覆盖主炮的弹道仰角
            _order.Clear();
            if (Main != null) _order.Add(Main);
            foreach (var gg in Groups) if (!ReferenceEquals(gg, Main)) _order.Add(gg);

            // 空中目标（锁定/测距/准星命中）：锁定不能挡弹道抬高，炮管必须按测距抬起来。
            // 有锁定时以锁定目标类型为准（避免残留的“上次测的是飞机”误判地面锁定）。
            bool lockTargetAir = DirectGroundAim.IsAirLike(DirectGroundState.LockTarget);
            bool airTarget = lockTargetAir ||
                             (DirectGroundState.LockTarget == null &&
                              (DirectGroundState.SightOnAir || DirectGroundAim.IsAirLike(DirectGroundAim.AimObject)));

            foreach (var g in _order)
            {
                Vector3 desired = aimDir;
                bool solved = false;
                float tof = 0f, gravity = 0f;
                // 对地锁定：高低机仍跟 AIM（预瞄圈为准），不抢炮塔；
                // 对空：锁定也照常抬炮管（否则只有分划下压、炮管不抬，打不中）
                bool lockBlocksGun = DirectGroundState.LockTarget != null && !airTarget;
                if (ballistic && ReferenceEquals(g, Main) && haveSight && sightMeters > 0.5f && g.Priority <= 1)
                {
                    Vector3 muzzle = MuzzleOf(g);
                    Vector3 p = muzzle + aimDir.normalized * (sightMeters * DirectGroundState.MetersToUnit);
                    Vector3 solvedDir;
                    if (Solve(g, p, out solvedDir, out tof, out gravity))
                    {
                        solved = true;
                        g.SolvedTarget = p;
                        float pitchAim = Mathf.Asin(Mathf.Clamp(aimDir.normalized.y, -1f, 1f)) * Mathf.Rad2Deg;
                        float pitchShot = Mathf.Asin(Mathf.Clamp(solvedDir.normalized.y, -1f, 1f)) * Mathf.Rad2Deg;
                        // 密位即使处于锁定状态也照常解算（炮镜 Y 轴要用）
                        LastMil = (pitchShot - pitchAim) * 17.45f;
                        if (!lockBlocksGun) desired = solvedDir;
                    }
                }
                g.SolvedDir = (solved && !lockBlocksGun) ? desired : Vector3.zero;
                g.SolvedTof = tof;
                g.SolvedGravity = gravity;
                Rotate(g, desired);
            }

            LogAimState(aimDir, haveSight, sightMeters);
        }

        /// <summary>俯仰诊断日志（每 0.5s 一行/组），便于定位“高低机莫名上扬”。</summary>
        private static void LogAimState(Vector3 aimDir, bool haveSight, float sightMeters)
        {
            if (!DirectGroundConfig.Loaded.AimDebugLog) return;
            if (Time.unscaledTime < _nextAimLog) return;
            _nextAimLog = Time.unscaledTime + 0.5f;
            try
            {
                float aimPitch = Mathf.Asin(Mathf.Clamp(aimDir.normalized.y, -1f, 1f)) * Mathf.Rad2Deg;
                foreach (var g in Groups)
                {
                    if (g == null || g.Rep == null || g.Rep._vwp == null) continue;
                    var ws = g.Rep;
                    var vwp = ws._vwp;
                    Transform mount = vwp._mountObject != null ? vwp._mountObject.transform : null;
                    Transform elev = ElevationTransformOf(ws);
                    float elevX = elev != null ? Norm180(elev.localEulerAngles.x) : 0f;
                    float fwdPitch = Mathf.Asin(Mathf.Clamp(ForwardOfMember(ws).normalized.y, -1f, 1f)) * Mathf.Rad2Deg;
                    float mountPitch = mount != null ? Mathf.Asin(Mathf.Clamp(mount.forward.y, -1f, 1f)) * Mathf.Rad2Deg : 0f;
                    float solvedPitch = g.SolvedDir.sqrMagnitude > 1e-6f
                        ? Mathf.Asin(Mathf.Clamp(g.SolvedDir.normalized.y, -1f, 1f)) * Mathf.Rad2Deg : aimPitch;
                    float mountYaw = mount != null ? Mathf.Repeat(mount.eulerAngles.y, 360f) : 0f;
                    Vector3 fwdNow = ForwardOfMember(ws).normalized;
                    float fwdYaw = Mathf.Repeat(Mathf.Atan2(fwdNow.x, fwdNow.z) * Mathf.Rad2Deg + 360f, 360f);
                    bool cyc = DirectGroundLaunchers.IsCycling(ws);
                    bool guiding = false;
                    try
                    {
                        var l = ws as WeaponSystemLauncher;
                        if (l != null && l._vwp != null && l._vwp._waitWhileSensorIsGuiding)
                        {
                            if (l._vwp._associatedSensors != null)
                                foreach (var sen in l._vwp._associatedSensors)
                                    if (sen != null && sen._isGuiding) { guiding = true; break; }
                            if (!guiding && l._launchedWeapons != null)
                                foreach (var w in l._launchedWeapons)
                                    if (w != null && !w.IsDestroyed && w._ap != null && w._ap._midCourseCorrection != null &&
                                        (w._ap._midCourseCorrection.IsWireGuided || w._ap._midCourseCorrection.IsRadioCommand))
                                    { guiding = true; break; }
                        }
                    }
                    catch { }
                    DirectGroundDebug.Info(string.Format(
                        "[俯仰诊断] pri={0} main={1} sys={2} 成员={3} mount={4}(pitch{5:F1}° yaw{6:F0}°) elev={7}(x={8:F1}°) arc=({9:F0},{10:F0}) fwdPitch={11:F1}° fwdYaw={12:F0}° aim={13:F1}°/{14:F0}° 解算={15:F1}°({16} w={17:F2}) sight={18}@{19:F0}m cyc={20} guiding={21} reload={22} state={23}",
                        g.Priority, ReferenceEquals(g, Main) ? "Y" : "N", vwp._systemName, g.Members.Count,
                        mount != null ? mount.name : "-", mountPitch, mountYaw,
                        elev != null ? elev.name : "-", elevX,
                        vwp._elevationArc.x, vwp._elevationArc.y,
                        fwdPitch, fwdYaw,
                        aimPitch, Mathf.Repeat(Mathf.Atan2(aimDir.normalized.x, aimDir.normalized.z) * Mathf.Rad2Deg + 360f, 360f),
                        solvedPitch,
                        _lastSolveBranch, _lastSolveW,
                        haveSight ? "Y" : "N", sightMeters,
                        cyc ? "Y" : "N", guiding ? "Y" : "N",
                        ws._isReloading ? "Y" : "N",
                        (ws as WeaponSystemLauncher) != null ? ((WeaponSystemLauncher)ws)._state.ToString() : "-"));
                }
            }
            catch { }
        }

        private static Vector3 MuzzleOfMember(WeaponSystem ws)
        {
            var gun = ws as WeaponSystemGun;
            if (gun != null && gun._barrels != null)
                foreach (var b in gun._barrels)
                    if (b != null && b._gunObject != null)
                        return b._gunObject.transform.TransformPoint(b._spawnPosition);
            var ciws = ws as WeaponSystemCIWS;
            if (ciws != null && ciws._ciws != null && ciws._ciws._gunObject != null)
                return ciws._ciws._gunObject.transform.position;
            if (ws != null && ws._vwp != null && ws._vwp._mountObject != null)
                return ws._vwp._mountObject.transform.position;
            return DirectGroundState.Host != null ? DirectGroundState.Host.transform.position : Vector3.zero;
        }

        private static Vector3 ForwardOfMember(WeaponSystem ws)
        {
            var gun = ws as WeaponSystemGun;
            if (gun != null && gun._barrels != null)
                foreach (var b in gun._barrels)
                    if (b != null && b._gunObject != null) return b._gunObject.transform.forward;
            var ciws = ws as WeaponSystemCIWS;
            if (ciws != null && ciws._ciws != null && ciws._ciws._gunObject != null)
                return ciws._ciws._gunObject.transform.forward;
            Transform elev = ElevationTransformOf(ws);
            if (elev != null) return elev.forward;
            return ws._vwp != null && ws._vwp._mountObject != null ? ws._vwp._mountObject.transform.forward : Vector3.forward;
        }

        /// <summary>炮塔限界内（用于 Z 锁定）。</summary>
        internal static bool InTurretLimits(Vector3 worldPos)
        {
            if (Main == null || Main.Rep == null || Main.Rep._vwp == null || Main.Rep._vwp._mountObject == null) return false;
            Transform m = Main.Rep._vwp._mountObject.transform;
            Vector3 local = m.InverseTransformDirection(worldPos - m.position);
            float bearing = Mathf.Atan2(local.x, local.z) * Mathf.Rad2Deg;
            float elev = Mathf.Atan2(local.y, Mathf.Sqrt(local.x * local.x + local.z * local.z)) * Mathf.Rad2Deg;
            var vwp = Main.Rep._vwp;
            float minB = vwp._arcBearingMin, maxB = vwp._arcBearingMax;
            if (Mathf.Abs(maxB - minB) > 1f && (bearing < minB || bearing > maxB)) return false;
            if (vwp._elevationArc != Vector2.zero && (elev < vwp._elevationArc.x || elev > vwp._elevationArc.y)) return false;
            return true;
        }

        private static void Rotate(WeaponGroup g, Vector3 dir)
        {
            if (g == null || g.Rep == null || g.Rep._vwp == null) return;
            if (dir.sqrMagnitude < 1e-6f) return;
            dir = dir.normalized;
            var repVwp = g.Rep._vwp;
            Transform mount = repVwp._mountObject != null ? repVwp._mountObject.transform : null;

            // 逐成员驱动高低机：同组多武器可能各有自己的 Gun1/Gun2（石勒喀河）或共用同一个 Gun。
            foreach (var ws in g.Members)
            {
                if (ws == null || ws._vwp == null) continue;
                // 装填/关系统动画期间：炮塔方向机仍然归 AIM（不被原版拖向 rest/load 角），
                // 但高低机/发射架交给动画，避免和装填动画抢同一个 transform。
                bool cycling = DirectGroundLaunchers.IsCycling(ws);
                var vwp = ws._vwp;
                Transform elev = ElevationTransformOf(ws);
                if (elev == null) continue;
                float vSpeed = Mathf.Max(1f, vwp._verticalDegreesPerSecond) * GameTime.deltaTime;
                // 没有可转方向机（无炮架对象或 _isMountRotatable=false）：给一个虚拟方向机，转速固定 100°/s
                bool virtYaw = vwp._mountObject == null || !vwp._isMountRotatable;
                float yawSpeed = (virtYaw ? 100f : Mathf.Max(1f, vwp._horizontalDegreesPerSecond)) * GameTime.deltaTime;

                if (ReferenceEquals(elev, mount) || virtYaw)
                {
                    if (cycling) continue;   // 装填动画期间不动同一个 transform
                    // 同一对象兼作炮架与高低机，或该武器没有方向机：
                    // 在父空间一次性求 yaw+pitch（虚拟方向机转 elev 的本地 Y）。
                    // 若仍以自身空间计算，会把已有俯仰重复算入目标角，稳定在“一半仰角”。
                    if (!PitchedThisFrame.Add(elev)) continue;
                    YawedThisFrame.Add(elev);
                    Transform parent = elev.parent;
                    Vector3 local = parent != null ? parent.InverseTransformDirection(dir) : dir;
                    float pitch = ClampArc(vwp, Mathf.Asin(Mathf.Clamp(local.y, -1f, 1f)) * Mathf.Rad2Deg);
                    float yawGoal = Mathf.Atan2(local.x, local.z) * Mathf.Rad2Deg;
                    Vector3 e0 = elev.localEulerAngles;
                    float nx0 = Mathf.MoveTowardsAngle(Norm180(e0.x), -pitch, vSpeed);
                    float ny0 = Mathf.MoveTowardsAngle(Norm180(e0.y), yawGoal, yawSpeed);
                    elev.localEulerAngles = new Vector3(nx0, ny0, e0.z);
                    ws._isInRestPosition = false;
                    continue;
                }

                // 炮架 yaw：同一架每帧只转一次（多武器组共用炮架时否则会叠加转速）。
                // 直接按游戏 WeaponMount.rotate 的同一套算法转炮架本地 Y，不用 _mount.rotate——
                // 后者在某些发射器（Roland 等）上会被吞异常/不生效，导致炮塔偏在 rest 角拉不动。
                if (mount != null && YawedThisFrame.Add(mount))
                {
                    try
                    {
                        Vector3 flatDir = dir; flatDir.y = 0f;
                        if (flatDir.sqrMagnitude > 1e-8f)
                        {
                            float f = Utils.AngleOffAroundAxis(mount.forward, flatDir.normalized, Vector3.up);
                            if (Mathf.Abs(f) > 1e-5f)
                            {
                                float value = -Mathf.Sign(f) * yawSpeed;
                                value = Mathf.Clamp(value, -Mathf.Abs(f), Mathf.Abs(f));
                                float beforeLocal = mount.localEulerAngles.y;
                                mount.Rotate(0f, value, 0f, Space.Self);
                                if (ReferenceEquals(g, Main) && Time.unscaledTime >= _nextRotLog)
                                {
                                    _nextRotLog = Time.unscaledTime + 0.5f;
                                    Transform par = mount.parent;
                                    DirectGroundDebug.Info(string.Format(
                                        "[炮架诊断] {0} localY {1:F1}->{2:F1} worldY={3:F0} parent={4} parY={5:F1} f={6:F1} 施加={7:F3} dt={8:F3} 转速={9:F0} 转向限界=({10:F0},{11:F0}) 可转={12}",
                                        mount.name, beforeLocal, mount.localEulerAngles.y, mount.eulerAngles.y,
                                        par != null ? par.name : "-", par != null ? par.localEulerAngles.y : 0f,
                                        f, value, GameTime.deltaTime, vwp._horizontalDegreesPerSecond,
                                        vwp._arcBearingMin, vwp._arcBearingMax, vwp._isMountRotatable));
                                }
                            }
                        }
                    }
                    catch (Exception ex) { DirectGroundDebug.Warn("炮架转向异常: " + ex.Message); }
                }

                // 装填/关系统动画期间不抢高低机（动画正在动 Launcher/Container）
                if (cycling) continue;

                if (!PitchedThisFrame.Add(elev)) continue;
                Transform refSpace = elev.parent != null ? elev.parent : mount;
                Vector3 local2 = refSpace != null ? refSpace.InverseTransformDirection(dir) : dir;
                float pitch2 = ClampArc(vwp, Mathf.Asin(Mathf.Clamp(local2.y, -1f, 1f)) * Mathf.Rad2Deg);
                Vector3 e1 = elev.localEulerAngles;
                float nx1 = Mathf.MoveTowardsAngle(Norm180(e1.x), -pitch2, vSpeed);
                elev.localEulerAngles = new Vector3(nx1, e1.y, e1.z);
                ws._isInRestPosition = false;

                // 非联动容器：每个容器单独俯仰（发射架多联装）。
                if (!vwp._areContainersJoinedTogether && ws._containers != null && ws._containers.Count > 0)
                {
                    foreach (var c in ws._containers)
                    {
                        if (c == null || c._gunObject == null) continue;
                        Transform ct = c._gunObject.transform;
                        if (ReferenceEquals(ct, elev) || ReferenceEquals(ct, mount)) continue;
                        if (!PitchedThisFrame.Add(ct)) continue;
                        Transform cp = ct.parent != null ? ct.parent : mount;
                        Vector3 cl = cp != null ? cp.InverseTransformDirection(dir) : dir;
                        float cpitch = ClampArc(vwp, Mathf.Asin(Mathf.Clamp(cl.y, -1f, 1f)) * Mathf.Rad2Deg);
                        Vector3 ce = ct.localEulerAngles;
                        float cnx = Mathf.MoveTowardsAngle(Norm180(ce.x), -cpitch, vSpeed);
                        ct.localEulerAngles = new Vector3(cnx, ce.y, ce.z);
                    }
                }
            }
        }

        /// <summary>
        /// 解算发射方向；Gun 用游戏表/解析弹道，CIWS 用 tracer 重力。
        /// 火控表 TrySolveSurface 只适用于“目标高度差 &lt; 0.15×水平距离”（约 8.5°）的地面目标，
        /// 超过后原写法会突然切换解算器 → 高低机瞬间跳 3~5°。这里按高度差比例在
        /// “火控表（含阻力）”和“精确 3D 弹道（真空+重力）”之间平滑混合，消除跳变。
        /// </summary>
        private static bool Solve(WeaponGroup g, Vector3 target, out Vector3 dir, out float tof, out float gravity)
        {
            dir = Vector3.zero; tof = 0f; gravity = 0f;
            var ws = g.Rep;
            var ap = ws != null && ws._ammoForEngage != null ? ws._ammoForEngage._ap : null;
            if (ap == null) return false;
            Vector3 muzzle = MuzzleOfMember(ws);
            if (g.Priority == 0)
            {
                // 与游戏弹丸完全一致的重力模型（纯抛体，无阻力表）：
                // 这样“炮镜压在目标上”时，炮弹抛物线正好落在目标点。
                var gunRep = g.Rep as WeaponSystemGun;
                float gunG = GunGravity(gunRep);
                if (gunG <= 0.001f) gunG = ap._gravity > 0.001f ? ap._gravity : 0.145982f;
                bool ok = SolveWithGravity(muzzle, target, ap._muzzleVelocityInUnity, gunG,
                    out dir, out tof, out gravity);
                _lastSolveBranch = ok ? "抛体精确" : "抛体失败"; _lastSolveW = 1f;
                return ok;
            }
            else if (g.Priority == 1)
            {
                float gr = 0.145982f * CiwsBallistics.TracerGravityScaleFor(DirectGroundState.Host);
                bool ok = SolveWithGravity(muzzle, target, ap._muzzleVelocityInUnity, gr, out dir, out tof, out gravity);
                _lastSolveBranch = ok ? "tracer精确" : "tracer失败"; _lastSolveW = 1f;
                return ok;
            }
            return false;
        }

        /// <summary>与 ComputeDirectImpact 完全一致的简化弹道解（只含重力，无弹表），供预瞄圈使用。</summary>
        private static bool SolvePhysical(WeaponGroup g, Vector3 target, out Vector3 dir, out float tof, out float gravity)
        {
            dir = Vector3.zero; tof = 0f; gravity = 0f;
            var ammo = CurrentAmmo;
            var ap = ammo != null ? ammo._ap : null;
            if (ap == null) return false;
            float v = ap._muzzleVelocityInUnity > 1f ? ap._muzzleVelocityInUnity : 800f;
            gravity = g != null && g.Priority == 0 ? GunGravity(FirstGunInMain())
                      : 0.145982f * CiwsBallistics.TracerGravityScaleFor(DirectGroundState.Host);
            if (gravity <= 0.01f) gravity = 9.81f;
            return SolveWithGravity(MuzzleOf(g), target, v, gravity, out dir, out tof, out gravity);
        }

        private static bool SolveWithGravity(Vector3 origin, Vector3 target, float v, float g, out Vector3 dir, out float tof, out float gravity)
        {
            dir = Vector3.zero; tof = 0f; gravity = g;
            Vector3 d = target - origin;
            Vector3 flat = new Vector3(d.x, 0f, d.z);
            float L = flat.magnitude;
            if (v <= 0.01f || L < 0.01f) return false;
            float v2 = v * v;
            float disc = v2 * v2 - g * (g * L * L + 2f * d.y * v2);
            if (disc < 0f) return false;
            float angle = Mathf.Atan2(v2 - Mathf.Sqrt(disc), g * L);
            dir = (flat.normalized * Mathf.Cos(angle) + Vector3.up * Mathf.Sin(angle)).normalized;
            tof = L / (Mathf.Cos(angle) * v);
            return true;
        }

        internal static void TickFire(bool primaryHeld, bool secondaryHeld)
        {
            PrimaryFiringNow = primaryHeld && Main != null && Main.Priority <= 1 && DirectGroundState.SightRangeMeters >= 0f;
            if (primaryHeld && !_prevPrimary) DirectGroundDebug.Info("主武器开火");
            if (Main != null && Main.Priority <= 1)
                FireGroup(Main, primaryHeld);

            // 副武器开火：所有非导弹副武器组同时开火/停火（不再切组）
            SecondaryFiringNow = secondaryHeld;
            foreach (var g in Secondary)
            {
                if (g == null || g.Priority > 1) continue;
                FireGroup(g, secondaryHeld);
            }

            _prevPrimary = primaryHeld;
            _prevSecondary = secondaryHeld;
        }

        /// <summary>当前副武器组（只含非导弹的 Gun/CIWS；导弹由数字键选弹种、R 发射）。</summary>
        internal static WeaponGroup CurrentSecondary()
        {
            if (Secondary.Count == 0) return null;
            int i = ((DirectGroundState.SecondaryIndex % Secondary.Count) + Secondary.Count) % Secondary.Count;
            var g = Secondary[i];
            return g != null && g.Priority <= 1 ? g : null;
        }

        /// <summary>是否有非导弹副武器（HUD 提示用）。</summary>
        internal static bool HasNonMissileSecondary
        {
            get
            {
                foreach (var g in Secondary)
                    if (g != null && g.Priority <= 1) return true;
                return false;
            }
        }

        /// <summary>初始副武器索引：优先指向第一个非导弹副武器组。</summary>
        internal static int InitialSecondaryIndex()
        {
            for (int i = 0; i < Secondary.Count; i++)
                if (Secondary[i] != null && Secondary[i].Priority <= 1) return i;
            return 0;
        }

        /// <summary>V 键：只在非导弹副武器（Gun/CIWS）之间循环。</summary>
        internal static void CycleSecondary()
        {
            if (Secondary.Count == 0) { DirectGroundState.Message(DirectGroundUiText.T("msg_no_secondary")); return; }
            int n = Secondary.Count;
            int start = ((DirectGroundState.SecondaryIndex % n) + n) % n;
            for (int k = 1; k <= n; k++)
            {
                int i = ((start + k) % n + n) % n;
                var g = Secondary[i];
                if (g != null && g.Priority <= 1)
                {
                    DirectGroundState.SecondaryIndex = i;
                    DirectGroundState.Message(DirectGroundUiText.T("msg_secondary") + " " + g.Name);
                    return;
                }
            }
            DirectGroundState.Message(DirectGroundUiText.T("msg_no_secondary"));
        }

        private static void FireGroup(WeaponGroup g, bool held)
        {
            bool anyGun = false, anyCiws = false;
            foreach (var ws in g.Members)
            {
                if (ws is WeaponSystemGun) anyGun = true;
                else if (ws is WeaponSystemCIWS) anyCiws = true;
            }

            // 炮弹必须沿“炮管实际指向”飞出：炮管受俯仰界限制约（或还在追赶 AIM）时，
            // 若仍用未限幅的解算/AIM 方向，炮弹会飞出炮管之上/之下（“到达界限自行抬高”）。
            Vector3 barrelFwd = ForwardOf(g);
            Vector3 fireDir = barrelFwd.sqrMagnitude > 1e-6f
                ? barrelFwd.normalized
                : (g.SolvedDir.sqrMagnitude > 1e-6f ? g.SolvedDir : DirectGroundAim.AimDir);

            if (anyGun)
            {
                if (!held) return;
                foreach (var ws in g.Members)
                {
                    var gun = ws as WeaponSystemGun;
                    if (gun == null) continue;
                    if (gun._ammoForEngage == null) continue;
                    // SharesReloadWith：装填机构被任一共享方占用时不能开火（原版 AI 也按 _isReloading 拦截）
                    if (IsReloadingShared(gun)) continue;
                    // 逐炮用“该炮管实际 forward”开火（多联装时各炮管可能有独立机构）
                    Vector3 dir = ForwardOfMember(gun);
                    if (dir.sqrMagnitude < 1e-6f) dir = fireDir;
                    else dir = dir.normalized;
                    float gravity = GunGravity(gun);
                    // 纯抛体：落点设在炮口、tof 设极小 → 游戏弹丸第一帧进入自由飞行分支，
                    // 之后完全按 初速×炮管方向 + 重力 运动，不再受 AIM/落点插值影响。
                    Vector3 muzzle = MuzzleOfMember(gun);
                    // 原版 CEP 只偏移落点，自由抛体不吃这套；这里折算成发射角的二维正态随机偏移。
                    dir = ApplyCepDispersion(gun, dir);
                    const float freeFlightTof = 0.005f;
                    var ap = gun._ammoForEngage._ap;
                    bool timed = IsTimedFuze(ap);
                    float timedDist = 0f, timedTof = 0f;
                    string timedSrc = "";
                    if (timed) TimedFuzeSolve(ap, muzzle, out timedDist, out timedTof, out timedSrc);
                    if (Time.unscaledTime >= _nextFireLog)
                    {
                        _nextFireLog = Time.unscaledTime + 1f;
                        Transform el = ElevationOf(g);
                        DirectGroundDebug.Info("开火方向(" + (timed ? "定时引信" : "自由抛体") + "): dir=" + dir.ToString("F3") +
                            " elevX=" + (el != null ? el.localEulerAngles.x.ToString("F1") : "?") +
                            " gravity=" + gravity.ToString("0.0") +
                            " v=" + (ap != null ? ap._muzzleVelocityInUnity.ToString("0.0") : "?") +
                            " fuze=" + (ap != null ? ap._fuzeType.ToString() : "?") +
                            (_lastCepMrad > 0f ? " cep=σ" + _lastCepMrad.ToString("0.00") + "mrad" : "") +
                            (timed ? " 引信距离=" + timedDist.ToString("0") + "m 引信时间=" + timedTof.ToString("0.000") + "s 来源=" + timedSrc : ""));
                    }
                    // 所有炮弹都走自由抛体（落点=炮口、极小 tof）；
                    // 定时引信弹不参与原版引信/落点逻辑，由 mod 在引信时间点主动引爆。
                    SetGunSolution(gun, dir, freeFlightTof, gravity, muzzle);
                    SafeGunFire(gun);
                }
            }
            if (anyCiws)
            {
                ObjectBase aimTgt = DirectGroundState.AimHit ? DirectGroundAim.AimObject : null;
                foreach (var ws in g.Members)
                {
                    var ciws = ws as WeaponSystemCIWS;
                    if (ciws == null) continue;
                    if (held)
                    {
                        if (ciws._ammoForEngage == null) continue;
                        // 弹药打空/装填中（含 SharesReloadWith 联动）：停火并停止炮口火光（不再 replay）
                        if (ciws._isEmpty || IsReloadingShared(ciws))
                        {
                            if (ciws._isFiring) ciws.StopFire();
                            continue;
                        }
                        bool targetChanged = !ReferenceEquals(ciws._currentClosestTarget, aimTgt);
                        if (ciws._isFiring && targetChanged) ciws.StopFire();
                        if (!ciws._isFiring)
                        {
                            try { ciws.openSystem(); } catch { }
                            ciws._currentClosestTarget = aimTgt;
                            ciws.StartFire();
                        }
                        else
                        {
                            ciws._currentClosestTarget = aimTgt;
                        }
                        // 抑制 burst 结束（保持连续射击）
                        if (ciws._isFiring) ciws._fireStartTime = GameTime.missionElapsedTime;
                        // 持续按住：炮口特效播完就再播，避免只闪一次
                        ReplayCiwsMuzzle(ciws._ciws);
                        // 飞控移植：只保留曳光实体碰撞结算，压掉原版概率命中模型（否则会“没打中也掉血”）
                        SuppressVanillaCiwsHitScan(ciws);
                        if (Time.unscaledTime >= _nextCiwsLog)
                        {
                            _nextCiwsLog = Time.unscaledTime + 1f;
                            try
                            {
                                var hh = DirectGroundState.Host;
                                int ammo = ciws._ammoForEngage != null
                                    ? ciws.getLoadedAmmoCount(ciws._ammoForEngage._ap._ammunitionFileName) : -1;
                                DirectGroundDebug.Info("[CIWS诊断] " + ciws._vwp._systemName +
                                    " isFiring=" + ciws._isFiring + " ammo=" + ammo +
                                    " speed=" + (hh != null ? hh._velocityInKnots.ToString("0.0") : "?") +
                                    " maxVel=" + ciws._vwp._maxVelocityForLandUnitKn.ToString("0") +
                                    " inoperable=" + (ciws.Inoperable != null ? ciws.Inoperable.Value.ToString() : "?"));
                            }
                            catch { }
                        }
                    }
                    else if (ciws._isFiring)
                    {
                        ciws.StopFire();
                    }
                }
            }
        }

        /// <summary>CIWS 对地面/水面/潜艇单位的直接伤害（补充原版只结算空中目标的缺口）。</summary>
        private static void ApplyCiwsGroundDamage(WeaponSystemCIWS ciws, ObjectBase target)
        {
            if (ciws == null || target == null || target.IsDestroyed) return;
            var host = DirectGroundState.Host;
            if (host == null || ReferenceEquals(target, host)) return;
            bool groundUnit = false;
            try { groundUnit = target is LandUnit || target is Vessel || target is Submarine; } catch { }
            if (!groundUnit) return;
            float dt = Time.deltaTime;
            if (dt <= 0f) return;

            float rpm = ciws._vwp != null ? Mathf.Max(60f, ciws._vwp._fireRatePerMinute) : 1200f;
            float power = 1f;
            try
            {
                if (ciws._ammoForEngage != null && ciws._ammoForEngage._ap != null)
                    power = Mathf.Max(0.2f, ciws._ammoForEngage._ap._warheadPower);
            }
            catch { }
            float perRound = Mathf.Max(0.02f, power * 0.08f);
            float dmg = rpm / 60f * dt * perRound;

            List<BaseSystem> systems = null;
            try
            {
                Collider hc = DirectGroundAim.AimCollider;
                if (hc != null && target._colliderToSystemDictionary != null)
                    target._colliderToSystemDictionary.TryGetValue(hc.transform.name, out systems);
            }
            catch { }
            if (systems == null || systems.Count == 0)
            {
                try
                {
                    if (target._colliderToSystemDictionary != null)
                        foreach (var kv in target._colliderToSystemDictionary)
                            if (kv.Value != null && kv.Value.Count > 0) { systems = kv.Value; break; }
                }
                catch { }
            }
            if (systems == null || systems.Count == 0) return;
            float share = dmg / Mathf.Max(1, systems.Count);
            for (int i = 0; i < systems.Count; i++)
            {
                var s = systems[i];
                if (s == null || s.IsDestroyed) continue;
                try { s.AddDamage(share); } catch { }
            }
        }

        private static readonly Dictionary<string, bool> TimedAmmoCache = new Dictionary<string, bool>();

        private static bool IsProximityFuze(AmmunitionParameters ap)
        {
            if (ap == null) return false;
            if (ap._fuzeType != AmmunitionParameters.FuzeType.Proximity &&
                ap._fuzeType != AmmunitionParameters.FuzeType.GatedProximity) return false;
            return ap._fuzeProximityDistance > 1e-5f;
        }

        private static bool IsTimedFuze(AmmunitionParameters ap)
        {
            if (ap == null) return false;
            if (ap._fuzeType == AmmunitionParameters.FuzeType.Timed) return true;
            // 部分 mod 把 FuzeMode 写成 "Time"（引擎枚举是 Timed，解析失败会退回 Proximity），
            // 这里再按弹药 ini 原文识别一次，保证这类时间引信弹也能装订。
            string name = ap._ammunitionFileName;
            if (string.IsNullOrEmpty(name)) return false;
            bool timed;
            if (TimedAmmoCache.TryGetValue(name, out timed)) return timed;
            timed = false;
            try
            {
                var ini = Utils.openIniFile("/ammunition", "/" + name + ".ini", logErrors: false);
                if (ini != null)
                {
                    Dictionary<string, string> sec;
                    string mode = null;
                    if (ini.Data != null && ini.Data.TryGetValue("WarheadData", out sec) &&
                        sec != null && sec.TryGetValue("FuzeMode", out mode) && mode != null)
                        mode = mode.Trim();
                    timed = !string.IsNullOrEmpty(mode) &&
                        (mode.Equals("Time", StringComparison.OrdinalIgnoreCase) ||
                         mode.Equals("Timed", StringComparison.OrdinalIgnoreCase));
                }
            }
            catch { timed = false; }
            TimedAmmoCache[name] = timed;
            return timed;
        }

        private static float _lastCepMrad;

        /// <summary>
        /// 炮弹 CEP：发射角随机偏移，偏移【方位角】与【偏移量】分开采样。
        /// 原版落点偏差 σ(距离) = CEPModifier × CEP × 距离 / 最大射程 / 1.1774（CEP=50% 落点半径），
        /// 折算成角度 σ_angle = CEPModifier × CEP / 最大射程 / 1.1774（弧度，与射击距离无关）。
        /// 每发：偏移量 = |正态(0,σ)|，偏移方位角 = [0,2π) 均匀，然后落在垂直于射向的平面里。
        /// </summary>
        private static Vector3 ApplyCepDispersion(WeaponSystemGun gun, Vector3 dir)
        {
            _lastCepMrad = 0f;
            try
            {
                var ap = gun != null && gun._ammoForEngage != null ? gun._ammoForEngage._ap : null;
                if (ap == null || ap._circularErrorProbable <= 0f) return dir;
                float maxRangeU = Mathf.Max(ap._launchRangesInUnity.y, 1f);
                if (maxRangeU <= 1f) return dir;
                float cepMod = gun._cepModifier > 0f ? gun._cepModifier : 1f;
                float sigmaRad = cepMod * ap._circularErrorProbable / maxRangeU / 1.1774f;
                if (sigmaRad <= 0f) return dir;

                // 偏移量（角度）服从正态；偏移方位角均匀
                float mag = Mathf.Abs(GunBallistics.Gauss()) * sigmaRad;
                float az = (float)Globals._rnd.NextDouble() * Mathf.PI * 2f;
                _lastCepMrad = sigmaRad * 1000f;

                Vector3 right = Vector3.Cross(Vector3.up, dir);
                if (right.sqrMagnitude < 1e-8f) right = Vector3.right;
                right.Normalize();
                Vector3 upPlane = Vector3.Cross(dir, right).normalized;

                float t = Mathf.Tan(mag);
                Vector3 tilted = dir + right * (t * Mathf.Cos(az)) + upPlane * (t * Mathf.Sin(az));
                return tilted.sqrMagnitude > 1e-8f ? tilted.normalized : dir;
            }
            catch { return dir; }
        }

        /// <summary>
        /// 定时引信装订：
        /// ① 有 Z 锁定目标 → 取目标预测点（速度迭代）的交汇时间，不设距离下限；
        /// ② 无锁定 → 用激光测距距离（密位），最小 300m。
        /// </summary>
        private static void TimedFuzeSolve(AmmunitionParameters ap, Vector3 muzzle,
            out float distanceMeters, out float seconds, out string source)
        {
            distanceMeters = 0f; seconds = 0f; source = "最小300m";
            float vMps = ap != null ? ap._muzzleVelocityInMeterPerSecond : 0f;
            float vU = ap != null ? ap._muzzleVelocityInUnity : 0f;
            if (vMps < 1f && vU > 1f) vMps = vU * DirectGroundState.UnitToMeters;
            if (vU < 1e-4f && vMps > 1f) vU = vMps * DirectGroundState.MetersToUnit;
            if (vU < 1e-4f) vU = 800f * DirectGroundState.MetersToUnit;

            // ① 锁定目标：预测点交汇
            var t = DirectGroundState.LockTarget;
            if (t != null && !t.IsDestroyed)
            {
                try
                {
                    Vector3 tp = t.transform.position;
                    Vector3 tv = t._velocityVecInUnity;
                    float tt = 0f;
                    for (int i = 0; i < 6; i++)
                    {
                        Vector3 ip = tp + tv * tt;
                        tt = Vector3.Distance(ip, muzzle) / vU;
                    }
                    distanceMeters = Vector3.Distance(tp + tv * tt, muzzle) * DirectGroundState.UnitToMeters;
                    seconds = Mathf.Clamp(tt, 0.005f, 60f);
                    source = "锁定";
                    return;
                }
                catch { }
            }

            // ② 无锁定：测距距离（密位），最小 300m
            bool ranged = DirectGroundState.HasSight && DirectGroundState.SightRangeMeters > 0f;
            float meters = ranged ? DirectGroundState.SightRangeMeters : 0f;
            if (meters < 300f) meters = 300f;
            distanceMeters = meters;
            seconds = vMps > 1f
                ? meters / vMps
                : meters * DirectGroundState.MetersToUnit / vU;
            seconds = Mathf.Clamp(seconds, 0.005f, 60f);
            source = ranged ? "测距" : "最小300m";
        }

        private static void SetGunSolution(WeaponSystemGun gun, Vector3 dir, float tof, float gravity, Vector3 impact)
        {
            try
            {
                gun._solutionVector = dir.normalized;
                if (gravity <= 0f) gravity = GunGravity(gun);
                if (gravity > 0f) gun._solutionGravity = gravity;
                // 注意：自由抛体方案需要保留极小 tof（0.005），不能再钳到 30s——
                // 否则弹丸会一直停在“Lerp 到炮口落点”的第一段（悬停不动）。
                if (tof <= 0f || float.IsNaN(tof)) tof = 0.005f;
                gun._projectileToTargetTime = tof;
                gun._projectileAimGeoPosition = new GeoPosition(impact);
            }
            catch { }
        }

        private static float GunGravity(WeaponSystemGun gun)
        {
            try
            {
                if (gun != null && gun._ammoForEngage != null && gun._ammoForEngage._ap != null)
                {
                    var table = GunBallistics.GetTable(gun._ammoForEngage._ap);
                    float g = table != null ? table._gravity : gun._ammoForEngage._ap._gravity;
                    return g > 0f ? g : 9.81f;
                }
            }
            catch { }
            return 9.81f;
        }

        /// <summary>
        /// 未测距时：按炮口实际方向/弹速/重力积分弹道，求与地形/海面的真实交点，
        /// 用作 Projectile 的落点/飞行时间；不强制着弹点等于准星。
        /// </summary>
        private static Vector3 ComputeDirectImpact(WeaponGroup g, WeaponSystemGun gun, Vector3 dir, float gravity, out float tof)
        {
            tof = 0f;
            // 恢复最开始：开火原点取实际 Barrel 炮口（TransformPoint(SpawnPosition)）
            Vector3 muzzle = DirectGroundState.Host != null ? DirectGroundState.Host.transform.position : Vector3.zero;
            try
            {
                if (gun != null && gun._barrels != null && gun._barrels.Count > 0 &&
                    gun._barrels[0] != null && gun._barrels[0]._gunObject != null)
                    muzzle = gun._barrels[0]._gunObject.transform.TransformPoint(gun._barrels[0]._spawnPosition);
            }
            catch { }
            var ap = gun != null && gun._ammoForEngage != null ? gun._ammoForEngage._ap : null;
            float v = ap != null && ap._muzzleVelocityInUnity > 1f ? ap._muzzleVelocityInUnity : 800f;
            float gr = gravity > 0f ? gravity : 9.81f;
            dir = dir.sqrMagnitude > 1e-6f ? dir.normalized : Vector3.forward;
            Vector3 flat = new Vector3(dir.x, 0f, dir.z);
            Vector3 flatN = flat.sqrMagnitude > 1e-6f ? flat.normalized : Vector3.forward;
            float flatSpeed = v * flat.magnitude;
            float maxRange = ap != null && ap._launchRangesInUnity.y > 10f ? ap._launchRangesInUnity.y : 8000f * DirectGroundState.MetersToUnit;
            float maxT = Mathf.Clamp(maxRange / Mathf.Max(1f, v), 1f, 60f);
            const float dt = 0.05f;
            Vector3 prev = muzzle;
            float prevT = 0f;
            for (float t = dt; t <= maxT; t += dt)
            {
                Vector3 p = muzzle + flatN * (flatSpeed * t);
                p.y = muzzle.y + v * dir.y * t - 0.5f * gr * t * t;
                float h = 0f;
                try { h = TerrainUtils.GetHeightAt(new GeoPosition(p)); } catch { h = 0f; }
                float ground = Mathf.Max(0f, h);
                if (p.y <= ground || p.y < 0f)
                {
                    // 在上一段内线性插值到地表
                    float y0 = prev.y - Mathf.Max(0f, SafeHeight(prev));
                    float y1 = p.y - ground;
                    float f = (Mathf.Abs(y0 - y1) > 1e-4f) ? Mathf.Clamp01(y0 / (y0 - y1)) : 1f;
                    Vector3 hit = Vector3.Lerp(prev, p, f);
                    hit.y = Mathf.Max(0f, Mathf.Lerp(Mathf.Max(0f, SafeHeight(prev)), ground, f));
                    tof = Mathf.Lerp(prevT, t, f);
                    return hit;
                }
                prev = p;
                prevT = t;
            }
            tof = maxT;
            return muzzle + flatN * (flatSpeed * maxT) + Vector3.up * Mathf.Max(0f, muzzle.y + v * dir.y * maxT - 0.5f * gr * maxT * maxT);
        }

        /// <summary>
        /// 预瞄圈：计算“炮管应该指向哪里”的发射方向。
        /// 1) 用目标速度迭代求交会点；2) 对交会点做弹道解算；3) 沿发射方向取一个显示点。
        /// 玩家把炮管指向该圈开火，炮弹落在交会点。
        /// </summary>
        internal static bool TryGetAimSolution(ObjectBase target, out Vector3 circleWorld, out Vector3 interceptWorld)
        {
            circleWorld = Vector3.zero; interceptWorld = Vector3.zero;
            var g = Main;
            if (g == null || target == null || DirectGroundState.Host == null) return false;
            var ammo = CurrentAmmo;
            var ap = ammo != null ? ammo._ap : null;
            if (ap == null) return false;
            Vector3 muzzle = MuzzleOf(g);
            Vector3 tp = target.transform.position;
            Vector3 tv = target._velocityVecInUnity;
            Vector3 aim = tp;
            Vector3 dir = Vector3.zero;
            float tof = 0f, gravity = 0f;
            // 用弹道飞行时间迭代交会点（含重力），而不是直线距离/速度
            for (int i = 0; i < 6; i++)
            {
                if (!SolvePhysical(g, aim, out dir, out tof, out gravity)) return false;
                Vector3 next = tp + tv * Mathf.Max(0f, tof);
                if ((next - aim).sqrMagnitude < 0.0001f) { aim = next; break; }
                aim = next;
            }
            if (!SolvePhysical(g, aim, out dir, out tof, out gravity)) return false;
            interceptWorld = aim;
            // 预瞄圈按“从相机看出去的方向”画；玩家把准星对到圈上时 AimDir 正好等于发射方向
            Camera cam = DirectGroundCamera.MainCam;
            Vector3 origin = cam != null ? cam.transform.position : muzzle;
            float dist = Mathf.Max(100f * DirectGroundState.MetersToUnit,
                Vector3.Distance(muzzle, aim));
            circleWorld = origin + dir.normalized * dist;
            return true;
        }

        /// <summary>交汇点是否在主武器（机炮/CIWS）直线射程内（射程取弹药 MaxRangeRough，回退静态射程）。</summary>
        internal static bool InGunRange(Vector3 worldPoint)
        {
            var g = Main;
            if (g == null) return false;
            var ammo = CurrentAmmo;
            var ap = ammo != null ? ammo._ap : null;
            if (ap == null) return true;
            float maxU = 0f;
            try { maxU = ap.MaxRangeRough(DirectGroundState.Host); } catch { }
            if (maxU <= 0.01f) maxU = ap._launchRangesInUnity.y;
            if (maxU <= 0.01f) return true; // 没有射程数据时不限制
            return Vector3.Distance(MuzzleOf(g), worldPoint) <= maxU;
        }

        /// <summary>锁定预瞄圈：按当前主武器实际指向/弹速/重力推算到目标水平距离处的物理落点。</summary>
        internal static bool TryPredictImpactAtRange(Vector3 targetWorld, out Vector3 impact)
        {
            impact = Vector3.zero;
            var g = Main;
            if (g == null || DirectGroundState.Host == null) return false;
            var ammo = CurrentAmmo;
            var ap = ammo != null ? ammo._ap : null;
            if (ap == null) return false;
            Vector3 muzzle = MuzzleOf(g);
            Vector3 dir = ForwardOf(g).normalized;
            float v = ap._muzzleVelocityInUnity > 1f ? ap._muzzleVelocityInUnity : 800f;
            float gravity = g.Priority == 0 ? GunGravity(FirstGunInMain()) : 0.145982f * CiwsBallistics.TracerGravityScaleFor(DirectGroundState.Host);
            if (gravity <= 0.01f) gravity = 9.81f;
            Vector3 flat = new Vector3(dir.x, 0f, dir.z);
            Vector3 flatN = flat.sqrMagnitude > 1e-6f ? flat.normalized : Vector3.forward;
            float flatSpeed = v * flat.magnitude;
            float targetFlat = new Vector3(targetWorld.x - muzzle.x, 0f, targetWorld.z - muzzle.z).magnitude;
            if (targetFlat < 0.1f) { impact = targetWorld; return true; }
            const float dt = 0.03f;
            float maxT = 60f;
            Vector3 prev = muzzle;
            for (float t = dt; t <= maxT; t += dt)
            {
                Vector3 p = muzzle + flatN * (flatSpeed * t);
                p.y = muzzle.y + v * dir.y * t - 0.5f * gravity * t * t;
                float flatDist = new Vector3(p.x - muzzle.x, 0f, p.z - muzzle.z).magnitude;
                if (flatDist >= targetFlat)
                {
                    float prevFlat = new Vector3(prev.x - muzzle.x, 0f, prev.z - muzzle.z).magnitude;
                    float f = Mathf.Clamp01((targetFlat - prevFlat) / Mathf.Max(0.0001f, flatDist - prevFlat));
                    impact = Vector3.Lerp(prev, p, f);
                    return true;
                }
                prev = p;
            }
            return false;
        }

        private static float SafeHeight(Vector3 p)
        {
            try { return TerrainUtils.GetHeightAt(new GeoPosition(p)); }
            catch { return 0f; }
        }

        private static readonly FieldInfo _dmGunsDeviation = AccessTools.Field(AccessTools.TypeByName("SeaPower.DM"), "_gunsDeviation");

        private static void SafeGunFire(WeaponSystemGun gun)
        {
            bool old = false; bool changed = false;
            try
            {
                if (_dmGunsDeviation != null)
                {
                    old = (bool)_dmGunsDeviation.GetValue(null);
                    if (old) { _dmGunsDeviation.SetValue(null, false); changed = true; }
                }
            }
            catch { }
            try { gun.fire(); }
            catch (Exception e) { DirectGroundDebug.Warn("gun.fire 异常: " + e.Message); }
            finally
            {
                if (changed)
                {
                    try { _dmGunsDeviation.SetValue(null, old); } catch { }
                }
            }
        }

        /// <summary>CIWS 炮口特效：持续开火时 Play 一次性的炮口粒子，避免按住只闪一次。</summary>
        private static void ReplayCiwsMuzzle(CIWS ciws)
        {
            if (ciws == null) return;
            try
            {
                // 不要每帧检查：0.1s 一次已足够让一次性炮口特效接上
                float now = Time.unscaledTime;
                float next;
                if (CiwsMuzzleNext.TryGetValue(ciws, out next) && now < next) return;
                CiwsMuzzleNext[ciws] = now + 0.1f;

                ParticleSystem[] pss;
                if (!CiwsMuzzlePs.TryGetValue(ciws, out pss) || pss == null)
                {
                    pss = ciws._tracers != null ? ciws._tracers.GetComponentsInChildren<ParticleSystem>(true) : null;
                    CiwsMuzzlePs[ciws] = pss;
                    if (pss != null)
                    {
                        string names = "";
                        for (int i = 0; i < pss.Length; i++)
                        {
                            var p = pss[i];
                            if (p == null) continue;
                            names += " " + p.name + "(" + (p.main.loop ? "loop" : "once") + "," + p.main.duration.ToString("0.0") + "s)";
                        }
                        DirectGroundDebug.Info("[CIWS特效] " + (ciws._tracers != null ? ciws._tracers.name : "?") +
                            " 粒子系统 " + pss.Length + ":" + names);
                    }
                }
                if (pss != null)
                {
                    for (int i = 0; i < pss.Length; i++)
                        if (pss[i] != null && !pss[i].isPlaying) pss[i].Play();
                }
            }
            catch { }
        }

        internal static void StopAll()
        {
            PrimaryFiringNow = false;
            CiwsMuzzlePs.Clear();
            CiwsMuzzleNext.Clear();
            foreach (var g in Groups)
                foreach (var ws in g.Members)
                {
                    var c = ws as WeaponSystemCIWS;
                    if (c != null && c._isFiring) { try { c.StopFire(); } catch { } }
                }
            DirectGroundLaunchers.Reset();
            MainAmmo.Clear();
        }

        internal static bool AnyBoundSensors()
        {
            foreach (var g in Groups) if (g.HasSensors) return true;
            return false;
        }

        /// <summary>本车是否有 Gun / CIWS 武器组（用于开放 4km 光电 Z 锁定）。</summary>
        internal static bool HasGunOrCiws
        {
            get
            {
                foreach (var g in Groups)
                    if (g != null && g.Priority <= 1) return true;
                return false;
            }
        }

        // ---------------- 炮口网格测量 ----------------

        /// <summary>
        /// 进入操控时测一次：用炮管 Mesh 包围盒沿炮管 forward 的最前缘，
        /// 把 SpawnPosition / EffectPosition 中的“较前点”推到网格前缘，得到视觉炮口。
        /// 只在差值合理（0.05~60m）时采用，避免把整船/炮塔网格误当炮管。
        /// </summary>
        private static void MeasureMuzzles()
        {
            try
            {
                foreach (var g in Groups)
                {
                    if (g == null) continue;
                    foreach (var ws in g.Members)
                    {
                        var gun = ws as WeaponSystemGun;
                        if (gun != null && gun._barrels != null)
                        {
                            foreach (var b in gun._barrels)
                            {
                                if (b == null || b._gunObject == null) continue;
                                // 取 SpawnPosition / EffectPosition 中更靠前的一个作为基点（横向偏移也取它）
                                Vector3 baseLocal = b._spawnPosition;
                                if (Vector3.Dot(b._effectPosition, Vector3.forward) >
                                    Vector3.Dot(baseLocal, Vector3.forward))
                                    baseLocal = b._effectPosition;
                                BarrelMuzzleLocal[b] = MeasureMuzzleLocal(
                                    b._gunObject, baseLocal, g.Name + "/" + b._gunObject.name);
                            }
                        }
                        var ciws = ws as WeaponSystemCIWS;
                        if (ciws != null && ciws._ciws != null && ciws._ciws._gunObject != null)
                        {
                            var c = ciws._ciws;
                            Vector3 baseLocal = c._effectPosition;
                            CiwsMuzzleLocal[c] = MeasureMuzzleLocal(
                                c._gunObject, baseLocal, g.Name + "/" + c._gunObject.name);
                        }
                    }
                }
            }
            catch (Exception e) { DirectGroundDebug.Warn("炮口测量异常: " + e.Message); }
        }

        private static Vector3 MeasureMuzzleLocal(GameObject gunObject, Vector3 baseLocal, string label)
        {
            try
            {
                Transform t = gunObject.transform;
                float baseFwd = Vector3.Dot(baseLocal, Vector3.forward);
                float maxFwd = float.NegativeInfinity;
                float minFwd = float.PositiveInfinity;
                int meshes = 0;
                // 只认 MeshFilter 的静态网格；不需要 Read/Write（bounds 始终可读）
                foreach (var r in t.GetComponentsInChildren<Renderer>(true))
                {
                    if (r == null) continue;
                    var mf = r.GetComponent<MeshFilter>();
                    if (mf == null || mf.sharedMesh == null) continue;
                    Bounds bb = mf.sharedMesh.bounds;
                    Vector3 c = bb.center, e = bb.extents;
                    meshes++;
                    for (int i = 0; i < 8; i++)
                    {
                        Vector3 corner = c + new Vector3(
                            (i & 1) == 0 ? -e.x : e.x,
                            (i & 2) == 0 ? -e.y : e.y,
                            (i & 4) == 0 ? -e.z : e.z);
                        Vector3 local = t.InverseTransformPoint(r.transform.TransformPoint(corner));
                        float f = Vector3.Dot(local, Vector3.forward);
                        if (f > maxFwd) maxFwd = f;
                        if (f < minFwd) minFwd = f;
                    }
                }
                if (meshes == 0)
                {
                    DirectGroundDebug.Info("[炮口测量] " + label + " 未找到 MeshFilter 网格 → 保留原数据");
                    return baseLocal;
                }

                float deltaM = (maxFwd - baseFwd) * DirectGroundState.UnitToMeters;
                float lenM = (maxFwd - minFwd) * DirectGroundState.UnitToMeters;
                bool use = deltaM >= 0.05f && deltaM <= 60f;
                Vector3 tip = use ? baseLocal + Vector3.forward * (maxFwd - baseFwd) : baseLocal;
                DirectGroundDebug.Info("[炮口测量] " + label +
                    " 网格=" + meshes + " 长度=" + lenM.ToString("0.00") + "m" +
                    " 基点前向=" + (baseFwd * DirectGroundState.UnitToMeters).ToString("0.00") + "m" +
                    " 网格前缘=" + (maxFwd * DirectGroundState.UnitToMeters).ToString("0.00") + "m" +
                    " 修正=" + deltaM.ToString("0.00") + "m → " + (use ? "网格炮口" : "保留原数据"));
                return tip;
            }
            catch (Exception e)
            {
                DirectGroundDebug.Warn("炮口测量失败 " + label + ": " + e.Message);
                return baseLocal;
            }
        }

        /// <summary>
        /// 弹丸“自由抛体”起始点修正：炮管里哪根开火，就从哪根炮口起飞。
        /// 否则 SetGunSolution 里的落点是共享的（炮管1炮口），顺序开火时第二根炮管的弹
        /// 也会从第一根炮口出现（看起来只有一根炮管在开火）。
        /// </summary>
        internal static void ApplyProjectilePatches(Harmony h)
        {
            try
            {
                var m = AccessTools.Method(typeof(Projectile), "fire", new[] { typeof(Vector3), typeof(Vector3) });
                if (m == null) { DirectGroundDebug.Warn("未找到 Projectile.fire"); return; }
                h.Patch(m, prefix: new HarmonyMethod(typeof(DirectGroundWeapons), nameof(ProjectileFirePrefix)));
                DirectGroundDebug.Info("已挂载弹丸起始点修正");
            }
            catch (Exception e) { DirectGroundDebug.Warn("弹丸起始点补丁失败: " + e.Message); }

            // 定时引信：mod 自己计时引爆
            try
            {
                var fixedUpdate = AccessTools.Method(typeof(Projectile), "OnFixedUpdate");
                if (fixedUpdate != null)
                {
                    h.Patch(fixedUpdate, postfix: new HarmonyMethod(typeof(DirectGroundWeapons), nameof(ProjectileFixedUpdatePostfix)));
                    DirectGroundDebug.Info("已挂载定时引信计时引爆");
                }
                else DirectGroundDebug.Warn("未找到 Projectile.OnFixedUpdate");
            }
            catch (Exception e) { DirectGroundDebug.Warn("定时引信补丁失败: " + e.Message); }
        }

        private static void ProjectileFirePrefix(Projectile __instance, Vector3 startPosition)
        {
            try
            {
                if (__instance == null || !DirectGroundState.IsActive) return;
                var host = DirectGroundState.Host;
                if (host == null || !ReferenceEquals(__instance._launchPlatform, host)) return;
                var pp = __instance._pp;
                // 纯抛体方案的 toTargetTime=0.005：原版近炸会立刻判定“已到达”并空爆，
                // 因此关闭原版近炸，改由 mod 自己按弹道位置做近炸检测。
                __instance._proximityFuse = false;
                // 兜底强制自由抛体分支：若这发弹不是走本 mod 的 SetGunSolution（例如原版偶尔自行开火），
                // toTargetTime 会是游戏解算的秒级值，弹丸会先停在炮口 Lerp（表现为“不按初速/指向飞出”）。
                if (Math.Abs(__instance._toTargetTime - 0.005) > 0.001)
                {
                    if (Time.unscaledTime >= _nextTofLog)
                    {
                        _nextTofLog = Time.unscaledTime + 1f;
                        DirectGroundDebug.Info("[弹道] 修正非自由抛体 tof: " + __instance._toTargetTime.ToString("0.###") + " → 0.005");
                    }
                    __instance._toTargetTime = 0.005;
                }
                if (IsTimedFuze(pp))
                {
                    // 定时引信弹同样走自由抛体，但把“空爆时刻”记在本 mod 里，由 mod 计时引爆。
                    float dist, t; string src;
                    TimedFuzeSolve(pp, startPosition, out dist, out t, out src);
                    TimedBurstAt[__instance] = GameTime.missionElapsedTime + t;
                    ProximityShells.Remove(__instance);
                    ProximityFiredAt.Remove(__instance);
                }
                else if (IsProximityFuze(pp))
                {
                    // 近炸/近炸门限：记录发射时刻，之后每帧在弹丸附近找空中目标/弹药
                    TimedBurstAt.Remove(__instance);
                    ProximityShells.Add(__instance);
                    ProximityFiredAt[__instance] = GameTime.missionElapsedTime;
                }
                else
                {
                    TimedBurstAt.Remove(__instance);
                    ProximityShells.Remove(__instance);
                    ProximityFiredAt.Remove(__instance);
                }
                // 自由抛体：落点=炮口
                __instance._projectileAimGeoPosition = new GeoPosition(startPosition);
            }
            catch { }
        }

        /// <summary>弹丸每帧更新后：定时引信到点空爆；近炸引信做球形检测后空爆。</summary>
        private static void ProjectileFixedUpdatePostfix(Projectile __instance)
        {
            try
            {
                if (__instance == null) return;
                // 没有跟踪中的定时/近炸弹时零开销返回（此 Postfix 会被全场每颗弹丸每帧调用）
                if (TimedBurstAt.Count == 0 && ProximityShells.Count == 0) return;
                bool timed = TimedBurstAt.TryGetValue(__instance, out double burstAt);
                bool prox = !timed && ProximityShells.Contains(__instance);
                if (!timed && !prox) return;
                // 已命中/已销毁/池中未激活：清掉记录即可（避免池复用后误爆）
                if (!IsProjectileTraveling(__instance))
                {
                    TimedBurstAt.Remove(__instance);
                    ProximityShells.Remove(__instance);
                    ProximityFiredAt.Remove(__instance);
                    return;
                }
                if (timed)
                {
                    if (GameTime.missionElapsedTime < burstAt) return;
                    TimedBurstAt.Remove(__instance);
                    TimedAirBurst(__instance);
                    return;
                }

                // 近炸：发射后 0.05s 起每帧检测；命中半径内的空中单位/弹药即空爆
                double fired;
                if (!ProximityFiredAt.TryGetValue(__instance, out fired))
                {
                    ProximityFiredAt[__instance] = GameTime.missionElapsedTime;
                    return;
                }
                if (GameTime.missionElapsedTime - fired < 0.05) return;
                if (TryProximityBurst(__instance))
                {
                    ProximityShells.Remove(__instance);
                    ProximityFiredAt.Remove(__instance);
                }
            }
            catch { }
        }

        /// <summary>
        /// 纯抛体炮弹的近炸检测：弹丸周围 fuzeProximityDistance 内是否有空中单位/弹药。
        /// 有则调用与定时引信相同的空爆流程（特效 + 破片伤害 + 标记销毁）。
        /// </summary>
        private static bool TryProximityBurst(Projectile p)
        {
            var ap = p != null ? p._pp : null;
            if (ap == null) return false;
            float radius = ap._fuzeProximityDistance;
            if (radius <= 1e-5f) return true; // 无近炸半径：直接移出跟踪表

            if (p._projectileInstance == null || p._projectileInstance._object == null) return false;
            Vector3 pos = p._projectileInstance._object.transform.position;
            int n;
            try { n = Physics.OverlapSphereNonAlloc(pos, radius, ProxBuf, -131073); }
            catch { n = 0; }
            if (n <= 0) return false;

            for (int i = 0; i < n; i++)
            {
                var col = ProxBuf[i];
                if (col == null) continue;
                ObjectBase obj = null;
                try { obj = col.transform.root.GetComponentInChildren<ObjectBase>(); } catch { }
                if (obj == null || obj.IsDestroyed || obj._externalDestructionNotified) continue;
                if (p._launchPlatform != null && ReferenceEquals(obj, p._launchPlatform)) continue;
                bool valid = false;
                try { valid = obj.IsAirUnit || obj is WeaponBase || obj.isAirTarget(); } catch { }
                if (!valid) continue;
                TimedAirBurst(p);
                return true;
            }
            return false;
        }

        private static bool IsProjectileTraveling(Projectile p)
        {
            try
            {
                if (_projStateField == null)
                {
                    _projStateField = AccessTools.Field(typeof(Projectile), "_state");
                    if (_projStateField != null)
                        _projStateToBeDestroyed = Enum.Parse(_projStateField.FieldType, "ToBeDestroyed");
                }
                object st = _projStateField != null ? _projStateField.GetValue(p) : null;
                return st != null && st.ToString() == "Traveling";
            }
            catch { return false; }
        }

        /// <summary>mod 计时空爆：空爆特效 + 近炸破片伤害，然后交给原版销毁流程（清尾迹）。</summary>
        private static void TimedAirBurst(Projectile p)
        {
            var ap = p._pp;
            Vector3 pos = p._projectileInstance != null && p._projectileInstance._object != null
                ? p._projectileInstance._object.transform.position
                : Vector3.zero;

            // 1) 标记销毁（不产生地面 Blastzone，走原版 ToBeDestroyed 清尾迹）
            try
            {
                if (_projNewPosField == null) _projNewPosField = AccessTools.Field(typeof(Projectile), "_newPos");
                if (_projCreateBlastzoneField == null) _projCreateBlastzoneField = AccessTools.Field(typeof(Projectile), "_createBlastzone");
                if (_projStateField == null) _projStateField = AccessTools.Field(typeof(Projectile), "_state");
                if (_projStateToBeDestroyed == null && _projStateField != null)
                    _projStateToBeDestroyed = Enum.Parse(_projStateField.FieldType, "ToBeDestroyed");
                if (_projNewPosField != null) _projNewPosField.SetValue(p, pos);
                if (_projCreateBlastzoneField != null) _projCreateBlastzoneField.SetValue(p, false);
                if (_projStateField != null && _projStateToBeDestroyed != null)
                    _projStateField.SetValue(p, _projStateToBeDestroyed);
            }
            catch { }

            // 2) 空爆特效：引用弹药的 HitAirExplosion（缺失时退回默认爆炸）
            try
            {
                Effect fx = null;
                float power = 0f;
                if (ap != null)
                {
                    fx = ap._hitAirExplosionEffect != null ? ap._hitAirExplosionEffect : ap._hitDefaultExplosionEffect;
                    power = ap._warheadPower;
                }
                if (fx != null)
                {
                    // 爆炸特效朝向 = 炮弹飞行方向
                    Vector3 fdir = Vector3.zero;
                    try
                    {
                        if (p._projectileInstance != null && p._projectileInstance._object != null)
                            fdir = p._projectileInstance._object.transform.forward;
                    }
                    catch { }
                    Quaternion rot = fdir.sqrMagnitude > 1e-6f
                        ? Quaternion.LookRotation(fdir.normalized, Vector3.up)
                        : Quaternion.identity;
                    Singleton<EffectsManager>.Instance.spawnEffect(
                        new EffectParameters(fx, pos, rot, triggerCameraShake: true, power / 100f));
                }
            }
            catch { }

            // 3) 近炸破片：空中单位与弹药
            try { TimedBurstDamage(p, ap, pos); } catch { }
        }

        private static void TimedBurstDamage(Projectile p, AmmunitionParameters ap, Vector3 pos)
        {
            if (ap == null) return;
            float radiusU = ap._fuzeProximityDistance;
            if (radiusU <= 1e-5f) return;
            float radiusM = radiusU * DirectGroundState.UnitToMeters;
            var colliders = Physics.OverlapSphere(pos, radiusU, -131073);
            if (colliders == null || colliders.Length == 0) return;
            var seen = new HashSet<int>();
            for (int i = 0; i < colliders.Length; i++)
            {
                var col = colliders[i];
                if (col == null) continue;
                var obj = col.transform.root.GetComponentInChildren<ObjectBase>();
                if (obj == null || obj.IsDestroyed || obj._externalDestructionNotified) continue;
                if (p._launchPlatform != null && ReferenceEquals(obj, p._launchPlatform)) continue;
                if (!seen.Add(obj.GetInstanceID())) continue;
                if (!(obj.IsAirUnit || obj is WeaponBase || obj.isAirTarget())) continue;
                var dur = CiwsBallistics.GetDurability(obj);
                float distM = Vector3.Distance(pos, col.ClosestPoint(pos)) * DirectGroundState.UnitToMeters;
                float dmg = CiwsBallistics.BurstEffectiveDamage(ap, in dur) *
                            CiwsBallistics.ProximityDamageFalloff(distM, radiusM);
                if (dmg <= 0f) continue;
                if (obj.IsPlayerObject) dmg *= 1f - Globals._gunsInterceptChanceReduction;
                else if (p._taskforce == Globals._playerTaskforce) dmg *= 1f + Globals._gunsInterceptChanceBonus;
                dmg = CiwsBallistics.VariedHitDamage(dmg, (float)Globals._rnd.NextDouble());
                obj._ciwsDamageTaken += dmg;
                obj._ciwsHitsTaken++;
                bool downed = obj._ciwsDamageTaken >= dur._health;
                if (downed)
                {
                    obj.notifyOfExternalDestruction();
                    // 定时/近炸引信击落也要进事件日志（原版走 Blastzone 才记 destroys）
                    try
                    {
                        string launcher = p._launchPlatform != null ? p._launchPlatform.getUIDAndName() : "?";
                        DM.Log("<color=red>HIT:</color>" + ap._ammunitionFileName + " of " + launcher +
                               " destroys " + obj.getUIDAndName(), DM.EventLogFilters.Blastzone);
                    }
                    catch { }
                }

                // 计入游戏的命中日志 / 武器报告统计（原版 ProcessCollision 会做，mod 近炸绕过了它）
                try
                {
                    bool isWeapon = obj is WeaponBase;
                    if (isWeapon) p._taskforce?.RecordProjectileHitWeapon(p);
                    else p._taskforce?.RecordProjectileHitUnit(p);
                    DM.Log($"{ap._ammunitionFileName} bursts {distM:0.#}m from {obj.FullIDData()}: " +
                        $"{dmg:0.##} damage ({obj._ciwsDamageTaken:0.##}/{dur._health:0.##} HP)" +
                        (downed ? " - <color=lime>downed</color>" : ""),
                        DM.EventLogFilters.Interception);
                }
                catch { }
            }
        }

        internal static void ApplyCiwsPatches(Harmony h)
        {
            // 停止开火后不要回 rest angle
            try
            {
                var rest = AccessTools.Method(typeof(WeaponSystem), "moveToRestPosition");
                if (rest != null)
                    h.Patch(rest, prefix: new HarmonyMethod(typeof(DirectGroundWeapons), nameof(RestSkipPrefix)));
            }
            catch (Exception e) { DirectGroundDebug.Warn("moveToRestPosition 补丁失败: " + e.Message); }

            // 火控雷达等传感器如果挂在炮塔上（Mount=Turret），原版会在跟踪/回 rest 时
            // 直接旋转这个炮塔对象；发射后（ClearGuiding → _restPositionReached=false）
            // 就会把玩家正在瞄的炮塔往车头方向“扯”。直控期间禁止传感器转炮架。
            try
            {
                var rm = AccessTools.Method(typeof(SensorSystem), "RotateMount");
                if (rm != null)
                    h.Patch(rm, prefix: new HarmonyMethod(typeof(DirectGroundWeapons), nameof(SensorRotateMountPrefix)));
                else DirectGroundDebug.Warn("未找到 SensorSystem.RotateMount");
                var rsm = AccessTools.Method(typeof(SensorSystem), "RotateSlaveMount");
                if (rsm != null)
                    h.Patch(rsm, prefix: new HarmonyMethod(typeof(DirectGroundWeapons), nameof(SensorRotateSlaveMountPrefix)));
            }
            catch (Exception e) { DirectGroundDebug.Warn("传感器转炮架补丁失败: " + e.Message); }

            // ① 移植飞控：CIWS.update 期间临时给曳光挂目标标签（新曳光 + 在飞标签为空的曳光）
            try
            {
                var up = AccessTools.Method(typeof(CIWS), "update");
                if (up != null)
                {
                    h.Patch(up,
                        prefix: new HarmonyMethod(typeof(DirectGroundWeapons), nameof(CiwsTracerTagPrefix)),
                        postfix: new HarmonyMethod(typeof(DirectGroundWeapons), nameof(CiwsTracerTagPostfix)));
                    DirectGroundDebug.Info("已挂载 CIWS 曳光目标标签（飞控移植）");
                }
                else DirectGroundDebug.Warn("未找到 CIWS.update");
            }
            catch (Exception e) { DirectGroundDebug.Warn("CIWS 曳光标签补丁失败: " + e.Message); }

            // ② 移植飞控：曳光弹命中谁就实体结算谁（空中 CiwsBallistics / 舰船地面 Blastzone）
            try
            {
                var pc = AccessTools.Method(typeof(CIWS), "ProcessCollision");
                if (pc != null)
                {
                    h.Patch(pc,
                        prefix: new HarmonyMethod(typeof(DirectGroundWeapons), nameof(CiwsCollisionDamagePrefix)),
                        postfix: new HarmonyMethod(typeof(DirectGroundWeapons), nameof(CiwsCollisionCleanupPostfix)));
                    DirectGroundDebug.Info("已挂载 CIWS 曳光弹实体命中结算 + 地面命中销毁（飞控移植）");
                }
                else DirectGroundDebug.Warn("未找到 CIWS.ProcessCollision");
            }
            catch (Exception e) { DirectGroundDebug.Warn("CIWS 命中补丁失败: " + e.Message); }

            string[] names = { "AquireTarget", "ProcessEngageTask", "CheckTarget", "FireAtTarget" };
            foreach (string n in names)
            {
                try
                {
                    var m = AccessTools.Method(typeof(WeaponSystemCIWS), n);
                    if (m == null) { DirectGroundDebug.Warn("未找到 CIWS." + n); continue; }
                    h.Patch(m, prefix: new HarmonyMethod(typeof(DirectGroundWeapons), nameof(CiwsSkipPrefix)));
                    DirectGroundDebug.Info("已屏蔽 CIWS." + n);
                }
                catch (Exception e) { DirectGroundDebug.Warn("CIWS." + n + " 补丁失败: " + e.Message); }
            }
        }

        private static bool CiwsSkipPrefix(WeaponSystemCIWS __instance)
        {
            return !DirectGroundState.DirectHost(__instance != null ? __instance._baseObject : null);
        }

        private static FieldInfo _ciwsBaseSystemField;
        private static FieldInfo _ciwsTracersField;
        private static FieldInfo _ciwsBurstTargetField;

        /// <summary>压掉原版 CIWS 概率命中（ResolveFireTick）：_burstTarget 为空时它直接 return。</summary>
        private static void SuppressVanillaCiwsHitScan(WeaponSystemCIWS ciws)
        {
            try
            {
                if (ciws == null) return;
                if (_ciwsBurstTargetField == null) _ciwsBurstTargetField = AccessTools.Field(typeof(WeaponSystemCIWS), "_burstTarget");
                if (_ciwsBurstTargetField != null) _ciwsBurstTargetField.SetValue(ciws, null);
            }
            catch { }
        }

        private static WeaponSystemCIWS CiwsSystemOf(CIWS ciws)
        {
            try
            {
                if (ciws == null) return null;
                if (_ciwsBaseSystemField == null) _ciwsBaseSystemField = AccessTools.Field(typeof(CIWS), "_baseSystem");
                return _ciwsBaseSystemField != null ? _ciwsBaseSystemField.GetValue(ciws) as WeaponSystemCIWS : null;
            }
            catch { return null; }
        }

        private struct CiwsTagState { public bool Applied; public ObjectBase Old; }

        // 移植飞控：CIWS.update 期间临时挂目标标签，让 CtrateTraces 给新曳光打标签
        private static void CiwsTracerTagPrefix(CIWS __instance, out CiwsTagState __state)
        {
            __state = default(CiwsTagState);
            try
            {
                if (!DirectGroundState.IsActive || __instance == null) return;
                var sys = CiwsSystemOf(__instance);
                if (sys == null || !ReferenceEquals(sys._baseObject, DirectGroundState.Host)) return;
                ObjectBase tgt = sys._currentClosestTarget;
                if (tgt == null && DirectGroundState.AimHit) tgt = DirectGroundAim.AimObject;
                if (tgt == null || tgt.IsDestroyed) return;
                __state.Applied = true;
                __state.Old = sys._currentClosestTarget;
                sys._currentClosestTarget = tgt;
                if (_ciwsTracersField == null) _ciwsTracersField = AccessTools.Field(typeof(CIWS), "_tracerPositions");
                if (_ciwsTracersField != null && _ciwsTracersField.GetValue(__instance) is System.Collections.IList list)
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        var tr = (CIWS.Tracer)list[i];
                        if (tr._targetObject == null) { tr._targetObject = tgt; list[i] = tr; }
                    }
                }
            }
            catch { }
        }

        private static void CiwsTracerTagPostfix(CIWS __instance, CiwsTagState __state)
        {
            if (!__state.Applied || __instance == null) return;
            try
            {
                var sys = CiwsSystemOf(__instance);
                if (sys != null) sys._currentClosestTarget = __state.Old;
            }
            catch { }
        }

        /// <summary>飞控移植：曳光弹实际命中谁就结算谁（空中 CiwsBallistics，舰船/潜艇/地面 Blastzone）。</summary>
        private static void CiwsCollisionDamagePrefix(CIWS __instance, RaycastHit actualHit, CIWS.Tracer t)
        {
            try
            {
                if (!DirectGroundState.IsActive || DirectGroundState.Host == null || __instance == null) return;
                var sys = CiwsSystemOf(__instance);
                if (sys == null || !ReferenceEquals(sys._baseObject, DirectGroundState.Host)) return;
                if (actualHit.transform == null) return;
                ObjectBase hit = actualHit.transform.root.GetComponentInChildren<ObjectBase>();
                if (hit == null || hit.IsDestroyed || hit._externalDestructionNotified) return;
                if (ReferenceEquals(hit, sys._baseObject)) return;
                AmmunitionParameters ap = sys._ammoForEngage != null ? sys._ammoForEngage._ap : null;
                if (ap == null) return;

                bool isAir = hit.IsAirUnit || hit is WeaponBase || hit.isAirTarget();
                if (isAir)
                {
                    var durability = CiwsBallistics.GetDurability(hit);
                    float damage = CiwsBallistics.EffectiveDamage(ap, in durability);
                    if (damage <= 0f) return;
                    float varied = CiwsBallistics.VariedHitDamage(damage, (float)Globals._rnd.NextDouble());
                    hit._ciwsDamageTaken += varied;
                    hit._ciwsHitsTaken++;
                    if (hit._ciwsDamageTaken >= durability._health)
                        sys.InterceptAirTarget(hit);
                    return;
                }

                if (hit.isUnit() && !ReferenceEquals(t._targetObject, hit))
                {
                    Blastzone blastzone = new Blastzone(ap, actualHit.point, t._dir, sys._baseObject);
                    float displacement = 1000f;
                    if (hit is Vessel vessel) displacement = vessel.VP._displacement;
                    else if (hit is Submarine submarine) displacement = submarine.SP._displacement;
                    if (displacement < 500f)
                    {
                        if ((float)sys._fireRatePerMinute > 999f)
                        {
                            blastzone._impactSizeUnity = 0.06f;
                            blastzone._createSplash = true;
                        }
                        blastzone._penetrationRange = 0.06f;
                    }
                    blastzone.CreateExplosion();
                    try { sys._baseObject?._taskforce?.RecordCiwsHitUnit(sys); } catch { }
                    try
                    {
                        // 命中特效朝向 = 曳光飞行方向
                        Vector3 blowDir = t._dir.sqrMagnitude > 1e-6f ? t._dir.normalized : actualHit.normal;
                        if (blowDir.sqrMagnitude < 1e-6f) blowDir = Vector3.forward;
                        var ep = new EffectParameters(ap.getEffectToPlay(hit), actualHit.point,
                            Quaternion.LookRotation(blowDir, Vector3.up));
                        ep._hit = actualHit;
                        ep._decalClassName = ap._decalClass;
                        ep._decalScale = ap.getDecalScaleForImpactSize();
                        Singleton<EffectsManager>.Instance.spawnEffect(ep);
                    }
                    catch { }
                }
            }
            catch { }
        }

        /// <summary>
        /// CIWS 曳光弹命中地面/水面/建筑等“无单位碰撞体”时，原版只播放特效但不会移除曳光，
        /// 弹丸会一直飞到最大距离，期间每帧都在做碰撞检测并重复生成爆炸特效 → 严重卡顿。
        /// 这里在命中后立即把该曳光从 CIWS 列表里移除（并销毁调试球）。
        /// </summary>
        private static void CiwsCollisionCleanupPostfix(CIWS __instance, RaycastHit actualHit, CIWS.Tracer t)
        {
            try
            {
                if (!DirectGroundState.IsActive || __instance == null) return;
                var sys = CiwsSystemOf(__instance);
                if (sys == null || !ReferenceEquals(sys._baseObject, DirectGroundState.Host)) return;
                if (actualHit.transform == null) { RemoveTracer(__instance, t._uid); return; }
                ObjectBase hit = actualHit.transform.root.GetComponentInChildren<ObjectBase>();
                if (hit != null)
                {
                    // 命中目标单位/空中目标/弹药：同样移除；命中其它单位则保留（原版会跳过结算）
                    if (!ReferenceEquals(hit, t._targetObject) &&
                        !(hit.IsAirUnit || hit is WeaponBase || hit.isAirTarget())) return;
                }
                RemoveTracer(__instance, t._uid);
            }
            catch { }
        }

        private static void RemoveTracer(CIWS ciws, int uid)
        {
            try
            {
                if (ciws == null) return;
                if (_ciwsTracersField == null) _ciwsTracersField = AccessTools.Field(typeof(CIWS), "_tracerPositions");
                object raw = _ciwsTracersField != null ? _ciwsTracersField.GetValue(ciws) : null;
                if (!(raw is System.Collections.IList list)) return;
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    var tr = (CIWS.Tracer)list[i];
                    if (tr._uid != uid) continue;
                    if (tr._go != null) { try { UnityEngine.Object.Destroy(tr._go); } catch { } }
                    list.RemoveAt(i);
                    return;
                }
            }
            catch { }
        }

        private static bool RestSkipPrefix(WeaponSystem __instance, ref bool __result)
        {
            if (__instance != null && DirectGroundState.DirectHost(__instance._baseObject))
            {
                // 直控时炮塔/发射架始终跟随 AIM：任何阶段都不回 rest，
                // 否则装填/关系统动画期间原版会把炮塔拖向 RestAngles（玩家感觉“被扯”）。
                __result = false;
                __instance._isInRestPosition = false;
                return false;
            }
            return true;
        }

        /// <summary>该 transform 是否是当前直控单位的武器炮架（方向机）。</summary>
        internal static bool IsHostWeaponMount(Transform t)
        {
            if (t == null || !DirectGroundState.IsActive) return false;
            var host = DirectGroundState.Host;
            if (host == null || host._obp == null || host._obp._weaponSystems == null) return false;
            foreach (var ws in host._obp._weaponSystems)
            {
                if (ws == null || ws._vwp == null || ws._vwp._mountObject == null) continue;
                Transform m = ws._vwp._mountObject.transform;
                // 同一对象，或传感器的挂载点是武器炮架的父级（转动父级同样会拖走炮塔）
                if (ReferenceEquals(m, t) || m.IsChildOf(t)) return true;
            }
            return false;
        }

        private static bool SensorRotateMountPrefix(SensorSystem __instance)
        {
            try
            {
                if (__instance == null) return true;
                if (__instance._mountObject != null &&
                    IsHostWeaponMount(__instance._mountObject.transform)) return false;
            }
            catch { }
            return true;
        }

        private static System.Reflection.FieldInfo _sensorSlaveMountField;

        private static bool SensorRotateSlaveMountPrefix(SensorSystem __instance)
        {
            try
            {
                if (__instance == null) return true;
                if (_sensorSlaveMountField == null)
                    _sensorSlaveMountField = AccessTools.Field(typeof(SensorSystem), "_slaveMountObject");
                var slave = _sensorSlaveMountField != null ? _sensorSlaveMountField.GetValue(__instance) as GameObject : null;
                if (slave != null && IsHostWeaponMount(slave.transform)) return false;
            }
            catch { }
            return true;
        }
    }
}
