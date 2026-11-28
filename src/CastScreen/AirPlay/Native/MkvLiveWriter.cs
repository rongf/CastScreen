using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace CastScreen.AirPlay.Native;

/// <summary>
/// 实时 Matroska（MKV）封装：把 H.264（AVCC）和 AAC 帧加上时间戳交给 VLC。
/// 用 MKV 是因为它能直接携带 avcC 和 AAC-ELD 的 AudioSpecificConfig，VLC 可直接解码。
/// 为了零额外延迟，每个数据块单独成一个大小已知的 Cluster，写完立即可读。
/// </summary>
public sealed class MkvLiveWriter
{
    public const int VideoTrack = 1, AudioTrack = 2;

    private readonly Stream _out;
    private readonly object _gate = new();

    public MkvLiveWriter(Stream output) => _out = output;

    public sealed record VideoInfo(byte[] AvcC, int Width, int Height);
    public sealed record AudioInfo(string CodecId, byte[] CodecPrivate, double SampleRate, int Channels);

    public void WriteHeader(VideoInfo? video, AudioInfo? audio)
    {
        var ebml = Element(0x1A45DFA3,
            UInt(0x4286, 1), UInt(0x42F7, 1), UInt(0x42F2, 4), UInt(0x42F3, 8),
            Str(0x4282, "matroska"), UInt(0x4287, 4), UInt(0x4285, 2));

        var info = Element(0x1549A966,
            UInt(0x2AD7B1, 1_000_000), // 时间单位 1ms
            Str(0x4D80, "CastScreen"), Str(0x5741, "CastScreen"));

        var tracks = new List<byte[]>();
        if (video != null)
        {
            tracks.Add(Element(0xAE,
                UInt(0xD7, VideoTrack), UInt(0x73C5, VideoTrack), UInt(0x83, 1), UInt(0x9C, 0),
                Str(0x86, "V_MPEG4/ISO/AVC"), Bin(0x63A2, video.AvcC),
                Element(0xE0, UInt(0xB0, (ulong)Math.Max(16, video.Width)), UInt(0xBA, (ulong)Math.Max(16, video.Height)))));
        }
        if (audio != null)
        {
            tracks.Add(Element(0xAE,
                UInt(0xD7, AudioTrack), UInt(0x73C5, AudioTrack), UInt(0x83, 2), UInt(0x9C, 0),
                Str(0x86, audio.CodecId), Bin(0x63A2, audio.CodecPrivate),
                Element(0xE1, Float(0xB5, audio.SampleRate), UInt(0x9F, (ulong)audio.Channels))));
        }

        using var ms = new MemoryStream();
        ms.Write(ebml);
        // Segment：大小未知（直播流）
        ms.Write(Id(0x18538067));
        ms.Write([0x01, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF]);
        ms.Write(info);
        ms.Write(Element(0x1654AE6B, [.. tracks]));
        Emit(ms.ToArray());
    }

    public void WriteBlock(int track, long timeMs, bool keyframe, byte[] data)
    {
        // SimpleBlock：轨道号(vint) + 相对时间(int16) + 标志 + 数据
        var block = new byte[4 + data.Length];
        block[0] = (byte)(0x80 | track);
        BinaryPrimitives.WriteInt16BigEndian(block.AsSpan(1), 0);
        block[3] = (byte)(keyframe ? 0x80 : 0x00);
        data.CopyTo(block, 4);

        var cluster = Element(0x1F43B675, UInt(0xE7, (ulong)Math.Max(0, timeMs)), Bin(0xA3, block));
        Emit(cluster);
    }

    private void Emit(byte[] bytes)
    {
        lock (_gate) _out.Write(bytes);
    }

    // ---------------- EBML 编码 ----------------

    private static byte[] Id(uint id)
    {
        if (id > 0xFFFFFF) return [(byte)(id >> 24), (byte)(id >> 16), (byte)(id >> 8), (byte)id];
        if (id > 0xFFFF) return [(byte)(id >> 16), (byte)(id >> 8), (byte)id];
        if (id > 0xFF) return [(byte)(id >> 8), (byte)id];
        return [(byte)id];
    }

    private static byte[] Size(long size)
    {
        // 用 8 字节 vint，简单可靠
        var b = new byte[8];
        b[0] = 0x01;
        for (int i = 7; i >= 1; i--) { b[i] = (byte)size; size >>= 8; }
        return b;
    }

    private static byte[] Element(uint id, params byte[][] children)
    {
        long len = children.Sum(c => (long)c.Length);
        using var ms = new MemoryStream();
        ms.Write(Id(id));
        ms.Write(Size(len));
        foreach (var c in children) ms.Write(c);
        return ms.ToArray();
    }

    private static byte[] Bin(uint id, byte[] data) => [.. Id(id), .. Size(data.Length), .. data];
    private static byte[] Str(uint id, string s) => Bin(id, Encoding.UTF8.GetBytes(s));

    private static byte[] UInt(uint id, ulong v)
    {
        var b = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(b, v);
        int skip = 0;
        while (skip < 7 && b[skip] == 0) skip++;
        return Bin(id, b[skip..]);
    }

    private static byte[] Float(uint id, double v)
    {
        var b = new byte[8];
        BinaryPrimitives.WriteDoubleBigEndian(b, v);
        return Bin(id, b);
    }
}

/// <summary>
/// 给 VLC 的实时输入：网络线程不断追加数据，VLC 读取线程阻塞读。
/// VLC 的 MKV 解析器打开时需要往回 seek，所以保留最近的历史数据，允许在已收到的范围内 seek。
/// </summary>
public sealed class LiveMediaInput : LibVLCSharp.Shared.MediaInput
{
    private const long HistoryLimit = 32 * 1024 * 1024; // 保留的历史数据上限
    private const long HardLimit = 2 * HistoryLimit;     // 绝对上限：VLC 不读 / 读得太慢时也不能无限增长
    private bool _overflowWarned;
    private readonly object _gate = new();
    private readonly List<byte[]> _chunks = [];
    private long _firstChunkPos;   // _chunks[0] 的绝对位置
    private long _written;         // 已写入的总字节数
    private long _readPos;         // VLC 当前读位置
    private bool _closed;

    public LiveMediaInput(bool seekable = true) => CanSeek = seekable;

    /// <summary>写入端（MKV 封装器）用的 Stream 视图。</summary>
    public Stream Writer => new WriterStream(this);

    public void Append(byte[] data)
    {
        lock (_gate)
        {
            if (_closed) return;
            _chunks.Add(data);
            _written += data.Length;
            // 丢弃太旧且已读过的数据
            while (_chunks.Count > 1 && _written - _firstChunkPos > HistoryLimit && _firstChunkPos + _chunks[0].Length < _readPos)
            {
                _firstChunkPos += _chunks[0].Length;
                _chunks.RemoveAt(0);
            }
            // 超过绝对上限：即使还没被读过也丢掉最旧的数据，读位置跳到保留数据的开头
            //（TS 能自己重新同步；这种情况通常是播放器卡住了）
            while (_chunks.Count > 1 && _written - _firstChunkPos > HardLimit)
            {
                _firstChunkPos += _chunks[0].Length;
                _chunks.RemoveAt(0);
                if (_readPos < _firstChunkPos) _readPos = _firstChunkPos;
                if (!_overflowWarned)
                {
                    _overflowWarned = true;
                    CastScreen.Core.Log.Warn("播放器读取跟不上接收的数据，已丢弃部分旧数据");
                }
            }
            Monitor.PulseAll(_gate);
        }
    }

    public void Complete()
    {
        lock (_gate)
        {
            _closed = true;
            Monitor.PulseAll(_gate);
        }
    }

    public override bool Open(out ulong size)
    {
        size = ulong.MaxValue; // 未知长度（直播）
        return true;
    }

    public override int Read(IntPtr buf, uint len)
    {
        lock (_gate)
        {
            while (_readPos >= _written)
            {
                if (_closed) return 0;
                Monitor.Wait(_gate, 500);
            }
            // 找到 _readPos 所在的块
            long pos = _firstChunkPos;
            int i = 0;
            while (i < _chunks.Count && pos + _chunks[i].Length <= _readPos) { pos += _chunks[i].Length; i++; }
            if (i >= _chunks.Count) return 0;
            int offset = (int)(_readPos - pos);
            int n = (int)Math.Min(len, _chunks[i].Length - offset);
            System.Runtime.InteropServices.Marshal.Copy(_chunks[i], offset, buf, n);
            _readPos += n;
            return n;
        }
    }

    public override bool Seek(ulong offset)
    {
        lock (_gate)
        {
            long target = (long)offset;
            // 只能在历史范围内 seek；往前 seek 超出已收数据时等待数据到达
            if (target < _firstChunkPos) return false;
            while (target > _written)
            {
                if (_closed) return false;
                if (!Monitor.Wait(_gate, 3000)) return false;
            }
            _readPos = target;
            return true;
        }
    }

    public override void Close() { }

    private sealed class WriterStream(LiveMediaInput owner) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count) => owner.Append(buffer.AsSpan(offset, count).ToArray());
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
