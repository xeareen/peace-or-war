using System;
using LiteNetLib;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// World time follows the host game clock, not wall-clock minutes.
    /// The host broadcasts its TicksAbs once per second; the client compares how many
    /// ticks each side advanced between two beats. Same speed and pause state means the
    /// difference stays at zero, at any multiplier. Wall-clock math (before 2026-11-22)
    /// multiplied latency by the game speed and showed 10-20 seconds of "drift" at 12x.
    /// </summary>
    internal static class WorldClockSync
    {
        /// <summary>Drift beyond this many milliseconds of game time triggers a resync.</summary>
        public const long DriftThresholdMs = 300;

        private const long TicksPerSecond = 60;

        private static long _accumMs;
        private static long _lastMs;
        private static long _lastBroadcastMs;
        private static int _speed = 1;
        private static bool _paused;

        // Host side broadcast state.
        private static long _lastLogMs;

        // Client view of the host clock, measured in ticks.
        private static long _hostTicks;
        private static long _hostTicksAtPrevBeat;
        private static long _localTicksAtPrevBeat;
        private static long _localTicksAtBeat;
        private static bool _havePrevBeat;
        private static long _driftTicks;
        private static int _hostSpeed = 1;
        private static bool _hostPaused;
        private static long _lastResyncRequestMs;
        private const long MaxBeatsTicks = 2400;

        /// <summary>
        /// 故意落后的毫秒数：客户端显示的不是"主机此刻在哪"，而是"主机 350ms 前在哪"。
        /// 这 350ms 是留给网络抖动和丢包的缓冲区——包晚到 300ms 也不会让位置跳，因为要查的那个
        /// 时间点早就收到了。按最坏情况（Radmin LAN 跨省中继）定，局域网下偏大但无害。
        /// </summary>
        private const long InterpBufferMs = 350;

        /// <summary>
        /// 只读视图：<see cref="InterpBufferMs"/> 换算成 tick。
        /// 不改上面那个常量的值，不进同步主逻辑，HostTicksNow 里照样扣它 —— 时钟显示就该落后
        /// 350ms。加这个属性的唯一原因是行军层要说明白"客户端读的主机时间慢了多少"：客户端
        /// CommonNow 恒等于主机本地时间减这 350ms，而主机 CommonNow 就是本地时间，两端查同一条
        /// 轨迹表时差出这一段，车队就会一前一后。CaravanSync 把这一段落进行军的补偿里。
        /// </summary>
        public static long InterpBufferTicks
        {
            get { return (long)(InterpBufferMs * _rateTicksPerMs); }
        }

        /// <summary>外推上限：beat 断流超过这个时长就停止推进（丢包护栏，不是延迟补偿）。</summary>
        private const long MaxExtrapolateMs = 1500;

        private static long _lastClientLogMs;

        // ---- 单调时钟 + 实测速率（2026-12-04 加）----
        // 原来 HostTicksNow 用 (LocalTicks - _localTicksAtBeat) 外推，等于拿"本机每秒实际跑了多少
        // tick"去推主机的时间。原版 TickManagerUpdate 每帧只给 45.45ms 跑 tick，跑不满 12x 的机器
        // 每秒只走一半，外推就只有一半快，然后靠每秒广播硬拽回来 —— 实测客户端 360 tick/s、
        // 主机 725 tick/s，每秒被拽 370~420 tick，画面上就是"走一段被提一下"。
        // 现在改成：本地单调毫秒 × 实测速率，与本机能跑多少 tick 无关。
        private static long _beatRecvMs;
        private static long _beatHostTicks;
        private static double _rateTicksPerMs = 0.06;
        private static double _rttSmoothMs = -1;

        private static long MonotonicMs()
        {
            // TickCount64 单调，不受系统时间调整影响；UtcNow 会被 NTP 跳变带偏。
            return Environment.TickCount64;
        }

        public static long WorldTimeMs
        {
            get { return _accumMs; }
        }

        public static void Reset()
        {
            _accumMs = 0;
            _lastMs = 0;
            _lastBroadcastMs = 0;
            _speed = 1;
            _paused = false;
            _hostTicks = 0;
            _hostTicksAtPrevBeat = 0;
            _localTicksAtPrevBeat = 0;
            _localTicksAtBeat = 0;
            _havePrevBeat = false;
            _driftTicks = 0;
            _hostSpeed = 1;
            _hostPaused = false;
            _lastResyncRequestMs = 0;
            _lastClientLogMs = 0;
            _lastLogMs = 0;
            _beatRecvMs = 0;
            _beatHostTicks = 0;
            _rateTicksPerMs = 0.06;
            _rttSmoothMs = -1;
        }

        /// <summary>Forget the previous beat and any accumulated drift. Used when the local game
        /// clock jumps for a legitimate reason (joining, loading a save) so the jump is not
        /// counted as drift.</summary>
        public static void Rebase(string why)
        {
            long prev = _driftTicks;
            _driftTicks = 0;
            _havePrevBeat = false;
            _hostTicksAtPrevBeat = 0;
            _localTicksAtPrevBeat = 0;
            _localTicksAtBeat = 0;
            _beatRecvMs = 0;
            _beatHostTicks = 0;
            _rttSmoothMs = -1;
            RimLog.Message(Bootstrap.Prefix + " clock rebase why=" + why + " droppedDriftTicks=" + prev);
        }
        public static void Poll()
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (Session.IsServer)
            {
                if (_lastMs == 0)
                {
                    _lastMs = now;
                    _lastBroadcastMs = now;
                    RimLog.Message(Bootstrap.Prefix + " clock poll start (server)");
                    return;
                }
                long dt = now - _lastMs;
                _lastMs = now;
                ReadHostSpeed();
                if (!_paused)
                {
                    _accumMs += dt * _speed;
                }
                if (now - _lastBroadcastMs >= 1000)
                {
                    _lastBroadcastMs = now;
                    Broadcast(now);
                }
            }
            else if (Session.IsClient && _havePrevBeat)
            {
                if (now - _lastClientLogMs >= 5000)
                {
                    _lastClientLogMs = now;
                    long driftMs = DriftMs;
                    RimLog.Message(Bootstrap.Prefix + " clock host=" + HostTicksNow + " local=" + LocalTicks()
                        + " drift=" + driftMs + "ms driftTicks=" + _driftTicks
                        + " paused=" + _hostPaused + " speed=" + _hostSpeed);
                    if (Math.Abs(driftMs) >= DriftThresholdMs && now - _lastResyncRequestMs >= 5000)
                    {
                        _lastResyncRequestMs = now;
                        RequestResyncFromHost();
                        // The resync reply only carries a fresh host tick. Without moving our own
                        // baseline the accumulated drift can never shrink, so re-anchor here.
                        long anchorDrift = _driftTicks;
                        _driftTicks = 0;
                        _havePrevBeat = false;
                        RimLog.Message(Bootstrap.Prefix + " clock resync anchor reset driftTicks=" + anchorDrift);
                    }
                }
            }
        }

        private static void ReadHostSpeed()
        {
            try
            {
                TickManager tm = Find.TickManager;
                if (tm == null)
                {
                    _paused = true;
                    _speed = 1;
                    return;
                }
                _paused = tm.Paused;
                switch (tm.CurTimeSpeed)
                {
                    case TimeSpeed.Fast:
                        _speed = 3;
                        break;
                    case TimeSpeed.Superfast:
                        _speed = 6;
                        break;
                    case TimeSpeed.Ultrafast:
                        _speed = 12;
                        break;
                    default:
                        _speed = 1;
                        break;
                }
            }
            catch (Exception)
            {
                _paused = true;
                _speed = 1;
            }
        }

        private static void Broadcast(long now)
        {
            var clock = new WorldClock
            {
                WorldTimeMs = _accumMs,
                Speed = _speed,
                Paused = _paused,
                SentAtMs = now,
                HostTicksAbs = SafeTicks(),
                // TicksGame 轴（和 HostTicksAbs 不是一回事）：客户端据此算 clock skew。
                HostTicks = TimeSync.HostGameTicks(),
            };
            NetManager net = Session.Net;
            if (net != null && net.PeerCount > 0)
            {
                net.Broadcast(NetCodec.Pack(NetCodec.IdWorldClock, clock));
            }
            if (now - _lastLogMs >= 10000)
            {
                _lastLogMs = now;
                RimLog.Message(Bootstrap.Prefix + " clock worldTimeMs=" + _accumMs + " speed=" + _speed + " paused=" + _paused);
            }
        }

        public static void OnClock(WorldClock clock)
        {
            if (clock == null)
            {
                return;
            }
            long localNow = LocalTicks();
            long nowMs = MonotonicMs();
            if (_havePrevBeat && localNow > 0 && _localTicksAtPrevBeat > 0)
            {
                long localDelta = localNow - _localTicksAtPrevBeat;
                long hostDelta = clock.HostTicksAbs - _hostTicksAtPrevBeat;
                bool jump = localDelta < 0 || hostDelta < 0 || localDelta > MaxBeatsTicks || hostDelta > MaxBeatsTicks
                            || Math.Abs(localDelta - hostDelta) > MaxBeatsTicks;
                if (jump)
                {
                    RimLog.Message(Bootstrap.Prefix + " clock rebase: jump localDelta=" + localDelta + " hostDelta=" + hostDelta);
                }
                else if (!clock.Paused && !_hostPaused)
                {
                    _driftTicks += localDelta - hostDelta;
                }
            }
            // 实测速率：相邻两次 beat 的主机 tick 差 ÷ 本地真实毫秒差。
            // 必须在覆盖 _hostTicksAtPrevBeat 之前算，否则差值恒为 0。
            // 跨过暂停的那一段不算（主机 tick 不涨，会把速率拖向 0）。
            // 用实测而不是 clock.Speed 枚举：枚举是"设定值"，机器跑不满时会高估，
            // 客户端按设定值外推就会持续超前，然后每秒被拽回来 —— 只是把跳变换了个方向。
            if (_havePrevBeat && _beatRecvMs > 0 && !_hostPaused && !clock.Paused)
            {
                long dMs = nowMs - _beatRecvMs;
                long dTicks = clock.HostTicksAbs - _hostTicksAtPrevBeat;
                if (dMs >= 200 && dMs <= 5000 && dTicks > 0)
                {
                    double inst = (double)dTicks / (double)dMs;
                    if (inst > 0.01 && inst < 2.0)
                    {
                        _rateTicksPerMs = _rateTicksPerMs * 0.6 + inst * 0.4;
                    }
                }
            }

            // 单程延迟补偿：包里 HostTicksAbs 是主机"发包那一刻"的值，包在路上的这段时间
            // 主机又走了，得补上，否则显示的时间整体落后半个 RTT。
            long rttMs = Session.LastRttMs;
            if (rttMs < 0)
            {
                rttMs = 0;
            }
            else if (rttMs > 500)
            {
                rttMs = 500;
            }
            // RTT 原始值一抖，单程补偿就跟着抖，位置会在每个 beat 边界上蹭一下。
            // Radmin LAN 的抖动是常态，这里做 EMA 平滑；第一次直接取原值。
            if (_rttSmoothMs < 0)
            {
                _rttSmoothMs = rttMs;
            }
            else
            {
                _rttSmoothMs = _rttSmoothMs * 0.8 + rttMs * 0.2;
            }
            _beatHostTicks = clock.HostTicksAbs + (long)((_rttSmoothMs / 2.0) * _rateTicksPerMs);
            _beatRecvMs = nowMs;

            _hostTicksAtPrevBeat = clock.HostTicksAbs;
            _localTicksAtPrevBeat = localNow;
            _havePrevBeat = true;

            _hostTicks = clock.HostTicksAbs;
            _localTicksAtBeat = localNow;
            _hostSpeed = clock.Speed <= 0 ? 1 : (int)clock.Speed;
            _hostPaused = clock.Paused;
        }

        public static bool HasHostBeat
        {
            get { return _havePrevBeat; }
        }

        /// <summary>Host TicksAbs as of the last beat.</summary>
        public static long HostTicks
        {
            get { return _hostTicks; }
        }

        /// <summary>Host TicksAbs extrapolated to now (frozen while the host is paused).</summary>
        public static long HostTicksNow
        {
            get
            {
                if (!_havePrevBeat)
                {
                    return 0;
                }
                if (_hostPaused)
                {
                    // 暂停时主机时间不涨，这里既不外推也不扣缓冲：扣了会让停在原地的车队
                    // 往回退半格，看起来像"倒退"。
                    return _hostTicks;
                }
                if (_beatRecvMs <= 0)
                {
                    return _hostTicks;
                }
                long elapsed = MonotonicMs() - _beatRecvMs;
                if (elapsed < 0)
                {
                    elapsed = 0;
                }
                // 丢包护栏：缓冲只有 350ms，beat 断流时外推不能无限往前跑，否则下一次
                // 包一到就是一次上千 tick 的大跳。超过 1.5 秒就把外推钳住，宁可短暂停住。
                if (elapsed > MaxExtrapolateMs)
                {
                    elapsed = MaxExtrapolateMs;
                }
                long lag = (long)(InterpBufferMs * _rateTicksPerMs);
                long v = _beatHostTicks + (long)(elapsed * _rateTicksPerMs) - lag;
                return v < 1 ? 1 : v;
            }
        }

        public static bool HostPaused
        {
            get { return _hostPaused; }
        }

        public static int HostSpeed
        {
            get { return _hostSpeed; }
        }

        /// <summary>Accumulated host-minus-local tick difference since the last reset.</summary>
        public static long DriftTicks
        {
            get { return _driftTicks; }
        }

        public static long DriftMs
        {
            get { return _driftTicks * 1000L / TicksPerSecond; }
        }

        public static long LocalTicks()
        {
            try
            {
                if (Current.Game == null)
                {
                    return 0;
                }
                return Find.TickManager.TicksAbs;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static long SafeTicks()
        {
            return LocalTicks();
        }

        public static void RequestResyncFromHost()
        {
            try
            {
                Session.SendToHost(NetCodec.IdClockResync, new ClockResync { HostTicks = TimeSync.HostGameTicks() });
                RimLog.Message(Bootstrap.Prefix + " clock resync requested drift=" + DriftMs + "ms driftTicks=" + _driftTicks);
            }
            catch (Exception e)
            {
                RimLog.Warning(Bootstrap.Prefix + " clock resync request failed: " + e.Message);
            }
        }

        public static void OnResyncRequest()
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _lastBroadcastMs = now;
            Broadcast(now);
            RimLog.Message(Bootstrap.Prefix + " clock resync reply ticks=" + SafeTicks());
        }

        /// <summary>Client display value in milliseconds of world time.</summary>
        public static long DisplayMs(long nowMs)
        {
            if (_hostPaused || !_havePrevBeat)
            {
                return _hostTicks;
            }
            long local = LocalTicks();
            if (local <= 0 || _localTicksAtBeat <= 0)
            {
                return _hostTicks;
            }
            return _hostTicks + (local - _localTicksAtBeat);
        }
    }
}
