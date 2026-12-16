using System;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// Host side: when the host leaves the running game (back to the main menu or a game over),
    /// tell every client before the socket goes away. Clients otherwise sit on a live socket with
    /// no game behind it and never receive a disconnect event.
    /// </summary>
    internal static class HostLifecycle
    {
        private const string Prefix = "[PeaceOrWar] ";

        private static bool _wasPlaying;
        private static bool _leaving;
        private static long _shutdownAtMs;

        internal static void Poll()
        {
            try
            {
                if (!Session.IsServer)
                {
                    _wasPlaying = false;
                    _leaving = false;
                    return;
                }

                bool playing = Current.ProgramState == ProgramState.Playing;
                if (playing)
                {
                    _wasPlaying = true;
                }

                if (_wasPlaying && !playing && !_leaving && !ServerLoad.IsLoading)
                {
                    Announce("menu");
                }

                if (_leaving && _shutdownAtMs > 0 && Environment.TickCount64 >= _shutdownAtMs)
                {
                    _shutdownAtMs = 0;
                    RimLog.Message(Prefix + "host shutdown after leaving");
                    Session.Shutdown();
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + "host lifecycle poll failed: " + e);
            }
        }

        private static void Announce(string reason)
        {
            _leaving = true;
            _shutdownAtMs = Environment.TickCount64 + 1500;
            NetManager net = Session.Net;
            int peers = net != null ? net.PeerCount : 0;
            RimLog.Message(Prefix + "host leaving reason=" + reason + " clients=" + peers);
            if (net == null || peers <= 0)
            {
                return;
            }
            try
            {
                net.Broadcast(NetCodec.Pack(NetCodec.IdHostLeaving, new HostLeaving { Reason = reason, ShutdownMs = 1500 }));
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + "host leaving broadcast failed: " + e);
            }
        }

        internal static void Reset()
        {
            _wasPlaying = false;
            _leaving = false;
            _shutdownAtMs = 0;
        }
    }
}
