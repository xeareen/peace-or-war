using System;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 选中镜像图上的人时，屏幕角落显示这个人身上的一切。
    ///
    /// 为什么要单独画一块而不是塞进原版的面板：原版那个检查面板读的是**本地** pawn 的
    /// 完整状态（关系、健康页、工作历史），镜像图上的是副本，点进去会看到一堆空值和过期数据，
    /// 比不显示更误导。这里只显示图主真正发过来的那几样，并标明来源。
    ///
    /// 数据是按需查的：玩家点中这个人的那一刻才发一次请求（见 PawnDetailSelector），
    /// 不是每帧推——伤势、装备、背包这几样每秒推一次太贵。
    /// 目标以游戏本体为准（1.7.5028 反编译）：`UIRoot` 里**没有** `OnGUI` 这个方法，
    /// 真正每帧画界面的是 `public virtual void UIRootOnGUI()`。原来写 `"OnGUI"` 是照
    /// Unity 的老习惯猜的，Harmony 解析不到，这个面板从加上那天起就没画出来过
    /// （2026-12-04 03:00 日志：patch class FAILED: Patch_PawnDetailPanel）。
    /// </summary>
    [HarmonyPatch(typeof(UIRoot), nameof(UIRoot.UIRootOnGUI))]
    public static class Patch_PawnDetailPanel
    {
        private static PawnDetail _shown;
        private static int _shownId = -1;

        static void Postfix()
        {
            try
            {
                if (Current.Game == null || Find.Selector == null || Find.World == null)
                {
                    return;
                }
                Pawn p = Find.Selector.SingleSelectedThing as Pawn;
                if (p == null || p.Map == null || !MapMirror.IsMirror(p.Map))
                {
                    _shown = null;
                    _shownId = -1;
                    return;
                }
                int offset = MapMirror.OffsetOf(p.Map);
                int originalId = offset > 0 && p.thingIDNumber >= offset
                                 ? p.thingIDNumber - offset
                                 : p.thingIDNumber;
                PawnDetail d;
                if (!PawnDetailService.TryGet(originalId, out d) || d == null)
                {
                    // 还没回来：给一行"正在问对方"，比什么都不显示好，否则玩家会以为没生效。
                    DrawWaiting(originalId);
                    return;
                }
                _shown = d;
                _shownId = originalId;
                Draw(d);
            }
            catch (Exception e)
            {
                // 一个绘制钩子绝不能每帧往日志里刷。
                if (_shownId != -2)
                {
                    _shownId = -2;
                    RimLog.Error("[PeaceOrWar] pawn detail panel failed (silenced): " + e.Message);
                }
            }
        }

        private static void DrawWaiting(int originalId)
        {
            Rect r = PanelRect(56f);
            Widgets.DrawWindowBackground(r);
            Widgets.Label(r.ContractedBy(8f), "正在向对方要这个人的状态…（对方没在线就一直没有）");
        }

        private static void Draw(PawnDetail d)
        {
            float h = 190f;
            string inv = d.Inventory ?? "";
            string inj = d.Injuries ?? "";
            if (inv.Length > 120)
            {
                h += 20f;
            }
            if (inj.Length > 120)
            {
                h += 20f;
            }
            Rect r = PanelRect(h);
            Widgets.DrawWindowBackground(r);
            Listing_Standard ls = new Listing_Standard();
            ls.Begin(r.ContractedBy(8f));

            ls.Label("镜像 · " + (string.IsNullOrEmpty(d.Name) ? "?" : d.Name));
            ls.Label("血量  " + Mathf.RoundToInt(d.HealthPct * 100f) + "%" +
                     (d.Downed ? "   倒地" : "") +
                     (d.Drafted ? "   征召中" : "") +
                     (d.Dead ? "   已死亡" : ""));
            if (!string.IsNullOrEmpty(inj))
            {
                ls.Label("伤情  " + inj);
            }
            if (!string.IsNullOrEmpty(d.Equipment))
            {
                ls.Label("武器  " + d.Equipment);
            }
            if (!string.IsNullOrEmpty(d.Apparel))
            {
                ls.Label("穿着  " + d.Apparel);
            }
            if (!string.IsNullOrEmpty(inv))
            {
                ls.Label("身上  " + inv);
            }
            if (!string.IsNullOrEmpty(d.CurrentJob))
            {
                ls.Label("在干  " + d.CurrentJob);
            }
            ls.End();
        }

        private static Rect PanelRect(float height)
        {
            return new Rect(8f, Verse.UI.screenHeight - height - 8f, 400f, height);
        }
    }
}
