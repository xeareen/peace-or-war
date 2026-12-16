using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using LiteNetLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 一个派系自己的两扇门（用户 2026-12-03 定，2026-12-10 改成**按派系**存）：
    ///
    ///   跨指令协作 —— 我愿意跟别人互换指令：别人能接我下的单，我也愿意接别人的单。
    ///                成对生效：双方各自勾上、且两边不敌对，才真的能互相干（判据在 CollabWorkGate）。
    ///   物资共用   —— 别人用我的材料不扣好感。
    ///
    /// 为什么从"按地块"改成"按派系"：成对判据要的是"双方各自同意"。按地块存的时候，C 的勾只写进
    /// C 自己的存档，A 那边永远没有 C 那块地的行，3 人以上就判不出"双方都开了没有"。
    /// 键是派系 loadID（每端由主机统一分配，见 PlayerFactionSync）。
    ///
    /// 存成 GameComponent 而不是静态字段：这是每个玩家自己的态度，关掉游戏再进来应该还在。
    /// </summary>
    public sealed class CollabSettingsGameComponent : GameComponent
    {
        /// <summary>
        /// 当前存档格式：3 = 有"按派系"那张表；2 = 只有"按地块"那张表；1 = 只有下面那对全局布尔。
        /// </summary>
        private const int SchemaCurrent = 3;

        // ---- 旧字段：降级成"默认值" ---------------------------------------------------
        //
        // 旧存档里只有这两个布尔，当时它们对**每一块地**同时生效。这里照旧读写它们，
        // 但不再拿它们当生效值，而是"这个派系没单独设过时用什么"：老档读进来行为一模一样，
        // 一进来就全关门这种事不会发生。
        // 不删字段还有第二个原因：删了之后老档里那两个节点会被当成未知数据丢掉，
        // 玩家原来的设置就再也找不回来了。
        public bool CrossOrderCollab;
        public bool MaterialShare;

        private int _schema = SchemaCurrent;

        /// <summary>老档的"按地块"表。**只当迁移来源读**，运行期不再按它取值。</summary>
        private List<TileCollabSetting> _tiles = new List<TileCollabSetting>();

        /// <summary>按派系的态度表：键是派系 loadID。这才是生效值。</summary>
        private List<FactionCollabSetting> _factions = new List<FactionCollabSetting>();

        /// <summary>读进来的老档（schema &lt; 3）还没做"按地块 → 按派系"的迁移。</summary>
        private bool _migratePending;

        // 1.7 的 GameComponent 由 `Game.components` 用 **Activator.CreateInstance(type, game)**
        // 造出来 —— 构造函数必须收一个 Game 参数。这里原来写的是无参构造，结果每帧都报
        // `MissingMethodException: Constructor on type 'CollabSettingsGameComponent' not found`，
        // 组件永远造不出来（连带存档时报 NullReferenceException，见 2026-12-04 17:05 的日志）。
        public CollabSettingsGameComponent(Game game)
        {
        }

        public override void ExposeData()
        {
            base.ExposeData();
            Scribe_Values.Look(ref CrossOrderCollab, "peaceorwarCrossOrderCollab", false);
            Scribe_Values.Look(ref MaterialShare, "peaceorwarMaterialShare", false);

            // 版本号：旧档没有这个节点 → 读到默认值 1，下面就不会去找那两张还不存在的表。
            // 先把"这次读到的是第几版"抄下来，再把内存里的版本推回当前版：旧档读完一次之后，
            // 下一次保存就会写成新格式 + 两张表，不需要额外的迁移代码，也不会一直保持旧格式。
            Scribe_Values.Look(ref _schema, "peaceorwarCollabSchema", 1);
            int savedSchema = _schema;
            _schema = SchemaCurrent;
            if (savedSchema >= 2)
            {
                Scribe_Collections.Look(ref _tiles, "peaceorwarCollabTiles", LookMode.Deep);
                if (_tiles == null)
                {
                    // 加载阶段拿不到节点时有些 Scribe 路径会把集合置空；读不到就当没有，不能留 null。
                    _tiles = new List<TileCollabSetting>();
                }
            }
            if (savedSchema >= 3)
            {
                Scribe_Collections.Look(ref _factions, "peaceorwarCollabFactions", LookMode.Deep);
            }
            if (_factions == null)
            {
                _factions = new List<FactionCollabSetting>();
            }
            Sanitize();
            if (savedSchema < SchemaCurrent)
            {
                // 迁移要查世界地图上的 Settlement（地块 → 主人派系），读档时那张表可能还没就绪。
                // 所以只挂个标记，第一次查同意值时再补（见 EnsureMigrated）。
                _migratePending = true;
                RimLog.Message(CollabSettings.Prefix + " collab: old save schema=" + savedSchema +
                               " -> " + SchemaCurrent + ", will migrate " + _tiles.Count +
                               " tile row(s) to per-faction rows");
            }
        }

        /// <summary>
        /// 这个派系自己勾没勾"跨指令协作"。**生效值只有这一个入口。**
        ///
        /// factionId &lt;= 0，或者这个派系从来没单独设过 → 用全局默认值（老档那对布尔）。
        /// 为什么要有"没设过就走默认"这条路：老存档里只有那对全局布尔，升级之后第一件事就是
        /// 有人拿老档进来读它 —— 没有这条回退，老档一进来就是全员关门。新档里那对布尔是 false，
        /// 所以"没迁到的派系"读出来就是 false，正好是"没同意"。
        ///
        /// 不 try/catch 会怎样：读表抛一次就顺着 WorkGiver 钩子冒到主线程 tick 里。
        /// </summary>
        public bool CrossOrderForFaction(int factionId)
        {
            try
            {
                EnsureMigrated();
                FactionCollabSetting row = RowForFaction(factionId);
                return row != null ? row.CrossOrderCollab : CrossOrderCollab;
            }
            catch (Exception e)
            {
                RimLog.Error(CollabSettings.Prefix + " collab: read cross-order failed faction=" + factionId + ": " + e.Message);
                return CrossOrderCollab;
            }
        }

        /// <summary>这个派系自己勾没勾"物资共用"。口径同 <see cref="CrossOrderForFaction"/>。</summary>
        public bool MaterialShareForFaction(int factionId)
        {
            try
            {
                EnsureMigrated();
                FactionCollabSetting row = RowForFaction(factionId);
                return row != null ? row.MaterialShare : MaterialShare;
            }
            catch (Exception e)
            {
                RimLog.Error(CollabSettings.Prefix + " collab: read material-share failed faction=" + factionId + ": " + e.Message);
                return MaterialShare;
            }
        }

        /// <summary>写这个派系的"跨指令协作"。factionId &lt;= 0 直接忽略（没有归属就写不了）。</summary>
        public void SetCrossOrderForFaction(int factionId, bool on)
        {
            try
            {
                if (factionId <= 0)
                {
                    return;
                }
                FactionCollabSetting row = RowForFaction(factionId);
                if (row == null)
                {
                    row = AddFactionRow(factionId);
                }
                row.CrossOrderCollab = on;
            }
            catch (Exception e)
            {
                RimLog.Error(CollabSettings.Prefix + " collab: write cross-order failed faction=" + factionId + ": " + e.Message);
            }
        }

        /// <summary>写这个派系的"物资共用"。口径同 <see cref="SetCrossOrderForFaction"/>。</summary>
        public void SetMaterialShareForFaction(int factionId, bool on)
        {
            try
            {
                if (factionId <= 0)
                {
                    return;
                }
                FactionCollabSetting row = RowForFaction(factionId);
                if (row == null)
                {
                    row = AddFactionRow(factionId);
                }
                row.MaterialShare = on;
            }
            catch (Exception e)
            {
                RimLog.Error(CollabSettings.Prefix + " collab: write material-share failed faction=" + factionId + ": " + e.Message);
            }
        }

        private FactionCollabSetting AddFactionRow(int factionId)
        {
            FactionCollabSetting row = new FactionCollabSetting();
            row.FactionId = factionId;
            if (_factions == null)
            {
                _factions = new List<FactionCollabSetting>();
            }
            _factions.Add(row);
            return row;
        }

        /// <summary>factionId 对应的那一行，没有就返回 null（调用方据此回退到全局默认值）。</summary>
        private FactionCollabSetting RowForFaction(int factionId)
        {
            try
            {
                if (factionId <= 0 || _factions == null)
                {
                    return null;
                }
                for (int i = 0; i < _factions.Count; i++)
                {
                    FactionCollabSetting row = _factions[i];
                    if (row != null && row.FactionId == factionId)
                    {
                        return row;
                    }
                }
                return null;
            }
            catch (Exception e)
            {
                RimLog.Error(CollabSettings.Prefix + " collab: faction lookup failed faction=" + factionId + ": " + e.Message);
                return null;
            }
        }

        /// <summary>
        /// 老档迁移：**按地块的行 → 该地块主人派系的行**。
        ///
        /// 规则（写死在这里，报告里同一份）：
        ///   · 一行地块 old(tileId, crossOrder, materialShare) → 查 tileId 这块地属于哪个派系
        ///     （世界地图上的 Settlement，同一口径见 <see cref="CollabSettings.FactionOfTile"/>）；
        ///   · 那个派系还没有按派系的行 → 用这一行的值建一行；
        ///   · 那个派系**已经有**按派系的行（玩家在新版里点过勾）→ 不覆盖，新值优先；
        ///   · 查不到地块主人、或者老的按地块表是空的 → 不建行，那个派系就落回全局默认值
        ///     （新档是 false，也就是"没同意"）。
        ///
        /// 为什么不在 ExposeData 里直接迁：读档那一刻世界地图（Find.WorldObjects）可能还没就绪，
        /// 强行迁会把"查不到主人"当成"没设置"永久写死。所以挂个标记，第一次查值时补；
        /// 世界还没就绪就下次再试。
        /// </summary>
        private void EnsureMigrated()
        {
            if (!_migratePending)
            {
                return;
            }
            if (Find.WorldObjects == null)
            {
                return; // 世界还没就绪，留着下次
            }
            _migratePending = false;
            try
            {
                if (_tiles == null || _tiles.Count == 0)
                {
                    RimLog.Message(CollabSettings.Prefix + " collab: legacy save has no per-tile rows, nothing to migrate");
                    return;
                }
                int migrated = 0;
                int orphan = 0;
                for (int i = 0; i < _tiles.Count; i++)
                {
                    TileCollabSetting tile = _tiles[i];
                    if (tile == null || tile.TileId < 0)
                    {
                        continue;
                    }
                    int factionId = CollabSettings.FactionOfTile(tile.TileId);
                    if (factionId <= 0)
                    {
                        orphan++;
                        continue;
                    }
                    if (RowForFaction(factionId) != null)
                    {
                        continue; // 玩家在新版里点过，新值优先
                    }
                    FactionCollabSetting row = AddFactionRow(factionId);
                    row.CrossOrderCollab = tile.CrossOrderCollab;
                    row.MaterialShare = tile.MaterialShare;
                    migrated++;
                }
                RimLog.Message(CollabSettings.Prefix + " collab: migrated " + migrated +
                               " legacy per-tile row(s) to per-faction rows, " + orphan +
                               " row(s) skipped (no settlement on that tile)");
            }
            catch (Exception e)
            {
                RimLog.Error(CollabSettings.Prefix + " collab: legacy migration failed: " + e.Message);
            }
        }

        /// <summary>
        /// 读档后清掉脏行（null、非法地块号 / 非法派系号）。旧档不会产生这种行，这是给"手改过 XML"和
        /// "从更高版本回滚"留的保险：一行坏数据不该让整张表在启动时就抛。
        /// </summary>
        private void Sanitize()
        {
            try
            {
                if (_tiles == null)
                {
                    _tiles = new List<TileCollabSetting>();
                }
                for (int i = _tiles.Count - 1; i >= 0; i--)
                {
                    TileCollabSetting row = _tiles[i];
                    if (row == null || row.TileId < 0)
                    {
                        _tiles.RemoveAt(i);
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Error(CollabSettings.Prefix + " collab: tile table sanitize failed: " + e.Message);
            }
            try
            {
                if (_factions == null)
                {
                    _factions = new List<FactionCollabSetting>();
                }
                for (int i = _factions.Count - 1; i >= 0; i--)
                {
                    FactionCollabSetting row = _factions[i];
                    if (row == null || row.FactionId <= 0)
                    {
                        _factions.RemoveAt(i);
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Error(CollabSettings.Prefix + " collab: faction table sanitize failed: " + e.Message);
            }
        }
    }

    /// <summary>
    /// **一个派系**自己的那两个开关（这才是生效值）。
    ///
    /// 为什么按派系而不是按地块：成对判据要的是"双方各自同意"。按地块存的时候，C 在自己机器上
    /// 勾的只是"C 那块地"，A 那边永远查不到，于是 3 人以上判不出"双方都开了没有"。
    /// 键用派系 loadID：每端的派系 id 由主机分配、所有端一致（PlayerFactionSync）。
    ///
    /// 存成 IExposable + List 而不是 Dictionary：本项目存档里已经有
    /// Scribe_Collections.Look(ref list, ..., LookMode.Deep) 的用法（EscapeReturn.cs:463），
    /// 字典重载没有先例可循；玩家派系是个位数，线性查表够用。
    /// </summary>
    public sealed class FactionCollabSetting : IExposable
    {
        public int FactionId = -1;
        public bool CrossOrderCollab;
        public bool MaterialShare;

        public void ExposeData()
        {
            Scribe_Values.Look(ref FactionId, "factionId", -1);
            Scribe_Values.Look(ref CrossOrderCollab, "crossOrder", false);
            Scribe_Values.Look(ref MaterialShare, "materialShare", false);
        }
    }

    /// <summary>
    /// 老档里"一块地自己的那两个开关"。**现在只当迁移来源读**（见
    /// CollabSettingsGameComponent.EnsureMigrated），运行期不再按它取值。
    ///
    /// 留着不删有两个原因：老存档里这张表还在（删了就是丢数据），以及"从更高版本回滚"
    /// 回来时还能照着它把值捡回来。新档里这张表是空的。
    /// </summary>
    public sealed class TileCollabSetting : IExposable
    {
        public int TileId = -1;
        public bool CrossOrderCollab;
        public bool MaterialShare;

        public void ExposeData()
        {
            Scribe_Values.Look(ref TileId, "tileId", -1);
            Scribe_Values.Look(ref CrossOrderCollab, "crossOrder", false);
            Scribe_Values.Look(ref MaterialShare, "materialShare", false);
        }
    }

    internal static class CollabSettings
    {
        internal const string Prefix = "[PeaceOrWar]";

        internal static void RegisterPatches(Harmony harmony)
        {
            try
            {
                // 装了 Work Tab 的话，工作界面是它自己的窗口类，原版那个方法整段不执行。
                // 按类型名找，找不到就退回原版 —— 两种情况都只挂一个，不会画两遍。
                Type workTab = AccessTools.TypeByName("WorkTab.MainTabWindow_WorkTab");
                MethodInfo target = workTab != null ? AccessTools.Method(workTab, "DoWindowContents") : null;
                string which = workTab != null ? "WorkTab.MainTabWindow_WorkTab" : "";
                if (target == null)
                {
                    target = AccessTools.Method(typeof(MainTabWindow_Work), "DoWindowContents");
                    which = "MainTabWindow_Work (vanilla)";
                }
                if (target == null)
                {
                    RimLog.Error(Prefix + " collab: no work-tab window found — the two collab checkboxes will not show");
                    return;
                }
                harmony.Patch(target,
                    prefix: new HarmonyMethod(typeof(Patch_WorkTabCollabBar), "Prefix"),
                    postfix: new HarmonyMethod(typeof(Patch_WorkTabCollabBar), "Postfix"));
                RimLog.Message(Prefix + " collab: collab bar patched onto " + which +
                               (workTab != null ? " (Work Tab mod detected)" : ""));
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " collab: work-tab patch failed: " + e);
            }
        }

        /// <summary>
        /// 存档里没有这个 component 的时候补一个。RimWorld 的 Game.ExposeData 是按存档里的列表
        /// 重建 components 的，mod 后加的组件必须自己补，否则老存档永远读不到它。
        /// </summary>
        private static CollabSettingsGameComponent Comp()
        {
            if (Current.Game == null)
            {
                return null;
            }
            CollabSettingsGameComponent c = Current.Game.GetComponent<CollabSettingsGameComponent>();
            if (c == null)
            {
                c = new CollabSettingsGameComponent(Current.Game);
                Current.Game.components.Add(c);
            }
            return c;
        }

        /// <summary>
        /// **我自己殖民地那一块地**的地块号。现在只剩一个用处：发包时给老版本对端和日志带一个
        /// 真实地块号（新代码按派系取值，不读这个字段）。
        ///
        /// 为什么不用"当前正在看的图"：主机站在别人的镜像图上时（他在看 B 的殖民地），
        /// 当前图的地块是 B 的。照当前图取地块，随手发一次包就会把 B 那块地的值写进老对端的表。
        /// 所以先按自己的派系找殖民地地块（FactionState.SettlementTileOf，PeerBack 用的同一个口径），
        /// 找不到（刚开局/还没落地）才退到当前图，再不行退回 -1。
        ///
        /// 不 try/catch 会怎样：这里在 UI 每帧的 Postfix 里跑，抛一次整张工作界面就不画了。
        /// </summary>
        internal static int CurrentTileId()
        {
            try
            {
                if (Current.Game == null)
                {
                    return -1;
                }
                int mine = FactionState.SettlementTileOf(FactionState.LocalFactionId());
                if (mine > 0)
                {
                    return mine;
                }
                Map map = Find.CurrentMap;
                // 照 DesignationSync.cs:227/241 的写法读 Map.Tile：它可能是 null（没有所属地块的图）。
                if (map == null || map.Tile == null || !map.Tile.Valid)
                {
                    return -1;
                }
                return map.Tile.tileId;
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " collab: current tile lookup failed: " + e.Message);
                return -1;
            }
        }

        // ---- 按派系查 / 写：这两个态度属于"那个派系自己" ----

        /// <summary>
        /// 一个派系自己有没有勾「跨指令协作」。成对判据（CollabWorkGate.MayWorkOrder）读的就是它。
        /// </summary>
        internal static bool AllowsCrossOrderOfFaction(int factionId)
        {
            try
            {
                CollabSettingsGameComponent c = Comp();
                if (c == null)
                {
                    return false;
                }
                return c.CrossOrderForFaction(factionId);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// **按地块**查：这块地的主人同不同意跨指令协作。
        ///
        /// 只留给没有派系号的调用点 —— 目前是 Net\GodModeRelay.cs:150（不在本次可改范围内，
        /// 它手里只有地块号）。实现是"先把地块翻成主人派系，再查那个派系"。
        ///
        /// 新代码一律用 <see cref="AllowsCrossOrderOfFaction"/>：这套规则是成对的，单问一个人没有意义。
        /// </summary>
        internal static bool AllowsCrossOrder(int tileId)
        {
            return AllowsCrossOrderOfFaction(FactionOfTile(tileId));
        }

        /// <summary>
        /// 材料主人这一侧有没有勾「物资共用」。Q = 材料主人派系。
        /// 只有一侧：材料在图主仓库里，"我允许别人用"不需要对方也开（敌对另算，那是抢）。
        /// </summary>
        internal static bool AllowsMaterialShare(int ownerFactionId)
        {
            try
            {
                CollabSettingsGameComponent c = Comp();
                if (c == null)
                {
                    return false;
                }
                return c.MaterialShareForFaction(ownerFactionId);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 地块 → 这块地的主人派系（世界地图上的 Settlement）。查不到返回 0。
        /// 就是 FactionState.SettlementTileOf 的反向，口径同一个：一个玩家派系一栋据点。
        /// </summary>
        internal static int FactionOfTile(int tileId)
        {
            try
            {
                if (tileId < 0 || Find.WorldObjects == null)
                {
                    return 0;
                }
                List<Settlement> settlements = Find.WorldObjects.Settlements;
                if (settlements == null)
                {
                    return 0;
                }
                for (int i = 0; i < settlements.Count; i++)
                {
                    Settlement s = settlements[i];
                    if (s != null && s.Faction != null && s.Tile.tileId == tileId)
                    {
                        return s.Faction.loadID;
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " collab: tile owner lookup failed tile=" + tileId + ": " + e.Message);
            }
            return 0;
        }

        internal static void SetCrossOrder(int factionId, bool on)
        {
            try
            {
                CollabSettingsGameComponent c = Comp();
                if (c == null || factionId <= 0)
                {
                    return;
                }
                if (c.CrossOrderForFaction(factionId) == on)
                {
                    // 没变化就不发包：每次点勾都广播一遍会把"谁改了什么"刷满日志。
                    return;
                }
                c.SetCrossOrderForFaction(factionId, on);
                RimLog.Message(Prefix + " collab: cross-order collaboration " + (on ? "ON" : "OFF") +
                               " faction=" + factionId +
                               " (I let others take my orders, and I am willing to take theirs)");
                Broadcast(factionId);
            }
            catch (Exception e)
            {
                // 这里挂在 UI 帧回调上：抛出去会让整个工作界面停止绘制，勾也点不动了。
                RimLog.Error(Prefix + " collab: set cross-order failed faction=" + factionId + ": " + e.Message);
            }
        }

        internal static void SetMaterialShare(int factionId, bool on)
        {
            try
            {
                CollabSettingsGameComponent c = Comp();
                if (c == null || factionId <= 0)
                {
                    return;
                }
                if (c.MaterialShareForFaction(factionId) == on)
                {
                    return;
                }
                c.SetMaterialShareForFaction(factionId, on);
                RimLog.Message(Prefix + " collab: material sharing " + (on ? "ON" : "OFF") +
                               " faction=" + factionId +
                               " (others may use my stock without losing goodwill)");
                Broadcast(factionId);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " collab: set material-share failed faction=" + factionId + ": " + e.Message);
            }
        }

        /// <summary>
        /// 把**我这个派系**的当前态度告诉所有端。
        ///
        /// 主机：直接广播给所有 peer（不只是主机自己知道 —— 3 人以上每一端都要拿到所有人的值）。
        /// 客户端：只有一条到主机的连接，所以发给主机，由 Session.RelayCollabSettings
        /// （Session.cs:2190）再扇出给其他所有 peer —— 就是 MapStateSync.Route 那套"只有主机转发"。
        ///
        /// TileId 仍然带一个真实地块号，只为两件事：老版本对端还按地块落、日志好对账。
        /// 新代码不读它（按派系读）。
        /// </summary>
        internal static void Broadcast(int factionId)
        {
            try
            {
                NetManager net = Session.Net;
                if (net == null || factionId <= 0)
                {
                    return;
                }
                CollabSettingsGameComponent c = Comp();
                if (c == null)
                {
                    return;
                }
                CollabSettingsMessage msg = new CollabSettingsMessage
                {
                    FactionId = factionId,
                    OwnerFactionId = factionId,
                    TileId = CurrentTileId(),
                    CrossOrderCollab = c.CrossOrderForFaction(factionId),
                    MaterialShare = c.MaterialShareForFaction(factionId),
                };
                if (Session.IsServer)
                {
                    net.Broadcast(NetCodec.Pack(NetCodec.IdCollabSettings, msg));
                }
                else if (Session.IsClient && Session.HandshakeOk)
                {
                    Session.SendToHost(NetCodec.IdCollabSettings, msg);
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " collab: broadcast failed: " + e.Message);
            }
        }

        /// <summary>
        /// 这条「协作同意」包能不能信。三条路：
        ///   1) peer == null：本机自己产生（本地直调），一律放行；
        ///   2) 直连且"我是谁"对得上：主机侧能真的核对（PeerMayClaim，查握手时登记的派系）；
        ///   3) 主机转发并盖了章（<see cref="CollabSettingsMessage.VerifiedByHost"/>）：客户端认章不认表。
        ///      为什么必须有第 3 条：客户端上没有"连接→派系"这张表（PlayerFactionSync.AssignedFactions
        ///      只在主机端填），硬查 PeerMayClaim 必然 false，主机转发过来的同意值会被整条拒掉，
        ///      成对判据里"对方那半"永远 false。口径与 DesignationSync.cs:358 / MapEnter.cs:422 一致。
        ///      主机自己收到盖了章的包是不可能的（它自己就是盖章的人），当成冒充丢掉。
        /// </summary>
        internal static bool MayTrustSettings(NetPeer peer, CollabSettingsMessage m)
        {
            try
            {
                if (m == null)
                {
                    return false;
                }
                if (peer == null)
                {
                    return true;
                }
                int factionId = m.FactionId > 0 ? m.FactionId : m.OwnerFactionId;
                if (PlayerFactionSync.PeerMayClaim(peer, factionId))
                {
                    return true;
                }
                if (m.VerifiedByHost)
                {
                    if (Session.IsServer)
                    {
                        RimLog.Warning(Prefix + " collab: stamped settings arrived on the host itself, ignoring the stamp");
                        return false;
                    }
                    return true;
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        internal static void Handle(NetPeer peer, CollabSettingsMessage m)
        {
            try
            {
                if (m == null)
                {
                    return;
                }
                // 这份同意是谁的：新版用 FactionId；老对端只有 OwnerFactionId（那时它就是发包人自己）。
                int factionId = m.FactionId > 0 ? m.FactionId : m.OwnerFactionId;
                if (factionId <= 0)
                {
                    RimLog.Error(Prefix + " collab: REJECTED settings without a faction id");
                    return;
                }
                // 只有"这个派系自己的机器"能改它的同意值（用户选"甲"：全都加校验）。
                // 不加的话，任何一端填上别人的派系号，就能替别人把「物资共用」打开。
                // 三条路见 MayTrustSettings：本机自己产生 / 直连且派系对得上 / 主机转发时盖了章。
                if (!MayTrustSettings(peer, m))
                {
                    RimLog.Error(Prefix + " collab: REJECTED settings from peer claiming faction=" +
                                 factionId + " tile=" + m.TileId);
                    return;
                }
                CollabSettingsGameComponent c = Comp();
                if (c == null)
                {
                    return;
                }
                c.SetCrossOrderForFaction(factionId, m.CrossOrderCollab);
                c.SetMaterialShareForFaction(factionId, m.MaterialShare);
                RimLog.Message(Prefix + " collab settings from faction=" + factionId +
                               " tile=" + m.TileId +
                               " crossOrder=" + m.CrossOrderCollab + " materialShare=" + m.MaterialShare);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " collab: handle failed: " + e.Message);
            }
        }
    }

    /// <summary>
    /// 工作界面顶上那两行。照原版 mod 加工作类型的做法，但放在表头之上而不是塞进工作类型列表：
    /// 塞进列表要改 PawnColumnTable 的数据源，改坏了整张表都不显示；放顶上只是让表格少 30 像素高。
    ///
    /// 2026-12-04：这一条原来只挂原版的 `MainTabWindow_Work`，但用户装了 **Work Tab**（Fluffy），
    /// 它的 `WorkTab.MainTabWindow_WorkTab` 直接继承 `MainTabWindow_PawnTable` 并 override 了
    /// DoWindowContents，**根本不会走到原版那个方法** —— 所以补丁挂上了、类也没报错，但两行字
    /// 永远不会画出来。现在由 `CollabSettings.RegisterPatches` 在运行时判断该挂哪一个。
    /// </summary>
    // 注意：这里**故意不加** [HarmonyPatch] 特性。挂哪个方法要看运行时装没装 Work Tab，
    // 由 CollabSettings.RegisterPatches 决定；加了特性反而会被逐类挂载顺手挂到原版上，
    // 没装 Work Tab 时就画两遍。
    public static class Patch_WorkTabCollabBar
    {
        private const float BarHeight = 28f;
        private static Rect _bar;

        static void Prefix(ref Rect rect)
        {
            _bar = new Rect(rect.x, rect.y, rect.width, BarHeight);
            rect = new Rect(rect.x, rect.y + BarHeight + 2f, rect.width, rect.height - BarHeight - 2f);
        }

        /// <summary>
        /// 用户 2026-12-10：这一行原来跟原版工作界面上那排按钮重合，整体往右挪 10 个汉字的位置。
        ///
        /// 宽度不写死像素：量一个"汉"字有多大就乘 10（随字号和字体走）。某些语言下当前字体里
        /// 没有"汉"这个字形、量出来是 0，退回用"W"的宽度 —— 常用字体里 W 已经很接近一个方块字宽。
        /// 两个都量不出来（理论上不会）才用 LineHeight 估：一个方块字大约 0.75 行高。
        /// </summary>
        private static float TenHanWidth()
        {
            float han = Text.CalcSize("汉").x;
            if (han > 0f)
            {
                return han * 10f;
            }
            float w = Text.CalcSize("W").x;
            if (w > 0f)
            {
                return w * 10f;
            }
            return Text.LineHeight * 0.75f * 10f;
        }

        static void Postfix()
        {
            try
            {
                // 这里原来还有 `!Session.IsServer → return`。结果是：只要你不是主机，
                // 工作界面顶上这两行永远不画 —— 用户 2026-12-04 03:2x 报的"允许跨指令协作不见了"
                // 就是这个（补丁挂上了，但被这一句挡住了）。
                if (Current.Game == null)
                {
                    return;
                }
                CollabSettingsGameComponent c = Current.Game.GetComponent<CollabSettingsGameComponent>();
                if (c == null)
                {
                    return;
                }
                // 这两个勾读写的是**我自己派系**的态度，不是"我正在看的那张图"的：
                // 用户要的是"双方开启"—— A 在自己机器上勾一次、B 在自己机器上勾一次，两边才算开。
                // 没有派系（还没落地/还没收到主机分配）时画不了，因为这两个值没有归属。
                int factionId = FactionState.LocalFactionId();
                if (factionId <= 0)
                {
                    return;
                }

                float shift = TenHanWidth();
                float w = _bar.width / 2f - 4f;
                Rect left = new Rect(_bar.x + shift, _bar.y, w, BarHeight);
                Rect right = new Rect(_bar.x + shift + w + 8f, _bar.y, w, BarHeight);

                bool cross = c.CrossOrderForFaction(factionId);
                Widgets.CheckboxLabeled(left, "PeaceOrWar 跨指令协作", ref cross);
                if (cross != c.CrossOrderForFaction(factionId))
                {
                    CollabSettings.SetCrossOrder(factionId, cross);
                }

                bool share = c.MaterialShareForFaction(factionId);
                Widgets.CheckboxLabeled(right, "PeaceOrWar 物资共用", ref share);
                if (share != c.MaterialShareForFaction(factionId))
                {
                    CollabSettings.SetMaterialShare(factionId, share);
                }

                TooltipHandler.TipRegion(left,
                    "我同意跟别人互换指令：别人能接我下的单，我也愿意接别人的单。\n" +
                    "要双方都勾上、并且两边不敌对才真的能互相接活；只勾一边不生效。\n" +
                    "敌对（含开战）时一律不互通。");
                TooltipHandler.TipRegion(right,
                    "别人用我的材料不扣好感。\n" +
                    "敌对、或者对方是进攻进我的图时照扣，不看这个勾。");
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] collab: work tab bar failed: " + e.Message);
            }
        }
    }
}
