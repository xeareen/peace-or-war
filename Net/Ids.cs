/*
================================================================================
 消息号的唯一来源（2026-12-10 收拢）
================================================================================

 规矩只有一条：**值的唯一来源是本文件**。别处出现的每一处都只是别名：

     internal const byte IdXxx = Ids.Xxx;   // 值的唯一来源是 Ids.cs，这里只是别名，别再改值。

 这样所有引用点（`PawnStatePacket.IdPawnState` / `BattleNet.IdRequest` /
 `VisualEvent.MsgId` / `MirrorConsistency.MsgId` / `TerritoryClaim.IdClaimRequest` …）
 一个字都不用改，改的只有"定义写在哪"。

 不收进来的两处（本轮明确不动）：
   · `Net/Messages.cs` 里的 `NetCodec.Id1..Id83`（1–83 本来就在一个文件里，
     而且它同时是"1–78 手写链"的号源，动它等于动 Session.cs）；
   · `Net/WireRegistry.cs` 剩下的号段边界（WorldFirst/Last、StateFirst/Last、HandoverFirst/Last）——
     那是"段表"，不是消息号，本文件只把**消息号**搬过来。
     （2026-12-10 补充：CombatFirst/CombatLast/CombatImplementedLast 三个已经不是例外了，
      WireRegistry.cs 里那三行改成了 `= Ids.Xxx` 别名，跟别处同一条规矩。）

================================================================================
 完整号表（1–129，逐号）
================================================================================

 依据：`Net/Messages.cs:28-315`（NetCodec 的 1–83 逐个 const 定义）、
 `Net/WireRegistry.cs:36-142`（号段边界、21/50 两个洞、74 死号、79–83 归手写链；拆分见文件内的
 SessionHoles / SessionHandwrittenRuns / SessionDead / SegmentRightEdges / MapStateOwned 五张表）、
 `Net/BattleSession.Protocol.cs:20-72`（100–116、117–119 边界）、
 `Net/MirrorConsistency.cs:92`（118）、`Net/TerritoryClaim.cs:34-36`（120–122）。

| 号 | 用途 | 状态 |
|---|---|---|
| 1 | NetCodec.IdHandshake 握手 | 在用 |
| 2 | NetCodec.IdHandshakeAck 握回应 | 在用 |
| 3 | NetCodec.IdPing 心跳 | 在用 |
| 4 | NetCodec.IdPong 心跳回显 | 在用 |
| 5 | NetCodec.IdWorldRequest 世界快照请求 | 在用 |
| 6 | NetCodec.IdWorldDataStart 世界数据开始 | 在用 |
| 7 | NetCodec.IdWorldDataChunk 世界数据分片 | 在用 |
| 8 | NetCodec.IdWorldDataAck 世界数据回执 | 在用 |
| 9 | NetCodec.IdWorldDataDone 世界数据结束 | 在用 |
| 10 | NetCodec.IdWorldClock 权威世界时钟 | 在用 |
| 11 | NetCodec.IdPlayerFaction 派系认领 | 在用 |
| 12 | NetCodec.IdLedgerStart 账本开始 | 在用 |
| 13 | NetCodec.IdLedgerChunk 账本分片 | 在用 |
| 14 | NetCodec.IdLandingReport 落地汇报 | 在用 |
| 15 | NetCodec.IdSettlementAdded 新增聚落 | 在用 |
| 16 | NetCodec.IdTimeControl 倍速控制 | 在用 |
| 17 | NetCodec.IdTimeState 时间状态 | 在用 |
| 18 | NetCodec.IdTimeVote 提速投票 | 在用 |
| 19 | NetCodec.IdTimeVoteAck 投票回执 | 在用 |
| 20 | NetCodec.IdClockResync 钟差重同步 | 在用 |
| 21 | —（空） | 空号 |
| 22 | NetCodec.IdFactionRename 派系改名 | 在用 |
| 23 | NetCodec.IdPeerLeft 有人离线 | 在用 |
| 24 | NetCodec.IdSaveRequest 存档请求 | 在用 |
| 25 | NetCodec.IdSaveUploadStart 上传开始 | 在用 |
| 26 | NetCodec.IdSaveUploadChunk 上传分片 | 在用 |
| 27 | NetCodec.IdSaveUploadDone 上传结束 | 在用 |
| 28 | NetCodec.IdSaveInfoRequest 存档信息查询 | 在用 |
| 29 | NetCodec.IdSaveInfoReply 存档信息回包 | 在用 |
| 30 | NetCodec.IdSaveFetchRequest 下载请求 | 在用 |
| 31 | NetCodec.IdSaveFetchStart 下载开始 | 在用 |
| 32 | NetCodec.IdSaveFetchChunk 下载分片 | 在用 |
| 33 | NetCodec.IdSaveFetchDone 下载结束 | 在用 |
| 34 | NetCodec.IdSaveFailed 存档失败 | 在用 |
| 35 | NetCodec.IdHostLeaving 主机要走 | 在用 |
| 36 | NetCodec.IdCaravanRoute 远行队路线 | 在用 |
| 37 | NetCodec.IdCaravanNode 远行队节点 | 在用 |
| 38 | NetCodec.IdCaravanArrive 远行队到达 | 在用 |
| 39 | NetCodec.IdPeerBack 有人回来 | 在用 |
| 40 | NetCodec.IdFactionStateQuery 在线查询 | 在用 |
| 41 | NetCodec.IdFactionStateReply 在线查询回包 | 在用 |
| 42 | NetCodec.IdWarRequest 宣战请求 | 在用 |
| 43 | NetCodec.IdWarDeclared 已宣战 | 在用 |
| 44 | NetCodec.IdCaravanDrop 丢弃物资 | 在用 |
| 45 | NetCodec.IdCaravanManifest 旅队清单 | 在用 |
| 46 | NetCodec.IdCaravanManifestChunk 清单分片 | 在用 |
| 47 | NetCodec.IdCaravanManifestDone 清单结束 | 在用 |
| 48 | NetCodec.IdMapEnterRequest 进图请求 | 在用 |
| 49 | NetCodec.IdTroopsLanded 部队落地 | 在用 |
| 50 | —（空；原 MapTransferSync 废弃管道遗留） | 空号 |
| 51 | NetCodec.IdIdeoRequest 要文化 | 在用 |
| 52 | NetCodec.IdMirrorState 镜像位置流 60 Hz | 在用 |
| 53 | NetCodec.IdMirrorDelta 地形增量 | 在用 |
| 54 | NetCodec.IdSettlementListRequest 要聚落表 | 在用 |
| 55 | NetCodec.IdFactionNameList 派系名表 | 在用 |
| 56 | NetCodec.IdTroopCommand 部队命令 | 在用 |
| 57 | NetCodec.IdDeliveryAck 回程回执 | 在用 |
| 58 | NetCodec.IdMirrorUnwatch 不看这张图了 | 在用 |
| 59 | NetCodec.IdRemoteBuildRequest 远程建造请求 | 在用 |
| 60 | NetCodec.IdRemoteBuildResult 远程建造结果 | 在用 |
| 61 | NetCodec.IdCollabSettings 协作开关 | 在用 |
| 62 | NetCodec.IdPawnDetailRequest 人物详情请求 | 在用 |
| 63 | NetCodec.IdPawnDetail 人物详情 | 在用 |
| 64 | NetCodec.IdMaterialUse 材料账 | 在用 |
| 65 | NetCodec.IdRemoteOrderCancel 撤单 | 在用 |
| 66 | NetCodec.IdPawnOrder 镜像图下令 | 在用 |
| 67 | NetCodec.IdDesignationSync 标记同步 | 在用 |
| 68 | NetCodec.IdPawnConfigSync 工作优先级等设置 | 在用 |
| 69 | NetCodec.IdDesignationBatch 标记批量回显 | 在用 |
| 70 | NetCodec.IdEscapedReport 撤离战报 | 在用 |
| 71 | NetCodec.IdGodModeSpawn 上帝模式建造转发 | 在用 |
| 72 | NetCodec.IdMapEnterRejected 进图被拒 | 在用 |
| 73 | NetCodec.IdMapEnterAbort 进图撤回 | 在用 |
| 74 | NetCodec.IdPawnHealth 伤病（旧通道） | 死号（只有接收分支，没有发送点；WireRegistry.cs:82 的 SessionHoles 旁、112 的 SessionDead，Describe 打 dead=74） |
| 75 | NetCodec.IdPawnMood 心情（旧通道） | 在用 |
| 76 | NetCodec.IdPawnSocial 社交（旧通道） | 在用 |
| 77 | NetCodec.IdPawnJob 工作（旧通道） | 在用 |
| 78 | NetCodec.IdMapExtraDelta 地图增量 | 在用 |
| 79 | NetCodec.IdZoneSync 区域同步 | 在用（手写链先吃） |
| 80 | NetCodec.IdBillSync 工作台清单 | 在用（手写链先吃） |
| 81 | NetCodec.IdForbidSync 禁用/允许 | 在用（手写链先吃） |
| 82 | NetCodec.IdDoorHold 门保持开启 | 在用（手写链先吃） |
| 83 | NetCodec.IdPlanSync 计划同步 | 在用（手写链先吃） |
| 84 | —（空；世界层命令从这里起） | 空号 |
| 85 | —（空） | 空号 |
| 86 | —（空） | 空号 |
| 87 | —（空） | 空号 |
| 88 | —（空） | 空号 |
| 89 | WorldCommandChannel.IdBattleZone 保留作世界层右边界（零调用） | 边界（空） |
| 90 | Ids.PawnState 人物状态大包 10 Hz | 在用 |
| 91 | Ids.VisualEvent 视觉事件（内部再用 subtype 分） | 在用 |
| 92 | —（空） | 空号 |
| 93 | —（空） | 空号 |
| 94 | —（空） | 空号 |
| 95 | —（空） | 空号 |
| 96 | —（空） | 空号 |
| 97 | —（空） | 空号 |
| 98 | —（空） | 空号 |
| 99 | WireRegistry.StateLast 状态段右边界 | 边界（空） |
| 100 | BattleNet.First / IdRequest 进攻请求 | 在用 |
| 101 | BattleNet.IdRejected 进攻被拒 | 在用 |
| 102 | BattleNet.IdAccepted 进攻受理 | 在用 |
| 103 | BattleNet.IdSnapshotAsk 要防守方快照 | 在用 |
| 104 | BattleNet.IdSnapshotSent 快照已发 | 在用 |
| 105 | BattleNet.IdCopyReady 副本就绪 | 在用 |
| 106 | BattleNet.IdDeployed 双方进场开打 | 在用 |
| 107 | BattleNet.IdEnded 战斗结束 | 在用 |
| 108 | BattleNet.IdFreeze 冻结/解冻 | 在用 |
| 109 | BattleNet.IdReportOffer 有 N 份战报 | 在用 |
| 110 | BattleNet.IdReportFetch 要第 n 份战报 | 在用 |
| 111 | BattleNet.IdReportChunk 战报切片 | 在用 |
| 112 | BattleNet.IdReportDone 这份发完了 | 在用 |
| 113 | BattleNet.IdReportClaim 这份收到了 | 在用 |
| 114 | BattleNet.IdRetreat 撤退/收场 | 在用 |
| 115 | BattleNet.IdPhase 阶段同步 | 在用 |
| 116 | BattleNet.IdAbort 异常收尾（= CombatImplementedLast） | 在用 |
| 117 | —（空；战斗段里没有 case） | 空号 |
| 118 | Ids.MirrorConsistency 一致性探针 | 在用（落在 100–119 段的空洞上，不属于战斗） |
| 119 | BattleNet.Last / WireRegistry.CombatLast 战斗段右边界（Last 只当越界上界，无包以此号收发） | 边界（空） |
| 120 | Ids.ClaimRequest 领地认领请求 | 在用 |
| 121 | Ids.ClaimRejected 认领被拒 | 在用 |
| 122 | Ids.ClaimAccepted 认领受理 | 在用 |
| 123 | —（空） | 空号 |
| 124 | —（空） | 空号 |
| 125 | —（空） | 空号 |
| 126 | —（空） | 空号 |
| 127 | —（空） | 空号 |
| 128 | —（空） | 空号 |
| 129 | WireRegistry.HandoverLast 交接/领地段右边界 | 边界（空） |

 覆盖核对：1–20 连续 20 个 / 21 空 / 22–49 连续 28 个 / 50 空 / 51–78 连续 28 个 /
 79–83 连续 5 个 / 84–88 空 5 个 / 89 边界 / 90–91 两个 / 92–98 空 7 个 / 99 边界 /
 100–118 连续 19 个 / 119 边界 / 120–122 三个 / 123–128 空 6 个 / 129 边界。
 合计 20+1+28+1+28+5+5+1+2+7+1+19+1+3+6+1 = 129。表里每一行都对应一个号，没有跳号。

 空号清单（可用，但先看归属）：21、50（Session 段）、84–88（世界层，新号从 84 起）、
 92–98（状态段）、117（战斗段）、123–128（交接/领地段）。
 死号清单：74（只有接收分支，没有发送点）。
 号段边界（不是协议，别往上排号）：89、99、119、129。
 这四个都算空号，会出现在 Describe 的 free= 里，同时另有 edges=89,99,119,129 标出来 ——
 能用的号 != 能随便拿去开新功能的号：开新号优先用段内真正的空位，别直接占边界，占掉段尾这个段就废了。

--------------------------------------------------------------------------------
 2026-12-10 已清理：世界层 79/80/81/82 撞号
--------------------------------------------------------------------------------

 `WorldCommandChannel.cs` 的 `WorldCmdIds` 曾定义过 4 个与 Messages.cs **活号**撞车的常量
 （IdWorldCommand=79 撞 IdZoneSync、IdWorldState=80 撞 IdBillSync、IdWorldAck=81 撞
 IdForbidSync、IdBattleZoneFirst=82 撞 IdDoorHold），全部删除；现在 `WorldCmdIds` 只剩
 `IdBattleZone = 89`（WorldCommandChannel.cs:35，号段右边界，零调用）。

 **这段已清理，以后世界层命令从 84 起。** 不许再占 79–83。

================================================================================
 开新号的规矩
================================================================================

 1. 先查上面这张表；再看启动日志里 `WireRegistry.Describe()` 打的 `free=`。
 2. 79–83 不得占用（地图状态包的五个号，走 Session.cs 的手写链）。
 3. 84 起给世界层（84–88 空，89 是右边界）；世界层命令不许再借 36/37 这一路"借道"。
 4. 90 以上按号段：90–99 状态、100–119 战斗、120–129 交接/领地。
 5. 开号后**必须同时改 `Session.cs` 的分发链**（1–78 与 79–83 都走那条手写 if/else），
    否则 WireRegistry 注册了也收不到包。
 6. 不许同一号两处定义：新号只写在本文件，原位置（如果有人坚持要留个名字）只留别名。
    2026-12-10：这里原来挂着一处例外（`CombatImplementedLast` 的活定义曾经在 WireRegistry 里，
    和本文件各写一遍 116），现在那边也已经改成 `= Ids.CombatImplementedLast` 的别名了，**例外清零**；
    再出现第二个写数值的地方，就是这条规矩被破了。
 7. 值一处都不许改：改值等于改协议，先确认两端都能同时升级。
*/

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 消息号的唯一来源。完整号表（1–129）与开新号的规矩见本文件顶部的块注释。
    /// 别处同名常量一律是 <c>= Ids.Xxx</c> 的别名，引用点不用改。
    /// </summary>
    internal static class Ids
    {
        // ==========================================================================================
        // 90–99 状态段
        // ==========================================================================================

        /// <summary>90。地图内人物状态一条大包（10 Hz 全量）。原定义：PawnStatePacket.cs:519。</summary>
        internal const byte PawnState = 90;

        /// <summary>91。视觉事件通道（内部用 subtype 分，一个号不要拆成多个）。原定义：VisualEvent.cs:75。</summary>
        internal const byte VisualEvent = 91;

        // ==========================================================================================
        // 100–119 战斗段
        // ==========================================================================================

        /// <summary>100。战斗号段左边界。原定义：BattleSession.Protocol.cs:20。</summary>
        internal const byte CombatFirst = 100;

        /// <summary>119。战斗号段右边界（117–119 没有 case，仍是空号）。原定义：BattleSession.Protocol.cs:21。</summary>
        internal const byte CombatLast = 119;

        /// <summary>100。进攻方 → 服务端：我要打地块 tile 的 targetFaction。</summary>
        internal const byte CombatRequest = 100;

        /// <summary>101。服务端 → 进攻方：不收这次进攻，理由给人看。</summary>
        internal const byte CombatRejected = 101;

        /// <summary>102。服务端 → 双方：受理了，battleId 已分配。</summary>
        internal const byte CombatAccepted = 102;

        /// <summary>103。服务端 → 防守方：把你在这一格的领地快照发给我。</summary>
        internal const byte CombatSnapshotAsk = 103;

        /// <summary>104。防守方 → 服务端：快照已经发出去了（或发不出去，带理由）。</summary>
        internal const byte CombatSnapshotSent = 104;

        /// <summary>105。服务端 → 进攻方：副本已在服务端建好。</summary>
        internal const byte CombatCopyReady = 105;

        /// <summary>106。服务端 → 双方：双方都进场了，开打。</summary>
        internal const byte CombatDeployed = 106;

        /// <summary>107。服务端 → 双方：打完了（结论 + 一句话摘要）。</summary>
        internal const byte CombatEnded = 107;

        /// <summary>108。服务端 → 防守方：冻结 / 解冻。</summary>
        internal const byte CombatFreeze = 108;

        /// <summary>109。服务端 → 某一端：你有 N 份没领的战报。</summary>
        internal const byte CombatReportOffer = 109;

        /// <summary>110。客户端 → 服务端：我要第 battleId 份战报。</summary>
        internal const byte CombatReportFetch = 110;

        /// <summary>111。服务端 → 客户端：战报 JSON 的一个切片。</summary>
        internal const byte CombatReportChunk = 111;

        /// <summary>112。服务端 → 客户端：这一份发完了。</summary>
        internal const byte CombatReportDone = 112;

        /// <summary>113。客户端 → 服务端：这份我收到了。</summary>
        internal const byte CombatReportClaim = 113;

        /// <summary>114。任一端 → 服务端：请求撤退/收场。</summary>
        internal const byte CombatRetreat = 114;

        /// <summary>115。服务端 → 双方：阶段同步（只给日志/UI 用，不驱动逻辑）。</summary>
        internal const byte CombatPhase = 115;

        /// <summary>116。服务端 → 双方：异常收尾，资产原样保留。</summary>
        internal const byte CombatAbort = 116;

        /// <summary>
        /// 116。战斗模块**实际写了 case 的**最后一个号，与 <see cref="CombatAbort"/> 同值。
        /// 值的唯一来源就是这里：`WireRegistry.CombatImplementedLast` 已经改成
        /// <c>= Ids.CombatImplementedLast</c> 的别名（2026-12-10），别在第三个地方再写一遍 116。
        /// </summary>
        internal const byte CombatImplementedLast = 116;

        /// <summary>
        /// 118。一致性探针。它落在 100–119 段内的空洞上（117/119 都空），不属于战斗模块。
        /// 原定义：MirrorConsistency.cs:92。
        /// </summary>
        internal const byte MirrorConsistency = 118;

        // ==========================================================================================
        // 120–129 交接/领地段（Handover，右边界 129 见 WireRegistry.cs:67 的 HandoverLast）
        // ==========================================================================================

        /// <summary>120。领地认领请求。原定义：TerritoryClaim.cs:34。</summary>
        internal const byte ClaimRequest = 120;

        /// <summary>121。领地认领被拒。原定义：TerritoryClaim.cs:35。</summary>
        internal const byte ClaimRejected = 121;

        /// <summary>122。领地认领受理。原定义：TerritoryClaim.cs:36。</summary>
        internal const byte ClaimAccepted = 122;
    }
}
