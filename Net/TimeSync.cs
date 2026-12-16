using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using LiteNetLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// Time sync rules confirmed by the user (2026-11-21):
    ///  - automatic pauses (letters / hostile map) sync to everyone and are not limited;
    ///  - a player-asked pause lasts at most 2 minutes, then the host resumes; 1 minute cooldown
    ///    after the pause ends; anyone may resume during a player pause;
    ///  - speeding up needs a 2/3 vote of all online players (host included, initiator auto-yes,
    ///    20s timeout means no, 30s block on the same target after a failed vote);
    ///  - slowing down is applied immediately.
    /// The host is the only writer of TickManager.curTimeSpeed; clients mirror the host state.
    /// </summary>
    internal static class TimeSync
    {
        internal const int KindSpeed = 0;
        internal const int KindPause = 1;
        internal const int KindResume = 2;

        private const long MaxPauseMs = 120000L;
        private const long CooldownMs = 60000L;
        private const long VoteMs = 20000L;
        private const long VoteBlockMs = 30000L;

        internal static bool Applying;

        private static readonly FieldInfo SpeedField =
            typeof(TickManager).GetField("curTimeSpeed", BindingFlags.Instance | BindingFlags.NonPublic);

        private static bool _started;
        private static TimeSpeed _speed = TimeSpeed.Normal;
        private static bool _paused;
        private static bool _linkLost;
        private static bool _autoPaused;
        private static TimeSpeed _prePauseSpeed = TimeSpeed.Normal;
        private static long _pauseStartedMs;
        private static long _cooldownUntilMs;
        private static long _lastStateMs;
        private static long _lastLogMs;
        private static long _lastClientCheckMs;
        private static long _lastClientDiagMs;

        /// <summary>
        /// 状态机与 TickManager 打架时的日志限频（毫秒）。分叉一旦每帧都纠正，日志会被刷爆，
        /// 所以纠正是每帧都做，日志最多 5 秒一行。
        /// </summary>
        private static long _lastRealignLogMs;

        /// <summary>quickplay 因为"暂停有真实来源"而放手时的日志限频（毫秒）。那一段是 2 秒轮一次，不控频会吵死。</summary>
        private static long _lastQuickPlaySkipLogMs;

        /// <summary>HostPoll 里"规划结束该恢复、但还有真实暂停来源"的日志限频（毫秒）。HostPoll 每帧都跑，不控频会刷爆。</summary>
        private static long _lastPauseSourceHeldLogMs;

        /// <summary>
        /// 这次自动暂停是不是"原版路线规划会话"要的暂停（WorldRoutePlanner 里选路线 / Dialog_FormCaravan
        /// 选人那一段）。只在暂停真正建立的那一刻判定一次，解开暂停就清掉，不会跨暂停残留。
        /// </summary>
        private static bool _plannerPause;

        /// <summary>
        /// 这次暂停是"开档/读档时游戏本来就是暂停的"：<see cref="Start"/> 时 TickManager 已经是 Paused
        /// （Prefs.PauseOnLoad / 读档回调写的），或 <see cref="RealignWithTickManager"/> 收编了一个没人
        /// 认领的暂停，或开局第一 tick 内由原版写进来的暂停。没人按过暂停 —— 所以：
        ///   ① 不受"玩家暂停最多 2 分钟"那条上限约束（HostPoll:317）；
        ///   ② quickplay 允许把它解掉（HostQuickPlayResume），因为它不是"别人按的暂停"；
        ///   ③ 解开它不写 60 秒冷却（HostResume 的 playerInitiated=false）。
        /// </summary>
        private static bool _loadPause;

        /// <summary>
        /// 主机：当前暂停是某个客户端的路线规划会话要的。客户端在 KindPause 里用既有的
        /// <see cref="TimeControl.Speed"/> 字段带 "planner=1" 过来（见 <see cref="HandleControl"/>，
        /// 不改线格式：这个字段原先在 KindPause 下恒为 0）。主机本地的 WorldRoutePlanner.Active
        /// 反映不了客户端的规划会话，所以 HostPoll 的"规划结束就恢复"不能拿本地状态去判它 ——
        /// 只能等客户端规划结束时发 KindResume(auto=true) 放掉（或那个 peer 掉线，见 HostPoll）。
        /// </summary>
        private static bool _remotePlannerPause;

        /// <summary>上面那次远端规划器暂停是谁发来的（掉线兜底用；null 表示只有名字没有 peer）。</summary>
        private static NetPeer _remotePlannerPeer;

        /// <summary>
        /// 客户端：我刚才那一下自动暂停是我自己的路线规划会话要的（<see cref="OnAutoPauseRequested"/>
        /// 记下）。规划一结束（RoutePlannerState()==0）就向主机发一次 KindResume(auto=true) 把暂停还
        /// 回去。没有这一步的话：主机把客户端发来的自动暂停记成"没人要的自动暂停"，去掉 quickplay 的
        /// 无主解暂停后 HostPoll:299（要 _plannerPause）和 HostPoll:317（要 !_autoPaused）都不会解它
        /// → 永久暂停（实测 PeaceOrWar-28480.log 17:20:16.539 主机记成 planner=False）。
        /// </summary>
        private static bool _clientPlannerPause;

        // ---- 时钟偏差探针（P1：只观测，绝不改时间）----
        // 见方案 §1 P1：两端 TicksGame 同速不同相，全库没有任何地方记录偏差。
        // 这里只读本端 tick 与主机 tick 算一行日志；任何路径都不写 TickManager，也不改 TicksGame。

        /// <summary>skew 日志限频（毫秒）。主机 beat 是 1Hz，2 秒一行足够看清抖动，也不会刷爆日志。</summary>
        private const int SkewLogMs = 2000;

        /// <summary>beat 断流多久算"参考丢了，要重新锚定"。</summary>
        private const int BeatStallMs = 3000;

        /// <summary>重锚时偏差跳变超过这么多 tick（30 秒游戏时间）就当换局/读档，不当成漂移。</summary>
        private const int SkewJumpTicks = 1800;

        /// <summary>断流后自己向主机要一次 clock resync 的最小间隔（防止每秒都问）。</summary>
        private const int ResyncAskMs = 5000;

        /// <summary>一次断流里最多要几次重播。主机真没了就别再刷日志了（连接判定是 ConnectionWatch 的事）。</summary>
        private const int MaxResyncTries = 6;

        /// <summary>是否已经见过至少一个 host beat。</summary>
        private static bool _probeHaveBeat;

        /// <summary>最近一次 beat 里的主机 TicksAbs（原样，按主机的发包时刻）。</summary>
        private static long _probeBeatTicks = -1L;

        /// <summary>本地单调毫秒：什么时候发现上面那个值变了（≈ 包到达时刻，误差一帧）。</summary>
        private static long _probeBeatAtMs;

        /// <summary>实测速率：主机每毫秒走多少 tick（1x=0.06，4x=0.24…）。用实测值，不用设定倍速。</summary>
        private static double _probeRate = 0.06;

        /// <summary>滤波后的偏差（本端 - 主机，tick）。</summary>
        private static long _skewTicks;

        /// <summary>最近一次未滤波的偏差，进日志供人核对。</summary>
        private static long _skewRaw;

        private static bool _skewHaveValue;
        private static long _skewLogAtMs;
        private static bool _skewResyncPending;
        private static long _skewResyncAskedMs;
        private static int _skewResyncTries;

        /// <summary>id 17 带回来的主机 tick（原样，未补偿），只作为独立旁证进日志。</summary>
        private static int _stateHostTicks = -1;
        private static long _stateHostTicksAtMs;

        /// <summary>最近一次算出来的"主机此刻的 TicksGame"，给其它模块读。</summary>
        private static int _hostGameTicksLatest = -1;

        // vote, host side
        private static int _voteSeq;
        private static int _voteId;
        private static int _voteTarget;
        private static long _voteDeadlineMs;
        private static int _voteTotal;
        private static int _voteYes;
        private static long _voteBlockUntilMs;
        private static int _voteBlockTarget = -1;
        private static readonly HashSet<NetPeer> _voted = new HashSet<NetPeer>();
        private static string _voteInitiator = "host";
        private static bool _voteHostAnswered;
        private static TimeVoteWindow _voteWindow;

        /// <summary>被玩家点了「忽略」的那一次投票 id。换一次投票 id 变了就照常弹。</summary>
        private static int _ignoredVoteId;

        // vote, client side
        private static int _pendingVoteId;
        private static int _pendingVoteTarget;
        private static long _pendingVoteDeadlineMs;
        private static string _pendingVoteInitiator = "";
        private static int _pendingVoteYes;
        private static int _pendingVoteTotal;
        private static bool _pendingVoteAnswered;

        internal static bool InSession
        {
            get { return Session.IsServer || Session.IsClient; }
        }

        /// <summary>Safe accessor: Find.TickManager dereferences Current.Game and throws in the main menu.</summary>
        private static TickManager Tm
        {
            get
            {
                try
                {
                    if (Current.Game == null)
                    {
                        return null;
                    }
                    return Find.TickManager;
                }
                catch (Exception)
                {
                    return null;
                }
            }
        }

        /// <summary>True only when a session is up, a game is loaded, and (for clients) the host link is alive.</summary>
        internal static bool Ready
        {
            get { return InSession && Current.Game != null && (Session.IsServer || Session.HandshakeOk || _linkLost); }
        }

        /// <summary>Client: the link died; freeze the colony until the host is back (no offline play).</summary>
        internal static void OnLinkLost()
        {
            _linkLost = true;
            _paused = true;
            _plannerPause = false;
            _remotePlannerPause = false;
            _remotePlannerPeer = null;
            // 链路没了，规划结束也发不出 resume；等链路回来后由主机状态说了算。
            _clientPlannerPause = false;
            _speed = TimeSpeed.Normal;
            ForceSetLocal(TimeSpeed.Paused);
            CloseVoteWindow();
            RimLog.Message(Bootstrap.Prefix + " time sync: link lost, game paused");
        }

        internal static void OnLinkBack()
        {
            _linkLost = false;
            RimLog.Message(Bootstrap.Prefix + " time sync: link back");
        }

        private static long NowMs
        {
            get { return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); }
        }

        internal static void Reset()
        {
            _started = false;
            _linkLost = false;
            _speed = TimeSpeed.Normal;
            _paused = false;
            _autoPaused = false;
            _prePauseSpeed = TimeSpeed.Normal;
            _pauseStartedMs = 0;
            _cooldownUntilMs = 0;
            _lastStateMs = 0;
            _lastLogMs = 0;
            _lastRealignLogMs = 0L;
            _lastQuickPlaySkipLogMs = 0L;
            _lastPauseSourceHeldLogMs = 0L;
            _plannerPause = false;
            _loadPause = false;
            _remotePlannerPause = false;
            _remotePlannerPeer = null;
            _clientPlannerPause = false;
            _voteId = 0;
            _voteTarget = 0;
            _voteDeadlineMs = 0;
            _voteTotal = 0;
            _voteYes = 0;
            _voteBlockUntilMs = 0;
            _voteBlockTarget = -1;
            _voted.Clear();
            _pendingVoteId = 0;
            _pendingVoteAnswered = false;
            // 探针状态跟着会话一起清：换局/重连后旧的主机 tick 参考没有意义。
            _probeHaveBeat = false;
            _probeBeatTicks = -1L;
            _probeBeatAtMs = 0L;
            _probeRate = 0.06;
            _skewTicks = 0L;
            _skewRaw = 0L;
            _skewHaveValue = false;
            _skewLogAtMs = 0L;
            _skewResyncPending = false;
            _skewResyncAskedMs = 0L;
            _skewResyncTries = 0;
            _stateHostTicks = -1;
            _stateHostTicksAtMs = 0L;
            _hostGameTicksLatest = -1;
        }

        internal static void Poll()
        {
            if (!Ready)
            {
                return;
            }
            if (!_started)
            {
                Start();
            }
            if (Session.IsServer)
            {
                HostPoll();
            }
            else if (Session.IsClient)
            {
                ClientPlannerWatch();
                ClientPoll();
            }
            UpdateVoteWindow();
            // 每帧都探：beat 到达时刻只能在轮询里发现，节流交给日志限频（SkewLogMs）。
            ProbeClock();
        }

        private static void Start()
        {
            TickManager tm = Tm;
            if (tm == null)
            {
                return;
            }
            _started = true;
            _speed = tm.CurTimeSpeed;
            _paused = _speed == TimeSpeed.Paused;
            _plannerPause = false;
            _autoPaused = false;
            _remotePlannerPause = false;
            _remotePlannerPeer = null;
            _clientPlannerPause = false;
            // 同步起步时 TickManager 已经是 Paused（Prefs.PauseOnLoad 读档暂停 / 开局就停着）：
            // 这不是谁按的暂停，记成"开局暂停"，只有它和"没人要的自动暂停"允许被 quickplay 解掉。
            _loadPause = _paused;
            if (_paused)
            {
                _prePauseSpeed = TimeSpeed.Normal;
            }
            RimLog.Message(Bootstrap.Prefix + " time sync start server=" + Session.IsServer +
                           " speed=" + SpeedText(_speed) + " paused=" + _paused + " loadPause=" + _loadPause);
            if (Session.IsServer)
            {
                BroadcastState();
            }
        }

        private static void HostPoll()
        {
            TickManager tm = Tm;
            if (tm == null)
            {
                return;
            }
            // 每帧对一次账：任何绕过状态机写 curTimeSpeed 的路径（旧的 quickplay 反射、诊断用的
            // Session.SetTimeSpeed、将来的第三个地方）都会在这一行被拉回同一本账，避免
            // "状态机说暂停 / 游戏在跑" 这种无声分叉（见 RealignWithTickManager 的说明）。
            RealignWithTickManager("host poll");
            // 主机本地的规划器暂停（_plannerPause 且不是远端客户端发起的）：规划会话结束就把世界放回
            // 暂停前那一档并广播。远端客户端发起的规划器暂停（_remotePlannerPause）不能拿本地
            // RoutePlannerState() 去判 —— 主机这边 WorldRoutePlanner 根本没开，一判就是 0，会把客户端
            // 的规划会话当场停掉；它只能由客户端规划结束时发来的 KindResume(auto) 放掉（HandleControl），
            // 或者那个 peer 掉线（下面第二条兜底）。
            // ForcePaused 期间不解：主机这边还压着别的 forcePause 窗口时解开，客户端没有那个窗口，会变成
            // "主机停、客户端跑"；WorldRoutePlanner.Active 与它并列算"真实暂停来源"（见 HasRealPauseSource）。
            if (_paused && _autoPaused && _plannerPause && !_remotePlannerPause && RoutePlannerState() == 0)
            {
                string blockedBy;
                if (HasRealPauseSource(tm, out blockedBy))
                {
                    LogPauseSourceHeld("route planner ended, host resume held", blockedBy);
                }
                else
                {
                    RimLog.Message(Bootstrap.Prefix + " time sync: route planner ended, host resumes (auto pause)");
                    HostResume(_prePauseSpeed, false);
                }
            }
            // 远端客户端的规划器暂停：发它来的那个 peer 掉线/断开了就没人能来放它，主机自己放掉，
            // 免得留下一个永远没人解的暂停。
            if (_paused && _remotePlannerPause && _remotePlannerPeer != null && !PeerConnected(_remotePlannerPeer))
            {
                RimLog.Message(Bootstrap.Prefix + " time sync: remote planner pause released (owner peer gone)");
                HostResume(_prePauseSpeed, false);
            }
            long now = NowMs;
            // 2 分钟上限只管"玩家主动按的暂停"（!_autoPaused 且 !_loadPause）。开局/读档暂停（_loadPause）
            // 不是谁按的，到点把它顶掉和最初那个 bug 同形（暂停自己没了）。
            if (_paused && !_autoPaused && !_loadPause && now - _pauseStartedMs >= MaxPauseMs)
            {
                RimLog.Message(Bootstrap.Prefix + " time sync: pause limit reached, host resumes");
                HostResume(_prePauseSpeed, false);
            }
            if (_voteId != 0 && now >= _voteDeadlineMs)
            {
                RimLog.Message(Bootstrap.Prefix + " time vote " + _voteId + " timed out at yes=" + _voteYes + "/" + _voteTotal);
                FailVote();
            }
            if (now - _lastStateMs >= 1000)
            {
                BroadcastState();
            }
            if (now - _lastLogMs >= 30000)
            {
                _lastLogMs = now;
                RimLog.Message(Bootstrap.Prefix + " time sync speed=" + SpeedText(_speed) + " paused=" + _paused +
                               " auto=" + _autoPaused + " planner=" + _plannerPause +
                               " remotePlanner=" + _remotePlannerPause + " loadPause=" + _loadPause +
                               " routePlanner=" + RoutePlannerState() +
                               " cooldownMs=" + Math.Max(0, _cooldownUntilMs - now));
            }
        }

        private static void BroadcastState()
        {
            _lastStateMs = NowMs;
            NetManager net = Session.Net;
            if (net == null || net.PeerCount <= 0)
            {
                return;
            }
            net.Broadcast(NetCodec.Pack(NetCodec.IdTimeState, new TimeState
            {
                Speed = (int)_speed,
                Paused = _paused,
                Auto = _autoPaused,
                // 开局/读档暂停（_loadPause）不受 2 分钟上限（HostPoll:376 已豁免），所以也不该给客户端
                // 发一个到点会"自动解"的结束时间。
                PauseEndsAtMs = _paused && !_autoPaused && !_loadPause ? _pauseStartedMs + MaxPauseMs : 0,
                CooldownUntilMs = _cooldownUntilMs,
                // 主机 tick 随包带走：客户端拿它做只读的偏差探针（TimeSync.ProbeClock）。
                HostTicks = LocalGameTicks(),
            }));
        }

        private static void ForceSetLocal(TimeSpeed value)
        {
            TickManager tm = Tm;
            if (tm == null || SpeedField == null)
            {
                return;
            }
            Applying = true;
            try
            {
                SpeedField.SetValue(tm, value);
            }
            catch (Exception e)
            {
                RimLog.Error(Bootstrap.Prefix + " time sync set speed failed: " + e.Message);
            }
            finally
            {
                Applying = false;
            }
        }

        internal static void OnSpeedIntent(TimeSpeed value)
        {
            if (!Ready)
            {
                return;
            }
            // G：速度意图取证。3x 投票到底有没有被发起、主机当时是什么 state，以前一条日志都没有
            // （PeaceOrWar-28480.log 里主机从未上过 3x、time vote 0 行）。这一行把来源端与状态机全打出来。
            RimLog.Message(Bootstrap.Prefix + " speed intent: value=" + SpeedText(value) +
                           " side=" + (Session.IsServer ? "host" : "client") + " " + StateText() +
                           " linkLost=" + _linkLost);
            if (_linkLost)
            {
                ClientPoll();
                return;
            }
            if (Session.IsServer)
            {
                HostIntent(value);
            }
            else
            {
                SendControl(KindSpeed, (int)value, false);
            }
        }

        internal static void OnTogglePause()
        {
            if (!Ready)
            {
                return;
            }
            if (_linkLost)
            {
                ClientPoll();
                return;
            }
            TickManager tm = Tm;
            if (tm == null)
            {
                return;
            }
            // 空格/暂停键也先对账：分叉时 `_paused` 会骗人（状态机说暂停、游戏在跑），
            // 于是 willPause 算反、这一下按键被吞掉（"按了空格没反应"）。
            if (Session.IsServer)
            {
                RealignWithTickManager("toggle pause");
            }
            bool willPause = !_paused;
            if (Session.IsServer)
            {
                if (willPause)
                {
                    HostPause(false);
                }
                else
                {
                    // 玩家按空格/暂停键解开：这是玩家主动 resume，照旧写 60 秒冷却。
                    HostResume(_prePauseSpeed, true);
                }
            }
            else
            {
                SendControl(willPause ? KindPause : KindResume, 0, false);
            }
        }

        internal static void OnAutoPauseRequested()
        {
            if (!Ready)
            {
                return;
            }
            if (Session.IsServer)
            {
                HostPause(true);
                return;
            }
            // 客户端：原版 TickManager.Pause() 已经被 Patch_TimeSyncPause 整个吞掉了，如果这里只发包、
            // 不动本地速度，WorldRoutePlanner.Start 返回后同一帧的 WorldRoutePlannerUpdate 就会看到
            // CurTimeSpeed != Paused → ShouldStop → Stop()，而 Start(Dialog_FormCaravan) 早就把对话框
            // TryRemove 出窗口栈了 —— 第一下点击是死的，玩家得再点一次。
            // 证据：PeaceOrWar-48392.log 17:38:51 点击，主机 17:38:51.203 才收到 time control: pause，
            // 客户端的 planner=1 直到 17:38:52.015 才出现（那一下是主机广播回来后才有的事）。
            // 所以本地先真的停：走 ForceSetLocal（不直接写字段），让第一下点击的规划器/对话框活下来。
            // 主机批不批由既有状态通道兜底：主机 HostPoll 每秒广播一次 TimeState，HandleState 收到
            // Paused=false 就 ForceSetLocal 回原速并把 _paused 改回来；ClientPoll 每秒再校一次。
            // 不做成"只在本地停、不广播"—— 这一停就是本端认为的暂停状态，下一包就会被主机口径覆盖。
            // E：这次自动暂停是不是路线规划会话要的，本端此刻就能判定（WorldRoutePlanner.Active 在
            // Start 里先置 true 再调 Pause()，wrp.cs:127/132）。判定结果两处用：
            //   ① 记进 _clientPlannerPause：规划结束（RoutePlannerState()==0）时由 ClientPlannerWatch
            //      向主机发一次 KindResume(auto=true) 把暂停还回去；
            //   ② 随 KindPause 一起带给主机（用既有的 Speed 字段，1=规划器暂停；不改线格式）。
            int plannerState = RoutePlannerState();
            _clientPlannerPause = plannerState == 1;
            TickManager tm = Tm;
            if (tm != null && tm.CurTimeSpeed != TimeSpeed.Paused)
            {
                _prePauseSpeed = tm.CurTimeSpeed;
                _paused = true;
                _autoPaused = true;
                ForceSetLocal(TimeSpeed.Paused);
                RimLog.Message(Bootstrap.Prefix + " time sync pause (client local, pending host): previous=" +
                               SpeedText(_prePauseSpeed) + " planner=" + (plannerState == 1) +
                               " plannerState=" + plannerState);
            }
            SendControl(KindPause, plannerState == 1 ? 1 : 0, true);
        }

        // Save routine: everyone follows the host pause while colony saves are collected.
        internal static void ForcePauseForSave()
        {
            try
            {
                if (Ready && Session.IsServer)
                {
                    HostPause(true);
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Bootstrap.Prefix + " save pause failed: " + e);
            }
        }

        internal static void ForceResumeAfterSave()
        {
            try
            {
                if (Ready && Session.IsServer && _paused)
                {
                    // 存档暂停是自动路径（HostPause(true)，wasAuto=true），不写玩家冷却。
                    HostResume(_prePauseSpeed, false);
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Bootstrap.Prefix + " save resume failed: " + e);
            }
        }

        private static void SendControl(int kind, int speed, bool auto)
        {
            if (!Session.IsClient)
            {
                return;
            }
            Session.SendToHost(NetCodec.IdTimeControl, new TimeControl
            {
                Kind = kind,
                Speed = speed,
                Auto = auto,
                PlayerName = Session.PlayerName,
                // 把我现在认为的主机 tick 一起带上，主机侧能直接打出"你落后多少"。
                HostTicks = HostGameTicks(),
            });
        }

        internal static void HandleControl(NetPeer peer, TimeControl c)
        {
            if (!Session.IsServer || c == null)
            {
                return;
            }
            string who = string.IsNullOrEmpty(c.PlayerName) ? "peer" : c.PlayerName;
            if (c.HostTicks >= 0)
            {
                // 客户端在包里带了自己认为的主机 tick：打出来，主机侧就能回答"你落后我多少"。
                int mine = LocalGameTicks();
                if (mine >= 0)
                {
                    RimLog.Message(Bootstrap.Prefix + " time control clock: from=" + who +
                                   " peerHostTick=" + c.HostTicks + " hostTick=" + mine +
                                   " peerBehind=" + (mine - c.HostTicks));
                }
            }
            if (c.Kind == KindPause)
            {
                // E：KindPause 的 Speed 字段原先恒为 0（TimeControl.Speed 只在 Kind==0 时按原意使用）。
                // 客户端现在用它带"这次自动暂停是原版路线规划会话要的"（1=是）。老客户端恒发 0 →
                // 主机按"不是规划器暂停"处理，和今天的表现完全一致；新客户端 + 老主机 → 老主机不看
                // 这个字段，也只是退化成今天的行为。没有加字段、没有改线格式。
                bool planner = c.Speed == 1;
                HostPause(c.Auto, planner, peer);
                RimLog.Message(Bootstrap.Prefix + " time control: pause from " + who + " auto=" + c.Auto +
                               (planner ? " planner=true" : ""));
            }
            else if (c.Kind == KindResume)
            {
                // Auto=true 是客户端规划结束时发的"把规划器暂停还回去"（ClientPlannerWatch），
                // 不是玩家按的空格：只认仍然是那个远端规划器暂停的情况，别的状态一律不动
                // （HostResume 在 !_paused 时会 HostApply(_prePauseSpeed)，可能把速度改掉，不能乱调）。
                bool plannerRelease = c.Auto;
                if (plannerRelease && (!_paused || !_remotePlannerPause))
                {
                    RimLog.Message(Bootstrap.Prefix + " time control: planner resume from " + who +
                                   " ignored paused=" + _paused + " remotePlanner=" + _remotePlannerPause);
                }
                else
                {
                    RimLog.Message(Bootstrap.Prefix + " time control: resume from " + who +
                                   (plannerRelease ? " (planner)" : "") +
                                   " paused=" + _paused + " auto=" + _autoPaused + " planner=" + _plannerPause);
                    HostResume(_prePauseSpeed, !plannerRelease);
                }
            }
            else
            {
                HostIntent((TimeSpeed)c.Speed, who, false, peer);
                RimLog.Message(Bootstrap.Prefix + " time control: speed " + SpeedText((TimeSpeed)c.Speed) + " from " + who);
            }
        }

        private static void HostIntent(TimeSpeed value, string initiator = "host", bool initiatorIsHost = true, NetPeer initiatorPeer = null)
        {
            if (value == TimeSpeed.Paused)
            {
                HostPause(false);
                return;
            }
            if (_paused)
            {
                // F：`_paused` 时任何速度意图都直接 HostResume(value) 有三层问题：
                //   ① 它会把"归规划器管的暂停"顶掉（主机自己的远行队选路线、或客户端规划器发来的暂停）→
                //      速度一变 WorldRoutePlanner.ShouldStop 立刻 Stop()，"点 Send caravan 0.2 秒后被取消"
                //      还有这一条与 quickplay 无关的路径。这里只补"暂停归属"的最小闸：规划器暂停期间
                //      不接受别人（initiatorIsHost=false，即客户端）的速度意图；主机自己点速度仍按原版语义。
                //   ② 它绕过了投票：暂停在 1x 时客户端点 3x 会直接 HostResume(3x)，`(int)value > (int)_speed`
                //      那条 StartVote 根本走不到（本轮按要求没动投票逻辑，留给主会话定）。
                //   ③ 手动暂停"任何人可以解"是类注释里写明的既有设计，这里保持不动（含冷却：别人解手动的
                //      暂停算玩家主动 resume，照旧写 60 秒冷却）。
                if (!initiatorIsHost && IsPlannerOwned())
                {
                    RimLog.Message(Bootstrap.Prefix + " time intent held: speed " + SpeedText(value) + " from " +
                                   initiator + " cannot resume a planner-owned pause (" + StateText() + ")");
                    return;
                }
                HostResume(value, true);
                return;
            }
            if ((int)value > (int)_speed)
            {
                StartVote(value, initiator, initiatorIsHost, initiatorPeer);
                return;
            }
            HostApply(value);
        }

        private static void HostApply(TimeSpeed value)
        {
            _speed = value;
            _paused = false;
            _autoPaused = false;
            _plannerPause = false;
            _remotePlannerPause = false;
            _remotePlannerPeer = null;
            _loadPause = false;
            ForceSetLocal(value);
            BroadcastState();
            RimLog.Message(Bootstrap.Prefix + " time sync apply speed=" + SpeedText(value));
        }

        /// <summary>
        /// 把 <c>_paused</c> / <c>_speed</c> 拉回 <see cref="TickManager.CurTimeSpeed"/> 的真实值。
        /// 返回 true 表示这次确实改过状态（调用方可以用它判断"刚纠过一次分叉"）。
        ///
        /// 为什么必须有这一步 —— 主机日志 PeaceOrWar-20964.log 17:38:51.435 之后的症状就是分叉：
        ///   - 状态机 <c>_paused=true</c>，TickManager 其实在跑（1x，tick 从 2990 涨到 82145）。
        ///     于是原版 <c>TickManager.Pause()</c>（WorldRoutePlanner.Start 的最后一句）被
        ///     <see cref="Patch_TimeSyncPause"/> 转给 HostPause，而 HostPause 第一句就看见
        ///     `_paused` 为 true 直接 return —— 游戏一次都没停，也不打一行日志。
        ///     紧接着 WorldRoutePlanner.ShouldStop（`CurTimeSpeed != Paused`）立刻为 true，
        ///     同一帧 Stop()，而 Start(Dialog_FormCaravan) 早就把对话框 TryRemove 出窗口栈了 →
        ///     玩家看到的是"点了没反应"（对话框要等 WorldRoutePlannerOnGUI 每帧重新 Add 回来，
        ///     可 active 已经是 false 了）。
        ///   - 反过来（TickManager 说暂停、状态机说在跑）时按"刚刚暂停"记账，防止下一次
        ///     HostResume / HostApply 拿错误的 _speed 去广播给客户端。_pauseStartedMs 取现在，
        ///     免得一个很旧的时间戳立刻触发 MaxPauseMs 那条既有逻辑。
        ///
        /// 只比字段、只读 TickManager，不碰 curTimeSpeed 的写入（写入仍然只走 ForceSetLocal）。
        /// </summary>
        private static bool RealignWithTickManager(string where)
        {
            TickManager tm = Tm;
            if (tm == null)
            {
                return false;
            }
            TimeSpeed real;
            try
            {
                real = tm.CurTimeSpeed;
            }
            catch (Exception)
            {
                return false;
            }
            bool realPaused = real == TimeSpeed.Paused;
            if (realPaused == _paused)
            {
                return false;
            }
            long now = NowMs;
            if (_paused)
            {
                // 状态机说暂停、游戏在跑：以 TickManager 为准（这就是"点了没反应"的现场）。
                _paused = false;
                _autoPaused = false;
                _plannerPause = false;
                _remotePlannerPause = false;
                _remotePlannerPeer = null;
                _loadPause = false;
                _speed = real;
                if (now - _lastRealignLogMs >= 5000)
                {
                    _lastRealignLogMs = now;
                    RimLog.Message(Bootstrap.Prefix + " time sync realign (" + where + "): state said paused, TickManager speed=" +
                                   SpeedText(real) + " -> adopted TickManager");
                }
            }
            else
            {
                // 游戏说暂停、状态机说在跑：按"刚暂停"记账。
                // 这种暂停是绕过状态机写进来的（CurTimeSpeed 的 setter 补丁没接住：会话还没 Ready、
                // 或者别的代码反射写字段），没人认领 → 记成"开局/读档暂停"（_loadPause）：不受 2 分钟
                // 玩家暂停上限约束，quickplay 可以解它，解它不写冷却。玩家按的暂停走的是
                // OnTogglePause → HostPause(false)，不会落到这一支。
                _prePauseSpeed = _speed == TimeSpeed.Paused ? TimeSpeed.Normal : _speed;
                _paused = true;
                _autoPaused = false;
                _plannerPause = false;
                _remotePlannerPause = false;
                _remotePlannerPeer = null;
                _loadPause = true;
                _pauseStartedMs = now;
                if (now - _lastRealignLogMs >= 5000)
                {
                    _lastRealignLogMs = now;
                    RimLog.Message(Bootstrap.Prefix + " time sync realign (" + where + "): state said " + SpeedText(_speed) +
                                   " but TickManager is paused -> adopted pause as loadPause");
                }
            }
            if (Session.IsServer)
            {
                BroadcastState();
            }
            return true;
        }

        /// <summary>
        /// 主机 quickplay 的"解暂停"唯一入口（Session.Poll 的 quickplay 段只调这一个方法）。
        /// 返回 true 表示这一次真的解除了暂停。
        ///
        /// 为什么不能像以前那样直接反射写 curTimeSpeed、再顺手 Close(true) 掉所有 forcePause 窗口：
        ///   ① 直接写字段绕过了 _paused/_speed 状态机 → 日志里
        ///      `time sync speed=1x paused=True`（状态机）与 `quickplay state ... paused=False`（真实）
        ///      同时成立，之后每一次原版 Pause() 都被 HostPause 的 `if (_paused) return` 吞掉；
        ///   ② Close(true) 关掉的 forcePause 窗口里就有 Dialog_FormCaravan（forcePause=true），
        ///      所以就算暂停成功了，选人窗口也会在 2 秒内被关掉、WorldRoutePlanner 随即 Stop()。
        ///
        /// 现在的规则（A：加暂停归属闸）：
        ///   - 先纠分叉（不改速度）；
        ///   - 没有暂停在身 → 什么都不做；
        ///   - 这次暂停归谁管决定能不能解，逐条见 <see cref="QuickPlayBlockReason"/>：
        ///       · 归规划器（_plannerPause / 客户端规划器 _remotePlannerPause / WorldRoutePlanner.Active==1）→ 不解；
        ///       · 归玩家（手动暂停 !_autoPaused 且不是开局暂停 _loadPause）→ 不解；
        ///       · 归真实暂停来源（TickManager.ForcePaused，或 WorldRoutePlanner 读不出来）→ 不解；
        ///       · 只剩"没人要的自动暂停"（_autoPaused && !_plannerPause）和"开局/读档暂停"（_loadPause）→ 解；
        ///   - 不解时把原因打进日志（限频 30 秒）；解时走 HostResume(_prePauseSpeed, false)：速度由状态机
        ///     改、并广播给客户端，两边一起恢复，且不写 60 秒玩家冷却（D）。
        /// </summary>
        internal static bool HostQuickPlayResume(string reason)
        {
            if (!Ready || !Session.IsServer)
            {
                return false;
            }
            TickManager tm = Tm;
            if (tm == null)
            {
                return false;
            }
            RealignWithTickManager("quickplay:" + reason);
            if (!_paused)
            {
                return false;
            }
            string why = QuickPlayBlockReason(tm);
            if (why != null)
            {
                long now = NowMs;
                if (now - _lastQuickPlaySkipLogMs >= 30000)
                {
                    _lastQuickPlaySkipLogMs = now;
                    RimLog.Message(Bootstrap.Prefix + " quickplay unpause held (" + reason + "): " + why +
                                   " " + StateText() +
                                   " tmPaused=" + tm.Paused +
                                   " windowPause=" + SafeWindowForcePause() +
                                   " longEvent=" + LongEventHandler.ForcePause +
                                   " windows=[" + WindowList() + "]");
                }
                return false;
            }
            bool wasLoad = _loadPause;
            HostResume(_prePauseSpeed, false);
            RimLog.Message(Bootstrap.Prefix + " quickplay unpaused paused=" + tm.Paused +
                           " speed=" + SpeedText(_speed) + " (" + reason + ") loadPause=" + wasLoad);
            return true;
        }

        /// <summary>
        /// quickplay 能不能解当前这个暂停：返回 null = 可以，否则返回不能解的原因（日志用）。
        /// 这是 A（暂停归属闸）与 B（把 WorldRoutePlanner.Active 算作与 ForcePaused 并列的真实暂停来源）
        /// 的唯一判定点：<see cref="HostQuickPlayResume"/> 与只读的 <see cref="QuickPlayMayUnpause"/>
        /// （Session.Poll 的入口条件）都用它，两处口径不会分叉。
        /// 判的顺序：归属（规划器 / 玩家）→ 真实来源（规划器在跑 / forcePause）。
        /// </summary>
        private static string QuickPlayBlockReason(TickManager tm)
        {
            if (tm == null)
            {
                return "no tick manager";
            }
            if (_plannerPause || _remotePlannerPause)
            {
                return "pause is owned by a route planner (plannerFlag=" + _plannerPause +
                       " remotePlanner=" + _remotePlannerPause + ")";
            }
            if (RoutePlannerState() == 1)
            {
                return "pause is owned by a route planner (WorldRoutePlanner.Active=1)";
            }
            if (RoutePlannerState() < 0)
            {
                return "route planner state unreadable (WorldRoutePlanner.Active=-1), refusing to guess";
            }
            if (!_autoPaused && !_loadPause)
            {
                return "pause is owned by the player (manual pause, auto=false loadPause=false)";
            }
            string sourceWhy;
            if (HasRealPauseSource(tm, out sourceWhy))
            {
                return "real pause source: " + sourceWhy;
            }
            return null;
        }

        /// <summary>
        /// 只读判定：Session.Poll 的 quickplay 段要不要去碰这个暂停。不再让 Session 拿
        /// <c>Find.TickManager.Paused</c> 的粗定时器（每 120 次 poll ≈ 667ms）去决定别人按的暂停 ——
        /// 只有 TimeSync 状态机认为"这个暂停没人要（自动暂停 / 开局暂停）且没有别的真实来源"时才为 true；
        /// 手动暂停、规划器暂停永远 false。不改任何状态。
        /// </summary>
        internal static bool QuickPlayMayUnpause
        {
            get
            {
                if (!Ready || !Session.IsServer)
                {
                    return false;
                }
                TickManager tm = Tm;
                if (tm == null || !_paused)
                {
                    return false;
                }
                return QuickPlayBlockReason(tm) == null;
            }
        }

        /// <summary>
        /// B："这个暂停还有没有别的真实暂停来源"（与"归谁管"无关）。true = 不能解。
        ///   - 原版路线规划会话在跑（WorldRoutePlanner.Active==1；读不出来 -1 也当有，宁可不猜）；
        ///   - 远端客户端的规划器会话（_remotePlannerPause）；
        ///   - TickManager.ForcePaused（forcePause 窗口 / 长事件 / 选点 / 重力船 / mapgen debug；读不出来当有）。
        /// why 写清是哪一个，日志原样带出去。
        /// </summary>
        private static bool HasRealPauseSource(TickManager tm, out string why)
        {
            int planner = RoutePlannerState();
            if (planner == 1)
            {
                why = "route planner active (WorldRoutePlanner.Active=1)";
                return true;
            }
            if (planner < 0)
            {
                why = "route planner state unreadable (WorldRoutePlanner.Active=-1)";
                return true;
            }
            if (_remotePlannerPause)
            {
                why = "remote client route planner owns the pause";
                return true;
            }
            bool forcePaused;
            try
            {
                forcePaused = tm != null && tm.ForcePaused;
            }
            catch (Exception)
            {
                // 读不出来就当有来源：宁可不顶掉，也不要瞎解暂停。
                forcePaused = true;
            }
            if (forcePaused)
            {
                why = "tick manager force-paused";
                return true;
            }
            why = "";
            return false;
        }

        /// <summary>HostPoll 每帧都会走到"该恢复但被真实来源挡住"，日志限频 30 秒并写清挡它的是谁。</summary>
        private static void LogPauseSourceHeld(string what, string why)
        {
            long now = NowMs;
            if (now - _lastPauseSourceHeldLogMs >= 30000)
            {
                _lastPauseSourceHeldLogMs = now;
                RimLog.Message(Bootstrap.Prefix + " time sync: " + what + ": real pause source: " + why +
                               " " + StateText() +
                               " windowPause=" + SafeWindowForcePause() +
                               " longEvent=" + LongEventHandler.ForcePause +
                               " windows=[" + WindowList() + "]");
            }
        }

        /// <summary>这次暂停是不是归规划器管（主机本地的或某个客户端的）。</summary>
        private static bool IsPlannerOwned()
        {
            return _plannerPause || _remotePlannerPause || RoutePlannerState() == 1;
        }

        /// <summary>状态机一句话快照（日志用）。只读，不改任何状态。</summary>
        internal static string StateText()
        {
            return "state(paused=" + _paused + " auto=" + _autoPaused + " planner=" + _plannerPause +
                   " remotePlanner=" + _remotePlannerPause + " loadPause=" + _loadPause +
                   " speed=" + SpeedText(_speed) + " routePlanner=" + RoutePlannerState() +
                   " cooldownMs=" + Math.Max(0, _cooldownUntilMs - NowMs) + ")";
        }

        /// <summary>peer 还连着没有（掉线兜底用；出异常按"断了"处理）。</summary>
        private static bool PeerConnected(NetPeer peer)
        {
            if (peer == null)
            {
                return false;
            }
            try
            {
                return peer.ConnectionState == ConnectionState.Connected;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// 原版路线规划会话在不在跑：1 = 在跑，0 = 不在，-1 = 读不出来。
        /// 只读 <see cref="WorldRoutePlanner.Active"/>（wrp.cs:44 `public bool Active => active;`），
        /// 不 patch 它、不替代它 —— 只是让 TimeSync 知道"这次暂停是谁要的、它结束了没有"。
        /// 读不出来时返回 -1：调用方据此"两边都不动"（暂停时不打标记、恢复时不猜），
        /// 代价只是这次不自动恢复，绝不拿不确定的信息去解暂停。
        /// </summary>
        private static int RoutePlannerState()
        {
            try
            {
                // 类型在 RimWorld.Planet（wrp.cs:9 `namespace RimWorld.Planet;`），这里写全名，
                // 不给 TimeSync.cs 的 using 列表添新命名空间（避免和已有类型重名）。
                RimWorld.Planet.WorldRoutePlanner planner = Find.WorldRoutePlanner;
                if (planner == null)
                {
                    return -1;
                }
                return planner.Active ? 1 : 0;
            }
            catch (Exception)
            {
                return -1;
            }
        }

        /// <summary>
        /// 主机建立/升级一次暂停。
        /// <paramref name="remotePlanner"/>：这次请求来自客户端、且客户端说它是路线规划会话要的
        /// （KindPause 的 Speed==1），此时 <paramref name="remotePeer"/> 记下发它来的 peer。
        /// </summary>
        private static void HostPause(bool auto, bool remotePlanner = false, NetPeer remotePeer = null)
        {
            if (Tm == null)
            {
                return;
            }
            // 先纠分叉再判断 `_paused`：PeaceOrWar-20964.log 里 `time sync speed=1x paused=True` 那一串
            // 就是这一步之前的状态 —— `_paused` 卡在 true 而游戏在跑，于是下面 `if (_paused) return`
            // 把原版 TickManager.Pause() 的请求整条吞掉，一次真暂停都没发生（主机"点了没反应"）。
            RealignWithTickManager("pause request auto=" + auto + (remotePlanner ? " remotePlanner=true" : ""));
            if (_paused)
            {
                // 已经真的暂停了，但这次请求可能是路线规划要的另一种暂停：
                // 现场最容易走的一条 —— 主机自己先按空格（OnTogglePause → HostPause(false)，
                // _autoPaused=false），再去点 Send/Form caravan，这时 WorldRoutePlanner.Start 里的
                // Find.TickManager.Pause() → 本方法(auto=true)。如果不在这儿升级，
                // _plannerPause 永远不置位、_autoPaused 还是 false，HostPoll 的
                // `_paused && !_autoPaused && now - _pauseStartedMs >= MaxPauseMs` 到点就
                // HostResume —— 正在选人的规划器被顶掉，和最初那个 bug 同形，只是触发条件变窄。
                // 升级只改"这次暂停归谁管"，不动 MaxPauseMs 的数值和语义：一旦是自动暂停，
                // 它本来就不受 2 分钟上限约束（这是既有规则）；规划结束后由 HostPoll 放回原速。
                // E：客端的规划器暂停同样要归到"规划器暂停"（_plannerPause + _remotePlannerPause），
                // 否则它就是一个"没人要的自动暂停"，quickplay 一路就把它顶掉了。
                int plannerState = RoutePlannerState();
                bool plannerWanted = auto && (remotePlanner || plannerState == 1);
                // 主机自己的规划器已经在管这个暂停时（localOwned）不夺主、也不重复升级/广播：
                // 等主机规划结束照旧恢复，客户端那个规划器看到主机恢复后自己会 Stop。
                bool localOwned = _plannerPause && !_remotePlannerPause;
                bool remoteChange = remotePlanner && !_remotePlannerPause && !localOwned;
                if (plannerWanted && (!_autoPaused || !_plannerPause || remoteChange))
                {
                    bool wasAuto = _autoPaused;
                    _autoPaused = true;
                    _plannerPause = true;
                    _loadPause = false;
                    if (remoteChange)
                    {
                        _remotePlannerPause = true;
                        _remotePlannerPeer = remotePeer;
                    }
                    // 广播一次：客户端包里的 Auto 字段要跟着变（PauseEndsAtMs 变 0，客户端不该再倒计时）。
                    BroadcastState();
                    RimLog.Message(Bootstrap.Prefix + " time sync pause upgraded to auto+planner (wasAuto=" + wasAuto +
                                   " previous=" + SpeedText(_prePauseSpeed) +
                                   " remotePlanner=" + _remotePlannerPause +
                                   " routePlanner=" + plannerState + ")");
                }
                return;
            }
            long now = NowMs;
            if (!auto && now < _cooldownUntilMs)
            {
                HostMsg("\u64cd\u4f5c\u592a\u9891\u7e41\uff1a\u4e0a\u6b21\u6682\u505c\u7ed3\u675f\u540e 1 \u5206\u949f\u5185\u4e0d\u80fd\u4e3b\u52a8\u6682\u505c\u3002");
                return;
            }
            _prePauseSpeed = _speed == TimeSpeed.Paused ? TimeSpeed.Normal : _speed;
            _paused = true;
            _autoPaused = auto;
            // 记下"这次暂停是谁要的"：规划器要的（本地或客户端的）由规划结束时恢复；
            // 其余自动暂停（字母/敌对/存档）由玩家解；手动暂停谁都可以解。
            // 本地判定点就在这里（WorldRoutePlanner.Start 里 active=true 在 Pause() 之前，wrp.cs:127/132）。
            int planner = RoutePlannerState();
            _plannerPause = auto && (remotePlanner || planner == 1);
            _remotePlannerPause = auto && remotePlanner;
            _remotePlannerPeer = _remotePlannerPause ? remotePeer : null;
            // 开局第一 tick 内写进来的"手动"暂停 = 新档/读档的 Prefs.PauseOnLoad（Game.cs:541-548 / 638-645
            // 都是 DoSingleTick() 之后立刻 CurTimeSpeed=Paused → TicksGame==1）。没人按过它，记成开局暂停：
            // 只有这种 "auto=false" 的暂停允许 quickplay 解（C），且不受 2 分钟上限约束、不写冷却。
            _loadPause = !auto && LocalGameTicks() <= 1;
            _pauseStartedMs = now;
            ForceSetLocal(TimeSpeed.Paused);
            BroadcastState();
            RimLog.Message(Bootstrap.Prefix + " time sync pause auto=" + auto + " previous=" + SpeedText(_prePauseSpeed) +
                           " planner=" + _plannerPause +
                           (_remotePlannerPause ? " remotePlanner=true" : "") +
                           (_loadPause ? " loadPause=true" : ""));
        }

        /// <summary>
        /// 主机解开当前暂停。
        /// <paramref name="playerInitiated"/>：是不是玩家主动要解（按空格/Resume 键、点速度按钮）。
        /// 只有玩家主动解、而且解掉的是"玩家按的暂停"（不是自动暂停、不是开局暂停）时才写 60 秒冷却（D）：
        /// 被 quickplay / 规划器结束 / 存档结束 / 远端规划器结束这些自动路径解开的暂停不写冷却 ——
        /// 以前 quickplay 顶掉手动暂停还顺手写冷却，玩家随后按暂停就被"操作太频繁"拒（日志 17:19:50.237）。
        /// </summary>
        private static void HostResume(TimeSpeed value, bool playerInitiated)
        {
            if (!_paused)
            {
                HostApply(value == TimeSpeed.Paused ? TimeSpeed.Normal : value);
                return;
            }
            bool wasAuto = _autoPaused;
            bool wasLoad = _loadPause;
            _paused = false;
            _autoPaused = false;
            _plannerPause = false;
            _remotePlannerPause = false;
            _remotePlannerPeer = null;
            _loadPause = false;
            if (playerInitiated && !wasAuto && !wasLoad)
            {
                _cooldownUntilMs = NowMs + CooldownMs;
            }
            _speed = value == TimeSpeed.Paused ? _prePauseSpeed : value;
            ForceSetLocal(_speed);
            BroadcastState();
            RimLog.Message(Bootstrap.Prefix + " time sync resume speed=" + SpeedText(_speed) + " autoPause=" + wasAuto +
                           " loadPause=" + wasLoad + " playerInitiated=" + playerInitiated);
        }

        /// <summary>
        /// 提速投票的分母：真正握手完成、而且当前在线的玩家数（含主机自己）。
        ///
        /// 为什么不能用 NetManager.PeerCount：那是传输层连接数（NetManager.cs:100 的注释自己写着
        /// "Transport-level connected peers (no handshake applied yet)"）。握手被拒的、以及建了
        /// 连接却卡住不回包的 peer 都算在里面，分母凭空多一票，2/3 永远差一票 —— 投票每次超时
        /// 失败，玩家看到的是"点了提速没反应，还一直被否"。
        ///
        /// 只用现成的两张表，不新造第二套在线判定：
        ///   ① PlayerFactionSync.TryGetPeerForFaction —— 只对"握手成功时由 CreateFor 登记、且当前
        ///      ConnectionState==Connected"的 peer 返回 true（PlayerFactionSync.cs:242-279）。
        ///      握手没过的连接根本没有登记，断线时 OnDisconnected 会把它删掉，所以这一条挡"没握手"。
        ///   ② FactionState.IsOnlineLocal —— ConnectionWatch 判一个 peer 静默超过 10 秒（socket 还连着、
        ///      包不来了）时会 SetOnline(false)（ConnectionWatch.cs:203），他下次发包又会被
        ///      NotePacket 标回在线（ConnectionWatch.cs:97），所以这一条挡"握手了但卡住"。
        ///
        /// 两张表都命中才算一个在线玩家。刻意不取并集：分母算小的方向是投票更容易通过，
        /// 算大只会重演"永远差一票"，算小最坏是多通过一次提速（15 秒后能被任何人叫停/减速）。
        ///
        /// 已知不准的地方：PlayerFactionSync 建派系失败会走 FallbackToHostFaction，把两个客户端
        /// 挂到主机同一个派系上，这里按派系计数就会少算一个人（分母偏小）。那条路只在派系生成
        /// 抛异常时才走，而且代价只是门槛偏低，不再堵死投票。
        /// </summary>
        private static int OnlinePlayerCount()
        {
            try
            {
                if (!Session.IsServer)
                {
                    return 1;
                }
                int clients = 0;
                List<Faction> all = Find.FactionManager != null ? Find.FactionManager.AllFactionsListForReading : null;
                if (all != null)
                {
                    for (int i = 0; i < all.Count; i++)
                    {
                        Faction f = all[i];
                        if (f == null)
                        {
                            continue;
                        }
                        NetPeer peer;
                        if (!PlayerFactionSync.TryGetPeerForFaction(f.loadID, out peer))
                        {
                            continue;
                        }
                        if (!FactionState.IsOnlineLocal(f.loadID))
                        {
                            continue;
                        }
                        clients++;
                    }
                }
                return clients + 1;
            }
            catch (Exception e)
            {
                // 出错时回退到旧口径，**不要**回退到 1：算成 1 会让 2/3 的门槛变成 1 票，
                // 任何人碰一下提速就直接通过。宁可这次投票按旧口径难通过。
                RimLog.Error(Bootstrap.Prefix + " time vote: online count failed, falling back to transport peers: " + e.Message);
                return (Session.Net != null ? Session.Net.PeerCount : 0) + 1;
            }
        }

        private static void StartVote(TimeSpeed target, string initiator, bool initiatorIsHost, NetPeer initiatorPeer = null)
        {
            long now = NowMs;
            if (_voteId != 0)
            {
                HostMsg("\u63d0\u901f\u6295\u7968\u5df2\u5728\u8fdb\u884c\u4e2d\uff0c\u7b49\u5f85\u7ed3\u679c\u3002");
                return;
            }
            if (now < _voteBlockUntilMs && _voteBlockTarget == (int)target)
            {
                HostMsg("\u521a\u521a\u88ab\u5426\u51b3\uff0c30 \u79d2\u5185\u4e0d\u80fd\u5bf9\u540c\u4e00\u901f\u5ea6\u91cd\u65b0\u53d1\u8d77\u6295\u7968\u3002");
                return;
            }
            _voteId = ++_voteSeq;
            _voteTarget = (int)target;
            _voteDeadlineMs = now + VoteMs;
            // 分母是"真在线的玩家数"，不是传输层连接数：卡住的连接不该占一票。
            _voteTotal = OnlinePlayerCount();
            _voteYes = 1;
            _voteInitiator = initiator;
            _voteHostAnswered = initiatorIsHost;
            _voted.Clear();
            if (initiatorPeer != null)
            {
                _voted.Add(initiatorPeer);
            }
            BroadcastVote(0);
            RimLog.Message(Bootstrap.Prefix + " time vote " + _voteId + " start target=" + SpeedText(target) +
                           " by=" + initiator + " total=" + _voteTotal + " quorum=" + Quorum() +
                           " transportPeers=" + (Session.Net != null ? Session.Net.PeerCount : 0));
            HostMsg("\u63d0\u901f\u6295\u7968\uff1a" + SpeedText(target) + "\uff0c20 \u79d2\u5185\u6295\u7968\u3002");
            if (_voteYes >= Quorum())
            {
                PassVote();
            }
        }

        private static int Quorum()
        {
            return (_voteTotal * 2 + 2) / 3;
        }

        internal static void HandleVoteAck(NetPeer peer, TimeVoteAck ack)
        {
            if (!Session.IsServer || ack == null || _voteId == 0 || ack.VoteId != _voteId)
            {
                return;
            }
            if (peer == null || !_voted.Add(peer))
            {
                return;
            }
            if (ack.Yes)
            {
                _voteYes++;
            }
            RimLog.Message(Bootstrap.Prefix + " time vote " + _voteId + " ack yes=" + ack.Yes +
                           " now=" + _voteYes + "/" + _voteTotal);
            BroadcastVote(0);
            if (_voteYes >= Quorum())
            {
                PassVote();
            }
            else if (_voted.Count + 1 >= _voteTotal)
            {
                FailVote();
            }
        }

        private static void PassVote()
        {
            int target = _voteTarget;
            RimLog.Message(Bootstrap.Prefix + " time vote " + _voteId + " passed yes=" + _voteYes + "/" + _voteTotal);
            BroadcastVote(1);
            ResetVote();
            HostApply((TimeSpeed)target);
        }

        private static void FailVote()
        {
            BroadcastVote(2);
            _voteBlockUntilMs = NowMs + VoteBlockMs;
            _voteBlockTarget = _voteTarget;
            ResetVote();
        }

        private static void ResetVote()
        {
            _voteId = 0;
            _voteTarget = 0;
            _voteDeadlineMs = 0;
            _voteTotal = 0;
            _voteYes = 0;
            _voteInitiator = "host";
            _voteHostAnswered = false;
            _voted.Clear();
        }

        private static void BroadcastVote(int state)
        {
            NetManager net = Session.Net;
            if (net == null)
            {
                return;
            }
            net.Broadcast(NetCodec.Pack(NetCodec.IdTimeVote, new TimeVote
            {
                VoteId = _voteId,
                TargetSpeed = _voteTarget,
                DeadlineMs = _voteDeadlineMs,
                Initiator = _voteInitiator,
                Total = _voteTotal,
                Yes = _voteYes,
                State = state,
            }));
        }

        /// <summary>
        /// 客户端：自己发起的路线规划暂停（<see cref="OnAutoPauseRequested"/> 记的 _clientPlannerPause）
        /// 在规划结束时还给主机（E）。每帧由 Poll 调一次，不经 ClientPoll 的 1 秒节流（规划结束要立刻放）。
        /// 只做两件事：主机已经恢复（或别人先解了）就清标记；规划确实结束（RoutePlannerState()==0）
        /// 就发一次 KindResume(auto=true)。读不出规划器状态（-1）时什么都不做，等下一帧。
        /// </summary>
        private static void ClientPlannerWatch()
        {
            if (!Session.IsClient || !_clientPlannerPause)
            {
                return;
            }
            if (_linkLost)
            {
                // 链路断了发不出去；标记留着没意义（链路回来以主机状态为准）。
                _clientPlannerPause = false;
                return;
            }
            if (!_paused)
            {
                // 主机已经回到运行状态（或者别人先把暂停解了）：这次暂停不再归我放，别再补发 resume。
                _clientPlannerPause = false;
                return;
            }
            int planner = RoutePlannerState();
            if (planner != 0)
            {
                return;
            }
            _clientPlannerPause = false;
            SendControl(KindResume, 0, true);
            RimLog.Message(Bootstrap.Prefix + " time sync: client route planner ended, asked host to resume" +
                           " " + StateText());
        }

        /// <summary>Client: pull the local game speed back to the host state if it was changed locally.</summary>
        private static void ClientPoll()
        {
            long now = NowMs;
            if (now - _lastClientCheckMs < 1000)
            {
                return;
            }
            _lastClientCheckMs = now;
            TickManager tm = Tm;
            if (tm == null)
            {
                return;
            }
            if (_linkLost)
            {
                if (tm.CurTimeSpeed != TimeSpeed.Paused)
                {
                    ForceSetLocal(TimeSpeed.Paused);
                }
                return;
            }
            TimeSpeed expected = _paused ? TimeSpeed.Paused : _speed;
            if (tm.CurTimeSpeed != expected)
            {
                RimLog.Message(Bootstrap.Prefix + " time sync corrected local=" + SpeedText(tm.CurTimeSpeed)
                               + " expected=" + SpeedText(expected));
                ForceSetLocal(expected);
            }
            if (now - _lastClientDiagMs >= 5000)
            {
                _lastClientDiagMs = now;
                // Paused is NOT speed: vanilla returns ForcePaused whenever speed != Paused, and
                // ForcePaused has six sources. The old line printed the private forcePause FIELD,
                // which is a different thing and was always false — useless for diagnosis.
                RimLog.Message(Bootstrap.Prefix + " client state speed=" + SpeedText(tm.CurTimeSpeed) +
                               " paused=" + tm.Paused +
                               " forcePaused=" + tm.ForcePaused +
                               " windowForcePause=" + SafeWindowForcePause() +
                               " tilePicker=" + SafeTilePicker() +
                               " longEventForce=" + LongEventHandler.ForcePause +
                               " longEventAny=" + LongEventHandler.AnyEventNowOrWaiting +
                               " gravship=" + SafeGravship() +
                               " mapGenDebug=" + MapGenerator.debugMode +
                               " expected=" + SpeedText(expected) +
                               " hostPaused=" + _paused +
                               " windows=[" + WindowList() + "]");
            }
        }

        // ---- clock skew probe（方案 §1 P1：只读观测，绝不改时间）----

        /// <summary>本端 <c>TickManager.TicksGame</c>；没有游戏（主菜单/读档中）返回 -1。不写任何状态。</summary>
        internal static int LocalGameTicks()
        {
            TickManager tm = Tm;
            if (tm == null)
            {
                return -1;
            }
            try
            {
                return tm.TicksGame;
            }
            catch (Exception)
            {
                return -1;
            }
        }

        /// <summary>
        /// "主机现在是多少 tick"的唯一入口（TicksGame 轴）。
        /// 主机端 = 本端（-1 表示没有游戏）；客户端 = 最近一次 beat + 单程延迟补偿 + 外推，还没收到 beat 时 -1。
        /// **只读**：这个值不参与任何时间推进，谁都不要拿它去改 TickManager。
        /// </summary>
        internal static int HostGameTicks()
        {
            if (Session.IsServer)
            {
                return LocalGameTicks();
            }
            return _hostGameTicksLatest;
        }

        /// <summary>客户端滤波后的时钟偏差（本端 - 主机，tick）。主机端不给自己算，恒 0；还没量到也是 0。</summary>
        internal static int SkewTicks
        {
            get { return (int)_skewTicks; }
        }

        /// <summary>是否已经有一个可信的主机 tick 参考（主机端恒 true）。</summary>
        internal static bool HaveHostClock
        {
            get { return Session.IsServer || (_probeHaveBeat && _skewHaveValue); }
        }

        /// <summary>
        /// 一行日志的偏差探针。**只读**：不写 TickManager，不动 TicksGame，不动 WorldClockSync 的任何基线。
        ///
        /// 取哪两个数相减：
        ///   本端 = <c>Find.TickManager.TicksAbs</c>（同一台机器上 = TicksGame + gameStartAbsTick，是个常量，
        ///          在差值里被减掉，所以 Abs 轴和 Game 轴的偏差是同一个数；日志里按 Game 轴打印）；
        ///   主机 = 最近一次 beat 的 <c>HostTicksAbs</c>（主机**发包那一刻**的值）
        ///          + (发现这个 beat 之后经过的本地单调毫秒 + RTT/2) × 实测速率。
        ///
        /// 为什么不会把网络延迟算进去：包里带的是主机发包时刻的 tick，包在路上这段主机也在走。
        /// 用本地单调钟量出的单程延迟（RTT/2，钳在 0..250ms）把这段补回去，剩下的就只有相位差。
        /// 速率取**实测**值（相邻 beat 的 tick 差 ÷ 单调毫秒差），不取设定倍速 —— 机器跑不满时
        /// 设定值会高估，补偿量跟着错。RTT 抖动、判帧一帧的取样误差都靠 1/4 的 EMA 压掉，
        /// 于是 60 秒内的抖动落在 1 tick 量级，而真实偏差不会。
        ///
        /// 为什么是 client-only：主机上相减的两个数是同一个钟，算出来恒 0，没有信息。
        /// 主机侧要回答"我现在多少 tick"用 <see cref="HostGameTicks"/>。
        /// </summary>
        private static void ProbeClock()
        {
            if (!Session.IsClient)
            {
                return;
            }
            if (_linkLost)
            {
                // 断链时主机 tick 参考已经作废（OnLinkLost 会把本端暂停），这时候算出来的偏差没有意义。
                return;
            }
            TickManager tm = Tm;
            if (tm == null || !WorldClockSync.HasHostBeat)
            {
                return;
            }
            long nowMs = Environment.TickCount64;
            long hostBeat = WorldClockSync.HostTicks;
            bool newBeat = !_probeHaveBeat || hostBeat != _probeBeatTicks;
            if (newBeat)
            {
                long gapMs = _probeHaveBeat ? nowMs - _probeBeatAtMs : 0L;
                long dHost = hostBeat - _probeBeatTicks;
                // 实测速率：相邻两个 beat 的主机 tick 差 ÷ 本地单调毫秒差。暂停段不算（主机 tick 不涨）。
                if (_probeHaveBeat && !WorldClockSync.HostPaused && gapMs >= 200L && gapMs <= 5000L && dHost > 0L)
                {
                    double inst = (double)dHost / (double)gapMs;
                    if (inst > 0.01 && inst < 1.6)
                    {
                        _probeRate = _probeRate * 0.6 + inst * 0.4;
                    }
                }
                if (_probeHaveBeat && gapMs > BeatStallMs)
                {
                    // beat 断流后到的第一个包：旧参考已经过期，这一包要重锚，日志标 src=resync。
                    _skewResyncPending = true;
                    RimLog.Message(Bootstrap.Prefix + " clock skew: beat gap " + gapMs + "ms, re-anchoring");
                }
                _probeBeatTicks = hostBeat;
                _probeBeatAtMs = nowMs;
                _probeHaveBeat = true;
                _skewResyncTries = 0;
            }
            if (WorldClockSync.HostPaused)
            {
                // 主机暂停：两端 tick 都不涨，偏差是常数。这里既不采样也不改 _skewTicks，
                // 只把锚点跟着走 —— 否则恢复瞬间会按"距离上次 beat 很久"外推出一大段假偏差。
                _probeBeatAtMs = nowMs;
                return;
            }
            if (!newBeat && _skewHaveValue && _skewResyncTries < MaxResyncTries &&
                nowMs - _probeBeatAtMs > BeatStallMs && nowMs - _skewResyncAskedMs >= ResyncAskMs)
            {
                // 参考丢了就自己去要：主机收到 IdClockResync 会立刻重播一个 WorldClock。
                _skewResyncAskedMs = nowMs;
                _skewResyncTries++;
                _skewResyncPending = true;
                AskHostClockResync("beat stall " + (nowMs - _probeBeatAtMs) + "ms try=" + _skewResyncTries);
            }

            int localAbs = tm.TicksAbs;
            int localGame = tm.TicksGame;
            double rttMs = Session.LastRttMs;
            if (rttMs < 0.0)
            {
                rttMs = 0.0;
            }
            else if (rttMs > 500.0)
            {
                rttMs = 500.0;
            }
            long sinceBeatMs = nowMs - _probeBeatAtMs;
            if (sinceBeatMs < 0L)
            {
                sinceBeatMs = 0L;
            }
            long hostAbs = _probeBeatTicks + (long)((sinceBeatMs + rttMs / 2.0) * _probeRate);
            _skewRaw = localAbs - hostAbs;

            bool resync = _skewResyncPending;
            long jump = _skewRaw - _skewTicks;
            bool firstAnchor = !_skewHaveValue;
            bool bigJump = !firstAnchor && !resync && (jump > SkewJumpTicks || jump < -SkewJumpTicks);
            bool reanchor = firstAnchor || resync || bigJump;
            if (reanchor)
            {
                if (bigJump)
                {
                    // 换局/读档/对端重启：基准换了，不是漂移。重锚并如实打一行（绕开 2 秒限频）。
                    RimLog.Message(Bootstrap.Prefix + " clock skew: re-anchor after jump " + jump +
                                   " ticks (was " + _skewTicks + ", raw " + _skewRaw + ")");
                }
                _skewTicks = _skewRaw;
                _skewHaveValue = true;
                _skewResyncPending = false;
            }
            else
            {
                // 一阶滤波：RTT 抖动、取样落在帧边界上的 ±1 tick 都在这里被压掉。
                _skewTicks = (_skewTicks * 3L + _skewRaw) / 4L;
            }

            // gameStartAbsTick：两端装的是同一个存档，这个常量相同；相减只在日志换算时用。
            int gameOffset = localAbs - localGame;
            _hostGameTicksLatest = (int)(hostAbs - gameOffset);

            if (reanchor || nowMs - _skewLogAtMs >= SkewLogMs)
            {
                _skewLogAtMs = nowMs;
                long stateAgeMs = _stateHostTicksAtMs > 0L ? nowMs - _stateHostTicksAtMs : -1L;
                RimLog.Message(Bootstrap.Prefix + " clock skew=" + _skewTicks + " ticks (local=" + localGame +
                               " host=" + _hostGameTicksLatest + ")" +
                               " raw=" + _skewRaw +
                               " rtt=" + (int)rttMs + "ms" +
                               " ticksPerSec=" + (int)Math.Round(_probeRate * 1000.0) +
                               " state=" + _stateHostTicks + "@" + stateAgeMs + "ms" +
                               " src=" + (resync ? "resync" : "beat"));
            }
        }

        /// <summary>向主机要一次时钟重播（id 20）。只是请求一个 beat，不改任何时间。</summary>
        private static void AskHostClockResync(string why)
        {
            try
            {
                if (Session.HostPeer == null)
                {
                    return;
                }
                int mine = HostGameTicks();
                Session.SendToHost(NetCodec.IdClockResync, new ClockResync { HostTicks = mine });
                RimLog.Message(Bootstrap.Prefix + " clock skew: asked host for a resync (" + why + ") myHostTick=" + mine);
            }
            catch (Exception e)
            {
                RimLog.Warning(Bootstrap.Prefix + " clock skew: resync ask failed: " + e.Message);
            }
        }

        // ---- client side ----

        private static string SafeWindowForcePause()
        {
            try
            {
                return (Find.WindowStack != null && Find.WindowStack.WindowsForcePause).ToString();
            }
            catch
            {
                return "?";
            }
        }

        private static string SafeTilePicker()
        {
            try
            {
                return (Find.TilePicker != null && Find.TilePicker.Active).ToString();
            }
            catch
            {
                return "?";
            }
        }

        private static string SafeGravship()
        {
            try
            {
                var g = Find.GravshipController;
                if (g == null)
                {
                    return "none";
                }
                return "cutscene=" + WorldComponent_GravshipController.CutsceneInProgress +
                       "/landing=" + g.LandingAreaConfirmationInProgress;
            }
            catch
            {
                return "?";
            }
        }

        /// <summary>The open window list, with a "!" on each window that forces a pause.</summary>
        private static string WindowList()
        {
            try
            {
                if (Find.WindowStack == null || Find.WindowStack.Windows == null)
                {
                    return "";
                }
                string text = "";
                System.Collections.Generic.IList<Window> windows = Find.WindowStack.Windows;
                for (int i = 0; i < windows.Count; i++)
                {
                    Window w = windows[i];
                    if (w == null)
                    {
                        continue;
                    }
                    if (text.Length > 0)
                    {
                        text += ",";
                    }
                    text += w.GetType().Name;
                    if (w.forcePause)
                    {
                        text += "!";
                    }
                }
                return text;
            }
            catch
            {
                return "?";
            }
        }

        internal static void HandleState(TimeState state)
        {
            if (state == null || !Session.IsClient || Tm == null)
            {
                return;
            }
            if (state.HostTicks >= 0)
            {
                // 主机每秒一次的 TimeState 里带的 TicksGame：只记下来当旁证，不参与任何时间推进。
                _stateHostTicks = state.HostTicks;
                _stateHostTicksAtMs = Environment.TickCount64;
            }
            TimeSpeed target = state.Paused ? TimeSpeed.Paused : (TimeSpeed)state.Speed;
            if (Tm.CurTimeSpeed != target)
            {
                ForceSetLocal(target);
            }
            _paused = state.Paused;
            _autoPaused = state.Auto;
            _cooldownUntilMs = state.CooldownUntilMs;
            if (!state.Paused && state.Speed > 0)
            {
                _speed = (TimeSpeed)state.Speed;
            }
        }

        internal static void HandleVote(TimeVote vote)
        {
            if (vote == null || !Session.IsClient)
            {
                return;
            }
            if (vote.State == 0)
            {
                _pendingVoteId = vote.VoteId;
                _pendingVoteTarget = vote.TargetSpeed;
                _pendingVoteDeadlineMs = vote.DeadlineMs;
                _pendingVoteInitiator = vote.Initiator;
                _pendingVoteYes = vote.Yes;
                _pendingVoteTotal = vote.Total;
                _pendingVoteAnswered = !string.IsNullOrEmpty(vote.Initiator) && vote.Initiator == Session.PlayerName;
                RimLog.Message(Bootstrap.Prefix + " time vote " + vote.VoteId + " open target=" +
                               SpeedText((TimeSpeed)vote.TargetSpeed) + " by=" + vote.Initiator);
                return;
            }
            if (_pendingVoteId == vote.VoteId)
            {
                _pendingVoteId = 0;
                _pendingVoteAnswered = false;
            }
            bool passed = vote.State == 1;
            RimLog.Message(Bootstrap.Prefix + " time vote " + vote.VoteId + " closed state=" + vote.State +
                           " yes=" + vote.Yes + "/" + vote.Total);
            ClientMsg(passed
                ? "\u63d0\u901f\u6295\u7968\u901a\u8fc7\uff0c\u73b0\u5728\u662f " + SpeedText((TimeSpeed)vote.TargetSpeed)
                : "\u63d0\u901f\u6295\u7968\u672a\u901a\u8fc7\u3002");
        }

        private static void VoteAnswer(bool yes)
        {
            if (_pendingVoteId == 0 || _pendingVoteAnswered)
            {
                return;
            }
            _pendingVoteAnswered = true;
            Session.SendToHost(NetCodec.IdTimeVoteAck, new TimeVoteAck
            {
                VoteId = _pendingVoteId,
                Yes = yes,
            });
            RimLog.Message(Bootstrap.Prefix + " time vote " + _pendingVoteId + " answered yes=" + yes);
        }

        internal static void CloseVoteWindow()
        {
            if (_voteWindow == null)
            {
                return;
            }
            _voteWindow.Close(true);
            _voteWindow = null;
        }

        private static void HostVoteAnswer(bool yes)
        {
            if (_voteId == 0 || _voteHostAnswered)
            {
                return;
            }
            _voteHostAnswered = true;
            if (yes)
            {
                _voteYes++;
            }
            RimLog.Message(Bootstrap.Prefix + " time vote " + _voteId + " host answered yes=" + yes +
                           " now=" + _voteYes + "/" + _voteTotal);
            BroadcastVote(0);
            if (_voteYes >= Quorum())
            {
                PassVote();
            }
            else if (_voted.Count + 1 >= _voteTotal)
            {
                FailVote();
            }
        }
        private static void UpdateVoteWindow()
        {
            bool active = Session.IsServer ? _voteId != 0 : _pendingVoteId != 0;
            if (!active)
            {
                CloseVoteWindow();
                return;
            }
            // 用户 2026-12-04：投过票（含发起人自动投的那一票）之后可以点「忽略」把窗口关掉，
            // 只是关这一次 —— 换一次提速投票（id 变了）就照常弹。
            if (CurrentVoteId() == _ignoredVoteId)
            {
                CloseVoteWindow();
                return;
            }
            if (_voteWindow != null || !Ready)
            {
                return;
            }
            WindowStack stack = Find.WindowStack;
            if (stack == null)
            {
                return;
            }
            _voteWindow = new TimeVoteWindow();
            stack.Add(_voteWindow);
            RimLog.Message(Bootstrap.Prefix + " time vote window opened server=" + Session.IsServer);
        }

        /// <summary>当前正在进行的投票 id（主机用 _voteId，客户端用 _pendingVoteId）。0 = 没有投票。</summary>
        private static int CurrentVoteId()
        {
            return Session.IsServer ? _voteId : _pendingVoteId;
        }

        /// <summary>玩家点了「忽略」：这一次投票不再弹窗，投票本身照常计票（不影响别人）。</summary>
        internal static void IgnoreThisVote()
        {
            _ignoredVoteId = CurrentVoteId();
            CloseVoteWindow();
            RimLog.Message(Bootstrap.Prefix + " time vote " + _ignoredVoteId + " window ignored by player");
        }

        internal static bool VoteUiState(out bool hostSide, out string title, out string info, out bool showButtons,
                                         out bool showIgnore)
        {
            hostSide = Session.IsServer;
            title = "";
            info = "";
            showButtons = false;
            showIgnore = false;
            if (hostSide)
            {
                if (_voteId == 0)
                {
                    return false;
                }
                long remain = (_voteDeadlineMs - NowMs + 999) / 1000;
                title = "\u63d0\u901f\u6295\u7968\uff1a" + SpeedText((TimeSpeed)_voteTarget) +
                        "  \u5269\u4f59 " + Math.Max(0, remain) + " \u79d2";
                info = _voteInitiator + " \u53d1\u8d77\uff0c\u5df2\u540c\u610f " + _voteYes + "/" + _voteTotal +
                       (_voteHostAnswered ? "\uff08\u4f60\u5df2\u6295\u7968\uff09" : "");
                showButtons = !_voteHostAnswered;
                showIgnore = _voteHostAnswered;   // 投过了才给「忽略」
                return true;
            }
            if (_pendingVoteId == 0)
            {
                return false;
            }
            long remain2 = (_pendingVoteDeadlineMs - NowMs + 999) / 1000;
            title = "\u63d0\u901f\u6295\u7968\uff1a" + SpeedText((TimeSpeed)_pendingVoteTarget) +
                    "  \u5269\u4f59 " + Math.Max(0, remain2) + " \u79d2";
            info = _pendingVoteInitiator + " \u53d1\u8d77\uff0c\u5df2\u540c\u610f " + _pendingVoteYes + "/" + _pendingVoteTotal +
                   (_pendingVoteAnswered ? "\uff08\u4f60\u5df2\u6295\u7968\uff09" : "");
            showButtons = !_pendingVoteAnswered;
            showIgnore = _pendingVoteAnswered;   // 投过了才给「忽略」
            return true;
        }

        internal static void VoteUiAnswer(bool yes)
        {
            if (Session.IsServer)
            {
                HostVoteAnswer(yes);
            }
            else
            {
                VoteAnswer(yes);
            }
        }

        internal class TimeVoteWindow : Window
        {
            public TimeVoteWindow()
            {
                doCloseX = false;
                closeOnAccept = false;
                closeOnCancel = false;
                closeOnClickedOutside = false;
                forcePause = false;
                preventCameraMotion = false;
                absorbInputAroundWindow = false;
            }

            public override Vector2 InitialSize
            {
                get { return new Vector2(460f, 190f); }
            }

            public override void DoWindowContents(Rect inRect)
            {
                bool hostSide;
                string title;
                string info;
                bool showButtons;
                bool showIgnore;
                if (!TimeSync.VoteUiState(out hostSide, out title, out info, out showButtons, out showIgnore))
                {
                    TimeSync.CloseVoteWindow();
                    return;
                }
                Text.Font = GameFont.Medium;
                Widgets.Label(new Rect(0f, 0f, inRect.width, 34f), title);
                Text.Font = GameFont.Small;
                Widgets.Label(new Rect(0f, 42f, inRect.width, 28f), info);
                if (showIgnore)
                {
                    // 已经投过票（含发起人自动投的那一票）：这时候弹窗只是挡住视野，
                    // 给一个「忽略」只关这一次；投票本身照常算，不影响别人。
                    if (Widgets.ButtonText(new Rect(0f, inRect.height - 42f, 130f, 34f), "\u5ffd\u7565"))
                    {
                        TimeSync.IgnoreThisVote();
                    }
                    return;
                }
                if (!showButtons)
                {
                    return;
                }
                if (Widgets.ButtonText(new Rect(0f, inRect.height - 42f, 130f, 34f), "\u540c\u610f"))
                {
                    TimeSync.VoteUiAnswer(true);
                }
                if (Widgets.ButtonText(new Rect(150f, inRect.height - 42f, 130f, 34f), "\u62d2\u7edd"))
                {
                    TimeSync.VoteUiAnswer(false);
                }
            }
        }
        internal static string SpeedText(TimeSpeed speed)
        {
            switch (speed)
            {
                case TimeSpeed.Paused:
                    return "paused";
                case TimeSpeed.Fast:
                    return "2x";
                case TimeSpeed.Superfast:
                    return "3x";
                case TimeSpeed.Ultrafast:
                    return "4x";
                default:
                    return "1x";
            }
        }

        private static void HostMsg(string text)
        {
            RimLog.Message(Bootstrap.Prefix + " time sync: " + text);
            try
            {
                Messages.Message(text, MessageTypeDefOf.NeutralEvent, false);
            }
            catch (Exception)
            {
            }
        }

        private static void ClientMsg(string text)
        {
            try
            {
                Messages.Message(text, MessageTypeDefOf.NeutralEvent, false);
            }
            catch (Exception)
            {
            }
        }
    }

    [HarmonyPatch(typeof(TickManager), "set_CurTimeSpeed")]
    internal static class Patch_TimeSyncSpeed
    {
        private static bool Prefix(TimeSpeed value)
        {
            if (!TimeSync.Ready || TimeSync.Applying)
            {
                // G：连"放过去"的那一类也记一行 —— 否则分不清一次速度变化到底是我们的 ForceSetLocal、
                // 还是没进来时的原版直接写入（取证：3x 意图有没有到过主机，以前完全查不到）。
                RimLog.Message(Bootstrap.Prefix + " speed patch: set_CurTimeSpeed " + TimeSync.SpeedText(value) +
                               " pass-through (ready=" + TimeSync.Ready + " applying=" + TimeSync.Applying +
                               " state=" + TimeSync.StateText() + ")");
                return true;
            }
            // G：速度意图来源 + 当前 state，一行（谁写的 curTimeSpeed：原版 UI / 原版自动流程 / 客户端回包）。
            RimLog.Message(Bootstrap.Prefix + " speed patch: set_CurTimeSpeed " + TimeSync.SpeedText(value) +
                           " intercepted side=" + (Session.IsServer ? "host" : "client") +
                           " state=" + TimeSync.StateText());
            TimeSync.OnSpeedIntent(value);
            return false;
        }
    }

    [HarmonyPatch(typeof(TickManager), "TogglePaused")]
    internal static class Patch_TimeSyncToggle
    {
        private static bool Prefix()
        {
            if (!TimeSync.Ready)
            {
                return true;
            }
            TimeSync.OnTogglePause();
            return false;
        }
    }

    [HarmonyPatch(typeof(TickManager), "Pause")]
    internal static class Patch_TimeSyncPause
    {
        private static bool Prefix()
        {
            if (!TimeSync.Ready)
            {
                return true;
            }
            TimeSync.OnAutoPauseRequested();
            return false;
        }
    }

}

