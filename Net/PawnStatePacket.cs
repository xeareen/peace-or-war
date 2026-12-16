using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using LiteNetLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 90 号：地图内人物状态**一条大包**。10 Hz，每次发**全量**，不发增量。
    /// 范围（用户 2026-12-07 定）：健康 / 伤病 / 需求 / 心情 / 社交 / 当前工作。
    ///
    /// 为什么要一条包：以前是四条各自为政的 JSON 通道（74 伤病 1 s、75 心情 1 s、76 社交 2 s、
    /// 77 工作 500 ms），每条都要先序列化一份 JSON、各有各的变化判定、各有一份"我发过什么"的账本。
    /// 四份账本任何一份判错，画面上就是"这条更新了、那条没更新"。改成一条全量之后：
    ///   · 没有变化判定，也就没有判错 —— 每 100 ms 把当下这一份原样发过去；
    ///   · 丢包不可怕：下一条全量就是它的补丁，所以走 Unreliable，不排队重传；
    ///   · 一条包能不能装下是**算得出来**的（下面那张字段表），不像 JSON 那样只能事后看日志。
    ///
    /// ---- 2026-12-08 schema 2 → 3：这一版补的是"可自纠错"（方案 §2.4/§2.5/§1 P5）------------
    ///   1) 包头补 hostTick + round + seq。以前只有 schema/kind/tile/part/parts/flags，
    ///      接收端**没有任何办法判断"这一包比上一包新还是旧"**；而这条流是 Unreliable，
    ///      75/76/77 走 ReliableOrdered 而且写同一批字段，于是"迟到的可靠旧包盖掉新的不可靠包"
    ///      是必然会发生的。现在每包带三样：
    ///        · hostTick = 图主 TicksGame（这份快照算出来的那一刻）；
    ///        · round    = 一轮 10 Hz 的编号（一轮可能分成多个包，同一轮的所有包 round 相同）；
    ///        · seq      = 本通道的包序号（NetFrame.SeqCounter，一包一个号，**不随观看者进出复位**）。
    ///      覆盖判定（接收端 AcceptPacket）：
    ///        a. hostTick 大的赢；
    ///        b. hostTick 相同（**图主暂停时必然相同**）比 round（u16，按二补码差值比较，绕回安全）；
    ///        c. round 也相同 → 同一轮的其它分包 → **一律接受**：同一轮各包写的是不同的人 / 同一人
    ///           的不同分片 / 覆盖层，不会互相覆盖，丢它们等于白丢；
    ///        d. 旧轮次的包 → 整个丢掉并计数（NoteThrottled 里能看到 stale=/dup=）；
    ///        e. seq 只用来判"同一轮里这个包是不是重复"，不参与覆盖判定（理由见 c）。
    ///      人记录另外还有一条更细的闸（AcceptStateWrite）：按 (hostTick, round) 记住"这个 pawn
    ///      最后一次被哪一轮写过"，迟到的整轮（分片攒齐得晚）不会把新状态盖回旧的。
    ///   2) 伤病**不再截断**。以前两处真截断（HealthSync 发前 40 条 / 单人 560 字节）会让一个人身上的
    ///      伤少几条，而少几条在"清单对齐"里就等于"图主没有"→ 会被删掉。现在超过一包容量就把这个人的
    ///      伤病**拆成多片**顺着后面的包发完（一人最多 MaxFragmentsPerPawn=8 片）。接收端按
    ///      (tile, pawnId) 把 0..最后一片攒齐才落地，半截的一律不落地、也不删任何东西。
    ///   3) 74 是死号（只有接收分支、没有发送点）→ 接收分支已在 HealthSync 标成 deprecated 并只记日志。
    ///      75/76/77 与 90 写同一批字段 → 唯一写入方表在文件末尾（PawnStateService 之后那段注释），
    ///      本文件提供 LegacyMayWrite 供它们上线前问一句。
    ///
    /// ---- 包头（23 字节，body 的前 23 字节；读写见 WriteHeaderPart / ReadHeaderPart）------------
    ///   字段      类型  字节  含义
    ///   schema    u8     1   布局版本（=5）。不等就整包丢 —— 老版本读新包会在第一个字节就退出，
    ///                        新版本读老包同理，两个方向都不会按错的布局往下读。
    ///   kind      u8     1   0 = 人包，1 = 覆盖层（进度条 + 摘要）
    ///   tile      i32    4   地块
    ///   hostTick  i64    8   图主 TicksGame（快照时刻）
    ///   round     u16    2   10 Hz 轮次（同一轮所有分包相同）
    ///   seq       i32    4   本通道包序号（每包 +1，跨轮单调）
    ///   part      u8     1   本轮第几个包（诊断用；>1 时 DiagOn 会打 part i/n）
    ///   parts     u8     1   本轮一共几个包（诊断用）
    ///   flags     u8     1   bit0 = 带社交对
    ///   合计 **23**。body 硬预算 **1000** 字节 = LiteNetLib InitialMtu(1024) − 1 消息号 − 22 预留；
    ///   上限会随 MTU 自动涨到 1432、MaxUnreliableDataSize=1431，所以 1000 是**下限口径**，
    ///   任何地方都不许按 1023 写死，也不许因为"现在跑得通"就往上顶。
    ///
    /// ---- 路由：注册制，不再挂裸 PacketReceived 钩子 -----------------------------------------
    ///   以前 90 号绕开 Session.OnPacket（封闭 if/else 链、没有 90 的 case），自己挂
    ///   NetManager.PacketReceived 的第二个订阅者。2026-12-08 改成 WireRegistry 注册制：
    ///   Session.cs:1881-1886 的链尾 else 会把不认得的号交给 WireRegistry.Dispatch(id, peer, body)，
    ///   于是 90 在 WireRegistry.Register(90, handler, "state.pawns") 里注册一次就够了 ——
    ///   不再有"两个处理函数抢同一个包"，也不会再出现 `wire msgId=90 has no registered handler`。
    ///   注册是全局的、进程内只做一次（EnsureRegistered），重连不需要重挂。
    ///
    /// ---- 人包内容（kind 0）------------------------------------------------------------------
    ///   名字表   u16 条数 + 每条(BinaryWriter 7bit 长度前缀 + UTF8)  —— **每包一份**，包与包不共享，
    ///            所以任何一个分包都能单独解开，不依赖上一包（分片跨包时也一样：每片到达时就用
    ///            当包的这张表把字符串解析成真字符串，拼片时拼的是已解析的值）。
    ///   记录数   u16
    ///   每条记录 = 一个人的**一个分片**：
    ///     pawnId       i32  4
    ///     pflags       u8   1   bit0 带标量段 bit1 最后一片 bit2 有job bit3 有精神崩溃
    ///                            bit4 有体征 bit5 清单不完整（这一轮只补不删） bit6 想法清单不完整
    ///     fragIndex    u8   1   第几片（0 起；只有 fragIndex=0 带标量段）
    ///     hediffCount  u8   1   本片几条伤（一片 ≤ ~42 条，受 body 预算约束）
    ///     每条伤 18 字节：def 索引1 + 部位索引1 + 组内序号1 + severity4 + ageTicks4
    ///                   + tendTicksLeft4 + tendQuality1 + hflags1 + 疼痛等级1
    ///     [标量段，pflags.bit0 才有 —— 只有 fragIndex=0 带]
    ///       需求条数        1   n（0..255，发送端上限 MaxNeedsPerPawn=64）
    ///       需求            2/条 defName 索引进名字表 + 现值 0..255（见下"需求为什么带 defName"）
    ///       [体征]          2   血量 0..255 + 状态位(倒地/流血/麻醉)，pflags.bit4
    ///       心情            1   0..255
    ///       想法条数        1
    ///       想法            3/条   索引进名字表 + 阶段号 + 该行显示的心情点数（见下）
    ///       [精神崩溃]      1   索引进名字表，pflags.bit3
    ///       [当前工作]      10   targetId4 + cellX2 + cellZ2 + 进度1 + defName索引1，pflags.bit2
    ///       [武器 + 手里的东西] 11  见下"武器 / 手里拿的东西"（schema=5 起，**固定 11 字节**）
    ///       [装备与状态]     变长   见下"装备与状态"（schema=7 起：穿着 apparel / 非主手 equipment / 技能，
    ///                             形状是"3 个条数字节 + 各自定长记录"，**无条件读**）
    ///       [灵能与神经热]   7      见下"灵能与神经热"（schema=8 起：flags1 + 神经热2 + 焦点2 + 期望焦点2，
    ///                             **固定 7 字节、无条件读**）
    ///   社交对   u16 条数 + 每条 10（a4 + b4 + opinion i16）  —— 见 SocialEvery 那段
    ///
    /// ---- 武器 / 手里拿的东西（schema=5 起）--------------------------------------------------
    ///   为什么要发：镜像端 `CurJob == null` / `carryTracker` 空 / `equipment` 空，
    ///   `PawnRenderUtility.DrawEquipmentAndApparelExtras`（Verse/PawnRenderUtility.cs:212-251）
    ///   和 `PawnRenderNodeWorker_Carried.PostDraw`（同文件 33-43）在镜像端什么都画不出来。
    ///   完整取证与取舍见 `Net/VisualRebuild.cs` 第 8 节的文件头。
    ///   ★ 2026-12-09 补一句：`equipment` 现在**不再恒空** —— 收端会拿这两个字段给自己人挂一把
    ///     真装备（`MirrorGear.Sync`，目的是让原版那排按钮长出来）。但"怎么画"仍然全部由这四个
    ///     字节决定，`equipment` 只是"按钮的来源"，不是"绘制的来源"：镜像 pawn 的 curJob 恒为 null，
    ///     原版 `DrawEquipmentAndApparelExtras` 依旧什么都画不出来。
    ///   布局（**固定 11 字节，无条件读**，这样读端永远不会因为"少读/多读"错位）：
    ///     weaponFlags  u8   bit0 = 原版会走 DrawEquipmentAiming（瞄准姿态）
    ///                       bit1 = 原版会走 DrawCarriedWeapon（端着/挂着）
    ///                       两位**互相独立**：接收端再叠自己的 NeverAimWeapon 决定用哪个，
    ///                       和原版 `if (…) {瞄准} else if (CarryWeaponOpenly) {持握}` 逐字等价。
    ///     weaponDef    u8   名字表索引，""=没有武器
    ///     weaponStuff  u8   名字表索引，""=没有材料（只影响颜色）
    ///     aimByte      u8   0..255 → 0..360°（分辨率 1.41°），只在 bit0 置位时有意义
    ///     carryFlags   u8   bit0 手里有东西 / bit1 driver 接手了位置 / bit2 是"桌面格子"
    ///                       / bit3 flip
    ///     carryDef     u8   名字表索引，""=手里没有东西
    ///     carryStuff   u8   名字表索引
    ///     carryCellX   i16  bit2 时 = 绝对格子 x；只有 bit1 时 = 相对偏移 × 256
    ///     carryCellZ   i16  同上
    ///   为什么 aimAngle 要发而不是拿朝向顶替：原版那个角度是
    ///   `(Stance_Busy.focusTarg 世界坐标 − pawn.DrawPos).AngleFlat()`，再被
    ///   `Verb.AimAngleOverride` 盖一次（PawnRenderUtility.cs:224-233）。它依赖三样镜像端
    ///   根本没有的东西；用朝向（只有 4 个值）顶替会把 8 向瞄准压成 4 向，
    ///   典型症状是"朝南站着朝东北开枪，枪口朝下"。1 字节换 1.41° 精度，划算。
    ///   stuff 为什么要发：`ThingMaker.MakeThing(def, null)` 对 MadeFromStuff 的 def 会
    ///   落回默认材料（Verse/ThingMaker.cs:15-19，还会 Log.Error 刷屏），
    ///   一把玻璃钢步枪会被画成钢的。多 1 字节涂掉这个可见错误。
    ///
    /// ---- 飞行偏移为什么只发一个 0..255 的 float（schema=6 起）---------------------------------
    ///   `Pawn_DrawTracker.DrawPos` 的五项里，`FlyingOffset()` / `FlightYOffset()` 是唯一
    ///   读**世界状态**的两项（Verse/Pawn_DrawTracker.cs:83-99）：
    ///     FlyingOffset  = (0, 0, 0.6) * pawn.flight.PositionOffsetFactor
    ///     FlightYOffset = 0.03658537f * pawn.flight.PositionOffsetFactor
    ///   `pawn.flight` 是 `RimWorld.Pawn_FlightTracker`（Verse/Pawn.cs:64），
    ///   **只在 Spawn 期间存在**（RimWorld/PawnComponentsUtility.cs:175-178 建，
    ///   :231 在 RemoveComponentsOnDespawned 里置 null），由 `Pawn.FlightTick`
    ///   （Verse/Pawn.cs:1572）推进。镜像端**不建这个对象**（那是世界状态：它自己会
    ///   `SetAnimation`、`ForceLand`、`Kill` —— 全是"算"），只照抄那**一个** 0..1 的 float。
    ///   尾部追加的第 12 个字节：
    ///     flightFactor u8   round(PositionOffsetFactor × 255)；0 = 贴地，255 = 飞到顶
    ///   精度：0.6 格 × 1/255 ≈ 0.0024 格，远小于一个像素；10 Hz 采样 + 接收端 100 ms 线性
    ///   斜坡（VisualRebuild.MirrorFlightFactor），起飞/降落 50 tick 的过程是平滑的。
    ///   为什么不是 91 号事件：飞行是一个**持续量**（起飞 50 tick + 飞行中恒 1 + 降落 50 tick），
    ///   事件通道要每 tick 发一条才不滞后，而这条记录本来就 10 Hz 在跑。
    ///
    /// ---- 装备与状态为什么也要跟着这条包发（schema=7 起）-------------------------------------
    ///   schema≤6 这条包只管"主手一把武器 + 手里拎着什么"（上一节）。其余三样全靠**图主进图那一刻**
    ///   的整图片段，进图之后一个字都不再更新：
    ///     · **穿着 apparel 完全不同步**。图主换衣服、掉头盔、捡到护甲、把染血的衣服脱下来 ——
    ///       镜像人身上永远停在进图那一身。衣着画面（`PawnRenderTree` 按 `WornApparel` 建的节点）
    ///       和"护甲/衣物"栏读的都是镜像 pawn 自己的 `pawn.apparel`，所以只能同步真 Apparel。
    ///     · **非主手 equipment 不同步**。`Verse/Pawn_EquipmentTracker.cs:231-304 GetGizmos()` 会对
    ///       `AllEquipmentListForReading` 里**每一个**装备产出 `Command_VerbTarget`
    ///       （`eq.GetComp<CompEquippable>().GetVerbsCommands()`），所以 1.6 里那些
    ///       `equipmentType == None` 的器械/副手（`Verse/EquipmentType.cs` 只有 None/Primary 两个值，
    ///       "非主手"= 除了 `Primary` 之外的其余项）同样是按钮的来源。
    ///     · **技能（`Pawn_AbilityTracker.abilities`，`RimWorld/Pawn_AbilityTracker.cs:11`）只在整图片段里有**。
    ///       图主后来学的技能（升级 / 灵能 / 王室 / Ideo 角色 / mod 的 GainAbility）镜像端没有按钮；
    ///       冷却（`inCooldown`/`cooldownEndTick`/`cooldownDuration`）和次数（`charges`/`maxCharges`）也不同步，
    ///       而 `Command_Ability.GizmoOnGUI` 画的冷却条读 `CooldownTicksRemaining`/`CooldownTicksTotal`，
    ///       `Command_Ability.DisabledCheck → Ability.GizmoDisabled` 判的"现在能不能放"读
    ///       `OnCooldown` + `charges`。不传这两样，按钮就是"永远是亮的、点了才知道不行"。
    ///   为什么不给它们各开一条事件通道：这条包本来就是 10 Hz 全量快照，丢一轮下一条就是补丁；
    ///   再开一条增量通道就是第二个账本，两边一分叉谁也不知道该信哪一份 —— 和本文件头
    ///   "为什么要一条大包"是同一条理由。
    ///   布局（**追加在 `flightFactor` 之后**，形状 = 3 个条数字节 + 各自定长记录，无条件读）：
    ///     wearCount     u8   n   穿着条数（发送端上限 MaxWearPerPawn=16；任何一条超了就把
    ///                            `PawnFlagGearTruncated`（pflags 的 bit7）打上，接收端这三条一律只补不删）
    ///       每条 **7 字节**：
    ///         defIdx    u8   名字表索引（Apparel 的 ThingDef.defName）
    ///         stuffIdx  u8   名字表索引，""=不用材料
    ///         qbyte     u8   bit0-2 = QualityCategory（Awful=0 .. Legendary=6），7 = 没有质量
    ///                        bit3 = 带颜色（r,g,b 有意义）
    ///                        bit4 = WornByCorpse（尸体上扒下来的，画成腐烂色）
    ///         styleIdx  u8   名字表索引，""=没有 ThingStyleDef（颜色/衣着图回落到 def 与 stuff）
    ///         r,g,b     u8   颜色（`CompColorable` 的当前色，只有 bit3 置位时有意义）
    ///     gearCount     u8   m   非主手 equipment 条数（上限 MaxGearPerPawn=8）
    ///       每条 **3 字节**：defIdx u8 + stuffIdx u8 + qbyte u8（质量三位同上，外观位不用）
    ///     abilityCount  u8   k   技能条数（上限 MaxAbilitiesPerPawn=16）
    ///       每条 **7 字节**：
    ///         defIdx     u8    AbilityDef.defName 的索引
    ///         rem        u16   **剩余**冷却 tick（不是绝对 tick，见下）
    ///         dur        u16   本次冷却总长 tick（冷却条的分母，`CooldownTicksTotal`）
    ///         charges    u8    剩余次数 0..254；255 = 这个技能不吃次数（`UsesCharges == false`）
    ///         maxCharges u8    次数上限（`Ability.maxCharges`，图主那份）
    ///   为什么冷却发"剩余"而不是"冷却结束时刻"：`Ability.CooldownTicksRemaining` 是
    ///   `cooldownEndTick - GenTicks.TicksGame`（`RimWorld/Ability.cs`）。两端各有一个 TicksGame，
    ///   图主的绝对 tick 搬到镜像端就是一串没意义的数字（两次开机之间差几十万）。发剩余值，
    ///   接收端自己加**本端** TicksGame 写进 `cooldownEndTick` —— 10 Hz 重发一遍，倒计时是活的。
    ///   为什么记录定长、条数先行、无条件读：和 schema=5 那 11 字节同一条纪律 ——
    ///   读端不做条件判断，形状固定就不会错位（defName 在本端查不到也要把字节照常读掉）。
    ///   接收端对这三条清单一律"对齐"（多摘少补），但对齐**不确定**时（本端没有那个 def、
    ///   或者发送端被上限截断）一律**只补不删** —— 宁可留一件旧的，也不能因为"我认不出来"就把人扒光。
    ///
    /// ---- 灵能与神经热为什么也要同步（schema=8 起）-------------------------------------------
    ///   症状：镜像图上自己人的**灵能技能按钮（Psycast，例如 Farskip）灰掉 / 灰得不对**，
    ///   左下角那条"神经热 + 灵能焦点"仪表也停在进图那一刻。
    ///   反编译取证（Assembly-CSharp，RimWorld 1.6/1.7.5028）——
    ///     · `RimWorld/Command_Psycast.cs:38-56 DisabledCheck()`：
    ///         `if (pawn.GetPsylinkLevel() 小于 def.level) → 灰`；
    ///         `else if (pawn.psychicEntropy.WouldOverflowEntropy(def.EntropyGain + …)) → 灰`；
    ///     · `RimWorld/Psycast.cs:155-182 GizmoDisabled()`：`def.PsyfocusCost + num > CurrentPsyfocus + 0.0005f` → 灰；
    ///       `def.level > psychicEntropy.MaxAbilityLevel`（= 按 `PsyfocusBand` 取表，**读 currentPsyfocus**）→ 灰；
    ///     · `RimWorld/Pawn_PsychicEntropyTracker.cs:260-267 WouldOverflowEntropy` 读
    ///       `limitEntropyAmount` + `currentEntropy` + `MaxEntropy`（stat）；
    ///     · `RimWorld/PsychicEntropyGizmo.cs:139-176/240-251` 画的就是 `EntropyValue` / `CurrentPsyfocus` /
    ///       `limitEntropyAmount`（那条仪表和那两个开关图标），`Pawn.cs:3406-3408` 决定它出不出现
    ///       （`NeedToShowGizmo()` 读 `EntropyValue > ε` 或有没有 `PsychicAmplifier`）。
    ///   这些字段在 schema≤7 里**一个字节都没传**，所以镜像端永远用整图片段那一刻的旧值 ——
    ///   图主刚放完技能（神经热涨上去、焦点掉下来），镜像上按钮却还是亮的，点下去才知道不行。
    ///   布局（**追加在 schema=7 那段"装备与状态"之后**，固定 7 字节，**无条件读**）：
    ///     psyFlags   u8   bit0 = 图主这个人有 `psychicEntropy` tracker（王室 DLC + 血肉生物才有）
    ///                     bit1 = `limitEntropyAmount`（"限制神经热"那个锁图标 + WouldOverflowEntropy 的总闸）
    ///     psyEntropy u16  `currentEntropy` × 100（0..655.35 神经热；u16 千分位，分辨率 0.01）
    ///     psyfocus   u16  `currentPsyfocus` × 65535（0..1，分辨率 1.5e-5，远小于原版 0.0005 的容差）
    ///     psyTarget  u16  `targetPsyfocus` × 65535（"期望焦点"，只喂 tooltip 那行 DesiredPsyfocus）
    ///   为什么神经热发"绝对值 × 100"而不是相对 MaxEntropy 的百分数：`WouldOverflowEntropy` 判的是
    ///   `currentEntropy + gain > MaxEntropy`，而 `MaxEntropy` 是 `PsychicEntropyMax` 这条 stat
    ///   （两端由同一份 def/hediff/apparel 算出来，理论上相等）。发绝对值，镜像端写进去的就是图主那个数，
    ///   不依赖两端 stat 一定相等；发百分数的话 stat 一有偏差，判据就跟着偏。
    ///   为什么这两个 float 不复用 0..255 一字节：`Psycast.GizmoDisabled` 的容差是 **0.0005**，
    ///   一字节的分辨率 0.0039 比它还粗 8 倍 —— 边界上会"图主能放、镜像说放不了"来回跳。
    ///   u16 的分辨率 1.5e-5 比容差细 30 倍，这个跳就没有了。
    ///   **灵能等级（`GetPsylinkLevel`）不占新字节**：它读的是 `Hediff_Psylink.level`
    ///   （`RimWorld/PawnUtility.cs:1096-1107` 把 `health.hediffSet.hediffs` 里所有 `Hediff_Psylink.level` 加起来），
    ///   而那个 hediff **已经**由 90 号包的伤病段同步（`HealthSync`）—— 但 `HealthSync.WriteSeverity` 只写
    ///   `severityInt`（`Verse/Hediff.cs` 里那个 protected 字段），**不写 `Hediff_Level.level`**，
    ///   而原版是靠 tick 时的 `Hediff_Level.TickInterval → Severity = level`（`Verse/Hediff_Level.cs:32-36`）
    ///   把两者绑在一起的 —— 镜像端不 tick，于是 `level` 永远停在"建这个 hediff 时的默认值 1"。
    ///   `PsychicAmplifier` 的 def 自己也写着 `initialSeverity = 1`，旁边那句注释是
    ///   "Severity is bound to level of implant"（Core/Defs/HediffDefs/Hediffs_Psycasts.xml，min 0 / max 6）。
    ///   所以接收端**从 severity 把 level 还原回来**（`MirrorPsy.SyncPsylinkLevel`），不发新字段、
    ///   **不另造一个 hediff**（`别重复造`）—— 这也顺带让健康页那一行"灵能 6 级"显示对。
    ///
    /// ---- 需求为什么带 defName（schema=4 起）---------------------------------------------------
    ///   旧版（schema≤3）是 7 个**定死**的字节：food/rest/mood/joy/beauty/comfort/outdoors。
    ///   两个毛病，都是沉默的：
    ///     · 少一条就永远少一条：清单里没列出来的需求（任何 mod 加的）根本不上车，谁也不知道；
    ///     · 定死的乐观口径掩盖了"对象不存在"：Joy 是 colonistsOnly，镜像人是别人的殖民者/
    ///       本地派系的客人，Faction.IsPlayer 永远为 false ⇒ 原版 ShouldHaveNeed 从来没给镜像人
    ///       建过 Need_Joy。收端拿到字节、TryGetNeed 返回 null、静默 return —— 于是娱乐条空着。
    ///   现在按 pawn.needs.AllNeeds **全量**发，每条带 NeedDef.defName：
    ///     · 任何 mod（包括以后装的）新增需求，自动在传输范围内，代码不用改；
    ///     · 不同端的 DefDatabase 顺序不同，所以绝不能发索引，只能发 defName
    ///       （和伤病/想法/工作 def 用的是同一张包内名字表，索引只在本包内有效）；
    ///     · 收端按 defName 找 NeedDef，再按需补建缺失的 Need 对象（MirrorStream.ApplyNeeds）。
    ///   "服务端装了、观看端没装"这条需求：收端 defName 查不到 → 跳过并计数（日志
    ///   `需求：本端没有 NeedDef「X」`）。因为每条自带名字，跳过一条不影响任何别的条目。
    ///   schema 3 → 4 的兼容：两个方向都安全 —— 收发两端第一件事都是读 schema 并比对，
    ///   不等就整包丢掉（OnWireBody 里那段），绝不会按错的布局往下读，所以不存在错位/读出垃圾。
    ///
    /// ---- 想法为什么是每条 3 字节而不是 1（schema=2 起）--------------------------------------
    ///   只发 defName 是不够的：镜像端要显示的是"Extremely low expectations +30"这一**行**，
    ///   而这一行由三样东西决定 ——
    ///     · defName     → 哪一条想法（ThoughtDef）；
    ///     · 阶段号      → Thought.CurStageIndex。原版按它取 def.stages[阶段] 的 label 和心情值，
    ///                     期望值那一条就是 ExpectationDef.thoughtStage（VeryLow=4 / ExtremelyLow=5），
    ///                     不打这个字节，镜像端只能按自己那张图的 wealth 算阶段，永远是另一条；
    ///     · 心情点数    → Thought.MoodOffset() 取整，就是行尾那个 "+24 / -15"
    ///                     （NeedsCardUtility:230 用的是 MoodOffsetOfGroup，单条时等于它）。
    ///   清单被截断时置 pflags.bit6：接收端这一轮想法**只补不删**，否则会把没发出来的条目误删。
    ///
    /// ---- 分包上限怎么算（"一个人最多拆几片"的答案）------------------------------------------
    ///   一包 1000 字节的可分配部分：
    ///     1000 = 23（包头）+ 2（名字表条数）+ 名字表 + 2（记录数）+ 记录 + 2（社交条数）+ 社交
    ///   名字表按一包 10~30 条 defName 摊 ≈ 100~300 字节（下面用 200 做中位估计）；
    ///   记录头 7 字节；第一片的标量段 ≈ 需求(1+2×7=15) + 体征2 + 心情1 + 想法条数1 + 想法最多72 + 崩溃1 + 工作10 ≈ 103，
    ///   **schema=7 起还要再加**"装备与状态"那一段：3 个条数字节 + 穿着 7×件数（原版一身 4~6 件 ≈ 28~42）
    ///   + 非主手装备 3×件数（通常 0 件）+ 技能 7×个数（通常 0~2 个 ≈ 0~14）≈ 25~60；
    ///   另外这些 defName/stuff/风格名还要进名字表（一包内跨人共享，第一人最贵，摊到后面就重复免费）。
    ///   下面这两个估算**没把 schema=7 那一段算进去**（那是"每个人最多几条伤"的乐观上界，
    ///   真实片数由 `ScalarBytes` + `NameBytesFor` 动态算，装不下会自动多拆一片）：
    ///     第一片 ≈ (1000 − 23 − 200 − 7 − 103) / 18 ≈ **37 条伤**
    ///     后续片 ≈ (1000 − 23 − 200 − 7) / 18 ≈ **42 条伤**（名字表已经在包里，实际还会更宽松）
    ///     1 片典型（≤37 条）→ 8 片 ≈ 37 + 7×42 ≈ **330 条伤**，这是一个人的上限。
    ///   （schema=7 之后第一片的伤条数大约少 2~4 条：约 33~35 条，仍然远在 8 片上限之内。）
    ///   schema=8 再 +7 字节（灵能那一段，定长、无名字），第一片再少 0~1 条伤 —— 可忽略。
    ///   超过 8 片（>330 条伤，属于极端 mod 场景）：置 pflags.bit5（清单不完整 → 这一轮只补不删）
    ///   并打一条 `health split=N` 日志，**不再静默丢**。以前是 40 条/560 字节直接切掉，
    ///   切掉的那部分会被"清单对齐"误删，这条路径就是那次事故的根。
    ///   分片日志：每个被拆的人每 10 秒最多一条（HealthSync.NoteSplit），
    ///   另有 10 秒汇总一条 "health split-set=N"，答的是"这一轮有几个人分了片、一共几片"。
    ///
    /// ---- 社交为什么要 1 Hz ------------------------------------------------------------
    ///   社交是两两组合：20 个有社交的人 = 190 对 × 10 字节 = 1900 字节，
    ///   10 Hz 就是 19 KB/s，比其余所有字段加起来还大一个数量级；而意见的变化以分钟计。
    ///   所以社交对**随大包发，但每 10 条大包（1 Hz）发一次全表**，用包头 flags.bit0 标记：
    ///   仍然是全量、仍然没有增量账本，只是频率低一档。这是本次唯一一处偏离"每秒 10 次"的地方，
    ///   理由和字节数都在这里，改之前先看这段。
    ///   注意：1 Hz 意味着"迟到的 76 号旧包"最多能盖住 90 的社交 1 秒 —— 这是 76 号必须下线的原因之一。
    ///
    /// ---- 唯一写入方表（谁写哪些字段；重复的必须删）--------------------------------------------
    ///   字段               唯一写入方                     备注
    ///   位置/朝向/旗标     52/53 MirrorState + 60Hz 流     不在这条包的范围（90 不写位置）
    ///   伤病(HediffSet)    90（kind0）                   74 是死号：无发送点，接收分支 deprecated
    ///   需求(全量, defName) 90（kind0）                  无第二处；按 AllNeeds 发，mod 需求自动覆盖
    ///   体征(血量/倒地)    90（kind0）                   无第二处
    ///   心情值 + 想法清单  90（kind0）                   75 号仍在发（MoodSync.cs:421/531）、仍会写字，
    ///                                                    重复 → 应交由 75 的负责人删发送点+接收分支
    ///   精神崩溃           90（kind0）                   同上（75 的 mental 段）
    ///   当前工作 + 进度    90（kind0）                   77 号仍在发（JobSync.cs:208/456）→ 重复，同上
    ///   主手武器 + 手里的东西 90（kind0，schema=5）     无第二处。采集：VisualHooks.CollectCarryDraw；
    ///                                                    绘制：VisualRebuild.MirrorCarryPaint。
    ///                                                    只画不算（不 Spawn / 不 StartJob / 不改归属）。
    ///   飞行高度(PositionOffsetFactor) 90（kind0，schema=6） 无第二处。采集：CollectFlightFactor；
    ///                                                    绘制：FlyingOffset/FlightYOffset 上的两个 postfix
    ///                                                    → VisualRebuild.MirrorFlightFactor。
    ///                                                    **不建 Pawn_FlightTracker**（世界状态）。
    ///   穿着 apparel       90（kind0，schema=7）         无第二处。采集：MirrorWear.Collect；
    ///                                                    落地：MirrorWear.Sync（造真 Apparel，只挂在
    ///                                                    pawn.apparel 上，不 Spawn、不进 listerThings）。
    ///   非主手 equipment   90（kind0，schema=7）         无第二处。采集：MirrorGear.CollectExtra；
    ///                                                    落地：MirrorGear.SyncExtra（同 MirrorGear.Sync 口径）。
    ///   技能清单 + 冷却/次数 90（kind0，schema=7）        采集：MirrorAbility.Collect；落地：MirrorAbility.Sync
    ///                                                    （只动 Pawn_AbilityTracker.abilities 与 Ability 的
    ///                                                    冷却/次数字段，不 Activate、不 tick、不下 job）。
    ///   灵能神经热/焦点     90（kind0，schema=8）        采集：MirrorPsy.Collect；落地：MirrorPsy.Sync
    ///                                                    （只写 Pawn_PsychicEntropyTracker 的 currentEntropy /
    ///                                                    currentPsyfocus / targetPsyfocus / limitEntropyAmount）。
    ///   Hediff_Psylink.level 90（kind0，schema=8，**派生**）不是新字段：`MirrorPsy.SyncPsylinkLevel` 在
    ///                                                    `HealthSync.ApplyAligned` 写完 severity 之后，
    ///                                                    把 `Hediff_Level.level` 从 severity 还原回来
    ///                                                    （原版 tick 时 Severity = level，镜像端不 tick）。
    ///   社交意见对         90（kind0，1 Hz）              76 号仍在发（SocialSync.cs:241/286）→ 重复，同上
    ///   天气/温度/植物/污渍/堆叠/施工   78 MapExtraSync   90 不碰这些；78 是唯一写入方，无重复
    ///   在 75/76/77 的发送点被删掉之前，接收端要能挡住它们写 90 管的字段：本文件提供
    ///   LegacyMayWrite(tile, pawnId, msgId) ——90 号写过这个人之后它一律返回 false。
    ///   三处接线点（不在本次白名单内，需由白名单持有者加，每处一行）：
    ///     MoodSync.cs:519   Handle(NetPeer, PawnMoodSync)    首行：if (!PawnStateService.LegacyMayWrite(msg.TileId, 0, 75)) return;
    ///     SocialSync.cs:274 Handle(NetPeer, PawnSocialSync)  首行：if (!PawnStateService.LegacyMayWrite(msg.TileId, 0, 76)) return;
    ///     JobSync.cs:443    Handle(NetPeer, PawnJobSync)     首行：if (!PawnStateService.LegacyMayWrite(msg.TileId, 0, 77)) return;
    ///   要删的发送点（重复写入的源头）：MoodSync.cs:421/531、SocialSync.cs:241/286、JobSync.cs:208/456。
    ///   （pawnId 传 0 = "整块地"，语义是"这块地的这些字段已经归 90 了"。接线之前，
    ///     75/76/77 的旧包依然可能盖掉 90 的新值，最长 100 ms（社交最长 1 s），下一轮 90 全会盖回来。）
    /// </summary>
    /// <summary>
    /// 镜像 pawn 的**真装备**（用户 2026-12-09 选的方案乙：给他塞真装备，让原版那一整排按钮自己长出来）。
    ///
    /// ⚠ 读源码时别被误导：上面那两百行（"90 号：地图内人物状态一条大包"那一整段字段表）是**本文件的
    ///   文件头**，它属于紧跟在后面的 `PawnStateService`。C# 会把连续的 `///` 并成一条注释，
    ///   而本类正好被插在"文件头"和 `PawnStateService` 的声明之间，所以看起来像是文件头在给本类写注释。
    ///   不是 —— 本类的注释从下一段 "---- 为什么必须这么做" 开始（没有为了摆位置去动那段文件头，
    ///   因为那两百行是 90 号的协议文档，一个字都不该在这一版里被挪动）。
    ///
    /// ---- 为什么必须这么做（反编译取证，Assembly-CSharp 1.6/1.7.5028）-----------------------
    /// 症状：镜像图上自己的人被征召后只有「取消征召」和「拳击」两个按钮，没有原版那个「开火模式」。
    /// 根因不是按钮丢了，是**原版手上根本没有那把枪**：
    ///   · `RimWorld/Pawn_DraftController.cs:197`
    ///       `if (Drafted && pawn.equipment.Primary != null && pawn.equipment.Primary.def.IsRangedWeapon)`
    ///     —— 装备空 ⇒ 那个 Command_Toggle 一个字节都进不了 gizmo 列表；
    ///   · `RimWorld/PawnAttackGizmoUtility.cs:94` `AtLeastOneSelectedPlayerPawnHasNoWeapon()`
    ///     为真 ⇒ 走 `GetMeleeAttackGizmo`（用户说的「拳击」）；
    ///   · `Verse/Pawn_EquipmentTracker.cs:231-304 GetGizmos()` 要求 `AllEquipmentListForReading`
    ///     非空，`CompEquippable.GetVerbsCommands()`（Verse/VerbTracker.cs:75-96）里
    ///     `hasStandardCommand` 那条就是「射击」(`Command_VerbTarget`)。
    /// 这三处全是**读 equipment**，跟绘制状态无关。所以唯一的解法是真的挂一把上去。
    ///
    /// ---- 四条硬约束（每条都写清"违反了会怎样"）---------------------------------------------
    /// 1) 只给"这张镜像图上算我的人"装（`Faction.IsPlayer`）。别人的兵在镜像上属
    ///    PeaceOrWarRemotePlayer，给他们装只会让那排按钮以灰色形式出现
    ///    （`Verse/VerbTracker.cs:105` 的 CannotOrderNonControlled），纯噪声，而且他们的真装备
    ///    是从地图片段里读出来的，本来就该原样不动（`Net/PawnDetail.cs:50`）。
    /// 2) 造出来的东西**不许进地图**：`ThingMaker.MakeThing` 只做
    ///    "实例化 → set def → SetStuffDirect → PostMake → PostPostMake"，**不 Spawn**
    ///    （`Verse/ThingMaker.cs:8-31`）。这里唯一的持有者是 `pawn.equipment` 那个 ThingOwner，
    ///    所以 `Spawned == false`、`Map == null`，`ListerThings` / `ThingGrid` 一条都不碰。
    ///    但原版有三条路会把它**主动丢到地上**（那就是真进地图了），全部在
    ///    `PawnOrder.Patch_MirrorGearNoDrop` 里按镜像图挡掉，取证见那边。
    /// 3) 变化要跟得上：没有→有（装）、A→B（先摘旧的再装新的）、有→没有（摘掉并销毁引用）。
    ///    判据用"pawn 身上现在这把和线上要的是否一致"，不另建影子表 —— 影子表会和
    ///    倒地丢枪 / 换装 / 复活这些原版路径分叉，最后谁也不知道该信哪一份。
    /// 4) `Rand.PushState`：`Thing.PostMake()` 里那一句
    ///    `HitPoints = MaxHitPoints * startingHpRange.RandomInRange`（Verse/Thing.cs:782）会吃随机流，
    ///    不压住就会消耗**本端自己的**随机流（和本文件/VisualRebuild 的"硬要求 1"同一条纪律）。
    /// </summary>
    internal static class MirrorGear
    {
        private const string Prefix = "[PeaceOrWar]";

        /// <summary>本端没有的 def（对面装了别的 mod）。只记一次，别每 100 ms 刷一行。</summary>
        internal static readonly HashSet<string> BadDefs = new HashSet<string>();

        private static readonly Dictionary<string, long> WarnAt = new Dictionary<string, long>();

        /// <summary>
        /// 按线上说的那把枪，把镜像 pawn 的 `equipment` 对齐。每份标量段（10 Hz）调一次，
        /// 幂等：def/stuff 一样就一次分配都不做。
        /// </summary>
        /// <param name="weaponDef">
        /// 图主那一帧"原版会画"的那把武器（`VisualHooks.CollectCarryDraw` 填的）。空串有两种含义，
        /// 见 `MirrorStream.ExtraArmed` 的注释 —— 所以这里**不能**把空串当成"没武器"。
        /// </param>
        internal static void Sync(Pawn p, string weaponDef, string weaponStuff)
        {
            try
            {
                if (p == null || p.Destroyed || p.equipment == null)
                {
                    return;
                }
                // 约束 1：不是这张图上"我的人"，一个字节都不碰。
                if (p.Faction == null || !p.Faction.IsPlayer)
                {
                    return;
                }
                bool armed;
                bool armedKnown = MirrorStream.TryArmed(p, out armed);
                ThingWithComps have = p.equipment.Primary;
                string want = weaponDef ?? "";
                if (want.Length == 0)
                {
                    // 只知道"原版这一帧不画武器"。图主明确说手上没装备了才摘；
                    // 说"有装备但这一帧不画"（睡着/发呆）或者还没收到状态流时，保持原样。
                    if (armedKnown && !armed && have != null)
                    {
                        Strip(p, have, "图主端装备已空");
                    }
                    return;
                }
                ThingDef def = DefDatabase<ThingDef>.GetNamedSilentFail(want);
                if (def == null)
                {
                    BadDef("def:" + want, Prefix + " mirror gear: 本端没有这个 ThingDef，装不上：" + want);
                    return; // 保持现状：宁可留一把旧的，也别把人扒光
                }
                if (def.equipmentType != EquipmentType.Primary || !def.IsWeapon || !def.HasComp<CompEquippable>())
                {
                    // 不是"能挂进 equipment 的武器"。原版 `AddEquipment` 对非 Primary 会 Log.Error
                    // （Verse/Pawn_EquipmentTracker.cs:221-224），别让它刷屏。
                    BadDef("notweapon:" + want, Prefix + " mirror gear: " + want +
                                                      " 不是主手武器（equipmentType/IsWeapon/CompEquippable 至少一条不满足），跳过");
                    return;
                }
                ThingDef stuff = StuffFor(def, weaponStuff);
                string haveStuff = have != null && have.Stuff != null ? (have.Stuff.defName ?? "") : "";
                string wantStuff = stuff != null ? (stuff.defName ?? "") : "";
                if (have != null && ReferenceEquals(have.def, def) && haveStuff == wantStuff)
                {
                    return; // 已经在手上了，一次分配都不做
                }
                if (have != null)
                {
                    Strip(p, have, "换武器 " + have.def.defName + " → " + def.defName);
                }
                ThingWithComps made = Make(def, stuff);
                if (made == null)
                {
                    return;
                }
                // 同步写入一律包 SuppressLocalIntercepts（同一个开关、同一个理由，见
                // PawnOrderService.SuppressLocalIntercepts 的注释：这是"同步图主的状态"，
                // 不是玩家点的操作，不许被 PawnOrder 那套拦截器当成操作再发一条命令回图主）。
                SuppressAddEquipment(p, made);
                if (!ReferenceEquals(p.equipment.Primary, made))
                {
                    // 走到这里说明 TryAdd 没成功（holdingOwner 已占 / CanAcceptAnyOf 拒了）。
                    // 不留半截状态：把刚造的这个毁掉，别让它变成一个既不在装备栏、也没人销毁的幽灵。
                    RimLog.Warning(Prefix + " mirror gear: AddEquipment 没生效 id=" + p.thingIDNumber +
                                   " def=" + def.defName + " primary=" +
                                   (p.equipment.Primary != null ? p.equipment.Primary.def.defName : "null"));
                    DestroyQuietly(made);
                }
            }
            catch (Exception e)
            {
                Throttled("gear:" + (p != null ? p.thingIDNumber : -1),
                          Prefix + " mirror gear sync failed: " + e.Message, true, 10000L);
            }
        }

        // ============================================================================================
        // 非主手 equipment（schema=7）
        // ============================================================================================

        /// <summary>
        /// 一条"非主手装备"（线上 3 字节，见文件头"装备与状态"）。
        /// 非主手 = `AllEquipmentListForReading` 里除 `Primary` 之外那些（`Verse/EquipmentType.cs`
        /// 只有 None / Primary 两个值，"副手/器械"这些在 1.6 里都是 None）。
        /// </summary>
        internal struct GearWire
        {
            public string Def;
            public string Stuff;
            /// <summary>bit0-2 质量（7 = 没有 CompQuality）；其余位这一版不用。</summary>
            public byte QByte;
        }

        /// <summary>一个人最多带几件非主手装备。8 件已经是"背了一整套工具"的极端 mod 场景。</summary>
        internal const int MaxGearPerPawn = 8;

        private static int _gearCapWarned;

        /// <summary>
        /// 图主端：这个人手上**除了主手**之外的所有装备。
        /// 为什么必须有：`Verse/Pawn_EquipmentTracker.cs:231-304 GetGizmos()` 会对这个列表里每一个
        /// 装备产出 `Command_VerbTarget`（`eq.GetComp<CompEquippable>().GetVerbsCommands()`），
        /// 也就是玩家看到的"装备按钮"。镜像端没有这些真装备，那些按钮就一个都不长。
        /// `primary` 在这里被排除掉：主手走 schema=5 那 11 字节（`MirrorGear.Sync`），
        /// 两边都发会变成"同一把武器挂两条路"，判据一分叉就是两把。
        /// </summary>
        internal static void CollectExtra(Pawn p, List<GearWire> into, out bool truncated)
        {
            truncated = false;
            if (into == null)
            {
                return;
            }
            into.Clear();
            try
            {
                if (p == null || p.equipment == null)
                {
                    return;
                }
                ThingWithComps primary = p.equipment.Primary;
                List<ThingWithComps> all = p.equipment.AllEquipmentListForReading;
                if (all == null || all.Count == 0)
                {
                    return;
                }
                for (int i = 0; i < all.Count; i++)
                {
                    ThingWithComps eq = all[i];
                    if (eq == null || eq.def == null || ReferenceEquals(eq, primary))
                    {
                        continue;
                    }
                    if (eq.def.equipmentType == EquipmentType.Primary)
                    {
                        // `Verse/EquipmentType.cs` 只有 None / Primary 两个值：Primary 的东西归 schema=5
                        // 那 11 字节（`MirrorGear.Sync`）管。这里再发一遍的话，接收端
                        // `Pawn_EquipmentTracker.AddEquipment` 会因为"已经有主手了"刷一条 Log.Error
                        // （Verse/Pawn_EquipmentTracker.cs:216-219），而且是每 100 ms 一条。
                        continue;
                    }
                    string name = eq.def.defName;
                    if (string.IsNullOrEmpty(name))
                    {
                        continue;
                    }
                    if (into.Count >= MaxGearPerPawn)
                    {
                        truncated = true;
                        _gearCapWarned++;
                        PawnStateService.WarnThrottled("gearCap:" + p.thingIDNumber,
                                                       Prefix + " mirror gear: id=" + p.thingIDNumber + " 有 " +
                                                       all.Count + " 件装备，非主手超过上限 " + MaxGearPerPawn +
                                                       " 条，多出来的这一轮不发（这一轮其它两件清单只补不删；累计 " +
                                                       _gearCapWarned + " 次）");
                        break;
                    }
                    GearWire g;
                    g.Def = name;
                    g.Stuff = eq.Stuff != null ? (eq.Stuff.defName ?? "") : "";
                    g.QByte = (byte)(QualityOf(eq) & 7);
                    into.Add(g);
                }
            }
            catch (Exception e)
            {
                // 取数失败 = "这一轮这三条清单不可信"：清空 + truncated（接收端只补不删），绝不留半份。
                into.Clear();
                truncated = true;
                Throttled("gearCollect:" + (p != null ? p.thingIDNumber : -1),
                          Prefix + " mirror gear: 采集非主手装备失败 id=" + (p != null ? p.thingIDNumber : -1) +
                          ": " + e.Message, true, 10000L);
            }
        }

        /// <summary>质量压成一个三位数：0..6 = QualityCategory，7 = 这个 def 没有 CompQuality。</summary>
        internal static int QualityOf(Thing t)
        {
            try
            {
                if (t == null)
                {
                    return 7;
                }
                QualityCategory q;
                if (t.TryGetQuality(out q))
                {
                    int v = (int)q;
                    return v < 0 || v > 6 ? 7 : v;
                }
            }
            catch
            {
            }
            return 7;
        }

        /// <summary>
        /// 观看端：把镜像 pawn 的**非主手装备**对齐到线上那一份。
        /// 和 `MirrorGear.Sync`（主手）同一条纪律：
        ///   · 只给这张图上"我的人"（`Faction.IsPlayer`）—— 别人的兵那排按钮是灰的，
        ///     给他们造只会白吃 thingID 和内存，而且他们的真装备本来就该由整图片段说了算；
        ///   · 造出来的东西**不 Spawn**（`ThingMaker.MakeThing` 天生不 Spawn），摘的时候只走
        ///     `Pawn_EquipmentTracker.Remove`（ThingOwner.Remove，不 TryDrop、不落地图）。
        ///
        /// `allowRemove=false`（发送端清单被截断 / 这一轮字段不可信）时只补不删。
        /// </summary>
        internal static void SyncExtra(Pawn p, List<GearWire> want, bool allowRemove)
        {
            try
            {
                if (p == null || p.Destroyed || p.equipment == null)
                {
                    return;
                }
                if (p.Faction == null || !p.Faction.IsPlayer)
                {
                    return;
                }
                int n = want != null ? want.Count : 0;
                // 先把线上这些 def 解析出来（解析不出来的说明本端没装那个 mod）：
                // 这种时候**一条都不删**，只把能补的补上 —— 少了的那条不是"图主不要了"，是"我认不出来"。
                ThingDef[] defs = n > 0 ? new ThingDef[n] : NoDefs;
                bool[] matched = n > 0 ? new bool[n] : NoFlags;
                bool unknown = false;
                for (int i = 0; i < n; i++)
                {
                    ThingDef def = DefDatabase<ThingDef>.GetNamedSilentFail(want[i].Def ?? "");
                    if (def == null)
                    {
                        unknown = true;
                        BadDef("gxdef:" + want[i].Def, Prefix + " mirror gear: 本端没有这个 ThingDef（非主手装备），" +
                                                       "这一轮只补不删：" + want[i].Def);
                        continue;
                    }
                    defs[i] = def;
                }

                // ---- 1) 对得上的留着（打勾），对不上的摘掉 ----
                // 先把本地那几个收集出来再动它：`AllEquipmentListForReading` 就是 ThingOwner 里的
                // 那个 list 本身，边遍历边 Remove 会把它改乱。
                List<ThingWithComps> have = p.equipment.AllEquipmentListForReading;
                ThingWithComps primary = p.equipment.Primary;
                List<ThingWithComps> extra = null;
                if (have != null)
                {
                    for (int i = 0; i < have.Count; i++)
                    {
                        ThingWithComps eq = have[i];
                        if (eq == null || ReferenceEquals(eq, primary))
                        {
                            continue;   // 主手归 MirrorGear.Sync 管，这里一个字都不碰
                        }
                        if (extra == null)
                        {
                            extra = new List<ThingWithComps>(2);
                        }
                        extra.Add(eq);
                    }
                }
                bool remove = allowRemove && !unknown;
                if (extra != null)
                {
                    for (int i = 0; i < extra.Count; i++)
                    {
                        ThingWithComps eq = extra[i];
                        int hit = -1;
                        if (eq.def != null)
                        {
                            for (int k = 0; k < n; k++)
                            {
                                if (matched[k] || defs[k] == null)
                                {
                                    continue;
                                }
                                if (!ReferenceEquals(eq.def, defs[k]) ||
                                    !SameStuff(eq, want[k].Stuff ?? "") ||
                                    QualityOf(eq) != (want[k].QByte & 7))
                                {
                                    continue;
                                }
                                hit = k;
                                break;
                            }
                        }
                        if (hit >= 0)
                        {
                            matched[hit] = true;   // 这一件留着，别再补一遍
                            continue;
                        }
                        if (remove)
                        {
                            Strip(p, eq, "线上没有这件非主手装备");
                        }
                    }
                }

                // ---- 2) 线上有、本地没有的补上 ----
                for (int i = 0; i < n; i++)
                {
                    if (matched[i] || defs[i] == null)
                    {
                        continue;
                    }
                    ThingDef def = defs[i];
                    if (!def.HasComp<CompEquippable>())
                    {
                        // 没有 CompEquippable 的东西挂进 equipment 会被 GetGizmos 那条路 NRE
                        // （`eq.GetComp<CompEquippable>().GetVerbsCommands()`，Verse/Pawn_EquipmentTracker.cs:258）。
                        BadDef("gxcomp:" + def.defName, Prefix + " mirror gear: " + def.defName +
                                                         " 没有 CompEquippable，挂不进 equipment，跳过（非主手装备）");
                        continue;
                    }
                    if (def.equipmentType == EquipmentType.Primary)
                    {
                        // 主手归 MirrorGear.Sync 管（同上：`AddEquipment` 在已经有主手时会 Log.Error）。
                        BadDef("gxprimary:" + def.defName, Prefix + " mirror gear: " + def.defName +
                                                           " 是 Primary 装备，不走非主手这条路，跳过");
                        continue;
                    }
                    ThingWithComps made = Make(def, StuffFor(def, want[i].Stuff));
                    if (made == null)
                    {
                        continue;
                    }
                    SetQuality(made, want[i].QByte);
                    SuppressAddEquipment(p, made);
                    if (!p.equipment.Contains(made))
                    {
                        // TryAdd 没成功：不留半截状态（和 MirrorGear.Sync 里那条同一个理由）。
                        RimLog.Warning(Prefix + " mirror gear: AddEquipment 没生效（非主手）id=" + p.thingIDNumber +
                                       " def=" + def.defName);
                        DestroyQuietly(made);
                    }
                }
            }
            catch (Exception e)
            {
                Throttled("gearX:" + (p != null ? p.thingIDNumber : -1),
                          Prefix + " mirror gear: 非主手装备对齐失败: " + e.Message, true, 10000L);
            }
        }

        internal static readonly ThingDef[] NoDefs = new ThingDef[0];
        internal static readonly bool[] NoFlags = new bool[0];

        /// <summary>
        /// `p.equipment.AddEquipment(made)` 外面包的那层 `SuppressLocalIntercepts`
        /// （每个写入点自己写 try/finally —— 不另起第二套抑制标志，也不用委托闭包避免每包分配）。
        /// </summary>
        private static void SuppressAddEquipment(Pawn p, ThingWithComps made)
        {
            bool prev = PawnOrderService.SuppressLocalIntercepts;
            PawnOrderService.SuppressLocalIntercepts = true;
            try
            {
                p.equipment.AddEquipment(made);
            }
            finally
            {
                PawnOrderService.SuppressLocalIntercepts = prev;
            }
        }
        /// <summary>材料名对得上吗（两侧都拿 defName 比 —— 两端 ThingDef 实例不同源，不能比引用）。</summary>
        internal static bool SameStuff(Thing t, string stuffName)
        {
            string have = t != null && t.Stuff != null ? (t.Stuff.defName ?? "") : "";
            return string.Equals(have, stuffName ?? "", StringComparison.Ordinal);
        }

        /// <summary>
        /// 把线上一格质量写进造出来的那个 Thing。
        /// `SetQuality(q, null)` 的第二个参数传 null 是刻意的：传 ArtGenerationContext 会让
        /// `CompQuality.SetQuality` 顺手调 `CompArt.InitializeArt`（`RimWorld/CompQuality.cs`），
        /// 那会吃本端随机流、还会生成一份"艺术描述" —— 镜像端只显示，两样都不要。
        /// </summary>
        internal static void SetQuality(ThingWithComps t, byte qbyte)
        {
            int q = qbyte & 7;
            if (t == null || q > 6)
            {
                return;
            }
            try
            {
                CompQuality cq = t.compQuality;   // ThingWithComps 里那个缓存字段（InitializeComps 里填的）
                if (cq == null)
                {
                    return;   // 这个 def 本来没有 CompQuality：线上却说有质量，那就不改（别 Log.Error 刷屏）
                }
                cq.SetQuality((QualityCategory)q, null);
            }
            catch (Exception e)
            {
                BadDef("qual:" + (t.def != null ? t.def.defName : "?"),
                       Prefix + " mirror gear: 写质量失败: " + e.Message);
            }
        }

        /// <summary>
        /// 从 pawn 身上摘掉一把**只属于绘制/按钮**的装备。
        ///
        /// 只走 `Pawn_EquipmentTracker.Remove`（= `ThingOwner.Remove`）：它只把东西从 ThingOwner
        /// 里拿出来，**不 Spawn、不 TryDrop**，所以既不会进 listerThings / thingGrid，
        /// 也不会掉在地上被任何人捡走。销毁放在 Remove 之后：`CompEquippable.PostDestroy`
        /// 会判 `Holder.equipment.Primary == parent`（Verse/CompEquippable.cs:37-44），
        /// 先摘再毁，那个分支自然不成立。
        /// </summary>
        internal static void Strip(Pawn p, ThingWithComps eq, string why)
        {
            bool prev = PawnOrderService.SuppressLocalIntercepts;
            PawnOrderService.SuppressLocalIntercepts = true;
            try
            {
                p.equipment.Remove(eq);
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " mirror gear: remove failed id=" + p.thingIDNumber + ": " + e.Message);
            }
            finally
            {
                PawnOrderService.SuppressLocalIntercepts = prev;
            }
            DestroyQuietly(eq);
            Throttled("strip:" + p.thingIDNumber,
                      Prefix + " mirror gear: 摘掉镜像装备 pawn=" + (p.LabelShort ?? "?") +
                      " def=" + (eq != null && eq.def != null ? eq.def.defName : "?") + " 原因=" + why, false, 30000L);
        }

        /// <summary>
        /// `Thing.Destroy` 对 `destroyable == false` 的 def 会刷一条 Log.Error
        /// （`Verse/Thing.cs:1045-1049`，和 VisualRebuild 第 8 节"临时对象池"是同一件事），
        /// 那种 def 只丢引用交给 GC。非 Spawned 的 Destroy 会跳过 DeSpawn，只把
        /// mapIndexOrState 置 -2，不会反过来碰地图。
        /// </summary>
        internal static void DestroyQuietly(Thing t)
        {
            if (t == null)
            {
                return;
            }
            try
            {
                if (t.def != null && t.def.destroyable && !t.Destroyed)
                {
                    t.Destroy(DestroyMode.Vanish);
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " mirror gear: destroy failed: " + e.Message);
            }
        }

        internal static ThingWithComps Make(ThingDef def, ThingDef stuff)
        {
            try
            {
                // 约束 4：`PostMake()` 里 `startingHpRange.RandomInRange` 会吃本端随机流。
                // 种子的取法和 VisualRebuild.DrawThingFor 一致（同一个 def 每次造出来一样），
                // 但两处种的数不同：那边是"画一把枪"，这边是"挂一把枪"，互不影响也无所谓。
                Rand.PushState(def.shortHash * 397 + 0x6EA2);
                try
                {
                    Thing t = ThingMaker.MakeThing(def, stuff);
                    ThingWithComps twc = t as ThingWithComps;
                    if (twc == null)
                    {
                        DestroyQuietly(t);
                        return null;
                    }
                    // 耐久拉满：线上的 11 字节里没有耐久，造出来的默认值是
                    // startingHpRange 随机一段（可能 40%），枪的图标上会带一道磨损痕，骗人。
                    try
                    {
                        twc.HitPoints = twc.MaxHitPoints;
                    }
                    catch
                    {
                    }
                    return twc;
                }
                finally
                {
                    Rand.PopState();
                }
            }
            catch (Exception e)
            {
                BadDef("make:" + def.defName, Prefix + " mirror gear: MakeThing failed def=" +
                                               def.defName + ": " + e.Message);
                return null;
            }
        }

        /// <summary>
        /// `ThingMaker.MakeThing(def, stuff)` 的两个硬要求（Verse/ThingMaker.cs:10-24）：
        /// stuff 必须是 stuff、MadeFromStuff 的 def 必须有 stuff、不是 MadeFromStuff 的必须给 null。
        /// 三条都违反会怎样：前两条 Log.Error 之后回落到默认材料，第三条 Log.Error 之后把 stuff 清空。
        /// 这里提前处理，别让它在每 100 ms 的循环里刷屏。
        /// </summary>
        internal static ThingDef StuffFor(ThingDef def, string stuffName)
        {
            if (def == null || !def.MadeFromStuff)
            {
                return null;
            }
            ThingDef stuff = null;
            if (!string.IsNullOrEmpty(stuffName))
            {
                stuff = DefDatabase<ThingDef>.GetNamedSilentFail(stuffName);
            }
            if (stuff == null || !stuff.IsStuff)
            {
                stuff = GenStuff.DefaultStuffFor(def);
            }
            return stuff;
        }

        internal static void BadDef(string key, string text)
        {
            if (BadDefs.Contains(key))
            {
                return;
            }
            if (BadDefs.Count > 64)
            {
                BadDefs.Clear();
            }
            BadDefs.Add(key);
            RimLog.Warning(text);
        }

        internal static void Throttled(string key, string text, bool warning, long gapMs)
        {
            try
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                long last;
                if (WarnAt.TryGetValue(key, out last) && now - last < gapMs)
                {
                    return;
                }
                if (WarnAt.Count > 400)
                {
                    WarnAt.Clear();
                }
                WarnAt[key] = now;
                if (warning)
                {
                    RimLog.Warning(text);
                }
                else
                {
                    RimLog.Message(text);
                }
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// 镜像 pawn 的**穿着 apparel**（schema=7）。
    ///
    /// 为什么必须是"真 Apparel"而不是画一层假的：衣着画面由原版自己画 ——
    /// `PawnRenderTree` 是按 `pawn.apparel.WornApparel` 里的**真 Thing** 建节点的
    /// （`Verse/PawnRenderTree.cs` 的 apparel 节点 + `Apparel.WornGraphicPath` / `Apparel.DrawColor`），
    /// 装备页/健康页那一列也是遍历 `pawn.apparel.WornApparel`。没有真 Apparel，
    /// 镜像上的人永远是"进图那一刻那一身"（整图片段带来的旧衣服，之后不再更新），
    /// 换装/掉头盔/捡护甲/扒尸体在镜像上全看不见。
    ///
    /// ---- 三条硬约束（和 `MirrorGear` 那四条同源）--------------------------------------------
    /// 1) 造出来的 Apparel **不许进地图**：`ThingMaker.MakeThing` 天生不 Spawn；挂上去只走
    ///    `Pawn_ApparelTracker.Wear(ap, dropReplacedApparel: false)` —— 注意第二个参数**必须** false：
    ///    `Wear` 的默认分支在 `pawn.Map != null` 时会 `TryDrop(旧衣服)`（`RimWorld/Pawn_ApparelTracker.cs:118-140`），
    ///    那就是**真把一件衣服丢到地图上**（进 listerThings / thingGrid，还能被捡、被存进下一份地图片段）。
    ///    传 false 走的是 `Remove(ap)` 那一支（ThingOwner.Remove，不 Spawn、不 TryDrop）。
    /// 2) 摘的时候只走 `pawn.apparel.Remove(ap)` + `MirrorGear.DestroyQuietly(ap)`：
    ///    不碰 `TryDrop` / `DropAll`（那两个都是 `wornApparel.TryDrop(...)` → `GenDrop.TryDropSpawn`）。
    /// 3) `Rand.PushState`：`Thing.PostMake → ThingIDMaker.GiveIDTo` 之外的随机项
    ///    （`CompColorable.Initialize` 的 colorGenerator 随机色、`Thing.PostPostMake` 的 randomStyle 抽取）
    ///    都会吃本端随机流，和 `MirrorGear.Make` 同一条纪律，一起压在 `Make` 里。
    ///
    /// ---- 和整图片段自带那些旧衣服怎么共存 --------------------------------------------------
    /// 整图片段（进图快照）里每个人本来就穿着当时的衣服。这里**不做"只加不减"**：
    /// 那样会越穿越多（图主脱了外套，镜像上还挂着）；而是按 (def, stuff, 质量) 对齐 ——
    /// 对得上的留着原地（不重建、不闪）、线上没有的摘掉销毁、线上有本地没有的才造一件。
    /// 对**不确定**的情况（本端没有那个 def / 发送端被上限截断）一律只补不删。
    ///
    /// ---- 为什么所有 pawn 都同步（不像 equipment 那样只给 Faction.IsPlayer）------------
    /// equipment/技能是为了"按钮"（按钮只对玩家可控的人有意义，别人的兵那排是灰的），
    /// 而 apparel 是**画面**：旁观者的敌人、客人、俘虏的衣着同样要跟得上图主。
    /// 唯一例外是 `kindDef.destroyGearOnDrop` 的兵种（机械体/虫族这类）：
    /// `Pawn.DropAndForbidEverything` 在倒地时会把它们的 apparel `DestroyAll()`（`Verse/Pawn.cs:2893-2895`），
    /// 我们造的衣服会在每 100 ms 被"造出来 → 被原版销毁 → 再造"地抖，那种人直接不同步。
    /// </summary>
    internal static class MirrorWear
    {
        private const string Prefix = "[PeaceOrWar]";

        /// <summary>一条"穿着"（线上 7 字节，见文件头"装备与状态"）。</summary>
        internal struct WearWire
        {
            public string Def;
            public string Stuff;
            /// <summary>bit0-2 质量（7=没有），bit3 带颜色，bit4 = WornByCorpse。</summary>
            public byte QByte;
            public string Style;
            public byte R;
            public byte G;
            public byte B;
        }

        internal const byte FlagColor = 8;
        internal const byte FlagCorpse = 16;
        internal const byte QualityMask = 7;

        /// <summary>一个人最多同步几件穿着。原版全身最多 8~9 件（头/身/腿/脚 + 附加件），16 是余量。</summary>
        internal const int MaxWearPerPawn = 16;

        private static int _wearCapWarned;

        /// <summary>
        /// 图主端：这个人这一身（`pawn.apparel.WornApparel` 全量）。
        /// 取数失败 → 清空 + truncated=true（接收端只补不删），绝不留半份清单。
        /// </summary>
        internal static void Collect(Pawn p, List<WearWire> into, out bool truncated)
        {
            truncated = false;
            if (into == null)
            {
                return;
            }
            into.Clear();
            try
            {
                if (p == null || p.apparel == null)
                {
                    return;
                }
                List<Apparel> worn = p.apparel.WornApparel;
                if (worn == null || worn.Count == 0)
                {
                    return;
                }
                for (int i = 0; i < worn.Count; i++)
                {
                    Apparel ap = worn[i];
                    if (ap == null || ap.def == null)
                    {
                        continue;
                    }
                    string name = ap.def.defName;
                    if (string.IsNullOrEmpty(name))
                    {
                        continue;
                    }
                    if (into.Count >= MaxWearPerPawn)
                    {
                        truncated = true;
                        _wearCapWarned++;
                        PawnStateService.WarnThrottled("wearCap:" + p.thingIDNumber,
                                                       Prefix + " mirror wear: id=" + p.thingIDNumber + " 穿着 " +
                                                       worn.Count + " 件，超过上限 " + MaxWearPerPawn +
                                                       " 件，多出来的这一轮不发（这一轮三条装备清单只补不删；累计 " +
                                                       _wearCapWarned + " 次）");
                        break;
                    }
                    WearWire w;
                    w.Def = name;
                    w.Stuff = ap.Stuff != null ? (ap.Stuff.defName ?? "") : "";
                    byte q = (byte)(MirrorGear.QualityOf(ap) & 7);
                    if (ap.WornByCorpse)
                    {
                        q |= FlagCorpse;
                    }
                    byte r = 0;
                    byte g = 0;
                    byte b = 0;
                    CompColorable cc = ap.TryGetComp<CompColorable>();
                    if (cc != null && cc.Active)
                    {
                        // 只有"玩家/风格真给这件东西上了色"才发颜色；没上色的走 def/stuff 推出来的颜色，
                        // 那种情况下镜像端造出来的东西自己就对（不用多 3 个字节）。
                        Color c = cc.Color;
                        r = ToByte(c.r);
                        g = ToByte(c.g);
                        b = ToByte(c.b);
                        q |= FlagColor;
                    }
                    w.QByte = q;
                    ThingStyleDef style = ap.StyleDef;
                    w.Style = style != null ? (style.defName ?? "") : "";
                    w.R = r;
                    w.G = g;
                    w.B = b;
                    into.Add(w);
                }
            }
            catch (Exception e)
            {
                into.Clear();
                truncated = true;
                MirrorGear.Throttled("wearCollect:" + (p != null ? p.thingIDNumber : -1),
                                     Prefix + " mirror wear: 采集穿着失败 id=" + (p != null ? p.thingIDNumber : -1) +
                                     ": " + e.Message, true, 10000L);
            }
        }

        private static byte ToByte(float v)
        {
            int n = (int)(v * 255f + 0.5f);
            if (n < 0)
            {
                return 0;
            }
            return n > 255 ? (byte)255 : (byte)n;
        }

        /// <summary>
        /// 观看端：把镜像 pawn 的穿着对齐到线上那一份。幂等：对得上的那天衣服原样不动
        /// （不重建、不闪、不吃 thingID），所以 10 Hz 反复调也只有"真的换了衣服"那一次会分配。
        /// </summary>
        internal static void Sync(Pawn p, List<WearWire> want, bool allowRemove)
        {
            try
            {
                if (p == null || p.Destroyed || p.apparel == null)
                {
                    return;
                }
                if (p.kindDef != null && p.kindDef.destroyGearOnDrop)
                {
                    // 这种兵种一倒地就 `DropAndForbidEverything → apparel.DestroyAll()`（原版只有 mechanoid
                    // 和 drone 是这一档，`Data/Core/.../Races_Mechanoid.xml`、`Odyssey/.../PawnKinds_Drones.xml`
                    // —— 它们本来就不穿衣服）。2026-12-10 起 `PawnOrder.Patch_MirrorApparelNoDestroyAll`
                    // 已经把镜像人的 DestroyAll 挡住了，所以这里**不再是防抖动的必需品**，只留作兜底：
                    // 万一那道闸被撤掉、或者某个 mod 的 humanlike 兵种是这一档，至少不会每 100 ms
                    // 造一件、被销毁、再造一件。要放开这条（让这一档也同步穿着），删掉这个 if 即可。
                    return;
                }
                int n = want != null ? want.Count : 0;
                ThingDef[] defs = n > 0 ? new ThingDef[n] : MirrorGear.NoDefs;
                bool[] matched = n > 0 ? new bool[n] : MirrorGear.NoFlags;
                ThingStyleDef[] styleDefs = n > 0 ? new ThingStyleDef[n] : NoStyles;
                bool unknown = false;
                for (int i = 0; i < n; i++)
                {
                    ThingDef def = DefDatabase<ThingDef>.GetNamedSilentFail(want[i].Def ?? "");
                    if (def == null)
                    {
                        unknown = true;
                        MirrorGear.BadDef("wdef:" + want[i].Def,
                                          Prefix + " mirror wear: 本端没有这个 ThingDef（穿着），这一轮只补不删：" +
                                          want[i].Def);
                        continue;
                    }
                    if (!def.IsApparel)
                    {
                        unknown = true;
                        MirrorGear.BadDef("wnotapparel:" + want[i].Def,
                                          Prefix + " mirror wear: " + want[i].Def + " 不是 apparel（IsApparel=false），" +
                                          "跳过且这一轮只补不删");
                        continue;
                    }
                    defs[i] = def;
                    styleDefs[i] = ResolveStyle(want[i].Style);
                }

                // ---- 1) 本地穿着里有、线上没有的 → 摘掉（含整图片段带来的旧衣服）----
                List<Apparel> worn = p.apparel.WornApparel;
                List<Apparel> drop = null;
                bool lookChanged = false;
                if (worn != null && worn.Count > 0)
                {
                    for (int i = 0; i < worn.Count; i++)
                    {
                        Apparel ap = worn[i];
                        int hit = -1;
                        if (ap != null && ap.def != null)
                        {
                            for (int k = 0; k < n; k++)
                            {
                                if (matched[k] || defs[k] == null)
                                {
                                    continue;
                                }
                                if (!ReferenceEquals(ap.def, defs[k]) ||
                                    !MirrorGear.SameStuff(ap, want[k].Stuff ?? "") ||
                                    MirrorGear.QualityOf(ap) != (want[k].QByte & QualityMask))
                                {
                                    continue;
                                }
                                hit = k;
                                break;
                            }
                        }
                        if (hit >= 0)
                        {
                            matched[hit] = true;
                            // 外观位（风格/颜色/腐烂）变了就地改，不重建：换色/换风格不该让衣服闪一下。
                            if (ApplyLook(ap, want[hit], styleDefs[hit]))
                            {
                                lookChanged = true;
                            }
                            continue;
                        }
                        if (allowRemove && !unknown)
                        {
                            if (drop == null)
                            {
                                drop = new List<Apparel>(2);
                            }
                            drop.Add(ap);
                        }
                    }
                }
                if (drop != null)
                {
                    for (int i = 0; i < drop.Count; i++)
                    {
                        StripWear(p, drop[i], "线上没有这件穿着");
                    }
                }

                // ---- 2) 线上有、本地没有的 → 造一件穿上 ----
                for (int i = 0; i < n; i++)
                {
                    if (matched[i] || defs[i] == null)
                    {
                        continue;
                    }
                    ThingDef def = defs[i];
                    // 这两个判断是原版 `Pawn_ApparelTracker.Wear` 自己会做的（做不过去它会 Log.Warning
                    // 然后 return，见 RimWorld/Pawn_ApparelTracker.cs:104-116）：提前挡掉，别让它每
                    // 100 ms 刷一行 warning，也别白造一个 Thing 再销毁。口径和原版逐字一致
                    // （原版 `Apparel.PawnCanWear` 就是 `def.IsApparel && def.apparel.PawnCanWear`）。
                    if (!ApparelUtility.HasPartsToWear(p, def))
                    {
                        MirrorGear.BadDef("wnoparts:" + def.defName,
                                          Prefix + " mirror wear: 镜像人身上没有 " + def.defName +
                                          " 需要的身体部位（HasPartsToWear=false），这件不同步");
                        continue;
                    }
                    if (!def.apparel.PawnCanWear(p, true))
                    {
                        MirrorGear.BadDef("wnocanwear:" + def.defName,
                                          Prefix + " mirror wear: 镜像人不能穿 " + def.defName +
                                          "（PawnCanWear=false），这件不同步");
                        continue;
                    }
                    ThingWithComps made = MirrorGear.Make(def, MirrorGear.StuffFor(def, want[i].Stuff));
                    Apparel ap = made as Apparel;
                    if (ap == null)
                    {
                        MirrorGear.DestroyQuietly(made);
                        continue;
                    }
                    ApplyLook(ap, want[i], styleDefs[i]);
                    Wear(p, ap, def.defName);
                }

                if (lookChanged)
                {
                    // 只改颜色/风格的那几件：把绘制缓存打脏（`SetAllGraphicsDirty` + 技能缓存失效），
                    // 否则衣着图还是按旧的 (路径, 颜色) 缓存画（见 ApplyLook 的说明）。纯显示，不 tick。
                    p.apparel.Notify_ApparelChanged();
                }
            }
            catch (Exception e)
            {
                MirrorGear.Throttled("wear:" + (p != null ? p.thingIDNumber : -1),
                                     Prefix + " mirror wear: 对齐失败 id=" + (p != null ? p.thingIDNumber : -1) +
                                     ": " + e.Message, true, 10000L);
            }
        }

        private static readonly ThingStyleDef[] NoStyles = new ThingStyleDef[0];

        /// <summary>风格名 → ThingStyleDef（本端没有就返回 null，语义是"没有风格"，不当成错误）。</summary>
        private static ThingStyleDef ResolveStyle(string styleName)
        {
            if (string.IsNullOrEmpty(styleName))
            {
                return null;
            }
            return DefDatabase<ThingStyleDef>.GetNamedSilentFail(styleName);
        }

        /// <summary>
        /// 把线上一格"外观"写进那件 Apparel：风格（决定颜色与衣着图）、玩家上的颜色、尸体色。
        /// 只改显示相关的东西，不动耐久、不动耐久上限。
        /// 返回 true = 真的改过 —— 调用方要据此 `Notify_ApparelChanged()` 把绘制缓存打脏：
        /// 衣着图是 `GraphicDatabase.Get&lt;Graphic_Multi&gt;(path, shader, size, apparel.DrawColor)`
        /// 按 (路径, 着色器, 颜色) 缓存的（`RimWorld/ApparelGraphicRecordGetter.cs:31`），
        /// 改色/改风格不 dirty 就还是画旧图。
        /// </summary>
        private static bool ApplyLook(Apparel ap, WearWire w, ThingStyleDef style)
        {
            bool changed = false;
            try
            {
                // 风格：线上没有就**显式清掉** —— `Thing.PostPostMake` 对 def.randomStyle 的东西会随机抽一个
                // （Verse/Thing.cs:788-792），不清掉镜像上就会穿一身图主那边没有的花色。
                ThingStyleDef wantStyle = style;
                if (!ReferenceEquals(ap.StyleDef, wantStyle))
                {
                    if (wantStyle == null || ap.compStyleable != null)
                    {
                        ap.StyleDef = wantStyle;   // 没 CompStyleable 时设非空会 Log.Warning（ThingStyleHelper.SetStyleDef）
                        changed = true;
                    }
                }
                bool wantCorpse = (w.QByte & FlagCorpse) != 0;
                if (ap.WornByCorpse != wantCorpse)
                {
                    ap.WornByCorpse = wantCorpse;   // 只影响绘制色（PawnRenderUtility.GetRottenColor）
                    changed = true;
                }
                if ((w.QByte & FlagColor) != 0)
                {
                    CompColorable cc = ap.TryGetComp<CompColorable>();
                    if (cc != null)
                    {
                        Color want = new Color(w.R / 255f, w.G / 255f, w.B / 255f, 1f);
                        if (!cc.Active || cc.Color.r != want.r || cc.Color.g != want.g || cc.Color.b != want.b)
                        {
                            // SetColor 自己会判"一样就不动"，并且只改色 + Notify_ColorChanged（不 tick）。
                            cc.SetColor(want);
                            changed = true;
                        }
                    }
                }
            }
            catch (Exception e)
            {
                MirrorGear.BadDef("wlook:" + (ap != null && ap.def != null ? ap.def.defName : "?"),
                                  Prefix + " mirror wear: 写外观失败: " + e.Message);
            }
            return changed;
        }

        /// <summary>
        /// 把造出来的一件穿上。
        /// `dropReplacedApparel: false` 是**硬要求**（见类注释约束 1）：默认的 true 在
        /// `pawn.Map != null` 时会把冲突的那件 `TryDrop` 到地上（`RimWorld/Pawn_ApparelTracker.cs:118-140`）。
        /// 外面再包一层 `SuppressLocalIntercepts`：这是"同步图主的状态"，不是玩家点的操作，
        /// 镜像流的同步写入一律不许被 PawnOrder 那套拦截器当成操作再发一条命令回图主
        /// （同一个开关、同一个理由，见 `PawnOrderService.SuppressLocalIntercepts` 的注释）。
        /// </summary>
        private static void Wear(Pawn p, Apparel ap, string defName)
        {
            bool prev = PawnOrderService.SuppressLocalIntercepts;
            PawnOrderService.SuppressLocalIntercepts = true;
            try
            {
                p.apparel.Wear(ap, false);
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " mirror wear: Wear 失败 id=" + p.thingIDNumber + " def=" + defName +
                               ": " + e.Message);
            }
            finally
            {
                PawnOrderService.SuppressLocalIntercepts = prev;
            }
            if (!p.apparel.Contains(ap))
            {
                // TryAdd 没进去（body part 冲突 / 已经穿着同层的东西）：不留幽灵。
                MirrorGear.DestroyQuietly(ap);
                MirrorGear.Throttled("wearfail:" + p.thingIDNumber,
                                     Prefix + " mirror wear: Wear 没生效 id=" + p.thingIDNumber +
                                     " def=" + defName + "（WornApparelCount=" + p.apparel.WornApparelCount + "）",
                                     true, 10000L);
            }
        }

        /// <summary>
        /// 摘掉一件**只属于显示**的穿着。只走 `pawn.apparel.Remove`（= ThingOwner.Remove）：
        /// 不 Spawn、不 TryDrop（TryDrop / DropAll 那条路会 `GenDrop.TryDropSpawn` → 真进地图）。
        /// </summary>
        private static void StripWear(Pawn p, Apparel ap, string why)
        {
            if (ap == null)
            {
                return;
            }
            string defName = ap.def != null ? ap.def.defName : "?";
            bool prev = PawnOrderService.SuppressLocalIntercepts;
            PawnOrderService.SuppressLocalIntercepts = true;
            try
            {
                p.apparel.Remove(ap);
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " mirror wear: remove failed id=" + p.thingIDNumber + ": " + e.Message);
            }
            finally
            {
                PawnOrderService.SuppressLocalIntercepts = prev;
            }
            MirrorGear.DestroyQuietly(ap);
            MirrorGear.Throttled("wstrip:" + p.thingIDNumber,
                                 Prefix + " mirror wear: 摘掉镜像穿着 pawn=" + (p.LabelShort ?? "?") +
                                 " def=" + defName + " 原因=" + why, false, 30000L);
        }
    }

    /// <summary>
    /// 镜像 pawn 的**技能清单 + 冷却 + 次数**（schema=7）。
    ///
    /// ---- 为什么只同步 `Pawn_AbilityTracker.abilities` 这一份 --------------------------------
    /// 原版按钮来自 `Pawn_AbilityTracker.AllAbilitiesForReading`（`RimWorld/Pawn_AbilityTracker.cs:17-90`），
    /// 那个列表是**好几个来源拼出来**的：
    ///   · `abilities`（本类同步的这一份）—— `GainAbility`/`RemoveAbility` 维护的，图主后来学的技能在这里；
    ///   · `hediff.def.abilities` + `hediff.AllAbilitiesForReading` —— 镜像端的 hediff 由
    ///     `HealthSync.ApplyAligned` 按 defName 对齐，来源已经在了；
    ///   · `equipment.Primary` 上的 `CompEquippableAbility`、`apparel.WornApparel` 的
    ///     `AllAbilitiesForReading` —— 这两样由 schema=5 / schema=7 的装备与穿着对齐，来源也已经在了；
    ///   · 王室/王道/变异体那些（`pawn.royalty` / `pawn.Ideo` / `pawn.mutant`）—— 跟着整图片段来。
    /// 所以**只发 tracker 自己那一份**：别的来源在镜像端会自动"算"出同样的东西，重复发只会
    /// 在镜像上多出一个按钮（同一个 def 两条来源 = 两个 Command_Ability）。
    ///
    /// ---- 冷却/次数为什么必须发 ------------------------------------------------------------
    /// `Command_Ability.GizmoOnGUI` 画的冷却条读 `CooldownTicksRemaining` / `CooldownTicksTotal`，
    /// `Command_Ability.DisabledCheck → Ability.GizmoDisabled` 判的"现在能不能放"读
    /// `CanCooldown` 与 `OnCooldown` 两个属性、以及"吃次数且次数已经用完"（`UsesCharges` + `charges`）
    /// （`RimWorld/Ability.cs`）。
    /// 镜像端不 tick（`Pawn_AbilityTracker.AbilitiesTick` 不会跑），所以冷却永远停在进图那一刻 ——
    /// 图主那边技能刚放完，镜像上按钮还是亮的，点了才知道不行。
    ///
    /// ---- 写的是什么、不是什么 --------------------------------------------------------------
    /// · 写的：`abilities` 清单（`GainAbility`/`RemoveAbility`，原版入口）、
    ///   `inCooldown`/`cooldownEndTick`/`cooldownDuration`（private，反射写）、
    ///   `charges`（公开 setter `RemainingCharges`）、`maxCharges`（public 字段）。
    /// · 不写的：不 `Activate`、不下 job、不建 VerbTracker 之外的任何世界状态。
    ///   玩家点镜像上的技能按钮走的仍然是 `PawnOrder.Patch_MirrorAbility`（拦下来发命令给图主）。
    /// · `cooldownEndTick` 写的是**本端** `GenTicks.TicksGame + 线上给的那个剩余值` ——
    ///   两端的 TicksGame 不是一个时钟，图主的绝对 tick 搬过来没有意义（见文件头那一节）。
    /// </summary>
    internal static class MirrorAbility
    {
        private const string Prefix = "[PeaceOrWar]";

        /// <summary>一条"技能"（线上 7 字节，见文件头"装备与状态"）。</summary>
        internal struct AbilityWire
        {
            public string Def;
            /// <summary>剩余冷却 tick（0 = 不在冷却）。</summary>
            public ushort Remaining;
            /// <summary>这次冷却一共多久（冷却条的分母）。</summary>
            public ushort Duration;
            /// <summary>剩余次数 0..254；255 = 这个技能不吃次数。</summary>
            public byte Charges;
            public byte MaxCharges;
        }

        /// <summary>一个人最多同步几个技能。原版一人 0~4 个，16 是给 mod 留的余量。</summary>
        internal const int MaxAbilitiesPerPawn = 16;

        internal const byte NoCharges = 255;

        private static int _abilityCapWarned;

        /// <summary>
        /// 图主端：这个人 tracker 自己那份技能清单 + 每条的冷却/次数。
        /// 取数失败 → 清空 + truncated=true（接收端只补不删）。
        /// </summary>
        internal static void Collect(Pawn p, List<AbilityWire> into, out bool truncated)
        {
            truncated = false;
            if (into == null)
            {
                return;
            }
            into.Clear();
            try
            {
                if (p == null || p.abilities == null)
                {
                    return;
                }
                List<Ability> list = p.abilities.abilities;
                if (list == null || list.Count == 0)
                {
                    return;
                }
                for (int i = 0; i < list.Count; i++)
                {
                    Ability a = list[i];
                    if (a == null || a.def == null)
                    {
                        continue;
                    }
                    string name = a.def.defName;
                    if (string.IsNullOrEmpty(name))
                    {
                        continue;
                    }
                    if (into.Count >= MaxAbilitiesPerPawn)
                    {
                        truncated = true;
                        _abilityCapWarned++;
                        PawnStateService.WarnThrottled("abCap:" + p.thingIDNumber,
                                                       Prefix + " mirror ability: id=" + p.thingIDNumber + " 有 " +
                                                       list.Count + " 个技能，超过上限 " + MaxAbilitiesPerPawn +
                                                       " 个，多出来的这一轮不发（这一轮三条装备清单只补不删；累计 " +
                                                       _abilityCapWarned + " 次）");
                        break;
                    }
                    AbilityWire w;
                    w.Def = name;
                    int rem = 0;
                    int dur = 0;
                    try
                    {
                        // 两个都是只读属性：CooldownTicksRemaining = max(cooldownEndTick - TicksGame, 0)，
                        // CooldownTicksTotal = cooldownDuration。**只读**，不推进任何状态。
                        rem = a.CooldownTicksRemaining;
                        dur = a.CooldownTicksTotal;
                    }
                    catch
                    {
                    }
                    w.Remaining = ClampUShort(rem);
                    w.Duration = ClampUShort(dur);
                    if (a.UsesCharges)
                    {
                        w.Charges = ClampByte(a.RemainingCharges);
                        w.MaxCharges = ClampByte(a.maxCharges);
                    }
                    else
                    {
                        w.Charges = NoCharges;
                        w.MaxCharges = 0;
                    }
                    into.Add(w);
                }
            }
            catch (Exception e)
            {
                into.Clear();
                truncated = true;
                MirrorGear.Throttled("abCollect:" + (p != null ? p.thingIDNumber : -1),
                                     Prefix + " mirror ability: 采集技能失败 id=" + (p != null ? p.thingIDNumber : -1) +
                                     ": " + e.Message, true, 10000L);
            }
        }

        private static ushort ClampUShort(int v)
        {
            if (v <= 0)
            {
                return 0;
            }
            return v > 65535 ? (ushort)65535 : (ushort)v;
        }

        private static byte ClampByte(int v)
        {
            if (v <= 0)
            {
                return 0;
            }
            // 254 是上界：255 留给"这个技能不吃次数"这个哨兵值。
            return v >= 254 ? (byte)254 : (byte)v;
        }

        private static readonly AbilityDef[] NoAbilityDefs = new AbilityDef[0];

        /// <summary>
        /// 观看端：把镜像 pawn 的技能清单对齐到线上那一份，并写进冷却/次数。
        /// 只给这张图上"我的人"（`Faction.IsPlayer`）—— `Pawn_AbilityTracker.GetGizmos`
        /// 第一句就是 `pawn.IsColonistPlayerControlled || ...`（`RimWorld/Pawn_AbilityTracker.cs:150-160`），
        /// 别人的兵根本不会长出按钮；而且给他们 GainAbility 会白吃本端 Ability 唯一号。
        /// </summary>
        internal static void Sync(Pawn p, List<AbilityWire> want, bool allowRemove)
        {
            try
            {
                if (p == null || p.Destroyed || p.abilities == null)
                {
                    return;
                }
                if (p.Faction == null || !p.Faction.IsPlayer)
                {
                    return;
                }
                int n = want != null ? want.Count : 0;
                AbilityDef[] defs = n > 0 ? new AbilityDef[n] : NoAbilityDefs;
                bool unknown = false;
                for (int i = 0; i < n; i++)
                {
                    AbilityDef def = DefDatabase<AbilityDef>.GetNamedSilentFail(want[i].Def ?? "");
                    if (def == null)
                    {
                        unknown = true;
                        MirrorGear.BadDef("abdef:" + want[i].Def,
                                          Prefix + " mirror ability: 本端没有这个 AbilityDef（技能），这一轮只补不删：" +
                                          want[i].Def);
                        continue;
                    }
                    defs[i] = def;
                }

                // 下面是**同步写入**：整段包一层 `SuppressLocalIntercepts`（同一个开关、同一个理由 ——
                // 这是"同步图主的状态"，不是玩家点的操作；见 PawnOrderService.SuppressLocalIntercepts 注释）。
                bool prevSuppress = PawnOrderService.SuppressLocalIntercepts;
                PawnOrderService.SuppressLocalIntercepts = true;
                try
                {
                    // ---- 1) 本地有、线上没有的 → 摘掉 ----
                    if (allowRemove && !unknown)
                    {
                        List<Ability> list = p.abilities.abilities;
                        List<AbilityDef> drop = null;
                        if (list != null && list.Count > 0)
                        {
                            for (int i = 0; i < list.Count; i++)
                            {
                                Ability a = list[i];
                                if (a == null || a.def == null)
                                {
                                    continue;
                                }
                                bool found = false;
                                for (int k = 0; k < n; k++)
                                {
                                    if (defs[k] != null && ReferenceEquals(a.def, defs[k]))
                                    {
                                        found = true;
                                        break;
                                    }
                                }
                                if (!found)
                                {
                                    if (drop == null)
                                    {
                                        drop = new List<AbilityDef>(2);
                                    }
                                    drop.Add(a.def);
                                }
                            }
                        }
                        if (drop != null)
                        {
                            try
                            {
                                for (int i = 0; i < drop.Count; i++)
                                {
                                    // 原版入口：只从 tracker 自己那份里 Remove + Notify_TemporaryAbilitiesChanged
                                    // （RimWorld/Pawn_AbilityTracker.cs:118-127）。不销毁 Ability 对象、
                                    // 不碰 hediff/apparel 那些来源。
                                    p.abilities.RemoveAbility(drop[i]);
                                }
                            }
                            catch (Exception e)
                            {
                                MirrorGear.Throttled("abRemove:" + p.thingIDNumber,
                                                     Prefix + " mirror ability: RemoveAbility 失败 id=" + p.thingIDNumber +
                                                     ": " + e.Message, true, 10000L);
                            }
                        }
                    }

                    // ---- 2) 线上有、本地没有的 → GainAbility；都有的 → 写冷却/次数 ----
                    for (int i = 0; i < n; i++)
                    {
                        AbilityDef def = defs[i];
                        if (def == null)
                        {
                            continue;
                        }
                        // includeTemporary 默认 false = 只在 tracker 自己那份里找 —— 这正是我们要对齐的那一份
                        // （hediff/apparel 派生出来的技能由它们自己那条路来）。
                        Ability ab = p.abilities.GetAbility(def);
                        if (ab == null)
                        {
                            try
                            {
                                // 原版入口：AbilityUtility.MakeAbility + Add + Notify_TemporaryAbilitiesChanged
                                // （RimWorld/Pawn_AbilityTracker.cs:106-115）。
                                p.abilities.GainAbility(def);
                            }
                            catch (Exception e)
                            {
                                MirrorGear.Throttled("abGain:" + p.thingIDNumber,
                                                     Prefix + " mirror ability: GainAbility 失败 id=" + p.thingIDNumber +
                                                     " def=" + def.defName + ": " + e.Message, true, 10000L);
                            }
                            ab = p.abilities.GetAbility(def);
                            if (ab == null)
                            {
                                continue;   // 没加上（原版那边拒了）：下一轮再来，不留半截
                            }
                        }
                        ApplyCooldown(ab, want[i]);
                    }
                }
                finally
                {
                    PawnOrderService.SuppressLocalIntercepts = prevSuppress;
                }
            }
            catch (Exception e)
            {
                MirrorGear.Throttled("ab:" + (p != null ? p.thingIDNumber : -1),
                                     Prefix + " mirror ability: 对齐失败 id=" + (p != null ? p.thingIDNumber : -1) +
                                     ": " + e.Message, true, 10000L);
            }
        }

        // ---- Ability 的三个 private 冷却字段（反编译取证：RimWorld/Ability.cs）----
        //   private bool inCooldown;  private int cooldownDuration;  private int cooldownEndTick;
        // 公开面上只有 CooldownTicksRemaining / CooldownTicksTotal 两个**只读**属性、
        // StartCooldown(ticks) 和 ResetCooldown() 两个方法；`StartCooldown` 会把 charges 重设成
        // maxCharges（RimWorld/Ability.cs），所以不能拿它来"摆"一个显示用的冷却 —— 只能写字段。
        private static bool _coolLooked;
        private static FieldInfo _fInCooldown;
        private static FieldInfo _fCooldownEnd;
        private static FieldInfo _fCooldownDur;

        private static bool EnsureCooldownFields()
        {
            if (_coolLooked)
            {
                return _fInCooldown != null && _fCooldownEnd != null && _fCooldownDur != null;
            }
            _coolLooked = true;
            try
            {
                BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                Type t = typeof(Ability);
                _fInCooldown = t.GetField("inCooldown", flags);
                _fCooldownEnd = t.GetField("cooldownEndTick", flags);
                _fCooldownDur = t.GetField("cooldownDuration", flags);
                if (_fInCooldown == null || _fCooldownEnd == null || _fCooldownDur == null)
                {
                    RimLog.Warning(Prefix + " mirror ability: Ability 的冷却字段找不到（inCooldown/cooldownEndTick/" +
                                   "cooldownDuration），技能冷却不同步（技能按钮本身照常显示）");
                    return false;
                }
                RimLog.Message(Prefix + " mirror ability: 已接上 Ability 的冷却字段（inCooldown/cooldownEndTick/" +
                               "cooldownDuration），只写显示用");
                return true;
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " mirror ability: 查冷却字段失败: " + e.Message);
                return false;
            }
        }

        /// <summary>
        /// 写一条技能的冷却与次数。fail-open：字段找不到就只显示技能按钮、不显示冷却
        /// （按钮本身仍然有用），绝不因为反射失败把整条包的应用路径带崩。
        /// </summary>
        private static void ApplyCooldown(Ability ab, AbilityWire w)
        {
            try
            {
                // 次数：RemainingCharges 有公开 setter，maxCharges 是 public 字段，都不用反射。
                if (w.Charges == NoCharges)
                {
                    if (ab.maxCharges != 0)
                    {
                        ab.maxCharges = 0;   // 图主那边这个技能不吃次数 → UsesCharges 也要是 false
                    }
                }
                else
                {
                    if (ab.maxCharges != w.MaxCharges)
                    {
                        ab.maxCharges = w.MaxCharges;
                    }
                    if (ab.RemainingCharges != w.Charges)
                    {
                        ab.RemainingCharges = w.Charges;
                    }
                }
                if (!EnsureCooldownFields())
                {
                    return;
                }
                int rem = w.Remaining;
                bool wantIn = rem > 0;
                bool haveIn = (bool)_fInCooldown.GetValue(ab);
                if (haveIn != wantIn)
                {
                    _fInCooldown.SetValue(ab, wantIn);
                }
                if (!wantIn)
                {
                    return;   // 不在冷却：cooldownEndTick/cooldownDuration 没人读（CooldownTicksRemaining 先判 inCooldown）
                }
                // 剩余值 → 本端绝对 tick。两端的 TicksGame 不是一个时钟，所以这里只能用**本端**的。
                int wantEnd = GenTicks.TicksGame + rem;
                int haveEnd = (int)_fCooldownEnd.GetValue(ab);
                if (haveEnd != wantEnd)
                {
                    _fCooldownEnd.SetValue(ab, wantEnd);
                }
                int wantDur = w.Duration;
                int haveDur = (int)_fCooldownDur.GetValue(ab);
                if (haveDur != wantDur)
                {
                    _fCooldownDur.SetValue(ab, wantDur);
                }
            }
            catch (Exception e)
            {
                MirrorGear.Throttled("abCool:" + (ab != null && ab.def != null ? ab.def.defName : "?"),
                                     Prefix + " mirror ability: 写冷却失败: " + e.Message, true, 10000L);
            }
        }
    }

    /// <summary>
    /// 镜像 pawn 的**灵能：神经热 + 灵能焦点**（schema=8）。
    ///
    /// ---- 为什么必须同步（反编译取证见文件头那一节）-----------------------------------------
    /// 镜像端原版那颗 `Command_Psycast`（Psycast 的技能按钮）灰不灰，读的是镜像 pawn 自己的
    /// `psychicEntropy`：
    ///   · `RimWorld/Command_Psycast.cs:38-56 DisabledCheck()`
    ///       `pawn.GetPsylinkLevel() 小于 def.level` → 灰（灵能等级，见下面 SyncPsylinkLevel）
    ///       `psychicEntropy.WouldOverflowEntropy(def.EntropyGain + 已排队) → 灰`（读 currentEntropy+limitEntropyAmount）
    ///   · `RimWorld/Psycast.cs:155-182 GizmoDisabled()`
    ///       `def.PsyfocusCost + 已排队 > CurrentPsyfocus + 0.0005f` → 灰（读 currentPsyfocus）
    ///       `def.level > MaxAbilityLevel`（按 PsyfocusBand 取表，读 currentPsyfocus）→ 灰
    /// 左下角那条仪表（`PsychicEntropyGizmo`）画的也是这几个字段，
    /// `Pawn.cs:3406-3408` 决定它出不出现（`NeedToShowGizmo` 读 EntropyValue）。
    /// schema≤7 一个字节都没传，于是镜像上永远是整图片段那一刻的旧值。
    ///
    /// ---- 写什么、怎么写、为什么不能走公开 setter ----------------------------------------------
    ///   · `limitEntropyAmount` 是 **public 字段**，直接写（`WouldOverflowEntropy` 的总闸 + 锁图标）。
    ///   · `targetPsyfocus` 走原版 `SetPsyfocusTarget(float)`（内部 clamp 0..1）。
    ///   · `currentPsyfocus` 走原版 `OffsetPsyfocusDirectly(want - have)` —— 它只有一句
    ///     `currentPsyfocus = Mathf.Clamp(currentPsyfocus + offset, 0, 1)`（`Pawn_PsychicEntropyTracker.cs:326-329`），
    ///     拿差值喂它就是精确赋值（含初始值 -1f 那种情况：-1 + (want+1) = want）。**不用** `GainPsyfocus`：
    ///     那个乘 `MeditationUtility.PsyfocusGainPerTick`，是"冥想涨焦点"的语义。
    ///   · `currentEntropy` 没有干净的公开 setter：`TryAddEntropy` 会
    ///       `EntropyThresholdSounds[Severity].PlayOneShot(...)`（镜像端放音效）、
    ///       可能 `Messages.Message("MessageWentOverPsychicEntropyLimit")`（镜像端弹红字）、
    ///       遍历 hediff 调 `Notify_EntropyGained`、而且 `WouldOverflowEntropy` 会**拒绝**写——
    ///     所以只能反射写那个 private float（`_fEntropy`，取不到就整条 fail-open，只不写神经热）。
    ///   · `lastMeditationTick`（`IsCurrentlyMeditating`，10 tick 的时间窗）**不传**：那是"正在冥想"这个
    ///     瞬时状态，只喂床/告警/图主端 AI（`Alert_UnusableMeditationFocus`、`JobGiver_Meditate`），
    ///     而且两端 TicksGame 不是一个时钟，搬过来没有意义。
    ///   · `ticksSinceLastMote`、`psylinkCached`/`psychicSensitivityCached` 都是纯派生/缓存，不传。
    ///
    /// ---- 只写"本端自己人" ----------------------------------------------------------------
    /// `p.Faction.IsPlayer` 且 `p.psychicEntropy != null` 才写（用户 2026-12-10 定的口径）。
    /// 别人的兵那颗 `Command_Psycast` 根本不会出现（`Pawn_AbilityTracker.GetGizmos` 第一句就是
    /// `pawn.IsColonistPlayerControlled || ...`），写了也没有人看。
    ///
    /// ---- 灵能等级（`Hediff_Psylink.level`）不占新字段 ---------------------------------------
    /// 见 `SyncPsylinkLevel`：`HealthSync` 已经把这条 hediff 同步过来了（按 defName + part），
    /// 但它只写 `severityInt`，而 `GetPsylinkLevel()` 读的是 `Hediff_Level.level`；镜像端不 tick，
    /// 所以 `level` 永远停在默认值 1。这里在 `HealthSync` 之后从 severity 还原 —— 不另造 hediff、
    /// 不多发一个字节。
    /// </summary>
    internal static class MirrorPsy
    {
        private const string Prefix = "[PeaceOrWar]";

        /// <summary>一条灵能状态（线上固定 7 字节，见文件头"灵能与神经热"）。</summary>
        internal struct PsyWire
        {
            /// <summary>bit0 = 图主有 tracker；bit1 = limitEntropyAmount。其余位这一版保留 0。</summary>
            public byte Flags;
            /// <summary>`currentEntropy` × 100（0..655.35）。</summary>
            public ushort Entropy;
            /// <summary>`currentPsyfocus` × 65535（0..1）。</summary>
            public ushort Psyfocus;
            /// <summary>`targetPsyfocus` × 65535（0..1）。</summary>
            public ushort Target;
        }

        /// <summary>图主这个人有 `Pawn_PsychicEntropyTracker`（王室 DLC + 血肉生物才有）。</summary>
        internal const byte FlagHasTracker = 1;
        /// <summary>`limitEntropyAmount`：神经热上限的开关（锁图标 + WouldOverflowEntropy 的总闸）。</summary>
        internal const byte FlagLimitEntropy = 2;

        /// <summary>线上分辨率（1/65535 ≈ 1.5e-5）之上留一点余量，用来判"要不要重写"。</summary>
        private const float PsyfocusTolerance = 0.00002f;

        /// <summary>神经热的线上分辨率是 0.01，容差取半步 —— 只是防浮点噪声反复重写。</summary>
        private const float EntropyTolerance = 0.002f;

        /// <summary>
        /// 图主端：这个人这一刻的神经热 / 焦点 / 期望焦点 / 上限开关。只读，全是公开属性
        /// （`EntropyValue` / `CurrentPsyfocus` / `TargetPsyfocus` / `limitEntropyAmount`），
        /// 没有反射、不推进任何状态。
        /// </summary>
        internal static PsyWire Collect(Pawn p)
        {
            PsyWire w;
            w.Flags = 0;
            w.Entropy = 0;
            w.Psyfocus = 0;
            w.Target = 0;
            try
            {
                if (p == null)
                {
                    return w;
                }
                Pawn_PsychicEntropyTracker t = p.psychicEntropy;
                if (t == null)
                {
                    // 没装王室 DLC / 不是血肉生物：这个人身上根本没有这个 tracker。
                    // bit0=0，接收端据此"一个字都不改"（不是"清零"）。
                    return w;
                }
                w.Flags = FlagHasTracker;
                if (t.limitEntropyAmount)
                {
                    w.Flags |= FlagLimitEntropy;
                }
                w.Entropy = ToUShort100(t.EntropyValue);
                w.Psyfocus = ToUShort01(t.CurrentPsyfocus);
                w.Target = ToUShort01(t.TargetPsyfocus);
            }
            catch (Exception e)
            {
                // 取数失败 = "我不知道"（bit0=0），接收端不动任何字段。fail-open。
                w.Flags = 0;
                w.Entropy = 0;
                w.Psyfocus = 0;
                w.Target = 0;
                MirrorGear.Throttled("psyCollect:" + (p != null ? p.thingIDNumber : -1),
                                     Prefix + " mirror psy: 采集灵能失败 id=" + (p != null ? p.thingIDNumber : -1) +
                                     ": " + e.Message, true, 10000L);
            }
            return w;
        }

        private static ushort ToUShort100(float v)
        {
            if (!(v > 0f))
            {
                return 0;   // 含 NaN / 负值
            }
            float scaled = v * 100f + 0.5f;
            if (scaled >= 65535f)
            {
                return 65535;
            }
            return (ushort)scaled;
        }

        private static ushort ToUShort01(float v)
        {
            if (!(v > 0f))
            {
                return 0;   // currentPsyfocus 的初值是 -1f，这里一起兜住
            }
            if (v >= 1f)
            {
                return 65535;
            }
            return (ushort)(v * 65535f + 0.5f);
        }

        /// <summary>
        /// 观看端：把镜像 pawn 的神经热 / 焦点 / 期望焦点 / 上限开关对齐到线上那一份。
        /// 幂等：值一样就一次都不写（10 Hz 反复调也只有真变了才动）。
        /// 写入全部包 `SuppressLocalIntercepts`（同一套纪律：这是"同步图主的状态"，不是玩家点的操作；
        /// 现在这几个 setter 还没有 Harmony 拦截，将来加了也不会变成"每包发一条命令"）。
        /// </summary>
        internal static void Sync(Pawn p, PsyWire w)
        {
            try
            {
                if (p == null || p.Destroyed)
                {
                    return;
                }
                Pawn_PsychicEntropyTracker t = p.psychicEntropy;
                if (t == null)
                {
                    return;   // 镜像人身上没有这个 tracker（王室 DLC 没装 / 非血肉）：没得写
                }
                if (p.Faction == null || !p.Faction.IsPlayer)
                {
                    return;   // 只写"这张镜像图上算我的人"（别人的兵那排按钮是灰的，写了也没人看）
                }
                if ((w.Flags & FlagHasTracker) == 0)
                {
                    // 图主那边这个人没有 tracker（或者这一轮采集失败）：**一个字都不改**，
                    // 不是"清零" —— 清零会把镜像上本来对的仪表抹成 0。
                    return;
                }
                bool wantLimit = (w.Flags & FlagLimitEntropy) != 0;
                float wantEntropy = w.Entropy / 100f;
                float wantPsyfocus = w.Psyfocus / 65535f;
                float wantTarget = w.Target / 65535f;

                bool prevSuppress = PawnOrderService.SuppressLocalIntercepts;
                PawnOrderService.SuppressLocalIntercepts = true;
                try
                {
                    if (t.limitEntropyAmount != wantLimit)
                    {
                        t.limitEntropyAmount = wantLimit;   // public 字段，不用反射
                    }
                    WriteEntropy(t, wantEntropy);
                    float havePsyfocus = t.CurrentPsyfocus;
                    if (Mathf.Abs(havePsyfocus - wantPsyfocus) > PsyfocusTolerance)
                    {
                        // 只看差值的公开入口（内部就一句 Clamp(cur + offset, 0, 1)），
                        // 传差值等于精确赋值；初值 -1f 那种情况也成立。
                        t.OffsetPsyfocusDirectly(wantPsyfocus - havePsyfocus);
                    }
                    if (Mathf.Abs(t.TargetPsyfocus - wantTarget) > PsyfocusTolerance)
                    {
                        t.SetPsyfocusTarget(wantTarget);
                    }
                }
                finally
                {
                    PawnOrderService.SuppressLocalIntercepts = prevSuppress;
                }
            }
            catch (Exception e)
            {
                MirrorGear.Throttled("psy:" + (p != null ? p.thingIDNumber : -1),
                                     Prefix + " mirror psy: 对齐失败 id=" + (p != null ? p.thingIDNumber : -1) +
                                     ": " + e.Message, true, 10000L);
            }
        }

        // ---- currentEntropy 是 private float，只能反射写（公开入口都有副作用，见类注释）----
        private static bool _entropyLooked;
        private static FieldInfo _fEntropy;

        private static void WriteEntropy(Pawn_PsychicEntropyTracker t, float want)
        {
            if (Mathf.Abs(t.EntropyValue - want) <= EntropyTolerance)
            {
                return;
            }
            if (!_entropyLooked)
            {
                _entropyLooked = true;
                try
                {
                    _fEntropy = typeof(Pawn_PsychicEntropyTracker).GetField(
                        "currentEntropy", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                    if (_fEntropy == null)
                    {
                        RimLog.Warning(Prefix + " mirror psy: Pawn_PsychicEntropyTracker.currentEntropy 找不到，" +
                                       "神经热不同步（灵能焦点/技能按钮的其它判据照常）");
                    }
                    else
                    {
                        RimLog.Message(Prefix + " mirror psy: 已接上 Pawn_PsychicEntropyTracker.currentEntropy（只写显示用）");
                    }
                }
                catch (Exception e)
                {
                    RimLog.Warning(Prefix + " mirror psy: 查 currentEntropy 失败: " + e.Message);
                }
            }
            if (_fEntropy == null)
            {
                return;   // fail-open：神经热不写，焦点那几项照写
            }
            try
            {
                _fEntropy.SetValue(t, want);
            }
            catch (Exception e)
            {
                MirrorGear.Throttled("psyEntropy:" + (t.Pawn != null ? t.Pawn.thingIDNumber : -1),
                                     Prefix + " mirror psy: 写神经热失败: " + e.Message, true, 10000L);
            }
        }

        /// <summary>
        /// 把镜像端 `Hediff_Psylink.level` 从 severity 还原回来（**不发新字段、不造新 hediff**）。
        ///
        /// 取证：
        ///   · `Hediff_Level.TickInterval`（`Verse/Hediff_Level.cs:32-36`）= `Severity = level;`
        ///     —— 原版靠 tick 把两者绑住；
        ///   · `PsychicAmplifier` 的 def 自己就写着 `initialSeverity = 1`，旁边那句注释是
        ///     "Severity is bound to level of implant"，min 0 / max 6
        ///     （Core/Defs/HediffDefs/Hediffs_Psycasts.xml）；
        ///   · `PawnUtility.GetPsylinkLevel`（`RimWorld/PawnUtility.cs:1096-1107`）累加的是 **`level`**；
        ///   · 90 号包的伤病段（`HealthSync`）只写 `severityInt`（`WriteSeverity`），**不写 `level`**；
        ///     而且镜像 pawn 不 tick ⇒ `level` 永远停在 `Hediff_Level` 的默认值 1。
        /// 所以"图主升到 6 级、镜像端还是 1 级 ⇒ `Command_Psycast` 说'需要更高灵能等级'把按钮灰掉"
        /// 就是这么来的。这里在 `HealthSync.ApplyAligned` 之后把 `level` 补上。
        ///
        /// 为什么不调 `ChangeLevel` / `SetLevelTo`：`Hediff_Psylink.ChangeLevel` 会
        /// `TryGiveAbilityOfLevel`（随机给技能 + `Find.LetterStack.ReceiveLetter` 弹信），镜像端两样都不要
        /// ——技能清单已经由 `MirrorAbility` 按图主那份对齐。只写 `level` 字段则什么都不触发。
        /// 什么时候写：只给"本端自己人"（与 `Sync` 同一口径）；`level` 已经对得上就一次都不写。
        /// </summary>
        internal static void SyncPsylinkLevel(Pawn p)
        {
            try
            {
                if (p == null || p.Destroyed || p.health == null || p.health.hediffSet == null)
                {
                    return;
                }
                if (p.Faction == null || !p.Faction.IsPlayer)
                {
                    return;
                }
                List<Hediff> list = p.health.hediffSet.hediffs;
                if (list == null || list.Count == 0)
                {
                    return;
                }
                for (int i = 0; i < list.Count; i++)
                {
                    Hediff_Psylink ps = list[i] as Hediff_Psylink;
                    if (ps == null || ps.def == null)
                    {
                        continue;
                    }
                    int want = Mathf.RoundToInt(ps.Severity);
                    int hi = (int)ps.def.maxSeverity;
                    int lo = (int)ps.def.minSeverity;
                    if (hi > 0 && want > hi)
                    {
                        want = hi;
                    }
                    if (want < lo)
                    {
                        want = lo;
                    }
                    if (want < 0)
                    {
                        want = 0;
                    }
                    if (ps.level == want)
                    {
                        continue;
                    }
                    bool prevSuppress = PawnOrderService.SuppressLocalIntercepts;
                    PawnOrderService.SuppressLocalIntercepts = true;
                    try
                    {
                        ps.level = want;
                    }
                    finally
                    {
                        PawnOrderService.SuppressLocalIntercepts = prevSuppress;
                    }
                    MirrorGear.Throttled("psylink:" + p.thingIDNumber,
                                         Prefix + " mirror psy: 灵能等级按 severity 还原 pawn=" + (p.LabelShort ?? "?") +
                                         " level=" + want, false, 30000L);
                }
            }
            catch (Exception e)
            {
                MirrorGear.Throttled("psylink:" + (p != null ? p.thingIDNumber : -1),
                                     Prefix + " mirror psy: 还原灵能等级失败: " + e.Message, true, 10000L);
            }
        }
    }

    internal static class PawnStateService
    {
        private const string Prefix = "[PeaceOrWar]";

        /// <summary>90。号段 90–99 里的第一个。别在 Messages.cs 里再定义一遍（那边不许动）。</summary>
        internal const byte IdPawnState = Ids.PawnState;   // 值的唯一来源是 Ids.cs，这里只是别名，别再改值。

        /// <summary>
        /// 字段布局版本。改了下面任何字段就 +1（老包会被丢掉，不会读出垃圾）。
        ///   1 → 2（2026-12-08 上旬）：想法从"每条 1 字节（只有 defName 索引）"变成
        ///   "每条 3 字节（defName 索引 + 阶段号 + 心情点数）"，理由见文件头。
        ///   2 → 3（2026-12-08 本版）：包头加 hostTick(8)+round(2)+seq(4)，每人记录加 fragIndex(1)，
        ///   伤病不再截断改分片，pflags 位重新编号。**两个方向都安全**：收发两端的第一件事都是读
        ///   这个字节并比对，不等就整包丢掉（不会按错的布局继续读，所以不会错位）。
        ///   3 → 4（2026-12-08 晚）：需求段从"7 个定死的 byte"换成"1 字节条数 + 每条 2 字节
        ///   （defName 索引进本包名字表 + 现值）"，见文件头"需求为什么带 defName"。
        ///   同样两个方向都安全（schema 不等 → 整包丢，不会错位）；代价是跨版本两端互相看不见
        ///   对方的**人物状态**，直到两边都升级 —— 这就是改布局必须付的账。
        ///   4 → 5（2026-12-08 更晚）：每个人记录的**尾部**追加 11 字节
        ///   "主手武器 + 手里拿的东西"（见文件头"武器 / 手里拿的东西"一节的字段表）。
        ///   追加在最后、形状固定（没有条件读），所以：
        ///     · 老版本收到新包：schema 5 ≠ 4 → 整包丢（`OnWireBody` 第一件事就是比对），
        ///       结果是"老版本观看端看不到任何人物状态"，但**不会读错布局、不会错位、不会崩**；
        ///     · 新版本收到老包：schema 4 ≠ 5 → 同样整包丢，老图主的流也不会被误读。
        ///   也就是说这条包跨版本是"互相看不见"，而不是"半对半错"。改这个字节之前先读这段。
        ///   5 → 6（2026-12-09）：每个人记录的**尾部**再追加 1 字节 `flightFactor`
        ///   （0..255 → pawn.flight.PositionOffsetFactor 0..1，见文件头"飞行偏移为什么只发一个
        ///   0..255 的 float"）。同样追加在最后、形状固定（无条件读，没有条件分支读），所以：
        ///     · 老版本（schema=5）收到新包：schema 6 ≠ 5 → `OnWireBody` 第一件事就整包丢，
        ///       **不会**按 5 的布局去读一个多出 1 字节的记录（记录长度是自描述的条数 + 固定字段，
        ///       多读/少读都会错位 —— 靠的就是这道 schema 闸，所以它必须在记录之前）；
        ///     · 新版本（schema=6）收到老包：schema 5 ≠ 6 → 同样整包丢。
        ///   代价照旧：升级过渡期两端互相看不见对方的**人物状态**（不是崩溃，不是错位）。
        ///   滚动升级期间的可见症状：未升级的一端"人物面板全空 + 悬停没内容"，直到两端同版本。
        ///   6 → 7（2026-12-09）：每个人记录的标量段**尾部**再追加一段"装备与状态"（穿着 apparel /
        ///   非主手 equipment / 技能 + 冷却 + 次数，见文件头"装备与状态为什么也要跟着这条包发"）。
        ///   形状是"3 个条数字节 + 各自定长记录"，同样无条件读，所以：
        ///     · 老版本（schema=6）收到新包：schema 7 ≠ 6 → `OnWireBody` 第一件事就整包丢，
        ///       **不会**按 6 的布局去读一个标量段尾部多出一大截的记录 —— 靠的还是这道 schema 闸，
        ///       所以它必须在记录之前（`OnWireBody` 里那一行就是全部防线）；
        ///     · 新版本（schema=7）收到老包：schema 6 ≠ 7 → 同样整包丢。
        ///   代价照旧：滚动升级过渡期两端互相看不见对方的**人物状态**（不是崩溃，不是错位）。
        ///   日志会明确写出两边的版本号（`pawn state: schema X != Y ...`，10 秒一条），
        ///   排查"人物面板全空"先看这一行。
        ///   7 → 8（2026-12-10）：每个人记录的标量段**尾部**再追加固定 7 字节"灵能与神经热"
        ///   （`psyFlags` + `currentEntropy` + `currentPsyfocus` + `targetPsyfocus`，见文件头
        ///   "灵能与神经热为什么也要同步"）。同样追加在最后、形状固定（无条件读），所以：
        ///     · 老版本（schema=7）收到新包：schema 8 ≠ 7 → `OnWireBody` 第一件事就整包丢，
        ///       **不会**按 7 的布局去读一个尾部多出 7 字节的记录 —— 靠的还是这道 schema 闸；
        ///     · 新版本（schema=8）收到老包：schema 7 ≠ 8 → 同样整包丢。
        ///   另外这一版**没有新字段**的那一半：`Hediff_Psylink.level` 由接收端从 severity 还原
        ///   （`MirrorPsy.SyncPsylinkLevel`），所以"灵能等级"不用再加字节。
        ///   代价照旧：滚动升级过渡期两端互相看不见对方的**人物状态**（不是崩溃，不是错位）。
        /// </summary>
        private const byte Schema = 8;

        /// <summary>kind：0 = 人包（伤病/需求/体征/心情/工作），1 = 覆盖层（进度条 + 摘要）。</summary>
        private const byte KindPawns = 0;
        private const byte KindOverlay = 1;

        /// <summary>
        /// 我方 body 的硬预算 1000。口径：LiteNetLib InitialMtu(1024) − 1 消息号 − 22 预留。
        /// 22 字节是给 LiteNetLib 自己的包头结构留的；这个值和 60 Hz 那条流用的 StateBodyBudget=1000
        /// 一致（那个值已经实测不触发 TooBigPacketException）。
        /// **不要按 1023 写死**：InitialMtu=1024 只是起始值，MTU 会自己长到 MaxPacketSize=1432
        /// （MaxUnreliableDataSize=1431），所以 1000 是保守下限，不是协议常量。
        /// </summary>
        private const int BodyBudget = 1000;

        /// <summary>
        /// 包头 23 字节：schema1 + kind1 + tile4 + hostTick8 + round2 + seq4 + part1 + parts1 + flags1。
        /// 改这里必须同步 WriteHeaderPart / ReadHeaderPart（或 Handle 里那段读头）。
        /// </summary>
        private const int HeaderBytes = 23;

        /// <summary>
        /// 一条伤编码后的字节数。改字段时**必须**一起改这个数（它只用来算预算）。
        /// </summary>
        private const int HediffBytes = 18;

        /// <summary>
        /// 一个人最多拆几片（理由和算式见文件头"分包上限怎么算"）。8 片 ≈ 330 条伤。
        /// 超过就不是"分包"能解决的了（属于极端 mod），置 pflags.bit5 并打日志，不再静默切。
        /// </summary>
        private const int MaxFragmentsPerPawn = 8;

        /// <summary>一个人最多带几条想法。想法给界面看，24 条足够，多了会把包撑爆。</summary>
        private const int MaxThoughtsPerPawn = 24;

        /// <summary>社交对每几条大包发一次（10 = 1 Hz）。理由见文件头。</summary>
        private const int SocialEvery = 10;

        /// <summary>包头的 part/parts 是 1 字节：一轮最多 255 个包。超了只发前 255 个并大声报。</summary>
        private const int MaxPartsPerRound = 255;

        /// <summary>
        /// **每个人**每秒最多发几个 90 号包 —— **用户 2026-12-08 定的数**。
        /// 现状用量（每个人、理论上界）：10 轮/秒（HealthSync.IntervalMs=100）× MaxFragmentsPerPawn(8) 片
        ///   = **80 片/秒** ≤ 100，所以这道闸**在当前参数下永远不会触发**；它是给"以后把
        ///   MaxFragmentsPerPawn 往上调"留的余量（8→11 片就是 110/秒，8→13 片就是 130/秒），
        ///   不是"现状超标了来救火"。详细算式见 SendMap 之前那段"硬预算闸"的注释。
        /// 口径：只数人包（kind 0）里的**分片记录**；覆盖层（kind 1，进度条/摘要）不是按人发的，不计。
        /// 超出预算时**推迟到下一轮，不减少总量**（90 号每轮都是整份快照，下一轮会重走一遍这条路）。
        /// </summary>
        private const int MaxPacketsPerPawnPerSecond = 100;

        /// <summary>预算窗口切成 10 个槽，每槽 100 ms —— 和发送节拍（HealthSync.IntervalMs = 100）同粒度。</summary>
        private const int BudgetSlotMs = 100;

        /// <summary>1 秒窗口 = 10 个 100 ms 槽。</summary>
        private const int BudgetSlots = 1000 / BudgetSlotMs;

        /// <summary>
        /// 一个人连续被推迟多少轮就报"积压"（WarnThrottled，**不丢数据**）。
        /// 依据：上限 100 片/秒，而一个人每一轮最多只能消耗 MaxFragmentsPerPawn=8 片，
        /// 把 100 用满要 100/8 = 12.5 → 13 轮；取 20 轮（2 秒）= 理论最坏清空时间的 1.5 倍。
        /// 超过它就不是"排队"而是"这个人的分片数真的超预算"，必须有人看见。
        /// </summary>
        private const int MaxDeferRoundsPerPawn = 20;

        // 人记录里 pflags 的位（schema 3 重新编号，和 schema 2 的 flags 不兼容，别照抄老值）
        private const byte PawnFlagHasScalars = 1;         // 这一片带标量段（只有 fragIndex=0）
        private const byte PawnFlagFragLast = 2;           // 这个人的最后一片
        private const byte PawnFlagHasJob = 4;
        private const byte PawnFlagHasMental = 8;
        private const byte PawnFlagHasVitals = 16;
        /// <summary>清单不完整（片数超上限 / 序号溢出）→ 这一轮这个人的伤病只补不删。</summary>
        private const byte PawnFlagTruncated = 32;
        /// <summary>想法清单被截断了（超过 MaxThoughtsPerPawn）→ 这一轮想法只补不删。</summary>
        private const byte PawnFlagThoughtsTruncated = 64;
        /// <summary>
        /// 装备清单被截断了（穿着 / 非主手装备 / 技能里任何一条超过上限，schema=7）→
        /// 这一轮这三条清单**只补不删**。宁可留一件旧的，也不能因为"这一轮没发全"把人扒光。
        /// </summary>
        private const byte PawnFlagGearTruncated = 128;

        // 包 flags 的位
        private const byte PacketFlagHasPairs = 1;

        // 伤记录里 hflags 的位
        private const byte HediffFlagPermanent = 1;

        /// <summary>
        /// 每个地块一条通道：一个 SeqCounter（一包一个号）+ 轮次 + 这一轮的 hostTick。
        /// 和老的 SnapshotSeq 分开是刻意的：
        ///   · Round 在"没人看这块地"时会归零（下一个进图的人第一轮就带社交全表）；
        ///   · Seq **绝不归零**，只在会话 Reset 时清 —— 观看者进出之后 seq 若从头来，
        ///     他这个端记着的 lastSeq 会把新包全判成旧包（IsNewer 直接 false），画面就冻住了。
        /// </summary>
        private sealed class Channel
        {
            public readonly SeqCounter Seq = new SeqCounter();
            public int Round;
            public long HostTick;
        }

        private static readonly Dictionary<int, Channel> Channels = new Dictionary<int, Channel>();

        private static Channel ChannelOf(int tile)
        {
            Channel ch;
            if (!Channels.TryGetValue(tile, out ch))
            {
                ch = new Channel();
                Channels[tile] = ch;
            }
            return ch;
        }

        /// <summary>图主这一刻的 TicksGame；拿不到就 0（0 也是合法值，只是不参与新旧比较）。</summary>
        private static long HostTickNow()
        {
            try
            {
                if (Find.TickManager != null)
                {
                    return Find.TickManager.TicksGame;
                }
            }
            catch
            {
            }
            return 0L;
        }

        private static readonly List<Pawn> Pawns = new List<Pawn>();
        private static readonly List<Pawn> Humans = new List<Pawn>();
        private static readonly Comparison<Pawn> ById = (a, b) => a.thingIDNumber.CompareTo(b.thingIDNumber);

        // 解包端复用的容器（每包清一次，别在高频路径上 new）
        private static readonly List<HediffRec> ApplyHediffs = new List<HediffRec>();
        /// <summary>解包端：一个人这一包的**全部**需求（defName + 现值）。每人清一次，读完立刻落地。</summary>
        private static readonly List<MirrorStream.NeedWire> RxNeeds = new List<MirrorStream.NeedWire>(16);
        private static readonly List<MirrorStream.VitalWire> ApplyVitals = new List<MirrorStream.VitalWire>();
        private static readonly List<MirrorStream.BarWire> ApplyBars = new List<MirrorStream.BarWire>();
        private static readonly List<MirrorStream.VitalNoteWire> ApplyNotes = new List<MirrorStream.VitalNoteWire>();
        /// <summary>解包端：一个人这一包的想法清单（每人清一次，交给 MoodSync.ApplyThoughts 立刻用完）。</summary>
        private static readonly List<MoodSync.MoodThoughtWire> ApplyThoughtWires = new List<MoodSync.MoodThoughtWire>();
        private static readonly Dictionary<string, long> LoggedAt = new Dictionary<string, long>(StringComparer.Ordinal);

        private static long NowMs()
        {
            return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        // ============================================================================================
        // 路由：走 WireRegistry 注册制（2026-12-08 起，不再挂裸 PacketReceived 钩子）
        // ============================================================================================

        private static bool _registered;

        /// <summary>
        /// 注册一次就够：Session.cs 的链尾 else 会把不认得的号交给 WireRegistry.Dispatch(id, peer, body)，
        /// 90 号不在那条 78 分支的 if/else 链里，所以能到这里。
        /// 走 **RegisterStateStream**（板块 2 给 90 号留的专用入口，也是"裸钩子交接点"）：
        /// 它会把路由标签规范成 state.stream，并打一行 `state.stream handed over to the registry` +
        /// 一行 `WireRegistry.Describe()` —— 这样启动日志里能直接看到 90 挂上了，不会再出现
        /// `wire msgId=90 has no registered handler`。
        /// 为什么从"裸钩子"改成注册制：
        ///   · 裸钩子（net.PacketReceived +=）会跟 Session.OnPacket 抢同一个包，而且每次重连都是新的
        ///     NetManager，必须靠"每帧比对实例"重挂，断线期间会漏挂；
        ///   · 注册表是进程级静态的，重连不用重挂，而且"谁处理 90"只有一个答案。
        /// 用 byte[] 版（不是 BinaryReader 版）是为了**转发原包**：图主是客户端时要把同一份 body 转给
        /// 这块地的观看者，那需要原始字节，而不是一个已经被读掉半截的流。
        /// 失败（返回 false）只可能是号段撞车或空 handler：每帧重试并限频报错，绝不静默。
        /// </summary>
        internal static void EnsureRegistered()
        {
            // IsRegistered 是廉价的一次字典查（加锁，但 10 Hz 一次可以忽略）：
            // 它兜住 WireRegistry.Clear()（整局重开/测试）之后"注册没了但标记还在"的情况，
            // 免得 90 号静默变成没人处理的丢包。
            if (_registered && WireRegistry.IsRegistered(IdPawnState))
            {
                return;
            }
            _registered = WireRegistry.RegisterStateStream(OnWireBody);
            if (!_registered)
            {
                WarnThrottled("reg", Prefix + " pawn state: WireRegistry.RegisterStateStream refused " +
                                       "(see the wire register error above); will retry");
            }
        }

        /// <summary>
        /// WireRegistry 交过来的 body（**已经剥掉 1 字节消息号**）。转发的也是同一份字节，
        /// 所以 seq/hostTick/round 原样保留，下游各自的闸照样生效。
        /// 解析失败只影响这一个包：外层 Dispatch 已经按 msgId 兜住了异常，这里再兜一层是为了把
        /// "哪个地块的哪个 kind 坏了"写进日志。
        /// </summary>
        private static void OnWireBody(NetPeer from, byte[] body)
        {
            if (body == null || body.Length < HeaderBytes)
            {
                return;
            }
            try
            {
                using (MemoryStream ms = new MemoryStream(body, false))
                {
                    using (BinaryReader r = new BinaryReader(ms, System.Text.Encoding.UTF8))
                    {
                        byte schema = r.ReadByte();
                        if (schema != Schema)
                        {
                            // 老版本的包 / 新版本遇到老包：整包丢掉，绝不按错的布局继续读（否则就是错位）。
                            // 这一行是**唯一**防线，所以它必须把两边的版本号都写出来：
                            //   · 看到 "schema 6 != 7"：对端是本端之前的版本（没升级）；
                            //   · 看到 "schema 7 != 6"：对端比本端新（本端没升级）。
                            // 症状是这一端"人物面板全空 + 悬停没内容"（不是崩溃、不是错位），
                            // 直到两端同版本。10 秒一条（WarnThrottled），不会刷屏也不会被埋。
                            WarnThrottled("schema", Prefix + " pawn state: schema " + schema + " != " + Schema +
                                                     ", packet dropped (version mismatch) —— 90 号两端 schema " +
                                                     "不一致：本端=" + Schema + " 对端=" + schema +
                                                     "，这一端看不到对方的人物状态，两端要同版本");
                            return;
                        }
                        byte kind = r.ReadByte();
                        int tile = r.ReadInt32();
                        if (tile < 0)
                        {
                            return;
                        }
                        long hostTick = r.ReadInt64();
                        ushort round = r.ReadUInt16();
                        int seq = r.ReadInt32();

                        // 图主是客户端时的转发半段：主机、这块地不是我的 → 按观看名单把**原始 body** 转出去。
                        if (Session.IsServer && MirrorStream.OwnedMapOf(tile) == null)
                        {
                            MirrorStream.RelayBodyToViewersOf(tile, from, IdPawnState, body, DeliveryMethod.Unreliable);
                        }
                        if (MirrorStream.MirrorMapOf(tile) == null)
                        {
                            // 我没在看这块地：转完就走。
                            return;
                        }

                        bool sameRound;
                        if (!AcceptPacket(tile, hostTick, round, seq, out sameRound))
                        {
                            return;
                        }

                        byte part = r.ReadByte();
                        byte parts = r.ReadByte();
                        byte flags = r.ReadByte();
                        if (kind == KindPawns)
                        {
                            ReadPawns(tile, r, hostTick, round, (flags & PacketFlagHasPairs) != 0);
                        }
                        else if (kind == KindOverlay)
                        {
                            ReadOverlay(tile, r);
                        }
                        else
                        {
                            WarnThrottled("kind" + kind, Prefix + " pawn state: unknown kind " + kind);
                        }
                        if (parts > 1 && RimLog.DiagOn)
                        {
                            RimLog.Message(Prefix + " pawn state: tile=" + tile + " part " + (part + 1) + "/" + parts +
                                           " tick=" + hostTick + " round=" + round + " seq=" + seq +
                                           (sameRound ? " (same round)" : ""));
                        }
                    }
                }
            }
            catch (Exception e)
            {
                WarnThrottled("wire", Prefix + " pawn state: body parse failed: " + e.Message);
            }
        }

        // ============================================================================================
        // 新旧判定（这一层就是"可自纠错"）：包级闸 + 记录级闸
        // ============================================================================================

        /// <summary>
        /// 每块地收到的包的最新时间戳。规则见文件头：
        ///   hostTick 大的赢 → hostTick 相同比 round → round 相同（同一轮的其它分包）一律接受。
        /// 计数（stale/dup）走 NoteThrottled，10 秒最多一行，答"到底丢了多少"。
        /// </summary>
        private sealed class WireState
        {
            public bool Seen;
            public long Tick;
            public ushort Round;
            public int Seq;
            public int Stale;
            public int Dup;
            public int Rounds;
            /// <summary>连续被丢的旧包个数。用来识别"图主读档了，tick 往回跳"这一种情况。</summary>
            public int StaleStreak;
        }

        private static readonly Dictionary<int, WireState> WireStates = new Dictionary<int, WireState>();

        /// <summary>u16 的"更大"：按二补码差值算，绕回安全（65535 的下一轮是 0）。</summary>
        private static bool IsNewerRound(ushort candidate, ushort reference)
        {
            if (candidate == reference)
            {
                return false;
            }
            return unchecked((short)(candidate - reference)) > 0;
        }

        private static int CompareStamp(long tickA, ushort roundA, long tickB, ushort roundB)
        {
            if (tickA != tickB)
            {
                return tickA > tickB ? 1 : -1;
            }
            if (roundA == roundB)
            {
                return 0;
            }
            return IsNewerRound(roundA, roundB) ? 1 : -1;
        }

        private static bool AcceptPacket(int tile, long hostTick, ushort round, int seq, out bool sameRound)
        {
            sameRound = false;
            WireState st;
            if (!WireStates.TryGetValue(tile, out st))
            {
                st = new WireState();
                WireStates[tile] = st;
            }
            if (!st.Seen)
            {
                st.Seen = true;
                st.Tick = hostTick;
                st.Round = round;
                st.Seq = seq;
                st.Rounds = 1;
                return true;
            }
            if (hostTick == st.Tick && round == st.Round)
            {
                // 同一轮的其它分包（或同一包的重复到达）。分包写的是不同的人/不同的分片，
                // 一律接受；重复包的落地由记录级闸（AcceptStateWrite）挡。
                sameRound = true;
                st.StaleStreak = 0;
                if (NetFrame.IsNewer(seq, st.Seq))
                {
                    st.Seq = seq;
                }
                else
                {
                    st.Dup++;
                }
                return true;
            }
            if (CompareStamp(hostTick, round, st.Tick, st.Round) > 0)
            {
                st.Tick = hostTick;
                st.Round = round;
                st.Seq = seq;
                st.Rounds++;
                st.StaleStreak = 0;
                return true;
            }
            // 旧轮次的包：整个丢掉，绝不让它去改世界状态。
            st.Stale++;
            st.StaleStreak++;
            if (st.StaleStreak >= 50 && hostTick < st.Tick)
            {
                // 连续 50 个包（≈5 秒）都是"tick 更小" —— 这不是乱序，这是图主读档 / 换局了，
                // tick 往回跳。死守旧时间戳会让镜像永远冻在旧状态，所以这里认一个新纪元：
                // 清掉这块地的新旧账，从这一包重新开始记。乱序的包撑不到 50 个连续。
                st.Tick = hostTick;
                st.Round = round;
                st.Seq = seq;
                st.StaleStreak = 0;
                ClearTileState(tile);
                NoteThrottled("epoch:" + tile, Prefix + " pawn state: tile=" + tile +
                                               " host tick went backwards (now " + hostTick +
                                               "), treated as a new epoch: state ledger cleared");
                return true;
            }
            NoteThrottled("stale:" + tile, Prefix + " pawn state: tile=" + tile + " dropped stale=" + st.Stale +
                                           " dup=" + st.Dup + " (newer round already applied; last tick=" +
                                           st.Tick + " round=" + st.Round + ", got tick=" + hostTick +
                                           " round=" + round + " seq=" + seq + ")");
            return false;
        }

        /// <summary>把一块地的"谁写到了哪一轮"和"半截分片"全丢掉（读档 / 换纪元时用）。</summary>
        private static void ClearTileState(int tile)
        {
            StaleKeys.Clear();
            foreach (KeyValuePair<long, Stamp> kv in Applied)
            {
                if ((int)(kv.Key >> 32) == tile)
                {
                    StaleKeys.Add(kv.Key);
                }
            }
            for (int i = 0; i < StaleKeys.Count; i++)
            {
                Applied.Remove(StaleKeys[i]);
            }
            StaleKeys.Clear();
            foreach (KeyValuePair<long, PendingPawn> kv in Pending)
            {
                if ((int)(kv.Key >> 32) == tile)
                {
                    StaleKeys.Add(kv.Key);
                }
            }
            for (int i = 0; i < StaleKeys.Count; i++)
            {
                Pending.Remove(StaleKeys[i]);
            }
            StaleKeys.Clear();
        }

        private static readonly List<long> StaleKeys = new List<long>();

        /// <summary>
        /// 记录级闸：这个 pawn 最后一次是被哪一轮写的。分片攒齐得晚时（比如第 0 片比第 2 片晚到，
        /// 中间还插了新的一轮），旧那一轮攒齐了也不许落地 —— 这就是"每字段按 hostTick 新覆盖旧"。
        /// </summary>
        private sealed class Stamp
        {
            public long Tick;
            public ushort Round;
            public byte MsgId;
        }

        private static readonly Dictionary<long, Stamp> Applied = new Dictionary<long, Stamp>();

        /// <summary>Applied / Pending 的上限：一个坏对端不该能把这两张表撑成内存泄漏。</summary>
        private const int MaxAppliedEntries = 4096;

        private const int MaxPendingEntries = 512;

        private static long StateKey(int tile, int pawnId)
        {
            return ((long)tile << 32) | (uint)pawnId;
        }

        /// <summary>
        /// 90 自己写之前问一句：这一轮的这份数据比上次写进去的新吗？是 → 记下并返回 true。
        /// </summary>
        private static bool AcceptStateWrite(int tile, int pawnId, long hostTick, ushort round)
        {
            long key = StateKey(tile, pawnId);
            Stamp stamp;
            if (Applied.TryGetValue(key, out stamp))
            {
                int cmp = CompareStamp(hostTick, round, stamp.Tick, stamp.Round);
                if (cmp < 0)
                {
                    return false;
                }
                if (cmp == 0)
                {
                    // 同一轮重复落地（重复包 / 分片重复攒齐）：不重复写，直接跳过。
                    return false;
                }
            }
            else if (Applied.Count >= MaxAppliedEntries)
            {
                Applied.Clear();
            }
            if (stamp == null)
            {
                stamp = new Stamp();
                Applied[key] = stamp;
            }
            stamp.Tick = hostTick;
            stamp.Round = round;
            stamp.MsgId = IdPawnState;
            return true;
        }

        /// <summary>
        /// 给 74/75/76/77 用的唯一写入方闸（见文件头的表）：90 写过这块地之后，老通道一律不许再写。
        /// pawnId 传 0 表示"整块地"。接线点只有三处（MoodSync / SocialSync / JobSync 的 Handle 首行），
        /// 都在本次白名单外，所以这三行还没落地 —— 在那之前 75/76/77 仍可能盖掉 90 的新值，
        /// 最长 100 ms（社交 1 s），下一轮 90 全量会把它们盖回来。
        /// </summary>
        internal static bool LegacyMayWrite(int tile, int pawnId, byte msgId)
        {
            if (pawnId != 0)
            {
                Stamp stamp;
                if (Applied.TryGetValue(StateKey(tile, pawnId), out stamp) && stamp.MsgId == IdPawnState)
                {
                    NoteThrottled("legacy:" + msgId, Prefix + " pawn state: msgId=" + msgId +
                                                     " write refused (id=90 owns this pawn; tile=" + tile +
                                                     " pawn=" + pawnId + ")");
                    return false;
                }
                return true;
            }
            foreach (KeyValuePair<long, Stamp> kv in Applied)
            {
                if ((int)(kv.Key >> 32) == tile && kv.Value.MsgId == IdPawnState)
                {
                    NoteThrottled("legacy:" + msgId, Prefix + " pawn state: msgId=" + msgId +
                                                     " write refused (id=90 owns tile " + tile + ")");
                    return false;
                }
            }
            return true;
        }

        // ============================================================================================
        // 发送端
        // ============================================================================================

        /// <summary>
        /// 由图主端每 6 tick（100 ms）调一次 —— 节拍在 HealthSync.Tick 里（那边已经有 tick 归零保护）。
        /// 本函数自己不再算时间：多套一层时间闸会把 10 Hz 拖成 5 Hz。
        /// </summary>
        internal static void SendAll()
        {
            EnsureRegistered();
            if (!Session.IsServer && !Session.IsClient)
            {
                return;
            }
            if (Current.Game == null || Current.Game.Maps == null)
            {
                return;
            }
            List<Map> maps = Current.Game.Maps;
            for (int i = 0; i < maps.Count; i++)
            {
                Map map = maps[i];
                if (map == null || map.Tile == null || MapMirror.IsMirror(map))
                {
                    // 镜像图不算：那是别人算的，我们只显示。这就是"B 是 B 图唯一计算者"落到代码上的那一行。
                    continue;
                }
                int tile = map.Tile.tileId;
                if (tile < 0 || MirrorStream.OwnedMapOf(tile) == null)
                {
                    continue;
                }
                if (!MirrorStream.HasViewers(tile))
                {
                    // 没人看：这一轮不算，包也不发。轮次归零（下一个进图的人第一轮就带社交全表），
                    // 但 **seq 绝不归零** —— 观看者那边记着的 lastSeq 会把从 0 重来的包全判成旧包。
                    Channel idle;
                    if (Channels.TryGetValue(tile, out idle))
                    {
                        idle.Round = 0;
                    }
                    continue;
                }
                if (map.mapPawns == null)
                {
                    continue;
                }
                try
                {
                    SendMap(tile, map);
                }
                catch (Exception e)
                {
                    WarnThrottled("send:" + tile, Prefix + " pawn state: send tile=" + tile + " failed: " + e.Message);
                }
            }
        }

        // ============================================================================================
        // 硬预算闸：每个人每秒最多 MaxPacketsPerPawnPerSecond 个 90 号包（**推迟，不减少**）
        // ============================================================================================
        //
        // 现状用量是怎么算出来的（每个人、理论上界）：
        //   节拍 10 轮/秒   = HealthSync.IntervalMs = 100L（1000 ms / 100 ms），本文件被它每 100 ms 调一次 SendAll；
        //   每轮每人最多几片 = MaxFragmentsPerPawn = 8（PackPawn：frag+1 >= 8 时 forceLast，第 8 片之后必返回）；
        //   10 × 8 = **80 片/秒** ≤ MaxPacketsPerPawnPerSecond = 100。
        //   → **这道闸在当前参数下永远不触发**。它是给将来的分片增长留的余量：
        //     8→11 片 = 110/秒、8→13 片 = 130/秒，那时闸门才开始工作。
        //   另外 90 号一条包里可以塞多个人的分片（PackPawn 的 cur 会传给下一个人继续写），
        //   所以 80 还是**上界**：一个人的 8 片不一定各占一条包，实际发的包数只会更少。
        //
        // 时钟：**墙钟** NowMs()（DateTimeOffset.UtcNow.ToUnixTimeMilliseconds），不用 TicksGame。理由：
        //   · 10 Hz 这个节拍本身就是墙钟 —— HealthSync.cs:104-111 写明"这是真实时间的闸，不是 tick 闸"，
        //     "每秒"必须和节拍用同一把尺子，否则两边永远对不齐；
        //   · 90 号在**游戏暂停时照常发**（同上：一停发，观看端的血条/进度条 Mote 400 ms 后就自己消失）。
        //     TicksGame 暂停时不动 → 窗口永不前进 → 所有片被判超预算、无限推迟，正好把这条设计打死；
        //   · TicksGame 读档会往回跳（AcceptPacket 里的 epoch 分支就是为它写的），窗口跟着跳会算错。
        //   代价：NTP 校时把墙钟往回拨时窗口会短暂"不前进"（RollBudgetWindow 里 slot <= b.Slot 直接返回），
        //   宁可多算几片、不少算。
        //
        // 推迟策略（"延后、不丢"）：
        //   预算满 → 这一片不发，PackPawn 立刻返回（**只影响这一个 pawn 这一轮**：外层 for 继续跑下一个人，
        //   包照发，10 Hz 节拍不动 —— 推迟的是分片，不是整轮）。下一轮是整份快照重发，这个人从第 0 片
        //   重新走一遍这条路，所以没有任何字段因为这道闸被永久省掉。
        //   连续 MaxDeferRoundsPerPawn 轮还在推迟 → WarnThrottled("defer:<id>") 点名报积压（不丢数据）。
        //   半截分片不会落地：缺 fragLast 的那一组接收端攒不齐（StashFragment 等 LastIndex），不落地。
        //
        // 记账口径：发出（写进包）一片就记一个。TrySpendPack 在编码之前扣账，极端 mod 走到 "toobig"
        //   放弃时可能多扣一个没人用的单位 —— 只会让闸偏保守，不会让它漏放。
        // 表的上限：BudgetOf 里 4096 条封顶后整表清空（和 Applied 表一个口径），坏对端撑不爆内存。

        /// <summary>
        /// 一个人 1 秒滑窗里的用量。10 个 100 ms 槽，槽号 = 墙钟毫秒 / BudgetSlotMs（绝对、单调递增）。
        /// 为什么用槽不用"最近 100 个时间戳"：一个人 100 个 long 太重（几百人就是几十 KB 的高频表），
        /// 而发送节拍本来就是 10 Hz、窗口就是 1 秒，槽的粒度已经等于节拍精度，多存时间戳不多答任何问题。
        /// </summary>
        private sealed class PackBudget
        {
            public readonly int[] Slots = new int[BudgetSlots];
            /// <summary>最近一次记账的绝对槽号；long.MinValue = 还没记过（Slots 全 0）。</summary>
            public long Slot = long.MinValue;
            /// <summary>Slots 之和（加减同步维护，判预算时不用每次求和）。</summary>
            public int Used;
            /// <summary>连续被推迟的次数（发出任何一片就清零）。只用来判"积压"。</summary>
            public int DeferStreak;
        }

        /// <summary>(tile, pawnId) → 1 秒滑窗用量。key 和 Applied / Pending 同一个编码（StateKey）。</summary>
        private static readonly Dictionary<long, PackBudget> Budgets = new Dictionary<long, PackBudget>();

        /// <summary>Budgets 的条数上限（同 MaxAppliedEntries 的口径：一个坏对端不该能把它撑成内存泄漏）。</summary>
        private const int MaxBudgetEntries = 4096;

        private static PackBudget BudgetOf(int tile, int pawnId)
        {
            long key = StateKey(tile, pawnId);
            PackBudget b;
            if (Budgets.TryGetValue(key, out b))
            {
                return b;
            }
            if (Budgets.Count >= MaxBudgetEntries)
            {
                Budgets.Clear();
                NoteThrottled("budgetclear", Prefix + " pawn state budget: ledger cleared (cap " + MaxBudgetEntries + ")");
            }
            b = new PackBudget();
            Budgets[key] = b;
            return b;
        }

        /// <summary>
        /// 把窗口推进到 nowMs 这一刻：滑出去的槽清零、从 Used 里减掉。逐槽前进（不是每次重算），
        /// 所以 10 Hz 下每次只动 0~1 个槽；断了好几秒（没人看这块地 / 进出图）就整圈清。
        /// </summary>
        private static void RollBudgetWindow(PackBudget b, long nowMs)
        {
            long slot = nowMs / BudgetSlotMs;
            if (b.Slot == long.MinValue || slot <= b.Slot)
            {
                // 新表（全 0），或者同一个槽，或者时钟往回跳了：不推进 —— 宁可多算几片，不少算。
                if (b.Slot == long.MinValue)
                {
                    b.Slot = slot;
                }
                return;
            }
            long gap = slot - b.Slot;
            if (gap >= BudgetSlots)
            {
                // 整个窗口都滑出去了：全清。不逐槽循环 —— gap 可能是几百万（隔了很久没人看）。
                for (int i = 0; i < BudgetSlots; i++)
                {
                    b.Slots[i] = 0;
                }
                b.Used = 0;
            }
            else
            {
                for (long s = b.Slot + 1; s <= slot; s++)
                {
                    int idx = (int)(s % BudgetSlots);
                    b.Used -= b.Slots[idx];
                    b.Slots[idx] = 0;
                }
            }
            b.Slot = slot;
        }

        /// <summary>
        /// 问一句"这个人这一秒还能不能再发一片"。
        /// true  = 记账成功，可以发（DeferStreak 清零）；
        /// false = 1 秒窗口里已经发满 MaxPacketsPerPawnPerSecond 片，这一片排到下一轮（<paramref name="deferStreak"/>
        ///         是连续被推迟的轮数，用来判"积压"）。
        /// **只推迟，不减少**：被拒的片下一轮会随"全量快照"再走一遍这条路。
        /// </summary>
        private static bool TrySpendPack(int tile, int pawnId, out int deferStreak)
        {
            deferStreak = 0;
            PackBudget b = BudgetOf(tile, pawnId);
            RollBudgetWindow(b, NowMs());
            if (b.Used >= MaxPacketsPerPawnPerSecond)
            {
                b.DeferStreak++;
                deferStreak = b.DeferStreak;
                return false;
            }
            int idx = (int)(b.Slot % BudgetSlots);
            b.Slots[idx]++;
            b.Used++;
            b.DeferStreak = 0;
            return true;
        }

        private static int _budgetDeferred;
        private static long _lastBudgetLogMs;

        /// <summary>
        /// 10 秒一行（限频和 NoteSent 一致），把预算用量打出来：
        ///   packs/s = 这 10 秒里**最吃预算的那个人**此刻的 1 秒窗口用量（对 MaxPacketsPerPawnPerSecond）；
        ///   deferred = 这 10 秒里被推迟的"人·轮"次数（一个人一轮最多记一次：这一轮这个人剩下的片整体排到下一轮）；
        ///   pawns    = 此刻 1 秒窗口里真的发过包的人数（去重，跨地块）。
        /// 一行同时答三件事：闸有没有在用、推了多少、这条流现在压着多少人。
        /// </summary>
        private static void NoteBudget()
        {
            try
            {
                long now = NowMs();
                if (_lastBudgetLogMs == 0L)
                {
                    _lastBudgetLogMs = now;
                    return;
                }
                if (now - _lastBudgetLogMs < 10000L)
                {
                    return;
                }
                _lastBudgetLogMs = now;
                int active = 0;
                int peak = 0;
                foreach (KeyValuePair<long, PackBudget> kv in Budgets)
                {
                    // 先滚窗再读：不然"这一秒"读到的是几十秒前那个人的用量。
                    RollBudgetWindow(kv.Value, now);
                    if (kv.Value.Used <= 0)
                    {
                        continue;
                    }
                    active++;
                    if (kv.Value.Used > peak)
                    {
                        peak = kv.Value.Used;
                    }
                }
                RimLog.Message(Prefix + " pawn state budget: packs/s=" + peak + "/" +
                               MaxPacketsPerPawnPerSecond + " deferred=" + _budgetDeferred + " pawns=" + active);
                _budgetDeferred = 0;
            }
            catch (Exception e)
            {
                WarnThrottled("budgetlog", Prefix + " pawn state budget: log failed: " + e.Message);
            }
        }

        private static void SendMap(int tile, Map map)
        {
            long now = NowMs();
            Pawns.Clear();
            IReadOnlyList<Pawn> all = map.mapPawns.AllPawns;
            for (int i = 0; i < all.Count; i++)
            {
                Pawn p = all[i];
                if (p == null || p.Destroyed || p.Dead || p.health == null || p.health.hediffSet == null)
                {
                    continue;
                }
                Pawns.Add(p);
            }
            // 顺序稳定 → 每次分包的结果稳定，图上什么东西掉进第几包不会跳。
            Pawns.Sort(ById);

            // ---- 这一轮的编号 + hostTick -------------------------------------------------
            // Round 只用于社交 1 Hz 节流；round 上线取低 16 位，绕回由 IsNewerRound 兜住。
            // seq 由 Channel.Seq 发（一包一个号），跨轮单调，观看者进出都不复位。
            Channel ch = ChannelOf(tile);
            long hostTick = HostTickNow();
            ch.HostTick = hostTick;
            ch.Round++;
            if (ch.Round > 1000000)
            {
                ch.Round = 1;
            }
            ushort round = (ushort)(ch.Round & 0xFFFF);
            bool socialDue = ch.Round % SocialEvery == 1;   // 第一次就带，别让新进图的人等 1 秒

            List<ChunkBuilder> chunks = ChunkCache.Pop();
            try
            {
                ChunkBuilder cur = new ChunkBuilder();
                for (int i = 0; i < Pawns.Count; i++)
                {
                    // 装不下就拆片，跨包发完（不再截断）；返回下一个该往里写的包。
                    cur = PackPawn(Pawns[i], tile, chunks, cur);
                }
                if (cur.Pawns > 0 || cur.Pairs > 0)
                {
                    chunks.Add(cur);
                }

                // 社交对：接在最后一条人包后面，放不下的往下一条包继续。
                if (socialDue)
                {
                    CollectHumans();
                    ChunkBuilder tail = chunks.Count > 0 ? chunks[chunks.Count - 1] : null;
                    for (int a = 0; a < Humans.Count; a++)
                    {
                        for (int b = a + 1; b < Humans.Count; b++)
                        {
                            Pawn pa = Humans[a];
                            Pawn pb = Humans[b];
                            if (pa.thingIDNumber > pb.thingIDNumber)
                            {
                                Pawn tmp = pa;
                                pa = pb;
                                pb = tmp;
                            }
                            int opinion;
                            if (!SocialSync.TryOpinionOf(pa, pb, out opinion))
                            {
                                continue;
                            }
                            if (opinion == 0)
                            {
                                // 0 就是观看端的默认值，不值得占 10 个字节（老口径一样）。
                                continue;
                            }
                            if (opinion > short.MaxValue)
                            {
                                opinion = short.MaxValue;
                            }
                            else if (opinion < short.MinValue)
                            {
                                opinion = short.MinValue;
                            }
                            if (tail != null && tail.TryAddPair(pa.thingIDNumber, pb.thingIDNumber, (short)opinion))
                            {
                                continue;
                            }
                            tail = new ChunkBuilder();
                            chunks.Add(tail);
                            if (!tail.TryAddPair(pa.thingIDNumber, pb.thingIDNumber, (short)opinion))
                            {
                                // 10 字节都放不下是不可能的（空包只差 15 字节），兜住而已。
                                WarnThrottled("pair", Prefix + " pawn state: social pair refused (tile=" + tile + ")");
                            }
                        }
                    }
                }

                int parts = chunks.Count;
                if (parts > MaxPartsPerRound)
                {
                    // part/parts 是 1 字节：一轮最多 255 个包。真撞到（几百人挤一张图）就只发前 255 个，
                    // 剩下的下一轮补 —— 全量流的好处就在这里，少一轮不会留下永久的洞。
                    WarnThrottled("parts", Prefix + " pawn state: round has " + parts + " packets, only " +
                                            MaxPartsPerRound + " can be addressed (part is 1 byte); " +
                                            "tail dropped this round (tile=" + tile + ")");
                    parts = MaxPartsPerRound;
                }
                for (int i = 0; i < parts; i++)
                {
                    byte[] body = chunks[i].BuildBody(tile, (byte)i, (byte)parts, hostTick, round, ch.Seq.Next());
                    if (body != null)
                    {
                        MirrorStream.RelayBody(tile, IdPawnState, body, DeliveryMethod.Unreliable);
                    }
                }
                NoteSent(parts, Pawns.Count);
            }
            finally
            {
                for (int i = 0; i < chunks.Count; i++)
                {
                    chunks[i].Return();
                }
                chunks.Clear();
                ChunkCache.Push(chunks);
            }

            SendOverlay(tile, map, now, hostTick, round, ch.Seq.Next());
            // 预算用量：自限频 10 秒一行（多地块时也只打第一块地那一轮，数字是全局的）。
            NoteBudget();
        }

        /// <summary>
        /// 把一个人编码进当前包；装不下就拆片，跨包继续（**不再截断**，见文件头"分包上限怎么算"）。
        /// 返回"下一个该往里写的包"（可能是传进来的这个，也可能是新开的空包）。
        ///
        /// 片与片的规矩：
        ///   · 只有 fragIndex=0 带标量段（需求/体征/心情/想法/崩溃/工作），后续片只带伤 ——
        ///     标量段重复发一遍纯属浪费（每人 95 字节 × 片数）；
        ///   · 最后一片置 pflags.bit1，接收端靠它知道"这一组齐了"（不用预先算总数，边装边发）；
        ///   · 片数到 MaxFragmentsPerPawn 还没发完：这一片标"清单不完整"(pflags.bit5) 并打日志，
        ///     接收端这一轮只补不删 —— 这是唯一剩下的"发不完"，而且它不是静默的。
        /// </summary>
        private static ChunkBuilder PackPawn(Pawn p, int tile, List<ChunkBuilder> chunks, ChunkBuilder cur)
        {
            PawnData data = Prepare(p);
            if (data == null)
            {
                return cur;   // 取数失败：跳过这个人，这一包还能继续用（和以前一个口径）
            }
            int hedStart = 0;
            int frag = 0;
            bool withScalars = true;
            // 这一片是否已经扣过预算。**一个片只扣一次**：下面"换空包重试同一片"会重新进这个循环，
            // 那时候不能再扣 —— 否则一个片按两次记账，闸会在实际只有 80 片/秒时提前关。
            bool budgetSpent = false;
            while (true)
            {
                if (!budgetSpent)
                {
                    // 硬预算闸：这个人这一秒已经发满 MaxPacketsPerPawnPerSecond 片 → 这一片排到下一轮。
                    // 只返回这一个人，外层 for 继续跑下一个人、包照发（推迟的是分片，不是整轮）。
                    int deferStreak;
                    if (!TrySpendPack(tile, data.PawnId, out deferStreak))
                    {
                        // **不丢**：下一轮是整份快照重发，这个人从第 0 片重新走一遍这条路。
                        // 前面已经写进包里的那几片会照常发出去，但缺 fragLast → 接收端攒不齐、不落地
                        // （下一轮更新的包到了，这半组在 fragdrop 里作废），所以不会落地半份状态。
                        _budgetDeferred++;
                        if (deferStreak >= MaxDeferRoundsPerPawn)
                        {
                            // 连续这么多轮还在推迟：不是"排队"，是这个人真的超预算了。必须有人看见（不丢数据）。
                            WarnThrottled("defer:" + data.PawnId,
                                          Prefix + " pawn state budget: backlog pawn=" + data.PawnId +
                                          " tile=" + tile + " deferred " + deferStreak + " rounds in a row (cap " +
                                          MaxPacketsPerPawnPerSecond + "/s, fragments sent this round=" + frag +
                                          ", hediffs=" + data.Hediffs.Count +
                                          " unsent=" + (data.Hediffs.Count - hedStart) +
                                          "); deferred to the next round, nothing dropped");
                        }
                        return cur;
                    }
                    budgetSpent = true;
                }
                int remaining = data.Hediffs.Count - hedStart;
                bool forceLast = frag + 1 >= MaxFragmentsPerPawn;
                int take = cur.SuggestTake(data, hedStart, remaining, withScalars);
                if (take <= 0 && remaining > 0 && (cur.Pawns > 0 || cur.Pairs > 0))
                {
                    // 这一包没地方了 —— 换空包重算，**不是**"这个人发不完"。这一步必须先做：
                    // 否则在一个只剩几字节的包里会判成 giveUp，把这个人误标成"清单不完整"。
                    chunks.Add(cur);
                    cur = new ChunkBuilder();
                    take = cur.SuggestTake(data, hedStart, remaining, withScalars);
                }
                bool packed = false;
                bool isLast = true;
                while (true)
                {
                    // 走到 giveUp 时这一包一定是空的：连"记录头 + 标量段 + 0 条伤"都装不下。
                    bool giveUp = take <= 0 && remaining > 0;
                    isLast = take >= remaining || forceLast || giveUp;
                    bool truncated = data.Truncated || (isLast && take < remaining);
                    int over;
                    if (cur.TryEncodeFragment(data, hedStart, take, frag, withScalars, isLast, truncated, out over))
                    {
                        packed = true;
                        break;
                    }
                    if (take <= 0)
                    {
                        break;
                    }
                    // 按超出的字节数直接往回退（不是一条一条试），通常一两次就收敛。
                    int step = over / HediffBytes;
                    take -= step < 1 ? 1 : step;
                    if (take < 0)
                    {
                        take = 0;
                    }
                }
                if (!packed)
                {
                    if (cur.Pawns > 0 || cur.Pairs > 0)
                    {
                        // 不是"装不下"，是"这一包已经满了"：换空包重试同一片。
                        chunks.Add(cur);
                        cur = new ChunkBuilder();
                        continue;
                    }
                    // 空包都放不下：连"标量段 + 0 条伤"都超过 1000 字节（极端 mod / 超长想法名）。
                    // 丢掉这个人并留痕，绝不让整包超预算（超了 LiteNetLib 会抛，整条流一起死）。
                    WarnThrottled("toobig:" + data.PawnId,
                                  Prefix + " pawn state: pawn record does not fit an empty packet, skipped id=" +
                                  data.PawnId + " tile=" + tile + " hediffs=" + data.Hediffs.Count);
                    return cur;
                }
                hedStart += take;
                withScalars = false;
                frag++;
                budgetSpent = false;   // 这一片已经扣过账了，下一片重新扣
                if (isLast)
                {
                    if (frag > 1)
                    {
                        HealthSync.NoteSplit(tile, data.PawnId, frag, data.Hediffs.Count);
                    }
                    if (hedStart < data.Hediffs.Count)
                    {
                        // 片数到顶（&gt; 330 条伤）：剩下的这一轮不发，标记已在 pflags.bit5 里。
                        WarnThrottled("fragcap:" + data.PawnId,
                                      Prefix + " pawn state: pawn split capped at " + MaxFragmentsPerPawn +
                                      " fragments, id=" + data.PawnId + " tile=" + tile +
                                      " hediffs=" + data.Hediffs.Count + " sent=" + hedStart +
                                      " (this round will not delete any hediff for this pawn)");
                    }
                    return cur;
                }
                chunks.Add(cur);
                cur = new ChunkBuilder();
            }
        }

        /// <summary>
        /// schema=7 尾部那一段的三条清单（穿着 / 非主手装备 / 技能）的容器。
        /// 复用口径和 PawnData 里其它容器一样（Scratch / 快路径静态 / 分片各复制一份）。
        /// </summary>
        private sealed class GearBlock
        {
            public readonly List<MirrorWear.WearWire> Wear = new List<MirrorWear.WearWire>(8);
            public readonly List<MirrorGear.GearWire> Gear = new List<MirrorGear.GearWire>(2);
            public readonly List<MirrorAbility.AbilityWire> Abilities = new List<MirrorAbility.AbilityWire>(4);
            /// <summary>三条清单里有任何一条被上限截断（或取数失败）→ 接收端只补不删。</summary>
            public bool Truncated;

            public void Clear()
            {
                Wear.Clear();
                Gear.Clear();
                Abilities.Clear();
                Truncated = false;
            }

            public void CopyFrom(GearBlock other)
            {
                Clear();
                if (other == null)
                {
                    return;
                }
                for (int i = 0; i < other.Wear.Count; i++)
                {
                    Wear.Add(other.Wear[i]);
                }
                for (int i = 0; i < other.Gear.Count; i++)
                {
                    Gear.Add(other.Gear[i]);
                }
                for (int i = 0; i < other.Abilities.Count; i++)
                {
                    Abilities.Add(other.Abilities[i]);
                }
                Truncated = other.Truncated;
            }
        }

        /// <summary>
        /// 编码端一个人这一刻的全部字段。分片要跨包重放同一份数据，所以先取成一份（避免每片重读原版）。
        /// 单例复用（Scratch）：一次 PackPawn 是同步的，取完立刻编完，不会跨轮。
        /// </summary>
        private sealed class PawnData
        {
            public int PawnId;
            public readonly List<HediffRec> Hediffs = new List<HediffRec>(8);
            /// <summary>全部需求（defName + 现值）。Scratch 复用，所以只在一人取数到编码完成之间有效。</summary>
            public readonly List<MirrorStream.NeedWire> Needs = new List<MirrorStream.NeedWire>(16);
            public MirrorStream.VitalWire Vital;
            public bool HasVitals;
            public byte Mood;
            public readonly List<MoodSync.MoodThoughtWire> Thoughts = new List<MoodSync.MoodThoughtWire>(8);
            public bool ThoughtsTruncated;
            public string Mental;
            public bool HasJob;
            public string JobDef;
            public int JobTargetId;
            public short JobCellX;
            public short JobCellZ;
            public byte JobPct;
            /// <summary>主手武器 + 手里拿的东西（schema=5）。Scratch 复用，所以只在一人取数到编码完成之间有效。</summary>
            public readonly VisualRebuild.CarryDrawState Carry = new VisualRebuild.CarryDrawState();
            /// <summary>
            /// 飞行高度因子（schema=6）：`pawn.flight.PositionOffsetFactor` × 255。
            /// 0 = 贴地（绝大多数人），255 = 飞在最高点。只喂 `FlyingOffset`/`FlightYOffset` 两项。
            /// </summary>
            public byte FlightFactor;
            /// <summary>穿着 / 非主手装备 / 技能（schema=7）。Scratch 复用。</summary>
            public readonly GearBlock Gear = new GearBlock();
            /// <summary>灵能：神经热 / 焦点 / 期望焦点 / 上限开关（schema=8，定长 7 字节）。</summary>
            public MirrorPsy.PsyWire Psy;
            public bool Truncated;
        }

        private static readonly PawnData Scratch = new PawnData();

        private static PawnData Prepare(Pawn p)
        {
            try
            {
                Scratch.PawnId = p.thingIDNumber;
                Scratch.Hediffs.Clear();   // HealthSync.Collect 只追加，不清空
                int total;
                bool truncated;
                HealthSync.Collect(p, Scratch.Hediffs, out total, out truncated);
                Scratch.Truncated = truncated || total > Scratch.Hediffs.Count;

                Scratch.Needs.Clear();
                MirrorStream.CollectNeed(p, Scratch.Needs);
                Scratch.HasVitals = MirrorStream.CollectVital(p, out Scratch.Vital);

                byte mood;
                string mental;
                bool thoughtsTruncated;
                if (MoodSync.Collect(p, Scratch.Thoughts, MaxThoughtsPerPawn, out mood, out mental, out thoughtsTruncated))
                {
                    Scratch.Mood = mood;
                    Scratch.Mental = mental;
                    Scratch.ThoughtsTruncated = thoughtsTruncated;
                }
                else
                {
                    Scratch.Mood = 0;
                    Scratch.Mental = "";
                    Scratch.ThoughtsTruncated = false;
                }
                if (Scratch.Thoughts.Count > MaxThoughtsPerPawn)
                {
                    // Collect 已经按上限截过；这是第二道闸，坑的是"以后有人改了上限"的情况。
                    Scratch.Thoughts.RemoveRange(MaxThoughtsPerPawn, Scratch.Thoughts.Count - MaxThoughtsPerPawn);
                    Scratch.ThoughtsTruncated = true;
                }

                bool paused = false;
                try
                {
                    paused = Find.TickManager != null && Find.TickManager.Paused;
                }
                catch
                {
                }
                Scratch.HasJob = false;
                Scratch.JobDef = null;
                Scratch.JobTargetId = 0;
                Scratch.JobCellX = 0;
                Scratch.JobCellZ = 0;
                Scratch.JobPct = 0;
                try
                {
                    PawnJobEntry job = JobSync.BuildEntry(p, NowMs(), paused);
                    if (job != null)
                    {
                        Scratch.HasJob = true;
                        Scratch.JobDef = job.Job ?? "";
                        Scratch.JobTargetId = job.TargetId;
                        Scratch.JobCellX = job.CellX;
                        Scratch.JobCellZ = job.CellZ;
                        Scratch.JobPct = job.Pct;
                    }
                }
                catch (Exception e)
                {
                    WarnThrottled("jobenc:" + p.thingIDNumber,
                                  Prefix + " pawn state: job read failed id=" + p.thingIDNumber + ": " + e.Message);
                }
                // 主手武器 + 手里拿的东西（schema=5）。采集器自己吞异常、自己清表，
                // 所以这里不需要再包一层 —— 它失败时这一人就是"手上什么都没有"。
                VisualHooks.CollectCarryDraw(p, Scratch.Carry);
                // 飞行高度因子（schema=6）。同一个口径：失败 = 这个人贴地，绝不影响别的字段。
                Scratch.FlightFactor = CollectFlightFactor(p);
                // 穿着 / 非主手装备 / 技能（schema=7）。三个采集器各自清表、各自吞异常；
                // 任何一个失败 = 那一条 truncated（接收端只补不删），不影响另外两条和别的字段。
                bool wearTruncated;
                bool gearTruncated;
                bool abilityTruncated;
                MirrorWear.Collect(p, Scratch.Gear.Wear, out wearTruncated);
                MirrorGear.CollectExtra(p, Scratch.Gear.Gear, out gearTruncated);
                MirrorAbility.Collect(p, Scratch.Gear.Abilities, out abilityTruncated);
                Scratch.Gear.Truncated = wearTruncated || gearTruncated || abilityTruncated;
                // 灵能：神经热 / 焦点 / 期望焦点 / 上限开关（schema=8）。采集器自己吞异常，
                // 失败 = bit0=0（接收端一个字都不改），不影响别的字段。
                Scratch.Psy = MirrorPsy.Collect(p);
                return Scratch;
            }
            catch (Exception e)
            {
                WarnThrottled("prep:" + (p != null ? p.thingIDNumber : 0),
                              Prefix + " pawn state: encode failed: " + e.Message);
                return null;
            }
        }

        /// <summary>
        /// `pawn.flight.PositionOffsetFactor`（0..1）→ u8。**不建 tracker、不改 tracker**，只读。
        /// `pawn.flight` 为 null 的两种来源都合法，都返回 0：
        ///   · 这个人根本不会飞（`RemoveComponentsOnDespawned` 之外它一直是非 null，所以 null 基本
        ///     只出现在"不在图上"的瞬间，例如正被 PawnFlyer 抱在容器里）；
        ///   · 老版本 / 非 RimWorld 图。
        /// 取证：`RimWorld/Pawn_FlightTracker.cs:87-93` 的 `PositionOffsetFactor` 是一个 switch
        /// （Flying=1 / TakingOff=曲线 / Landing=曲线 / Grounded=0），**纯读**，不推进任何状态。
        /// </summary>
        private static byte CollectFlightFactor(Pawn p)
        {
            try
            {
                if (p == null || p.flight == null)
                {
                    return 0;
                }
                float f = p.flight.PositionOffsetFactor;
                if (f <= 0f)
                {
                    return 0;
                }
                if (f >= 1f)
                {
                    return 255;
                }
                return (byte)(f * 255f + 0.5f);
            }
            catch
            {
                return 0;
            }
        }

        private static void CollectHumans()
        {
            Humans.Clear();
            for (int i = 0; i < Pawns.Count; i++)
            {
                Pawn p = Pawns[i];
                // OpinionOf 对非 Humanlike 一律返回 0，两两算它们纯属浪费（40 只动物 = 780 次空算）。
                if (p.RaceProps == null || !p.RaceProps.Humanlike || p.relations == null)
                {
                    continue;
                }
                Humans.Add(p);
            }
        }

        /// <summary>
        /// 覆盖层（kind 1）：工作进度条 + "倒地/流血/麻醉"翻转时那一句摘要。
        /// 这两样是**列表**（不是每人一份），所以单独一条包，省得把做包逻辑掰成两半。
        /// 进度条挂在这条流上的理由和体征一样：原版那颗 Mote 只有 400 ms 保鲜期，
        /// 以前 60 Hz 每包都刷，现在 10 Hz 每 100 ms 刷一次，留得住。
        /// </summary>
        private static void SendOverlay(int tile, Map map, long now, long hostTick, ushort round, int seq)
        {
            List<MirrorStream.BarWire> bars = null;
            List<MirrorStream.VitalNoteWire> notes = null;
            try
            {
                bars = MirrorStream.CollectBars(map, Pawns, now);
            }
            catch (Exception e)
            {
                WarnThrottled("bars", Prefix + " pawn state: collect bars failed: " + e.Message);
            }
            // 摘要先占预算：它只在该翻转的那一次出现，丢了就永远丢了（进度条丢一轮 100 ms 就补上了）。
            int noteBudget = 320;
            try
            {
                notes = MirrorStream.CollectNotes(Pawns, now, noteBudget);
            }
            catch (Exception e)
            {
                WarnThrottled("notes", Prefix + " pawn state: collect notes failed: " + e.Message);
            }
            int barCount = bars != null ? bars.Count : 0;
            int noteCount = notes != null ? notes.Count : 0;
            if (barCount == 0 && noteCount == 0)
            {
                return;
            }
            byte[] body;
            using (MemoryStream ms = new MemoryStream(64 + barCount * 11 + noteCount * 24))
            {
                using (BinaryWriter w = new BinaryWriter(ms))
                {
                    w.Write(Schema);
                    w.Write(KindOverlay);
                    w.Write(tile);
                    w.Write(hostTick);  // 和同一轮的人包同一个 hostTick，覆盖层也归同一轮判新旧
                    w.Write(round);
                    w.Write(seq);
                    w.Write((byte)0);   // part
                    w.Write((byte)1);   // parts
                    w.Write((byte)0);   // flags
                    // 进度条：锚点 id 是图主端的 thingIDNumber，观看端自己加偏移（ApplyBars 里做的）。
                    // 先把摘要那一段的字节预留出来 —— 摘要丢了就永远丢了，进度条丢一轮 100 ms 就补上。
                    int reserveForNotes = 2 + EstimateNotes(notes, noteCount);
                    int wroteBars = 0;
                    int barCountPos = (int)ms.Position;
                    w.Write((ushort)0);
                    for (int i = 0; i < barCount; i++)
                    {
                        if (ms.Length + 11 + reserveForNotes > BodyBudget)
                        {
                            break;
                        }
                        MirrorStream.BarWire bw = bars[i];
                        w.Write(bw.PawnId);
                        w.Write(bw.Pct);
                        w.Write(bw.AnchorId);
                        w.Write(bw.Flags);
                        w.Write(bw.OffsetZ100);
                        wroteBars++;
                    }
                    long afterBars = ms.Position;
                    ms.Position = barCountPos;
                    w.Write((ushort)wroteBars);
                    ms.Position = afterBars;

                    int wroteNotes = 0;
                    int noteCountPos = (int)ms.Position;
                    w.Write((ushort)0);
                    for (int i = 0; i < noteCount; i++)
                    {
                        MirrorStream.VitalNoteWire nw = notes[i];
                        long size = 4 + 8 + (nw.Note != null ? nw.Note.Length * 4 : 0);
                        if (ms.Length + size > BodyBudget)
                        {
                            break;
                        }
                        w.Write(nw.PawnId);
                        w.Write(nw.Note ?? "");
                        wroteNotes++;
                    }
                    long afterNotes = ms.Position;
                    ms.Position = noteCountPos;
                    w.Write((ushort)wroteNotes);
                    ms.Position = afterNotes;
                }
                body = ms.ToArray();
            }
            if (body.Length > BodyBudget)
            {
                // 兜底：宁可这一轮不发，也不能发一个超过 1023 的包（LiteNetLib 会抛）。
                WarnThrottled("overlaybig", Prefix + " pawn state: overlay body " + body.Length +
                                            " > budget, dropped this round (tile=" + tile + ")");
                return;
            }
            MirrorStream.RelayBody(tile, IdPawnState, body, DeliveryMethod.Unreliable);
            NoteSent(1, 0);
        }

        private static int EstimateNotes(List<MirrorStream.VitalNoteWire> notes, int count)
        {
            int n = 0;
            for (int i = 0; i < count; i++)
            {
                string s = notes[i].Note;
                n += 8 + (s != null ? s.Length * 4 : 0);
            }
            return n;
        }

        // ============================================================================================
        // 解包 + 应用
        //   OnWireBody 已经读掉包头并把过包级闸，这里只负责"记录 → 落地"。
        //   单片的记录（绝大多数）走"直接落地"的快路径：容器全是静态复用的，不分配。
        //   分片的记录进 Pending，凑齐 0..最后一片才落地（半截一律不落地、不删）。
        // ============================================================================================

        private static void ReadPawns(int tile, BinaryReader r, long hostTick, ushort round, bool hasPairs)
        {
            int strCount = r.ReadUInt16();
            if (strCount > 512)
            {
                // 一条 body 最多 1000 字节，512 个名字已经是坏包了。别拿它去 new string[...]。
                WarnThrottled("strcount", Prefix + " pawn state: strCount " + strCount + " looks corrupt, packet dropped");
                return;
            }
            string[] table = strCount > 0 ? new string[strCount] : EmptyStrings;
            for (int i = 0; i < strCount; i++)
            {
                table[i] = r.ReadString();
            }
            int pawnCount = r.ReadUInt16();
            ApplyVitals.Clear();
            for (int i = 0; i < pawnCount; i++)
            {
                ReadOnePawn(tile, r, table, hostTick, round);
            }
            if (ApplyVitals.Count > 0)
            {
                MirrorStream.ApplyVitals(tile, ApplyVitals);
            }
            // 社交段：发送端每条人包都会写这 2 字节（没有就是 0），所以这里无条件读，读端不会错位。
            int pairCount = r.ReadUInt16();
            int stored = 0;
            for (int i = 0; i < pairCount; i++)
            {
                int a = r.ReadInt32();
                int b = r.ReadInt32();
                short opinion = r.ReadInt16();
                SocialSync.ApplyPair(tile, a, b, opinion);
                stored++;
            }
            if (stored > 0 && RimLog.DiagOn)
            {
                RimLog.Message(Prefix + " pawn state: social pairs stored=" + stored + " tile=" + tile +
                               (hasPairs ? "" : " (flag missing!)"));
            }
            HealthSync.PruneBook(tile);
        }

        /// <summary>
        /// 读一个人的**一个分片**并落地。
        /// 单片（fragIndex=0 且 fragLast，占绝大多数）走快路径：容器全静态复用，零分配。
        /// 分片进 Pending，凑齐 0..最后一片才落地 —— 半截的一律不落地、不删任何东西。
        /// </summary>
        private static void ReadOnePawn(int tile, BinaryReader r, string[] table, long hostTick, ushort round)
        {
            int pawnId = r.ReadInt32();
            byte pflags = r.ReadByte();
            int fragIndex = r.ReadByte();
            int hediffCount = r.ReadByte();
            ApplyHediffs.Clear();
            for (int i = 0; i < hediffCount; i++)
            {
                HediffRec rec;
                rec.Def = Str(table, r.ReadByte());
                rec.Part = Str(table, r.ReadByte());
                rec.Ordinal = r.ReadByte();
                rec.Severity = r.ReadSingle();
                rec.AgeTicks = r.ReadInt32();
                rec.TendTicksLeft = r.ReadInt32();
                rec.TendQuality = r.ReadByte() / 255f;
                byte hflags = r.ReadByte();
                rec.Permanent = (hflags & HediffFlagPermanent) != 0;
                rec.PainCategory = r.ReadByte();
                ApplyHediffs.Add(rec);
            }

            // ---- 标量段（只有 fragIndex=0 带；不带的话这三个 static 容器保持上一片的原样，没人会读）----
            bool hasScalars = (pflags & PawnFlagHasScalars) != 0;
            if (hasScalars)
            {
                // 需求：1 字节条数 + 每条 2 字节（defName 索引 + 现值）。条数必须无条件读，
                // 否则后面整段错位；defName 解析不出来也要把 2 字节读掉（只是不落地）。
                int needCount = r.ReadByte();
                RxNeeds.Clear();
                for (int i = 0; i < needCount; i++)
                {
                    string needDef = Str(table, r.ReadByte());
                    byte needPct = r.ReadByte();
                    if (string.IsNullOrEmpty(needDef))
                    {
                        continue;   // 名字表里解析不出来（0 号空串）：这 2 字节已经读过，不会错位
                    }
                    MirrorStream.NeedWire nw;
                    nw.Def = needDef;
                    nw.Pct = needPct;
                    RxNeeds.Add(nw);
                }

                RxHasVitals = (pflags & PawnFlagHasVitals) != 0;
                if (RxHasVitals)
                {
                    RxVital.PawnId = pawnId;
                    RxVital.Pct = r.ReadByte();
                    RxVital.Flags = r.ReadByte();
                }
                RxMood = r.ReadByte();
                int thoughtCount = r.ReadByte();
                // 每条 3 字节：def 索引 + 阶段号 + 该行显示的心情点数（见文件头）。
                // 无论名字解析得出来解析不出来，这三字节都必须读掉，否则后面全部错位。
                ApplyThoughtWires.Clear();
                for (int i = 0; i < thoughtCount; i++)
                {
                    string name = Str(table, r.ReadByte());
                    byte stage = r.ReadByte();
                    sbyte offset = r.ReadSByte();
                    if (string.IsNullOrEmpty(name))
                    {
                        continue;
                    }
                    MoodSync.MoodThoughtWire wire;
                    wire.Def = name;
                    wire.Stage = stage;
                    wire.Offset = offset;
                    ApplyThoughtWires.Add(wire);
                }
                RxMental = null;
                if ((pflags & PawnFlagHasMental) != 0)
                {
                    RxMental = Str(table, r.ReadByte());
                }
                RxHasJob = (pflags & PawnFlagHasJob) != 0;
                if (RxHasJob)
                {
                    RxJobDef = Str(table, r.ReadByte());
                    RxJobTarget = r.ReadInt32();
                    RxJobX = r.ReadInt16();
                    RxJobZ = r.ReadInt16();
                    RxJobPct = r.ReadByte();
                }
                else
                {
                    RxJobDef = null;
                    RxJobTarget = 0;
                    RxJobX = 0;
                    RxJobZ = 0;
                    RxJobPct = 0;
                }
                // schema=5：固定 11 字节的"武器 + 手里的东西"，无条件读（见文件头字段表）。
                // 读端不做任何条件判断 —— 形状固定就不会错位，这是这条包最贵的教训。
                RxCarry.WeaponFlags = r.ReadByte();
                RxCarry.WeaponDef = Str(table, r.ReadByte());
                RxCarry.WeaponStuff = Str(table, r.ReadByte());
                RxCarry.AimByte = r.ReadByte();
                RxCarry.CarryFlags = r.ReadByte();
                RxCarry.CarryDef = Str(table, r.ReadByte());
                RxCarry.CarryStuff = Str(table, r.ReadByte());
                RxCarry.CarryCellX = r.ReadInt16();
                RxCarry.CarryCellZ = r.ReadInt16();
                // schema=6：固定 1 字节的飞行高度因子，同样无条件读（形状固定就不会错位）。
                RxFlightFactor = r.ReadByte();
                // schema=7：穿着 / 非主手装备 / 技能。**三个条数字节照常无条件读**，
                // 记录也是定长的（7 / 3 / 7 字节）—— defName 在本端查不到也要把字节读掉，
                // 这是这条包最贵的教训（schema=5 那 11 字节就是这么定的）。
                int wearCount = r.ReadByte();
                RxGear.Wear.Clear();
                for (int i = 0; i < wearCount; i++)
                {
                    MirrorWear.WearWire w;
                    w.Def = Str(table, r.ReadByte());
                    w.Stuff = Str(table, r.ReadByte());
                    w.QByte = r.ReadByte();
                    w.Style = Str(table, r.ReadByte());
                    w.R = r.ReadByte();
                    w.G = r.ReadByte();
                    w.B = r.ReadByte();
                    if (string.IsNullOrEmpty(w.Def))
                    {
                        continue;   // 名字表里解析不出来：7 个字节已经读过，不会错位，只是不落地
                    }
                    RxGear.Wear.Add(w);
                }
                int gearCount = r.ReadByte();
                RxGear.Gear.Clear();
                for (int i = 0; i < gearCount; i++)
                {
                    MirrorGear.GearWire g;
                    g.Def = Str(table, r.ReadByte());
                    g.Stuff = Str(table, r.ReadByte());
                    g.QByte = r.ReadByte();
                    if (string.IsNullOrEmpty(g.Def))
                    {
                        continue;
                    }
                    RxGear.Gear.Add(g);
                }
                int abilityCount = r.ReadByte();
                RxGear.Abilities.Clear();
                for (int i = 0; i < abilityCount; i++)
                {
                    MirrorAbility.AbilityWire a;
                    a.Def = Str(table, r.ReadByte());
                    a.Remaining = r.ReadUInt16();
                    a.Duration = r.ReadUInt16();
                    a.Charges = r.ReadByte();
                    a.MaxCharges = r.ReadByte();
                    if (string.IsNullOrEmpty(a.Def))
                    {
                        continue;
                    }
                    RxGear.Abilities.Add(a);
                }
                RxGear.Truncated = (pflags & PawnFlagGearTruncated) != 0;
                // schema=8：固定 7 字节的"灵能与神经热"，同样**无条件读**（形状固定就不会错位）。
                RxPsy.Flags = r.ReadByte();
                RxPsy.Entropy = r.ReadUInt16();
                RxPsy.Psyfocus = r.ReadUInt16();
                RxPsy.Target = r.ReadUInt16();
            }

            bool fragLast = (pflags & PawnFlagFragLast) != 0;
            if (fragIndex == 0 && fragLast)
            {
                ApplyNow(tile, pawnId, ApplyHediffs, hasScalars,
                         RxNeeds, RxHasVitals, RxVital, RxMood, ApplyThoughtWires, RxMental,
                         RxHasJob, RxJobDef, RxJobTarget, RxJobX, RxJobZ, RxJobPct,
                         RxCarry,
                         RxFlightFactor,
                         RxGear,
                         RxPsy,
                         (pflags & PawnFlagTruncated) == 0,
                         (pflags & PawnFlagThoughtsTruncated) == 0,
                         hostTick, round);
                return;
            }
            StashFragment(tile, pawnId, hostTick, round, fragIndex, fragLast, pflags);
        }

        // 快路径的标量暂存（每人一次，静态复用）。RxNeeds 只在"读完这个人的标量段 → 立刻落地"
        // 之间有效；分片路径会复制一份进 Piece（见 StashFragment）。
        private static bool RxHasVitals;
        private static MirrorStream.VitalWire RxVital;
        private static byte RxMood;
        private static string RxMental;
        private static bool RxHasJob;
        private static string RxJobDef;
        private static int RxJobTarget;
        private static short RxJobX;
        private static short RxJobZ;
        private static byte RxJobPct;
        /// <summary>
        /// schema=5 尾部那 11 字节的暂存（和 RxNeeds 同一个口径：快路径读完立刻落地，
        /// 分片路径复制一份进 Piece）。
        /// </summary>
        private static readonly VisualRebuild.CarryDrawState RxCarry = new VisualRebuild.CarryDrawState();
        /// <summary>schema=6 尾部那 1 字节（飞行高度因子）的暂存，口径和 RxCarry 一样。</summary>
        private static byte RxFlightFactor;
        /// <summary>
        /// schema=7 尾部那一段（穿着 / 非主手装备 / 技能）的暂存，口径和 RxCarry 一样：
        /// 快路径读完立刻落地，分片路径复制一份进 Piece（`Piece.Gear`）。
        /// </summary>
        private static readonly GearBlock RxGear = new GearBlock();
        /// <summary>schema=8 尾部那固定 7 字节（灵能）的暂存，口径和 RxCarry / RxGear 一样。</summary>
        private static MirrorPsy.PsyWire RxPsy;

        /// <summary>一片已经**解析成字符串**的伤/标量（解析在到达时就做，所以能跨包拼）。</summary>
        private sealed class Piece
        {
            public List<HediffRec> Hediffs;
            public bool HasScalars;
            /// <summary>这一片的全部需求（defName + 现值）。分片时是**复制**的一份，不是 RxNeeds 的引用。</summary>
            public List<MirrorStream.NeedWire> Needs;
            public bool HasVitals;
            public MirrorStream.VitalWire Vital;
            public byte Mood;
            public List<MoodSync.MoodThoughtWire> Thoughts;
            public string Mental;
            public bool HasJob;
            public string JobDef;
            public int JobTarget;
            public short JobX;
            public short JobZ;
            public byte JobPct;
            /// <summary>这一片的"武器 + 手里的东西"（只在 hasScalars 的那一片有意义）。</summary>
            public VisualRebuild.CarryDrawState Carry;
            /// <summary>这一片的飞行高度因子（schema=6，只在 hasScalars 的那一片有意义）。</summary>
            public byte FlightFactor;
            /// <summary>这一片的穿着 / 非主手装备 / 技能（schema=7，只在 hasScalars 的那一片有意义）。</summary>
            public GearBlock Gear;
            /// <summary>这一片的灵能状态（schema=8，只在 hasScalars 的那一片有意义）。</summary>
            public MirrorPsy.PsyWire Psy;
            public bool Truncated;
            public bool ThoughtsTruncated;
        }

        private sealed class PendingPawn
        {
            public long Tick;
            public ushort Round;
            /// <summary>这组碎片第一片到达的墙钟时间。超过 FragmentSetTtlMs 还没凑齐就丢弃 ——
            /// 既防"半截分片挂到表满"，也防 round 绕回（65536 轮 ≈ 1.8 小时）后把两圈的碎片拼到一起。</summary>
            public long CreatedMs;
            /// <summary>带 fragLast 的那一片的序号；-1 = 还没见到，这一组不算齐。</summary>
            public int LastIndex = -1;
            public readonly Dictionary<int, Piece> Pieces = new Dictionary<int, Piece>(2);
        }

        /// <summary>一组分片最多攒多久。碎片是同一条流上的连续包，正常几十毫秒就到齐。</summary>
        private const long FragmentSetTtlMs = 5000L;

        private static readonly Dictionary<long, PendingPawn> Pending = new Dictionary<long, PendingPawn>();

        private static int _fragStale;
        private static int _fragIncomplete;

        private static void StashFragment(int tile, int pawnId, long hostTick, ushort round,
                                          int fragIndex, bool fragLast, byte pflags)
        {
            if (fragIndex > MaxFragmentsPerPawn)
            {
                WarnThrottled("fragrange:" + pawnId, Prefix + " pawn state: fragment index " + fragIndex +
                                                      " out of range, dropped (tile=" + tile + " pawn=" + pawnId + ")");
                return;
            }
            long key = StateKey(tile, pawnId);
            long nowMs = NowMs();
            PendingPawn pp;
            if (!Pending.TryGetValue(key, out pp))
            {
                if (Pending.Count >= MaxPendingEntries)
                {
                    _fragIncomplete += Pending.Count;
                    Pending.Clear();
                    WarnThrottled("pendclear", Prefix + " pawn state: pending fragment table cleared (cap " +
                                                 MaxPendingEntries + ")");
                }
                pp = new PendingPawn();
                pp.Tick = hostTick;
                pp.Round = round;
                pp.CreatedMs = nowMs;
                Pending[key] = pp;
            }
            else
            {
                int cmp = CompareStamp(hostTick, round, pp.Tick, pp.Round);
                if (cmp < 0)
                {
                    // 比手上这组还旧的碎片：丢掉并计数（新覆盖旧的另一半）。
                    _fragStale++;
                    NoteThrottled("fragstale:" + pawnId, Prefix + " pawn state: stale fragment dropped tile=" + tile +
                                                          " pawn=" + pawnId + " tick=" + hostTick + " round=" + round +
                                                          " (holding tick=" + pp.Tick + " round=" + pp.Round + ")");
                    return;
                }
                if (cmp > 0 || nowMs - pp.CreatedMs > FragmentSetTtlMs)
                {
                    // 新的一轮，或者这一组攒太久了（半截分片 / round 绕回后的旧碎片）：
                    // 上一组作废（全量流，这一轮会重发整份）。表里要能看到这笔账。
                    if (pp.Pieces.Count > 0)
                    {
                        _fragIncomplete++;
                        NoteThrottled("fragdrop:" + pawnId, Prefix + " pawn state: fragment set abandoned tile=" + tile +
                                                             " pawn=" + pawnId + " got=" + pp.Pieces.Count +
                                                             " of last=" + pp.LastIndex +
                                                             (cmp > 0 ? " (newer round)" : " (ttl)"));
                    }
                    pp.Pieces.Clear();
                    pp.LastIndex = -1;
                    pp.Tick = hostTick;
                    pp.Round = round;
                    pp.CreatedMs = nowMs;
                }
            }

            Piece piece = new Piece();
            piece.Hediffs = new List<HediffRec>(ApplyHediffs.Count);
            for (int i = 0; i < ApplyHediffs.Count; i++)
            {
                piece.Hediffs.Add(ApplyHediffs[i]);
            }
            piece.HasScalars = (pflags & PawnFlagHasScalars) != 0;
            if (piece.HasScalars)
            {
                // RxNeeds 是静态复用的，下一个人的标量段会把它清掉 —— 必须复制一份留着拼片。
                piece.Needs = new List<MirrorStream.NeedWire>(RxNeeds.Count);
                for (int i = 0; i < RxNeeds.Count; i++)
                {
                    piece.Needs.Add(RxNeeds[i]);
                }
                piece.HasVitals = RxHasVitals;
                piece.Vital = RxVital;
                piece.Mood = RxMood;
                piece.Thoughts = new List<MoodSync.MoodThoughtWire>(ApplyThoughtWires.Count);
                for (int i = 0; i < ApplyThoughtWires.Count; i++)
                {
                    piece.Thoughts.Add(ApplyThoughtWires[i]);
                }
                piece.Mental = RxMental;
                piece.HasJob = RxHasJob;
                piece.JobDef = RxJobDef;
                piece.JobTarget = RxJobTarget;
                piece.JobX = RxJobX;
                piece.JobZ = RxJobZ;
                piece.JobPct = RxJobPct;
                // 尾部那 11 字节：必须是**复制**（RxCarry 是静态复用的，下一个人会把它盖掉）。
                piece.Carry = new VisualRebuild.CarryDrawState();
                piece.Carry.WeaponDef = RxCarry.WeaponDef;
                piece.Carry.WeaponStuff = RxCarry.WeaponStuff;
                piece.Carry.WeaponFlags = RxCarry.WeaponFlags;
                piece.Carry.AimByte = RxCarry.AimByte;
                piece.Carry.CarryDef = RxCarry.CarryDef;
                piece.Carry.CarryStuff = RxCarry.CarryStuff;
                piece.Carry.CarryFlags = RxCarry.CarryFlags;
                piece.Carry.CarryCellX = RxCarry.CarryCellX;
                piece.Carry.CarryCellZ = RxCarry.CarryCellZ;
                piece.FlightFactor = RxFlightFactor;
                // 尾部那一段（穿着 / 非主手装备 / 技能）：**必须是复制**（RxGear 是静态复用的，
                // 下一个人的标量段会把它清掉）。
                piece.Gear = new GearBlock();
                piece.Gear.CopyFrom(RxGear);
                piece.Psy = RxPsy;
            }
            piece.Truncated = (pflags & PawnFlagTruncated) != 0;
            piece.ThoughtsTruncated = (pflags & PawnFlagThoughtsTruncated) != 0;
            pp.Pieces[fragIndex] = piece;
            if (fragLast)
            {
                pp.LastIndex = fragIndex;
            }
            if (pp.LastIndex < 0)
            {
                return;
            }
            for (int i = 0; i <= pp.LastIndex; i++)
            {
                if (!pp.Pieces.ContainsKey(i))
                {
                    return;   // 还缺片，等它到
                }
            }
            Pending.Remove(key);
            MergeAndApply(tile, pawnId, pp);
        }

        private static void MergeAndApply(int tile, int pawnId, PendingPawn pp)
        {
            List<HediffRec> all = new List<HediffRec>();
            Piece scalars = null;
            bool truncated = false;
            bool thoughtsTruncated = false;
            for (int i = 0; i <= pp.LastIndex; i++)
            {
                Piece piece = pp.Pieces[i];
                if (piece == null)
                {
                    continue;
                }
                if (piece.HasScalars)
                {
                    scalars = piece;
                }
                truncated |= piece.Truncated;
                thoughtsTruncated |= piece.ThoughtsTruncated;
                if (piece.Hediffs != null)
                {
                    all.AddRange(piece.Hediffs);
                }
            }
            if (scalars == null)
            {
                // 第 0 片丢了（Unreliable 上很正常）→ 拼不出来。不落地，等下一轮全量重发。
                _fragIncomplete++;
                NoteThrottled("fragmiss:" + pawnId, Prefix + " pawn state: fragment set has no scalars piece, dropped tile=" +
                                                     tile + " pawn=" + pawnId + " got=" + pp.Pieces.Count +
                                                     " of last=" + pp.LastIndex);
                return;
            }
            ApplyNow(tile, pawnId, all, true,
                     scalars.Needs, scalars.HasVitals, scalars.Vital, scalars.Mood, scalars.Thoughts, scalars.Mental,
                     scalars.HasJob, scalars.JobDef, scalars.JobTarget, scalars.JobX, scalars.JobZ, scalars.JobPct,
                     scalars.Carry,
                     scalars.FlightFactor,
                     scalars.Gear,
                     scalars.Psy,
                     !truncated, !thoughtsTruncated, pp.Tick, pp.Round);
        }

        /// <summary>
        /// 唯一落地口：单片和拼好的整份都走这里，保证"落地前先过记录级闸"只有一处。
        /// allowDelete=false 时这一轮只补/只改，不删（清单不完整时会走到）。
        /// </summary>
        private static void ApplyNow(int tile, int pawnId, List<HediffRec> hediffs,
                                     bool hasScalars, List<MirrorStream.NeedWire> needs, bool hasVitals, MirrorStream.VitalWire vital,
                                     byte mood, List<MoodSync.MoodThoughtWire> thoughts, string mental,
                                     bool hasJob, string jobDef, int jobTarget, short jobX, short jobZ, byte jobPct,
                                     VisualRebuild.CarryDrawState carry,
                                     byte flightFactor,
                                     GearBlock gear,
                                     MirrorPsy.PsyWire psy,
                                     bool allowDelete, bool allowThoughtDelete, long hostTick, ushort round)
        {
            Pawn p = MirrorStream.PawnOfOriginalId(tile, pawnId);
            if (p == null)
            {
                // 这个人还没在镜像图上出现（包比 52 号的落地早到）：这一轮跳过，100 ms 后还有下一份全量。
                return;
            }
            if (!AcceptStateWrite(tile, pawnId, hostTick, round))
            {
                // 旧轮次（分片攒齐得晚）或者同一轮重复到达：绝不让它盖掉已经写进去的新状态。
                NoteThrottled("stateold:" + pawnId, Prefix + " pawn state: write refused (not newer) tile=" + tile +
                                                     " pawn=" + pawnId + " tick=" + hostTick + " round=" + round);
                return;
            }
            // 这个人已经用整份落地了：上几轮没收齐的分片作废（否则会一直挂着，直到表满被清）。
            Pending.Remove(StateKey(tile, pawnId));
            if (hasScalars)
            {
                if (hasVitals)
                {
                    MirrorStream.VitalWire vw = vital;
                    vw.PawnId = pawnId;
                    ApplyVitals.Add(vw);
                }
            }
            try
            {
                HealthSync.ApplyAligned(p, tile, hediffs, allowDelete);
            }
            catch (Exception e)
            {
                WarnThrottled("health:" + tile + ":" + pawnId,
                              Prefix + " pawn state: health align failed tile=" + tile + " pawn=" + pawnId +
                              ": " + e.Message);
            }
            if (!hasScalars)
            {
                // 后续片只带伤：标量段归第 0 片写（拼片时也是这么取的），这里不再重复写。
                return;
            }
            try
            {
                // 心情值 + 原因清单一起落地：ApplyThoughts 会把这条清单对齐到
                // pawn.needs.mood.thoughts.memories.Memories（补 / 改 / 删），并清掉镜像人
                // 自己算出来的 situational 行。allowDelete 在清单被截断时为 false。
                MoodSync.ApplyThoughts(p, tile, pawnId, mood, thoughts, allowThoughtDelete);
                if (mental != null)
                {
                    MoodSync.ApplyMental(tile, pawnId, mental);
                }
            }
            catch (Exception e)
            {
                WarnThrottled("mood:" + tile + ":" + pawnId,
                              Prefix + " pawn state: mood apply failed tile=" + tile + " pawn=" + pawnId +
                              ": " + e.Message);
            }
            if (hasJob)
            {
                try
                {
                    JobSync.JobView view;
                    view.Job = jobDef;
                    view.TargetId = jobTarget;
                    view.CellX = jobX;
                    view.CellZ = jobZ;
                    view.Pct = jobPct;
                    view.Ms = 0;
                    JobSync.ApplyView(tile, pawnId, view);
                }
                catch (Exception e)
                {
                    WarnThrottled("job:" + tile + ":" + pawnId,
                                  Prefix + " pawn state: job apply failed tile=" + tile + " pawn=" + pawnId +
                                  ": " + e.Message);
                }
            }
            // 「这个人现在在跑什么 job」——只给**画**用。`Pawn_DrawTracker.DrawPos` 的第四项
            // `OffsetForcedByJob()` 读的是 `pawn.jobs.curDriver.ForcedBodyOffset`，镜像端没有 driver
            // （硬线：不 StartJob），所以按 jobDefName 在接收端查表还原（跳舞 / 躺床清醒 / 抱娃玩）。
            // 这里只登记一个字符串，不碰 jobs、不发 job、不 tick。详见 VisualRebuild 第 7b 节。
            // 这一句不需要新字段、不需要升 schema：jobDefName 本来就在这一段的 job 块里。
            VisualRebuild.NoteMirrorJob(p, hasJob ? jobDef : "");
            // 需求放在最后写：MoodSync.ApplyThoughts 也会写 needs.mood.CurLevel（同一个来源，
            // 值一样），放在它后面是为了保持"需求段最后落地"这个优先级 —— 和以前
            // "整包读完后统一 ApplyNeeds" 的顺序一致，谁也别在需求之后改需求。
            // 纯显示：只写 CurLevel，缺 Need 对象时补建；不跑 job、不 tick。
            MirrorStream.ApplyNeeds(p, needs);
            // 主手武器 + 手里拿的东西（schema=5）：只登记一份"图主说这个人手上是什么"，
            // 真正画的时候由 `VisualRebuild.MirrorCarryPaint` 去画。
            // **carryTracker 仍然一个字都不碰**（手里拎着的那件东西还是纯绘制，那是硬线）。
            if (carry != null)
            {
                VisualRebuild.NoteCarryDraw(p, carry.WeaponDef, carry.WeaponStuff, carry.WeaponFlags,
                                            carry.AimByte, carry.CarryDef, carry.CarryStuff, carry.CarryFlags,
                                            carry.CarryCellX, carry.CarryCellZ);
                // equipment 是唯一的例外（2026-12-09，用户方案乙）：原版那一整排按钮是**从
                // equipment 里长出来的**，不是从绘制状态里长出来的 ——
                //   · `RimWorld/Pawn_DraftController.cs:197`
                //     `if (Drafted && pawn.equipment.Primary != null && pawn.equipment.Primary.def.IsRangedWeapon)`
                //     → 「开火模式」toggle；
                //   · `Verse/Pawn_EquipmentTracker.cs:231-304 GetGizmos()` →
                //     `CompEquippable.GetVerbsCommands()` → `Command_VerbTarget`（「射击」/「近战攻击」）。
                // 不给真装备就只能在本文件里手搓一排假 Gizmo，而且以后每个版本都要追着原版改。
                // 三条硬约束（不进地图 / 不存档 / 画面只画一把）见 MirrorGear 的注释。
                MirrorGear.Sync(p, carry.WeaponDef, carry.WeaponStuff);
            }
            // 穿着 / 非主手装备 / 技能（schema=7）。三条各自"对齐"（多摘少补），
            // gear.Truncated 时只补不删（发送端被上限截断 / 这一轮字段不可信）。
            // 这三处的写入全部是"同步图主的状态"，不是玩家点的操作 —— 里面各自包了
            // `PawnOrderService.SuppressLocalIntercepts`（同一个开关，不另起第二套）。
            if (gear != null)
            {
                bool allowRemove = !gear.Truncated;
                // 穿着：所有镜像 pawn（衣着画面是给所有人看的，理由见 MirrorWear 类注释）。
                MirrorWear.Sync(p, gear.Wear, allowRemove);
                // 非主手 equipment / 技能：只给这张图上"我的人"（按钮只对可控的人有意义，
                // 这是 MirrorGear 约束 1 的同一条；判断在各自 Sync 里面）。
                MirrorGear.SyncExtra(p, gear.Gear, allowRemove);
                MirrorAbility.Sync(p, gear.Abilities, allowRemove);
            }
            // 灵能（schema=8）：神经热 / 焦点 / 期望焦点 / 上限开关 —— 原版那颗 Command_Psycast
            // 灰不灰、Psycast.GizmoDisabled 判不判"焦点不够"，读的就是镜像 pawn 自己的这几个值
            // （取证见文件头"灵能与神经热为什么也要同步"）。只写本端自己人；写入里面包了
            // `PawnOrderService.SuppressLocalIntercepts`。
            MirrorPsy.Sync(p, psy);
            // 灵能等级：`GetPsylinkLevel()` 读的是 `Hediff_Psylink.level`，而 HealthSync 只写了
            // severityInt（`Hediff_Level.level` 靠 tick 时 `Severity = level` 绑定，镜像端不 tick）。
            // 这里在 `HealthSync.ApplyAligned` 之后从 severity 还原 —— 不另造 hediff、不发新字段。
            // 必须放在 HealthSync 之后：本函数开头刚跑过 ApplyAligned。
            MirrorPsy.SyncPsylinkLevel(p);
            // 飞行高度因子（schema=6）：只登记一个 0..1 的 float，绘制时由
            // `Pawn_DrawTracker.FlyingOffset` / `FlightYOffset` 上的两个 postfix 取走。
            // **不建 Pawn_FlightTracker**（那是世界状态：它自己会 SetAnimation/ForceLand/Kill）。
            VisualRebuild.NoteMirrorFlight(p, flightFactor);
        }

        /// <summary>
        /// 覆盖层（kind 1）的内容：进度条 + "倒地/流血/麻醉"翻转时那一句摘要。
        /// 包头（hostTick/round/seq）已经在 Handle 里读掉了，这里只读正文。
        /// </summary>
        private static void ReadOverlay(int tile, BinaryReader r)
        {
            Map map = MirrorStream.MirrorMapOf(tile);
            int barCount = r.ReadUInt16();
            ApplyBars.Clear();
            for (int i = 0; i < barCount; i++)
            {
                MirrorStream.BarWire bw;
                bw.PawnId = r.ReadInt32();
                bw.Pct = r.ReadByte();
                bw.AnchorId = r.ReadInt32();
                bw.Flags = r.ReadByte();
                bw.OffsetZ100 = r.ReadSByte();
                ApplyBars.Add(bw);
            }
            if (ApplyBars.Count > 0 && map != null)
            {
                MirrorStream.ApplyBars(tile, map, ApplyBars);
            }
            int noteCount = r.ReadUInt16();
            ApplyNotes.Clear();
            for (int i = 0; i < noteCount; i++)
            {
                MirrorStream.VitalNoteWire nw = default;
                nw.PawnId = r.ReadInt32();
                nw.Note = r.ReadString();
                ApplyNotes.Add(nw);
            }
            if (ApplyNotes.Count > 0)
            {
                MirrorStream.ApplyVitalNotes(tile, ApplyNotes);
            }
        }

        private static readonly string[] EmptyStrings = new string[0];

        private static string Str(string[] table, byte idx)
        {
            if (table == null || idx >= table.Length)
            {
                return "";
            }
            return table[idx] ?? "";
        }

        // ============================================================================================
        // 编码：一条 chunk
        // ============================================================================================

        private static int _chunksSent;
        private static int _pawnsSent;
        private static long _lastSummaryMs;

        /// <summary>
        /// 10 秒一条汇总：发了几条包 / 几个人次 / 有几个人分了片 / 收到端丢了多少旧包和半截分片。
        /// 没有它就无法回答"10 Hz 到底在不在跑""旧包到底丢了多少"这两个问题。
        /// </summary>
        private static void NoteSent(int chunks, int pawns)
        {
            _chunksSent += chunks;
            _pawnsSent += pawns;
            long now = NowMs();
            if (_lastSummaryMs == 0L)
            {
                _lastSummaryMs = now;
                return;
            }
            if (now - _lastSummaryMs < 10000L)
            {
                return;
            }
            _lastSummaryMs = now;
            int stale = 0;
            int dup = 0;
            foreach (KeyValuePair<int, WireState> kv in WireStates)
            {
                stale += kv.Value.Stale;
                dup += kv.Value.Dup;
            }
            RimLog.Message(Prefix + " pawn state: 10s 内发出 " + _chunksSent + " 条包 / " +
                           _pawnsSent + " 个人次（90 号，10 Hz 全量，Unreliable）" +
                           HealthSync.TakeSplitSummary() +
                           "；收到端丢弃 stale=" + stale + " dup=" + dup +
                           " frag-stale=" + _fragStale + " frag-incomplete=" + _fragIncomplete);
            _chunksSent = 0;
            _pawnsSent = 0;
        }

        /// <summary>分包器。名字表是**每包**一份，所以任何一条包都能单独解开，不依赖上一包。</summary>
        private sealed class ChunkBuilder
        {
            private readonly MemoryStream _rec = new MemoryStream(512);
            private readonly BinaryWriter _recW;
            private readonly MemoryStream _pair = new MemoryStream(64);
            private readonly BinaryWriter _pairW;
            private readonly List<string> _names = new List<string>(8);
            private readonly Dictionary<string, int> _nameIdx = new Dictionary<string, int>(StringComparer.Ordinal);
            private int _tableBytes;
            private int _pawns;
            private int _pairs;

            internal ChunkBuilder()
            {
                _recW = new BinaryWriter(_rec);
                _pairW = new BinaryWriter(_pair);
            }

            internal int Pawns
            {
                get { return _pawns; }
            }

            internal int Pairs
            {
                get { return _pairs; }
            }

            private int TotalBytes
            {
                get
                {
                    // 包头 + strCount + 表 + 人数 + 记录 + 社交条数 + 社交
                    return HeaderBytes + 2 + _tableBytes + 2 + (int)_rec.Length + 2 + (int)_pair.Length;
                }
            }

            /// <summary>
            /// 这一片最多能装几条伤（估算）。只用来给重试一个起点 —— 真正的判据永远是
            /// TryEncodeFragment 里编码完的 TotalBytes，估算错了就按超出的字节数往回退。
            /// </summary>
            internal int SuggestTake(PawnData d, int hedStart, int remaining, bool withScalars)
            {
                if (remaining <= 0)
                {
                    return 0;
                }
                // TotalBytes 已经含 包头/名字表/已写记录/社交，所以这里的 room 就是"这一包还剩多少"。
                int scalars = withScalars ? ScalarBytes(d) : 0;
                int room = BodyBudget - TotalBytes - 7 - scalars;
                if (room <= 0)
                {
                    return 0;
                }
                int take = room / HediffBytes;
                if (take > remaining)
                {
                    take = remaining;
                }
                // 名字表还要占：这一片里出现的"还没进表"的名字要再扣一遍（两三遍就收敛）。
                for (int pass = 0; pass < 3 && take > 0; pass++)
                {
                    int names = NameBytesFor(d, hedStart, take, withScalars);
                    if (names <= 0)
                    {
                        break;
                    }
                    int shrunk = (room - names) / HediffBytes;
                    if (shrunk >= take)
                    {
                        break;
                    }
                    take = shrunk < 0 ? 0 : shrunk;
                }
                return take;
            }

            /// <summary>
            /// 试写一个分片。放不下就回滚（记录流 + 名字表一起退）并返回 false，
            /// <paramref name="over"/> = 超出预算多少字节，调用方据此一次退够，不用一条一条试。
            /// </summary>
            internal bool TryEncodeFragment(PawnData d, int hedStart, int take, int fragIndex, bool withScalars,
                                            bool fragLast, bool truncated, out int over)
            {
                over = 0;
                int savedNames = _names.Count;
                int savedTable = _tableBytes;
                long savedRec = _rec.Length;
                try
                {
                    EncodeFragment(d, hedStart, take, fragIndex, withScalars, fragLast, truncated);
                }
                catch (Exception e)
                {
                    WarnThrottled("enc:" + d.PawnId,
                                  Prefix + " pawn state: encode failed id=" + d.PawnId + ": " + e.Message);
                    TruncateTo(_rec, savedRec);
                    RollbackNames(savedNames, savedTable);
                    over = 1;
                    return false;
                }
                if (TotalBytes <= BodyBudget)
                {
                    return true;
                }
                over = TotalBytes - BodyBudget;
                TruncateTo(_rec, savedRec);
                RollbackNames(savedNames, savedTable);
                return false;
            }

            /// <summary>标量段的字节数（第一片才带）。</summary>
            private static int ScalarBytes(PawnData d)
            {
                int n = 1 + d.Needs.Count * 2;               // 需求：条数 1 + 每条 2（defName 索引 + 现值）
                if (d.HasVitals)
                {
                    n += 2;
                }
                n += 1;                                      // 心情
                n += 1;                                      // 想法条数
                n += d.Thoughts.Count * 3;
                if (!string.IsNullOrEmpty(d.Mental))
                {
                    n += 1;                                  // 崩溃 def 索引
                }
                if (d.HasJob)
                {
                    n += 1 + 4 + 2 + 2 + 1;                  // def 索引 + targetId + cellX + cellZ + 进度
                }
                n += 11;                                     // 武器 + 手里的东西（schema=5，固定 11）
                n += 1;                                      // 飞行高度因子（schema=6，固定 1）
                // 穿着 / 非主手装备 / 技能（schema=7）：3 个条数字节 + 各自定长记录。
                n += 1 + d.Gear.Wear.Count * 7;
                n += 1 + d.Gear.Gear.Count * 3;
                n += 1 + d.Gear.Abilities.Count * 7;
                n += 7;                                      // 灵能与神经热（schema=8，固定 7）
                return n;
            }

            private int NameBytesFor(PawnData d, int hedStart, int take, bool withScalars)
            {
                int n = 0;
                int end = hedStart + take;
                if (end > d.Hediffs.Count)
                {
                    end = d.Hediffs.Count;
                }
                for (int i = hedStart; i < end; i++)
                {
                    HediffRec rec = d.Hediffs[i];
                    n += NewNameBytes(rec.Def);
                    if (!string.IsNullOrEmpty(rec.Part))
                    {
                        n += NewNameBytes(rec.Part);
                    }
                }
                if (!withScalars)
                {
                    return n;
                }
                for (int i = 0; i < d.Needs.Count; i++)
                {
                    n += NewNameBytes(d.Needs[i].Def);   // 需求 defName 也要进名字表
                }
                if (!string.IsNullOrEmpty(d.Mental))
                {
                    n += NewNameBytes(d.Mental);
                }
                if (d.HasJob)
                {
                    n += NewNameBytes(d.JobDef ?? "");
                }
                for (int i = 0; i < d.Thoughts.Count; i++)
                {
                    n += NewNameBytes(d.Thoughts[i].Def);
                }
                // schema=5 尾部那两个 defName（+ 两个 stuff）也要进名字表。
                n += NewNameBytes(d.Carry.WeaponDef ?? "");
                n += NewNameBytes(d.Carry.WeaponStuff ?? "");
                n += NewNameBytes(d.Carry.CarryDef ?? "");
                n += NewNameBytes(d.Carry.CarryStuff ?? "");
                // schema=7：穿着（def + stuff + 风格）/ 非主手装备（def + stuff）/ 技能（def）的名字也要进表。
                for (int i = 0; i < d.Gear.Wear.Count; i++)
                {
                    MirrorWear.WearWire w = d.Gear.Wear[i];
                    n += NewNameBytes(w.Def ?? "");
                    n += NewNameBytes(w.Stuff ?? "");
                    n += NewNameBytes(w.Style ?? "");
                }
                for (int i = 0; i < d.Gear.Gear.Count; i++)
                {
                    MirrorGear.GearWire g = d.Gear.Gear[i];
                    n += NewNameBytes(g.Def ?? "");
                    n += NewNameBytes(g.Stuff ?? "");
                }
                for (int i = 0; i < d.Gear.Abilities.Count; i++)
                {
                    n += NewNameBytes(d.Gear.Abilities[i].Def ?? "");
                }
                return n;
            }

            private int NewNameBytes(string s)
            {
                if (string.IsNullOrEmpty(s))
                {
                    return 0;
                }
                return _nameIdx.ContainsKey(s) ? 0 : StrBytes(s);
            }

            /// <summary>
            /// 把流退回 saved 长度。**必须连带把 Position 一起退**：
            /// 只 SetLength 的话 Position 还停在被截掉的尾巴上，下一次 Write 会在那里写，
            /// 前面的空洞补 0、Length 反而变长 —— 整条包就成了一堆读不出来的垃圾。
            /// </summary>
            private static void TruncateTo(MemoryStream ms, long saved)
            {
                if (ms.Length > saved)
                {
                    ms.SetLength(saved);
                }
                if (ms.Position > saved)
                {
                    ms.Position = saved;
                }
            }

            internal bool TryAddPair(int a, int b, short opinion)
            {
                // 先算：10 字节 + 可能的 2 字节 count 已经在 TotalBytes 里了。
                if (TotalBytes + 10 > BodyBudget)
                {
                    return false;
                }
                _pairW.Write(a);
                _pairW.Write(b);
                _pairW.Write(opinion);
                _pairs++;
                // 社交对存在 → 包头要打 flags.bit0（BuildBody 里按 _pairs 决定）。
                return true;
            }

            private void RollbackNames(int savedNames, int savedTable)
            {
                if (_names.Count > savedNames)
                {
                    for (int i = savedNames; i < _names.Count; i++)
                    {
                        _nameIdx.Remove(_names[i]);
                    }
                    _names.RemoveRange(savedNames, _names.Count - savedNames);
                }
                _tableBytes = savedTable;
            }

            private int NameIndex(string s)
            {
                int idx;
                if (_nameIdx.TryGetValue(s, out idx))
                {
                    return idx;
                }
                idx = _names.Count;
                if (idx > 255)
                {
                    // 一包超过 255 个不同名字是不可能的（那已经 255 字节以上），兜住而已。
                    return 255;
                }
                _names.Add(s);
                _nameIdx[s] = idx;
                _tableBytes += StrBytes(s);
                return idx;
            }

            private static int StrBytes(string s)
            {
                if (string.IsNullOrEmpty(s))
                {
                    return 1;   // Write("") 只写一个 0 长度字节
                }
                int n = System.Text.Encoding.UTF8.GetByteCount(s);
                // BinaryWriter 的 7-bit 长度前缀：<=127 一个字节，之后每多 7 位多一个字节。
                int prefix = 1;
                int len = n;
                while (len >= 128)
                {
                    len >>= 7;
                    prefix++;
                }
                return prefix + n;
            }

            /// <summary>
            /// 写一条人记录（= 一个人的一个分片）。字段表见文件头。
            /// 只有 fragIndex=0 带标量段，后续片只带伤（每人能省 ~95 字节 × 片数）。
            /// </summary>
            private void EncodeFragment(PawnData d, int hedStart, int take, int fragIndex, bool withScalars,
                                        bool fragLast, bool truncated)
            {
                if (take < 0)
                {
                    take = 0;
                }
                if (take > 255)
                {
                    take = 255;   // hediffCount 是 1 字节；正常一片远到不了 255
                }
                bool hasMental = withScalars && !string.IsNullOrEmpty(d.Mental);
                bool hasJob = withScalars && d.HasJob;

                byte flags = 0;
                if (withScalars)
                {
                    flags |= PawnFlagHasScalars;
                }
                if (fragLast)
                {
                    flags |= PawnFlagFragLast;
                }
                if (hasJob)
                {
                    flags |= PawnFlagHasJob;
                }
                if (hasMental)
                {
                    flags |= PawnFlagHasMental;
                }
                if (withScalars && d.HasVitals)
                {
                    flags |= PawnFlagHasVitals;
                }
                if (truncated)
                {
                    flags |= PawnFlagTruncated;
                }
                if (withScalars && d.ThoughtsTruncated)
                {
                    flags |= PawnFlagThoughtsTruncated;
                }
                if (withScalars && d.Gear.Truncated)
                {
                    // 穿着 / 非主手装备 / 技能里有任何一条没发全 → 那一轮这三条只补不删（schema=7）。
                    flags |= PawnFlagGearTruncated;
                }

                _recW.Write(d.PawnId);
                _recW.Write(flags);
                _recW.Write((byte)fragIndex);
                _recW.Write((byte)take);
                for (int i = 0; i < take; i++)
                {
                    HediffRec rec = d.Hediffs[hedStart + i];
                    _recW.Write((byte)NameIndex(rec.Def));
                    _recW.Write(string.IsNullOrEmpty(rec.Part) ? (byte)255 : (byte)NameIndex(rec.Part));
                    _recW.Write((byte)rec.Ordinal);
                    _recW.Write(rec.Severity);
                    _recW.Write(rec.AgeTicks);
                    _recW.Write(rec.TendTicksLeft);
                    int q = (int)(rec.TendQuality * 255f);
                    if (q < 0)
                    {
                        q = 0;
                    }
                    else if (q > 255)
                    {
                        q = 255;
                    }
                    _recW.Write((byte)q);
                    _recW.Write(rec.Permanent ? HediffFlagPermanent : (byte)0);
                    _recW.Write(rec.PainCategory);
                }
                _pawns++;
                if (!withScalars)
                {
                    return;
                }
                // 需求：1 字节条数 + 每条（defName 索引 + 现值 0..255）。
                // 条数用 u8，所以发送端必须先按 MaxNeedsPerPawn 截过（MirrorStream.CollectNeed 里做的）。
                int needCount = d.Needs.Count;
                if (needCount > 255)
                {
                    needCount = 255;
                }
                _recW.Write((byte)needCount);
                for (int i = 0; i < needCount; i++)
                {
                    MirrorStream.NeedWire nw = d.Needs[i];
                    _recW.Write((byte)NameIndex(nw.Def));
                    _recW.Write(nw.Pct);
                }
                if (d.HasVitals)
                {
                    _recW.Write(d.Vital.Pct);
                    _recW.Write(d.Vital.Flags);
                }
                _recW.Write(d.Mood);
                _recW.Write((byte)d.Thoughts.Count);
                for (int i = 0; i < d.Thoughts.Count; i++)
                {
                    // 3 字节/条：def 索引 + 阶段号 + 该行显示的心情点数。
                    MoodSync.MoodThoughtWire wire = d.Thoughts[i];
                    _recW.Write((byte)NameIndex(wire.Def));
                    _recW.Write(wire.Stage);
                    _recW.Write(wire.Offset);
                }
                if (hasMental)
                {
                    _recW.Write((byte)NameIndex(d.Mental));
                }
                if (hasJob)
                {
                    _recW.Write((byte)NameIndex(d.JobDef ?? ""));
                    _recW.Write(d.JobTargetId);
                    _recW.Write(d.JobCellX);
                    _recW.Write(d.JobCellZ);
                    _recW.Write(d.JobPct);
                }
                // 尾部追加段（schema=5）：武器 + 手里拿的东西。**固定 11 字节、无条件写**，
                // 读端也是无条件读 11 字节 —— 不做条件读就不会错位。字段表见文件头。
                VisualRebuild.CarryDrawState carry = d.Carry;
                _recW.Write(carry.WeaponFlags);
                _recW.Write((byte)NameIndex(carry.WeaponDef ?? ""));
                _recW.Write((byte)NameIndex(carry.WeaponStuff ?? ""));
                _recW.Write(carry.AimByte);
                _recW.Write(carry.CarryFlags);
                _recW.Write((byte)NameIndex(carry.CarryDef ?? ""));
                _recW.Write((byte)NameIndex(carry.CarryStuff ?? ""));
                _recW.Write(carry.CarryCellX);
                _recW.Write(carry.CarryCellZ);
                // 尾部追加段（schema=6）：飞行高度因子 1 字节，同样**无条件写**。
                _recW.Write(d.FlightFactor);
                // 尾部追加段（schema=7）：穿着 / 非主手装备 / 技能。形状 = 3 个条数字节 + 各自定长记录，
                // 读端无条件读（见文件头"装备与状态"一节）。条数不可能超过上限（采集器截过），
                // 也再按 255 兜一次（u8 计数）。
                GearBlock gb = d.Gear;
                int wearCount = gb.Wear.Count;
                if (wearCount > 255)
                {
                    wearCount = 255;
                }
                _recW.Write((byte)wearCount);
                for (int i = 0; i < wearCount; i++)
                {
                    MirrorWear.WearWire w = gb.Wear[i];
                    // 7 字节定长：def / stuff / qbyte / style / r + g + b。
                    _recW.Write((byte)NameIndex(w.Def ?? ""));
                    _recW.Write((byte)NameIndex(w.Stuff ?? ""));
                    _recW.Write(w.QByte);
                    _recW.Write((byte)NameIndex(w.Style ?? ""));
                    _recW.Write(w.R);
                    _recW.Write(w.G);
                    _recW.Write(w.B);
                }
                int gearCount = gb.Gear.Count;
                if (gearCount > 255)
                {
                    gearCount = 255;
                }
                _recW.Write((byte)gearCount);
                for (int i = 0; i < gearCount; i++)
                {
                    MirrorGear.GearWire gw = gb.Gear[i];
                    // 3 字节定长：def / stuff / qbyte。
                    _recW.Write((byte)NameIndex(gw.Def ?? ""));
                    _recW.Write((byte)NameIndex(gw.Stuff ?? ""));
                    _recW.Write(gw.QByte);
                }
                int abilityCount = gb.Abilities.Count;
                if (abilityCount > 255)
                {
                    abilityCount = 255;
                }
                _recW.Write((byte)abilityCount);
                for (int i = 0; i < abilityCount; i++)
                {
                    MirrorAbility.AbilityWire aw = gb.Abilities[i];
                    // 7 字节定长：def / rem(u16) / dur(u16) / charges / maxCharges。
                    _recW.Write((byte)NameIndex(aw.Def ?? ""));
                    _recW.Write(aw.Remaining);
                    _recW.Write(aw.Duration);
                    _recW.Write(aw.Charges);
                    _recW.Write(aw.MaxCharges);
                }
                // 尾部追加段（schema=8）：灵能与神经热。**固定 7 字节、无条件写**，
                // 读端也是无条件读 7 字节（见文件头"灵能与神经热为什么也要同步"）。
                _recW.Write(d.Psy.Flags);
                _recW.Write(d.Psy.Entropy);
                _recW.Write(d.Psy.Psyfocus);
                _recW.Write(d.Psy.Target);
            }

            internal byte[] BuildBody(int tile, byte part, byte parts, long hostTick, ushort round, int seq)
            {
                if (_pawns == 0 && _pairs == 0)
                {
                    return null;
                }
                using (MemoryStream ms = new MemoryStream(TotalBytes + 16))
                {
                    using (BinaryWriter w = new BinaryWriter(ms))
                    {
                        w.Write(Schema);
                        w.Write(KindPawns);
                        w.Write(tile);
                        w.Write(hostTick);
                        w.Write(round);
                        w.Write(seq);
                        w.Write(part);
                        w.Write(parts);
                        w.Write(_pairs > 0 ? PacketFlagHasPairs : (byte)0);
                        w.Write((ushort)_names.Count);
                        for (int i = 0; i < _names.Count; i++)
                        {
                            w.Write(_names[i]);
                        }
                        w.Write((ushort)_pawns);
                        w.Write(_rec.GetBuffer(), 0, (int)_rec.Length);
                        w.Write((ushort)_pairs);
                        w.Write(_pair.GetBuffer(), 0, (int)_pair.Length);
                    }
                    return ms.ToArray();
                }
            }

            internal void Return()
            {
                TruncateTo(_rec, 0L);
                TruncateTo(_pair, 0L);
                _rec.Position = 0L;
                _pair.Position = 0L;
                _names.Clear();
                _nameIdx.Clear();
                _tableBytes = 0;
                _pawns = 0;
                _pairs = 0;
            }
        }

        /// <summary>chunk 复用池：10 Hz × 每条包都 new 一堆 MemoryStream 会让 GC 每帧抖一下。</summary>
        private static class ChunkCache
        {
            private static readonly Stack<List<ChunkBuilder>> Pool = new Stack<List<ChunkBuilder>>();

            internal static List<ChunkBuilder> Pop()
            {
                if (Pool.Count > 0)
                {
                    List<ChunkBuilder> list = Pool.Pop();
                    list.Clear();
                    return list;
                }
                return new List<ChunkBuilder>(2);
            }

            internal static void Push(List<ChunkBuilder> list)
            {
                if (Pool.Count < 4)
                {
                    Pool.Push(list);
                }
            }
        }

        // ---- 会话结束 ------------------------------------------------------------------

        /// <summary>由 MirrorStream.ResetAll 调（Session.cs 不动）。</summary>
        internal static void Reset()
        {
            try
            {
                Channels.Clear();
                WireStates.Clear();
                Pending.Clear();
                Applied.Clear();
                Budgets.Clear();
                _fragStale = 0;
                _fragIncomplete = 0;
                _registered = false;   // 下次 SendAll 会重新确认注册（WireRegistry.Clear 之后要能自愈）
                Pawns.Clear();
                Humans.Clear();
                ApplyHediffs.Clear();
                RxNeeds.Clear();
                ApplyVitals.Clear();
                ApplyBars.Clear();
                ApplyNotes.Clear();
                ApplyThoughtWires.Clear();
                Scratch.Hediffs.Clear();
                Scratch.Needs.Clear();
                Scratch.Thoughts.Clear();
                Scratch.Gear.Clear();
                RxGear.Clear();
                LoggedAt.Clear();
                _chunksSent = 0;
                _pawnsSent = 0;
                _lastSummaryMs = 0L;
                _budgetDeferred = 0;
                _lastBudgetLogMs = 0L;
                RimLog.Message(Prefix + " pawn state: reset (session closed)");
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " pawn state: reset failed: " + e);
            }
        }

        /// <summary>同一个 key 最多 10 秒一条 Warning。给"要人看见"的问题用。</summary>
        internal static void WarnThrottled(string key, string text)
        {
            try
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                long last;
                if (LoggedAt.TryGetValue(key, out last) && now - last < 10000L)
                {
                    return;
                }
                if (LoggedAt.Count > 400)
                {
                    LoggedAt.Clear();
                }
                LoggedAt[key] = now;
                RimLog.Warning(text);
            }
            catch
            {
            }
        }

        /// <summary>同一个 key 最多 10 秒一条 Message。给"计数/对账"用（stale=、frag= 这些）。</summary>
        internal static void NoteThrottled(string key, string text)
        {
            try
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                long last;
                if (LoggedAt.TryGetValue(key, out last) && now - last < 10000L)
                {
                    return;
                }
                if (LoggedAt.Count > 400)
                {
                    LoggedAt.Clear();
                }
                LoggedAt[key] = now;
                RimLog.Message(text);
            }
            catch
            {
            }
        }
    }
}
