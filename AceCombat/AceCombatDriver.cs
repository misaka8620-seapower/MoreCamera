using System;
using SeaPower;
using UnityEngine;

namespace AceCombatMod
{
    /// <summary>
    /// 常驻 MonoBehaviour：每帧同步（跟随控制 mod 的皇牌空战开关）+ F11 功能面板。
    ///
    /// 开关联动：控制 mod（DirectFlight）的「皇牌空战模式」一开，本 mod 全部规则生效、面板可按 F11 打开；
    /// 一关 → 立刻还原全场改动、面板自动收起（"它跟着开关"）。
    /// </summary>
    internal class AceCombatDriver : MonoBehaviour
    {
        private bool _showPanel;
        private bool _wasAceOn;
        private Rect _rect = new Rect(10f, 30f, 440f, 620f);
        private Vector2 _scroll; // 面板内容滚动位置（内容比窗口高，没有滚动条会看不全）
        private Rect _posSet;
        private bool _pendingReapply;   // 面板拖动滑条后，等鼠标松开再统一重套（避免每帧全量刷新）

        // 当前选中单位的编辑值（切单位时从 BOSS 记录/全局值初始化）
        private int _editKey = int.MinValue;   // 当前正在编辑的单位实例 ID（换选中的单位时重新取值）
        private float _eTurn = 1f;
        private float _eAccel = 1f;
        private float _eThrust = 1.5f;
        private float _eThreat;   // BOSS 单机 AI 仇恨值倍数（0=用全场）
        private float _eG;
        private int _eHp;
        private float _eBoostMin;  // BOSS 转向爆发：随机间隔下限（秒）
        private float _eBoostMax;  // BOSS 转向爆发：随机间隔上限（秒；两个都为 0 = 关）

        private void Awake()
        {
            DontDestroyOnLoad(gameObject);
        }

        private void Update()
        {
            try
            {
                var cfg = AceCombatConfig.Loaded;
                bool ace = AceCombatBridge.AceOn;

                // ---- 跟随开关：开 → 应用；关 → 全部还原 + 收面板 ----
                if (ace != _wasAceOn)
                {
                    _wasAceOn = ace;
                    if (ace)
                    {
                        AceCombatMobility.ReapplyAll();
                        AceCombatDebug.Info("AceCombat: 控制 mod 皇牌空战模式【开】→ 本 mod 生效"
                            + "（转向×" + cfg.AceTurnMultiplier.ToString("0.00")
                            + " 加速度×" + cfg.AceAccelMultiplier.ToString("0.00")
                            + " 扛弹" + cfg.AceAircraftHp
                            + " 装填" + cfg.AceReloadSec.ToString("0") + "s）");
                    }
                    else
                    {
                        AceCombatMobility.RestoreAll();
                        AceCombatBoss.Clear();   // 局内单机设置一并清掉（下次开皇牌空战重新设）
                        _showPanel = false;
                        _posSet = default(Rect);
                        AceCombatDebug.Info("AceCombat: 控制 mod 皇牌空战模式【关】→ 本 mod 已还原（面板收起）");
                    }
                }

                // ---- 面板显示 ----
                if (cfg.FollowControlPanel)
                {
                    // 默认：跟着控制 mod 的 F11 管理面板一起显示/消失。
                    // 皇牌空战开关就在控制 mod 面板里，所以"开启皇牌空战"那一刻它的面板必然开着 → 本面板同步出现；
                    // 它一关，本面板同时消失。（拿不到它的面板状态时维持现状，不强行关掉）
                    bool known = AceCombatBridge.ControlPanelKnown;
                    bool theirs = AceCombatBridge.ControlPanelOpen;
                    _showPanel = ace && (known ? theirs : _showPanel);
                }
                else if (AceCombatConfig.KeyDownAlone(cfg.TogglePanel))
                {
                    // 独立开关（cfg FollowControlPanel=0 时用）
                    if (!ace)
                    {
                        AceCombatDebug.Info("AceCombat: 面板需先开启控制 mod 的皇牌空战模式（F11 面板里的彩蛋开关）");
                    }
                    else
                    {
                        _showPanel = !_showPanel;
                        if (_showPanel && _posSet.width <= 0f) _posSet = _rect;
                        AceCombatDebug.Info("AceCombat: 面板 " + (_showPanel ? "开" : "关"));
                    }
                }

                // ---- 面板改过参数：松开鼠标后统一重套一次 ----
                if (_pendingReapply && !Input.GetMouseButton(0))
                {
                    _pendingReapply = false;
                    AceCombatMobility.ReapplyAll();
                }

                // ---- 每帧同步 ----
                AceCombatMobility.Sync(ace);
                AceCombatMobility.TickBursts(ace);
                AceCombatHp.Sync(ace);
                AceCombatReload.Tick(ace);
            }
            catch (Exception e)
            {
                AceCombatDebug.Info("AceCombat: Update 异常: " + e);
            }
        }

        private void OnApplicationQuit()
        {
            // 退出游戏前把全场改动还原（保险；进程退出其实也不需要，但避免存档态异常）
            try { AceCombatMobility.RestoreAll(); } catch { }
        }

        private void OnGUI()
        {
            if (!_showPanel) return;
            if (!AceCombatBridge.AceOn) { _showPanel = false; return; }
            try
            {
                _rect.height = Mathf.Clamp(_rect.height, 200f, Mathf.Max(240f, Screen.height - 60f));
                _rect = GUI.Window(4120, _rect, DrawPanel, AceCombatUI.Get("Title", "Ace Combat"));
            }
            catch (Exception e)
            {
                AceCombatDebug.Info("AceCombat: 面板异常: " + e);
            }
        }

        private void DrawPanel(int id)
        {
            var cfg = AceCombatConfig.Loaded;
            // 内容比窗口高 → 用滚动视图（鼠标滚轮 / 拖动滚动条都能看全；标题栏仍可拖动窗口）
            _scroll = GUILayout.BeginScrollView(_scroll);

            // ---------- 状态 ----------
            GUILayout.Label(AceCombatUI.Get("BridgeState", "控制 mod 皇牌空战：")
                + (AceCombatBridge.AceOn ? AceCombatUI.Get("On", "开") : AceCombatUI.Get("Off", "关")));
            int total = AceCombatUnits.AllAircraft().Count;
            GUILayout.Label(AceCombatUI.Get("UnitsState", "全场固定翼：") + total
                + "   " + AceCombatUI.Get("AppliedState", "已套用：") + AceCombatMobility.AppliedCount
                + "   " + AceCombatUI.Get("HpState", "扛弹表：") + AceCombatHp.TrackedCount
                + "   " + AceCombatUI.Get("ReloadState", "装填点位：") + AceCombatReload.SlotCount);

            // ---------- 全场参数 ----------
            GUILayout.Space(6);
            GUILayout.Label("—— " + AceCombatUI.Get("GlobalSection", "全场参数（除被控机外全部飞机）") + " ——");

            float t = GUILayout.HorizontalSlider(cfg.AceTurnMultiplier, 0.5f, 5f);
            GUILayout.Label(AceCombatUI.Get("TurnMul", "最大转向率倍数") + "：" + cfg.AceTurnMultiplier.ToString("0.00") + " ×");
            float a = GUILayout.HorizontalSlider(cfg.AceAccelMultiplier, 0.5f, 5f);
            GUILayout.Label(AceCombatUI.Get("AccelMul", "转向加速度倍数") + "：" + cfg.AceAccelMultiplier.ToString("0.00") + " ×");
            float th = GUILayout.HorizontalSlider(cfg.AceThrustMultiplier, 0.5f, 5f);
            GUILayout.Label(AceCombatUI.Get("ThrustMul", "发动机推力倍数") + "：" + cfg.AceThrustMultiplier.ToString("0.00") + " ×");
            float tq = GUILayout.HorizontalSlider(cfg.AceThreatMultiplier, 0.5f, 10f);
            GUILayout.Label(AceCombatUI.Get("ThreatMul", "AI 仇恨值倍数（越大越招打）") + "：" + cfg.AceThreatMultiplier.ToString("0.00") + " ×");

            GUILayout.Label(AceCombatUI.Get("Hp", "血条（以“发导弹”计价）") + "：" + cfg.AceAircraftHp + " " + AceCombatUI.Get("Missiles", "发"));
            int hp = Mathf.RoundToInt(GUILayout.HorizontalSlider(cfg.AceAircraftHp, 1f, 10f));

            GUILayout.Label(AceCombatUI.Get("GunFrac", "机炮/CIWS 一次命中 = 多少发导弹") + "：" + cfg.GunHitFraction.ToString("0.00"));
            float gunFrac = GUILayout.HorizontalSlider(cfg.GunHitFraction, 0f, 1f);

            GUILayout.Label(AceCombatUI.Get("ReloadSec", "缺弹后装填间隔（秒）") + "：" + cfg.AceReloadSec.ToString("0.#"));
            float rs = GUILayout.HorizontalSlider(cfg.AceReloadSec, 3f, 30f);

            bool reload = cfg.AceReloadEnabled;
            if (GUILayout.Button(AceCombatUI.Get("ReloadToggle", "全场重装填：%S")
                    .Replace("%S", reload ? AceCombatUI.Get("On", "开") : AceCombatUI.Get("Off", "关"))))
                cfg.AceReloadEnabled = !reload;

            bool applyPiloted = cfg.ApplyToPilotedUnit;
            if (GUILayout.Button(AceCombatUI.Get("ApplyPiloted", "也作用于控制 mod 操纵的那一架：%S")
                    .Replace("%S", applyPiloted ? AceCombatUI.Get("On", "开") : AceCombatUI.Get("Off", "关"))))
                cfg.ApplyToPilotedUnit = !applyPiloted;

            bool changed = false;
            if (!Mathf.Approximately(t, cfg.AceTurnMultiplier)) { cfg.AceTurnMultiplier = t; changed = true; }
            if (!Mathf.Approximately(a, cfg.AceAccelMultiplier)) { cfg.AceAccelMultiplier = a; changed = true; }
            if (!Mathf.Approximately(th, cfg.AceThrustMultiplier)) { cfg.AceThrustMultiplier = th; changed = true; }
            if (!Mathf.Approximately(tq, cfg.AceThreatMultiplier)) { cfg.AceThreatMultiplier = tq; changed = true; }
            if (hp != cfg.AceAircraftHp) { cfg.AceAircraftHp = hp; changed = true; }
            if (!Mathf.Approximately(gunFrac, cfg.GunHitFraction)) { cfg.GunHitFraction = gunFrac; changed = true; }
            if (!Mathf.Approximately(rs, cfg.AceReloadSec)) { cfg.AceReloadSec = rs; changed = true; }
            if (cfg.ApplyToPilotedUnit != applyPiloted) changed = true;

            if (changed) _pendingReapply = true; // 松手后统一重套（面板拖动时不必每帧全量刷新）

            GUILayout.BeginHorizontal();
            if (GUILayout.Button(AceCombatUI.Get("Apply", "立即应用"))) AceCombatMobility.ReapplyAll();
            if (GUILayout.Button(AceCombatUI.Get("SaveCfg", "存进 acecombat.cfg"))) cfg.Save();
            GUILayout.EndHorizontal();

            // ---------- 当前选中单位（BOSS） ----------
            GUILayout.Space(8);
            GUILayout.Label("—— " + AceCombatUI.Get("BossSection", "当前选中单位（BOSS 单机设置）") + " ——");
            ObjectBase sel = AceCombatUnits.Selected();
            if (sel == null)
            {
                GUILayout.Label(AceCombatUI.Get("NoSel", "未选中任何单位"));
            }
            else
            {
                GUILayout.Label(AceCombatUI.Get("Unit", "单位") + "：" + AceCombatUnits.NameOf(sel)
                    + "   [" + (AceCombatUnits.IniNameOf(sel) ?? "?") + "]"
                    + (AceCombatUnits.IsPiloted(sel) ? "  " + AceCombatUI.Get("PilotedTag", "(被控制 mod 操纵)") : ""));
                if (!(sel is Aircraft))
                    GUILayout.Label(AceCombatUI.Get("NotAircraft", "（非固定翼：本 mod 只改固定翼）"));

                BossEntry cur = AceCombatBoss.Get(sel);
                float rem = AceCombatHp.Remaining(sel);
                GUILayout.Label(AceCombatUI.Get("CurState", "当前：转入 ×")
                    + (cur != null && cur.TurnMul > 0f ? cur.TurnMul.ToString("0.00") : cfg.AceTurnMultiplier.ToString("0.00"))
                    + "   " + AceCombatUI.Get("RemainHp", "剩余血条 ")
                    + (rem >= 0f ? rem.ToString("0.##") : AceCombatUI.Get("Na", "—")));

                if (_editKey != sel.GetInstanceID())
                {
                    _editKey = sel.GetInstanceID();
                    _eTurn = cur != null && cur.TurnMul > 0f ? cur.TurnMul : cfg.AceTurnMultiplier;
                    _eAccel = cur != null && cur.AccelMul > 0f ? cur.AccelMul : cfg.AceAccelMultiplier;
                    _eThrust = cur != null && cur.ThrustMul > 0f ? cur.ThrustMul : cfg.AceThrustMultiplier;
                    _eThreat = cur != null ? cur.ThreatMul : 0f;
                    _eG = cur != null ? cur.MaxG : 0f;
                    _eHp = cur != null ? cur.Hp : 0;
                    _eBoostMin = cur != null ? cur.BoostIntervalMin : 0f;
                    _eBoostMax = cur != null ? cur.BoostIntervalMax : 0f;
                }

                _eTurn = GUILayout.HorizontalSlider(_eTurn, 0.5f, 5f);
                GUILayout.Label(AceCombatUI.Get("TurnMul", "最大转向率倍数") + "：" + _eTurn.ToString("0.00") + " ×");
                _eAccel = GUILayout.HorizontalSlider(_eAccel, 0.5f, 5f);
                GUILayout.Label(AceCombatUI.Get("AccelMul", "转向加速度倍数") + "：" + _eAccel.ToString("0.00") + " ×");
                _eThrust = GUILayout.HorizontalSlider(_eThrust, 0.5f, 5f);
                GUILayout.Label(AceCombatUI.Get("ThrustMul", "发动机推力倍数") + "：" + _eThrust.ToString("0.00") + " ×");
                _eThreat = GUILayout.HorizontalSlider(_eThreat, 0f, 10f);
                GUILayout.Label(AceCombatUI.Get("ThreatMul", "AI 仇恨值倍数（越大越招打）") + "：" + (_eThreat <= 0.01f
                    ? AceCombatUI.Get("UseGlobal", "用全场值（") + cfg.AceThreatMultiplier.ToString("0.0") + "）"
                    : _eThreat.ToString("0.00") + " ×"));
                _eG = GUILayout.HorizontalSlider(_eG, 0f, 20f);
                GUILayout.Label(AceCombatUI.Get("MaxG", "结构 G 上限") + "：" + (_eG <= 0.01f
                    ? AceCombatUI.Get("NoChange", "不改")
                    : _eG.ToString("0.0") + " G"));
                _eHp = Mathf.RoundToInt(GUILayout.HorizontalSlider(_eHp, 0f, 20f));
                GUILayout.Label(AceCombatUI.Get("HpPerUnit", "血条（发导弹）") + "：" + (_eHp <= 0
                    ? AceCombatUI.Get("UseGlobal", "用全场值（") + cfg.AceAircraftHp + "）"
                    : _eHp.ToString()));

                GUILayout.Label(AceCombatUI.Get("BoostSection", "转向爆发（间隔在区间内随机）"));
                _eBoostMin = GUILayout.HorizontalSlider(_eBoostMin, 0f, 30f);
                GUILayout.Label("   " + AceCombatUI.Get("BoostMin", "最小间隔") + "：" + _eBoostMin.ToString("0.#") + " s");
                _eBoostMax = GUILayout.HorizontalSlider(_eBoostMax, 0f, 30f);
                GUILayout.Label("   " + AceCombatUI.Get("BoostMax", "最大间隔") + "：" + _eBoostMax.ToString("0.#") + " s");
                GUILayout.Label(AceCombatUI.Get("BoostDesc", "每 %R% 秒随机来一次 %D% 秒 ×%M%")
                    .Replace("%R%", _eBoostMax <= 0.05f
                        ? AceCombatUI.Get("BoostOff", "关")
                        : _eBoostMin.ToString("0.#") + "~" + _eBoostMax.ToString("0.#"))
                    .Replace("%D%", cfg.BossBoostSec.ToString("0.#"))
                    .Replace("%M%", cfg.BossBoostMul.ToString("0.##")));

                GUILayout.BeginHorizontal();
                if (GUILayout.Button(AceCombatUI.Get("ApplyToUnit", "应用给这架飞机")))
                {
                    AceCombatBoss.Set(sel, new BossEntry
                    {
                        TurnMul = _eTurn,
                        AccelMul = _eAccel,
                        ThrustMul = _eThrust,
                        ThreatMul = _eThreat,
                        MaxG = _eG,
                        Hp = _eHp,
                        BoostIntervalMin = _eBoostMin,
                        BoostIntervalMax = _eBoostMax
                    });
                    AceCombatMobility.ReapplyUnit(sel); // 立刻改变当前选中的这架（局内生效，不落盘）
                    AceCombatDebug.Info("AceCombat: 单机设置已应用 → " + AceCombatUnits.NameOf(sel)
                        + " 转向×" + _eTurn.ToString("0.00") + " 加速度×" + _eAccel.ToString("0.00")
                        + " 推力×" + _eThrust.ToString("0.00")
                        + " MaxG=" + _eG.ToString("0.#") + " 血条=" + _eHp
                        + " 爆发间隔=" + _eBoostMin.ToString("0.#") + "~" + _eBoostMax.ToString("0.#") + "s");
                }
                if (GUILayout.Button(AceCombatUI.Get("ClearUnit", "清除该机设置")))
                {
                    AceCombatBoss.Remove(sel);
                    AceCombatMobility.ReapplyUnit(sel);
                }
                GUILayout.EndHorizontal();
                GUILayout.Label(AceCombatUI.Get("BossCount", "局内已设置架数") + "：" + AceCombatBoss.Count);
            }

            // ---------- 底部 ----------
            GUILayout.Space(6);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(AceCombatUI.GetOther("LangSwitch", AceCombatUI.IsCn ? "English" : "中文"), GUILayout.Width(90f)))
            {
                AceCombatUI.ToggleLanguage();
                AceCombatConfig.Loaded.Save();
            }
            GUILayout.Label(AceCombatUI.Get("Hint", "面板跟随控制 mod 的皇牌空战开关"));
            GUILayout.EndHorizontal();

            GUILayout.EndScrollView();
            GUI.DragWindow();
        }
    }
}
