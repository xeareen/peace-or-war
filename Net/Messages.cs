using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// Wire constants shared by the mod and by the console transport test (src/NetTest).
    /// Keep this file free of RimWorld/Verse types: NetTest links it into a plain console app.
    /// </summary>
    public static class NetProtocol
    {
        public const int Version = 1;
        public const int DefaultPort = 7777;
        public const string DefaultConnectKey = "peaceorwar-m1";

        /// <summary>Hard cap for a single user packet; anything larger is dropped before dispatch.</summary>
        public const int MaxPacketBytes = 64 * 1024;
    }

    /// <summary>
    /// Wire format: 1-byte message id followed by a UTF-8 JSON body.
    /// A leading tag keeps the payload self-describing without a second serialization layer.
    /// </summary>
    public static class NetCodec
    {
        public const byte IdHandshake = 1;
        public const byte IdHandshakeAck = 2;
        public const byte IdPing = 3;
        public const byte IdPong = 4;
        public const byte IdWorldRequest = 5;
        public const byte IdWorldDataStart = 6;
        public const byte IdWorldDataChunk = 7;
        public const byte IdWorldDataAck = 8;
        public const byte IdWorldDataDone = 9;
        public const byte IdWorldClock = 10;
        public const byte IdPlayerFaction = 11;
        public const byte IdLedgerStart = 12;
        public const byte IdLedgerChunk = 13;
        public const byte IdLandingReport = 14;
        public const byte IdSettlementAdded = 15;
        public const byte IdTimeControl = 16;
        public const byte IdTimeState = 17;
        public const byte IdTimeVote = 18;
        public const byte IdTimeVoteAck = 19;
        public const byte IdClockResync = 20;
        public const byte IdFactionRename = 22;
        public const byte IdPeerLeft = 23;
        public const byte IdSaveRequest = 24;
        public const byte IdSaveUploadStart = 25;
        public const byte IdSaveUploadChunk = 26;
        public const byte IdSaveUploadDone = 27;
        public const byte IdSaveInfoRequest = 28;
        public const byte IdSaveInfoReply = 29;
        public const byte IdSaveFetchRequest = 30;
        public const byte IdSaveFetchStart = 31;
        public const byte IdSaveFetchChunk = 32;
        public const byte IdSaveFetchDone = 33;
        public const byte IdSaveFailed = 34;
        public const byte IdHostLeaving = 35;
        public const byte IdCaravanRoute = 36;
        public const byte IdCaravanNode = 37;
        public const byte IdCaravanArrive = 38;
        public const byte IdPeerBack = 39;
        public const byte IdFactionStateQuery = 40;
        public const byte IdFactionStateReply = 41;
        public const byte IdWarRequest = 42;
        public const byte IdWarDeclared = 43;
        public const byte IdCaravanDrop = 44;
        public const byte IdCaravanManifest = 45;
        public const byte IdCaravanManifestChunk = 46;
        public const byte IdCaravanManifestDone = 47;

        /// <summary>
        /// 48. Requester -> host -> map owner: "a caravan of mine reached your settlement, send me
        /// that map and I will hand the troops over". 48/49/50 were once used by the scrapped
        /// MapTransferSync pipe; that source is archived outside the repo, so the number is free.
        /// </summary>
        public const byte IdMapEnterRequest = 48;

        /// <summary>
        /// 49. Map owner -> everyone: these troops are now standing on my map. The sender uses it to
        /// take the caravan off its own world map, which is what makes entering look like vanilla
        /// camping instead of "a copy appeared somewhere".
        /// </summary>
        public const byte IdTroopsLanded = 49;

        /// <summary>
        /// 51. Newcomer -> host: "send me every player ideoligion you know". The host records one per
        /// landing, so by the time the third player asks, both earlier players' cultures are on file.
        /// The cultures themselves travel as Kind=="ideo" cargo on 45/46/47 (a full ideoligion is
        /// ~90 KB, which is over the single-packet cap).
        /// </summary>
        public const byte IdIdeoRequest = 51;

        /// <summary>
        /// 52. Map owner -> viewers, 60 Hz: where every spawned pawn stands on a map someone is
        /// looking at. Body is raw binary (int tile, int count, then 10 bytes a pawn:
        /// int originalThingId, short x, short z, byte rotation, byte flags) — JSON would cost more
        /// than the data at this rate. Sent Unreliable: a lost position is replaced 16 ms later.
        /// </summary>
        public const byte IdMirrorState = 52;

        /// <summary>
        /// 53. Map owner -> viewers, 0.5 s, only when something changed: terrain rewrites and
        /// buildings that appeared or went away. Raw binary as well (see MirrorStream).
        /// </summary>
        public const byte IdMirrorDelta = 53;

        /// <summary>
        /// 54. Client -> host: "tell me every player settlement you have on file". Answered with a
        /// run of ordinary IdSettlementAdded packets, one per settlement, so the receiver needs no
        /// new handler and the existing one is already idempotent. Exists because a client that was
        /// mid-world-load when the host landed silently dropped that single broadcast and then had
        /// no way to ever learn about it (the world snapshot is only sent once, at join).
        /// </summary>
        public const byte IdSettlementListRequest = 54;

        /// <summary>
        /// 55. Host -> the one peer that asked on 54: the display name of every player faction, sent
        /// right after the run of IdSettlementAdded answers and on the same reliable-ordered channel.
        /// Order matters: the settlement answers first make the receiver create its stand-in factions
        /// (EnsureOtherPlayerFaction), so the names that follow actually have something to land on —
        /// FactionRename.Apply silently does nothing when the loadID is not in the faction manager yet.
        /// </summary>
        public const byte IdFactionNameList = 55;

        /// <summary>
        /// 56. Troop command for pawns standing on someone else's map.
        /// Requester (A) -> host -> map owner (B). The real pawns live on B, so only B can give them
        /// jobs; A only draws a mirror and cannot compute anything. Kind is "home" or "retreat".
        /// Phase is "" for the request and "ack" for the owner's confirmation, which is broadcast so
        /// every end (including the requester) learns the order actually landed.
        /// </summary>
        public const byte IdTroopCommand = 56;

        /// <summary>
        /// 收件端对回程包 / 跑回来的人的回执。图主端发完先不删本地那份，收到这条才删。
        /// 发送方按 RefId（label）认，不按 revision —— 重发会换 revision。
        /// 见 DeliveryAck。ToFactionId 是收件方，其他人收到直接丢。
        /// </summary>
        public const byte IdDeliveryAck = 57;

        /// <summary>
        /// 58. 观看方 -> 主机 -> 图主：这块地的图我不看了，别再往我这边发。
        /// 之前没有这条，图主只知道"有人要看"，不知道"人走了"，于是一个人离开之后
        /// 60 Hz 位置流还会一直发下去（发到一个已经不看这张图的进程）。
        /// </summary>
        public const byte IdMirrorUnwatch = 58;

        // ---- 远程协作（A 进 B 的图，看得一样、还能干活）------------------------------------
        // 地基规则：谁的地图谁计算。A 端只发"想干什么"，蓝图只有图主能放、小人只有图主能驱动。

        /// <summary>
        /// 59. 访问方(A) -> 主机 -> 图主(B)：想在对方的图上下一张建造/拆除单。
        /// 蓝图由 B 用原版接口放下，并挂上 A 的派系 —— 原版建造工作本来就会比派系，
        /// B 的人不会去建 A 的单，这一条不用我们自己发明标记。
        /// OrderId 是发起方自己编的号，用来把回执对回本地那个"待确认"的框。
        /// </summary>
        public const byte IdRemoteBuildRequest = 59;

        /// <summary>
        /// 60. 图主 -> 主机 -> 发起方：单子成没成。失败带 Reason（原版口径：材料不够格子被占等）。
        /// </summary>
        public const byte IdRemoteBuildResult = 60;

        /// <summary>
        /// 61. 图主 -> all：这块地的两个协作开关。跨指令协作 = 访问方的人可以接图主的单、也能干
        /// 图上没主的活；物资共用 = 访问方用图主的材料不扣好感。两个都只在访客模式下生效，
        /// 进攻模式一律不看（那是抢，不是借）。默认都关。
        /// </summary>
        public const byte IdCollabSettings = 61;

        /// <summary>
        /// 62. 观看方 -> 图主：把这个人身上有什么告诉我（伤势、装备、物资、当前在干什么）。
        /// 状态流只有位置和几个布尔，装不下这些；面板是按需查的，不是每帧推的。
        /// </summary>
        public const byte IdPawnDetailRequest = 62;

        /// <summary>63. 图主 -> 问的那个观看方：一份人话详情。</summary>
        public const byte IdPawnDetail = 63;

        /// <summary>
        /// 64. 图主 -> all：访问方从我这块地上取走了多少材料，好感掉了几点。
        /// 一条汇总，不逐份刷屏。
        /// </summary>
        public const byte IdMaterialUse = 64;

        /// <summary>
        /// 65. 访问方 -> 主机 -> 图主：我的人全死了或者撤走了，把我在这块地上剩下的单撤掉，
        /// 材料退回原处。
        /// </summary>
        public const byte IdRemoteOrderCancel = 65;

        /// <summary>
        /// 66. 访问方 -> 主机 -> 图主：对自己人的一条操作命令。
        /// 镜像图上不跑小人，玩家点的每一下都要变成一条命令送到图主那边执行。
        /// Kind: "move"（走到格子）| "attack"（打某个东西）| "draft" | "undraft" | "ability"（放技能）。
        /// 这条覆盖的是"移动、征召、攻击、技能"，和 59 的建造是两条独立的链。
        /// </summary>
        public const byte IdPawnOrder = 66;

        /// <summary>
        /// 67. 访问方 -> 主机 -> 图主：在图主的地图上加/删一个标记（designation）。
        /// 原版玩家的操作分两套：job 是"现在让这个小人去干"，designation 是"在这格/这个东西上
        /// 打个标记，谁有空谁去干"。框选砍伐、采矿、狩猎、收获、拆除、种植、禁止通行全是后者。
        /// 只转 job 不转 designation，表现就是"单个右键能做，框选全不动"。
        /// </summary>
        public const byte IdDesignationSync = 67;

        /// <summary>
        /// 68. 访问方 -> 主机 -> 图主：改自己人身上的设置。
        /// 工作优先级、日程、着装方案、药物政策、名字都在这一类 —— 它们不是"让他去干什么"，
        /// 而是"他以后按什么原则干活"，改的必须是图主端那个真人，镜像上改的副本没人算。
        /// </summary>
        public const byte IdPawnConfigSync = 68;

        /// <summary>
        /// 69. 图主 -> 看这张图的人：一批标记的增量（回显）。
        /// 为什么必须成批：A 一次框选两千格砍伐，逐条回显就是两千个可靠有序小包，
        /// 全部挤在同一帧发，主机会卡一下、链路上也是一堆 40 字节的头。
        /// 这条只带"哪个 def、哪些 thing、哪些格子"，一条顶两千条。
        /// </summary>
        public const byte IdDesignationBatch = 69;

        /// <summary>
        /// 70. 图主 -> 主机 -> 访问方的派系：他的人从这张图上撤完了，但有几个没回来 ——
        /// 一句人话说明谁死了、谁被关起来了。用户 2026-12-04 定：撤图时各发一句，只报这两档。
        /// </summary>
        public const byte IdEscapedReport = 70;

        /// <summary>
        /// 71. 访问方 -> 主机 -> 图主：镜像图上用上帝模式"直接生成成品"，请图主在自己的真图上
        /// 同一格造一个。蓝图那条链是 59（RemoteBuild，钩 GenConstruct.PlaceBlueprintForBuild），
        /// 而 DevMode 的 GenSpawn.Spawn / ThingMaker.MakeThing 根本不经过蓝图，所以必须单独一条。
        /// 本地不生成：生成出来的东西图主那边没有，等于画一张假图给玩家看。
        /// </summary>
        public const byte IdGodModeSpawn = 71;

        /// <summary>
        /// 72. 图主 -> 主机 -> 请求方：这次进图我接不了，原因写在这里。
        /// 之前拒绝只在自己日志里打一行 REJECTED，请求方什么都不知道，只能干等 30 秒，
        /// 等满了还会被交接超时把整支远行队删掉（2026-12-05 23:12 就是这么灭的局）。
        /// Reason 直接给玩家看，所以写人话。
        /// </summary>
        public const byte IdMapEnterRejected = 72;

        /// <summary>
        /// 73. 请求方 -> 主机 -> 图主：请把这次落在你图上的那批人删掉，我不进了。
        /// 顺序是"先交人、后取图"，所以图没到手时人已经在对面的图上活着；光把本地远行队
        /// 留下会变成一人两份。这条是撤回那一半。
        /// </summary>
        public const byte IdMapEnterAbort = 73;

        /// <summary>
        /// 74. 图主 -> 观看方：伤病明细增量（新增/移除/严重度变化）。走可靠通道，只发变化。
        /// 用户 2026-12-06 的要求：伤口、部位、严重度、治疗进度、疾病、成瘾戒断必须一一对应。
        /// </summary>
        public const byte IdPawnHealth = 74;

        /// <summary>
        /// 75. 图主 -> 观看方：心情值 + 心情影响原因 + 精神崩溃类型。1 秒一次，可靠。
        /// </summary>
        public const byte IdPawnMood = 75;

        /// <summary>76. 图主 -> 观看方：社交意见（只发本图可见的人之间）。2 秒一次。</summary>
        public const byte IdPawnSocial = 76;

        /// <summary>77. 图主 -> 观看方：当前在干什么（job）+ 进度。500 ms，可靠，只在变化时发全量。</summary>
        public const byte IdPawnJob = 77;

        /// <summary>
        /// 78. 图主 -> 观看方：地图层增量（植物生长、污渍、天气、温度、堆叠数、施工进度）。
        /// 500 ms 一次，可靠，只发变化。
        /// </summary>
        public const byte IdMapExtraDelta = 78;

        // ---- 在别人地图上下命令：区域 / 清单 / 禁用 / 门 / 计划（2026-12-09）-------------------
        //
        // 这五样原先一条都没同步：在镜像图上点，界面上真的变了，但那是镜像端自己画的，
        // 图主那边什么都没有，下一次整图刷新就抹掉。五条链的口径完全一样，只有负载不同：
        //
        //   发起方(在看镜像) --79/80/81/82/83(Phase="")--> 主机(核身份 + 盖章) --> 图主
        //   图主落地 --> 同一号 Phase="echo" --> 主机(按观看名单转发) --> 观看方落到镜像上
        //
        // 为什么不给回显单开号：DesignationSync 当初给回显单开 69 是因为一次框选两千格要攒批，
        // 逐条发会把链路挤满。这里每条消息本身就带格子数组（一批一条），攒批在发送侧做，
        // 所以"请求"和"回显"是同一种负载、同一个号，用 Phase 分开就够（TroopCommand 先例：
        // 56 号用 Phase 承载 request/ack/intent 三种语义）。

        /// <summary>
        /// 79. 区域（Zone）：新建 / 扩格 / 删格 / 删整个区 / 种植区种什么 / 储存区筛选与优先级。
        /// Kind: "add" | "remove" | "config"。Phase: "" 请求，"echo" 图主落地后的回显。
        /// </summary>
        public const byte IdZoneSync = 79;

        /// <summary>
        /// 80. 工作台清单（Bill）：新增 / 删除 / 暂停 / 改数量 / 改重复模式。
        /// Kind: "add" | "delete" | "update"。Phase 同上。
        /// </summary>
        public const byte IdBillSync = 80;

        /// <summary>
        /// 81. 禁用 / 允许（forbid）：单个物品和框选一批合成一条（ThingIds 数组）。Phase 同上。
        /// </summary>
        public const byte IdForbidSync = 81;

        /// <summary>82. 门「保持开启」（Building_Door.holdOpenInt）的开关。Phase 同上。</summary>
        public const byte IdDoorHold = 82;

        /// <summary>
        /// 83. 计划（Plan）：新建 / 扩格 / 删格 / 删整个计划 / 改颜色。Phase 同上。
        /// </summary>
        public const byte IdPlanSync = 83;





        private static readonly JsonSerializerOptions Options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        public static byte[] Pack<T>(byte id, T message)
        {
            byte[] body = JsonSerializer.SerializeToUtf8Bytes(message, Options);
            return Pack(id, body);
        }

        public static byte[] Pack(byte id, byte[] body)
        {
            byte[] packet = new byte[body.Length + 1];
            packet[0] = id;
            Buffer.BlockCopy(body, 0, packet, 1, body.Length);
            return packet;
        }

        public static bool TryUnpack(byte[] packet, out byte id, out byte[] body)
        {
            id = 0;
            body = null;
            if (packet == null || packet.Length < 1)
            {
                return false;
            }
            id = packet[0];
            body = new byte[packet.Length - 1];
            Buffer.BlockCopy(packet, 1, body, 0, body.Length);
            return true;
        }

        public static T Read<T>(byte[] body)
        {
            return JsonSerializer.Deserialize<T>(body, Options);
        }
    }

    /// <summary>First message on a connection: protocol version, mod fingerprint, world seed.</summary>
    public sealed class Handshake
    {
        public int ProtoVersion { get; set; }
        public string ModHash { get; set; } = "";

        /// <summary>Client world seed, empty when the client has no world (M2 join).</summary>
        public string Seed { get; set; } = "";

        /// <summary>Player-facing name, used by the host to name the client's player faction.</summary>
        public string Name { get; set; } = "";
    }

    /// <summary>Server answer to <see cref="Handshake"/>; Ok=false carries Reason.</summary>
    public sealed class HandshakeAck
    {
        public bool Ok { get; set; }
        public int ProtoVersion { get; set; }

        /// <summary>Human-readable detail; empty when Ok.</summary>
        public string Reason { get; set; } = "";

        /// <summary>Rejection category: "" | "proto" | "mod" | "world" | "full" | "key".</summary>
        public string ReasonCode { get; set; } = "";

        /// <summary>Host world seed; empty until a world exists (T3/T4).</summary>
        public string Seed { get; set; } = "";

        /// <summary>M2 world fields; empty/0 in M1 transports.</summary>
        public string WorldHash { get; set; } = "";

        public long ClockT0 { get; set; }

        /// <summary>True when the host is in a game and can serve a world snapshot.</summary>
        public bool HasWorld { get; set; }
        /// <summary>Host setting: when false the client must not send daily ledger snapshots.</summary>
        public bool LedgerEnabled { get; set; } = true;
        public string MatchId { get; set; } = "";
    }

    /// <summary>One ping; ClientTicks is echoed by the server so the client can compute RTT.</summary>
    public sealed class Ping
    {
        public int Seq { get; set; }
        public long ClientTicks { get; set; }
    }

    /// <summary>Server reply to <see cref="Ping"/>; ClientTicks echoes the ping value.</summary>
    public sealed class Pong
    {
        public int Seq { get; set; }
        public long ClientTicks { get; set; }
        public long ServerTicks { get; set; }
    }

    /// <summary>client → host: "I have no world, send me yours" (after an ok handshake ack).</summary>
    public sealed class WorldRequest
    {
    }

    /// <summary>
    /// host → client: header for the world transfer. TotalBytes is the uncompressed .rws size,
    /// Sha256 is the hex digest of the gzipped stream that the chunks concatenate to.
    /// </summary>
    public sealed class WorldDataStart
    {
        public bool Ok { get; set; }
        public string Reason { get; set; } = "";
        public long TotalBytes { get; set; }
        public long GzipBytes { get; set; }
        public string Sha256 { get; set; } = "";
        public int ChunkBytes { get; set; }
        public int ChunkCount { get; set; }
        // Identity manifest: the client must see the same values after loading, otherwise
        // "load finished" is not evidence that the host's world arrived.
        public string Seed { get; set; } = "";
        public string WorldHash { get; set; } = "";
        public int MapCount { get; set; }
        public int FactionCount { get; set; }
        // Save-varying counts: compared with a tolerance because the host keeps simulating
        // during the download/load window.
        public int ObjectsCount { get; set; }
        public int PawnsCount { get; set; }
    }

    /// <summary>host → client: one 32 KiB slice of the gzipped save, base64 inside the JSON body.</summary>
    public sealed class WorldDataChunk
    {
        public int Index { get; set; }
        public byte[] Data { get; set; }
    }

    /// <summary>client → host: continuity ack; NextIndex is the first chunk not yet received.</summary>
    public sealed class WorldDataAck
    {
        public int NextIndex { get; set; }
    }

    /// <summary>client → host: final verdict after verifying/loading the received save.</summary>
    public sealed class WorldDataDone
    {
        public bool Ok { get; set; }
        public string Reason { get; set; } = "";
        public long LoadMs { get; set; }
        public int MapCount { get; set; }
    }

    /// <summary>host → client: authoritative accumulated world time; client never derives it locally.</summary>
    public sealed class WorldClock
    {
        public long WorldTimeMs { get; set; }
        public float Speed { get; set; }
        public bool Paused { get; set; }
        public long SentAtMs { get; set; }
        public long HostTicksAbs { get; set; }

        /// <summary>
        /// Host <c>TickManager.TicksGame</c> at the same instant as <see cref="HostTicksAbs"/>.
        /// -1 = not carried (peer built before 2026-12-08). The clock-skew probe needs the game axis
        /// directly: a receiver must not subtract its own gameStartAbsTick from someone else's TicksAbs.
        /// </summary>
        public int HostTicks { get; set; } = -1;
    }

    /// <summary>Client asks the host to resend its clock immediately (no payload).</summary>
    public sealed class ClockResync
    {
        /// <summary>
        /// Client's own view of the host <c>TicksGame</c> when asking (-1 = unknown). Diagnostic only:
        /// the host logs how far off the asker is before answering; it changes no behaviour.
        /// </summary>
        public int HostTicks { get; set; } = -1;
    }

    /// <summary>Player faction roster entry; List=true means this is a full roster broadcast.</summary>
    public sealed class PlayerFaction
    {
        public int FactionId { get; set; }
        public string Name { get; set; } = "";
        public string PlayerName { get; set; } = "";
        public string Def { get; set; } = "";
        public string Color { get; set; } = "";
        public string Kind { get; set; } = "";
        public bool List { get; set; }
    }

    /// <summary>client → host: header of one colony ledger snapshot (one per game day).</summary>
    public sealed class LedgerStart
    {
        public string Colony { get; set; } = "";
        public int FactionId { get; set; }
        public int Day { get; set; }
        public long TotalBytes { get; set; }
        public string Sha256 { get; set; } = "";
        public string PrevHash { get; set; } = "";
        public int ChunkCount { get; set; }
        public int ChunkBytes { get; set; }
    }

    /// <summary>client → host: one 24KB slice of a colony ledger snapshot (JSON bytes).</summary>
    public sealed class LedgerChunk
    {
        public int Index { get; set; }
        public byte[] Data { get; set; }
    }

    /// <summary>client → host: this client finished landing; the host should create this settlement.</summary>
    public sealed class LandingReport
    {
        public int FactionId { get; set; }
        public int TileId { get; set; }
        public string Name { get; set; } = "";
        public string PlayerName { get; set; } = "";
        public int MapSize { get; set; }
        public int PawnCount { get; set; }
    }

    /// <summary>host → other clients: a remote player landed here; add the same settlement locally.</summary>
    public sealed class SettlementAdded
    {
        public int FactionId { get; set; }
        public int TileId { get; set; }
        public string Name { get; set; } = "";
        public string PlayerName { get; set; } = "";
        public int MapSize { get; set; }
    }

    /// <summary>client → host: send me the whole player-settlement table (answered with IdSettlementAdded).</summary>
    public sealed class SettlementListRequest
    {
        public int FactionId { get; set; }
    }

    /// <summary>One player faction's display name.</summary>
    public sealed class FactionNameEntry
    {
        public int FactionId { get; set; }
        public string Name { get; set; } = "";
    }

    /// <summary>host → the asking client: every player faction's current name (id 55).</summary>
    public sealed class FactionNameList
    {
        public FactionNameEntry[] Entries { get; set; }
    }

    /// <summary>A → host → map owner: "my troops on your map go home / retreat" (id 56).</summary>
    public sealed class TroopCommandMessage
    {
        public int TileId { get; set; }
        public int FactionId { get; set; }

        /// <summary>"home" (visitors, walk) or "retreat" (attackers, sprint).</summary>
        public string Kind { get; set; } = "";

        /// <summary>
        /// ""    = the request itself;
        /// "ack" = the map owner confirming it is executing (Pawns filled in);
        /// "intentq" = the requester asking the map owner "how did I come in here?";
        /// "intent" = the map owner answering that question in <see cref="Intent"/>.
        /// The two intent values reuse this message number on purpose: the dispatch, the relay and
        /// the trust path already exist here, so no new message id and no new handler are needed.
        /// </summary>
        public string Phase { get; set; } = "";

        /// <summary>How many pawns the order actually reached, filled in on the ack.</summary>
        public int Pawns { get; set; }

        /// <summary>
        /// Only meaningful when Phase == "intent": "visit" or "attack" — how this faction entered
        /// the map at TileId, as recorded by the map owner itself (MapEnter).
        /// Optional field, added 2026-12-08:
        ///   new reader + old packet  -> property is missing -> null -> treated as "unknown", the
        ///                               caller falls back to "home" exactly like before;
        ///   old reader + new packet  -> System.Text.Json skips members it does not know
        ///                               (default UnmappedMemberHandling), so an old build reads the
        ///                               packet unchanged and simply ignores the intent;
        ///   null / "" both mean "the owner does not know either", never "visit" by itself.
        /// </summary>
        public string Intent { get; set; } = "";
    }

    /// <summary>client → host: the player asked for a different time speed / pause / resume.</summary>
    public sealed class TimeControl
    {
        public int Kind { get; set; }   // 0 = speed, 1 = pause, 2 = resume
        public int Speed { get; set; }  // TimeSpeed value when Kind == 0
        public bool Auto { get; set; }  // true when the request came from an automatic (letter) pause
        public string PlayerName { get; set; } = "";

        /// <summary>
        /// Sender's current view of the host <c>TicksGame</c> (-1 = unknown). Filled from
        /// TimeSync.HostGameTicks() so the host can log how stale a client's clock view is.
        /// Diagnostic only; it never moves the host clock.
        /// </summary>
        public int HostTicks { get; set; } = -1;
    }

    /// <summary>host → all: the authoritative time state.</summary>
    public sealed class TimeState
    {
        public int Speed { get; set; }
        public bool Paused { get; set; }
        public bool Auto { get; set; }
        public long PauseEndsAtMs { get; set; }
        public long CooldownUntilMs { get; set; }

        /// <summary>
        /// Host <c>TickManager.TicksGame</c> at send time (-1 = not carried). The client's clock-skew
        /// probe subtracts it from its own TicksGame after one-way delay compensation; nothing else
        /// may treat it as a time source (the authoritative clock axis stays HostTicksAbs in id 10).
        /// </summary>
        public int HostTicks { get; set; } = -1;
    }

    /// <summary>host → all: a speed-up vote is open (State 0) or closed (1 passed, 2 failed).</summary>
    public sealed class TimeVote
    {
        public int VoteId { get; set; }
        public int TargetSpeed { get; set; }
        public long DeadlineMs { get; set; }
        public string Initiator { get; set; } = "";
        public int Total { get; set; }
        public int Yes { get; set; }
        public int State { get; set; }
    }

    /// <summary>client → host: this player's answer to an open vote.</summary>
    public sealed class TimeVoteAck
    {
        public int VoteId { get; set; }
        public bool Yes { get; set; }
    }


    /// <summary>host -> all: another player's link dropped. FactionId is filled by the host.</summary>
    public sealed class PeerLeft
    {
        public string Name { get; set; } = "";
        public int FactionId { get; set; }
    }

    /// <summary>client -> host / host -> all: a player renamed their faction.</summary>
    public sealed class FactionRenamePacket
    {
        public int FactionId { get; set; }
        public string Name { get; set; } = "";
    }

    /// <summary>
    /// owner -> everyone: the route of a caravan this side owns. DepartedTick / ArriveTick /
    /// StepTicks are all on the host clock axis (host fills TicksAbs, client fills HostTicksNow).
    /// StepTicks is computed by the owner only; receivers must use the value as-is.
    /// </summary>
    public sealed class CaravanRoute
    {
        public int FactionId { get; set; }
        public string Label { get; set; } = "";

        /// <summary>Tile ids, start first, destination last.</summary>
        public int[] Path { get; set; } = Array.Empty<int>();

        /// <summary>
        /// Absolute tick at which the caravan enters each node of <see cref="Path"/>; index 0 is the
        /// departure tick. Computed ONCE by the owner with
        /// <c>Caravan_PathFollower.CostToMove</c> — which multiplies the party's TicksPerMove by the
        /// target tile's movement difficulty and the road multiplier — then never recomputed.
        /// The receiver only looks values up here; it must not derive its own times.
        /// </summary>
        public long[] NodeTicks { get; set; } = Array.Empty<long>();

        /// <summary>
        /// &gt;= 0 means "this route is a frozen snapshot, not a trip": the caravan sits at this
        /// fraction of <see cref="Path"/> and stays there, whatever the clock says. It is how a
        /// caravan whose owner went offline is drawn exactly where it stopped — the real caravan
        /// stops too, so nothing has to be predicted while the owner is away. A live route arriving
        /// later carries -1 and motion resumes.
        /// </summary>
        public float HoldPct { get; set; } = -1f;

        public long DepartedTick { get; set; }
        public long ArriveTick { get; set; }
        public int StepTicks { get; set; }
    }

    /// <summary>owner -> everyone: the owner really entered this node at this tick (check only).</summary>
    public sealed class CaravanNode
    {
        public int FactionId { get; set; }
        public string Label { get; set; } = "";
        public int NodeIndex { get; set; }
        public int TileId { get; set; }
        public long Tick { get; set; }
    }

    /// <summary>owner -> everyone: the caravan is gone (arrived / disbanded / destroyed).</summary>
    public sealed class CaravanArrive
    {
        public int FactionId { get; set; }
        public string Label { get; set; } = "";
    }

    /// <summary>host -> all: this caravan was a ghost (its owner re-landed and no longer owns it).
    /// Receivers drop the mirror without waiting for an arrival.</summary>
    public sealed class CaravanDrop
    {
        public int FactionId { get; set; }
        public string Label { get; set; } = "";
    }
}
namespace PeaceOrWar.Net
{
    /// <summary>host -> all: a player's faction is back (handshake accepted). Third person on purpose.</summary>
    public sealed class PeerBack
    {
        public int FactionId { get; set; }
        public int TileId { get; set; }
        public string Name { get; set; } = "";
    }

    /// <summary>client -> host: is this faction online? Asked right before an attack is started.</summary>
    public sealed class FactionStateQuery
    {
        public int FactionId { get; set; }
        public int Seq { get; set; }
    }

    /// <summary>host -> client: authoritative answer to <see cref="FactionStateQuery"/>.</summary>
    public sealed class FactionStateReply
    {
        public int FactionId { get; set; }
        public bool Online { get; set; }
        public int Seq { get; set; }
    }

    /// <summary>client -> host: this side pressed "declare war" on the target faction.</summary>
    public sealed class WarRequest
    {
        public int TargetFactionId { get; set; }
    }

    /// <summary>host -> all: war accepted; every end writes both goodwill values to -100.</summary>
    public sealed class WarDeclared
    {
        public int A { get; set; }
        public int B { get; set; }
    }

    /// <summary>
    /// client -> host -> everyone: this side's caravan reached a settlement owned by another
    /// player. The owner of that tile answers by shipping the map (Kind=="map"); the requester
    /// answers by shipping the caravan as troops (Kind=="troops"). Intent is "attack" or "visit"
    /// and only changes what the receiving side does with goodwill — the chain is the same one.
    /// </summary>
    public sealed class MapEnterRequest
    {
        public int RequesterFactionId { get; set; }
        public int TargetFactionId { get; set; }
        public int TileId { get; set; }
        public string Intent { get; set; } = "";

        /// <summary>
        /// 主机转发时盖的章。只有主机在"自己校验完请求方身份、转发之前"才会填 true。
        /// 客户端持图时必须靠它放行：客户端手上没有"连接→派系"那张表
        /// （<see cref="PlayerFactionSync.PeerMayClaim"/> 在客户端永远是 false），
        /// 2026-12-05 22:34 就是因为这个把一整次进图请求拒掉了，进攻方看不见自己的部队。
        /// 0/false = 不是主机转发过来的（本机自己发的，或者旧版本发的）。
        /// </summary>
        public bool VerifiedByHost { get; set; }

        /// <summary>盖章那一刻主机自己的派系 id，供对端核对"这个章是不是主机盖的"。</summary>
        public int VerifiedHostFaction { get; set; }
    }

    /// <summary>
    /// 58. 观看方告诉自己这一端不再看某块地了，请图主停发。ViewerFactionId 是"谁不看了"，
    /// 主机转发时靠它定位；图主只删这个观看者，不碰别人。
    /// </summary>
    public sealed class MirrorUnwatch
    {
        public int TileId { get; set; } = -1;
        public int ViewerFactionId { get; set; }
    }

    /// <summary>
    /// 72. 图主 -> 主机 -> 请求方：这次进图接不了，原因给玩家看。
    /// 之前拒绝只在自己日志里打 REJECTED，请求方只能干等 30 秒，等满还会被交接超时
    /// 把整支远行队删掉（2026-12-05 23:12 就是这么灭的局）。
    /// </summary>
    public sealed class MapEnterRejected
    {
        public int TileId { get; set; } = -1;
        public int RequesterFactionId { get; set; }
        public int TargetFactionId { get; set; }
        /// <summary>直接显示给玩家的人话原因。</summary>
        public string Reason { get; set; } = "";
    }

    /// <summary>
    /// 73. 请求方 -> 主机 -> 图主：这次算了，请把落在我图上的那批人删掉。
    /// 因为顺序是"先交人、后取图"，图没到手时人已经在对面的图上活着；
    /// 只留本地远行队会变成一人两份，所以要对面把那一批撤掉。
    /// </summary>
    public sealed class MapEnterAbort
    {
        public int TileId { get; set; } = -1;
        public int RequesterFactionId { get; set; }
        public int TargetFactionId { get; set; }
        public string Reason { get; set; } = "";
    }

    /// <summary>
    /// 74. 伤病明细：每个"有变化的人"发一次**全量快照**（通常不超过十条），
    /// 观看端按 defName+部位+序号重建。不做逐条 diff —— 伤病列表本来就短，
    /// 全量比 diff 稳，出问题也好查。
    /// </summary>
    public sealed class PawnHealthSync
    {
        public int TileId { get; set; } = -1;
        public List<PawnHealthEntry> Pawns { get; set; } = new List<PawnHealthEntry>();
    }

    public sealed class PawnHealthEntry
    {
        public int PawnId { get; set; }
        public List<HediffWire> Hediffs { get; set; } = new List<HediffWire>();
    }

    /// <summary>一条伤病。Part 为空表示全身（没有具体部位）。</summary>
    public sealed class HediffWire
    {
        public string Def { get; set; } = "";
        public string Part { get; set; } = "";
        public float Severity { get; set; }
        /// <summary>已治疗：0 没治，1 治过。</summary>
        public bool Tended { get; set; }
        /// <summary>治疗失效还剩多少 tick（0 表示已失效或没治过）。</summary>
        public int TendTicksLeft { get; set; }
        /// <summary>同一个 def+部位 的第几个（原版允许同一个部位叠多条同类）。</summary>
        public int Ordinal { get; set; }
    }

    /// <summary>75. 心情 + 心情影响原因 + 精神崩溃。</summary>
    public sealed class PawnMoodSync
    {
        public int TileId { get; set; } = -1;
        public List<PawnMoodEntry> Pawns { get; set; } = new List<PawnMoodEntry>();
        public List<MentalWire> Mental { get; set; } = new List<MentalWire>();
    }

    public sealed class PawnMoodEntry
    {
        public int PawnId { get; set; }
        /// <summary>心情 0..255。</summary>
        public byte Mood { get; set; }
        /// <summary>每条原因的 defName，重复几次就是叠了几层。</summary>
        public List<string> Thoughts { get; set; } = new List<string>();
    }

    /// <summary>精神崩溃：State 为空字符串表示"这一条结束了"。</summary>
    public sealed class MentalWire
    {
        public int PawnId { get; set; }
        public string State { get; set; } = "";
    }

    /// <summary>76. 社交意见：只发本图可见的人之间。</summary>
    public sealed class PawnSocialSync
    {
        public int TileId { get; set; } = -1;
        public List<SocialPairWire> Pairs { get; set; } = new List<SocialPairWire>();
    }

    public sealed class SocialPairWire
    {
        public int A { get; set; }
        public int B { get; set; }
        /// <summary>A 对 B 的意见（原版 OpinionOf）。</summary>
        public int Opinion { get; set; }
    }

    /// <summary>77. 当前在干什么 + 进度。</summary>
    public sealed class PawnJobSync
    {
        public int TileId { get; set; } = -1;
        public List<PawnJobEntry> Pawns { get; set; } = new List<PawnJobEntry>();
    }

    public sealed class PawnJobEntry
    {
        public int PawnId { get; set; }
        /// <summary>job defName，空字符串表示"闲着没活"。</summary>
        public string Job { get; set; } = "";
        public int TargetId { get; set; }
        public short CellX { get; set; }
        public short CellZ { get; set; }
        /// <summary>进度 0..255（原版喂给进度条的那个值）。</summary>
        public byte Pct { get; set; }
    }

    /// <summary>78. 地图层增量：植物生长、污渍、天气、温度、堆叠数、施工进度。</summary>
    public sealed class MapExtraSync
    {
        public int TileId { get; set; } = -1;
        public string Weather { get; set; } = "";
        public float Temp { get; set; }
        public List<PlantWire> Plants { get; set; } = new List<PlantWire>();
        public List<FilthWire> Filth { get; set; } = new List<FilthWire>();
        public List<StackWire> Stacks { get; set; } = new List<StackWire>();
        public List<BuildWire> Builds { get; set; } = new List<BuildWire>();
        /// <summary>这一批污渍里要删掉的坐标（原版血迹会被清掉）。</summary>
        public List<int> FilthGone { get; set; } = new List<int>();
    }

    public sealed class PlantWire
    {
        public int Id { get; set; }
        /// <summary>生长 0..255。</summary>
        public byte Growth { get; set; }
    }

    public sealed class FilthWire
    {
        public string Def { get; set; } = "";
        public short X { get; set; }
        public short Z { get; set; }
    }

    public sealed class StackWire
    {
        public int Id { get; set; }
        public int Count { get; set; }
    }

    public sealed class BuildWire
    {
        public int Id { get; set; }
        /// <summary>施工进度 0..255。</summary>
        public byte Progress { get; set; }
    }

    /// <summary>map owner -> everyone: the troops arrived on my map at this tile.</summary>
    public sealed class TroopsLanded
    {
        public int TileId { get; set; } = -1;
        public int FactionId { get; set; }
        public int Spawned { get; set; }
        public int Failed { get; set; }
    }

    /// <summary>Newcomer -> host: send me the cultures of every player you have on file.</summary>
    public sealed class IdeoRequest
    {
        public int FactionId { get; set; }
    }
}

namespace PeaceOrWar.Net
{
    /// <summary>One pawn in a caravan manifest. Identity only; entities are generated on the far end.</summary>
    public sealed class ManifestPawn
    {
        public string First { get; set; } = "";
        public string Nick { get; set; } = "";
        public string Last { get; set; } = "";
        public string Kind { get; set; } = "";
        public string Gender { get; set; } = "";
        public float Age { get; set; }
        public string Xenotype { get; set; } = "";
        public string[] Traits { get; set; } = Array.Empty<string>();
        public string[] Skills { get; set; } = Array.Empty<string>();
        public string[] Equipment { get; set; } = Array.Empty<string>();
        public string[] Inventory { get; set; } = Array.Empty<string>();
        public string[] Hediffs { get; set; } = Array.Empty<string>();
        public float Health { get; set; } = 1f;
    }

    /// <summary>owner -> all: header of one caravan manifest (chunked JSON follows).</summary>
    public sealed class CaravanManifest
    {
        public int FactionId { get; set; }
        public string Label { get; set; } = "";
        public int Revision { get; set; }
        public int PawnCount { get; set; }
        public string Sha256 { get; set; } = "";
        public int Bytes { get; set; }
        public int Chunks { get; set; }

        /// <summary>
        /// What is inside the chunks: "pawns" (caravan roster JSON, the original cargo) or
        /// "map" (raw vanilla save fragment, see MapTransfer). Defaults to "pawns" so an
        /// older sender that never sets it keeps the original meaning.
        /// </summary>
        public string Kind { get; set; } = "pawns";

        /// <summary>
        /// For Kind=="troops": "visit" or "attack", copied from the enter request.
        /// The receiving map owner needs it because the troops packet arrives BEFORE the request
        /// (user's flow: troops first, map second), so at spawn time the owner has no other way to
        /// know whether these pawns came to visit or to fight. Used to attach the right lord.
        /// </summary>
        public string Intent { get; set; } = "";

        /// <summary>
        /// For Kind=="return": the faction that owns these pawns and should receive them.
        /// The manifest's own FactionId is the SENDER, which is the map owner — not the receiver.
        /// </summary>
        public int TargetFactionId { get; set; }

        /// <summary>For Kind=="return": why they came back ("home"/"retreat") plus who did not make it.</summary>
        public string Reason { get; set; } = "";

        /// <summary>
        /// For Kind=="map": the factions and ideos the fragment refers to, with the identity the
        /// sender saw, so the receiver can refuse a same-number-different-content silent mislink.
        /// Format: "F|loadID|defName|name;I|loadID|defName|name" (empty = sender could not tell).
        /// </summary>
        public string Refs { get; set; } = "";

        /// <summary>
        /// For Kind=="troops": the destination tile whose owner has to spawn these pawns.
        /// -1 means "no particular tile" (the old debug path), which keeps the previous landing
        /// behaviour. NOT 0: tile 0 is a legal planet tile and the client really does land there.
        /// </summary>
        public int Tile { get; set; } = -1;
    }

    /// <summary>owner -> all: one slice of the manifest JSON, base64 inside the packet.</summary>
    public sealed class CaravanManifestChunk
    {
        public int FactionId { get; set; }
        public string Label { get; set; } = "";
        public int Revision { get; set; }
        public int Index { get; set; }
        public byte[] Data { get; set; }
    }

    /// <summary>owner -> all: last slice sent; the receiver verifies the sha now.</summary>
    public sealed class CaravanManifestDone
    {
        public int FactionId { get; set; }
        public string Label { get; set; } = "";
        public int Revision { get; set; }
    }

    // ---- 远程协作 DTO ----------------------------------------------------------------
    // 这个文件不许出现 RimWorld/Verse 类型（NetTest 会把它链进普通控制台程序），
    // 所以这里全是基础类型；Def 用 defName 字符串传，由接收端自己 DefDatabase 查。

    /// <summary>访问方在图主的地上下的一张单。Kind: "build" | "deconstruct" | "cancel"。</summary>
    public sealed class RemoteBuildRequest
    {
        public int OrderId { get; set; }
        public int RequesterFactionId { get; set; }
        public int TargetFactionId { get; set; }

        /// <summary>哪块地。-1 = 没有指定地块，图主按"我唯一的地"处理。</summary>
        public int TileId { get; set; } = -1;

        public string Kind { get; set; } = "build";

        /// <summary>要建的 defName（Kind=="build" 时有效）。</summary>
        public string DefName { get; set; } = "";

        /// <summary>材质 defName，空 = 默认材质。</summary>
        public string StuffName { get; set; } = "";

        public int X { get; set; }
        public int Z { get; set; }
        public int Rot { get; set; }

        /// <summary>发起方的人话名字，图主写日志用。</summary>
        public string RequesterName { get; set; } = "";

        /// <summary>
        /// Kind=="install" 时：要装上去的那个打包物品（MinifiedThing）在图主端的原始 thingID。
        /// 家具、床、工作台这类东西不是"凭空造一个"，而是"把地上那个料件装到这儿"，
        /// 走的是 GenConstruct.PlaceBlueprintForInstall 而不是 PlaceBlueprintForBuild。
        /// </summary>
        public int SourceThingId { get; set; }
    }

    /// <summary>图主对一张单的回执。Ok=false 时 Reason 是人话（材料不够 / 格子被占 / 够不着）。</summary>
    public sealed class RemoteBuildResult
    {
        public int OrderId { get; set; }
        public bool Ok { get; set; }
        public string Reason { get; set; } = "";

        /// <summary>图主端那张蓝图（或要拆的东西）的 thingID；失败为 0。</summary>
        public int ThingId { get; set; }
    }

    /// <summary>
    /// 一个派系自己的两个协作态度（不是"一块地"的，也不是"图主"的）：
    ///
    ///   跨指令协作 —— 我愿意跟别人互换指令：别人能接我下的单，我也愿意接别人的单。
    ///   物资共用   —— 别人用我的材料不扣好感。
    ///
    /// 为什么改成按派系：成对规则要求"双方各自同意"，而 C 的勾只存在 C 自己的存档里。
    /// 按地块存的话，A 永远拿不到 C 那块地的设置，于是 3 人以上根本没法判断"双方都开了没有"。
    ///
    /// 兼容性（NetCodec 是 UTF-8 JSON，Options 没开 UnmappedMemberHandling.Disallow，
    /// 见本文件 NetCodec.Options）：只增字段。
    ///   · 老接收端读新包：factionId 被忽略，照旧按 ownerFactionId/tileId 落（老行为）。
    ///   · 新接收端读老包：factionId 缺省为 0 → 退回读 ownerFactionId（老版本里它就是发包人自己）。
    /// </summary>
    public sealed class CollabSettingsMessage
    {
        /// <summary>这份同意是谁的（发包人自称的派系 loadID）。接收端必须核对发包人就是这个派系。</summary>
        public int FactionId { get; set; }

        /// <summary>
        /// 旧字段，与 <see cref="FactionId"/> 同值。
        /// 保留的原因只有一个：Session.cs 里的中继校验与日志读的是这个名字
        /// （Session.cs:1776 的 PeerMayClaim、Session.cs:2206/2219 的转发），
        /// 而那个文件不在本次可改范围内。新代码一律读 FactionId。
        /// </summary>
        public int OwnerFactionId { get; set; }

        /// <summary>
        /// 旧字段：这块地的地块号。新代码**不**按它取值（按派系取），只留给老版本对端和日志。
        /// </summary>
        public int TileId { get; set; } = -1;

        /// <summary>这个派系自己勾了「跨指令协作」。</summary>
        public bool CrossOrderCollab { get; set; }

        /// <summary>这个派系自己勾了「物资共用」。</summary>
        public bool MaterialShare { get; set; }

        /// <summary>
        /// 主机转发前盖的章。为什么必须盖：客户端上没有"连接→派系"这张表（<see cref="PlayerFactionSync.AssignedFactions"/>
        /// 只在主机端填，见 PlayerFactionSync.cs:170/214），所以客户端上 PeerMayClaim 恒为 false。
        /// 不盖章的话，主机转发给其它客户端的同意值在客户端一律被拒 —— 成对判据里"对方那半"永远是 false，
        /// 三端以上等于没开。这与 DesignationSync / MapEnter 的"主机核对 + 盖章，客户端认章不认表"同一个口径。
        /// </summary>
        public bool VerifiedByHost { get; set; }
    }

    /// <summary>按需查一个人的详情。PawnId 是图主那边的原始 thingID（镜像端不用换算）。</summary>
    public sealed class PawnDetailRequest
    {
        public int PawnId { get; set; }
        public int TileId { get; set; } = -1;
    }

    /// <summary>一个人的详情，全是已经拼好的人话，接收端直接显示。</summary>
    public sealed class PawnDetail
    {
        public int PawnId { get; set; }
        public int TileId { get; set; } = -1;
        public string Name { get; set; } = "";

        /// <summary>0..1，1 是全血。</summary>
        public float HealthPct { get; set; }

        /// <summary>例：「左腿 12/25 流血中；右臂 已缺失」。</summary>
        public string Injuries { get; set; } = "";

        /// <summary>例：「突击步枪（良好）」。</summary>
        public string Equipment { get; set; } = "";

        /// <summary>例：「防弹背心、牛仔裤」。</summary>
        public string Apparel { get; set; } = "";

        /// <summary>例：「钢铁 x30、医药 x2」。</summary>
        public string Inventory { get; set; } = "";

        /// <summary>例：「正在建造 木墙」。</summary>
        public string CurrentJob { get; set; } = "";

        public bool Downed { get; set; }
        public bool Drafted { get; set; }
        public bool Dead { get; set; }
    }

    /// <summary>访问方从图主地上取走了多少材料。一条汇总，不逐份发。</summary>
    public sealed class MaterialUseMessage
    {
        public int ThiefFactionId { get; set; }
        public int OwnerFactionId { get; set; }

        /// <summary>取走了多少份（件）。</summary>
        public int Count { get; set; }

        /// <summary>这些材料的市场价值合计。</summary>
        public float Value { get; set; }

        /// <summary>实际扣掉的好感（已经是最终数，双向掉）。</summary>
        public int GoodwillDelta { get; set; }

        /// <summary>
        /// 主机转发前盖的章。为什么必须盖：客户端上没有"连接→派系"这张表（<see cref="PlayerFactionSync.AssignedFactions"/>
        /// 只在主机端填），所以客户端上 PeerMayClaim 恒为 false，主机转发过来的汇总会被整条拒掉 ——
        /// 图主是客户端时好感永远不扣、账永远不平。口径同 CollabSettingsMessage.VerifiedByHost。
        /// 主机自己收到盖了章的包是不可能的（它自己就是盖章的人），当成冒充丢掉。
        /// </summary>
        public bool VerifiedByHost { get; set; }
    }

    /// <summary>访问方撤走：把这块地上属于我的单全部撤掉，材料退回原处。</summary>
    public sealed class RemoteOrderCancel
    {
        public int RequesterFactionId { get; set; }
        public int TileId { get; set; } = -1;
    }

    /// <summary>
    /// 访问方对自己人的一条操作命令。执行永远发生在图主端（人只活在那边）。
    /// PawnId 一律是**图主端的原始 thingID**，不是镜像端重编号之后的号。
    /// </summary>
    public sealed class PawnOrder
    {
        /// <summary>
        /// "move" | "attack" | "draft" | "undraft" | "ability" | "job" | "fireatwill" | "dropweapon"
        /// | "shoot" | "cast"。
        /// （"job" 从一开始就是合法取值，只是这行注释以前漏写了 —— 见 Patch_MirrorOrderedJob 的 else 分支。）
        /// fireatwill / dropweapon 是 2026-12-09 加的两个：镜像 pawn 装上真装备之后，原版自己长出来的
        /// 「开火模式」toggle 和装备页里的「丢下」都需要落到图主的那个真 pawn 身上，理由见 PawnOrder.cs。
        /// shoot / cast 是 2026-12-10 加的两个（不占新消息号，还是这条 66）：
        ///   · shoot = 武器开火（原版 Verb）：DefName 是武器 defName，VerbIndex 是那把武器上第几条 verb；
        ///     图主端按它找回同一条 Verb，再走原版 Verb.OrderForceTarget。
        ///   · cast = 技能排队施法（原版 Ability.QueueCastingJob）：DefName 是 AbilityDef，
        ///     图主端用 Ability.GetJob 重建原版那条施法 job（带 verbToUse / ability，job 通用转发重建不出来）。
        ///     世界地图目标的那一支还是 cast，只是目标换成下面那三个 TargetTileId /
        ///     TargetTileLayerId / TargetWorldObjectId 字段（Farskip 这一类）。
        /// 老端读到不认识的 kind 会在 PawnOrderService.Execute 的 default 分支打一行 warn 丢弃，
        /// 不会崩；老端也不会发这两个 kind。
        /// </summary>
        public string Kind { get; set; } = "";

        public int PawnId { get; set; }
        public int TileId { get; set; } = -1;

        /// <summary>
        /// 谁下的这条命令。图主执行前会比对"这个人的派系是不是发起方"，
        /// 不一致就丢弃 —— 三方场景（A、B 同时进 C 的图）下，A 不能指挥 B 的人。
        /// 2026-12-06 加：之前这个类里根本没有"谁发的"，C 只认"从主机转来"。
        /// </summary>
        public int RequesterFactionId { get; set; }

        /// <summary>attack 的目标 thingID；0 = 没有。</summary>
        public int TargetId { get; set; }

        public int CellX { get; set; }
        public int CellZ { get; set; }

        /// <summary>ability 的 defName。</summary>
        public string DefName { get; set; } = "";

        /// <summary>JobTag 的枚举名（"Misc" / "DraftedOrder" / "Fieldwork" …）；空 = 老端没带，按 Misc。
        ///
        /// 为什么是字符串不是枚举：这个文件不许出现 RimWorld/Verse 类型（DTO 只带数据），
        /// 而且字符串对老端是"多出来的属性直接忽略"。图主端解析失败一律退回 JobTag.Misc。
        ///
        /// 透传的是原版 TryTakeOrderedJob 的 tag 参数（Verse.AI/Pawn_JobTracker.cs:889）：原版把它
        /// 记进 pawn.mindState.lastJobTag（:348-358），只影响"最后一份活是什么"，不影响行为。
        /// 以前这条链一直恒为 Misc —— QueueOrder 队列里的活全都记成 Misc。
        /// </summary>
        public string JobTagName { get; set; } = "";

        /// <summary>
        /// Kind == "shoot"：那条 verb 在图主那把武器 verbTracker.AllVerbs 里的下标；-1 = 不知道/没带。
        ///
        /// 为什么要下标：一把武器可能有不止一条 verb（近战 + 远程 / 多模式），只带武器 defName 的话
        /// 图主端只能猜主手那条。镜像端和图主端是同一个 def 造出来的装备，AllVerbs 顺序一致，
        /// 所以下标可比；下标越界或指向近战 verb 时图主端退回"第一把远程 verb"。
        /// 老端读不到这个字段拿到 -1，正好落进那条退回分支。
        /// </summary>
        public int VerbIndex { get; set; } = -1;

        // ---- Kind == "cast" 里"目标在世界地图上"的那一支 --------------------------------
        //
        // 原版只有一条世界图目标的路（Royalty 的 Farskip，`AbilityDef.targetWorldCell=true`；
        // 以及任何 mod 自己挂 targetWorldCell 的技能）：
        //   Command_Ability.ProcessInput:218-226 → Find.WorldTargeter.BeginTargeting(callback) →
        //   callback(GlobalTargetInfo t) → ability.ValidateGlobalTarget(t) → ability.QueueCastingJob(t)
        // 而 WorldTargeter.CurrentTargetUnderMouse:212-233 交出来的 GlobalTargetInfo **只有两种形状**：
        //   · 鼠标下有世界对象 → `new GlobalTargetInfo(WorldObject)`（点到自己的殖民地/商队就是它）
        //   · 否则报 `new GlobalTargetInfo(PlanetTile)`（空地块）
        // 所以上面那一组 LocalTargetInfo 字段（TargetId/CellX/CellZ/TargetBId/CellBX/CellBZ）
        // 一个字都用不上，另开这一组。**三个字段全是 -1 默认值 ⇒ 老端/本地目标那条路完全不受影响。**
        //
        // 判据：`TargetTileId >= 0 || TargetWorldObjectId > 0` ⇒ 这条 cast 的目标是世界地图上的东西。

        /// <summary>
        /// 世界目标的星球格（`PlanetTile.tileId`）；-1 = 不是世界目标。
        /// 为什么必须带：`GlobalTargetInfo.Tile` 对 WorldObject 形状是 `worldObject.Tile`，
        /// 对空地块形状就是它自己；`CompAbilityEffect_Farskip.Apply:96-100` 直接拿它写
        /// `caravan.Tile = target.Tile` / `CaravanMaker.MakeCaravan(..., target.Tile, ...)`。
        /// </summary>
        public int TargetTileId { get; set; } = -1;

        /// <summary>
        /// 世界目标所在的星球层（`PlanetLayer.LayerID`，取自 `GlobalTargetInfo.Tile.Layer.LayerID`）；
        /// -1 = 老端没带 ⇒ 图主端按 0（地表层，也就是 `new PlanetTile(tileId)` 的默认）还原。
        /// 为什么要带：这个版本是分层星球的（`PlanetTile(tileId, layerId)`，PlanetLayer.cs:131），
        /// 不带层号时同样一个 tileId 在别的层上会指到别的地形/别的格数，宁可多传一个 int。
        /// </summary>
        public int TargetTileLayerId { get; set; } = -1;

        /// <summary>
        /// 世界目标是 `WorldObject` 时它的 `WorldObject.ID`（`WorldObject.cs:15`，序列化在
        /// ExposeData:271 的 "ID" 里）；-1 = 不是世界对象（空地块形状），或对端拿不到 ID。
        ///
        /// **为什么必须有它**：`CompAbilityEffect_Farskip` 整条逻辑都挂在 `target.WorldObject` 上 ——
        /// Valid:182/189-205（`target.WorldObject is Caravan`）、CanApplyOn:208-215
        /// （`target.WorldObject is MapParent{Map:not null}`）、Apply:18（`(target.WorldObject as
        /// MapParent)?.Map`）、ShouldEnterMap:163-178。只发一个 tile 过去，图主端重建出来的
        /// GlobalTargetInfo 没有 WorldObject ⇒ `ShouldEnterMap` 假 ⇒ `Valid` 假 ⇒ 点了没反应。
        ///
        /// **跨端对齐的依据**：`Net\WorldSync.cs` 走的是"主机把整份 .rws（去掉 maps）发给访客、
        /// 访客直接加载"，所以两端的 `Find.WorldObjects.AllWorldObjects` 是同一份世界的同一批对象，
        /// `WorldObject.ID` 一一对应（ID 由 `WorldObjectMaker.cs:17` 的
        /// `Find.UniqueIDsManager.GetNextWorldObjectID()` 发号，跟着存档走）。
        /// </summary>
        public int TargetWorldObjectId { get; set; } = -1;

        /// <summary>true = 排到队列后面，false = 打断当前工作立刻干。</summary>
        public bool Queued { get; set; }

        /// <summary>
        /// Kind == "fireatwill" 的取值：true = 火力全开，false = 不开火。
        ///
        /// 单开一个字段、不借 Queued / TargetId 当布尔开关：Queued 的语义是"排到队列后面"，
        /// 借它用，下一个读 Queued 的人会以为这条命令要求排队。这条通道走 System.Text.Json
        /// （Messages.cs:329 SerializeToUtf8Bytes，不是定长二进制），只增字段两个方向都安全：
        /// 老接收端读到多出来的属性直接忽略，新接收端读到缺省值拿到 false。
        /// </summary>
        public bool On { get; set; }

        // ---- Kind == "job"：认不出专用类型的右键操作，按原版 JobDef 原样转过去 ----------
        // 覆盖强制工作（搬运、采矿、砍树、收获、拆除）、装备、进食、医疗等等。
        // 只带 def 名和两个目标，带额外参数的 job（比如搬运数量、指定 bill）第一版会退化成默认值。

        /// <summary>
        /// JobDef 的 defName。两个 kind 用它：
        ///   · Kind == "job"：要重建的那条 job 的 def（老用途，语义不变）。
        ///   · Kind == "attack"：2026-12-10 起也带这一位 = 镜像端**原本那条 job 的 def**
        ///     （"AttackMelee" / "AttackStatic"）。为什么：图主端以前只看"目标是不是 Pawn"
        ///     来猜该给 AttackMelee 还是 AttackStatic，拿近战打墙/树就被换成射击了 ——
        ///     带上 def 之后图主端按它严格映射，不用猜；**空串 = 老发送端，图主端退回老判据**。
        /// </summary>
        public string JobDefName { get; set; } = "";

        /// <summary>targetB 的 thingID；0 = 没有。</summary>
        public int TargetBId { get; set; }

        public int CellBX { get; set; }
        public int CellBZ { get; set; }
    }

    /// <summary>
    /// 一批标记的增量（回显）。A 一次框选两千格砍伐，逐条回显就是两千个可靠有序小包全挤在
    /// 同一帧里；合并成一条只带"哪个 def、哪些目标"。2000 个格号约 12 KB，远低于 64 KB 上限。
    /// </summary>
    public sealed class DesignationBatch
    {
        /// <summary>"add" | "remove"。</summary>
        public string Kind { get; set; } = "add";

        /// <summary>DesignationDef 的 defName。</summary>
        public string DefName { get; set; } = "";

        public int TileId { get; set; } = -1;

        /// <summary>目标是东西时：图主端的原始 thingID（看的人自己加重编号偏移）。</summary>
        public int[] ThingIds { get; set; }

        /// <summary>目标是格子时：map.cellIndices 的格号（两端地图尺寸一致，对端 IndexToCell 还原）。</summary>
        public int[] CellIndices { get; set; }

        public int BatchId { get; set; }

        /// <summary>
        /// 这批标记的附加颜色（ColorDef 的 defName）。只有"涂色"类标记（PaintBuilding / PaintFloor）
        /// 有；其余 def 一律 null，序列化时被 WhenWritingNull 直接省掉。
        ///
        /// 为什么必须跟着批走：Designation.colorDef 是原版字段（Verse\Designation.cs:15/50），
        /// 图主端 WorkGiver_PaintBuilding.cs:103 里写着"colorDef 为 null 就直接不派活"——
        /// 颜色丢了，标记在真图上就等于空转。而合并键要是只看 (tile, add, defName)，同一批里
        /// 两种颜色的涂色标记会被并成一条，只能整批按其中一种颜色落地。
        /// 兼容性：只增字段，老接收端忽略、新接收端读到 null 就按原版默认颜色处理。
        /// </summary>
        public string ColorDefName { get; set; }
    }

    /// <summary>
    /// 一个标记的加/删。目标要么是某个东西（砍这棵树、拆这个墙、猎这只鹿），
    /// 要么是一个格子（禁止通行、屋顶区域、种植区）。
    /// </summary>
    public sealed class DesignationSyncMessage
    {
        /// <summary>"add" | "remove"。</summary>
        public string Kind { get; set; } = "add";

        /// <summary>DesignationDef 的 defName。</summary>
        public string DefName { get; set; } = "";

        public int TileId { get; set; } = -1;

        /// <summary>目标 thingID；0 = 目标是格子。</summary>
        public int TargetThingId { get; set; }

        public int CellX { get; set; }
        public int CellZ { get; set; }

        /// <summary>
        /// 下这条标记的是哪个派系。图主用它记账"这条活归谁"，决定谁的人来干
        /// （用户口径：自己下的标记自己的人干，对方下的要开跨指令协作且不敌对）。
        /// 旧版对端不带这个值 → 0 → 按"图主自己的"处理。
        /// </summary>
        public int SenderFactionId { get; set; }

        /// <summary>批量操作时同批次共用一个 id，方便日志对账。</summary>
        public int BatchId { get; set; }

        /// <summary>
        /// 主机转发时盖的章。只有主机在**自己核对完发起方身份、准备转给图主之前**才填 true。
        ///
        /// 为什么必须加这个字段：PeerMayClaim 查的是 PlayerFactionSync.AssignedFactions，而那张表
        /// **只在主机端**被填（对端握手时由主机登记）。客户端手上没有它，于是 PeerMayClaim 在
        /// 客户端恒为 false。结果是"图主是客户端"时，主机转给它的每一条标记都在 Handle 开头被
        /// REJECTED —— 2026-12-09 00:02 的日志里就是这么坏的（10 条 HarvestPlant 全灭，
        /// Player.log:14819 起）。同款坑此前已在 TroopCommand.SenderTrusted（Net\TroopCommand.cs:437）
        /// 与 MapEnter.RequesterTrusted（Net\MapEnter.cs:475）各补过一次，这里是第三处。
        ///
        /// 兼容性：这是**只增不改**的可选字段。System.Text.Json 的两端行为是
        ///   · 老接收端读新包：Options 没开 UnmappedMemberHandling.Disallow（Net\Messages.cs:283），
        ///     未知属性直接忽略；
        ///   · 新接收端读老包：字段缺省 → false / 0，走"老版本主机"的兼容分支（照样放行，只报一次）。
        /// 所以混版本不会互相打死，只是新接收端会多一行 warning。
        /// 0/false = 不是主机转发过来的（本机自己发的，或者旧版本发的）。
        /// </summary>
        public bool VerifiedByHost { get; set; }

        /// <summary>盖章那一刻主机自己的派系 id，供对端核对"这个章是不是主机盖的"。</summary>
        public int VerifiedHostFaction { get; set; }

        /// <summary>
        /// 这条标记的附加颜色（ColorDef 的 defName）。原版 Designation 上有这个字段
        /// （Verse\Designation.cs:15/50），只有涂色类标记会填：Designator_PaintBuilding.cs:93 与
        /// Designator_PaintFloor.cs:65 都是 `new Designation(target, def, colorDef)`。
        ///
        /// 不带它的后果不是"颜色不对"而是"这条标记彻底没用"：图主端
        /// WorkGiver_PaintBuilding.cs:103 / WorkGiver_PaintFloor.cs:101 第一句就是
        /// `if (designation?.colorDef == null) return false;` —— 没人会来涂。
        /// 这里刻意**不按 defName 分支**：任何 def 只要 Designation 带了 colorDef 就带走，
        /// mod 自己做的涂色标记因此也自动覆盖。
        /// 其余 def 一律 null（WhenWritingNull 不占字节）。
        /// 兼容性：只增字段 —— 老接收端忽略它（按原版默认画），新接收端读老包读到 null 也一样。
        /// </summary>
        public string ColorDefName { get; set; }
    }

    /// <summary>
    /// 图主报告"你的人撤完了，但这几个没回来"。
    /// 只带一句话，不带尸体也不带物品（用户 2026-12-04 定）。
    /// </summary>
    public sealed class EscapedReport
    {
        public int TileId { get; set; } = -1;

        /// <summary>报告人（图主）的派系。</summary>
        public int FromFactionId { get; set; }

        /// <summary>收件人：这些人的所属派系。</summary>
        public int ToFactionId { get; set; }

        /// <summary>给人看的那一句，例如「Pheanox 没回来，原因：死了」。</summary>
        public string Text { get; set; } = "";
    }

    /// <summary>
    /// 镜像图上"直接生成成品"的一张单。全是基础类型 —— 这个文件不许出现 RimWorld/Verse 类型，
    /// Def 用 defName 字符串传，由接收端自己 DefDatabase 查（口径同 RemoteBuildRequest）。
    /// 一条消息只带一件东西：上帝模式一次点击就是一件，不需要成批。
    /// </summary>
    public sealed class GodModeSpawnMessage
    {
        /// <summary>发起方自编的号，只用来在日志里把"发了"和"造了"对上，不参与去重。</summary>
        public int SpawnId { get; set; }

        /// <summary>发起方派系。收包端做一次软校验，对不上只记一行不硬拒。</summary>
        public int RequesterFactionId { get; set; }

        /// <summary>这块地的主人。算不出来填 0，由主机广播、图主自己认领。</summary>
        public int TargetFactionId { get; set; }

        /// <summary>哪块地。-1 = 没有指定地块。</summary>
        public int TileId { get; set; } = -1;

        /// <summary>要造的 defName。</summary>
        public string DefName { get; set; } = "";

        /// <summary>材质 defName，空 = 默认材质（MadeFromStuff 的 def 用 def.defaultStuff 兜）。</summary>
        public string StuffName { get; set; } = "";

        public int X { get; set; }
        public int Z { get; set; }

        /// <summary>朝向 0..3（Rot4 的下标）。</summary>
        public int Rot { get; set; }

        /// <summary>生成物自带的派系，0 = 无派系（墙、岩石这类本来就没有）。</summary>
        public int FactionId { get; set; }

        /// <summary>物品堆叠数。造出来那一件原本是多少就报多少，免得"25 份饭"变成 1 份。</summary>
        public int StackCount { get; set; }

        /// <summary>原版 WipeMode 的整数值，接收端夹到 0..2，越界按 Vanish。</summary>
        public int WipeMode { get; set; }

        /// <summary>发起方的人话名字，图主写日志用。</summary>
        public string RequesterName { get; set; } = "";
    }

    /// <summary>
    /// 改自己人的设置。工作优先级用 int[] 传（下标是 WorkTypeDef.index，值是 0..4），
    /// 其余用字符串传（着装方案的 defName、药物政策的 defName、新名字）。
    /// </summary>
    public sealed class PawnConfigSyncMessage    {
        /// <summary>"work" | "schedule" | "outfit" | "drug" | "name"。</summary>
        public string Kind { get; set; } = "";

        public int PawnId { get; set; }
        public int TileId { get; set; } = -1;

        /// <summary>Kind=="work"：0=不做，1..4=优先级。长度按 WorkTypeDef 数对齐。</summary>
        public int[] Priorities { get; set; }

        /// <summary>Kind=="schedule"：24 个时段，每个是 TimeAssignmentDef 的 defName。</summary>
        public string[] Hours { get; set; }

        /// <summary>Kind=="outfit"/"drug"：对应方案的 defName。Kind=="name"：新名字。</summary>
        public string Data { get; set; } = "";
    }

    // ---- 在别人地图上下命令：79/80/81/82/83 的公共头 -------------------------------
    //
    // 五条链的"过主机"这一段**一模一样**（核身份 → 盖章 → 转发；图主认章不认表），
    // 所以抽一个接口 + 一个泛型 Route 出来，而不是抄五遍。
    // 抄五遍的下场是已知的：PeerMayClaim 用的「连接→派系」表只在主机端有，
    // 客户端恒为 false，这个坑已经在 TroopCommand(437)、MapEnter(475)、DesignationSync(307-410)
    // 各踩过一次；第五次不想再踩。
    //
    // 这个文件不许出现 RimWorld/Verse 类型（NetTest 把 Messages.cs 链进普通控制台程序），
    // 所以接口里只有基础类型。

    /// <summary>一条"按地块寻址、要过主机"的命令的公共头。</summary>
    public interface ITileCommand
    {
        /// <summary>哪块地。图主端靠它认出"这命令是给我这张图的"。</summary>
        int TileId { get; set; }

        /// <summary>发起方派系。主机端拿它核对"这条包是不是这个连接发的"。</summary>
        int SenderFactionId { get; set; }

        /// <summary>"" = 请求，"echo" = 图主落地之后的回显。</summary>
        string Phase { get; set; }

        /// <summary>
        /// 主机转发时盖的章。只有主机在"自己核对完请求方身份、转发之前"才填 true。
        /// 图主是客户端时它手上没有「连接→派系」那张表，只能认这个章。
        /// </summary>
        bool VerifiedByHost { get; set; }

        /// <summary>盖章那一刻主机自己的派系 id，供对端核对这个章是不是主机盖的。</summary>
        int VerifiedHostFaction { get; set; }
    }

    /// <summary>
    /// 79. 区域（Zone）的一条增量。
    ///
    /// **区域怎么定位**（Zone 的 ID 只在各自存档里唯一，跨端不可信）：
    ///   · Anchor：图主端的一个格号，改动之前属于这个区域的那一格。接收端先按格子找
    ///     （ZoneManager.ZoneAt），找到且类型/标签对得上就用它 —— 这条路不依赖任何 id；
    ///   · Label：找不到锚点时的退路。原版 ZoneManager.NewZoneName（Verse\ZoneManager.cs:83-95）
    ///     保证同一张图上 label 唯一，所以它天然是个稳定键；
    ///   · 两个都失效（玩家改了名 + 锚点那格刚好被别的区吃掉）→ 这一批丢掉并记一行 warning，
    ///     状态由下一次整图重传扳回来。这是**会漂**的那一档，写在这里而不是假装不会发生。
    /// </summary>
    public sealed class ZoneSyncMessage : ITileCommand
    {
        /// <summary>"add" | "remove" | "config"。</summary>
        public string Kind { get; set; } = "add";

        public string Phase { get; set; } = "";
        public int TileId { get; set; } = -1;

        /// <summary>
        /// Zone 具体子类的类型名（GetType().Name），例如 Zone_Stockpile / Zone_Growing / Zone_Fishing。
        /// 用类型名而不是 Def：Zone 是类不是 def，mod 新增的区域子类因此自动覆盖。
        /// </summary>
        public string ZoneType { get; set; } = "";

        /// <summary>zone.label。原版保证同图唯一，见 ZoneManager.NewZoneName。</summary>
        public string Label { get; set; } = "";

        /// <summary>改动前属于该区域的一格（map.cellIndices 的格号）。-1 = 没有锚点（新建区）。</summary>
        public int Anchor { get; set; } = -1;

        /// <summary>本次增/删的格号。Kind=="config" 时为 null。</summary>
        public int[] Cells { get; set; }

        // ---- Kind=="config"：种植区 / 储存区的配置 ----

        /// <summary>Zone_Growing：种什么（ThingDef defName）。空 = 不改。</summary>
        public string PlantDef { get; set; } = "";

        /// <summary>Zone_Stockpile：允许的 ThingDef defName 列表。null = 这一条不改筛选。</summary>
        public string[] FilterAllowed { get; set; }

        /// <summary>Zone_Stockpile：StoragePriority 的整数值。-1 = 不改。</summary>
        public int Priority { get; set; } = -1;

        // ---- 2026-12-09 追加：区域颜色 / 种植区开关 / 储存区高级筛选 --------------------
        //
        // 全部是"追加字段"，没有重排、没有改名、没有改类型。传输是 **UTF-8 JSON**
        // （见本文件 :22-25 与 :321-330，NetCodec.Pack 只在前头加 1 字节消息号），
        // 所以旧端读到不认识的键直接忽略（System.Text.Json 默认），新端读到旧包拿到下面的
        // 默认值。**不需要两端同时升级**。默认值一律表示"这一条不改这一项"。

        /// <summary>区域颜色（Verse.Zone.color 的 r）。-1 = 不改颜色。四路必须同时 &gt;= 0 才落。</summary>
        public float ColorR { get; set; } = -1f;

        public float ColorG { get; set; } = -1f;

        public float ColorB { get; set; } = -1f;

        public float ColorA { get; set; } = -1f;

        /// <summary>Zone_Growing.allowSow。-1 = 不改，0 = 关，1 = 开。</summary>
        public int AllowSow { get; set; } = -1;

        /// <summary>Zone_Growing.allowCut。-1 = 不改，0 = 关，1 = 开。</summary>
        public int AllowCut { get; set; } = -1;

        /// <summary>ThingFilter.AllowedHitPointsPercents.min（0..1）。-1 = 不改。</summary>
        public float HitPointsMin { get; set; } = -1f;

        /// <summary>ThingFilter.AllowedHitPointsPercents.max（0..1）。-1 = 不改。</summary>
        public float HitPointsMax { get; set; } = -1f;

        /// <summary>ThingFilter.AllowedQualityLevels.min（QualityCategory 的整数值）。-1 = 不改。</summary>
        public int QualityMin { get; set; } = -1;

        /// <summary>ThingFilter.AllowedQualityLevels.max（QualityCategory 的整数值）。-1 = 不改。</summary>
        public int QualityMax { get; set; } = -1;

        /// <summary>
        /// 被关掉的特殊过滤（SpecialThingFilterDef defName）。null = 这一条不改特殊过滤；
        /// 空数组 = 一个都没关（全放开）。只收 configurable 的那几项（原版 UI 只显示这些）。
        /// </summary>
        public string[] SpecialFiltersDisallowed { get; set; }

        public int SenderFactionId { get; set; }
        public int BatchId { get; set; }
        public bool VerifiedByHost { get; set; }
        public int VerifiedHostFaction { get; set; }
    }

    /// <summary>
    /// 80. 工作台清单（Bill）的一条变化。
    ///
    /// **哪张单**：(GiverThingId 图主端原始 thingID) + (Index 在 BillStack 里的位置) + (Recipe defName)。
    /// 落地时先按 Index 取，取到还要核对 recipe —— 对不上说明两端的清单已经错位，
    /// 那就退回"同 recipe 的第 N 个"再找一次。Bill.loadID 是私有的且各端自增，不能上链。
    /// </summary>
    public sealed class BillSyncMessage : ITileCommand
    {
        /// <summary>"add" | "delete" | "update"。</summary>
        public string Kind { get; set; } = "add";

        public string Phase { get; set; } = "";
        public int TileId { get; set; } = -1;

        /// <summary>工作台（IBillGiver 那个 Thing）在图主端的原始 thingID。</summary>
        public int GiverThingId { get; set; }

        /// <summary>工作台所在格号。thingID 找不到时的退路（镜像图重编号/重传后可能对不上）。</summary>
        public int GiverCell { get; set; } = -1;

        /// <summary>RecipeDef 的 defName。</summary>
        public string Recipe { get; set; } = "";

        /// <summary>这张单在 BillStack 里的下标（发起端视角）。图主端先按它取，取不到再按 recipe 找。</summary>
        public int Index { get; set; } = -1;

        /// <summary>BillRepeatModeDef 的 defName：Forever / RepeatCount / TargetCount。空 = 不改。</summary>
        public string RepeatMode { get; set; } = "";

        public int RepeatCount { get; set; }
        public int TargetCount { get; set; } = -1;
        public int UnpauseWhenYouHave { get; set; } = -1;
        public bool PauseWhenSatisfied { get; set; }
        public bool Paused { get; set; }
        public bool Suspended { get; set; }

        /// <summary>true 表示这条消息里带着"重复模式/数量/暂停"这些字段，图主端要照抄。</summary>
        public bool HasSettings { get; set; }

        public int SenderFactionId { get; set; }
        public int BatchId { get; set; }
        public bool VerifiedByHost { get; set; }
        public int VerifiedHostFaction { get; set; }
    }

    /// <summary>
    /// 81. 禁用 / 允许。框选一批框住的东西合成一条：ThingIds 是图主端的原始 thingID。
    /// 镜像图上的东西是重编过号的（MapMirror），发送端减 offset、接收端加 offset。
    /// </summary>
    public sealed class ForbidSyncMessage : ITileCommand
    {
        /// <summary>"forbid" | "unforbid"。</summary>
        public string Kind { get; set; } = "forbid";

        public string Phase { get; set; } = "";
        public int TileId { get; set; } = -1;

        public int[] ThingIds { get; set; }

        public int SenderFactionId { get; set; }
        public int BatchId { get; set; }
        public bool VerifiedByHost { get; set; }
        public int VerifiedHostFaction { get; set; }
    }

    /// <summary>
    /// 82. 门「保持开启」。注意这是 **holdOpenInt**（人工钉住不让关，Building_Door.cs:15），
    /// 不是 openInt（门此刻开没开，:13 —— 那一个已经由 MirrorStream 的位置/状态流在画）。
    /// 两者在 FreePassage 里是"与"的关系（:75-89），混起来会让门在别人屏幕上一直开着或一直关着。
    /// </summary>
    public sealed class DoorHoldMessage : ITileCommand
    {
        /// <summary>"set"。</summary>
        public string Kind { get; set; } = "set";

        public string Phase { get; set; } = "";
        public int TileId { get; set; } = -1;

        /// <summary>那扇门在图主端的原始 thingID。</summary>
        public int ThingId { get; set; }

        public bool HoldOpen { get; set; }

        public int SenderFactionId { get; set; }
        public int BatchId { get; set; }
        public bool VerifiedByHost { get; set; }
        public int VerifiedHostFaction { get; set; }
    }

    /// <summary>
    /// 83. 计划（Plan）的一条增量。定位口径与 <see cref="ZoneSyncMessage"/> 完全一致：
    /// 锚点格优先、label 兜底，因为 Plan.ID 同样只在各自存档里唯一（Verse\Plan.cs:16/148）。
    ///
    /// 注意 1.7 里 DesignationDefOf.Plan 只是存档兼容壳：新建计划根本不经过
    /// DesignationManager.AddDesignation，走的是 Designator_Plan_Add.PlanCells →
    /// new Plan(...) → PlanManager.RegisterPlan + Plan.AddCell。所以钩子必须挂在
    /// PlanManager / Plan 上，挂在标记系统上一条都收不到。
    /// </summary>
    public sealed class PlanSyncMessage : ITileCommand
    {
        /// <summary>"add" | "remove" | "color"。</summary>
        public string Kind { get; set; } = "add";

        public string Phase { get; set; } = "";
        public int TileId { get; set; } = -1;

        /// <summary>plan.label（原版 PlanManager.NewPlanName 保证同图唯一，Verse\PlanManager.cs:87-99）。</summary>
        public string Label { get; set; } = "";

        /// <summary>plan.Color 的 ColorDef defName。原版按颜色合并计划，所以它也是身份的一部分。</summary>
        public string ColorDef { get; set; } = "";

        /// <summary>改动前属于该计划的一格（格号）。-1 = 没有锚点（新建计划）。</summary>
        public int Anchor { get; set; } = -1;

        public int[] Cells { get; set; }

        public int SenderFactionId { get; set; }
        public int BatchId { get; set; }
        public bool VerifiedByHost { get; set; }
        public int VerifiedHostFaction { get; set; }
    }
}
