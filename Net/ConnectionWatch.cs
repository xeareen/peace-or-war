using System;
using System.Collections.Generic;
using LiteNetLib;
using RimWorld;
using Verse;

namespace PeaceOrWar.Net;

internal static class ConnectionWatch
{
	private const string TitleLeft = "玩家退出";

	private const string TitleBack = "已重新连接";

	private const string TextBack = "已重新连接到服务器。";

	private const string TextLeftSuffix = " 已断开连接。";

	private const int HostSilentMs = 10000;

	private static readonly Dictionary<int, string> Names = new Dictionary<int, string>();

	/// <summary>Host side only: last packet seen from each connected client, and the peer itself.</summary>
	private static readonly Dictionary<int, long> PeerSeenMs = new Dictionary<int, long>();

	private static readonly Dictionary<int, NetPeer> PeerRefs = new Dictionary<int, NetPeer>();

	/// <summary>Peers already handled as "left", so a timeout and a real disconnect cannot both fire.</summary>
	private static readonly HashSet<int> Departed = new HashSet<int>();

	/// <summary>
	/// peer id -> 判他离线那一刻的派系号。恢复的时候 PeerRefs 可能已经被清掉，
	/// 光靠 TryGetAssignedFactionId(peer) 未必问得出来，所以当场记一份。
	/// </summary>
	private static readonly Dictionary<int, int> DepartedFaction = new Dictionary<int, int>();

	/// <summary>A client whose socket is alive but silent for this long is treated as gone.</summary>
	private const int PeerSilentMs = 10000;

	private static bool _lostShown;

	private static long _lastHostMs;

	private static string _expectedMatch = "";
	private static bool _joinFailShown;

	internal static void Reset()
	{
		Names.Clear();
		PeerSeenMs.Clear();
		PeerRefs.Clear();
		Departed.Clear();
		_lostShown = false;
		_lastHostMs = 0L;
		_expectedMatch = "";
		_joinFailShown = false;
	}

	internal static void NoteName(NetPeer peer, string name)
	{
		if (peer != null)
		{
			Names[peer.Id] = (string.IsNullOrEmpty(name) ? "一名玩家" : name);
		}
	}

	internal static string NameOf(NetPeer peer)
	{
		if (peer != null && Names.TryGetValue(peer.Id, out var value))
		{
			return value;
		}
		return "一名玩家";
	}

	internal static void NotePacket(NetPeer peer)
	{
		if (peer == null)
		{
			return;
		}
		if (Session.IsClient && peer == Session.HostPeer)
		{
			_lastHostMs = Environment.TickCount64;
		}
		if (Session.IsServer)
		{
			// 之前被判过离线（Departed 里有他）、现在又有包了 —— 这是"卡了一阵又活过来"，
			// 不是重连。必须把人重新标在线并广播，否则主机的世界里他会永远是个离线玩家：
			// 商队冻结、别人打他被永久拦住，直到真断线重握手。2026-12-03 复核发现这里
			// 原来只有 SetOnline(false) 没有 true，是个只进不出的状态。
			if (Departed.Contains(peer.Id))
			{
				int backFaction;
				if (DepartedFaction.TryGetValue(peer.Id, out backFaction) && backFaction != 0)
				{
					FactionState.SetOnline(backFaction, true, "peer came back without rehandshake");
					RimLog.Message("[PeaceOrWar] peer back without rehandshake id=" + peer.Id +
					               " faction=" + backFaction + " - marked online again");
				}
				DepartedFaction.Remove(peer.Id);
			}
			// A peer id that talks again is alive: clear any stale "already left" mark (ids can be reused).
			Departed.Remove(peer.Id);
			PeerSeenMs[peer.Id] = Environment.TickCount64;
			PeerRefs[peer.Id] = peer;
		}
	}

	internal static void Poll()
	{
		try
		{
			if (Session.IsClient && Session.HandshakeOk && _lastHostMs > 0)
			{
				long num = Environment.TickCount64 - _lastHostMs;
				if (num > 10000)
				{
					Lost("silent", num);
				}
			}
			if (!Session.HandshakeOk && !_joinFailShown && Session.ConnectStartedMs > 0
				&& Environment.TickCount64 - Session.ConnectStartedMs > 20000)
			{
				_joinFailShown = true;
				DownloadWait.Finish();
				RimLog.Warning("[PeaceOrWar] join failed: no handshake after 20s");
				HostLostUi.ShowJoinFailed("\u8fde\u4e0d\u4e0a\u670d\u52a1\u5668\uff08\u8d85\u65f6 20 \u79d2\uff09");
			}
			if (Session.IsServer)
			{
				CheckClientSilence();
			}
		}
		catch (Exception ex)
		{
			RimLog.Error("[PeaceOrWar] connection watch poll failed: " + ex);
		}
	}

	/// <summary>
	/// Host: a client can keep the socket open and stop sending. Same exit path as a real disconnect
	/// (OnClientLeft), so the leave letter, the faction row and the caravan note all happen once.
	/// </summary>
	private static void CheckClientSilence()
	{
		long now = Environment.TickCount64;
		List<int> timedOut = null;
		foreach (KeyValuePair<int, long> kv in PeerSeenMs)
		{
			if (now - kv.Value > PeerSilentMs)
			{
				if (timedOut == null)
				{
					timedOut = new List<int>();
				}
				timedOut.Add(kv.Key);
			}
		}
		if (timedOut == null)
		{
			return;
		}
		for (int i = 0; i < timedOut.Count; i++)
		{
			int id = timedOut[i];
			NetPeer peer;
			bool havePeer = PeerRefs.TryGetValue(id, out peer);
			PeerSeenMs.Remove(id);
			PeerRefs.Remove(id);
			RimLog.Warning("[PeaceOrWar] client silent " + PeerSilentMs + "ms peer id=" + id);
			if (havePeer)
			{
				OnClientLeft(peer, new DisconnectInfo { Reason = DisconnectReason.Timeout });
			}
		}
	}

	internal static void OnClientLeft(NetPeer peer, DisconnectInfo info)
	{
		if (peer != null && !Departed.Add(peer.Id))
		{
			RimLog.Message("[PeaceOrWar] peer left already handled id=" + peer.Id);
			return;
		}
		string text = NameOf(peer);
		Names.Remove(peer.Id);
		PeerSeenMs.Remove(peer.Id);
		PeerRefs.Remove(peer.Id);
		int factionId;
		if (!PlayerFactionSync.TryGetAssignedFactionId(peer, out factionId))
		{
			factionId = 0;
		}
		// 记下"判他离线时他是哪个派系"，这样他卡完再活过来时能直接把人标回在线。
		if (peer != null && factionId != 0)
		{
			DepartedFaction[peer.Id] = factionId;
		}
		RimLog.Message("[PeaceOrWar] peer left name=" + text + " id=" + (peer?.Id ?? (-1)) +
					   " faction=" + factionId + " reason=" + info.Reason);
		Letter("玩家退出", text + " 已断开连接。");
		FactionState.SetOnline(factionId, false, "client left");
		NetManager net = Session.Net;
		if (net != null && net.PeerCount > 0)
		{
			net.Broadcast(NetCodec.Pack(23, new PeerLeft
			{
				Name = text,
				FactionId = factionId,
			}));
		}
	}

	internal static void OnHostLost(DisconnectInfo info)
	{
		Lost(string.IsNullOrEmpty(info.Reason.ToString()) ? "disconnect" : info.Reason.ToString(), 0L);
	}

	internal static void OnHostLeaving(HostLeaving leaving)
	{
		Lost((leaving != null && !string.IsNullOrEmpty(leaving.Reason)) ? leaving.Reason : "menu", 0L);
	}

	private static void Lost(string reason, long silentMs)
	{
		if (!_lostShown)
		{
			_lostShown = true;
			_expectedMatch = SaveSync.MatchId;
			RimLog.Message("[PeaceOrWar] host link lost reason=" + reason + ((silentMs > 0) ? (" silent=" + silentMs + "ms") : ""));
			TimeSync.OnLinkLost();
			HostLostUi.Show(reason);
		}
	}

	internal static void OnMatchAck(string hostMatch)
	{
		try
		{
			if (Session.IsClient && !string.IsNullOrEmpty(_expectedMatch) && !string.IsNullOrEmpty(hostMatch))
			{
				if (_expectedMatch == hostMatch)
				{
					_expectedMatch = "";
					return;
				}
				RimLog.Warning("[PeaceOrWar] match mismatch expected=" + _expectedMatch + " host=" + hostMatch);
				HostLostUi.ShowMatchMismatch(_expectedMatch, hostMatch);
				_expectedMatch = "";
			}
		}
		catch (Exception ex)
		{
			RimLog.Error("[PeaceOrWar] match ack failed: " + ex);
		}
	}

	internal static void OnHandshakeOk()
	{
		_lastHostMs = Environment.TickCount64;
		if (_lostShown)
		{
			_lostShown = false;
			RimLog.Message("[PeaceOrWar] host link restored");
			TimeSync.OnLinkBack();
			_joinFailShown = false;
			if (Current.Game != null)
			{
				HostLostUi.ShowRejoin();
			}
		}
	}

	internal static void OnPeerLeftPacket(PeerLeft left)
	{
		if (left != null)
		{
			RimLog.Message("[PeaceOrWar] player left name=" + left.Name + " faction=" + left.FactionId);
			Letter("玩家退出", (string.IsNullOrEmpty(left.Name) ? "一名玩家" : left.Name) + " 已断开连接。");
			FactionState.HandlePeerLeftPacket(left);
		}
	}

	internal static void Letter(string title, string text)
	{
		//IL_003c: Unknown result type (might be due to invalid IL or missing references)
		//IL_0010: Unknown result type (might be due to invalid IL or missing references)
		//IL_0015: Unknown result type (might be due to invalid IL or missing references)
		//IL_0022: Unknown result type (might be due to invalid IL or missing references)
		//IL_0028: Unknown result type (might be due to invalid IL or missing references)
		try
		{
			if (Current.Game == null || Find.LetterStack == null)
			{
				return;
			}
			AutomaticPauseMode automaticPauseMode = Prefs.AutomaticPauseMode;
			try
			{
				Prefs.AutomaticPauseMode = (AutomaticPauseMode)0;
				Find.LetterStack.ReceiveLetter(title, text, LetterDefOf.NeutralEvent, (string)null, 0, false);
			}
			finally
			{
				Prefs.AutomaticPauseMode = automaticPauseMode;
			}
		}
		catch (Exception ex)
		{
			RimLog.Warning("[PeaceOrWar] connection letter failed: " + ex.Message);
		}
	}
}
