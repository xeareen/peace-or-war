using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using HarmonyLib;
using LiteNetLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace PeaceOrWar.Net
{
    public static partial class CaravanSync
    {
        // ---- drawing layer ---------------------------------------------------------------

        /// <summary>
        /// World view only. Draws the mirror icon at the pct position and a faint dot chain for the
        /// remaining route. Nothing here writes to a caravan or to a tile.
        /// </summary>
        internal static void DrawMirrors()
        {
            if (Mirrors.Count == 0)
            {
                return;
            }
            if (Event.current == null || Event.current.type != EventType.Repaint)
            {
                return;
            }
            if (!WorldReady() || WorldCameraManager.WorldCamera == null)
            {
                return;
            }
            // Planet view only. WorldReady() stays true while a colony map is loaded, so without this
            // the icon gets painted at planet coordinates over the colony screen.
            if (Find.World.renderer == null || Find.World.renderer.wantedMode == WorldRenderMode.None)
            {
                return;
            }

            WorldObjectDef def = DefDatabase<WorldObjectDef>.GetNamedSilentFail("Caravan");
            Texture2D icon = null;
            float iconScale = 1.6f;
            if (def != null)
            {
                try
                {
                    icon = def.ExpandingIconTexture;
                }
                catch (Exception)
                {
                    icon = null;
                }
                if (def.expandingIconDrawSize > 0f)
                {
                    iconScale = def.expandingIconDrawSize;
                }
            }

            float uiTile = 1f;
            try
            {
                uiTile = GenWorldUI.CurUITileSize();
            }
            catch (Exception)
            {
                uiTile = 1f;
            }
            if (uiTile <= 0f)
            {
                uiTile = 1f;
            }

            float iconSize = uiTile * iconScale;
            Color oldColor = GUI.color;
            int localFid = LocalFactionId();
            foreach (KeyValuePair<string, Mirror> kv in Mirrors)
            {
                Mirror m = kv.Value;
                // A caravan of the local faction is drawn by the game itself (its real Caravan object),
                // so its mirror must not paint a second icon on top of it. The mirror is still kept:
                // it is the authority this end renders that object from (Mirror.HostAuth) and dropping
                // it would unfreeze the caravan. Only when there is NO local object for it — a caravan
                // of ours that exists only as a mirror, e.g. one the host created from a troop hand-off
                // — is the icon drawn here.
                if (m.FactionId == localFid && OwnCaravan(localFid, m.Label) != null)
                {
                    continue;
                }
                if (m.Hidden || m.Path.Length == 0)
                {
                    continue;
                }
                Vector2 center;
                try
                {
                    center = GenWorldUI.WorldToUIPosition(m.DrawPos);
                }
                catch (Exception)
                {
                    continue;
                }
                DrawRouteDotsIfWanted(m);
                if (icon != null)
                {
                    Rect rect = new Rect(center.x - iconSize * 0.5f, center.y - iconSize * 0.5f, iconSize, iconSize);
                    if (rect.xMax < 0f || rect.yMax < 0f || rect.x > Screen.width || rect.y > Screen.height)
                    {
                        continue;
                    }
                    GUI.color = Color.white;
                    GUI.DrawTexture(rect, icon, ScaleMode.ScaleToFit, true);
                    GUI.color = oldColor;
                }
                else
                {
                    GUI.color = m.Tint;
                    Widgets.DrawBoxSolid(new Rect(center.x - 4f, center.y - 4f, 8f, 8f), m.Tint);
                    GUI.color = oldColor;
                }
                // faction swatch under the icon so two owners' caravans are distinguishable
                Widgets.DrawBoxSolid(new Rect(center.x - iconSize * 0.25f, center.y + iconSize * 0.42f, iconSize * 0.5f, 2f), m.Tint);
            }
            GUI.color = oldColor;
        }

        /// <summary>
        /// Route dots are a player-facing aid, not a map layer: once AI and hostile marches are
        /// mirrored too (see SimulatedHere), dotting every trader's road would paint the planet.
        /// Icons still draw for everyone; the dot chain stays on player caravans.
        /// </summary>
        private static void DrawRouteDotsIfWanted(Mirror m)
        {
            if (!m.OfPlayer)
            {
                return;
            }
            DrawRouteDots(m);
        }

        private static void DrawRouteDots(Mirror m)
        {
            int n = m.Path.Length;
            if (n < 3)
            {
                return;
            }
            int drawn = 0;
            for (int i = m.AuthIndex + 1; i < n && drawn < RouteDotLimit; i += 2, drawn++)
            {
                Vector2 p;
                try
                {
                    p = GenWorldUI.WorldToUIPosition(Find.WorldGrid.GetTileCenter(m.Path[i]));
                }
                catch (Exception)
                {
                    return;
                }
                float d = 2f;
                Widgets.DrawBoxSolid(new Rect(p.x - d * 0.5f, p.y - d * 0.5f, d, d),
                    new Color(m.Tint.r, m.Tint.g, m.Tint.b, 0.45f));
            }
        }
    }

    /// <summary>
    /// Draw hook: the world view's own OnGUI entry, so mirrors land above the planet and under the
    /// world UI panels. Patched by Bootstrap's PatchAll; this file adds no other hook.
    /// </summary>
    [HarmonyPatch(typeof(RimWorld.WorldInterface), "WorldInterfaceOnGUI")]
    public static class Patch_CaravanMirrorDraw
    {
        private static long _lastErrorMs;

        private static void Postfix()
        {
            try
            {
                CaravanSync.DrawMirrors();
            }
            catch (Exception e)
            {
                // This runs every frame; do not turn one bad draw into a log flood.
                long ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (ms - _lastErrorMs >= 5000)
                {
                    _lastErrorMs = ms;
                    RimLog.Error("[PeaceOrWar] caravan draw failed: " + e);
                }
            }
        }
    }
}
