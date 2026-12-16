using System;
using LiteNetLib;
using Verse;
using LiteManager = LiteNetLib.NetManager;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// Thin wrapper over LiteNetLib so game code never touches the transport directly.
    /// M1 scope: create/listen/connect/poll/stop and forward received packets as byte[].
    /// Callers must poll on the main thread (RimWorld ticks); LiteNetLib itself is not thread-safe.
    /// </summary>
    public sealed class NetManager : IDisposable
    {
        private readonly EventBasedNetListener _listener;
        private readonly LiteManager _net;

        /// <summary>Key accepted by <see cref="StartServer"/>; null means "not hosting".</summary>
        private string _connectKey;

        /// <summary>Raised after a peer finished the transport handshake.</summary>
        public event Action<NetPeer> PeerConnected;

        /// <summary>Raised when a peer goes away.</summary>
        public event Action<NetPeer, DisconnectInfo> PeerDisconnected;

        /// <summary>Raised for every user packet, with a private copy of the payload.</summary>
        public event Action<NetPeer, byte[], DeliveryMethod> PacketReceived;

        public NetManager()
        {
            _listener = new EventBasedNetListener();
            _net = new LiteManager(_listener);

            // M1 的 NetTest 自己处理了 ConnectionRequest；mod 这边如果不处理，
            // LiteNetLib 会默认拒绝所有连接请求。
            _listener.ConnectionRequestEvent += request =>
            {
                // T2 排查：即使密钥错误也要留痕，否则 host 侧看起来「什么都没收到」。
                RimLog.Message(Bootstrap.Prefix + " connection request from " + request.RemoteEndPoint);
                string key = _connectKey;
                if (string.IsNullOrEmpty(key))
                {
                    request.Reject();
                    return;
                }
                if (request.AcceptIfKey(key) == null)
                {
                    RimLog.Warning(Bootstrap.Prefix + " rejected connection from " + request.RemoteEndPoint + " (bad key)");
                }
            };

            _listener.PeerConnectedEvent += peer =>
            {
                var h = PeerConnected;
                if (h != null)
                {
                    h(peer);
                }
            };
            _listener.PeerDisconnectedEvent += (peer, info) =>
            {
                var h = PeerDisconnected;
                if (h != null)
                {
                    h(peer, info);
                }
            };
            _listener.NetworkReceiveEvent += (peer, reader, channel, delivery) =>
            {
                var h = PacketReceived;
                if (h == null)
                {
                    return;
                }
                // 先看长度再分配：超限包不进内存。
                if (reader.AvailableBytes > NetProtocol.MaxPacketBytes)
                {
                    RimLog.Warning(Bootstrap.Prefix + " dropped oversized packet (" + reader.AvailableBytes + " bytes) from " + peer.Address);
                    return;
                }
                byte[] payload = reader.GetRemainingBytes();
                try
                {
                    h(peer, payload, delivery);
                }
                catch (Exception e)
                {
                    // 一个坏包不能顺着 PollEvents 冒到主线程 tick 里。
                    RimLog.Error(Bootstrap.Prefix + " packet handler failed: " + e);
                }
            };
        }

        public int LocalPort
        {
            get { return _net.LocalPort; }
        }

        /// <summary>Transport-level connected peers (no handshake applied yet).</summary>
        public int PeerCount
        {
            get { return _net.ConnectedPeersCount; }
        }

        public bool Start(int port)
        {
            return _net.Start(port);
        }

        /// <summary>
        /// Start listening and accept connection requests that present <paramref name="connectKey"/>.
        /// Server mode: without this (or a manual ConnectionRequest handler) LiteNetLib denies every request.
        /// </summary>
        public bool StartServer(int port, string connectKey)
        {
            _connectKey = connectKey;
            return _net.Start(port);
        }

        public void Connect(string host, int port, string connectKey)
        {
            _net.Connect(host, port, connectKey);
        }

        public void Poll()
        {
            _net.PollEvents();
        }

        public void Send(NetPeer peer, byte[] payload, DeliveryMethod method)
        {            if (peer == null || payload == null)
            {
                return;
            }
            if (payload.Length > NetProtocol.MaxPacketBytes)
            {
                // The receiver silently drops oversized packets, so fail loudly on this side too.
                RimLog.Error(Bootstrap.Prefix + " refused to send oversized packet (" + payload.Length + " bytes, cap " + NetProtocol.MaxPacketBytes + ")");
                return;
            }
            peer.Send(payload, method);
        }

        /// <summary>Send the same packet to every connected peer (host broadcasts).</summary>
        public void Broadcast(byte[] payload)
        {
            BroadcastWith(payload, DeliveryMethod.ReliableOrdered);
        }

        /// <summary>
        /// Same fan-out with a caller-chosen delivery method. The mirror position stream uses
        /// Unreliable: a dropped position is replaced 16 ms later, and reliable ordering would let a
        /// slow peer build a backlog of stale positions.
        /// </summary>
        public void BroadcastWith(byte[] payload, DeliveryMethod method)
        {
            if (payload == null || _net.ConnectedPeersCount == 0)
            {
                return;
            }
            if (payload.Length > NetProtocol.MaxPacketBytes)
            {
                RimLog.Error(Bootstrap.Prefix + " refused to broadcast oversized packet (" + payload.Length + " bytes)");
                return;
            }
            _net.SendToAll(payload, method);
        }

        public void Stop()
        {
            _connectKey = null;
            _net.Stop();
        }

        public void Dispose()
        {
            _net.Stop();
        }

        /// <summary>
        /// M1 startup probe: proves the shipped LiteNetLib.dll loads and the wrapper links.
        /// Does not bind a port; actual hosting starts in M2.
        /// </summary>
        public static void Init()
        {
            var asm = typeof(LiteManager).Assembly;
            string version = asm.GetName().Version != null ? asm.GetName().Version.ToString() : "?";
            RimLog.Message(Bootstrap.Prefix + " net init litenetlib v" + version + " from " + (string.IsNullOrEmpty(asm.Location) ? "<null>" : asm.Location));
        }
    }
}
