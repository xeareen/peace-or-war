using System;
using System.Collections.Generic;
using HarmonyLib;
using LiteNetLib;
using RimWorld;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 工作台清单（Bill）同步：新增 / 删除 / 暂停 / 改数量 / 改重复模式。
    ///
    /// 原版入口（已核实）：
    ///   · 新增：RimWorld\ITab_Bills.cs:114-115（`Bill bill2 = recipe.MakeNewBill(precept);
    ///     SelTable.billStack.AddBill(bill2);`）与 :67-69（粘贴剪贴板那张单）。
    ///     最后都落到 BillStack.AddBill（RimWorld\BillStack.cs:69-73）。
    ///   · 删除：BillStack.Delete（:75-80），Bills 界面上的叉（Bill.cs:347-351）和
    ///     Bill_Medical 的自删（Bill_Medical.cs:145）都走它。
    ///   · 暂停：`Bill.suspended`，开关在那个叉旁边的 Suspend 按钮里（Bill.cs:371-375）。
    ///   · 改数量 / 改重复模式 / 目标数：Bill_Production.DoConfigInterface（Bill_Production.cs:266-327）
    ///     和 DoStatusLineInterface（:338-344，Unpause）。
    ///
    /// 为什么把"暂停/数量/重复模式"挂在 Bill.DoInterface 上：这三样在 1.7 里**没有任何方法**，
    /// 全是界面代码直接写公有字段（Bill.cs:373 `suspended = !suspended`、
    /// Bill_Production.cs:285-320 直接改 repeatMode / repeatCount / targetCount）。
    /// 没有面 API 可挂，就挂"界面每次画这张单"这一刻：DoInterface 内部**会**调用
    /// DoConfigInterface 和 DoStatusLineInterface（Bill.cs:345、:382），所以一个钩子覆盖三处。
    /// 比对快照，只有真的变了才发。
    ///
    /// 第一版做对的核心字段：工作台定位、RecipeDef、数量（repeatCount / targetCount）、
    /// 重复模式、暂停位（suspended / paused）。没做的见交付里"没做"一节
    /// （材质/材料筛选 ingredientFilter、技能区间 allowedSkillRange、风格 style、
    ///  存放模式 storeMode、允许的工人 pawnRestriction 等）。
    /// </summary>
    internal static class BillSync
    {
        private const string Prefix = MapStateSync.Prefix;

        private static int _batchSeq;
        private static int _sent;
        private static int _applied;
        private static int _missing;

        // ---- 快照：只有"这一帧画出来的值和上一帧不一样"才发 -------------------------

        private sealed class Snap
        {
            public bool Suspended;
            public BillRepeatModeDef Mode;
            public int RepeatCount;
            public int TargetCount;
            public int Unpause;
            public bool PauseWhenSatisfied;
            public bool Paused;

            public bool SameAs(Snap other)
            {
                return other != null && Suspended == other.Suspended && ReferenceEquals(Mode, other.Mode) &&
                       RepeatCount == other.RepeatCount && TargetCount == other.TargetCount &&
                       Unpause == other.Unpause && PauseWhenSatisfied == other.PauseWhenSatisfied &&
                       Paused == other.Paused;
            }
        }

        private static readonly Dictionary<Bill, Snap> Snaps = new Dictionary<Bill, Snap>();

        private static Snap SnapOf(Bill bill)
        {
            Snap s = new Snap();
            if (bill == null)
            {
                return s;
            }
            s.Suspended = bill.suspended;
            Bill_Production p = bill as Bill_Production;
            if (p != null)
            {
                s.Mode = p.repeatMode;
                s.RepeatCount = p.repeatCount;
                s.TargetCount = p.targetCount;
                s.Unpause = p.unpauseWhenYouHave;
                s.PauseWhenSatisfied = p.pauseWhenSatisfied;
                s.Paused = p.paused;
            }
            return s;
        }

        /// <summary>落地之后把快照刷成落地后的值：否则下一帧界面一比就"发现变了"，又发一条回去。</summary>
        private static void NoteApplied(Bill bill)
        {
            try
            {
                if (bill == null)
                {
                    return;
                }
                if (Snaps.Count > 2000)
                {
                    Snaps.Clear();
                }
                Snaps[bill] = SnapOf(bill);
            }
            catch
            {
            }
        }

        // ---- 发送侧 -------------------------------------------------------------

        /// <summary>工作台定位：东西的原始 thingID + 所在格号（thingID 对不上时的退路）。</summary>
        private static void FillGiver(BillSyncMessage m, IBillGiver giver, Map map)
        {
            Thing thing = giver as Thing;
            if (thing != null)
            {
                m.GiverThingId = MapStateSync.ToWireThingId(thing, map);
                if (thing.Spawned && thing.Position.IsValid && map.cellIndices.Contains(thing.Position))
                {
                    m.GiverCell = map.cellIndices.CellToIndex(thing.Position);
                }
            }
        }

        private static void CaptureSettings(Bill bill, BillSyncMessage m)
        {
            if (bill == null)
            {
                return;
            }
            m.HasSettings = true;
            m.Suspended = bill.suspended;
            Bill_Production p = bill as Bill_Production;
            if (p != null)
            {
                m.RepeatMode = p.repeatMode != null ? p.repeatMode.defName : "";
                m.RepeatCount = p.repeatCount;
                m.TargetCount = p.targetCount;
                m.UnpauseWhenYouHave = p.unpauseWhenYouHave;
                m.PauseWhenSatisfied = p.pauseWhenSatisfied;
                m.Paused = p.paused;
            }
        }

        private static void Send(BillSyncMessage m, string why)
        {
            try
            {
                if (m == null || m.TileId < 0)
                {
                    return;
                }
                m.SenderFactionId = FactionState.LocalFactionId();
                m.BatchId = NextBatchId();
                if (Session.IsServer)
                {
                    Handle(null, m);
                }
                else if (Session.IsClient && Session.HandshakeOk)
                {
                    Session.SendToHost(NetCodec.IdBillSync, m);
                }
                else
                {
                    RimLog.Warning(Prefix + " bill: no link, dropped tile=" + m.TileId + " kind=" + m.Kind +
                                   " recipe=" + m.Recipe);
                    return;
                }
                _sent++;
                RimLog.Message(Prefix + " bill " + m.Kind + " sent id=" + m.BatchId + " tile=" + m.TileId +
                               " giver=" + m.GiverThingId + " recipe=" + m.Recipe + " index=" + m.Index +
                               " mode=" + m.RepeatMode + " repeat=" + m.RepeatCount +
                               " target=" + m.TargetCount + " suspended=" + m.Suspended +
                               " why=" + why + " (running sent=" + _sent + ")");
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " bill: send failed: " + e);
            }
        }

        private static int NextBatchId()
        {
            _batchSeq++;
            if (_batchSeq <= 0)
            {
                _batchSeq = 1;
            }
            return _batchSeq;
        }

        // ---- 钩子入口 -----------------------------------------------------------

        /// <summary>AddBill：镜像图上新增 → 发出去、本地不落账；自己的真图上新增 → 回显给在看的人。</summary>
        internal static bool OnAddBill(BillStack stack, Bill bill)
        {
            try
            {
                if (stack == null || bill == null || bill.recipe == null)
                {
                    return true;
                }
                if (MapStateSync.ApplyingRemote || MapStateSync.ApplyingEcho)
                {
                    return true;
                }
                IBillGiver giver = stack.billGiver;
                Map map = giver != null ? giver.Map : null;
                if (map == null || map.Tile.tileId < 0)
                {
                    return true;
                }
                bool mirror = MapMirror.IsMirror(map);
                if (!mirror && (!MapStateSync.IsOwnRealMap(map) || !MirrorStream.HasViewers(map.Tile.tileId)))
                {
                    return true; // 没人看：什么都不用做（观众进图时整张图会一起传）
                }
                BillSyncMessage m = new BillSyncMessage
                {
                    Kind = "add",
                    TileId = map.Tile.tileId,
                    Recipe = bill.recipe.defName,
                    // AddBill 就是追加（BillStack.cs:69-73），所以"加完以后的位置"就是当前的 Count。
                    Index = stack.Count,
                };
                FillGiver(m, giver, map);
                CaptureSettings(bill, m);
                if (mirror)
                {
                    Send(m, "add-bill");
                    // 镜像端不落账：本地的这张单没人在算，落了就是一个永远不动的假条目。
                    // 图主落地后会用回显把同一条送回来，界面上看到的是图主真的做了的那张单。
                    RimLog.Message(Prefix + " bill: add suppressed on mirror tile=" + m.TileId +
                                   " recipe=" + m.Recipe + " giver=" + m.GiverThingId);
                    return false;
                }
                Send(m, "add-bill-echo");
                Snaps[bill] = SnapOf(bill);
                return true;
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " bill: add hook failed: " + e);
                return true;
            }
        }

        /// <summary>Delete：镜像图上删 → 发出去、本地留着（等回显再删）；自己的真图上删 → 回显。</summary>
        internal static bool OnDeleteBill(BillStack stack, Bill bill)
        {
            try
            {
                if (stack == null || bill == null || bill.recipe == null)
                {
                    return true;
                }
                if (MapStateSync.ApplyingRemote || MapStateSync.ApplyingEcho)
                {
                    return true;
                }
                IBillGiver giver = stack.billGiver;
                Map map = giver != null ? giver.Map : null;
                if (map == null || map.Tile.tileId < 0)
                {
                    return true;
                }
                bool mirror = MapMirror.IsMirror(map);
                if (!mirror && (!MapStateSync.IsOwnRealMap(map) || !MirrorStream.HasViewers(map.Tile.tileId)))
                {
                    return true;
                }
                BillSyncMessage m = new BillSyncMessage
                {
                    Kind = "delete",
                    TileId = map.Tile.tileId,
                    Recipe = bill.recipe.defName,
                    Index = stack.IndexOf(bill),
                };
                FillGiver(m, giver, map);
                if (mirror)
                {
                    Send(m, "delete-bill");
                    return false;
                }
                Send(m, "delete-bill-echo");
                Snaps.Remove(bill);
                return true;
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " bill: delete hook failed: " + e);
                return true;
            }
        }

        /// <summary>
        /// 界面每画一次这张单就会被调一次（Bill.cs:307-398 的 DoInterface）。
        /// 比快照：真的变了才发。第一帧只记状态（否则"打开清单"本身就会灌一批消息）。
        /// </summary>
        internal static void OnInterfaceDrawn(Bill bill)
        {
            try
            {
                if (bill == null || bill.billStack == null)
                {
                    return;
                }
                Snap now = SnapOf(bill);
                Snap prev;
                if (!Snaps.TryGetValue(bill, out prev))
                {
                    if (Snaps.Count > 2000)
                    {
                        Snaps.Clear();
                    }
                    Snaps[bill] = now;
                    return;
                }
                if (now.SameAs(prev))
                {
                    return;
                }
                Snaps[bill] = now;

                if (MapStateSync.ApplyingRemote || MapStateSync.ApplyingEcho)
                {
                    return;
                }
                IBillGiver giver = bill.billStack.billGiver;
                Map map = giver != null ? giver.Map : null;
                if (map == null || map.Tile.tileId < 0)
                {
                    return;
                }
                bool mirror = MapMirror.IsMirror(map);
                if (!mirror && (!MapStateSync.IsOwnRealMap(map) || !MirrorStream.HasViewers(map.Tile.tileId)))
                {
                    return;
                }
                BillSyncMessage m = new BillSyncMessage
                {
                    Kind = "update",
                    TileId = map.Tile.tileId,
                    Recipe = bill.recipe != null ? bill.recipe.defName : "",
                    Index = bill.billStack.IndexOf(bill),
                };
                FillGiver(m, giver, map);
                CaptureSettings(bill, m);
                Send(m, mirror ? "update-bill" : "update-bill-echo");
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " bill: interface hook failed: " + e);
            }
        }

        // ---- 落地 ---------------------------------------------------------------

        internal static void Handle(NetPeer peer, BillSyncMessage m)
        {
            MapStateSync.Route(peer, NetCodec.IdBillSync, m,
                               x => MapStateSync.OwnedMap(x.TileId),
                               ApplyOnOwner, ApplyOnMirror);
        }

        private static void ApplyOnOwner(BillSyncMessage m)
        {
            Map map = MapStateSync.OwnedMap(m.TileId);
            if (map == null)
            {
                return;
            }
            _lastChanged = false;
            MapStateSync.RunApplyingRemote(delegate { ApplyToMap(map, m); });
            if (_lastChanged)
            {
                MapStateSync.SendEcho(NetCodec.IdBillSync, Clone(m));
                return;
            }
            // 没真的动过清单就**不回显**：回显的意思是"图主真的这么做了"。
            RimLog.Message(Prefix + " bill: nothing changed on the real map, no echo tile=" + m.TileId +
                           " kind=" + m.Kind + " recipe=" + m.Recipe);
        }

        /// <summary>"这一次真的改了真图吗"。图主端回显的门槛，见 ApplyOnOwner。</summary>
        [ThreadStatic] private static bool _lastChanged;

        private static void ApplyOnMirror(BillSyncMessage m)
        {
            Map mirror = MapStateSync.MirrorMap(m.TileId);
            if (mirror == null || MapStateSync.OwnedMap(m.TileId) != null)
            {
                return;
            }
            MapStateSync.RunApplyingEcho(delegate { ApplyToMap(mirror, m); });
        }

        private static void ApplyToMap(Map map, BillSyncMessage m)
        {
            try
            {
                IBillGiver giver = FindGiver(map, m);
                if (giver == null || giver.BillStack == null)
                {
                    _missing++;
                    RimLog.Warning(Prefix + " bill: no workbench tile=" + m.TileId + " thingId=" +
                                   m.GiverThingId + " cell=" + m.GiverCell + " kind=" + m.Kind +
                                   " (running missing=" + _missing + ")");
                    return;
                }
                BillStack stack = giver.BillStack;
                if (m.Kind == "add")
                {
                    Bill existing = FindBill(stack, m);
                    if (existing != null)
                    {
                        // 幂等：重发或回显撞上已经有的那张。补一次设置就够了。
                        ApplySettings(existing, m);
                        NoteApplied(existing);
                        _lastChanged = true;
                        return;
                    }
                    RecipeDef recipe = DefDatabase<RecipeDef>.GetNamedSilentFail(m.Recipe);
                    if (recipe == null)
                    {
                        _missing++;
                        RimLog.Warning(Prefix + " bill: unknown recipe " + m.Recipe + " tile=" + m.TileId +
                                       " (mod lists differ)");
                        return;
                    }
                    // 用原版工厂：Bill_ProductionWithUft / Bill_ResurrectMech / Bill_ProductionMech /
                    // Bill_Autonomous / Bill_Production 由 recipe 自己决定（BillUtility.cs:36-55）。
                    Bill bill = recipe.MakeNewBill();
                    ApplySettings(bill, m);
                    stack.AddBill(bill);
                    // 位置对回图主那边：AddBill 只会追加，Index 不等于末尾时挪一下，
                    // 这样之后"按 Index 找"才有意义（同一台机器上摆两张同配方单时尤其重要）。
                    if (m.Index >= 0 && m.Index < stack.Count - 1)
                    {
                        try
                        {
                            stack.Reorder(bill, m.Index - (stack.Count - 1));
                        }
                        catch
                        {
                        }
                    }
                    NoteApplied(bill);
                    _applied++;
                    _lastChanged = true;
                    RimLog.Message(Prefix + " bill added tile=" + m.TileId + " recipe=" + m.Recipe +
                                   " giver=" + m.GiverThingId + " index=" + stack.IndexOf(bill) +
                                   " count=" + stack.Count + " batch=" + m.BatchId +
                                   " (running applied=" + _applied + ")");
                    return;
                }
                if (m.Kind == "delete")
                {
                    Bill bill = FindBill(stack, m);
                    if (bill == null)
                    {
                        _missing++;
                        RimLog.Warning(Prefix + " bill: nothing to delete tile=" + m.TileId + " recipe=" +
                                       m.Recipe + " index=" + m.Index);
                        return;
                    }
                    Snaps.Remove(bill);
                    stack.Delete(bill);
                    _applied++;
                    _lastChanged = true;
                    RimLog.Message(Prefix + " bill deleted tile=" + m.TileId + " recipe=" + m.Recipe +
                                   " giver=" + m.GiverThingId + " count=" + stack.Count);
                    return;
                }
                if (m.Kind == "update")
                {
                    Bill bill = FindBill(stack, m);
                    if (bill == null)
                    {
                        _missing++;
                        RimLog.Warning(Prefix + " bill: nothing to update tile=" + m.TileId + " recipe=" +
                                       m.Recipe + " index=" + m.Index);
                        return;
                    }
                    ApplySettings(bill, m);
                    NoteApplied(bill);
                    _lastChanged = true;
                    RimLog.Message(Prefix + " bill updated tile=" + m.TileId + " recipe=" + m.Recipe +
                                   " mode=" + m.RepeatMode + " repeat=" + m.RepeatCount +
                                   " target=" + m.TargetCount + " suspended=" + m.Suspended +
                                   " paused=" + m.Paused);
                    return;
                }
                RimLog.Warning(Prefix + " bill: refusing kind " + m.Kind);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " bill: apply failed tile=" + m.TileId + " kind=" + m.Kind + ": " + e);
            }
        }

        /// <summary>工作台：先按原始 thingID 找，找不到再按格号找（镜像重传后 thingID 可能对不上）。</summary>
        private static IBillGiver FindGiver(Map map, BillSyncMessage m)
        {
            try
            {
                Thing thing = MapStateSync.ThingByWireId(map, m.GiverThingId);
                IBillGiver giver = thing as IBillGiver;
                if (giver != null)
                {
                    return giver;
                }
                if (m.GiverCell >= 0 && map.cellIndices.Contains(m.GiverCell))
                {
                    IntVec3 cell = map.cellIndices.IndexToCell(m.GiverCell);
                    if (cell.InBounds(map))
                    {
                        List<Thing> things = cell.GetThingList(map);
                        for (int i = 0; i < things.Count; i++)
                        {
                            IBillGiver candidate = things[i] as IBillGiver;
                            if (candidate != null)
                            {
                                return candidate;
                            }
                        }
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " bill: giver lookup failed: " + e.Message);
            }
            return null;
        }

        /// <summary>哪张单：先按 Index（还要核对 recipe），不对就按"同 recipe 的第一张"。</summary>
        private static Bill FindBill(BillStack stack, BillSyncMessage m)
        {
            try
            {
                List<Bill> bills = stack.Bills;
                if (m.Index >= 0 && m.Index < bills.Count)
                {
                    Bill b = bills[m.Index];
                    if (b != null && b.recipe != null &&
                        string.Equals(b.recipe.defName, m.Recipe, StringComparison.Ordinal))
                    {
                        return b;
                    }
                }
                for (int i = 0; i < bills.Count; i++)
                {
                    Bill b = bills[i];
                    if (b != null && b.recipe != null &&
                        string.Equals(b.recipe.defName, m.Recipe, StringComparison.Ordinal))
                    {
                        return b;
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " bill: find failed: " + e.Message);
            }
            return null;
        }

        private static void ApplySettings(Bill bill, BillSyncMessage m)
        {
            if (bill == null || !m.HasSettings)
            {
                return;
            }
            bill.suspended = m.Suspended;
            Bill_Production p = bill as Bill_Production;
            if (p == null)
            {
                return;
            }
            if (!string.IsNullOrEmpty(m.RepeatMode))
            {
                BillRepeatModeDef mode = DefDatabase<BillRepeatModeDef>.GetNamedSilentFail(m.RepeatMode);
                if (mode != null)
                {
                    p.repeatMode = mode;
                }
            }
            p.repeatCount = m.RepeatCount;
            if (m.TargetCount >= 0)
            {
                p.targetCount = m.TargetCount;
            }
            if (m.UnpauseWhenYouHave >= 0)
            {
                p.unpauseWhenYouHave = m.UnpauseWhenYouHave;
            }
            p.pauseWhenSatisfied = m.PauseWhenSatisfied;
            p.paused = m.Paused;
        }

        private static BillSyncMessage Clone(BillSyncMessage m)
        {
            return new BillSyncMessage
            {
                Kind = m.Kind,
                TileId = m.TileId,
                GiverThingId = m.GiverThingId,
                GiverCell = m.GiverCell,
                Recipe = m.Recipe,
                Index = m.Index,
                RepeatMode = m.RepeatMode,
                RepeatCount = m.RepeatCount,
                TargetCount = m.TargetCount,
                UnpauseWhenYouHave = m.UnpauseWhenYouHave,
                PauseWhenSatisfied = m.PauseWhenSatisfied,
                Paused = m.Paused,
                Suspended = m.Suspended,
                HasSettings = m.HasSettings,
                SenderFactionId = m.SenderFactionId,
                BatchId = m.BatchId,
            };
        }
    }

    // ---- 拦截点 ---------------------------------------------------------------------

    /// <summary>新增清单：镜像图上不落账（发出去），自己的真图上顺手回显。</summary>
    [HarmonyPatch(typeof(BillStack), nameof(BillStack.AddBill))]
    public static class Patch_MirrorAddBill
    {
        static bool Prefix(BillStack __instance, Bill bill)
        {
            try
            {
                return BillSync.OnAddBill(__instance, bill);
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] mirror bill add intercept failed: " + e);
                return true;
            }
        }
    }

    /// <summary>删除清单：同上。</summary>
    [HarmonyPatch(typeof(BillStack), nameof(BillStack.Delete))]
    public static class Patch_MirrorDeleteBill
    {
        static bool Prefix(BillStack __instance, Bill bill)
        {
            try
            {
                return BillSync.OnDeleteBill(__instance, bill);
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] mirror bill delete intercept failed: " + e);
                return true;
            }
        }
    }

    /// <summary>
    /// 暂停 / 数量 / 重复模式：1.7 里这三样没有方法，只有界面直接写字段（见类注释）。
    /// DoInterface 内部会调 DoConfigInterface + DoStatusLineInterface，挂它一个就够。
    /// </summary>
    [HarmonyPatch(typeof(Bill), nameof(Bill.DoInterface))]
    public static class Patch_MirrorBillInterface
    {
        static void Postfix(Bill __instance)
        {
            try
            {
                BillSync.OnInterfaceDrawn(__instance);
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] mirror bill interface hook failed: " + e);
            }
        }
    }
}
