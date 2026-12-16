using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 「谁的标记谁的人干」——访问方在别人图上干活的口径（用户 2026-12-04 定，2026-12-10 改成成对判）：
    ///
    ///   1. 标记有主。A 在 B 图上标的砍伐，就是 A 的指令。
    ///   2. **自己下的标记，自己的人任何时候都干**，不用开任何开关，进攻状态也干。
    ///   3. 对方下的标记：两边**各自**勾了跨指令协作、且两边不敌对，才互相能接（成对，见
    ///      <see cref="MayWorkOrder"/>）。只开一边不放行 —— 上一版是单边判据，注释里那句话
    ///      "对方下的标记只有跨指令协作=开且不敌对才让干"在实现里只查了图主一块地的开关。
    ///   4. 没有标记的闲活（搬运、扫地）按第 3 条办，归属算图主派系的。
    ///   5. A 的人全没了（死光 / 撤走）→ A 留在 B 图上的标记自动撤掉。
    ///
    /// 为什么需要自己记账：原版 `Designation` 只有 def + 目标，**没有主人这个字段**。
    /// 所以这里维护一张「地块 + 标记类型 + 目标 → 派系」的表，跟着存档走。
    ///
    /// 为什么不能一刀切：上一版是"访问者跳过一切工作"，结果 A 自己的人连自己标的活也不干
    /// （用户 2026-12-04 报：「标了砍伐，真图出现了，但人不去砍」）。现在改成按目标判。
    /// </summary>
    internal static class CollabWorkGate
    {
        internal const string Prefix = "[PeaceOrWar]";

        // ---- 归属账（跟着存档走）--------------------------------------------------

        internal sealed class LedgerComponent : GameComponent
        {
            public Dictionary<string, int> ByKey = new Dictionary<string, int>();

            public LedgerComponent(Game game)
            {
            }

            public override void ExposeData()
            {
                Scribe_Collections.Look(ref ByKey, "peaceorwarDesignationOwners", LookMode.Value, LookMode.Value);
                if (ByKey == null)
                {
                    ByKey = new Dictionary<string, int>();
                }
            }
        }

        private static LedgerComponent Comp()
        {
            if (Current.Game == null)
            {
                return null;
            }
            LedgerComponent c = Current.Game.GetComponent<LedgerComponent>();
            if (c == null)
            {
                c = new LedgerComponent(Current.Game);
                Current.Game.components.Add(c);
            }
            return c;
        }

        private static string KeyOfThing(int tile, string defName, int thingId)
        {
            return tile + "|" + defName + "|t" + thingId;
        }

        private static string KeyOfCell(int tile, string defName, IntVec3 c)
        {
            return tile + "|" + defName + "|c" + c.x + "," + c.z;
        }

        /// <summary>记下"这条标记是谁下的"。factionId 为 0 时删掉这条记录。</summary>
        internal static void Tag(Map map, Designation des, int factionId)
        {
            try
            {
                if (map == null || des == null || des.def == null)
                {
                    return;
                }
                LedgerComponent c = Comp();
                if (c == null)
                {
                    return;
                }
                int tile = map.Tile.tileId;
                string key = des.target.HasThing && des.target.Thing != null
                             ? KeyOfThing(tile, des.def.defName, des.target.Thing.thingIDNumber)
                             : KeyOfCell(tile, des.def.defName, des.target.Cell);
                if (factionId <= 0)
                {
                    c.ByKey.Remove(key);
                    return;
                }
                c.ByKey[key] = factionId;
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " collab gate: tag failed: " + e.Message);
            }
        }

        private static int OwnerOfKey(string key)
        {
            try
            {
                LedgerComponent c = Comp();
                if (c == null || string.IsNullOrEmpty(key))
                {
                    return 0;
                }
                int id;
                return c.ByKey.TryGetValue(key, out id) ? id : 0;
            }
            catch
            {
                return 0;
            }
        }

        // ---- 工作闸：按目标判 -----------------------------------------------------

        /// <summary>
        /// 干活人派系 P 能不能干"归属派系 Q"的这条指令。**整套协作规则只有这一处判**：
        ///
        ///   P == Q                 → 放行（自己下的自己干，任何状态、任何开关都干）
        ///   P 与 Q 敌对            → 拦（敌对一票否决，两个勾都不生效）
        ///   同意(P) 且 同意(Q)     → 放行（双向；只开一边不放行）
        ///   其余                   → 拦
        ///
        /// 「同意(f)」= 那个派系自己在自己的存档里勾了跨指令协作（CollabSettings 按派系查）。
        ///
        /// orderOwnerFactionId &lt;= 0 = 这条活没有登记归属（搬运、扫地、没标过的标记）→ 按图主派系算。
        ///
        /// Q 不是玩家派系（NPC 建筑、别的 mod 自己挂派系的物件）时**不进这套规则**，直接放行交
        /// 原版判：这套规则约束的是玩家之间互换指令，"NPC 同不同意"没有意义；改动前那条
        /// `MayWorkForOwner` 在自家图（owner == pawn.Faction）上也是一路放行的，这里保持原样。
        /// </summary>
        internal static bool MayWorkOrder(Pawn worker, int orderOwnerFactionId)
        {
            try
            {
                if (worker == null || worker.Faction == null)
                {
                    return false;
                }
                int p = worker.Faction.loadID;
                int q = orderOwnerFactionId;
                if (q <= 0)
                {
                    Map map = worker.Map;
                    Faction mapOwner = map != null ? map.ParentFaction : null;
                    q = mapOwner != null ? mapOwner.loadID : 0;
                }
                if (q <= 0)
                {
                    return false; // 连"这是谁的活"都说不出来，不放行
                }
                if (p == q)
                {
                    return true;
                }
                Faction owner = FactionState.FindFaction(q);
                if (owner == null)
                {
                    return false;
                }
                if (!FactionState.IsPlayerFaction(owner))
                {
                    return true; // NPC 的活不归这套规则管
                }
                Faction mine = worker.Faction;
                // 敌对一票否决，两个方向都看：只读一个方向的话，"A 对 B 敌对、B 对 A 还没跟上"
                // 这个窗口里会放行 —— 原版 ApplyWar / TryAffectGoodwillWith 都写两个方向，
                // 窗口很小，但这一条本来就是"宁可拦错"的那种。
                if (mine.HostileTo(owner) || owner.HostileTo(mine))
                {
                    return false;
                }
                return CollabSettings.AllowsCrossOrderOfFaction(p) && CollabSettings.AllowsCrossOrderOfFaction(q);
            }
            catch
            {
                // 找活钩子绝不能把游戏搞崩：出错按"拦"处理（默认拒绝，不是默认放行）。
                return false;
            }
        }

        /// <summary>
        /// 每个 WorkGiver 的 HasJobOnThing / HasJobOnCell 都挂这一个 Postfix。
        /// 用 __args 取值而不是形参名，避免"原版/别的 mod 形参名不一样"导致绑定失败。
        /// </summary>
        internal static void Postfix(WorkGiver __instance, object[] __args, ref bool __result)
        {
            try
            {
                if (!__result || __args == null || __args.Length < 2)
                {
                    return;
                }
                Pawn pawn = __args[0] as Pawn;
                if (pawn == null || pawn.Map == null || pawn.Faction == null)
                {
                    return;
                }
                Map map = pawn.Map;
                if (MapMirror.IsMirror(map))
                {
                    return; // 镜像图不计算，交给图主那端判
                }
                if (!CollabRules.IsVisitorOnSomeoneElsesMap(pawn))
                {
                    return; // 不是访问者
                }
                int tile = map.Tile.tileId;
                int mine = pawn.Faction.loadID;

                object second = __args[1];
                Thing thing = second as Thing;

                // 自己的东西（自己的蓝图、框架、自己的尸体……）永远能碰。
                if (thing != null && thing.Faction != null && thing.Faction.loadID == mine)
                {
                    return;
                }

                string key = null;
                if (thing != null)
                {
                    key = FindKeyForThing(tile, thing);
                }
                else if (second is IntVec3)
                {
                    key = FindKeyForCell(tile, (IntVec3)second);
                }

                // 这条活归谁：登记过就是登记的那个派系；没登记（0）= 图主派系的闲活。
                // 到这里为止一条分支都没少：原来的单边放行（"协作开着、不敌对 → 全放"）删掉了，
                // 由 MayWorkOrder 一次判完（自己东西 / 自己的标记 / 敌对 / 双向同意）。
                int orderOwner = 0;
                if (!string.IsNullOrEmpty(key))
                {
                    orderOwner = OwnerOfKey(key);
                }
                if (MayWorkOrder(pawn, orderOwner))
                {
                    return;
                }

                __result = false;
            }
            catch
            {
                // 找活钩子绝不能把游戏搞崩：出错就按原版结果走。
            }
        }

        /// <summary>这个目标上有没有登记过归属；有就返回对应的键（任意 def 取第一个）。</summary>
        private static string FindKeyForThing(int tile, Thing t)
        {
            try
            {
                LedgerComponent c = Comp();
                if (c == null || t == null)
                {
                    return null;
                }
                string suffix = "|t" + t.thingIDNumber;
                string head = tile + "|";
                foreach (KeyValuePair<string, int> kv in c.ByKey)
                {
                    if (kv.Key.Length > head.Length && kv.Key.StartsWith(head, StringComparison.Ordinal)
                        && kv.Key.EndsWith(suffix, StringComparison.Ordinal))
                    {
                        return kv.Key;
                    }
                }
                return null;
            }
            catch
            {
                return null;
            }
        }

        private static string FindKeyForCell(int tile, IntVec3 cell)
        {
            try
            {
                LedgerComponent c = Comp();
                if (c == null)
                {
                    return null;
                }
                string suffix = "|c" + cell.x + "," + cell.z;
                string head = tile + "|";
                foreach (KeyValuePair<string, int> kv in c.ByKey)
                {
                    if (kv.Key.Length > head.Length && kv.Key.StartsWith(head, StringComparison.Ordinal)
                        && kv.Key.EndsWith(suffix, StringComparison.Ordinal))
                    {
                        return kv.Key;
                    }
                }
                return null;
            }
            catch
            {
                return null;
            }
        }

        // ---- 登记补丁：枚举所有 WorkGiver 的 HasJobOnThing / HasJobOnCell --------------

        internal static void RegisterPatches(Harmony harmony)
        {
            int patched = 0;
            int failed = 0;
            try
            {
                foreach (Type type in AccessTools.AllTypes())
                {
                    if (type == null || !typeof(WorkGiver).IsAssignableFrom(type) || type.IsAbstract)
                    {
                        continue;
                    }
                    patched += TryPatchOne(harmony, type, "HasJobOnThing", ref failed);
                    patched += TryPatchOne(harmony, type, "HasJobOnCell", ref failed);
                }
                RimLog.Message(Prefix + " collab gate: work gates patched=" + patched + " failed=" + failed);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " collab gate: register failed: " + e);
            }
        }

        private static int TryPatchOne(Harmony harmony, Type type, string method, ref int failed)
        {
            try
            {
                MethodInfo mi = AccessTools.DeclaredMethod(type, method);
                if (mi == null)
                {
                    return 0;
                }
                harmony.Patch(mi, postfix: new HarmonyMethod(typeof(CollabWorkGate), "Postfix"));
                return 1;
            }
            catch (Exception e)
            {
                failed++;
                RimLog.Warning(Prefix + " collab gate: " + type.Name + "." + method + " not patched: " + e.Message);
                return 0;
            }
        }

        // ---- 5. 人走了，标记跟着撤 -------------------------------------------------

        private static long _lastSweepMs;

        internal static void Tick()
        {
            try
            {
                if (Current.Game == null || Current.Game.Maps == null)
                {
                    return;
                }
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (now - _lastSweepMs < 5000L)
                {
                    return;
                }
                _lastSweepMs = now;
                LedgerComponent c = Comp();
                if (c == null || c.ByKey.Count == 0)
                {
                    return;
                }
                List<Map> maps = Current.Game.Maps;
                for (int i = 0; i < maps.Count; i++)
                {
                    Map map = maps[i];
                    if (map == null || MapMirror.IsMirror(map) || map.ParentFaction == null)
                    {
                        continue;
                    }
                    int tile = map.Tile.tileId;
                    // 这张图上现在还有哪些派系的人
                    HashSet<int> present = new HashSet<int>();
                    IReadOnlyList<Pawn> pawns = map.mapPawns != null ? map.mapPawns.AllPawnsSpawned : null;
                    if (pawns != null)
                    {
                        for (int k = 0; k < pawns.Count; k++)
                        {
                            Pawn p = pawns[k];
                            if (p != null && p.Faction != null)
                            {
                                present.Add(p.Faction.loadID);
                            }
                        }
                    }
                    SweepMap(map, tile, present, map.ParentFaction.loadID);
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " collab gate: sweep failed: " + e.Message);
            }
        }

        private static void SweepMap(Map map, int tile, HashSet<int> present, int mapOwnerId)
        {
            try
            {
                LedgerComponent c = Comp();
                if (c == null || map.designationManager == null)
                {
                    return;
                }
                string head = tile + "|";
                List<string> gone = null;
                foreach (KeyValuePair<string, int> kv in c.ByKey)
                {
                    if (!kv.Key.StartsWith(head, StringComparison.Ordinal))
                    {
                        continue;
                    }
                    int owner = kv.Value;
                    if (owner == mapOwnerId || owner == 0)
                    {
                        continue; // 图主自己的标记不归这里管
                    }
                    if (present.Contains(owner))
                    {
                        continue; // 他的人还在图上
                    }
                    if (gone == null)
                    {
                        gone = new List<string>();
                    }
                    gone.Add(kv.Key);
                }
                if (gone == null)
                {
                    return;
                }
                // 把这些人的标记真的从图上撤掉（用户选的是①：人走了标记自动撤）
                int removed = 0;
                List<Designation> all = new List<Designation>(map.designationManager.AllDesignations);
                for (int i = 0; i < gone.Count; i++)
                {
                    string key = gone[i];
                    for (int d = 0; d < all.Count; d++)
                    {
                        Designation des = all[d];
                        if (des == null || des.def == null)
                        {
                            continue;
                        }
                        string k = des.target.HasThing && des.target.Thing != null
                                   ? KeyOfThing(tile, des.def.defName, des.target.Thing.thingIDNumber)
                                   : KeyOfCell(tile, des.def.defName, des.target.Cell);
                        if (k != key)
                        {
                            continue;
                        }
                        bool prevApplyingRemote = DesignationSync.ApplyingRemote;
                        DesignationSync.ApplyingRemote = true;
                        try
                        {
                            map.designationManager.RemoveDesignation(des);
                            removed++;
                        }
                        finally
                        {
                            // 还原成**进入前**的值，不硬写 false：这条清扫有可能正好在
                            // DesignationSync.Apply（替访问方落地，那段里这个开关是开着的）里被
                            // 调度到。硬写 false 会让"正在替别人落地"的那一段突然失去抑制，
                            // 它随后的 AddDesignation 就会被当成图主自己又标了一次，回显两遍。
                            // 同一条规矩见 DesignationSync.EchoAdd / EchoRemove 的 prev 写法。
                            DesignationSync.ApplyingRemote = prevApplyingRemote;
                        }
                        all.RemoveAt(d);
                        d--;
                        break;
                    }
                    c.ByKey.Remove(key);
                }
                RimLog.Message(Prefix + " collab gate: tile=" + tile + " removed " + removed +
                               " designation(s) left by owners who are no longer on the map");
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " collab gate: sweep map failed: " + e.Message);
            }
        }
    }
}
