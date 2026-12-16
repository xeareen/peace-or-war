using System;
using System.Collections.Generic;
using HarmonyLib;
using Verse;
using Verse.AI;

namespace PeaceOrWar.Net
{
    // Read-only diagnostics for the AI NullReferenceException burst that appears
    // right after a landing. It only prints context (pawn, map, holder) around
    // vanilla AI errors; it never swallows, rethrows or changes control flow.
    internal static class AiErrorDiag
    {
        [ThreadStatic] private static Stack<Pawn> _stack;
        private static int _budget = 40;

        internal static void Push(Pawn pawn)
        {
            if (_stack == null)
            {
                _stack = new Stack<Pawn>();
            }
            _stack.Push(pawn);
        }

        internal static void Pop()
        {
            if (_stack != null && _stack.Count > 0)
            {
                _stack.Pop();
            }
        }

        private static Pawn CurrentPawn()
        {
            if (_stack == null || _stack.Count == 0)
            {
                return null;
            }
            return _stack.Peek();
        }

        internal static void OnLogError(string text)
        {
            if (text == null || _budget <= 0)
            {
                return;
            }
            if (!text.Contains("TryIssueJobPackage") && !text.Contains("JobDriver threw exception"))
            {
                return;
            }
            _budget--;
            Pawn pawn = CurrentPawn();
            object holder = pawn == null ? null : pawn.ParentHolder;
            string kind = pawn == null || pawn.def == null ? "?" : pawn.def.defName;
            string holderName = holder == null ? "null" : holder.GetType().Name;
            string mapId = pawn != null && pawn.Map != null ? pawn.Map.uniqueID.ToString() : "null";
            string tile = pawn != null && pawn.Map != null ? pawn.Map.Tile.tileId.ToString() : "-1";
            string pos = pawn == null ? "?" : pawn.Position.ToString();
            string job = "none";
            if (pawn != null && pawn.jobs != null && pawn.jobs.curJob != null && pawn.jobs.curJob.def != null)
            {
                job = pawn.jobs.curJob.def.defName;
            }
            RimLog.Message(Bootstrap.Prefix + " diag ai error: pawn=" + (pawn == null ? "<null>" : pawn.LabelShort) +
                           " kind=" + kind + " spawned=" + (pawn != null && pawn.Spawned) +
                           " map=" + mapId + " tile=" + tile + " pos=" + pos +
                           " holder=" + holderName + " job=" + job +
                           " state=" + Current.ProgramState + " game=" + (Current.Game != null ? "yes" : "null") +
                           " text=" + (text.Length > 120 ? text.Substring(0, 120) : text));
        }
    }

    [HarmonyPatch(typeof(ThinkNode_Priority), "TryIssueJobPackage")]
    internal static class Patch_AiDiagThinkNode
    {
        private static void Prefix(Pawn pawn)
        {
            AiErrorDiag.Push(pawn);
        }

        private static void Finalizer()
        {
            AiErrorDiag.Pop();
        }
    }

    [HarmonyPatch(typeof(Log), "Error", new Type[] { typeof(string) })]
    internal static class Patch_AiDiagLog
    {
        private static void Prefix(string text)
        {
            try
            {
                AiErrorDiag.OnLogError(text);
            }
            catch (Exception)
            {
            }
        }
    }

    // A pawn carried by a drop pod is still ticked as a thing by the pod. Its AI
    // then runs while it has no map and no valid position, and modded job givers
    // throw NullReferenceException. Vanilla never needs AI decisions in flight,
    // so skip the interval tick until the pawn is actually spawned.
    [HarmonyPatch(typeof(Pawn), "TickInterval")]
    internal static class Patch_PawnTickInTransporter
    {
        private static bool Prefix(Pawn __instance)
        {
            try
            {
                if (__instance == null || __instance.Spawned)
                {
                    return true;
                }
                // 只在真联机会话里跳过。这个文件开头写的是"只打印、不改流程"，
                // 但下面这条 return false 是实打实改行为的：运输舱里的小人整段不 tick。
                // 之前没有会话判断，等于对单机也生效 —— 单机玩家（以及自己一个人开的那局）
                // 的运输舱小人被静默减了 tick，和原版不一样，而且没有任何日志。
                // 现在只在连着网的时候拦：单机一律走原版。
                if (Session.Net == null)
                {
                    return true;
                }
                return !(__instance.ParentHolder is RimWorld.ActiveTransporterInfo);
            }
            catch (Exception)
            {
                return true;
            }
        }
    }
}
