using System;
using System.Collections.Generic;
using System.Text;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// M3 步骤 1 原生降落（2026-11-21 改为原版页面链）：
    /// 1) client 载入「世界层快照」（不含任何地图）之后，玩家自己在世界地图上点选落点
    ///    （Find.TilePicker + 原版 TileFinder.IsValidTileForNewSettlement 校验）；
    /// 2) 选中后不再直接建图，只写 Current.Game.InitData；随后按原版顺序开
    ///    Page_ChooseIdeoPreset（文化页，Ideology 开启时）→ Page_ConfigureStartingPawns（选人页），
    ///    用 PageUtility.StitchedPages 串好上一页/下一页，最后一页的 nextAct 才触发生成；
    /// 3) 生成走 Current.Game.InitNewGame()：PrepForMapGen → Scenario.PreMapGenerate（建玩家 Settlement）
    ///    → MapGenerator.GenerateMap(Base_Player) → 切图/相机 → Scenario.PostGameStart。
    ///
    /// 为什么不用 PageUtility.InitGameStart()：它把 "Play" 当作要加载的场景名排进长事件，
    /// 执行时真的 LoadScene("Play")（程序集 IL 可查），会把 client 已经载入好的世界整个换掉。
    ///
    /// 为什么不随机起点：设计规格.md:48 要求「中途加入自选落点」，玩家没点过地块就不算自选。
    /// 为什么尺寸取 Find.World.info.initialMapSize：快照里保存的是 host 这局的标准开局尺寸。
    /// 难度同理取自快照（Find.Storyteller.difficultyDef），client 不重新选。
    /// 注：2026-11-20 03:27 的 CaptureFrame 崩溃（Component is not tracked by the Unity world）
    /// 与本文件的页面流程无关，也没有在这次改动里被修复；这里只保证降落不再换场景。
    /// </summary>
    public static class Landing
    {
        private const string Prefix = "[PeaceOrWar] ";

        private const int DefaultMapSize = 250;
        private const int MinMapSize = 200;
        private const int MaxMapSize = 325;
        private const float MinSettlementDistance = 3f;
        private const int StartingPawnCount = 3;

        public static bool Landed { get; private set; }
        public static int LandedTile = -1;

        private static bool _selectionStarted;
        private static bool _landing;
        private static bool _failed;
        private static bool _argsParsed;
        private static bool _testAuto;
        // -peaceorwar-landtile=nearN 的解析结果（测试钩子专用，玩家正常落地路径不看这两个字段）。
        private static bool _testNear;
        private static int _testNearWanted;
        private static bool _warnedAdopt;
        private static bool _rejoinWarned;

        // 玩家已点好地块：等原版文化页/选人页走完，才建图。
        private static PlanetTile _pendingTile = PlanetTile.Invalid;
        private static GameInitData _pendingInit;
        private static bool _pagesOpened;
        private static bool _buildQueued;
        private static int _pagesClosedFrames;

        /// <summary>MaybeLand 第一行那条早退的日志节流：同类最多 60 秒一条。</summary>
        private const long GateLogIntervalMs = 60000L;
        private static long _lastGateLogMs;

        /// <summary>True while any of the landing pages (culture / starting pawns) is on screen.</summary>
        private static bool AnyLandingPageOpen()
        {
            try
            {
                if (Find.WindowStack == null)
                {
                    return false;
                }
                foreach (Window w in Find.WindowStack.Windows)
                {
                    if (w is Page)
                    {
                        return true;
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " landing page probe failed: " + e.Message);
            }
            return false;
        }

        /// <summary>
        /// MaybeLand 被闸门挡住时的取证行。为什么非要有：这条早退每帧命中，不节流会刷满日志，
        /// 所以 60 秒一条；但完全不打的话，"重连后界面死住"在日志里和"游戏本来就没跑"长得一样，
        /// 上一次只能靠读源码推断。带上三个闸位的当前值和地图数，一眼能看出是谁挡住的。
        /// </summary>
        private static void LogGateHeld()
        {
            try
            {
                long now = Environment.TickCount64;
                if (_lastGateLogMs != 0 && now - _lastGateLogMs < GateLogIntervalMs)
                {
                    return;
                }
                _lastGateLogMs = now;
                RimLog.Warning(Prefix + " landing gate held: landed=" + Landed +
                               " landing=" + _landing +
                               " failed=" + _failed +
                               " maps=" + (Find.Maps == null ? "null" : Find.Maps.Count.ToString()) +
                               " — landing flow will not run again until Landing.Reset()");
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " landing gate log failed: " + e.Message);
            }
        }

        public static void MaybeLand()
        {
            if (Landed || _landing || _failed)
            {
                // 这条早退以前是哑的，卡死时日志里一个字都没有。
                // 为什么会卡死：局内自动重连走 Session.Poll 的 net.Connect，不经过 Shutdown，
                // 而 Landed 只有 Shutdown -> Landing.Reset() 会清；重下世界又不带地图
                // （WorldSync.StripMaps，_manifestMaps = 0），于是"已落地"一直挂着，
                // 这个函数每帧在第一行返回，玩家面对一个没有地图、也点不出选点页的死界面。
                // 恢复入口做在 SaveResume.ArmForReconnect（WorldSync 每次重下世界都会调）；
                // 这里只负责把"为什么还被挡住"写进日志，限流 60 秒一条，不刷屏。
                LogGateHeld();
                return;
            }
            if (Current.Game == null || Current.ProgramState != ProgramState.Playing) return;
            if (Find.World == null || Find.WorldGrid == null) return;
            if (Find.Maps != null && Find.Maps.Count > 0) return;
            if (LongEventHandler.AnyEventNowOrWaiting) return;
            if (Find.TilePicker == null) return;
            // 等自己的玩家派系 adopt 完成再降落：否则会用 host/别人的派系生成殖民者。
            if (!PlayerFactionSync.IsAdopted())
            {
                if (!_warnedAdopt)
                {
                    _warnedAdopt = true;
                    RimLog.Warning(Prefix + " waiting for own player faction before landing (client faction id=" +
                                   PlayerFactionSync.ClientFactionId + ")");
                }
                return;
            }
            // Reconnect: if this player already has a colony save (local copy or the host's copy),
            // load the newer one instead of going through landing again.
            if (SaveResume.TryPoll())
            {
                return;
            }
            // 重连兜底：世界上已经有自己派系的定居点，但这局找不到任何殖民地存档。
            // 这时再走一遍落地会凭空多出一个殖民地，所以先明确告诉玩家。
            if (!_rejoinWarned && !TestAutoLandingRequested() && SaveResume.SkippedWithoutSave && OwnSettlementInWorld())
            {
                _rejoinWarned = true;
                RimLog.Warning(Prefix + " reconnect: own settlement in world but no colony save, landing will add a new one");
                Find.WindowStack.Add(new Dialog_MessageBox(
                    "\u8fd9\u5c40\u4e16\u754c\u91cc\u5df2\u7ecf\u6709\u4f60\u7684\u6b96\u6c11\u5730\uff0c\u4f46\u6ca1\u627e\u5230\u5b83\u7684\u5b58\u6863\u3002\u7ee7\u7eed\u4f1a\u91cd\u65b0\u9009\u70b9\u5e76\u751f\u6210\u4e00\u5757\u65b0\u5730\u56fe\uff0c\u4e16\u754c\u4e0a\u4f1a\u591a\u51fa\u4e00\u4e2a\u4f60\u7684\u6b96\u6c11\u5730\u3002",
                    "\u7ee7\u7eed"));
                return;
            }

            if (!_selectionStarted && TestAutoLandingRequested())
            {
                BeginTestAutoLanding();
                return;
            }

            // 选人页点「开始」后只置队列，下一帧在干净的 Update 里建图（不在 UI 回调里开图）。
            if (_buildQueued)
            {
                _buildQueued = false;
                _landing = true;
                QueueMapBuild(_pendingInit);
                return;
            }

            if (_pendingTile.Valid)
            {
                if (!_pagesOpened)
                {
                    OpenLandingPages();
                }
                else if (AnyLandingPageOpen())
                {
                    _pagesClosedFrames = 0;
                }
                else if (++_pagesClosedFrames > 30)
                {
                    // Player backed out of the culture/pawn page instead of pressing start.
                    // Without this the tile stays "chosen", _pagesOpened stays true, and nothing
                    // ever reopens: no page, no picker, no button — landing becomes impossible.
                    _pagesClosedFrames = 0;
                    _pendingTile = PlanetTile.Invalid;
                    _pagesOpened = false;
                    _selectionStarted = false;
                    RimLog.Message(Prefix + " landing pages closed without starting; tile selection reset");
                }
                return;
            }

            if (!_selectionStarted)
            {
                BeginTileSelection();
                return;
            }
            // 选点 UI 被关掉却没给出地块：重新打开，不让玩家卡在「有世界、没地图」的空状态里。
            if (!Find.TilePicker.Active)
            {
                RimLog.Warning(Prefix + " landing tile selection closed without a tile; reopening");
                _selectionStarted = false;
            }
        }

        /// <summary>
        /// 验收脚本专用（-peaceorwar-landtile=auto）：不开点选 UI，直接选「第一块能过原版校验的地块」。
        /// 脚本里没人点按钮，所以这条路径跳过原版页面，只用来做回归自检；日志标 source=test-auto，
        /// 不作为「玩家走完文化页→选人页」的证据。
        /// </summary>
        private static void BeginTestAutoLanding()
        {
            // -peaceorwar-landtile=nearN 走这条分支；解析失败 / 世界里还没有别人的玩家殖民地时它返回
            // false，下面这段 auto 选法逐字节照旧执行。
            int nearWanted = TestNearTarget();
            if (nearWanted > 0 && BeginTestNearLanding(nearWanted))
            {
                return;
            }
            _selectionStarted = true;
            PlanetTile chosen = PlanetTile.Invalid;
            int skip = TestSkipIndex();
            int seen = 0;
            int tiles = Find.WorldGrid.TilesCount;
            for (int id = 0; id < tiles; id++)
            {
                PlanetTile t = new PlanetTile(id);
                StringBuilder reason = new StringBuilder();
                if (!TileFinder.IsValidTileForNewSettlement(t, reason, false)) continue;
                float nearest = NearestSettlementDistance(t);
                if (nearest >= 0f && nearest < MinSettlementDistance) continue;
                if (seen++ < skip) continue;
                chosen = t;
                break;
            }
            if (!chosen.Valid)
            {
                Fail("test auto: no valid tile found");
                return;
            }
            RimLog.Message(Prefix + " landing tile selection bypassed by test hook -peaceorwar-landtile=auto");
            try
            {
                RimLog.Message(Prefix + " landing tile=" + chosen.tileId + " source=test-auto skip=" + skip);
                _pendingTile = chosen;
                GameInitData init = PrepareInitData(chosen);
                if (init == null) return;
                Find.Scenario.PostIdeoChosen();
                LogPendingSelection(init);
                _buildQueued = true;
            }
            catch (Exception e)
            {
                Fail("test auto landing threw: " + e);
            }
        }

        // ---- -peaceorwar-landtile=nearN（测试钩子，2026-12-09）---------------------------------
        //
        // 用户的要求：做「进图」测试时，客户端殖民地要落在离主机殖民地正好 4 个「远行队格数」的地方，
        // 队伍走两步就能到。这只改这条测试钩子 —— ValidateTile、MinSettlementDistance、选点 UI 和
        // 玩家正常落地路径一个字节都没动（他明确否掉了「玩家落地自动贴四格」）。
        //
        // 距离用 Find.WorldGrid.TraversalDistanceBetween(PlanetTile, PlanetTile, bool passImpassable,
        // int maxDist, bool canTraverseLayers)，取 passImpassable: false —— 见 LandDistanceTiles。
        // 注意原版这个函数「拿不到」时返回的是 int.MaxValue，不是负数。

        /// <summary>放宽到 |d-wanted| 多大就放弃（4→5,3→6,2→7,1）。</summary>
        private const int NearMaxRelax = 3;

        /// <summary>解析过 -peaceorwar-landtile=nearN 就返回 N，否则 0。</summary>
        private static int TestNearTarget()
        {
            if (!_argsParsed && !TestAutoLandingRequested())
            {
                return 0;
            }
            return _testNear ? _testNearWanted : 0;
        }

        /// <summary>
        /// nearN 落地。返回 false = 这次不接管（世界里还没有别的玩家殖民地 / 找不到够近的合法地块），
        /// 让调用方退回原来的 auto 选法；返回 true = 已经选好（或已经 Fail），不要再走 auto。
        /// </summary>
        private static bool BeginTestNearLanding(int wanted)
        {
            PlanetTile host;
            int hostFaction;
            if (!TryFindOtherPlayerSettlementTile(out host, out hostFaction))
            {
                RimLog.Warning(Prefix + " test-near" + wanted +
                               ": no settlement of another player in this world yet - falling back to the plain test-auto pick");
                return false;
            }
            _selectionStarted = true;
            RimLog.Message(Prefix + " landing tile selection bypassed by test hook -peaceorwar-landtile=near" + wanted +
                           " hostTile=" + host.tileId + " hostFaction=" + hostFaction);
            try
            {
                PlanetTile chosen;
                int chosenDist;
                PlanetTile underTile;
                int underDist;
                // 第一档就是要求本身：远行队距离正好 wanted 格。这一遍顺带把「比 wanted 更近」里
                // 最远的那个（对 4 来说就是 3）记下来，放宽时不用再扫一遍。
                chosen = PickTileAtTraversalDistance(host, wanted, wanted,
                                                     out chosenDist, out underTile, out underDist);
                // 4 → 5 → 3 → 6 → 2 → 7 → 1：|d-wanted| 从小到大，同一档先"更远"再"更近"，
                // 和用户给的顺序一致。每一档都是一次全表扫描 + 有界 flood fill，只在没命中时才跑。
                for (int k = 1; !chosen.Valid && k <= NearMaxRelax; k++)
                {
                    PlanetTile dummyTile;
                    int dummyUnder;
                    int d;
                    PlanetTile t = PickTileAtTraversalDistance(host, wanted + k, wanted + k,
                                                               out d, out dummyTile, out dummyUnder);
                    if (t.Valid)
                    {
                        chosen = t;
                        chosenDist = d;
                        break;
                    }
                    if (wanted - k > 0 && underDist == wanted - k)
                    {
                        chosen = underTile;
                        chosenDist = underDist;
                        break;
                    }
                }
                if (!chosen.Valid)
                {
                    // 不 Fail：卡住测试比落远更糟；但这一行 Error 必须让人一眼看到"没找到近的"。
                    RimLog.Error(Prefix + " test-near" + wanted + ": no legal tile within " +
                                 (wanted + NearMaxRelax) + " traversal tiles of hostTile=" + host.tileId +
                                 " - falling back to the plain test-auto pick (may land far away)");
                    return false;
                }
                RimLog.Message(Prefix + " landing tile=" + chosen.tileId +
                               " source=test-near" + wanted +
                               " hostTile=" + host.tileId +
                               " hostFaction=" + hostFaction +
                               " dist=" + chosenDist +
                               " wanted=" + wanted +
                               " (traversal distance, passImpassable=false)");
                _pendingTile = chosen;
                GameInitData init = PrepareInitData(chosen);
                if (init == null) return true;
                Find.Scenario.PostIdeoChosen();
                LogPendingSelection(init);
                _buildQueued = true;
                return true;
            }
            catch (Exception e)
            {
                Fail("test near landing threw: " + e);
                return true;
            }
        }

        /// <summary>
        /// 世界上「别的玩家」的殖民地（本端派系之外的玩家派系）第一块。没有就返回 false ——
        /// 这时 nearN 没法定义"四格是离谁四格"，由调用方退回 auto。
        /// </summary>
        private static bool TryFindOtherPlayerSettlementTile(out PlanetTile host, out int hostFaction)
        {
            host = PlanetTile.Invalid;
            hostFaction = 0;
            // Find.World 必须单独先判：Find.WorldObjects 是 World.worldObjects，World 为 null 时它抛
            // NullReferenceException 而不是返回 null（同 MapEnter 2026-12-09 19:39 那条）。
            if (Find.World == null || Find.WorldObjects == null || Find.WorldObjects.Settlements == null) return false;
            List<Settlement> settlements = Find.WorldObjects.Settlements;
            for (int i = 0; i < settlements.Count; i++)
            {
                Settlement s = settlements[i];
                if (s == null || s.Destroyed || s.Faction == null) continue;
                if (!FactionState.IsOtherPlayerFaction(s.Faction)) continue;
                if (!s.Tile.Valid) continue;
                host = s.Tile;
                hostFaction = s.Faction.loadID;
                return true;
            }
            return false;
        }

        /// <summary>
        /// 扫一遍世界，找一块「合法落点 + 到 host 的远行队距离正好等于 exactDist」的地块：
        /// id 升序，第一条命中即返回（同距离里取 tileId 最小的，可复现）。
        /// 同时记下比 exactDist 更近里最远的那个，放宽顺序要用。
        /// 合法性判据与 auto 完全一致：原版 IsValidTileForNewSettlement + 离已有殖民地不少于
        /// MinSettlementDistance（这条读，不改）。
        /// </summary>
        private static PlanetTile PickTileAtTraversalDistance(PlanetTile host, int exactDist, int maxDist,
                                                              out int foundDist,
                                                              out PlanetTile underTile, out int underDist)
        {
            foundDist = -1;
            underTile = PlanetTile.Invalid;
            underDist = -1;
            if (Find.WorldGrid == null) return PlanetTile.Invalid;
            int tiles = Find.WorldGrid.TilesCount;
            for (int id = 0; id < tiles; id++)
            {
                PlanetTile t = new PlanetTile(id);
                StringBuilder reason = new StringBuilder();
                if (!TileFinder.IsValidTileForNewSettlement(t, reason, false)) continue;
                float nearest = NearestSettlementDistance(t);
                if (nearest >= 0f && nearest < MinSettlementDistance) continue;
                int d = LandDistanceTiles(host, t, maxDist);
                if (d < 0) continue;
                if (d == exactDist)
                {
                    foundDist = d;
                    return t;
                }
                if (d < exactDist && d > underDist)
                {
                    underDist = d;
                    underTile = t;
                }
            }
            return PlanetTile.Invalid;
        }

        /// <summary>
        /// 远行队距离（格数）。原版签名：
        ///   public int TraversalDistanceBetween(PlanetTile start, PlanetTile end, bool passImpassable = true,
        ///                                       int maxDist = int.MaxValue, bool canTraverseLayers = false)
        ///         —— RimWorld.Planet.WorldGrid（ilspycmd -t RimWorld.Planet.WorldGrid Assembly-CSharp.dll）
        ///
        /// 为什么 passImpassable: false
        /// 1) 函数体（同一个反编译文件 :631）是
        ///      start.Layer.Filler.FloodFill(start, x => passImpassable || !Find.World.Impassable(x), ...)
        ///    —— 只有 false 才"进不去不可通行地块"，也就是远行队真正走得通的格数；true 是给
        ///    drop pod / 空投 / 无视地形的场合用的（原版几处空投射程判断都传 true）。
        /// 2) 原版自己判断「新殖民地离周边聚落多远」用的就是 passImpassable: false
        ///    （SettlementProximityUtility.AppendProximityGoodwillOffsets，同一个反编译文件 :768989）。
        ///
        /// 返回 -1 表示走不到或超出 maxDist：原版这两种情况返回 int.MaxValue（见 :609/:620/:627），
        /// 不是负数，所以不能写 d &lt; 0 判。maxDist 给的是有界 flood fill 的上限
        /// （TilesNumWithinTraversalDistance(maxDist+1) 个格子），扫全表才不会卡。
        /// passImpassable=false 时原版也不会写 WorldGrid 的 cachedTraversalDistance（那条件是
        /// passImpassable &amp;&amp; maxDist == int.MaxValue），不会污染远行队自己的缓存。
        /// </summary>
        private static int LandDistanceTiles(PlanetTile from, PlanetTile to, int maxDist)
        {
            try
            {
                if (Find.WorldGrid == null) return -1;
                int d = Find.WorldGrid.TraversalDistanceBetween(from, to, passImpassable: false, maxDist: maxDist);
                return d == int.MaxValue ? -1 : d;
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " test-near distance failed tile=" + to.tileId + ": " + e.GetType().Name);
                return -1;
            }
        }

        /// <summary>把落点/派系/地图尺寸写进 Current.Game.InitData（原版页面读的就是这份数据）。</summary>
        private static GameInitData PrepareInitData(PlanetTile tile)
        {
            Faction faction = Faction.OfPlayerSilentFail;
            if (faction == null)
            {
                Fail("no player faction");
                return null;
            }
            if (Find.Scenario == null)
            {
                Fail("no scenario on this game");
                return null;
            }

            GameInitData init = new GameInitData();
            init.startingTile = tile;
            init.playerFaction = faction;
            init.mapGeneratorDef = MapGeneratorDefOf.Base_Player;
            init.mapSize = ChooseMapSize();
            init.startingPawnCount = StartingPawnCount;
            init.startingAndOptionalPawns = new List<Pawn>();
            init.startingPossessions = new Dictionary<Pawn, List<ThingDefCount>>();
            init.startedFromEntry = true;
            Current.Game.InitData = init;
            _pendingInit = init;
            RimLog.Message(Prefix + " landing init data: tile=" + tile.tileId +
                           " mapSize=" + init.mapSize +
                           " difficulty=" + DescribeDifficulty() +
                           " ideology=" + ModsConfig.IdeologyActive);
            return init;
        }

        /// <summary>
        /// 打开原版文化页 → 原版选人页，最后一页点「开始」时走 BuildFirstMap。
        /// 剧本/叙述者/难度/创建世界由 host 快照决定，client 不重走这些页面。
        /// </summary>
        private static void OpenLandingPages()
        {
            _pagesOpened = true;
            try
            {
                GameInitData init = PrepareInitData(_pendingTile);
                if (init == null) return;

                if (Find.World.renderer != null) Find.World.renderer.wantedMode = WorldRenderMode.Planet;

                List<Page> pages = new List<Page>();
                if (ModsConfig.IdeologyActive) pages.Add(new Page_ChooseIdeoPreset());
                pages.Add(new Page_ConfigureStartingPawns());
                Page first = PageUtility.StitchedPages(pages);
                pages[pages.Count - 1].nextAct = BuildFirstMap;
                // 没有 Ideology 时不会有文化页，原版的「文化选完→生成候选殖民者」要自己补一次。
                if (!ModsConfig.IdeologyActive) Find.Scenario.PostIdeoChosen();
                Find.WindowStack.Add(first);
                RimLog.Message(Prefix + " landing pages opened: culture=" +
                               (ModsConfig.IdeologyActive ? "Page_ChooseIdeoPreset" : "skipped") +
                               " pawns=Page_ConfigureStartingPawns");
            }
            catch (Exception e)
            {
                _pagesOpened = false;
                Fail("opening landing pages threw: " + e);
            }
        }

        /// <summary>选人页「开始」的 nextAct：记录这一批人，然后交给下一次 Update 建图。</summary>
        private static void BuildFirstMap()
        {
            if (_landing) return;
            if (_pendingInit == null)
            {
                Fail("no pending GameInitData when starting map");
                return;
            }
            LogPendingSelection(_pendingInit);
            RimLog.Message(Prefix + " landing confirmed by player: start building");
            _buildQueued = true;
        }

        /// <summary>
        /// Queues the map build into the vanilla long-event channel (levelToLoad = null: no Play scene reload).
        /// The engine shows the loading screen and runs the action on a background thread, like vanilla map gen.
        /// The build action is still our code; the map is still generated by vanilla MapGenerator.GenerateMap.
        /// </summary>
        private static void QueueMapBuild(GameInitData init)
        {
            if (init == null)
            {
                Fail("no GameInitData to build from");
                return;
            }
            RimLog.Message(Prefix + " landing build queued: long event (async, no scene load)");
            LongEventHandler.QueueLongEvent(
                delegate { BuildMapNow(init); },
                null,
                "GeneratingMap",
                true,
                delegate (Exception e) { Fail("landing build threw: " + e); },
                false,
                false);
        }

        /// <summary>在 Update 里建图：PrepForMapGen → PreMapGenerate → InitNewGame（原版建图全套，不换场景）。</summary>
        private static void BuildMapNow(GameInitData init)
        {
            if (init == null)
            {
                Fail("no GameInitData to build from");
                return;
            }
            if (Find.World.renderer != null) Find.World.renderer.wantedMode = WorldRenderMode.None;

            RimLog.Message(Prefix + " landing build start tile=" + init.startingTile.tileId +
                           " mapSize=" + init.mapSize +
                           " difficulty=" + DescribeDifficulty());
            // 原版开局：先整理殖民者/物资，再让场景建玩家 Settlement（InitNewGame 靠它找父物体）。
            init.PrepForMapGen();
            RimLog.Message(Prefix + " landing build step: PrepForMapGen ok");
            Find.Scenario.PreMapGenerate();
            RimLog.Message(Prefix + " landing build step: PreMapGenerate ok");
            // InitNewGame ends with Scenario.PostGameStart, which nulls GameInitData.playerFaction: keep a copy first.
            Faction playerFaction = init.playerFaction;
            Current.Game.InitNewGame();
            RimLog.Message(Prefix + " landing build step: InitNewGame ok");
            ModCompat.ReinitAfterMapBuild();

            Map map = Current.Game.CurrentMap;
            if (map == null)
            {
                Current.Game.InitData = null;
                Fail("InitNewGame finished without a current map");
                return;
            }

            RimLog.Message(Prefix + " landing map generated mapId=" + map.uniqueID +
                           " size=" + map.Size.x + "x" + map.Size.z +
                           " gen=" + (map.generatorDef != null ? map.generatorDef.defName : "null"));

            RimLog.Message(Prefix + " landing build step: map ok, arrival left to scenario");
            int pods = 0;
            int podsPawns = 0;
            int podsPlayerPawns = 0;
            foreach (Thing t in map.listerThings.AllThings)
            {
                DropPodIncoming pod = t as DropPodIncoming;
                if (pod == null) continue;
                pods++;
                if (pod.Contents == null || pod.Contents.innerContainer == null) continue;
                foreach (Thing x in pod.Contents.innerContainer)
                {
                    Pawn podPawn = x as Pawn;
                    if (podPawn != null)
                    {
                        podsPawns++;
                        if (podPawn.Faction == playerFaction && podPawn.IsColonist) podsPlayerPawns++;
                    }
                }
            }
            RimLog.Message(Prefix + " landing arrival: pods=" + pods + " pawnsInPods=" + podsPawns + " spawnedPawns=" + map.mapPawns.AllPawnsSpawnedCount);

            // 崩溃定位用：map.mapPawns 或 playerFaction 为 null 时下面这段会 NRE。
            RimLog.Message(Prefix + " landing build step: mapPawns=" + (map.mapPawns == null ? "null" : "ok") +
                           " spawned=" + (map.mapPawns == null ? -1 : map.mapPawns.AllPawnsSpawnedCount) +
                           " playerFaction=" + (playerFaction == null ? "null" : playerFaction.loadID.ToString()) +
                           " factionName=" + (playerFaction == null ? "null" : playerFaction.Name));
            // Pawns still inside incoming drop pods are not spawned yet; count them too so the
            // "landing pawns player=" line matches what the player actually picked.
            int playerPawns = podsPlayerPawns;
            foreach (Pawn p in map.mapPawns.AllPawnsSpawned)
            {
                if (p.Faction == playerFaction && p.IsColonist) playerPawns++;
            }
            RimLog.Message(Prefix + " landing pawns player=" + playerPawns + " faction=" + (playerFaction == null ? "null" : playerFaction.Name));

            Current.Game.InitData = null;
            Landed = true;
            LandedTile = init.startingTile.tileId;
            _landing = false;
            RimLog.Message(Prefix + " landing done mapId=" + map.uniqueID +
                           " maps=" + Current.Game.Maps.Count +
                           " pawns=" + map.mapPawns.AllPawnsSpawnedCount +
                           " size=" + map.Size.x + "x" + map.Size.z);
            ReportLanding(init.startingTile, playerFaction, map.Size.x, playerPawns);
            // Now that this side really has an ideoligion, tell the others what it is — name, memes
            // and every precept, not just a label. Numbered after everything this end already knows.
            // A client also asks the host for the whole culture table: earlier players' cultures are
            // on file at the host, which is how player #3 learns what #2 picked.
            IdeoSync.RequestAll();
            IdeoSync.PublishLocal();
            // 落地后世界一定已经加载好了：这时再要一遍玩家殖民地表，把"我加载世界的那几秒里
            // 别人落地"漏掉的房子补上。主机回的是普通 IdSettlementAdded，接收端幂等。
            SettlementSync.RequestAll();
        }


        /// <summary>
        /// M3 step 1.5: tell the host we landed so it can create the settlement and broadcast it.
        /// Event-level only (one packet per landing); no per-tick state sync.
        /// </summary>
        private static void ReportLanding(PlanetTile tile, Faction faction, int mapSize, int pawnCount)
        {
            Settlement settlement = Find.WorldObjects.SettlementAt(tile);
            if (settlement == null)
            {
                RimLog.Warning(Prefix + " landing report: no settlement at tile=" + tile.tileId);
            }
            RimLog.Message(Prefix + " landing report: tile=" + tile.tileId +
                           " faction=" + (faction != null ? faction.loadID.ToString() : "null") +
                           " name=" + (settlement != null ? settlement.Name : "none") +
                           " mapSize=" + mapSize + " pawns=" + pawnCount);
            // The host used to tell nobody about its own landing, so an already-connected client
            // never got the host's settlement. Same packet either way, only the sender differs.
            if (Session.IsServer)
            {
                SettlementSync.HostLanded(faction != null ? faction.loadID : 0, tile.tileId,
                                          settlement != null ? settlement.Name : "", mapSize);
                return;
            }
            if (!Session.IsClient)
            {
                return;
            }
            SettlementSync.SendLandingReport(new LandingReport
            {
                FactionId = faction != null ? faction.loadID : 0,
                TileId = tile.tileId,
                Name = settlement != null ? settlement.Name : "",
                MapSize = mapSize,
                PlayerName = Session.PlayerName,
                PawnCount = pawnCount,
            });
        }

        /// <summary>把「这次选了哪个文化、哪几个人」打进日志，方便验收时对照。</summary>
        private static void LogPendingSelection(GameInitData init)
        {
            if (init == null) return;
            Faction faction = init.playerFaction;
            Ideo factionIdeo = faction != null && faction.ideos != null ? faction.ideos.PrimaryIdeo : null;
            CultureDef culture = faction != null && faction.ideos != null ? faction.ideos.PrimaryCulture : null;
            RimLog.Message(Prefix + " landing ideo=" + (factionIdeo != null ? factionIdeo.name : "none") +
                           " culture=" + (culture != null ? culture.defName : "none"));

            StringBuilder sb = new StringBuilder();
            int count = init.startingAndOptionalPawns != null ? init.startingAndOptionalPawns.Count : 0;
            if (init.startingAndOptionalPawns != null)
            {
                foreach (Pawn p in init.startingAndOptionalPawns)
                {
                    if (p == null) continue;
                    if (sb.Length > 0) sb.Append(", ");
                    sb.Append(p.Name != null ? p.Name.ToStringShort : "?");
                    sb.Append('(');
                    sb.Append(p.ideo != null && p.ideo.Ideo != null ? p.ideo.Ideo.name : "no-ideo");
                    sb.Append(')');
                }
            }
            RimLog.Message(Prefix + " landing pawns chosen count=" + count + " [" + sb + "]");
        }

        /// <summary>地图尺寸跟随 host 快照（世界档里保存的开局尺寸），超出合理范围才回退默认值。</summary>
        private static int ChooseMapSize()
        {
            int mapSize = Find.World.info.initialMapSize.x;
            if (mapSize < MinMapSize || mapSize > MaxMapSize)
            {
                RimLog.Warning(Prefix + " world initialMapSize=" + mapSize + " outside " + MinMapSize + ".." + MaxMapSize +
                               "; falling back to " + DefaultMapSize);
                mapSize = DefaultMapSize;
            }
            return mapSize;
        }

        /// <summary>难度来自 host 快照；这里只打日志，不修改。</summary>
        private static string DescribeDifficulty()
        {
            try
            {
                if (Find.Storyteller != null && Find.Storyteller.difficultyDef != null)
                {
                    return Find.Storyteller.difficultyDef.defName;
                }
            }
            catch (Exception e)
            {
                return "error:" + e.GetType().Name;
            }
            return "unknown";
        }

        private static int TestSkipIndex()
        {
            int sum = 0;
            foreach (string arg in Environment.GetCommandLineArgs())
            {
                if (arg.StartsWith("-peaceorwar-name="))
                {
                    foreach (char c in arg) sum += c;
                    break;
                }
            }
            return sum % 5;
        }

        private static bool TestAutoLandingRequested()
        {
            if (_argsParsed) return _testAuto;
            _argsParsed = true;
            foreach (string arg in Environment.GetCommandLineArgs())
            {
                if (arg == "-peaceorwar-landtile=auto") _testAuto = true;
                // -peaceorwar-landtile=near4（也接受 near:4）：测试钩子，落在离「别人的玩家殖民地」正好
                // 4 个远行队格数的地方。near 也置 _testAuto，因为 MaybeLand 只有一条测试通道
                // （TestAutoLandingRequested），具体走哪种选法由 BeginTestAutoLanding 里分流。
                // 玩家不带这个参数时这里一个分支都不会进。
                if (arg.StartsWith("-peaceorwar-landtile=near", StringComparison.Ordinal))
                {
                    string rest = arg.Substring("-peaceorwar-landtile=near".Length);
                    if (rest.Length > 0 && rest[0] == ':') rest = rest.Substring(1);
                    int wanted;
                    if (int.TryParse(rest, out wanted) && wanted > 0 && wanted < 100)
                    {
                        _testNear = true;
                        _testNearWanted = wanted;
                        _testAuto = true;
                    }
                    else
                    {
                        RimLog.Warning(Prefix + " bad argument '" + arg + "': expected -peaceorwar-landtile=near<digits>");
                    }
                }
            }
            return _testAuto;
        }

        /// <summary>True when the loaded world already holds a settlement of this player's faction.</summary>
        private static bool OwnSettlementInWorld()
        {
            try
            {
                if (Find.WorldObjects == null || Find.WorldObjects.Settlements == null) return false;
                int fid = PlayerFactionSync.ClientFactionId;
                if (fid <= 0)
                {
                    Faction own = Faction.OfPlayerSilentFail;
                    fid = own != null ? own.loadID : 0;
                }
                if (fid <= 0) return false;
                foreach (Settlement s in Find.WorldObjects.Settlements)
                {
                    if (s != null && s.Faction != null && s.Faction.loadID == fid) return true;
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " own settlement check failed: " + e.GetType().Name);
            }
            return false;
        }

        private static void BeginTileSelection()        {
            try
            {
                Faction faction = Faction.OfPlayerSilentFail;
                if (faction == null)
                {
                    Fail("no player faction");
                    return;
                }
                if (Find.World.renderer == null)
                {
                    Fail("world renderer missing");
                    return;
                }

                _selectionStarted = true;
                Find.World.renderer.wantedMode = WorldRenderMode.Planet;
                RimLog.Message(Prefix + " landing tile selection started: player must pick a tile on the world map");
                Find.TilePicker.StartTargeting_NewTemp(
                    validator: ValidateTile,
                    tileChosen: OnTileChosen,
                    noTileChosen: OnNoTileChosen,
                    onGuiAction: null,
                    allowEscape: false,
                    onUpdateAction: null,
                    title: "选择你的降落点",
                    showRandomButton: false,
                    selectTileBehindObject: false,
                    hideFormCaravanGizmo: true,
                    showNextButton: true,
                    canCancel: true,
                    noTileChosenMessage: "必须选一块合法的落脚地才能继续");
            }
            catch (Exception e)
            {
                Fail("tile selection threw: " + e);
            }
        }

        /// <summary>原版「新殖民地能不能落在这里」校验，附加「离已有殖民地至少 3 格」。</summary>
        private static bool ValidateTile(PlanetTile tile)
        {
            try
            {
                if (!tile.Valid) return false;

                StringBuilder reason = new StringBuilder();
                if (!TileFinder.IsValidTileForNewSettlement(tile, reason, false))
                {
                    string text = reason.Length > 0 ? reason.ToString() : "这块地不能建殖民地";
                    Messages.Message(text, MessageTypeDefOf.RejectInput, false);
                    RimLog.Message(Prefix + " landing tile rejected tile=" + tile.tileId + " reason=" + text);
                    return false;
                }

                float nearest = NearestSettlementDistance(tile);
                if (nearest >= 0f && nearest < MinSettlementDistance)
                {
                    string text = "离已有殖民地太近（至少 " + MinSettlementDistance + " 格）";
                    Messages.Message(text, MessageTypeDefOf.RejectInput, false);
                    RimLog.Message(Prefix + " landing tile rejected tile=" + tile.tileId + " reason=nearest settlement " + nearest + " tiles");
                    return false;
                }
                return true;
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " landing tile validation threw: " + e);
                return false;
            }
        }

        private static float NearestSettlementDistance(PlanetTile tile)
        {
            if (Find.WorldObjects == null || Find.WorldGrid == null) return -1f;
            float best = -1f;
            foreach (WorldObject obj in Find.WorldObjects.AllWorldObjects)
            {
                MapParent mp = obj as MapParent;
                if (mp == null || !mp.Tile.Valid) continue;
                if (mp.Tile.tileId == tile.tileId) return 0f;
                float d = Find.WorldGrid.ApproxDistanceInTiles(tile.tileId, mp.Tile.tileId);
                if (best < 0f || d < best) best = d;
            }
            return best;
        }

        private static void OnNoTileChosen()
        {
            RimLog.Warning(Prefix + " landing tile selection ended without a chosen tile");
        }

        private static void OnTileChosen(PlanetTile tile)
        {
            if (_landing || Landed || _pendingTile.Valid) return;
            try
            {
                if (!tile.Valid)
                {
                    Fail("player picked an invalid tile");
                    return;
                }
                RimLog.Message(Prefix + " landing tile=" + tile.tileId + " source=player");
                _pendingTile = tile;
                // 页面链由下一次 Update 打开（不在点选回调里叠窗口）。
            }
            catch (Exception e)
            {
                Fail("landing threw: " + e);
            }
        }

        private static void Fail(string why)
        {
            _landing = false;
            _buildQueued = false;
            _failed = true;
            RimLog.Error(Prefix + " landing failed: " + why);
        }

        /// <summary>
        /// 把"这一局已经落地"整套状态归零。两个调用点：Session.Shutdown（会话结束）、
        /// SaveResume.ArmForReconnect（世界快照重新载入之前）。后者是 2026-12 补的：
        /// 局内自动重连不走 Shutdown，不在这里清的话 Landed 会跨局挂着，落地流程再也不跑。
        /// </summary>
        public static void Reset()
        {
            Landed = false;
            LandedTile = -1;
            _selectionStarted = false;
            _landing = false;
            _failed = false;
            _argsParsed = false;
            _testAuto = false;
            _warnedAdopt = false;
            _pendingTile = PlanetTile.Invalid;
            _pendingInit = null;
            _pagesOpened = false;
            _buildQueued = false;
            // 下一次真被闸门挡住时立刻能打出来，不用等上一轮的 60 秒窗口。
            _lastGateLogMs = 0;
        }
    }
}
