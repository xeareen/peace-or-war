using System;
using System.Reflection;
using HarmonyLib;
using Verse;

namespace PeaceOrWar
{
    [StaticConstructorOnStartup]
    public static class Bootstrap
    {
        public const string Prefix = "[PeaceOrWar]";

        static Bootstrap()
        {
            RimLog.Message(Prefix + " loaded");
            try
            {
                var harmony = new Harmony("xeareen.peaceorwar");
                // 不能再用 harmony.PatchAll(assembly)：它是一个循环里逐个调 Patch()，中间任何一个
                // 补丁类抛异常，整个循环就断了 —— 后面几十个类一个都不挂，而日志只有一行 "harmony fail"。
                // 2026-12-04 02:27 就吃了这个亏：一个写错目标方法的类把宣战/访问按钮、跨指令协作勾、
                // 镜像图不许 tick 的那道闸全带走了，屏幕上看起来像是"功能被删了"。
                // 改成逐类挂、逐类接住，谁坏了谁单独记一行，别的照挂。
                PatchEveryClass(harmony, typeof(Bootstrap).Assembly);
                PeaceOrWar.MapMirror.RegisterPatches(harmony);
                PeaceOrWar.Net.BattleSession.RegisterPatches(harmony);
                PeaceOrWar.Net.MirrorStream.RegisterPatches(harmony);
                // 缺陷 3（用户 2026-12-08 实测）：镜像图上被征召的人走路不转向、全员朝南。
                // 补丁体在 MirrorVisualTick（拦 Verse.Pawn_RotationTracker.UpdateRotation），
                // 挂载入口只有这一个 —— 2026-12-08 验收发现它原来是嵌套在
                // MirrorStream.RegisterPatches 的**末尾**调的：那个方法有一长串步骤（门开关反射、
                // 进度条、生命体征 UIRoot……），前面任何一步没被接住，这一挂就跟着没了，
                // 而日志里只会缺一行、看不出因果。挪到这里：和别的 RegisterPatches 平级、位置固定。
                PeaceOrWar.Net.MirrorVisualTick.RegisterPatches(harmony);
                // 工作界面那两行挂在哪个窗口上要看装没装 Work Tab，所以走运行时注册。
                PeaceOrWar.Net.CollabSettings.RegisterPatches(harmony);
                // 「谁的标记谁的人干」：枚举所有工作类型，逐个挂"按目标判"的闸。
                PeaceOrWar.Net.CollabWorkGate.RegisterPatches(harmony);
                // 在别人图上下的五类命令（区域 / 清单 / 禁用 / 门下钉 / 计划）。
                // 「门」那条挂在 Building_Door.GetGizmos 现场 new 的 lambda 上，只能运行时枚举挂；
                // 其余钩子带 [HarmonyPatch]，由上面的 PatchEveryClass 自动挂。
                PeaceOrWar.Net.MapStateSync.RegisterPatches(harmony);

                var asm = typeof(Harmony).Assembly;
                string version = asm.GetName().Version != null ? asm.GetName().Version.ToString() : "?";
                string info = "";
                var attr = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
                if (attr != null && !string.IsNullOrEmpty(attr.InformationalVersion))
                {
                    info = " (" + attr.InformationalVersion + ")";
                }
                RimLog.Message(Prefix + " harmony ok v" + version + info + " from " + (string.IsNullOrEmpty(asm.Location) ? "<null>" : asm.Location));

                // 取证钩子：PatchAll 整体失败只会被下面的 catch 吞成一行 "harmony fail"，
                // 而"补丁没挂上"和"挂上了但目标方法这次没被调用"在日志里长得一模一样
                // （16:41 那轮的三个错里就有一次是这么被误判的）。这里直接问 Harmony 要补丁表。
                LogPatchOwner("Settlement.Attackable(get)",
                    AccessTools.PropertyGetter(typeof(RimWorld.Planet.Settlement), "Attackable"));
                LogPatchOwner("Settlement.GetCaravanGizmos",
                    AccessTools.Method(typeof(RimWorld.Planet.Settlement), "GetCaravanGizmos"));
                LogPatchOwner("CaravanArrivalAction_AttackSettlement.GetFloatMenuOptions",
                    AccessTools.Method(typeof(RimWorld.Planet.CaravanArrivalAction_AttackSettlement), "GetFloatMenuOptions"));
                LogPatchOwner("SettlementUtility.Attack",
                    AccessTools.Method(typeof(RimWorld.Planet.SettlementUtility), "Attack"));
                LogPatchOwner("Settlement.GetCaravanGizmos",
                    AccessTools.Method(typeof(RimWorld.Planet.Settlement), "GetCaravanGizmos"));
                LogPatchOwner("CaravanArrivalAction_VisitSettlement.Arrived",
                    AccessTools.Method(typeof(RimWorld.Planet.CaravanArrivalAction_VisitSettlement), "Arrived"));
                // 缺陷 2 / 缺陷 3 的挂载取证（2026-12-08）。这两行只有在补丁真的进了 Harmony 补丁表时
                // 才是 mine=True；"RegisterPatches 里打了成功日志"和"目标方法上真有我们的补丁"是两件事，
                // 上一轮就是靠猜分辨的，这里直接问 Harmony 要补丁表。
                LogPatchOwner("Pawn_RotationTracker.UpdateRotation",
                    AccessTools.Method(typeof(Verse.Pawn_RotationTracker), "UpdateRotation"));
                LogPatchOwner("Pawn_JobTracker.TryTakeOrderedJob",
                    AccessTools.Method(typeof(Verse.AI.Pawn_JobTracker), "TryTakeOrderedJob"));

                PeaceOrWar.VersionGuard.Check();
                PeaceOrWar.Net.NetManager.Init();
                RimLog.Message(Prefix + " build " + BuildStamp.Stamp);
                RimLog.Message(Prefix + " mod hash " + ModFingerprint.Hash + " (" + ModFingerprint.Count + " mods)");
                PeaceOrWar.Net.Session.HandleCommandLine();
                // 2a driver switch. Parsed here, not in Session, so the shipped dispatch stays untouched.
                foreach (string arg in Environment.GetCommandLineArgs())
                {
                    if (arg == "-peaceorwar-diag")
                    {
                        RimLog.DiagOn = true;
                        RimLog.Message(Prefix + " high-frequency diagnostics enabled");
                    }
                    if (arg == "-peaceorwar-ownerdiag")
                    {
                        PeaceOrWar.OwnerDiag.Enable();
                    }
                    if (arg == "-peaceorwar-sendmap")
                    {
                        PeaceOrWar.MapTransfer.EnableAutoSend();
                        RimLog.Message(Prefix + " map send armed by command line");
                    }
                    if (arg == "-peaceorwar-savetest")
                    {
                        PeaceOrWar.MapMirror.ArmSaveTest();
                    }
                    if (arg == "-peaceorwar-enterprobe")
                    {
                        PeaceOrWar.Net.MapEnter.ArmProbe();
                        RimLog.Message(Prefix + " map enter probe armed by command line");
                    }
                    if (arg == "-peaceorwar-penaltyprobe")
                    {
                        PeaceOrWar.Net.MapEnter.ArmPenaltyProbe();
                        RimLog.Message(Prefix + " penalty probe armed by command line");
                    }
                    if (arg == "-peaceorwar-reloadprobe")
                    {
                        PeaceOrWar.Net.MapEnter.ArmReloadProbe();
                        RimLog.Message(Prefix + " reload probe armed by command line");
                    }
                }
                SelfTest.Ping();
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " harmony fail: " + e);
            }
        }

        /// <summary>
        /// 逐类挂补丁。和 PatchAll 的差别只有一条：一个类失败不会中断其余的。
        /// 失败的那一类会单独打一行红字（类名 + 异常里最内层的那句 "Undefined target method ..."），
        /// 所以以后"某个按钮不见了"能直接从日志定位到是哪个补丁类，不用再靠猜。
        /// </summary>
        private static void PatchEveryClass(Harmony harmony, Assembly asm)
        {
            int ok = 0;
            int failed = 0;
            Type[] types;
            try
            {
                types = asm.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                types = ex.Types;
                RimLog.Warning(Prefix + " patch scan: some types failed to load, patching the rest");
            }
            for (int i = 0; i < types.Length; i++)
            {
                Type t = types[i];
                if (t == null || !t.IsClass)
                {
                    continue;
                }
                // 只处理带 [HarmonyPatch] 的类，和 PatchAll 的口径一致。
                if (!t.IsDefined(typeof(HarmonyPatch), false))
                {
                    continue;
                }
                try
                {
                    harmony.CreateClassProcessor(t).Patch();
                    ok++;
                }
                catch (Exception e)
                {
                    failed++;
                    RimLog.Error(Prefix + " patch class FAILED: " + t.FullName + " — " + Innermost(e));
                }
            }
            RimLog.Message(Prefix + " patches applied classes=" + ok + " failed=" + failed);
            if (failed > 0)
            {
                RimLog.Error(Prefix + " " + failed + " patch class(es) did not apply — the features they guard are OFF");
            }
        }

        /// <summary>异常链里最有用的那一句。Harmony 把真正原因包在 InnerException 里。</summary>
        private static string Innermost(Exception e)
        {
            while (e != null && e.InnerException != null)
            {
                e = e.InnerException;
            }
            return e == null ? "?" : (e.GetType().Name + ": " + e.Message);
        }

        private static void LogPatchOwner(string label, MethodBase target)        {
            if (target == null)
            {
                RimLog.Error(Prefix + " patch probe: " + label + " target NOT FOUND");
                return;
            }
            Patches patches = Harmony.GetPatchInfo(target);
            // owners 里可能坐着别的 mod 的补丁：只数个数会把"别人挂了"当成"我挂上了"。
            bool mine = patches != null && patches.Owners != null && patches.Owners.Contains("xeareen.peaceorwar");
            string owners = patches == null || patches.Owners == null ? "" : string.Join(",", patches.Owners);
            RimLog.Message(Prefix + " patch probe: " + label + " mine=" + mine + " owners=[" + owners + "]");
        }
    }

    public static class SelfTest
    {
        public static void Ping()
        {
            RimLog.Message(Bootstrap.Prefix + " ping");
        }
    }

    [HarmonyPatch(typeof(SelfTest), nameof(SelfTest.Ping))]
    public static class Patch_Ping
    {
        static void Postfix()
        {
            Log.Message(Bootstrap.Prefix + " patch hit");
        }
    }

    /// <summary>
    /// M2: LiteNetLib is not thread-safe, so PollEvents must run on the main thread.
    /// Root_Entry covers the main menu (client waiting to join), Root_Play covers in-game.
    /// </summary>
    [HarmonyPatch(typeof(Verse.Root_Entry), "Update")]
    public static class Patch_RootEntryUpdate
    {
        private static bool _logged;
        private static int _ticks;

        static void Postfix()
        {
            PeaceOrWar.Net.Session.TryAutoPlay();
            PeaceOrWar.Net.Session.TryDumpMods();
            PeaceOrWar.Net.Session.TickDiagPage();
            PeaceOrWar.Net.Session.Poll();
            PeaceOrWar.MapTransfer.TickAutoSend();
            PeaceOrWar.MapMirror.Tick();
            PeaceOrWar.Net.MapEnter.Tick();
            // No settlement dump here: Root_Entry runs on the main menu, where there is no world.
            // Calling it there threw a NullReferenceException every frame (2026-12-02 21:30).
            _ticks++;
            if (!_logged)
            {
                _logged = true;
                RimLog.Message(Bootstrap.Prefix + " entry poll active");
            }
            else if (_ticks % 1800 == 0)
            {
                // Poll 停摆排查：这一行每隔约 30s 出现一次，说明 Root_Entry.Update 还在跑。
                RimLog.Message(Bootstrap.Prefix + " entry poll alive ticks=" + _ticks);
            }
        }
    }


    [HarmonyPatch(typeof(Verse.Root_Play), "Update")]
    public static class Patch_RootPlayUpdate
    {
        private static bool _logged;
        private static int _ticks;

        static void Postfix()
        {
            // 可写性普查：进游戏后跑一次，之后幂等直接返回。日志形如 "[PeaceOrWar] field| 类.成员 | writable=…"。
            PeaceOrWar.FieldAudit.Run();
            PeaceOrWar.Net.Session.Poll();
            PeaceOrWar.MapTransfer.TickAutoSend();
            PeaceOrWar.MapMirror.Tick();
            PeaceOrWar.Net.MapEnter.Tick();
            PeaceOrWar.Net.BattleSession.Tick();
            PeaceOrWar.Net.MirrorStream.Tick();
            // 全量对齐的一致性探针：按字段分桶比对两端，只报不修，10 秒一次（-peaceorwar-consistency=off 可关）。
            PeaceOrWar.Net.MirrorConsistency.Tick();
            PeaceOrWar.OwnerDiag.Tick();
            PeaceOrWar.Net.TroopReturn.Tick();
            // 每 5 秒一次：某个人的人全走了，就把他留在这张图上的标记撤掉（用户 2026-12-04 选的口径）。
            PeaceOrWar.Net.CollabWorkGate.Tick();
            PeaceOrWar.Net.EscapeReturn.Tick();
            PeaceOrWar.Net.DeliveryAck.Tick();
            PeaceOrWar.Net.SettlementSync.TickHostLanded();
            PeaceOrWar.Net.SettlementSync.DumpOnce();
            PeaceOrWar.Net.RemoteBuild.Tick();
            PeaceOrWar.Net.MaterialLedger.Tick();
            // 2026-12-06：按"同步标准"全量镜像的五条新通道（用户要求一一对应）。
            PeaceOrWar.Net.HealthSync.Tick();
            PeaceOrWar.Net.MoodSync.Tick();
            PeaceOrWar.Net.SocialSync.Tick();
            PeaceOrWar.Net.JobSync.Tick();
            PeaceOrWar.Net.MapExtraSyncService.Tick();
            // 区域 / 清单 / 禁用 / 计划 的攒批发送（120 ms 一批）。DesignationSync 里有兜底调用，
            // 但那条只在标记链跑到时才走，这里才是每帧的正式入口。
            PeaceOrWar.Net.MapStateSync.Tick();
            // 只给画面用的 tick：推进镜像图上的 Mote 与绘图计时，不碰任何世界状态。
            PeaceOrWar.Net.MirrorVisualTick.Tick();
            _ticks++;
            if (!_logged)
            {
                _logged = true;
                RimLog.Message(Bootstrap.Prefix + " play poll active");
            }
            else if (_ticks % 1800 == 0)
            {
                RimLog.Message(Bootstrap.Prefix + " play poll alive ticks=" + _ticks);
            }
        }
    }

    /// <summary>
    /// 2a driver is called from the two poll patches above instead of its own [HarmonyPatch]
    /// class: a second patch class on Verse.Root_Play.Update did not run (15:54 run, no
    /// "map xfer" line after play started), and the poll patches demonstrably do.
    /// </summary>
}
