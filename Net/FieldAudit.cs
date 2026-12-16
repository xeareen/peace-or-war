using System;
using System.Collections.Generic;
using System.Reflection;
using RimWorld;
using Verse;

namespace PeaceOrWar
{
    /// <summary>
    /// 只读普查：把「哪些状态字段写得进去、写完要不要手动刷新」变成启动时的一张表。
    /// 全量对齐方案 §1 P4 的落地件，供一致性探针（板块 6）用 <see cref="IsWritable"/> 查。
    ///
    /// 结论是**反射现场核出来的**，不是硬编码的：每行先按名字去类型上找成员，
    /// 找到才看有没有 public setter / 是不是 public 字段 / 有没有公开的 mutator 方法。
    /// 所以哪天游戏版本把 setter 删了、把字段改名了，这里会自己变成 writable=false 并打一条 Warning，
    /// 不会像硬编码表那样悄悄过期。
    ///
    /// note 里的原版行为是从 Assembly-CSharp.dll 反编译读出来的
    /// （ilspycmd -t 全名 C:\steam\steamapps\common\RimWorld\Assembly-CSharp.dll），
    /// 引用的 Xxx.cs:行 是那次反编译产物的行号，用来对回原文，不是 PeaceOrWar 的行号。
    ///
    /// 全程不写任何游戏状态、不碰 Def（避免在 DefOf 初始化前被调到），幂等，可重复调用。
    /// </summary>
    internal static class FieldAudit
    {
        private const string Prefix = "[PeaceOrWar]";
        private const string Tag = Prefix + " field| ";
        private const string RoomTag = Prefix + " room| ";

        /// <summary>via 的三个取值，和方案文档的口径一致：setter = 属性 setter 或公开 mutator 方法；direct = 字段直接赋值；none = 写不进去。</summary>
        private const string ViaSetter = "setter";
        private const string ViaDirect = "direct";
        private const string ViaNone = "none";

        private enum SpecKind
        {
            /// <summary>属性或字段，按名字自动判可写性。</summary>
            Member,
            /// <summary>方法（mutator）。</summary>
            Method,
            /// <summary>确认这个成员**不存在**（用来钉住「原版就没有这个字段」）。</summary>
            Absent
        }

        private sealed class Spec
        {
            internal Type Type;
            internal string Member;
            /// <summary>同名重载（GasGrid.SetDirect）才需要：区分的 key 后缀。留空则用 Member。</summary>
            internal string Label;
            internal SpecKind Kind;
            internal Type[] ParamTypes;
            /// <summary>不看反射结果强制结论（只给「反射显示可写但写了会被覆盖」的坑用）。</summary>
            internal bool? WritableOverride;
            internal string ViaOverride;
            internal string Note;
        }

        internal sealed class Row
        {
            internal string Key;
            internal string TypeName;
            internal string Member;
            internal bool Writable;
            internal string Via;
            internal string Note;
            internal bool Found;
        }

        private static List<Row> _rows;
        private static readonly Dictionary<string, Row> Exact = new Dictionary<string, Row>(StringComparer.Ordinal);
        private static readonly Dictionary<string, Row> Short = new Dictionary<string, Row>(StringComparer.Ordinal);
        private static readonly HashSet<string> Ambiguous = new HashSet<string>(StringComparer.Ordinal);
        private static int _missing;
        private static bool _emitted;

        // ---- 对外 ------------------------------------------------------------------------

        /// <summary>
        /// 跑一次普查：建表 + 每字段一行日志 + 房间温度对齐结论。幂等：第一次之后的调用什么都不做。
        /// 由主会话在启动（Bootstrap）里接一次。不写游戏状态。
        /// </summary>
        internal static void Run()
        {
            try
            {
                Ensure();
                if (_emitted)
                {
                    return;
                }
                _emitted = true;

                int writable = 0;
                for (int i = 0; i < _rows.Count; i++)
                {
                    if (_rows[i].Writable)
                    {
                        writable++;
                    }
                }
                RimLog.Message(Tag + "audit start rows=" + _rows.Count +
                               " writable=" + writable +
                               " notWritable=" + (_rows.Count - writable) +
                               " missing=" + _missing +
                               " ambiguousShort=" + Ambiguous.Count);

                for (int i = 0; i < _rows.Count; i++)
                {
                    Emit(_rows[i]);
                }

                RoomAlignment();

                RimLog.Message(Tag + "audit done rows=" + _rows.Count + " lookup=FieldAudit.IsWritable(string)");

                if (_missing > 0)
                {
                    // 版本漂移报警：反编译时存在、运行时找不到 —— 这张表要重做，别继续照 note 写代码。
                    RimLog.Warning(Tag + "audit " + _missing + " member(s) named by this audit no longer exist in the loaded game assembly" +
                                   " — the game version moved, re-verify the notes before trusting them");
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " field audit failed: " + e);
            }
        }

        /// <summary>
        /// 板块 6 的查询口。key 可以是全名 Verse.Room.Temperature，也可以是 Room.Temperature 或
        /// Temperature（唯一时才认）。**没普查过的 key 一律返回 false** —— 探针不该把未知字段当可写。
        /// </summary>
        internal static bool IsWritable(string key)
        {
            Row row;
            return TryGet(key, out row) && row.Writable;
        }

        /// <summary>同 <see cref="IsWritable"/>，但能拿到 note / via。</summary>
        internal static bool TryGet(string key, out Row row)
        {
            row = null;
            if (string.IsNullOrEmpty(key))
            {
                return false;
            }
            Ensure();
            string k = key.Trim();
            if (Exact.TryGetValue(k, out row))
            {
                return true;
            }
            return Short.TryGetValue(k, out row);
        }

        internal static int Rows
        {
            get
            {
                Ensure();
                return _rows.Count;
            }
        }

        // ---- 建表 ------------------------------------------------------------------------

        private static void Ensure()
        {
            if (_rows != null)
            {
                return;
            }
            List<Spec> specs = Specs();
            List<Row> rows = new List<Row>(specs.Count);
            for (int i = 0; i < specs.Count; i++)
            {
                Row r = Resolve(specs[i]);
                rows.Add(r);
                Exact[r.Key] = r;
                RegisterShort(r);
            }
            _rows = rows;
        }

        private static void RegisterShort(Row r)
        {
            string typeShort = r.TypeName.Substring(r.TypeName.LastIndexOf('.') + 1);
            string[] forms = { typeShort + "." + r.Member, r.Member };
            for (int i = 0; i < forms.Length; i++)
            {
                string f = forms[i];
                Row existing;
                if (Short.TryGetValue(f, out existing))
                {
                    if (existing != r)
                    {
                        // 撞名（如 Thing.HitPoints 与 Building.HitPoints）→ 两种短名都不认，逼调用方写全名。
                        Short.Remove(f);
                        Ambiguous.Add(f);
                    }
                    continue;
                }
                if (Ambiguous.Contains(f))
                {
                    continue;
                }
                Short[f] = r;
            }
        }

        private static Row Resolve(Spec s)
        {
            string full = s.Type.FullName;
            Row r = new Row
            {
                TypeName = full,
                Member = s.Member,
                Key = full + "." + (string.IsNullOrEmpty(s.Label) ? s.Member : s.Label),
                Note = s.Note,
                Writable = false,
                Via = ViaNone,
                Found = false
            };

            if (s.Kind == SpecKind.Absent)
            {
                bool present = Property(s.Type, s.Member) != null || Field(s.Type, s.Member) != null;
                r.Found = !present;
                r.Writable = false;
                r.Via = ViaNone;
                r.Note = (present ? "反射复核=PRESENT(与反编译不符，表已过期)；" : "反射复核=absent；") + s.Note;
                if (present)
                {
                    _missing++;
                }
                return r;
            }

            if (s.Kind == SpecKind.Method)
            {
                MethodInfo m = Method(s.Type, s.Member, s.ParamTypes);
                if (m == null)
                {
                    _missing++;
                    r.Note = "反射复核=方法不存在（版本漂移）；" + s.Note;
                    return r;
                }
                r.Found = true;
                r.Writable = true;
                r.Via = ViaSetter;
                r.Note = (m.IsPublic ? string.Empty : "方法非 public，只能反射调用；") +
                         "方法=" + s.Member + "/" + m.GetParameters().Length + "参数；" + s.Note;
                ApplyOverride(r, s);
                return r;
            }

            PropertyInfo p = Property(s.Type, s.Member);
            if (p != null)
            {
                r.Found = true;
                MethodInfo setter = p.GetSetMethod(true);
                if (setter == null)
                {
                    r.Writable = false;
                    r.Via = ViaNone;
                    r.Note = "只读属性（无 setter）；" + s.Note;
                }
                else
                {
                    r.Writable = true;
                    r.Via = ViaSetter;
                    r.Note = (setter.IsPublic ? string.Empty : "setter 非 public，只能反射；") + "属性 setter；" + s.Note;
                }
                ApplyOverride(r, s);
                return r;
            }

            FieldInfo f = Field(s.Type, s.Member);
            if (f != null)
            {
                r.Found = true;
                r.Writable = true;
                r.Via = ViaDirect;
                r.Note = (f.IsPublic ? "public 字段，直接赋值；" : "非 public 字段，只能反射赋值；") + s.Note;
                ApplyOverride(r, s);
                return r;
            }

            _missing++;
            r.Note = "反射复核=成员不存在（版本漂移）；" + s.Note;
            return r;
        }

        private static void ApplyOverride(Row r, Spec s)
        {
            if (s.WritableOverride.HasValue)
            {
                r.Writable = s.WritableOverride.Value;
            }
            if (!string.IsNullOrEmpty(s.ViaOverride))
            {
                r.Via = s.ViaOverride;
            }
        }

        private static PropertyInfo Property(Type t, string name)
        {
            return t.GetProperty(name, BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        }

        private static FieldInfo Field(Type t, string name)
        {
            return t.GetField(name, BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        }

        private static MethodInfo Method(Type t, string name, Type[] paramTypes)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            if (paramTypes != null)
            {
                return t.GetMethod(name, flags, null, paramTypes, null);
            }
            MethodInfo[] all = t.GetMethods(flags);
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i].Name == name)
                {
                    return all[i];
                }
            }
            return null;
        }

        private static void Emit(Row r)
        {
            RimLog.Message(Tag + r.Key +
                           " | writable=" + (r.Writable ? "true" : "false") +
                           " | via=" + r.Via +
                           " | note=" + r.Note);
        }

        // ---- 房间温度：镜像端怎么认房间 ---------------------------------------------------

        private static void RoomAlignment()
        {
            RoomCandidate("A", "id", "reject",
                "Room.ID 是 public int 字段（反编译 Verse.Room.cs:11），由 static nextRoomID 在 Room.MakeNew 里发号" +
                "（Room.cs:594-599：room.ID=nextRoomID 之后 nextRoomID++），并写进 map.regionAndRoomUpdater.roomLookup[ID]。" +
                "静态计数器是进程级的、两端各自从 0 涨，同一间屋在图主是 #1234、在镜像是 #4321，没有任何对应关系；" +
                "而且墙一建/一拆，RegionAndRoomUpdater.CreateOrAttachToExistingRooms 就 Room.MakeNew 出新的号" +
                "（旧号随旧房间消失，roomLookup 里那一项不再指同一间屋）。要用它就得维护 hostId→localRoom 映射表，" +
                "这张表每次几何变更都要重建（两端重建相位还不一致），成本比直接算格子集合更高，错配还会静默写错房间。");

            RoomCandidate("B", "cellset", "PICK",
                "key=(minCellIndex, cellCount)：minCellIndex = 行主序最小格（先 z 后 x）的 cellIndices 下标，" +
                "一定落在房间内，且一定唯一（房间是连通格子集合，两个不同房间不可能共享同一个最小格）。" +
                "于是镜像端不需要任何映射表：RegionAndRoomQuery.RoomAt(minCell, map, RegionType.Set_All) 是 O(1) 直接命中" +
                "（它只走 regionGrid.GetValidRegionAt → District.Room）。cellCount 只当完整性校验：" +
                "对不上说明两端几何已经不同，打日志跳过，而不是把温度写进错房间。" +
                "代价：算 key 要遍历该房间所有格子（室外那一间=整图），所以只能在几何脏时算一次并按 Room.ID 缓存；" +
                "Room.ID 永不复用，所以 room.ID→key 缓存不会串号，只需在 roomLookup 里查不到时淘汰。");

            RoomCandidate("C", "centroid", "reject",
                "质心=Σpos/CellCount 再四舍五入：L 形/环形房间的质心可能落在墙里或屋外，RoomAt 拿到 null 或隔壁房间；" +
                "两间对称/嵌套的房间可能算出同一个整数质心；更糟的是形状一变（同一间屋加一堵内墙）质心就漂，" +
                "而房间还是那间屋 —— 同一个房间每次重建都可能算出不同 key，比 cellset 更不稳定。");

            RimLog.Message(RoomTag + "align pick=cellset" +
                           " write=RegionAndRoomQuery.RoomAt(minCell,map,RegionType.Set_All).Temperature=value" +
                           " guard=room!=null && room.CellCount==cellCount" +
                           " refresh=none（温度不参与任何 section mesh，不需要 MapMeshDirty）" +
                           " overwrite=none（镜像端 MapPreTick 被跳过，MapTemperatureTick→EqualizeTemperature 不跑，" +
                           "写进去的温度不会被原版覆写；反过来不写它就永远停在房间创建时的初值）");

            RimLog.Message(RoomTag + "align room-rebuild=原版自带的兜底：RegionAndRoomUpdater." +
                           "NotifyAffectedDistrictsAndRoomsAndUpdateTemperatureVacuum 会给**新建**房间用 " +
                           "map.TemperatureVacuumCache.TryGetAverageCachedRoomTempVacuum 播种温度（room.Temperature=cache 值）。" +
                           "这是房间重建后温度不跳变的机制；镜像端用的是镜像自己的旧房间温度，" +
                           "所以只要我们的写入值准，重建后也准");

            RimLog.Message(RoomTag + "align mirror-grids=镜像端的 Map.MapUpdate **没有**被拦" +
                           "（MapMirror.cs:834 把 Prefix_MapUpdate 挂到了 MapPostTick 上），" +
                           "所以 regionGrid.UpdateClean / regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms / " +
                           "glowGrid.GlowGridUpdate_First 照常在镜像上跑（反编译 Verse.Map.cs:1155-1159）—— " +
                           "镜像端的 Room 对象是活的、可写的；被跳过的是 MapPreTick / MapPostTick / TickList.Tick 三条时间线");
        }

        private static void RoomCandidate(string id, string name, string verdict, string why)
        {
            RimLog.Message(RoomTag + "align candidate=" + id + " key=" + name + " verdict=" + verdict + " why=" + why);
        }

        // ---- 普查清单（每一条都按反编译核过） --------------------------------------------

        private static List<Spec> Specs()
        {
            List<Spec> s = new List<Spec>(64);

            // ===== Verse.MapTemperature =====================================================
            // 全类只有两个计算属性，没有可写的温度字段。两端的值由「世界数据 + tile + tick」决定，
            // 只要时钟对齐（P1）就天然相同 —— 这一类不需要同步，不是「写不进去」的缺陷。
            s.Add(new Spec
            {
                Type = typeof(MapTemperature),
                Member = "OutdoorTemp",
                Kind = SpecKind.Member,
                Note = "计算属性（反编译 Verse.MapTemperature.cs:25-39）：Biome.constantOutdoorTemperature → IsPocketMap 的 " +
                       "pocketMapProperties.temperature → Find.World.tileTemperatures.GetOutdoorTemp(map.Tile)，" +
                       "三级 fallback 全是只读推导。两端 tile 相同、tick 相同就必然相等 ⇒ 不需要同步，不是缺陷"
            });
            s.Add(new Spec
            {
                Type = typeof(MapTemperature),
                Member = "SeasonalTemp",
                Kind = SpecKind.Member,
                Note = "同上（MapTemperature.cs:41-55），末端是 GetSeasonalTemp(map.Tile)。同样是只读推导，不需要同步"
            });
            s.Add(new Spec
            {
                Type = typeof(MapTemperature),
                Member = "MapTemperatureTick",
                Kind = SpecKind.Method,
                ParamTypes = new Type[0],
                Note = "驱动而不是字段：每 120 tick（phase 7）对 regionGrid.AllRooms 逐个 TempTracker.EqualizeTemperature()" +
                       "（MapTemperature.cs:59-70），并在 TicksGame%60==0 时 Drawer.SetDirty。只被 Map.MapPreTick 调用（Map.cs:949），" +
                       "而镜像端 MapPreTick 被跳过 ⇒ 镜像上房间温度既不会自己均温、也不会被覆写"
            });
            s.Add(new Spec
            {
                Type = typeof(Map),
                Member = "mapTemperature",
                Kind = SpecKind.Member,
                Note = "public 字段（Map.cs:83），可整体换实例。但换掉解决不了任何对齐问题：两个计算属性都从 " +
                       "Find.World / Map.Biome / Map.Tile 推导，跟这个实例无关；MapTemperature 的方法也都不是 virtual，换子类也拦不住"
            });

            // ===== Verse.Room ==============================================================
            s.Add(new Spec
            {
                Type = typeof(Room),
                Member = "Temperature",
                Kind = SpecKind.Member,
                Note = "**格子温度真正的落点**。setter 直接转 tempTracker.Temperature（Verse.Room.cs:87-96），" +
                       "最终落在 RoomTempTracker.temperatureInt 并 clamp 到 [-273.15, 1000]。写后**不需要**任何刷新：" +
                       "温度不参与 section mesh，只影响 GenTemperature.GetTemperatureForCell / hediff / 植物生长率 / 雪融；" +
                       "镜像端也不会被 EqualizeTemperature 覆写（见 MapTemperatureTick 那行）"
            });
            s.Add(new Spec
            {
                Type = typeof(Room),
                Member = "ID",
                Kind = SpecKind.Member,
                Note = "public int 字段（Room.cs:11，默认 -1），Room.MakeNew 里发号并登记 roomLookup[ID]=room（Room.cs:594-599）。" +
                       "能写，但**不能当同步落点**：两端 static nextRoomID 各自递增、无对应关系，几何一变就发新号。只适合当本地 key"
            });
            s.Add(new Spec
            {
                Type = typeof(Room),
                Member = "Vacuum",
                Kind = SpecKind.Member,
                Note = "有 setter（Room.cs:186-205）：clamp 到 [-0.1, 1] 后遍历 uniqueContainedThings，对每个 ThingWithComps 广播 " +
                       "Vacuum 信号 —— **有副作用**，会触发 comp 的反应。只在 Biome.inVacuum 的地图上非 0，其余地图 getter 直接返回 0"
            });
            s.Add(new Spec
            {
                Type = typeof(Room),
                Member = "tempTracker",
                Kind = SpecKind.Member,
                WritableOverride = false,
                ViaOverride = ViaNone,
                Note = "private 字段（Room.cs:15）：反射能改，但改它等于换掉整个温控对象、丢掉 equalizeCells 与屋顶覆盖率缓存。" +
                       "反射显示可写但**不该写**，所以按不可写记；用 Room.Temperature"
            });
            s.Add(new Spec
            {
                Type = typeof(Room),
                Member = "Role",
                Kind = SpecKind.Member,
                Note = "只读属性（无 setter）：由 statsAndRoleDirty 触发的 UpdateRoomStatsAndRole 重算。外部没有指定入口；" +
                       "两端几何+家具相同则结果相同，不需要同步"
            });

            // ===== Verse.RoomTempTracker ====================================================
            s.Add(new Spec
            {
                Type = typeof(RoomTempTracker),
                Member = "Temperature",
                Kind = SpecKind.Member,
                Note = "setter 只有一句 temperatureInt = Mathf.Clamp(value, -273.15f, 1000f)（反编译 RoomTempTracker.cs:48-57）。" +
                       "不带任何刷新、不带任何事件；这是 Room.Temperature 的真身，手上没有 Room 时可以直接写它"
            });
            s.Add(new Spec
            {
                Type = typeof(RoomTempTracker),
                Member = "temperatureInt",
                Kind = SpecKind.Member,
                WritableOverride = false,
                ViaOverride = ViaNone,
                Note = "private float（RoomTempTracker.cs:12），反射可写但**绕过 clamp**（-300 度也能塞进去）。按不可写记，用 Temperature"
            });

            // ===== Verse.GlowGrid ===========================================================
            s.Add(new Spec
            {
                Type = typeof(GlowGrid),
                Member = "accumulatedGlow",
                Kind = SpecKind.Member,
                WritableOverride = false,
                ViaOverride = ViaNone,
                Note = "**写了等于没写**：private NativeArray<Color32>（GlowGrid.cs:173），每帧被 Map.MapUpdate 里的 " +
                       "glowGrid.GlowGridUpdate_First()（Map.cs:1159）从 lights 全量重算覆盖。光不是能贴上去的状态"
            });
            s.Add(new Spec
            {
                Type = typeof(GlowGrid),
                Member = "lights",
                Kind = SpecKind.Member,
                WritableOverride = false,
                ViaOverride = ViaNone,
                Note = "private NativeList<GlowLight>（GlowGrid.cs:171），只能经 RegisterGlower / DeRegisterGlower / RegisterTerrain / " +
                       "RegisterCustomGlower 增删；直改会让 litGlowers / litCustom 两个 HashSet 与它失配"
            });
            s.Add(new Spec
            {
                Type = typeof(GlowGrid),
                Member = "RegisterCustomGlower",
                Kind = SpecKind.Method,
                ParamTypes = new Type[] { typeof(IntVec3), typeof(float), typeof(ColorInt), typeof(float), typeof(bool) },
                Note = "唯一「任意位置贴一团光」的公开入口（GlowGrid.cs:370-384）：半径 clamp 0..40，返回负数句柄，" +
                       "自带 DirtyCell 铺满 AffectedRect，用 DeregisterCustomGlower(handle) 撤销。" +
                       "**但镜像端不需要它**：光是 Thing(CompGlower)/terrain 派生的，Thing 同步了光就对"
            });
            s.Add(new Spec
            {
                Type = typeof(GlowGrid),
                Member = "DirtyCell",
                Kind = SpecKind.Method,
                ParamTypes = new Type[] { typeof(IntVec3) },
                Note = "刷新入口（GlowGrid.cs:462）：把格子标脏，下一次 GlowGridUpdate_First 重算这格。" +
                       "任何绕过 Register* / SetRoof 的写法都要自己补这个调用"
            });

            // ===== Verse.RoofGrid ===========================================================
            s.Add(new Spec
            {
                Type = typeof(RoofGrid),
                Member = "roofGrid",
                Kind = SpecKind.Member,
                WritableOverride = false,
                ViaOverride = ViaNone,
                Note = "private RoofDef[]（RoofGrid.cs:10）。反射可写，但直写**该做的刷新一件都不做**" +
                       "（不脏网格、不通知 District、不重算 GlowGrid），当场看不出区别、之后各种错。按不可写记：只用 SetRoof"
            });
            s.Add(new Spec
            {
                Type = typeof(RoofGrid),
                Member = "SetRoof",
                Kind = SpecKind.Method,
                ParamTypes = new Type[] { typeof(IntVec3), typeof(RoofDef) },
                Note = "**屋顶唯一正确落点**（RoofGrid.cs:90-104）。一句里做完六件事：写 roofGrid、" +
                       "regionGrid.GetValidRegionAt_NoRebuild(c)?.District.Notify_RoofChanged()（→ TempTracker.RegenerateEqualizationData " +
                       "重算屋顶覆盖率）、drawer.SetDirty()、MapMeshDirty(MapMeshFlagDefOf.Roofs)、glowGrid.DirtyCell(c)、" +
                       "map.events.Notify_RoofChanged(c)。值没变时整句 no-op，自带幂等"
            });
            s.Add(new Spec
            {
                Type = typeof(RoofGrid),
                Member = "RemoveRoofUnsafe",
                Kind = SpecKind.Method,
                ParamTypes = new Type[] { typeof(int) },
                Note = "公开但**是坑**（RoofGrid.cs:106-109）：只写数组元素，不脏网格、不通知 District、不重算光。" +
                       "原版只给加载/生成路径用；同步时误用它 = 屋顶消失了但画面和房间温度还按有顶算"
            });

            // ===== Verse.GasGrid ============================================================
            s.Add(new Spec
            {
                Type = typeof(GasGrid),
                Member = "SetDirect",
                Label = "SetDirect(IntVec3,byte,byte,byte,byte)",
                Kind = SpecKind.Method,
                ParamTypes = new Type[] { typeof(IntVec3), typeof(byte), typeof(byte), typeof(byte), typeof(byte) },
                Note = "**推荐落点**（GasGrid.cs:246-259）：直接写 gasDensity[index]=(rotStink<<16)|(toxic<<8)|smoke|(deadlife<<24)，" +
                       "不扩散、不溢出、不吃随机。非 Biotech / Anomaly 时会把 toxic / deadlife 清零。" +
                       "注意这个 4 参数重载**不置 anyGasEverAdded** ⇒ CalculateGasEffects 仍是 false（见下一条）"
            });
            s.Add(new Spec
            {
                Type = typeof(GasGrid),
                Member = "SetDirect",
                Label = "SetDirect(IntVec3,uint)",
                Kind = SpecKind.Method,
                ParamTypes = new Type[] { typeof(IntVec3), typeof(uint) },
                Note = "同一个方法的打包重载（GasGrid.cs:263-280）：语义同上，但会置 anyGasEverAdded=true。" +
                       "要让游戏认为「这图有过气体」就用这个，否则用 byte 重载。两种都**不需要 MapMeshDirty**：" +
                       "SectionLayer_Gas.Visible 是 DebugViewSettings.drawGas，正常游玩根本不画气"
            });
            s.Add(new Spec
            {
                Type = typeof(GasGrid),
                Member = "AddGas",
                Kind = SpecKind.Method,
                ParamTypes = new Type[] { typeof(IntVec3), typeof(GasType), typeof(int), typeof(bool) },
                Note = "**同步绝对不能用**：超过 255 会走 Overflow → map.floodFiller.FloodFill 往外溢，改一格等于改一片，" +
                       "还依赖本地 floodFiller 与邻接可通行性 —— 两端必然算出不同结果"
            });
            s.Add(new Spec
            {
                Type = typeof(GasGrid),
                Member = "CalculateGasEffects",
                Kind = SpecKind.Member,
                Note = "只读属性，等于 anyGasEverAdded。全库用它决定要不要算气体对 pawn 的 effect。" +
                       "它没有 setter；能间接改变它的只有 SetDirect(uint) 重载与 AddGas"
            });

            // ===== Verse.PollutionGrid ======================================================
            s.Add(new Spec
            {
                Type = typeof(PollutionGrid),
                Member = "SetPolluted",
                Kind = SpecKind.Method,
                ParamTypes = new Type[] { typeof(IntVec3), typeof(bool), typeof(bool) },
                Note = "**污染唯一落点**（PollutionGrid.cs:83-100），内部已经把刷新做全了：grid.Set + dirty=true + " +
                       "MapMeshDirty(Terrain,regenAdjacentCells) + MapMeshDirty(Pollution) + Drawer.SetDirty + " +
                       "fertilityGrid.Drawer.SetDirty + waterBodyTracker.Notify_PollutionChanged；值相同则整句 no-op。" +
                       "两个门：ModLister.CheckBiotech（没 Biotech 直接不写），以及 silent —— 镜像端**必须传 silent=true**，" +
                       "否则会把格子塞进 pollutedCellsThisTick，被 PollutionTick 当一次「新污染」再上报（信件/效果重复）"
            });

            // ===== RimWorld.Fire ============================================================
            s.Add(new Spec
            {
                Type = typeof(Fire),
                Member = "fireSize",
                Kind = SpecKind.Member,
                Note = "public float 字段（Fire.cs:12，初值 0.1），直接赋值即可。**没人替你 clamp**：" +
                       "只有上界 clamp（fireSize>1.75 时压回 1.75）在 DoComplexCalcs 里，每 150 tick 一次（Fire.cs:313-316），" +
                       "下界 0.1 只是 MinFireSize 常量与初值。写后**不需要 MapMeshDirty**：火用固定贴图 Things/Special/Fire" +
                       "（Graphic_Flicker，见 Core/Defs/ThingDefs_Misc/Things_Special.xml:39-58），fireSize 只影响热、蔓延、粒子、" +
                       "以及 sustainer 的 sizeAggregator。而镜像端 TickList 被跳过 ⇒ 这些下游全不跑，" +
                       "写进去只体现在 InspectString 与 CurrentSize()"
            });
            s.Add(new Spec
            {
                Type = typeof(Fire),
                Member = "severity",
                Kind = SpecKind.Absent,
                Note = "任务清单写的是 fireSize / severity 两个字段，**severity 在 Fire 上根本不存在**（上面会打印反射复核=absent）。" +
                       "severity 是 Hediff 的量（Hediff.severity）；火只有 fireSize 一个尺寸。不要按 severity 发包"
            });

            // ===== RimWorld.Plant ===========================================================
            s.Add(new Spec
            {
                Type = typeof(Plant),
                Member = "Growth",
                Kind = SpecKind.Member,
                Note = "**有 setter，但 setter 只做两件事**（Plant.cs:83-93）：growthInt = Mathf.Clamp01(value); cachedLabelMouseover=null。" +
                       "**不脏网格**。而贴图是 Graphic 现场按 LifeStage / HarvestableNow / LeaflessNow / 污染选的（Plant.cs:470-492），" +
                       "Print 走 section mesh ⇒ 生长跨了「幼苗↔成熟」或「可收↔不可收」的阈值时，**必须自己补** " +
                       "Map.mapDrawer.MapMeshDirty(Position, MapMeshFlagDefOf.Things)。原版自己只在 TickLong 里" +
                       "十分位变化且 CurrentlyCultivated() 时才脏（Plant.cs:820-832），以及收割时脏一次（Plant.cs:661-662）"
            });
            s.Add(new Spec
            {
                Type = typeof(Plant),
                Member = "sown",
                Kind = SpecKind.Member,
                Note = "public bool（Plant.cs:30）。影响 Graphic 的选择（leaflessGraphic 的条件里带 !sown）与收获判定，" +
                       "写后同样要自己 MapMeshDirty(Things)"
            });
            s.Add(new Spec
            {
                Type = typeof(Plant),
                Member = "LeaflessNow",
                Kind = SpecKind.Member,
                Note = "只读属性：Find.TickManager.TicksGame - madeLeaflessTick < 60000（Plant.cs:514-522）。没有 setter，" +
                       "要改只能改 madeLeaflessTick 或等时间；它决定用不用 leafless 贴图"
            });

            // ===== Verse.Thing ==============================================================
            s.Add(new Spec
            {
                Type = typeof(Thing),
                Member = "stackCount",
                Kind = SpecKind.Member,
                Note = "public int 字段（Thing.cs:27），直接赋值。**不 clamp**（只有 SpawnSetup 里会截到 def.stackLimit，Thing.cs:825-829）、" +
                       "不触发合并/拆分（TryAbsorbStack / SplitOff 不会跑）。写后**不需要**刷新：" +
                       "数量标签是每帧 DrawGUIOverlay 现画的（Thing.cs:1354-1360），网格里没有数字"
            });
            s.Add(new Spec
            {
                Type = typeof(Thing),
                Member = "HitPoints",
                Kind = SpecKind.Member,
                Note = "virtual 属性，setter 只有 hitPointsInt = value（Thing.cs:93-102）：**不 clamp、≤0 不销毁、不脏网格**。" +
                       "镜像端写 0 只会得到一个「0 血还活着」的东西。贴图随 HP 变（def.drawDamagedOverlay）时得自己 DirtyMapMesh(map)。" +
                       "注意 Building 覆盖了它（见下）"
            });
            s.Add(new Spec
            {
                Type = typeof(Thing),
                Member = "DirtyMapMesh",
                Kind = SpecKind.Method,
                ParamTypes = new Type[] { typeof(Map) },
                Note = "**写完之后手动刷新的官方入口**（Thing.cs:1341-1351）：对 OccupiedRect 每格 MapMeshDirty(Things)，" +
                       "drawerType==RealtimeOnly 时自动 no-op。HP / 堆叠 / 贴图类字段写完后统一调它"
            });

            // ===== Verse.Building ===========================================================
            s.Add(new Spec
            {
                Type = typeof(Building),
                Member = "HitPoints",
                Kind = SpecKind.Member,
                Note = "override 且**只有 setter**（Building.cs:48-59）：先存旧值 → base.HitPoints=value → " +
                       "BuildingsDamageSectionLayerUtility.Notify_BuildingHitPointsChanged（只有 GetDamageOverlaysCount 的桶变了才 " +
                       "MapMeshDirty(BuildingsDamage)）→ Spawned 时 Map.events.Notify_BuildingHitPointsChanged。" +
                       "所以建筑的 HP 脏标是自带的；但同样不 clamp、≤0 不 Destroy"
            });

            // ===== RimWorld.Frame ===========================================================
            s.Add(new Spec
            {
                Type = typeof(Frame),
                Member = "workDone",
                Kind = SpecKind.Member,
                Note = "public float 字段（Frame.cs:15），直接赋值，**写后不需要任何刷新**：施工进度是 DrawAt 里每帧按 " +
                       "PercentComplete=workDone/WorkToBuild 现画小方块（Frame.cs:439-500，一堆 Graphics.DrawMesh），不进 mesh。" +
                       "镜像端 JobDriver 不跑 ⇒ 写进去就是「永久停在这个进度」；IsCompleted() 也不会自己触发，" +
                       "别的模块要落地/完工必须显式处理"
            });

            // ===== RimWorld.Building_Door ===================================================
            s.Add(new Spec
            {
                Type = typeof(Building_Door),
                Member = "Open",
                Kind = SpecKind.Member,
                Note = "**只读**：public bool Open => openInt（Building_Door.cs:53），没有 setter。" +
                       "这就是「Open 的 setter」的答案：没有"
            });
            s.Add(new Spec
            {
                Type = typeof(Building_Door),
                Member = "StartManualOpenBy",
                Kind = SpecKind.Method,
                ParamTypes = new Type[] { typeof(Pawn) },
                Note = "**开门唯一干净的公开入口**（Building_Door.cs:527-530 → protected DoorOpen(110)）：openInt=true + " +
                       "CheckClearReachabilityCacheBecauseOpenedOrClosed + 播放 soundDoorOpen{Powered|Manual} + " +
                       "Map.events.Notify_DoorOpened。opener 参数**完全没用到**，可以传 null。" +
                       "副作用：会在镜像端再放一次开门声（与声音通道重复）、清一次 reachability 缓存"
            });
            s.Add(new Spec
            {
                Type = typeof(Building_Door),
                Member = "openInt",
                Kind = SpecKind.Member,
                Note = "protected bool（Building_Door.cs:13）。反射可写，但直写只改通行判定：不播开门音、不清 reachability 缓存、" +
                       "不发 Notify_DoorOpened、不动 ticksUntilClose。只适合「图主已经把这些副作用走过一遍」时的静默还原"
            });
            s.Add(new Spec
            {
                Type = typeof(Building_Door),
                Member = "DoorTryClose",
                Kind = SpecKind.Method,
                ParamTypes = new Type[0],
                Note = "protected（Building_Door.cs:507-524）：holdOpenInt / BlockedOpenMomentary 时直接返回 false，否则 openInt=false + " +
                       "清缓存 + 播放关门音 + Notify_DoorClosed。**没有公开替代**：StartManualCloseBy 只把 ticksUntilClose 设成 " +
                       "CloseDelayAdjusted，真关门要等 Tick 倒数，而镜像端 TickList 被跳过 ⇒ 门永远关不上。" +
                       "所以「立刻关门」只能反射调这个"
            });
            s.Add(new Spec
            {
                Type = typeof(Building_Door),
                Member = "ticksSinceOpen",
                Kind = SpecKind.Member,
                Note = "protected int（Building_Door.cs:25）。门的**视觉开合量**是 OpenPct = Mathf.Clamp01(ticksSinceOpen / TicksToOpenNow)（Building_Door.cs:276），" +
                       "由 Tick 每 tick 自增（Building_Door.cs:356）。镜像端 TickList 被跳过 ⇒ 门停在 0%（或你写死的值）不动。" +
                       "要动画就得自己推进这个字段，或者手动 tick 这扇门"
            });
            s.Add(new Spec
            {
                Type = typeof(Building_Door),
                Member = "ticksUntilClose",
                Kind = SpecKind.Member,
                Note = "protected int（Building_Door.cs:19）。只影响「还有多久开始关」的倒数，Tick 里 ticksUntilClose<=0 才 DoorTryClose。" +
                       "镜像端没有 tick ⇒ 写它不会让门自己关，只能当剩余开度时间的状态量发过去，由接收端自己驱动"
            });

            return s;
        }
    }
}
