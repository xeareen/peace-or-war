using System;
using System.Collections.Generic;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using LiteNetLib;
using RimWorld;
using Verse;

namespace PeaceOrWar.Net;

public static class Session
{
	private static NetManager _net;

	private static NetPeer _hostPeer;

	public static string Seed = "";

	public static string WorldHash = "";

	public static long ClockT0;

	private static string _connectHost;

	private static int _connectPort;

	private static bool _handshakeOk;

	private static DateTime _retryAt = DateTime.MinValue;
	private static long _connectStartedMs;
	private static bool _wantRejoin;
	private static DateTime _rejoinAt = DateTime.MinValue;

	internal static long ConnectStartedMs
	{
		get { return _connectStartedMs; }
	}

	private static int _attempts;

	private static int _polls;

	private static int _pingSeq;

	private static long _lastHeartbeatMs;

	private static bool _quickPlay;

	private static string _playerName = "";

	private static bool _quickPlayStarted;

	private static bool _clockTest;
	internal static int LastRttMs;

	private static long _clockTestStartMs;

	private static int _clockStep;

	private static long _clockPauseUntilMs;

	private static long _clockAtMs;

	private static bool _dumpMods;

	private static bool _dumpModsDone;

	private static int _diagPageTicks = -1;

	/// <summary>
	/// 注册表是不是已经装好了。StartServer 有一次 3 连试的循环（每次都先 Shutdown），
	/// Connect 也可能被重试用，所以注册必须幂等：装一次就不再装，免得每次重连都刷
	/// "msgId=120 re-registered" 这种假告警。
	/// </summary>
	private static bool _dispatchInstalled;

	public static bool IsServer { get; private set; }

	public static bool IsClient { get; private set; }

	public static bool HandshakeOk => _handshakeOk;

	public static bool HostLedgerEnabled { get; private set; } = true;

	public static bool IsActive => _net != null;

	public static NetPeer HostPeer => _hostPeer;

	public static NetManager Net => _net;

	public static string PlayerName => _playerName;

	private static long UtcNowTicks => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

	private static void Send(NetPeer peer, byte[] packet, DeliveryMethod method)
	{
		_net?.Send(peer, packet, method);
	}

	public static void SendToHost(byte id, object packet)
	{
		if (_hostPeer == null)
		{
			RimLog.Warning("[PeaceOrWar] send skipped: not connected to host");
		}
		else
		{
			Send(_hostPeer, NetCodec.Pack(id, packet), DeliveryMethod.ReliableOrdered);
		}
	}

	/// <summary>
	/// Raw, already-packed bytes. The 60 Hz mirror stream cannot afford JSON and must pick its own
	/// delivery method (unreliable for positions).
	/// </summary>
	public static void SendToHostRaw(byte[] packet, DeliveryMethod method)
	{
		if (_hostPeer == null || packet == null)
		{
			return;
		}
		Send(_hostPeer, packet, method);
	}

	public static void RefreshWorldInfo()
	{
		if (Seed.Length == 0)
		{
			Seed = ReadSeed();
		}
		if (Seed.Length != 0 && WorldHash.Length == 0)
		{
			WorldHash = ComputeWorldHash();
			if (WorldHash.Length != 0)
			{
				RimLog.Message("[PeaceOrWar] world info ready seed=" + Seed + " worldHash=" + WorldHash);
			}
		}
	}

	public static string ComputeWorldHash()
	{
		try
		{
			if (Find.World == null || Find.World.info == null)
			{
				return "";
			}
			// TilesCount is surface.TilesCount, and WorldGrid.surface stays null until the planet has
			// actually been generated. Asking for the count before that throws inside the getter, which
			// used to spam one NRE per frame during load and bury the real errors. HasWorldData reads
			// tiles.Count, so it answers "is the world built yet" without touching the null surface.
			if (Find.WorldGrid == null || Find.WorldGrid.Surface == null || !Find.WorldGrid.Surface.HasWorldData)
			{
				return "";
			}
			StringBuilder stringBuilder = new StringBuilder();
			stringBuilder.Append(Find.World.info.seedString).Append('|');
			stringBuilder.Append(Find.WorldGrid.TilesCount).Append('|');
			List<int> list = new List<int>();
			if (Find.FactionManager != null && Find.FactionManager.AllFactionsListForReading != null)
			{
				foreach (Faction item in Find.FactionManager.AllFactionsListForReading)
				{
					if (item != null)
					{
						list.Add(item.loadID);
					}
				}
			}
			list.Sort();
			for (int i = 0; i < list.Count; i++)
			{
				stringBuilder.Append(list[i]).Append(',');
			}
			using SHA256 sHA = SHA256.Create();
			byte[] array = sHA.ComputeHash(Encoding.UTF8.GetBytes(stringBuilder.ToString()));
			StringBuilder stringBuilder2 = new StringBuilder(16);
			for (int j = 0; j < 8; j++)
			{
				stringBuilder2.Append(array[j].ToString("x2"));
			}
			return stringBuilder2.ToString();
		}
		catch (Exception ex)
		{
			RimLog.Error("[PeaceOrWar] world hash failed: " + ex);
			return "";
		}
	}

	public static bool GetCounts(out int worldObjects, out int maps, out int pawns)
	{
		worldObjects = 0;
		maps = 0;
		pawns = 0;
		bool result = true;
		try
		{
			if (Find.WorldObjects != null)
			{
				worldObjects = Find.WorldObjects.WorldObjectsCount;
			}
		}
		catch (Exception ex)
		{
			result = false;
			RimLog.Error("[PeaceOrWar] world count objects failed: " + ex);
		}
		try
		{
			if (Find.Maps != null)
			{
				maps = Find.Maps.Count;
				foreach (Map map in Find.Maps)
				{
					if (map != null && map.mapPawns != null)
					{
						pawns += map.mapPawns.AllPawnsCount;
					}
				}
			}
		}
		catch (Exception ex2)
		{
			result = false;
			RimLog.Error("[PeaceOrWar] world count pawns failed: " + ex2);
		}
		return result;
	}

	// ---- 派发：把已经决定交给注册表的号装进去（方案 §1 P3）----------------------------------
	//
	// 历史状态：120/121/122 三个号本来写在本类 OnPacket 的 if/else 链里（TerritoryClaim 的领地
	// 认领三件套）。链在 WireRegistry.Dispatch 之前，所以注册表永远收不到它们 ——
	// 结果是"注册表到底是空的还是没装"从日志上分不出来（90 号那条 "has no registered handler"
	// 就是这个盲区里冒出来的）。
	//
	// 现在：号码归属不动（TerritoryClaim 里那几个 IdClaim* 常量一个都不改），只是把这三个号
	// 的处理函数搬到注册表去注册，手写链里对应分支删掉。走的路变成
	// "OnPacket → 链尾 else → WireRegistry.Dispatch → 本文件下面那三个函数"，
	// HandleRequest / HandleAccepted / HandleRejected 的签名与调用参数一个字都没变。
	//
	// 为什么不顺手把 1..78 全搬过去：那 78 个分支是并行编辑热点，一次全动等于把整条链重写一遍，
	// 冲突面和回归面都不可控。方案 §1 P3 的口径就是"先合这三套，不再新增手写分支"。
	private static void InstallDispatch()
	{
		if (_dispatchInstalled)
		{
			return;
		}
		// 先置位再注册：注册失败已由 WireRegistry 自己打 Error，不需要每次重连都重试一遍。
		_dispatchInstalled = true;
		bool ok = WireRegistry.RegisterBytes(TerritoryClaim.IdClaimRequest, OnClaimRequest, "handover.claim-request");
		ok &= WireRegistry.RegisterBytes(TerritoryClaim.IdClaimRejected, OnClaimRejected, "handover.claim-rejected");
		ok &= WireRegistry.RegisterBytes(TerritoryClaim.IdClaimAccepted, OnClaimAccepted, "handover.claim-accepted");
		if (!ok)
		{
			// 注册失败 = 这个号永远收不到包。必须喊，不能让"注册了但没人派发"这种事静默发生。
			RimLog.Error("[PeaceOrWar] dispatch install failed for the territory claim ids (120/121/122);" +
			             " those packets will now be reported as unregistered and dropped");
		}
		// 90 号（人物状态流）的注册位在 WireRegistry.RegisterStateStream，由 PawnStatePacket 那边
		// 在删掉裸钩子之后调用 —— 本文件不许碰 PawnStatePacket，所以这里只留了这句说明。
		// 交接完成前 Describe() 会把它写成 90=state.stream(raw-hook,unmerged)。
		WireRegistry.LogSummary();
	}

	// 下面三个是原手写链（旧 Session.cs:1583-1617）逐字搬过来的处理函数。
	// 唯一的差别是 body 现在是"已经剥掉 msgId 的原始字节"，正好是 NetCodec.Read<T> 要的形状，
	// 所以逻辑一行都不用改。解析失败照样把 null 交给 TerritoryClaim（它对 null 有拒绝分支，不静默）。

	private static void OnClaimRequest(NetPeer peer, byte[] body)
	{
		TerritoryClaimRequest claim = null;
		try
		{
			claim = NetCodec.Read<TerritoryClaimRequest>(body);
		}
		catch (Exception exClaim)
		{
			RimLog.Error("[PeaceOrWar] bad territory claim request: " + exClaim.Message);
		}
		TerritoryClaim.HandleRequest(peer, claim);
	}

	private static void OnClaimRejected(NetPeer peer, byte[] body)
	{
		TerritoryClaimResult claimResult = null;
		try
		{
			claimResult = NetCodec.Read<TerritoryClaimResult>(body);
		}
		catch (Exception exClaimResult)
		{
			RimLog.Error("[PeaceOrWar] bad territory claim result: " + exClaimResult.Message);
		}
		TerritoryClaim.HandleRejected(claimResult);
	}

	private static void OnClaimAccepted(NetPeer peer, byte[] body)
	{
		TerritoryClaimResult claimResult = null;
		try
		{
			claimResult = NetCodec.Read<TerritoryClaimResult>(body);
		}
		catch (Exception exClaimResult)
		{
			RimLog.Error("[PeaceOrWar] bad territory claim result: " + exClaimResult.Message);
		}
		TerritoryClaim.HandleAccepted(claimResult);
	}

	public static bool StartServer(int port, string resumeMatch = null)
	{
		InstallDispatch();
		for (int i = 1; i <= 3; i++)
		{
			Shutdown();
			IsServer = true;
			IsClient = false;
			Seed = ReadSeed();
			ClockT0 = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
			_net = new NetManager();
			_net.PeerConnected += OnPeerConnected;
			_net.PeerDisconnected += OnPeerDisconnected;
			_net.PacketReceived += OnPacket;
			if (_net.StartServer(port, "peaceorwar-m1"))
			{
				RimLog.Message("[PeaceOrWar] server listening port=" + _net.LocalPort);
				if (string.IsNullOrEmpty(resumeMatch))
				{
					SaveSync.NewMatch();
				}
				else
				{
					SaveSync.ResumeMatch(resumeMatch);
				}
				RimLog.Message("[PeaceOrWar] server ledger enabled=" + LedgerSettings.Enabled);
				return true;
			}
			RimLog.Warning("[PeaceOrWar] server bind attempt " + i + " failed on port " + port);
			Shutdown();
		}
		RimLog.Error("[PeaceOrWar] server failed to bind port " + port + " after 3 attempts");
		return false;
	}

	public static void Connect(string host, int port)
	{
		InstallDispatch();
		Shutdown();
		IsServer = false;
		IsClient = true;
		_net = new NetManager();
		_net.PeerConnected += OnPeerConnected;
		_net.PeerDisconnected += OnPeerDisconnected;
		_net.PacketReceived += OnPacket;
		if (!_net.Start(0))
		{
			RimLog.Error("[PeaceOrWar] client socket failed to start");
			Shutdown();
			return;
		}
		_connectHost = host;
		_connectPort = port;
		_handshakeOk = false;
		_attempts = 0;
		_retryAt = DateTime.UtcNow.AddSeconds(2.0);
		_connectStartedMs = Environment.TickCount64;
		_wantRejoin = false;
		_net.Connect(host, port, "peaceorwar-m1");
		RimLog.Message("[PeaceOrWar] connecting " + host + ":" + port);
	}

	public static void Poll()
	{
		// 本端玩家派系的唯一保证点：只要这个世界里还有自己的殖民者派系，它就必须是本端的
		// player 派系（def + FactionManager.ofPlayer 一起）。放着不管的后果是远行队
		// IsPlayerControlled 变 false、ColonistBar 一个头像都排不出来 —— 一次没走到握手的
		// 重连就够了（Connect -> Shutdown -> FactionView.Restore 把 def 翻回原版）。
		FactionView.Ensure();
		//IL_0031: Unknown result type (might be due to invalid IL or missing references)
		//IL_0037: Invalid comparison between Unknown and I4
		NetManager net = _net;
		if (net == null)
		{
			MenuTick();
			return;
		}
		try
		{
			net.Poll();
			_polls++;
			// 领地认领的"没等到答复"提示；不跑也不影响功能，只是输了以后没有回音。
			TerritoryClaim.Tick();
			// C：quickplay 的轮询条件收紧。以前这一行拿 Find.TickManager.Paused 当条件（每 120 次 poll
			// ≈667ms 看一次 —— 那个粗定时器完全不知道暂停是谁按的：玩家按的、远行队规划器要的、别人
			// 按的，全都一样进 HostQuickPlayResume），于是主机 1x 按暂停立刻被回到 1x、3x 点 Send caravan
			// 0.2 秒后被取消（PeaceOrWar-28480.log 17:19:48.777→17:19:49.110、17:20:29.155→17:20:29.689）。
			// 现在条件交给 TimeSync.QuickPlayMayUnpause（只读）：只有"暂停确实在身、归无主的自动暂停
			// （_autoPaused && !_plannerPause）或开局/读档暂停（_loadPause）、没有真实暂停来源
			// （TickManager.ForcePaused / WorldRoutePlanner.Active / 远端客户端规划器）"时才为 true。
			// 手动暂停、规划器暂停永远进不来；顶掉暂停的最终判定仍然只有 HostQuickPlayResume 一处。
			// 注意：TickManager.Paused 在 curTimeSpeed!=Paused 时也会是 true（只要 ForcePaused），
			// 所以它本来就不该当"有没有暂停"的判据，改为读 TimeSync 状态机的 _paused。
			if (IsServer && _quickPlay && (int)Current.ProgramState == 2 && _polls % 120 == 0 && TimeSync.QuickPlayMayUnpause && (!_clockTest || UtcNowTicks >= _clockPauseUntilMs))
			{
				try
				{
					// 解暂停只走 TimeSync 这一个入口。它负责 _paused/_speed 与 curTimeSpeed 的一致性、
					// 暂停归属闸（A）与真实暂停来源闸（B），解除时由状态机改速度并广播给客户端。
					// 以前这里是：列出所有 forcePause 窗口 Close(true) + 反射直接把 curTimeSpeed 写成
					// Normal。两条都是分叉来源 —— 状态机永久停在 paused=True（于是主机上原版
					// TickManager.Pause() 被 HostPause 吞掉，点 Send caravan 没反应），
					// Dialog_FormCaravan 又正好是 forcePause 窗口，会被一起关掉。
					TimeSync.HostQuickPlayResume("quickplay");
				}
				catch (Exception ex)
				{
					RimLog.Warning("[PeaceOrWar] quickplay unpause failed: " + ex.Message);
				}
			}
			if (IsServer && _quickPlay && _polls % 1800 == 0)
			{
				string text = "";
				try
				{
					if (Find.WindowStack != null)
					{
						List<string> list2 = new List<string>();
						foreach (Window window2 in Find.WindowStack.Windows)
						{
							list2.Add(((object)window2).GetType().Name + (window2.forcePause ? "*" : ""));
						}
						text = string.Join(",", list2.ToArray());
					}
				}
				catch (Exception ex2)
				{
					text = "err:" + ex2.Message;
				}
				RimLog.Message("[PeaceOrWar] quickplay state paused=" + Find.TickManager.Paused + " forcePause=" + Find.TickManager.ForcePaused + " longEvent=" + LongEventHandler.ForcePause + " windowPause=" + (Find.WindowStack != null && Find.WindowStack.WindowsForcePause) + " windows=" + text);
			}
			if (IsClient && !_handshakeOk && _polls % 120 == 0)
			{
				RimLog.Message("[PeaceOrWar] client waiting handshake polls=" + _polls + " peers=" + net.PeerCount);
			}
			if (IsClient && !_handshakeOk && _hostPeer == null && _attempts < 100000 && DateTime.UtcNow >= _retryAt)
			{
				_attempts++;
				_retryAt = DateTime.UtcNow.AddSeconds(5.0);
				try
				{
					net.Connect(_connectHost, _connectPort, "peaceorwar-m1");
					RimLog.Message("[PeaceOrWar] reconnect attempt " + _attempts + " to " + _connectHost + ":" + _connectPort);
				}
				catch (Exception ex3)
				{
					RimLog.Warning("[PeaceOrWar] reconnect " + _attempts + " threw: " + ex3.Message);
				}
			}
			if (IsClient && _handshakeOk && UtcNowTicks - _lastHeartbeatMs >= 2000)
			{
				_lastHeartbeatMs = UtcNowTicks;
				Send(_hostPeer, NetCodec.Pack(3, new Ping
				{
					Seq = ++_pingSeq,
					ClientTicks = UtcNowTicks
				}), DeliveryMethod.ReliableOrdered);
			}
			if (IsServer)
			{
				RefreshWorldInfo();
			}
			if (IsServer && _clockTest)
			{
				ClockTestPoll();
			}
			WorldSync.Poll();
			WorldClockSync.Poll();
			CaravanSync.Poll();
			CaravanManifestSync.Poll();
			FactionState.Poll();
			ModCompat.Poll();
			TimeSync.Poll();
			SaveSync.Poll();
			SaveResume.PollHost();
			SaveResume.Pump();
			HostLifecycle.Poll();
			ConnectionWatch.Poll();
			ColonyLedger.Poll();
			if (IsClient && WorldSync.ClientLoaded)
			{
				Landing.MaybeLand();
			}
		}
		catch (Exception ex4)
		{
			RimLog.Error("[PeaceOrWar] poll failed: " + ex4);
		}
	}

	private static void ClockTestPoll()
	{
		if (_clockTestStartMs == 0L)
		{
			_clockTestStartMs = UtcNowTicks;
			_clockAtMs = _clockTestStartMs + 10000;
		}
		long utcNowTicks = UtcNowTicks;
		try
		{
			if (_clockStep == 0 && utcNowTicks >= _clockAtMs)
			{
				SetTimeSpeed((TimeSpeed)2);
				_clockStep = 1;
				_clockAtMs = utcNowTicks + 10000;
				RimLog.Message("[PeaceOrWar] clock test phase=fast");
			}
			else if (_clockStep == 1 && utcNowTicks >= _clockAtMs)
			{
				SetTimeSpeed((TimeSpeed)0);
				_clockPauseUntilMs = utcNowTicks + 10000;
				_clockStep = 2;
				RimLog.Message("[PeaceOrWar] clock test phase=paused");
			}
			else if (_clockStep == 2 && utcNowTicks >= _clockPauseUntilMs)
			{
				SetTimeSpeed((TimeSpeed)1);
				_clockStep = 3;
				_clockAtMs = utcNowTicks + 10000;
				RimLog.Message("[PeaceOrWar] clock test phase=normal2");
			}
			else if (_clockStep == 3 && utcNowTicks >= _clockAtMs)
			{
				SetTimeSpeed((TimeSpeed)2);
				_clockStep = 1;
				_clockAtMs = utcNowTicks + 10000;
				RimLog.Message("[PeaceOrWar] clock test phase=fast");
			}
		}
		catch (Exception ex)
		{
			RimLog.Warning("[PeaceOrWar] clock test failed: " + ex.Message);
		}
	}

	private static void SetTimeSpeed(TimeSpeed speed)
	{
		//IL_002e: Unknown result type (might be due to invalid IL or missing references)
		if (Find.TickManager != null)
		{
			FieldInfo field = typeof(TickManager).GetField("curTimeSpeed", BindingFlags.Instance | BindingFlags.NonPublic);
			if (field != null)
			{
				field.SetValue(Find.TickManager, speed);
			}
		}
	}

	internal static void ReconnectLast()
	{
		string host = _connectHost;
		int port = _connectPort;
		if (string.IsNullOrEmpty(host))
		{
			return;
		}
		Connect(host, port);
		DownloadWait.Begin("\u6b63\u5728\u8fde\u63a5\u670d\u52a1\u5668\u2026");
	}

	internal static void QueueAutoRejoin()
	{
		_wantRejoin = true;
		_rejoinAt = DateTime.UtcNow.AddSeconds(2.0);
		RimLog.Message("[PeaceOrWar] auto rejoin queued host=" + _connectHost + ":" + _connectPort);
	}

	private static void MenuTick()
	{
		if (!_wantRejoin || Current.Game != null || IsServer || IsClient)
		{
			return;
		}
		if (DateTime.UtcNow < _rejoinAt)
		{
			return;
		}
		string host = _connectHost;
		int port = _connectPort;
		if (string.IsNullOrEmpty(host))
		{
			return;
		}
		_rejoinAt = DateTime.UtcNow.AddSeconds(5.0);
		_wantRejoin = false;
		Connect(host, port);
		DownloadWait.Begin("\u6b63\u5728\u91cd\u65b0\u8fde\u63a5\u670d\u52a1\u5668\u2026");
	}

	public static void Shutdown()
	{
		NetManager net = _net;
		_net = null;
		_hostPeer = null;
		IsServer = false;
		IsClient = false;
		WorldSync.Reset();
		WorldClockSync.Reset();
		CaravanSync.Reset();
		CaravanManifestSync.Reset();
		SaveSync.Reset();
		DownloadWait.Reset();
		SaveResume.Reset();
		TimeSync.Reset();
		Landing.Reset();
		ColonyLedger.Reset();
		// 下面五张表都由 Patch_RootPlayUpdate 每帧跑，以前没有任何清零入口，
		// 会话关了它们还在，换局后会拿上一局的 faction / tile / label 继续在新会话里发包。
		TroopReturn.Reset();
		EscapeReturn.Reset();
		DeliveryAck.Reset();
		MapEnter.Reset();
		TroopCommand.Reset();
		// 战斗会话与交接台账都是"跨局会串味"的静态表，必须在这里清。
		BattleSession.Reset();
		MapTransfer.ResetHandovers();
		TerritoryClaim.Reset();
		FactionState.Reset();
		// 镜像登记表（图→sha、段号）以前一次都不清：换局后旧 Map 对象还在堆上，
		// "已经加载过这张图"的判断照样通过，于是点同一块地只打一行 skip、屏幕上什么都不出现。
		// ResetAll 不清本地 thingIDNumber 计数器，也不回退段号（回退会让新旧图的号撞上）。
		try
		{
			MirrorStream.ResetAll();
			MapMirror.ResetAll();
			// 表现事件通道（91 号）与重建器的静态表：不清会把上一局的 tile→出站箱、
			// Sustainer 引用、thingIDNumber 键带到新会话里，表现层会串味。
			VisualEvent.Reset();
			VisualRebuild.Reset();
		}
		catch (Exception exMirror)
		{
			RimLog.Error("[PeaceOrWar] shutdown: mirror reset failed: " + exMirror.Message);
		}
		HostLedgerEnabled = true;
		_connectStartedMs = 0;
		FactionView.Restore();
		ConnectionWatch.Reset();
		HostLifecycle.Reset();
		ServerLoad.Reset();
		HostLostUi.Reset();
		net?.Stop();
	}

	public static void HandleCommandLine()
	{
		try
		{
			HandleCommandLineInner();
		}
		catch (Exception ex)
		{
			RimLog.Error("[PeaceOrWar] session start failed: " + ex);
		}
	}

	private static void HandleCommandLineInner()
	{
		string[] commandLineArgs = Environment.GetCommandLineArgs();
		foreach (string text in commandLineArgs)
		{
			if (text == "-peaceorwar-server")
			{
				EnableRunInBackground();
				StartServer(7777);
				continue;
			}
			if (text != null && text.StartsWith("-peaceorwar-name=", StringComparison.Ordinal))
			{
				_playerName = text.Substring("-peaceorwar-name=".Length);
				continue;
			}
			switch (text)
			{
			case "-peaceorwar-quickplay":
				_quickPlay = true;
				continue;
			case "-peaceorwar-clocktest":
				_clockTest = true;
				continue;
			case null:
				continue;
			}
			if (!text.StartsWith("-peaceorwar-connect=", StringComparison.Ordinal))
			{
				continue;
			}
			EnableRunInBackground();
			string text2 = text.Substring("-peaceorwar-connect=".Length);
			string host = text2;
			int port = 7777;
			int num = text2.LastIndexOf(':');
			if (num > 0)
			{
				host = text2.Substring(0, num);
				if (int.TryParse(text2.Substring(num + 1), out var result))
				{
					port = result;
				}
			}
			Connect(host, port);
		}
	}

	public static void TryAutoPlay()
	{
		//IL_0021: Unknown result type (might be due to invalid IL or missing references)
		//IL_0026: Unknown result type (might be due to invalid IL or missing references)
		//IL_004d: Unknown result type (might be due to invalid IL or missing references)
		//IL_0052: Unknown result type (might be due to invalid IL or missing references)
		if (!_quickPlay || _quickPlayStarted || !IsServer)
		{
			return;
		}
		_quickPlayStarted = true;
		try
		{
			RimLog.Message("[PeaceOrWar] quick play requested state=" + ((object)Current.ProgramState/*cast due to constrained. prefix*/).ToString());
			Root_Play.SetupForQuickTestPlay();
			PageUtility.InitGameStart();
			RimLog.Message("[PeaceOrWar] quick play started state=" + ((object)Current.ProgramState/*cast due to constrained. prefix*/).ToString() + " world=" + (Find.World != null));
		}
		catch (Exception ex)
		{
			RimLog.Error("[PeaceOrWar] quick play failed: " + ex);
		}
	}

	public static void TryDumpMods()
	{
		//IL_000e: Unknown result type (might be due to invalid IL or missing references)
		//IL_00b7: Unknown result type (might be due to invalid IL or missing references)
		//IL_00bc: Unknown result type (might be due to invalid IL or missing references)
		//IL_01c2: Unknown result type (might be due to invalid IL or missing references)
		//IL_01cc: Expected Obj, but got Unknown
		if (!_dumpMods || _dumpModsDone || (int)Current.ProgramState != 0 || Find.WindowStack == null)
		{
			return;
		}
		_dumpModsDone = true;
		try
		{
			int num = 0;
			foreach (ModMetaData allInstalledMod in ModLister.AllInstalledMods)
			{
				if (allInstalledMod.PackageId != null && allInstalledMod.PackageId.IndexOf("peaceorwar", StringComparison.OrdinalIgnoreCase) >= 0)
				{
					num++;
					RimLog.Message("[PeaceOrWar] dumpmods installed id=" + allInstalledMod.PackageId + " name=" + allInstalledMod.Name + " root=" + ((allInstalledMod.RootDir == null) ? "<null>" : allInstalledMod.RootDir.FullName) + " source=" + ((object)allInstalledMod.Source/*cast due to constrained. prefix*/).ToString());
				}
			}
			int num2 = 0;
			foreach (ModMetaData item in ModsConfig.ActiveModsInLoadOrder)
			{
				if (item.PackageId != null && item.PackageId.IndexOf("peaceorwar", StringComparison.OrdinalIgnoreCase) >= 0)
				{
					num2++;
					RimLog.Message("[PeaceOrWar] dumpmods active id=" + item.PackageId + " name=" + item.Name + " root=" + ((item.RootDir == null) ? "<null>" : item.RootDir.FullName));
				}
			}
			RimLog.Message("[PeaceOrWar] dumpmods result installed=" + num + " active=" + num2);
			Find.WindowStack.Add((Window)new Page_ModsConfig());
			_diagPageTicks = 0;
			RimLog.Message("[PeaceOrWar] dumpmods opening mods page");
		}
		catch (Exception ex)
		{
			RimLog.Error("[PeaceOrWar] dumpmods failed: " + ex);
		}
	}

	public static void TickDiagPage()
	{
		if (_diagPageTicks < 0 || Find.WindowStack == null)
		{
			return;
		}
		_diagPageTicks++;
		if (_diagPageTicks == 120)
		{
			try
			{
				int num = 0;
				foreach (ModMetaData item in ModsConfig.ActiveModsInLoadOrder)
				{
					RimLog.Message("[PeaceOrWar] dumpmods page active[" + num + "] id=" + item.PackageId + " root=" + ((item.RootDir == null) ? "<null>" : item.RootDir.FullName));
					num++;
				}
				RimLog.Message("[PeaceOrWar] dumpmods page count=" + num);
			}
			catch (Exception ex)
			{
				RimLog.Error("[PeaceOrWar] dumpmods page dump failed: " + ex);
			}
		}
		if (_diagPageTicks == 1200)
		{
			Find.WindowStack.TryRemove(typeof(Page_ModsConfig), false);
			RimLog.Message("[PeaceOrWar] dumpmods closed mods page");
		}
	}

	internal static void EnableRunInBackground()
	{
		try
		{
			if (!Prefs.RunInBackground)
			{
				Prefs.RunInBackground = true;
			}
			RimLog.Message("[PeaceOrWar] run in background enabled");
		}
		catch (Exception ex)
		{
			RimLog.Warning("[PeaceOrWar] could not enable run in background: " + ex.Message);
		}
	}

	private static string ReadSeed()
	{
		try
		{
			if (Find.World != null && Find.World.info != null)
			{
				return Find.World.info.seedString ?? "";
			}
		}
		catch (Exception ex)
		{
			RimLog.Warning("[PeaceOrWar] read seed failed: " + ex.Message);
		}
		return "";
	}

	private static void OnPeerConnected(NetPeer peer)
	{
		RimLog.Message("[PeaceOrWar] peer connected " + peer.Address?.ToString() + ":" + peer.Port);
		if (IsClient)
		{
			_hostPeer = peer;
			if (string.IsNullOrEmpty(_playerName))
			{
				_playerName = Environment.UserName;
			}
			Handshake message = new Handshake
			{
				ProtoVersion = 1,
				ModHash = ModFingerprint.Hash,
				Seed = "",
				Name = (string.IsNullOrEmpty(_playerName) ? Environment.UserName : _playerName)
			};
			Send(peer, NetCodec.Pack(1, message), DeliveryMethod.ReliableOrdered);
		}
	}

	private static void OnPeerDisconnected(NetPeer peer, DisconnectInfo info)
	{
		RimLog.Message("[PeaceOrWar] peer disconnected " + peer.Address?.ToString() + ":" + peer.Port + " reason=" + info.Reason);
		WorldSync.OnDisconnected(peer);
		ColonyLedger.OnDisconnected(peer);
		if (IsServer)
		{
			// OnClientLeft reads the peer -> faction id, so it runs before the mapping is dropped.
			ConnectionWatch.OnClientLeft(peer, info);
		}
		// 观看登记要在 peer -> faction 映射被删之前清掉，否则会一直给一个已经断线的人发流。
		MirrorStream.OnPeerLeft(peer);
		PlayerFactionSync.OnDisconnected(peer);
		if (IsClient && peer == _hostPeer)
		{
			ConnectionWatch.OnHostLost(info);
			_hostPeer = null;
			_handshakeOk = false;
			_retryAt = DateTime.UtcNow.AddSeconds(2.0);
		}
	}

	private static void OnPacket(NetPeer peer, byte[] payload, DeliveryMethod method)
	{
		if (!NetCodec.TryUnpack(payload, out var id, out var body))
		{
			return;
		}
		ConnectionWatch.NotePacket(peer);
		if (id == 1 && IsServer)
		{
			HandleHandshake(peer, body);
			return;
		}
		if (id == 2 && IsClient)
		{
			HandleHandshakeAck(peer, body);
			return;
		}
		switch (id)
		{
		case 3:
		{
			Ping ping = null;
			try
			{
				ping = NetCodec.Read<Ping>(body);
			}
			catch (Exception ex32)
			{
				RimLog.Warning("[PeaceOrWar] bad ping: " + ex32.Message);
			}
			if (IsServer && ping != null)
			{
				Send(peer, NetCodec.Pack(4, new Pong
				{
					Seq = ping.Seq,
					ClientTicks = ping.ClientTicks,
					ServerTicks = UtcNowTicks
				}), DeliveryMethod.ReliableOrdered);
			}
			break;
		}
		case 4:
			if (IsClient)
			{
				Pong pong = null;
				try
				{
					pong = NetCodec.Read<Pong>(body);
				}
				catch (Exception ex)
				{
					RimLog.Warning("[PeaceOrWar] bad pong: " + ex.Message);
				}
				if (pong != null && pong.Seq % 10 == 1)
				{
					Session.LastRttMs = (int)(UtcNowTicks - pong.ClientTicks);
					RimLog.Message("[PeaceOrWar] heartbeat seq=" + pong.Seq + " rtt=" + (UtcNowTicks - pong.ClientTicks) + "ms");
				}
				break;
			}
			goto default;
		default:
			// 战斗模块占 100–119，全部落在这个 default 分支里。
			// 不加这一行，整套战斗会话收不到任何包（等于没装）。
			if (BattleSession.TryHandlePacket(peer, id, body))
			{
				break;
			}
			if (id == 5 && IsServer)
			{
				WorldSync.OnWorldRequest(peer);
				break;
			}
			if (id == 6 && IsClient)
			{
				WorldDataStart start = null;
				try
				{
					start = NetCodec.Read<WorldDataStart>(body);
				}
				catch (Exception ex2)
				{
					RimLog.Error("[PeaceOrWar] bad world start: " + ex2.Message);
				}
				WorldSync.OnStart(peer, start);
				break;
			}
			if (id == 7 && IsClient)
			{
				WorldDataChunk chunk = null;
				try
				{
					chunk = NetCodec.Read<WorldDataChunk>(body);
				}
				catch (Exception ex3)
				{
					RimLog.Error("[PeaceOrWar] bad world chunk: " + ex3.Message);
				}
				WorldSync.OnChunk(chunk);
				break;
			}
			if (id == 8 && IsServer)
			{
				WorldDataAck ack = null;
				try
				{
					ack = NetCodec.Read<WorldDataAck>(body);
				}
				catch (Exception ex4)
				{
					RimLog.Error("[PeaceOrWar] bad world ack: " + ex4.Message);
				}
				WorldSync.OnAck(peer, ack);
				break;
			}
			if (id == 9 && IsServer)
			{
				WorldDataDone done = null;
				try
				{
					done = NetCodec.Read<WorldDataDone>(body);
				}
				catch (Exception ex5)
				{
					RimLog.Error("[PeaceOrWar] bad world done: " + ex5.Message);
				}
				WorldSync.OnDone(done);
				break;
			}
			if (id == 10 && IsClient)
			{
				WorldClock clock = null;
				try
				{
					clock = NetCodec.Read<WorldClock>(body);
				}
				catch (Exception ex6)
				{
					RimLog.Error("[PeaceOrWar] bad world clock: " + ex6.Message);
				}
				WorldClockSync.OnClock(clock);
				break;
			}
			if (id == 20 && IsServer)
			{
				try
				{
					WorldClockSync.OnResyncRequest();
					break;
				}
				catch (Exception ex7)
				{
					RimLog.Warning("[PeaceOrWar] bad clock resync: " + ex7.Message);
					break;
				}
			}
			if (id == 11 && IsClient)
			{
				PlayerFaction faction = null;
				try
				{
					faction = NetCodec.Read<PlayerFaction>(body);
				}
				catch (Exception ex8)
				{
					RimLog.Error("[PeaceOrWar] bad player faction: " + ex8.Message);
				}
				PlayerFactionSync.OnFaction(faction);
			}
			else if (id == 12 && IsServer)
			{
				LedgerStart start2 = null;
				try
				{
					start2 = NetCodec.Read<LedgerStart>(body);
				}
				catch (Exception ex9)
				{
					RimLog.Error("[PeaceOrWar] bad ledger start: " + ex9.Message);
				}
				ColonyLedger.OnStart(peer, start2);
			}
			else if (id == 13 && IsServer)
			{
				LedgerChunk chunk2 = null;
				try
				{
					chunk2 = NetCodec.Read<LedgerChunk>(body);
				}
				catch (Exception ex10)
				{
					RimLog.Error("[PeaceOrWar] bad ledger chunk: " + ex10.Message);
				}
				ColonyLedger.OnChunk(peer, chunk2);
			}
			else if (id == 14 && IsServer)
			{
				LandingReport report = null;
				try
				{
					report = NetCodec.Read<LandingReport>(body);
				}
				catch (Exception ex11)
				{
					RimLog.Error("[PeaceOrWar] bad landing report: " + ex11.Message);
				}
				SettlementSync.HandleLandingReport(peer, report);
			}
			else if (id == 15 && IsClient)
			{
				SettlementAdded added = null;
				try
				{
					added = NetCodec.Read<SettlementAdded>(body);
				}
				catch (Exception ex12)
				{
					RimLog.Error("[PeaceOrWar] bad settlement added: " + ex12.Message);
				}
				SettlementSync.HandleSettlementAdded(added);
			}
			else if (id == 28 && IsServer)
			{
				SaveInfoRequest req = null;
				try
				{
					req = NetCodec.Read<SaveInfoRequest>(body);
				}
				catch (Exception ex13)
				{
					RimLog.Error("[PeaceOrWar] bad save info request: " + ex13.Message);
				}
				SaveResume.HostInfo(peer, req);
			}
			else if (id == 29 && IsClient)
			{
				SaveInfoReply reply = null;
				try
				{
					reply = NetCodec.Read<SaveInfoReply>(body);
				}
				catch (Exception ex14)
				{
					RimLog.Error("[PeaceOrWar] bad save info reply: " + ex14.Message);
				}
				SaveResume.OnInfo(reply);
			}
			else if (id == 30 && IsServer)
			{
				SaveFetchRequest req2 = null;
				try
				{
					req2 = NetCodec.Read<SaveFetchRequest>(body);
				}
				catch (Exception ex15)
				{
					RimLog.Error("[PeaceOrWar] bad save fetch request: " + ex15.Message);
				}
				SaveResume.HostFetch(peer, req2);
			}
			else if (id == 31 && IsClient)
			{
				SaveFetchStart start3 = null;
				try
				{
					start3 = NetCodec.Read<SaveFetchStart>(body);
				}
				catch (Exception ex16)
				{
					RimLog.Error("[PeaceOrWar] bad save fetch start: " + ex16.Message);
				}
				SaveResume.OnFetchStart(start3);
			}
			else if (id == 32 && IsClient)
			{
				SaveFetchChunk chunk3 = null;
				try
				{
					chunk3 = NetCodec.Read<SaveFetchChunk>(body);
				}
				catch (Exception ex17)
				{
					RimLog.Error("[PeaceOrWar] bad save fetch chunk: " + ex17.Message);
				}
				SaveResume.OnFetchChunk(chunk3);
			}
			else if (id == 33 && IsClient)
			{
				SaveFetchDone done2 = null;
				try
				{
					done2 = NetCodec.Read<SaveFetchDone>(body);
				}
				catch (Exception ex18)
				{
					RimLog.Error("[PeaceOrWar] bad save fetch done: " + ex18.Message);
				}
				SaveResume.OnFetchDone(done2);
			}
			else if (id == 24 && IsClient)
			{
				SaveRequest req3 = null;
				try
				{
					req3 = NetCodec.Read<SaveRequest>(body);
				}
				catch (Exception ex19)
				{
					RimLog.Error("[PeaceOrWar] bad save request: " + ex19.Message);
				}
				SaveSync.HandleRequest(req3);
			}
			else if (id == 25 && IsServer)
			{
				SaveUploadStart s = null;
				try
				{
					s = NetCodec.Read<SaveUploadStart>(body);
				}
				catch (Exception ex20)
				{
					RimLog.Error("[PeaceOrWar] bad save upload start: " + ex20.Message);
				}
				SaveSync.HandleStart(peer, s);
			}
			else if (id == 26 && IsServer)
			{
				SaveUploadChunk c = null;
				try
				{
					c = NetCodec.Read<SaveUploadChunk>(body);
				}
				catch (Exception ex21)
				{
					RimLog.Error("[PeaceOrWar] bad save upload chunk: " + ex21.Message);
				}
				SaveSync.HandleChunk(peer, c);
			}
			else if (id == 34 && IsServer)
			{
				SaveFailed f = null;
				try
				{
					f = NetCodec.Read<SaveFailed>(body);
				}
				catch (Exception ex22)
				{
					RimLog.Error("[PeaceOrWar] bad save failed: " + ex22.Message);
				}
				SaveSync.HandleFailed(peer, f);
			}
			else if (id == 27 && IsServer)
			{
				SaveUploadDone d = null;
				try
				{
					d = NetCodec.Read<SaveUploadDone>(body);
				}
				catch (Exception ex23)
				{
					RimLog.Error("[PeaceOrWar] bad save upload done: " + ex23.Message);
				}
				SaveSync.HandleDone(peer, d);
			}
			else if (id == 35 && IsClient)
			{
				HostLeaving leaving = null;
				try
				{
					leaving = NetCodec.Read<HostLeaving>(body);
				}
				catch (Exception ex24)
				{
					RimLog.Error("[PeaceOrWar] bad host leaving: " + ex24.Message);
				}
				ConnectionWatch.OnHostLeaving(leaving);
			}
			else if (id == 23 && IsClient)
			{
				PeerLeft left = null;
				try
				{
					left = NetCodec.Read<PeerLeft>(body);
				}
				catch (Exception ex25)
				{
					RimLog.Error("[PeaceOrWar] bad peer left: " + ex25.Message);
				}
				ConnectionWatch.OnPeerLeftPacket(left);
			}
			else if (id == 22 && IsServer)
			{
				FactionRenamePacket msg = null;
				try
				{
					msg = NetCodec.Read<FactionRenamePacket>(body);
				}
				catch (Exception ex26)
				{
					RimLog.Error("[PeaceOrWar] bad faction rename: " + ex26.Message);
				}
				FactionRename.HandleRequest(peer, msg);
			}
			else if (id == 22 && IsClient)
			{
				FactionRenamePacket msg2 = null;
				try
				{
					msg2 = NetCodec.Read<FactionRenamePacket>(body);
				}
				catch (Exception ex27)
				{
					RimLog.Error("[PeaceOrWar] bad faction rename: " + ex27.Message);
				}
				FactionRename.HandleBroadcast(msg2);
			}
			else if (id == 16 && IsServer)
			{
				TimeControl c2 = null;
				try
				{
					c2 = NetCodec.Read<TimeControl>(body);
				}
				catch (Exception ex28)
				{
					RimLog.Error("[PeaceOrWar] bad time control: " + ex28.Message);
				}
				TimeSync.HandleControl(peer, c2);
			}
			else if (id == 19 && IsServer)
			{
				TimeVoteAck ack2 = null;
				try
				{
					ack2 = NetCodec.Read<TimeVoteAck>(body);
				}
				catch (Exception ex29)
				{
					RimLog.Error("[PeaceOrWar] bad time vote ack: " + ex29.Message);
				}
				TimeSync.HandleVoteAck(peer, ack2);
			}
			else if (id == 17 && IsClient)
			{
				TimeState state = null;
				try
				{
					state = NetCodec.Read<TimeState>(body);
				}
				catch (Exception ex30)
				{
					RimLog.Error("[PeaceOrWar] bad time state: " + ex30.Message);
				}
				TimeSync.HandleState(state);
			}
			else if (id == 18 && IsClient)
			{
				TimeVote vote = null;
				try
				{
					vote = NetCodec.Read<TimeVote>(body);
				}
				catch (Exception ex31)
				{
					RimLog.Error("[PeaceOrWar] bad time vote: " + ex31.Message);
				}
				TimeSync.HandleVote(vote);
			}
			else if (id == NetCodec.IdCaravanRoute)
			{
				CaravanRoute route = null;
				try
				{
					route = NetCodec.Read<CaravanRoute>(body);
				}
				catch (Exception exCaravanRoute)
				{
					RimLog.Error("[PeaceOrWar] bad caravan route: " + exCaravanRoute.Message);
				}
				CaravanSync.HandleRoute(peer, route, payload);
			}
			else if (id == NetCodec.IdCaravanNode)
			{
				CaravanNode node = null;
				try
				{
					node = NetCodec.Read<CaravanNode>(body);
				}
				catch (Exception exCaravanNode)
				{
					RimLog.Error("[PeaceOrWar] bad caravan node: " + exCaravanNode.Message);
				}
				CaravanSync.HandleNode(peer, node, payload);
			}
			else if (id == NetCodec.IdPeerBack && IsClient)
			{
				PeerBack back = null;
				try
				{
					back = NetCodec.Read<PeerBack>(body);
				}
				catch (Exception exPeerBack)
				{
					RimLog.Error("[PeaceOrWar] bad peer back: " + exPeerBack.Message);
				}
				FactionState.HandlePeerBack(back);
			}
			else if (id == NetCodec.IdFactionStateQuery && IsServer)
			{
				FactionStateQuery stateQuery = null;
				try
				{
					stateQuery = NetCodec.Read<FactionStateQuery>(body);
				}
				catch (Exception exStateQuery)
				{
					RimLog.Error("[PeaceOrWar] bad faction state query: " + exStateQuery.Message);
				}
				FactionState.HandleQuery(peer, stateQuery);
			}
			else if (id == NetCodec.IdFactionStateReply && IsClient)
			{
				FactionStateReply stateReply = null;
				try
				{
					stateReply = NetCodec.Read<FactionStateReply>(body);
				}
				catch (Exception exStateReply)
				{
					RimLog.Error("[PeaceOrWar] bad faction state reply: " + exStateReply.Message);
				}
				FactionState.HandleReply(stateReply);
			}
			else if (id == NetCodec.IdWarRequest && IsServer)
			{
				WarRequest warRequest = null;
				try
				{
					warRequest = NetCodec.Read<WarRequest>(body);
				}
				catch (Exception exWarRequest)
				{
					RimLog.Error("[PeaceOrWar] bad war request: " + exWarRequest.Message);
				}
				FactionState.HandleWarRequest(peer, warRequest);
			}
			else if (id == NetCodec.IdWarDeclared && IsClient)
			{
				WarDeclared warDeclared = null;
				try
				{
					warDeclared = NetCodec.Read<WarDeclared>(body);
				}
				catch (Exception exWarDeclared)
				{
					RimLog.Error("[PeaceOrWar] bad war declared: " + exWarDeclared.Message);
				}
				FactionState.HandleWarDeclared(warDeclared);
			}
			else if (id == NetCodec.IdCaravanManifest)
			{
				CaravanManifest header = null;
				try
				{
					header = NetCodec.Read<CaravanManifest>(body);
				}
				catch (Exception exManifest)
				{
					RimLog.Error("[PeaceOrWar] bad caravan manifest: " + exManifest.Message);
				}
				CaravanManifestSync.HandleHeader(peer, header, payload);
			}
			else if (id == NetCodec.IdCaravanManifestChunk)
			{
				CaravanManifestChunk manifestChunk = null;
				try
				{
					manifestChunk = NetCodec.Read<CaravanManifestChunk>(body);
				}
				catch (Exception exManifestChunk)
				{
					RimLog.Error("[PeaceOrWar] bad caravan manifest chunk: " + exManifestChunk.Message);
				}
				CaravanManifestSync.HandleChunk(peer, manifestChunk, payload);
			}
			else if (id == NetCodec.IdCaravanManifestDone)
			{
				CaravanManifestDone manifestDone = null;
				try
				{
					manifestDone = NetCodec.Read<CaravanManifestDone>(body);
				}
				catch (Exception exManifestDone)
				{
					RimLog.Error("[PeaceOrWar] bad caravan manifest done: " + exManifestDone.Message);
				}
				CaravanManifestSync.HandleDone(peer, manifestDone, payload);
			}
			else if (id == NetCodec.IdCaravanArrive)
			{
				CaravanArrive arrive = null;
				try
				{
					arrive = NetCodec.Read<CaravanArrive>(body);
				}
				catch (Exception exCaravanArrive)
				{
					RimLog.Error("[PeaceOrWar] bad caravan arrive: " + exCaravanArrive.Message);
				}
				CaravanSync.HandleArrive(peer, arrive, payload);
			}
			else if (id == NetCodec.IdMapEnterRequest)
			{
				MapEnterRequest mapEnter = null;
				try
				{
					mapEnter = NetCodec.Read<MapEnterRequest>(body);
				}
				catch (Exception exMapEnter)
				{
					RimLog.Error("[PeaceOrWar] bad map enter request: " + exMapEnter.Message);
				}
				MapEnter.HandleRequest(peer, mapEnter);
			}
			else if (id == NetCodec.IdMapEnterRejected)
			{
				MapEnterRejected rejected = null;
				try
				{
					rejected = NetCodec.Read<MapEnterRejected>(body);
				}
				catch (Exception exMapRejected)
				{
					RimLog.Error("[PeaceOrWar] bad map enter rejected: " + exMapRejected.Message);
				}
				MapEnter.HandleRejected(peer, rejected);
			}
			else if (id == NetCodec.IdMapEnterAbort)
			{
				MapEnterAbort abort = null;
				try
				{
					abort = NetCodec.Read<MapEnterAbort>(body);
				}
				catch (Exception exMapAbort)
				{
					RimLog.Error("[PeaceOrWar] bad map enter abort: " + exMapAbort.Message);
				}
				MapEnter.HandleAbort(peer, abort);
			}
			else if (id == NetCodec.IdPawnHealth)
			{
				PawnHealthSync health = null;
				try
				{
					health = NetCodec.Read<PawnHealthSync>(body);
				}
				catch (Exception exHealth)
				{
					RimLog.Error("[PeaceOrWar] bad pawn health sync: " + exHealth.Message);
				}
				HealthSync.Handle(peer, health);
			}
			else if (id == NetCodec.IdPawnMood)
			{
				PawnMoodSync mood = null;
				try
				{
					mood = NetCodec.Read<PawnMoodSync>(body);
				}
				catch (Exception exMood)
				{
					RimLog.Error("[PeaceOrWar] bad pawn mood sync: " + exMood.Message);
				}
				MoodSync.Handle(peer, mood);
			}
			else if (id == NetCodec.IdPawnSocial)
			{
				PawnSocialSync social = null;
				try
				{
					social = NetCodec.Read<PawnSocialSync>(body);
				}
				catch (Exception exSocial)
				{
					RimLog.Error("[PeaceOrWar] bad pawn social sync: " + exSocial.Message);
				}
				SocialSync.Handle(peer, social);
			}
			else if (id == NetCodec.IdPawnJob)
			{
				PawnJobSync job = null;
				try
				{
					job = NetCodec.Read<PawnJobSync>(body);
				}
				catch (Exception exJob)
				{
					RimLog.Error("[PeaceOrWar] bad pawn job sync: " + exJob.Message);
				}
				JobSync.Handle(peer, job);
			}
			else if (id == NetCodec.IdMapExtraDelta)
			{
				MapExtraSync extra = null;
				try
				{
					extra = NetCodec.Read<MapExtraSync>(body);
				}
				catch (Exception exExtra)
				{
					RimLog.Error("[PeaceOrWar] bad map extra delta: " + exExtra.Message);
				}
				MapExtraSyncService.Handle(peer, extra);
			}
			else if (id == NetCodec.IdTroopsLanded)
			{
				TroopsLanded troopsLanded = null;
				try
				{
					troopsLanded = NetCodec.Read<TroopsLanded>(body);
				}
				catch (Exception exTroopsLanded)
				{
					RimLog.Error("[PeaceOrWar] bad troops landed: " + exTroopsLanded.Message);
				}
				MapEnter.HandleTroopsLanded(peer, troopsLanded);
			}
			else if (id == NetCodec.IdIdeoRequest)
			{
				IdeoRequest ideoRequest = null;
				try
				{
					ideoRequest = NetCodec.Read<IdeoRequest>(body);
				}
				catch (Exception exIdeo)
				{
					RimLog.Error("[PeaceOrWar] bad ideo request: " + exIdeo.Message);
				}
				IdeoSync.HandleRequest(peer, ideoRequest);
			}
			else if (id == NetCodec.IdSettlementListRequest)
			{
				// 客户端问"世界上有哪些玩家殖民地"：主机把每条都当成普通的 IdSettlementAdded 回过去。
				SettlementSync.HandleListRequest(peer);
			}
			else if (id == NetCodec.IdFactionNameList)
			{
				FactionNameList nameList = null;
				try
				{
					nameList = NetCodec.Read<FactionNameList>(body);
				}
				catch (Exception exNameList)
				{
					RimLog.Error("[PeaceOrWar] bad faction name list: " + exNameList.Message);
				}
				SettlementSync.HandleNameList(nameList);
			}
			else if (id == NetCodec.IdTroopCommand)
			{
				// A -> host -> map owner: 让落在别人地图上的自己人回家 / 撤退。只有那块地的主人会执行。
				TroopCommandMessage cmd = null;
				try
				{
					cmd = NetCodec.Read<TroopCommandMessage>(body);
				}
				catch (Exception exCmd)
				{
					RimLog.Error("[PeaceOrWar] bad troop command: " + exCmd.Message);
				}
				TroopCommand.HandleMessage(peer, cmd);
			}
			else if (id == NetCodec.IdDeliveryAck)
			{
				// 回程包：跑回来的人送达回执。图主端等到这条才销毁本地副本。
				DeliveryAckMessage ack = null;
				try
				{
					ack = NetCodec.Read<DeliveryAckMessage>(body);
				}
				catch (Exception exAck)
				{
					RimLog.Error("[PeaceOrWar] bad delivery ack: " + exAck.Message);
				}
				DeliveryAck.Handle(peer, ack);
			}
			// 120/121/122（领地认领三件套）已经搬进 WireRegistry —— 见本文件 InstallDispatch 和
			// OnClaimRequest/OnClaimRejected/OnClaimAccepted。这里刻意**不留**分支：
			// 只要还留一句 else if，注册表就收不到这个号，两套派发就又并存了（方案 §1 P3）。
			// TerritoryClaim.HandleRequest / HandleAccepted / HandleRejected 的签名一个都没动。
			else if (id == NetCodec.IdMirrorState)
			{
				// A client can own the map being watched, so the host must pass these on. Per viewer,
				// not to everyone: the packet body starts with the tile, so the host knows exactly who
				// asked to see that map. Positions travel unreliable: a lost one is replaced next frame.
				if (IsServer)
				{
					MirrorStream.RelayToViewersOf(body, peer, NetCodec.IdMirrorState, DeliveryMethod.Unreliable);
				}
				MirrorStream.ApplyState(body);
			}
			else if (id == NetCodec.IdMirrorDelta)
			{
				if (IsServer)
				{
					MirrorStream.RelayToViewersOf(body, peer, NetCodec.IdMirrorDelta, DeliveryMethod.ReliableOrdered);
				}
				MirrorStream.ApplyDelta(body);
			}
			else if (id == NetCodec.IdMirrorUnwatch)
			{
				// "我不看这块地了" —— 主机转给图主，图主把这个人从观看名单里划掉。
				MirrorUnwatch unwatch = null;
				try
				{
					unwatch = NetCodec.Read<MirrorUnwatch>(body);
				}
				catch (Exception exUnwatch)
				{
					RimLog.Error("[PeaceOrWar] bad mirror unwatch: " + exUnwatch.Message);
				}
				MirrorStream.HandleUnwatch(peer, unwatch);
			}
			else if (id == NetCodec.IdCaravanDrop)
			{
				CaravanDrop drop = null;
				try
				{
					drop = NetCodec.Read<CaravanDrop>(body);
				}
				catch (Exception exCaravanDrop)
				{
					RimLog.Error("[PeaceOrWar] bad caravan drop: " + exCaravanDrop.Message);
				}
				CaravanSync.HandleDrop(drop);
			}
			// ---- 远程协作（A 进 B 的图，看得一样、还能干活）----------------------------
			else if (id == NetCodec.IdRemoteBuildRequest)
			{
				RemoteBuildRequest buildReq = null;
				try
				{
					buildReq = NetCodec.Read<RemoteBuildRequest>(body);
				}
				catch (Exception exBuildReq)
				{
					RimLog.Error("[PeaceOrWar] bad remote build request: " + exBuildReq.Message);
				}
				RemoteBuild.HandleRequest(peer, buildReq);
			}
			else if (id == NetCodec.IdRemoteBuildResult)
			{
				RemoteBuildResult buildRes = null;
				try
				{
					buildRes = NetCodec.Read<RemoteBuildResult>(body);
				}
				catch (Exception exBuildRes)
				{
					RimLog.Error("[PeaceOrWar] bad remote build result: " + exBuildRes.Message);
				}
				RemoteBuild.HandleResult(buildRes);
			}
			else if (id == NetCodec.IdCollabSettings)
			{
				CollabSettingsMessage collab = null;
				try
				{
					collab = NetCodec.Read<CollabSettingsMessage>(body);
				}
				catch (Exception exCollab)
				{
					RimLog.Error("[PeaceOrWar] bad collab settings: " + exCollab.Message);
				}
				// 图主是客户端时，它那条 Broadcast 只到得了主机（客户端只有一个对端），
				// 别的端收不到"这块地开没开协作"。中枢在这里补一次扇出。
				// 顺序要紧：先验发送方，验不过就别转也别落。
				// 三条路：本机自己 / 直连且派系对得上 / 主机转发时盖了章。
				// 只查 PeerMayClaim 的话，客户端上恒 false（那张表只在主机端填），
				// 主机转发给其它客户端的同意值会被整条拒掉，成对判据里"对方那半"永远 false。
				if (CollabSettings.MayTrustSettings(peer, collab))
				{
					RelayCollabSettings(collab);
					CollabSettings.Handle(peer, collab);
				}
				else
				{
					RimLog.Error("[PeaceOrWar] collab settings rejected before relay: peer claims owner=" +
					             (collab != null ? collab.OwnerFactionId : 0));
				}
			}
			else if (id == NetCodec.IdPawnDetailRequest)
			{
				PawnDetailRequest detailReq = null;
				try
				{
					detailReq = NetCodec.Read<PawnDetailRequest>(body);
				}
				catch (Exception exDetailReq)
				{
					RimLog.Error("[PeaceOrWar] bad pawn detail request: " + exDetailReq.Message);
				}
				// 这块地不是我的，就让真图主（可能是个客户端）去回答：HandleRequest 只答
				// 自己真正拥有的图，不是图主就静默 return，客户端发出的请求走到主机就断了。
				RelayPawnDetailRequest(detailReq);
				PawnDetailService.HandleRequest(peer, detailReq);
			}
			else if (id == NetCodec.IdPawnDetail)
			{
				PawnDetail detail = null;
				try
				{
					detail = NetCodec.Read<PawnDetail>(body);
				}
				catch (Exception exDetail)
				{
					RimLog.Error("[PeaceOrWar] bad pawn detail: " + exDetail.Message);
				}
				// 答案也只有一次转发机会：图主是客户端时它只能回给 peer（主机），
				// 这条包又没有"谁问的"字段，只能由中枢再播一次让发起方认领。
				RelayPawnDetail(detail);
				PawnDetailService.Handle(detail);
			}
			else if (id == NetCodec.IdMaterialUse)
			{
				MaterialUseMessage material = null;
				try
				{
					material = NetCodec.Read<MaterialUseMessage>(body);
				}
				catch (Exception exMaterial)
				{
					RimLog.Error("[PeaceOrWar] bad material use: " + exMaterial.Message);
				}
				// 这条汇总只由图主在结算时发一条；图主是客户端时它到不了发起方，中枢补扇出。
				// 先验发送方：这个包会真的扣别人好感，不能谁都能发（用户要求全都加校验）。
				if (MaterialLedger.MayTrust(peer, material))
				{
					RelayMaterialUse(material);
					MaterialLedger.Handle(material);
				}
				else
				{
					RimLog.Error("[PeaceOrWar] material use rejected: peer claims owner=" +
					             (material != null ? material.OwnerFactionId : 0));
				}
			}
			else if (id == NetCodec.IdRemoteOrderCancel)
			{
				RemoteOrderCancel cancel = null;
				try
				{
					cancel = NetCodec.Read<RemoteOrderCancel>(body);
				}
				catch (Exception exCancel)
				{
					RimLog.Error("[PeaceOrWar] bad remote order cancel: " + exCancel.Message);
				}
				RemoteBuild.HandleCancel(cancel);
			}
			else if (id == NetCodec.IdPawnOrder)
			{
				PawnOrder order = null;
				try
				{
					order = NetCodec.Read<PawnOrder>(body);
				}
				catch (Exception exOrder)
				{
					RimLog.Error("[PeaceOrWar] bad pawn order: " + exOrder.Message);
				}
				PawnOrderService.Handle(peer, order);
			}
			else if (id == NetCodec.IdDesignationSync)
			{
				DesignationSyncMessage designation = null;
				try
				{
					designation = NetCodec.Read<DesignationSyncMessage>(body);
				}
				catch (Exception exDes)
				{
					RimLog.Error("[PeaceOrWar] bad designation sync: " + exDes.Message);
				}
				DesignationSync.Handle(peer, designation);
			}
			else if (id == NetCodec.IdDesignationBatch)
			{
				// 攒批版：一次框选两千格只发这一条，观看端整批落地。
				// 和上面那条逐条的并存 —— 老版本对端发逐条照样能通。
				DesignationBatch batch = null;
				try
				{
					batch = NetCodec.Read<DesignationBatch>(body);
				}
				catch (Exception exBatch)
				{
					RimLog.Error("[PeaceOrWar] bad designation batch: " + exBatch.Message);
				}
				DesignationSync.HandleBatch(peer, batch);
			}
			// ---- 在别人地图上下命令：区域 / 清单 / 禁用允许 / 门保持开启 / 计划（2026-12-09）------
			// 五条都是同一形状：请求 Phase="" 往上走（主机核身份 + 盖章），回显 Phase="echo" 往回走。
			// 路由与身份校验全在 MapStateSync.Route 里写了一处，这里只负责把包解出来。
			else if (id == NetCodec.IdZoneSync)
			{
				ZoneSyncMessage zone = null;
				try
				{
					zone = NetCodec.Read<ZoneSyncMessage>(body);
				}
				catch (Exception exZone)
				{
					RimLog.Error("[PeaceOrWar] bad zone sync: " + exZone.Message);
				}
				ZoneSync.Handle(peer, zone);
			}
			else if (id == NetCodec.IdBillSync)
			{
				BillSyncMessage bill = null;
				try
				{
					bill = NetCodec.Read<BillSyncMessage>(body);
				}
				catch (Exception exBill)
				{
					RimLog.Error("[PeaceOrWar] bad bill sync: " + exBill.Message);
				}
				BillSync.Handle(peer, bill);
			}
			else if (id == NetCodec.IdForbidSync)
			{
				ForbidSyncMessage forbid = null;
				try
				{
					forbid = NetCodec.Read<ForbidSyncMessage>(body);
				}
				catch (Exception exForbid)
				{
					RimLog.Error("[PeaceOrWar] bad forbid sync: " + exForbid.Message);
				}
				ForbidSync.Handle(peer, forbid);
			}
			else if (id == NetCodec.IdDoorHold)
			{
				DoorHoldMessage door = null;
				try
				{
					door = NetCodec.Read<DoorHoldMessage>(body);
				}
				catch (Exception exDoor)
				{
					RimLog.Error("[PeaceOrWar] bad door hold: " + exDoor.Message);
				}
				DoorHoldSync.Handle(peer, door);
			}
			else if (id == NetCodec.IdPlanSync)
			{
				PlanSyncMessage plan = null;
				try
				{
					plan = NetCodec.Read<PlanSyncMessage>(body);
				}
				catch (Exception exPlan)
				{
					RimLog.Error("[PeaceOrWar] bad plan sync: " + exPlan.Message);
				}
				PlanSync.Handle(peer, plan);
			}
			else if (id == NetCodec.IdEscapedReport)
			{
				EscapedReport report = null;
				try
				{
					report = NetCodec.Read<EscapedReport>(body);
				}
				catch (Exception exReport)
				{
					RimLog.Error("[PeaceOrWar] bad escaped report: " + exReport.Message);
				}
				// 图主只把话发给主机，主机的客户端可能不收；这里做一次点对点转发。
				if (report != null && Session.IsServer && report.ToFactionId != FactionState.LocalFactionId())
				{
					NetPeer target;
					if (PlayerFactionSync.TryGetPeerForFaction(report.ToFactionId, out target))
					{
						_net.Send(target, NetCodec.Pack(NetCodec.IdEscapedReport, report), DeliveryMethod.ReliableOrdered);
					}
				}
				if (report != null && report.ToFactionId == FactionState.LocalFactionId())
				{
					RimLog.Message("[PeaceOrWar] 对方报告没回来的兵 tile=" + report.TileId + ": " + report.Text);
					Messages.Message(report.Text, MessageTypeDefOf.NeutralEvent, false);
				}
			}
			else if (id == NetCodec.IdGodModeSpawn)
			{
				// 71：镜像图主"上帝模式直接生成成品"的转发。蓝图那条链是 59（RemoteBuild），
				// 走的是 GenConstruct.PlaceBlueprintForBuild；DevMode 的 GenSpawn.Spawn 根本不
				// 经过蓝图，所以必须单独一条，见 GodModeRelay 的类注释。
				GodModeSpawnMessage spawn = null;
				try
				{
					spawn = NetCodec.Read<GodModeSpawnMessage>(body);
				}
				catch (Exception exSpawn)
				{
					RimLog.Error("[PeaceOrWar] bad god mode spawn: " + exSpawn.Message);
				}
				GodModeRelay.Handle(peer, spawn);
			}
			else if (id == NetCodec.IdPawnConfigSync)
			{
				PawnConfigSyncMessage config = null;
				try
				{
					config = NetCodec.Read<PawnConfigSyncMessage>(body);
				}
				catch (Exception exCfg)
				{
					RimLog.Error("[PeaceOrWar] bad pawn config sync: " + exCfg.Message);
				}
				PawnConfigSync.Handle(peer, config);
			}
			else
			{
				// 79 以上是新架构的号段：Session 不认的号交给注册表，没人注册会记 Warning，不静默丢包。
				// 必须是链尾的 else —— 无条件调用会让 1..78 的每个老包都进注册表、刷一片"未注册"。
				WireRegistry.Dispatch(id, peer, body);
			}
			break;
		}
	}

	// ---- 中枢转发：图主是客户端时的三端路由 -----------------------------------------
	//
	// 为什么需要这一段：客户端发出去的一切都只能到主机（SendToHost），而 Broadcast 覆盖的
	// 只是"连到我这台机器的对端"——客户端那边只有一个主机对端。于是 B（图主，客户端）发出的
	// 公告只到得了主机，A 看不到；A 向 B 提的请求也只到得了主机，B 看不到。
	//
	// 防环口径只有一条：**只有中枢（IsServer）转发**。客户端收到别人的包时，无论自己是不是
	// 图主都不再往下转，所以一条包最多被转发一次，转不成环。

	/// <summary>
	/// 我是不是 tileId 这块地的图主。口径照 PawnOrderService.OwnsTile：ParentFaction 是本机
	/// 玩家派系，并且不是镜像图（镜像图的 ParentFaction 也可能被写成我，但那张图不 tick，
	/// 对着它执行等于对着照片干活）。
	/// </summary>
	private static bool OwnsMapAt(int tileId)
	{
		try
		{
			if (tileId < 0 || Current.Game == null || Current.Game.Maps == null || Faction.OfPlayer == null)
			{
				return false;
			}
			List<Map> maps = Current.Game.Maps;
			for (int i = 0; i < maps.Count; i++)
			{
				Map m = maps[i];
				if (m == null || MapMirror.IsMirror(m))
				{
					continue;
				}
				if (m.Tile.tileId != tileId)
				{
					continue;
				}
				if (m.ParentFaction != null && m.ParentFaction.loadID == Faction.OfPlayer.loadID)
				{
					return true;
				}
			}
			return false;
		}
		catch
		{
			// 这里判错只影响"要不要转发"，不该把一条收包链路打断。
			return false;
		}
	}

	/// <summary>
	/// 62 请求：这块地不是我的，就让图主去回答。PawnDetailService.HandleRequest 只答自己
	/// 真正拥有的图，不是图主就静默 return —— 不转这一下，客户端发出的请求走到主机就断了。
	/// </summary>
	private static void RelayPawnDetailRequest(PawnDetailRequest req)
	{
		try
		{
			if (req == null || req.PawnId <= 0)
			{
				return;
			}
			if (req.TileId <= 0)
			{
				// 没有地块号就没法判断该谁回答（原来的口径是"任何一张我自己的图"）。广播出去
				// 等于让所有图主抢答同一份详情，宁可不转，由发起方那边按"一直在等"收场。
				RimLog.Message("[PeaceOrWar] pawn detail request not relayed: no tile id=" + req.PawnId);
				return;
			}
			if (!IsServer)
			{
				// 防环闸：非中枢不转发。真图主会自己处理；既不是图主又不是中枢的，收到的
				// 就是主机播来的那份重复包，丢掉并说明原因。
				if (!OwnsMapAt(req.TileId))
				{
					RimLog.Message("[PeaceOrWar] pawn detail request dropped: not the hub and not the owner of tile=" +
					               req.TileId);
				}
				return;
			}
			if (_net == null || OwnsMapAt(req.TileId))
			{
				// _net 为空没什么可转的；这块地是我的，HandleRequest 会直接回给 peer，不用转。
				return;
			}
			_net.Broadcast(NetCodec.Pack(NetCodec.IdPawnDetailRequest, req));
			RimLog.Message("[PeaceOrWar] pawn detail request relayed id=" + req.PawnId + " tile=" + req.TileId);
		}
		catch (Exception e)
		{
			RimLog.Error("[PeaceOrWar] pawn detail request relay failed: " + e);
		}
	}

	/// <summary>
	/// 63 答案：图主是客户端时它只能 net.Send(peer=主机)，而这条包没有"谁问的"字段，
	/// 主机照 PawnDetailService.Handle 只会记在自己缓存里，发起方永远看不到。中枢再播一次，
	/// 让真正问的那端按 PawnId 认领。不转的话 62 就算转到了图主手里，答案也回不来。
	/// </summary>
	private static void RelayPawnDetail(PawnDetail detail)
	{
		try
		{
			if (detail == null || detail.PawnId <= 0 || detail.TileId <= 0)
			{
				return;
			}
			if (!IsServer)
			{
				return; // 防环闸：非中枢不转发
			}
			if (_net == null || OwnsMapAt(detail.TileId))
			{
				// 这块地是我的：这份详情是我自己刚发出去的那份，不该再从网上收一遍再播出去。
				return;
			}
			_net.Broadcast(NetCodec.Pack(NetCodec.IdPawnDetail, detail));
			RimLog.Message("[PeaceOrWar] pawn detail relayed id=" + detail.PawnId + " tile=" + detail.TileId +
			               " name=" + detail.Name);
		}
		catch (Exception e)
		{
			RimLog.Error("[PeaceOrWar] pawn detail relay failed: " + e);
		}
	}

	/// <summary>
	/// 64 材料汇总：只由图主在结算时发一条（MaterialLedger.Settle）。图主是客户端时广播只到
	/// 得了主机，发起方看不到自己取了多少料、掉了多少好感。中枢补一次扇出。
	/// </summary>
	private static void RelayMaterialUse(MaterialUseMessage m)
	{
		try
		{
			if (m == null)
			{
				return;
			}
			if (!IsServer)
			{
				// 防环闸：非中枢只应用不转发。这条包没有地块号，客户端这端也判不出"我是不是图主"，
				// 所以不留日志 —— 每条汇总都会到，刷起来全是噪音。
				return;
			}
			if (_net == null)
			{
				return;
			}
			// 盖章：转发出去的包已经过上面那道 PeerMayClaim 核对，客户端没有那张表，认章不认表。
			m.VerifiedByHost = true;
			_net.Broadcast(NetCodec.Pack(NetCodec.IdMaterialUse, m));
			RimLog.Message("[PeaceOrWar] material use relayed thief=" + m.ThiefFactionId + " owner=" + m.OwnerFactionId +
			               " count=" + m.Count + " value=" + m.Value.ToString("F1"));
		}
		catch (Exception e)
		{
			RimLog.Error("[PeaceOrWar] material use relay failed: " + e);
		}
	}

	/// <summary>
	/// 61 协作开关：图主是客户端时，CollabSettings.Broadcast 里那句 Broadcast 只到得了主机，
	/// 发起方收不到"这块地现在开没开协作"。中枢收到别人家的设置就再播一次。
	/// </summary>
	private static void RelayCollabSettings(CollabSettingsMessage m)
	{
		try
		{
			if (m == null)
			{
				return;
			}
			if (!IsServer)
			{
				return; // 防环闸：非中枢不转发
			}
			if (_net == null)
			{
				return;
			}
			if (m.OwnerFactionId <= 0)
			{
				// 不知道是谁家的设置，转出去只会让所有端一起改本地那份，宁可不转。
				RimLog.Warning("[PeaceOrWar] collab settings not relayed: message without owner faction");
				return;
			}
			int local = FactionState.LocalFactionId();
			if (local > 0 && m.OwnerFactionId == local)
			{
				// 我自己的设置：本地那句 Broadcast 是直发，不该从网络回来；真收到了也别再播一遍。
				return;
			}
			// 盖章：转发出去的包已经过上面那道 PeerMayClaim 核对，客户端没有那张表，认章不认表。
			m.VerifiedByHost = true;
			_net.Broadcast(NetCodec.Pack(NetCodec.IdCollabSettings, m));
			RimLog.Message("[PeaceOrWar] collab settings relayed owner=" + m.OwnerFactionId +
			               " crossOrder=" + m.CrossOrderCollab + " materialShare=" + m.MaterialShare);
		}
		catch (Exception e)
		{
			RimLog.Error("[PeaceOrWar] collab settings relay failed: " + e);
		}
	}

	private static void HandleHandshake(NetPeer peer, byte[] body)
	{
		Handshake handshake = null;
		try
		{
			handshake = NetCodec.Read<Handshake>(body);
		}
		catch (Exception ex)
		{
			RimLog.Error("[PeaceOrWar] bad handshake from " + peer.Address?.ToString() + ": " + ex.Message);
		}
		HandshakeAck handshakeAck = new HandshakeAck
		{
			ProtoVersion = 1
		};
		if (handshake == null || handshake.ProtoVersion != 1)
		{
			handshakeAck.Ok = false;
			handshakeAck.ReasonCode = "proto";
			handshakeAck.Reason = "proto version mismatch (host " + 1 + ")";
		}
		else if (handshake.ModHash != ModFingerprint.Hash)
		{
			handshakeAck.Ok = false;
			handshakeAck.ReasonCode = "mod";
			handshakeAck.Reason = "mod list mismatch";
		}
		else
		{
			handshakeAck.Ok = true;
			handshakeAck.Seed = Seed;
			handshakeAck.WorldHash = WorldHash;
			handshakeAck.ClockT0 = ClockT0;
			handshakeAck.HasWorld = Current.Game != null && Find.World != null;
			handshakeAck.LedgerEnabled = LedgerSettings.Enabled;
			handshakeAck.MatchId = SaveSync.MatchId;
			PlayerFactionSync.CreateFor(peer, handshake.Name);
			ConnectionWatch.NoteName(peer, handshake.Name);
			int joinedFactionId;
			PlayerFactionSync.TryGetAssignedFactionId(peer, out joinedFactionId);
			if (joinedFactionId != 0)
			{
				// Host writes its own authoritative row first, then tells everyone (including the
				// returning player's peers). Never wait for our own broadcast to come back.
				FactionState.SetOnline(joinedFactionId, true, "handshake");
			}
		}
		Send(peer, NetCodec.Pack(2, handshakeAck), DeliveryMethod.ReliableOrdered);
		if (handshakeAck.Ok)
		{
			int joined;
			if (PlayerFactionSync.TryGetAssignedFactionId(peer, out joined))
			{
				// After the ack, so the returning side already knows which faction it is.
				FactionState.BroadcastPeerBack(joined, handshake == null ? "" : handshake.Name);
			}
		}
		if (handshakeAck.Ok)
		{
			RimLog.Message("[PeaceOrWar] handshake ok from " + peer.Address?.ToString() + ":" + peer.Port + " modHash=" + ((handshake == null) ? "?" : handshake.ModHash) + " seed=" + Seed + " worldHash=" + WorldHash);
		}
		else
		{
			RimLog.Warning("[PeaceOrWar] handshake rejected " + peer.Address?.ToString() + " code=" + handshakeAck.ReasonCode + " reason=" + handshakeAck.Reason);
		}
	}

	private static void HandleHandshakeAck(NetPeer peer, byte[] body)
	{
		HandshakeAck handshakeAck = null;
		try
		{
			handshakeAck = NetCodec.Read<HandshakeAck>(body);
		}
		catch (Exception ex)
		{
			RimLog.Error("[PeaceOrWar] bad handshake ack: " + ex.Message);
			return;
		}
		if (handshakeAck != null && handshakeAck.Ok)
		{
			Seed = handshakeAck.Seed ?? "";
			WorldHash = handshakeAck.WorldHash ?? "";
			ClockT0 = handshakeAck.ClockT0;
			_handshakeOk = true;
			HostLedgerEnabled = handshakeAck.LedgerEnabled;
			SaveSync.MatchId = handshakeAck.MatchId ?? "";
			ConnectionWatch.OnMatchAck(handshakeAck.MatchId);
			WorldClockSync.Rebase("handshake");
			RimLog.Message("[PeaceOrWar] handshake ok proto=" + handshakeAck.ProtoVersion + " seed=" + Seed + " worldHash=" + WorldHash + " clockT0=" + ClockT0 + " ledger=" + HostLedgerEnabled);
			FactionView.ApplyClientView();
			ConnectionWatch.OnHandshakeOk();
			// Ask for every culture the host has on file. A player who was offline while someone
			// else joined never saw that broadcast, so this is the only chance to catch up.
			IdeoSync.RequestAll();
			// 同一类漏洞，同一种补法：主机落地只广播一次，漏收就永远缺那栋房子。
			// 世界这时大概还没加载完，会推迟并打一行；落地后那次调用才是真正生效的。
			SettlementSync.RequestAll();
			if (handshakeAck.HasWorld)
			{
				Send(peer, NetCodec.Pack(5, new WorldRequest()), DeliveryMethod.ReliableOrdered);
				RimLog.Message("[PeaceOrWar] world request sent");
			}
			else
			{
				RimLog.Message("[PeaceOrWar] host has no world, world request skipped");
			}
		}
		else
		{
			RimLog.Warning("[PeaceOrWar] handshake rejected code=" + ((handshakeAck == null) ? "?" : handshakeAck.ReasonCode) + " reason=" + ((handshakeAck == null) ? "null ack" : handshakeAck.Reason));
		}
	}
}
