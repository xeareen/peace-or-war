using System;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// Read-only clock overlay: host game day/time vs local game day/time, plus tick drift.
    /// Display only; it draws a label and never consumes input.
    /// </summary>
    [HarmonyPatch(typeof(RimWorld.UIRoot_Play), "UIRootOnGUI")]
    internal static class ClockUi
    {
        private static void Postfix()
        {
            try
            {
                if ((!Session.IsServer && !Session.IsClient) || Current.Game == null || !WorldClockSync.HasHostBeat)
                {
                    return;
                }

                long local = WorldClockSync.LocalTicks();
                long host = Session.IsClient ? WorldClockSync.HostTicksNow : local;
                long driftTicks = Session.IsClient ? WorldClockSync.DriftTicks : 0;
                long driftMs = Session.IsClient ? WorldClockSync.DriftMs : 0;
                int ping = 0;
                if (Session.IsClient && Session.HostPeer != null)
                {
                    ping = Session.HostPeer.RoundTripTime;
                }
                string text = "Host " + DayTime(host)
                    + "   Local " + DayTime(local)
                    + "   drift " + (driftMs >= 0 ? "+" : "") + driftMs + "ms (" + driftTicks + "t)"
                    + "   ping " + ping + "ms"
                    + (WorldClockSync.HostPaused ? "   [paused]" : "")
                    + "   x" + WorldClockSync.HostSpeed;

                Rect rect = new Rect(Screen.width - 620f, 6f, 610f, 24f);
                Color old = GUI.color;
                bool bad = driftMs > WorldClockSync.DriftThresholdMs || driftMs < -WorldClockSync.DriftThresholdMs;
                GUI.color = bad ? new Color(1f, 0.55f, 0.35f) : new Color(0.85f, 0.95f, 0.85f);
                GUI.Label(rect, text);
                GUI.color = old;
            }
            catch (Exception)
            {
                // Never let an overlay break the frame.
            }
        }

        private static string DayTime(long ticks)
        {
            if (ticks <= 0)
            {
                return "D?";
            }
            long day = ticks / 60000L + 1L;
            long hour = ticks % 60000L / 2500L;
            long minute = ticks % 2500L * 60L / 2500L;
            return "D" + day + " " + hour.ToString("00") + ":" + minute.ToString("00");
        }
    }
}
