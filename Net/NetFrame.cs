using System;
using System.Collections.Generic;
using System.IO;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 帧类型。值写进线缆，**不许改数字**：客户端和服务端版本可能不同步，
    /// 改动等于让老客户端把快照当增量解。
    /// </summary>
    public static class NetFrameKind
    {
        /// <summary>冗余包：只带上一包的关键标量，专门给丢包兜底用。</summary>
        public const byte Redundant = 0;

        /// <summary>快照：全部状态。新连接、大改、增量链断了之后的唯一恢复手段。</summary>
        public const byte Snapshot = 1;

        /// <summary>增量：相对上一份快照的改动。</summary>
        public const byte Delta = 2;

        /// <summary>线缆上一共认得几个 kind；用来拒绝不认识的 kind。</summary>
        public const int Count = 3;

        public static bool IsKnown(byte kind)
        {
            return kind < Count;
        }

        public static string Name(byte kind)
        {
            if (kind == Redundant)
            {
                return "redundant";
            }
            if (kind == Snapshot)
            {
                return "snapshot";
            }
            if (kind == Delta)
            {
                return "delta";
            }
            return "kind?" + kind;
        }
    }

    /// <summary>
    /// 下行帧头：服务端 tick + 单调序号 + 帧类型。
    ///
    /// 为什么是这三件事：tick 让接收端知道"这是哪个时刻的世界"，按 tick 而不是到达时间做插值，
    /// 抖动才不会变成位移；seq 让接收端能发现丢包和乱序（tick 相同的一批包里还要分先后）；
    /// kind 让接收端在解包之前就知道该按快照还是增量处理，坏包不会以错误的语义喂进世界。
    /// </summary>
    public readonly struct NetFrameHeader
    {
        /// <summary>服务端权威 tick（游戏 tick 或服务端世界时钟，由发送方定义，接收方只做比较和插值）。</summary>
        public readonly long ServerTick;

        /// <summary>该通道内单调递增的序号，绕回安全，比较请用 <see cref="NetFrame.IsNewer"/>。</summary>
        public readonly int Seq;

        /// <summary>见 <see cref="NetFrameKind"/>。</summary>
        public readonly byte Kind;

        /// <summary>线缆占用：long(8) + int(4) + byte(1)。写死常量，别用 Marshal.SizeOf 猜。</summary>
        public const int Size = 13;

        public NetFrameHeader(long serverTick, int seq, byte kind)
        {
            ServerTick = serverTick;
            Seq = seq;
            Kind = kind;
        }

        public static NetFrameHeader Of(long serverTick, int seq, byte kind)
        {
            return new NetFrameHeader(serverTick, seq, kind);
        }

        /// <summary>发不出去的帧头不该上线：kind 不认识或 tick 为负，一律当 bug。</summary>
        public bool IsSane
        {
            get { return NetFrameKind.IsKnown(Kind) && ServerTick >= 0L; }
        }

        public override string ToString()
        {
            return "tick=" + ServerTick + " seq=" + Seq + " " + NetFrameKind.Name(Kind);
        }
    }

    /// <summary>
    /// 帧头编解码 + 序号运算。纯静态、不碰任何业务类型、不碰 Session。
    ///
    /// 线缆布局沿用 NetCodec 的约定：1 字节 msgId 前缀，后面是 body。帧头就是 body 的**前 13 字节**，
    /// 这样 WireRegistry 拿到的 body 直接 new BinaryReader 就能先读头、再读内容，不需要任何额外封装。
    /// </summary>
    public static class NetFrame
    {
        /// <summary>帧头字节数；报文长度校验的地方都用它，别各写一个 13。</summary>
        public const int HeaderBytes = NetFrameHeader.Size;

        public static void WriteHeader(BinaryWriter writer, long serverTick, int seq, byte kind)
        {
            if (writer == null)
            {
                throw new ArgumentNullException(nameof(writer));
            }
            if (!NetFrameKind.IsKnown(kind))
            {
                // 写出去也只有对端丢，不如在发送侧就炸出来：这类 bug 一旦静默会表现为"某模块完全没反应"。
                throw new ArgumentOutOfRangeException(nameof(kind), "unknown frame kind " + kind);
            }
            if (serverTick < 0L)
            {
                throw new ArgumentOutOfRangeException(nameof(serverTick), "server tick must not be negative: " + serverTick);
            }
            writer.Write(serverTick);
            writer.Write(seq);
            writer.Write(kind);
        }

        public static void WriteHeader(BinaryWriter writer, NetFrameHeader header)
        {
            WriteHeader(writer, header.ServerTick, header.Seq, header.Kind);
        }

        /// <summary>读帧头。长度不够或 kind 不认识都会抛，调用方在包边界 catch 后丢包。</summary>
        public static void ReadHeader(BinaryReader reader, out long serverTick, out int seq, out byte kind)
        {
            if (reader == null)
            {
                throw new ArgumentNullException(nameof(reader));
            }
            int left = Remaining(reader);
            if (left >= 0 && left < HeaderBytes)
            {
                throw new InvalidDataException("frame header needs " + HeaderBytes + " bytes, only " + left + " left");
            }
            serverTick = reader.ReadInt64();
            seq = reader.ReadInt32();
            kind = reader.ReadByte();
            if (!NetFrameKind.IsKnown(kind))
            {
                throw new InvalidDataException("unknown frame kind " + kind + " (known: 0.." + (NetFrameKind.Count - 1) + ")");
            }
            if (serverTick < 0L)
            {
                throw new InvalidDataException("negative server tick " + serverTick);
            }
        }

        /// <summary>读帧头，返回结构体。语义同 <see cref="ReadHeader(BinaryReader, out long, out int, out byte)"/>。</summary>
        public static NetFrameHeader ReadHeader(BinaryReader reader)
        {
            long tick;
            int seq;
            byte kind;
            ReadHeader(reader, out tick, out seq, out kind);
            return new NetFrameHeader(tick, seq, kind);
        }

        /// <summary>
        /// 不抛版本：给"先试探一下是不是新帧"的地方用。
        /// 注意失败时流位置是未定义的（可能已经吃掉几个字节），调用方要么丢这整个包，要么自己先记住 Position。
        /// </summary>
        public static bool TryReadHeader(BinaryReader reader, out NetFrameHeader header)
        {
            header = default(NetFrameHeader);
            if (reader == null)
            {
                return false;
            }
            int left = Remaining(reader);
            if (left >= 0 && left < HeaderBytes)
            {
                return false;
            }
            try
            {
                long tick;
                int seq;
                byte kind;
                ReadHeader(reader, out tick, out seq, out kind);
                header = new NetFrameHeader(tick, seq, kind);
                return true;
            }
            catch (Exception)
            {
                // EndOfStreamException / InvalidDataException 都算"这不是一个合法帧头"。
                return false;
            }
        }

        /// <summary>
        /// 从一条下行包的 body 取帧头：body 的**前 <see cref="HeaderBytes"/> 字节**就是 <see cref="NetFrameHeader"/>
        /// （与 <see cref="WriteHeader(BinaryWriter, long, int, byte)"/> 严格对称，别自己再抠偏移）。
        /// 线缆上的包是"1 字节 msgId + body"，这个方法吃的是已经去掉 msgId 的 body。
        ///
        /// 不抛：空/null、长度不够、kind 不认识、tick 为负 —— 一律 false，调用方按整包丢弃。
        /// </summary>
        public static bool TryReadFrame(byte[] body, out NetFrameHeader header)
        {
            header = default(NetFrameHeader);
            if (body == null || body.Length < HeaderBytes)
            {
                return false;
            }
            if (!BitConverter.IsLittleEndian)
            {
                // BinaryWriter 恒为小端；只有在大端平台上才退回流式读，保证两端字节序一致。
                using (MemoryStream stream = new MemoryStream(body, false))
                {
                    using (BinaryReader reader = new BinaryReader(stream))
                    {
                        return TryReadHeader(reader, out header);
                    }
                }
            }
            long serverTick = BitConverter.ToInt64(body, 0);
            int seq = BitConverter.ToInt32(body, 8);
            byte kind = body[12];
            if (!NetFrameKind.IsKnown(kind) || serverTick < 0L)
            {
                return false;
            }
            header = new NetFrameHeader(serverTick, seq, kind);
            return true;
        }

        /// <summary>
        /// 流里还剩多少字节；-1 表示这个流不支持 Seek（比如直接包在网线上的流），无法预判。
        /// 用 -1 而不是抛异常：调用方按"说不准"处理就够了，预判失败不该阻断正常收包。
        /// </summary>
        public static int Remaining(BinaryReader reader)
        {
            if (reader == null)
            {
                return 0;
            }
            Stream stream = reader.BaseStream;
            if (stream == null || !stream.CanSeek)
            {
                return -1;
            }
            long left = stream.Length - stream.Position;
            if (left <= 0L)
            {
                return 0;
            }
            return left > int.MaxValue ? int.MaxValue : (int)left;
        }

        /// <summary>
        /// 序号比较：candidate 比 reference 新吗？用二补码差值，跨 int.MaxValue 回绕时依然正确
        /// （int.MaxValue 的下一包是 int.MinValue，差值为 1）。
        /// 前提是两包相距小于半个环（2^31）；60Hz 的流要跑一年才能跨过去，不必防。
        /// </summary>
        public static bool IsNewer(int candidate, int reference)
        {
            return unchecked(candidate - reference) > 0;
        }

        /// <summary>下一个序号。显式 unchecked：别让 /checked 构建在 int.MaxValue 上抛 OverflowException。</summary>
        public static int Advance(int seq)
        {
            return unchecked(seq + 1);
        }
    }

    /// <summary>
    /// 单调序号发生器，绕回安全。各模块不要自己写 ++_seq：一旦有人用 /checked 编译，
    /// 或者两个通道共用一个计数器，排查起来是"某些包永远对不上号"这种最难查的问题。
    /// </summary>
    public sealed class SeqCounter
    {
        private int _seq;

        public SeqCounter()
            : this(-1)
        {
        }

        /// <param name="seed">第一包之前的值；默认 -1，于是首次 <see cref="Next"/> 得到 0。</param>
        public SeqCounter(int seed)
        {
            _seq = seed;
        }

        public int Current
        {
            get { return _seq; }
        }

        public int Next()
        {
            _seq = NetFrame.Advance(_seq);
            return _seq;
        }

        public void Reset(int seed)
        {
            _seq = seed;
        }
    }

    /// <summary>
    /// 冗余字段：本包顺带携带"上一包的关键标量"。
    ///
    /// 为什么值得每包多花 13 字节：位置/进度这类状态过期就没用，等重传不如直接沿用上一份，
    /// 接收端少一次可见的卡顿。hasValue=false 时只花 1 字节，所以"没有上一包"（首包）也不亏。
    /// </summary>
    public struct Redundant<T>
    {
        /// <summary>false 表示这个包没带冗余值，后面的字段不占线缆。</summary>
        public bool HasValue;

        /// <summary>冗余值对应的 tick，接收端据此判断"这份旧值比当前补丁老多少"。</summary>
        public long ServerTick;

        /// <summary>冗余值来自哪个 seq，配合 <see cref="FrameTracker"/> 可判断缺口大小。</summary>
        public int Seq;

        public T Value;

        public static Redundant<T> None
        {
            get
            {
                Redundant<T> r = default(Redundant<T>);
                r.HasValue = false;
                return r;
            }
        }

        public static Redundant<T> Of(long serverTick, int seq, T value)
        {
            Redundant<T> r = default(Redundant<T>);
            r.HasValue = true;
            r.ServerTick = serverTick;
            r.Seq = seq;
            r.Value = value;
            return r;
        }

        /// <summary>
        /// 写冗余段。委托用方法组/无捕获 lambda 传进来即可（编译器缓存，不会每包分配）；
        /// 这样本类不需要认识任何业务类型，int/float/结构体都能带。
        /// </summary>
        public static void Write(BinaryWriter writer, Redundant<T> redundant, Action<BinaryWriter, T> writeValue)
        {
            if (writer == null)
            {
                throw new ArgumentNullException(nameof(writer));
            }
            if (!redundant.HasValue)
            {
                writer.Write((byte)0);
                return;
            }
            if (writeValue == null)
            {
                throw new ArgumentNullException(nameof(writeValue), "redundant value writer missing while HasValue=true");
            }
            writer.Write((byte)1);
            writer.Write(redundant.ServerTick);
            writer.Write(redundant.Seq);
            writeValue(writer, redundant.Value);
        }

        /// <summary>读冗余段，与 <see cref="Write"/> 严格对称。</summary>
        public static Redundant<T> Read(BinaryReader reader, Func<BinaryReader, T> readValue)
        {
            if (reader == null)
            {
                throw new ArgumentNullException(nameof(reader));
            }
            byte flag = reader.ReadByte();
            if (flag == 0)
            {
                return None;
            }
            if (flag != 1)
            {
                throw new InvalidDataException("bad redundant flag " + flag);
            }
            if (readValue == null)
            {
                throw new ArgumentNullException(nameof(readValue), "redundant value reader missing while flag=1");
            }
            Redundant<T> r = default(Redundant<T>);
            r.HasValue = true;
            r.ServerTick = reader.ReadInt64();
            r.Seq = reader.ReadInt32();
            r.Value = readValue(reader);
            return r;
        }

        public override string ToString()
        {
            if (!HasValue)
            {
                return "redundant(none)";
            }
            return "redundant(tick=" + ServerTick + " seq=" + Seq + ")";
        }
    }

    /// <summary>
    /// 按通道统计到达的帧：判断重包/迟到/缺口。
    /// 光有冗余字段没用 —— 得先知道"这一包之前是不是丢了"，才决定要不要沿用冗余值。
    /// </summary>
    public sealed class FrameTracker
    {
        private bool _seenAny;

        /// <summary>上一次被接受的 seq。</summary>
        public int LastSeq { get; private set; }

        /// <summary>累计接受包数。</summary>
        public int Accepted { get; private set; }

        /// <summary>累计缺口（推算的丢包数，不是实测：对端也可能压根没发）。</summary>
        public long Dropped { get; private set; }

        /// <summary>本次接受是否跨过了缺口——需要沿用冗余值。</summary>
        public bool LastHadGap { get; private set; }

        public void Reset()
        {
            _seenAny = false;
            LastSeq = 0;
            Accepted = 0;
            Dropped = 0L;
            LastHadGap = false;
        }

        /// <summary>
        /// 收下一包。返回 false 表示重复包或迟到包，调用方应直接丢弃，别拿去改世界状态。
        /// </summary>
        public bool Accept(int seq)
        {
            if (!_seenAny)
            {
                _seenAny = true;
                LastSeq = seq;
                Accepted = 1;
                LastHadGap = false;
                return true;
            }
            if (!NetFrame.IsNewer(seq, LastSeq))
            {
                // 乱序到达的旧包：绝不能让"旧位置"覆盖"新位置"。
                LastHadGap = false;
                return false;
            }
            int gap = unchecked(seq - LastSeq - 1);
            LastHadGap = gap > 0;
            if (gap > 0)
            {
                Dropped += gap;
            }
            LastSeq = seq;
            Accepted++;
            return true;
        }
    }

    /// <summary>
    /// 一条下行/上行通道的**发送侧**序号源。**一个通道一个实例，绝不共用。**
    ///
    /// 为什么要有这个壳：seq 的正确性全靠"同一通道内单调"，一旦两个模块共用一个
    /// <see cref="SeqCounter"/>，两条流的 seq 交叉递增，接收端就会把其中一半判成旧包 ——
    /// 表现是"某个模块的更新永远生效不了"，而且日志里每个包看起来都正常，极难定位。
    /// 强制每通道一个实例，这个错误在类型上就写不出来。
    /// </summary>
    public sealed class FrameSendChannel
    {
        private readonly SeqCounter _seq = new SeqCounter();

        public FrameSendChannel(string channel)
        {
            Channel = channel ?? "";
        }

        /// <summary>通道名，只进日志和断言。</summary>
        public string Channel { get; private set; }

        /// <summary>最近一次发出去的 seq；-1 表示还没发过。</summary>
        public int LastSeq
        {
            get { return _seq.Current; }
        }

        /// <summary>取这一包的帧头（seq 已自增）。之后用 <see cref="NetFrame.WriteHeader(BinaryWriter, NetFrameHeader)"/> 写进流。</summary>
        public NetFrameHeader Next(long serverTick, byte kind)
        {
            return new NetFrameHeader(serverTick, _seq.Next(), kind);
        }

        /// <summary>直接写帧头，等价于 Next + WriteHeader。</summary>
        public void WriteHeader(BinaryWriter writer, long serverTick, byte kind)
        {
            NetFrame.WriteHeader(writer, Next(serverTick, kind));
        }

        /// <summary>新会话/重连时复位：下一包重新从 0 开始。</summary>
        public void Reset()
        {
            _seq.Reset(-1);
        }

        public override string ToString()
        {
            return "frame out " + Channel + " seq=" + _seq.Current;
        }
    }

    /// <summary>
    /// 一条下行通道的**接收侧**：读帧头 + 判断"这包比已见的更新" + 记缺口。
    /// **一个通道一个实例，绝不共用**（理由同 <see cref="FrameSendChannel"/>：共用就等于两条流的 seq 互相盖）。
    ///
    /// 新旧判定直接复用 <see cref="NetFrame.IsNewer"/>（经 <see cref="FrameTracker.Accept"/>），跨 int 回绕安全；
    /// 不要自己写 <c>seq &gt; lastSeq</c>。
    ///
    /// 用法：
    /// <code>
    /// if (channel.TryAccept(body, out NetFrameHeader header))
    /// {
    ///     // header.ServerTick / header.Seq 都是新的，可以拿去改世界状态
    /// }
    /// else
    /// {
    ///     // 重包 / 迟到包 / 坏包：整包丢弃。header 已复位成 default，不要读它。
    /// }
    /// </code>
    /// </summary>
    public sealed class FrameRecvChannel
    {
        private readonly FrameTracker _tracker = new FrameTracker();

        public FrameRecvChannel(string channel)
        {
            Channel = channel ?? "";
        }

        /// <summary>通道名，只进日志和断言。</summary>
        public string Channel { get; private set; }

        /// <summary>最后一个被接受的帧头；没接受过任何包时是 default。</summary>
        public NetFrameHeader Last { get; private set; }

        /// <summary>是否已经收到过至少一包（决定"要不要按快照重建"）。</summary>
        public bool HasAny
        {
            get { return _tracker.Accepted > 0; }
        }

        /// <summary>最后一个被接受的服务端 tick。</summary>
        public long ServerTick
        {
            get { return Last.ServerTick; }
        }

        /// <summary>最后一个被接受的 seq。</summary>
        public int Seq
        {
            get { return Last.Seq; }
        }

        /// <summary>累计接受的包数。</summary>
        public int Accepted
        {
            get { return _tracker.Accepted; }
        }

        /// <summary>累计缺口（推算的丢包数，不是实测）。</summary>
        public long Dropped
        {
            get { return _tracker.Dropped; }
        }

        /// <summary>从 body 取帧头并判新旧。true = 这是新包，header 有效。</summary>
        public bool TryAccept(byte[] body, out NetFrameHeader header)
        {
            if (!NetFrame.TryReadFrame(body, out header))
            {
                header = default(NetFrameHeader);
                return false;
            }
            if (!_tracker.Accept(header.Seq))
            {
                // 重复包/迟到包：header 虽然读出来了，但语义上是"旧的"，不能交给调用方。
                header = default(NetFrameHeader);
                return false;
            }
            Last = header;
            return true;
        }

        /// <summary>从流当前位置取帧头并判新旧。注意失败时流位置可能已经被吃掉几个字节（见 <see cref="NetFrame.TryReadHeader"/>）。</summary>
        public bool TryAccept(BinaryReader reader, out NetFrameHeader header)
        {
            if (!NetFrame.TryReadHeader(reader, out header))
            {
                header = default(NetFrameHeader);
                return false;
            }
            if (!_tracker.Accept(header.Seq))
            {
                header = default(NetFrameHeader);
                return false;
            }
            Last = header;
            return true;
        }

        /// <summary>新会话/重连时复位。</summary>
        public void Reset()
        {
            _tracker.Reset();
            Last = default(NetFrameHeader);
        }

        public override string ToString()
        {
            return "frame in " + Channel + " seq=" + Last.Seq + " tick=" + Last.ServerTick +
                   " accepted=" + _tracker.Accepted + " dropped=" + _tracker.Dropped;
        }
    }

    /// <summary>
    /// 通用增量外壳：新增 / 更新 / 删除三张表，读写全靠委托，不绑定任何业务类型。
    ///
    /// 为什么用三张表而不是"键 + 操作码"的流：三张表在接收端可以直接对应"建/改/删"三个批量回调，
    /// 一次增量能按表顺序批量落到世界里（先删后建，见 <see cref="Apply"/>），比逐条分发省一半回调。
    ///
    /// 不变式：一个键在任意时刻只出现在三张表中的一张。由 <see cref="Set"/> / <see cref="Remove"/> 维护，
    /// 于是线缆上的增量永远没有"同一个键既加又删"的歧义。
    /// </summary>
    public sealed class Delta<TKey, TValue>
    {
        /// <summary>单表条数上限。防坏包用一个 0x7FFFFFFF 的计数骗出几十 GB 分配。</summary>
        public const int DefaultMaxEntries = 4096;

        private readonly IEqualityComparer<TKey> _comparer;

        private readonly Dictionary<TKey, TValue> _added;

        private readonly Dictionary<TKey, TValue> _updated;

        private readonly HashSet<TKey> _removed;

        public Delta()
            : this(null)
        {
        }

        public Delta(IEqualityComparer<TKey> comparer)
        {
            _comparer = comparer ?? EqualityComparer<TKey>.Default;
            _added = new Dictionary<TKey, TValue>(_comparer);
            _updated = new Dictionary<TKey, TValue>(_comparer);
            _removed = new HashSet<TKey>(_comparer);
        }

        public IReadOnlyDictionary<TKey, TValue> Added
        {
            get { return _added; }
        }

        public IReadOnlyDictionary<TKey, TValue> Updated
        {
            get { return _updated; }
        }

        public IReadOnlyCollection<TKey> Removed
        {
            get { return _removed; }
        }

        /// <summary>空增量不值得发包（每包光帧头就 13 字节）。</summary>
        public bool IsEmpty
        {
            get { return _added.Count == 0 && _updated.Count == 0 && _removed.Count == 0; }
        }

        public int Count
        {
            get { return _added.Count + _updated.Count + _removed.Count; }
        }

        /// <summary>
        /// 置值。同一个键反复 Set 只会在线缆上出现一次（后来的值覆盖先前的），
        /// 60Hz 的流里同一件事被改十次也只发最新那份。
        /// </summary>
        public void Set(TKey key, TValue value)
        {
            if (_removed.Remove(key))
            {
                // 先删后建 = 净效果是"新增"，不是"更新"：接收端那边这个键其实已经不存在了。
                _added[key] = value;
                return;
            }
            if (_added.ContainsKey(key))
            {
                _added[key] = value;
                return;
            }
            if (_updated.ContainsKey(key))
            {
                _updated[key] = value;
                return;
            }
            _added[key] = value;
        }

        /// <summary>
        /// 删除。删掉一个"本增量里刚新增、还没发出去"的键 → 净效果为零，两张表都不提它，
        /// 于是"建了又拆"的建筑不会在接收端闪一下。
        /// 注意：对一个两边都没有的键调用 Remove，仍会在线缆上产生一条空删除（本类不知道对端有没有），
        /// 所以接收端的 onRemove 回调必须能容忍键不存在。
        /// </summary>
        public void Remove(TKey key)
        {
            if (_added.Remove(key))
            {
                return;
            }
            if (_updated.Remove(key))
            {
                _removed.Add(key);
                return;
            }
            _removed.Add(key);
        }

        public void Clear()
        {
            _added.Clear();
            _updated.Clear();
            _removed.Clear();
        }

        public bool ContainsKey(TKey key)
        {
            return _added.ContainsKey(key) || _updated.ContainsKey(key);
        }

        /// <summary>
        /// 接收端落地。三张表的顺序是"先删、再建、后改"：
        /// 同一个键若因坏包同时出现在删除表和新增表里（<see cref="Read"/> 会把它归一到删除优先），
        /// 先删能保证不会留下两份对象。
        /// </summary>
        public void Apply(Action<TKey, TValue> onAdd, Action<TKey, TValue> onUpdate, Action<TKey> onRemove)
        {
            if (onRemove != null)
            {
                foreach (TKey key in _removed)
                {
                    onRemove(key);
                }
            }
            if (onAdd != null)
            {
                foreach (KeyValuePair<TKey, TValue> kv in _added)
                {
                    onAdd(kv.Key, kv.Value);
                }
            }
            if (onUpdate != null)
            {
                foreach (KeyValuePair<TKey, TValue> kv in _updated)
                {
                    onUpdate(kv.Key, kv.Value);
                }
            }
        }

        /// <summary>
        /// 编码。线缆布局：addedCount, (key,value)*, updatedCount, (key,value)*, removedCount, (key)*。
        /// 每张表前面带计数，接收端才能在不知道对端类型的前提下知道要读几条。
        /// </summary>
        public static void Write(
            BinaryWriter writer,
            Delta<TKey, TValue> delta,
            Action<BinaryWriter, TKey> writeKey,
            Action<BinaryWriter, TValue> writeValue,
            int maxEntries = DefaultMaxEntries)
        {
            if (writer == null)
            {
                throw new ArgumentNullException(nameof(writer));
            }
            if (delta == null)
            {
                throw new ArgumentNullException(nameof(delta));
            }
            if (writeKey == null)
            {
                throw new ArgumentNullException(nameof(writeKey));
            }
            if (writeValue == null)
            {
                throw new ArgumentNullException(nameof(writeValue));
            }
            if (maxEntries <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxEntries));
            }
            // 按表判，和 Read 的 ReadCount 用同一个上限：否则一张表刚好合规、三张加起来超限的包
            // 会在发送侧被拒，而在接收侧本来是能读的，两边行为不一致比上限本身更麻烦。
            if (delta._added.Count > maxEntries || delta._updated.Count > maxEntries || delta._removed.Count > maxEntries)
            {
                // 超限就说明"增量"已经不比整份快照小了，应该改发快照，而不是硬塞一个超限包。
                throw new InvalidOperationException(
                    "delta table over the " + maxEntries + " cap (added=" + delta._added.Count +
                    " updated=" + delta._updated.Count + " removed=" + delta._removed.Count +
                    "); send a snapshot instead");
            }
            writer.Write(delta._added.Count);
            foreach (KeyValuePair<TKey, TValue> kv in delta._added)
            {
                writeKey(writer, kv.Key);
                writeValue(writer, kv.Value);
            }
            writer.Write(delta._updated.Count);
            foreach (KeyValuePair<TKey, TValue> kv in delta._updated)
            {
                writeKey(writer, kv.Key);
                writeValue(writer, kv.Value);
            }
            writer.Write(delta._removed.Count);
            foreach (TKey key in delta._removed)
            {
                writeKey(writer, key);
            }
        }

        /// <summary>解码，与 <see cref="Write"/> 严格对称。计数越界直接抛，不分配。</summary>
        public static Delta<TKey, TValue> Read(
            BinaryReader reader,
            Func<BinaryReader, TKey> readKey,
            Func<BinaryReader, TValue> readValue,
            IEqualityComparer<TKey> comparer = null,
            int maxEntries = DefaultMaxEntries)
        {
            if (reader == null)
            {
                throw new ArgumentNullException(nameof(reader));
            }
            if (readKey == null)
            {
                throw new ArgumentNullException(nameof(readKey));
            }
            if (readValue == null)
            {
                throw new ArgumentNullException(nameof(readValue));
            }
            if (maxEntries <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxEntries));
            }
            Delta<TKey, TValue> delta = new Delta<TKey, TValue>(comparer);
            int addedCount = ReadCount(reader, maxEntries, "added");
            for (int i = 0; i < addedCount; i++)
            {
                TKey key = readKey(reader);
                delta._added[key] = readValue(reader);
            }
            int updatedCount = ReadCount(reader, maxEntries, "updated");
            for (int i = 0; i < updatedCount; i++)
            {
                TKey key = readKey(reader);
                delta._updated[key] = readValue(reader);
            }
            int removedCount = ReadCount(reader, maxEntries, "removed");
            for (int i = 0; i < removedCount; i++)
            {
                delta._removed.Add(readKey(reader));
            }
            delta.Normalize();
            return delta;
        }

        /// <summary>
        /// 把违反不变式的键归一：删除表最后读，所以删除优先。
        /// 正常对端不会产生这种包；只可能来自旧版本或坏包，这里兜住，别让 Apply 先建后删留下半截。
        /// </summary>
        private void Normalize()
        {
            if (_removed.Count == 0)
            {
                return;
            }
            foreach (TKey key in _removed)
            {
                _added.Remove(key);
                _updated.Remove(key);
            }
        }

        private static int ReadCount(BinaryReader reader, int maxEntries, string table)
        {
            int count = reader.ReadInt32();
            if (count < 0 || count > maxEntries)
            {
                throw new InvalidDataException("delta " + table + " count out of range: " + count + " (cap " + maxEntries + ")");
            }
            return count;
        }
    }
}
