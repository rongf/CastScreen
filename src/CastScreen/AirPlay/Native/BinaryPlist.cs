using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace CastScreen.AirPlay.Native;

/// <summary>
/// Apple 二进制 plist（bplist00）读写，AirPlay 控制消息都用它。
/// 支持：dict / array / string / int / real / bool / data。
/// 读出的类型：Dictionary&lt;string, object?&gt;、List&lt;object?&gt;、string、long、ulong（超出 long 的 128 位整数）、double、bool、byte[]。
/// </summary>
public static class BinaryPlist
{
    // ================= 读取 =================

    public static object? Read(byte[] data)
    {
        if (data.Length < 40 || Encoding.ASCII.GetString(data, 0, 8) != "bplist00")
            throw new InvalidDataException("不是 bplist00 格式");

        var trailer = data.AsSpan(data.Length - 32);
        int offsetSize = trailer[6];
        int refSize = trailer[7];
        long numObjects = BinaryPrimitives.ReadInt64BigEndian(trailer[8..]);
        long topObject = BinaryPrimitives.ReadInt64BigEndian(trailer[16..]);
        long tableOffset = BinaryPrimitives.ReadInt64BigEndian(trailer[24..]);
        if (numObjects <= 0 || numObjects > 100000) throw new InvalidDataException("plist 对象数无效");
        if (offsetSize is < 1 or > 8 || refSize is < 1 or > 8) throw new InvalidDataException("plist 尾部无效");
        if (tableOffset < 8 || tableOffset + numObjects * offsetSize > data.Length - 32) throw new InvalidDataException("plist 偏移表越界");
        if (topObject < 0 || topObject >= numObjects) throw new InvalidDataException("plist 根对象无效");

        var offsets = new long[numObjects];
        for (int i = 0; i < numObjects; i++)
        {
            offsets[i] = (long)ReadUInt(data, (int)(tableOffset + i * offsetSize), offsetSize);
            if (offsets[i] < 8 || offsets[i] >= data.Length - 32) throw new InvalidDataException("plist 对象偏移越界");
        }

        // 引用可以重复指向同一个对象：限制展开的对象总数，防止恶意数据指数级展开（拖死或耗尽内存）
        return new Reader(data, offsets, refSize, budget: (int)Math.Min(200_000, numObjects * 16 + 1000)).ReadObject((int)topObject, 0);
    }

    private sealed class Reader(byte[] data, long[] offsets, int refSize, int budget)
    {
        // 每个对象只解码一次：重复引用同一个对象时共用结果（否则引用同一个大字符串 N 次就复制 N 份，可耗尽内存）
        private readonly Dictionary<int, object?> _decoded = new();

        public object? ReadObject(int index, int depth)
        {
            if (depth > 32) throw new InvalidDataException("plist 嵌套过深");
            if (--budget < 0) throw new InvalidDataException("plist 对象展开过多");
            if (index < 0 || index >= offsets.Length) throw new InvalidDataException("plist 引用越界");
            if (_decoded.TryGetValue(index, out var cached)) return cached;
            var value = Decode(index, depth);
            _decoded[index] = value;
            return value;
        }

        private object? Decode(int index, int depth)
        {
            int pos = (int)offsets[index];
            byte marker = data[pos];
            int type = marker >> 4, info = marker & 0x0F;

            switch (type)
            {
                case 0x0:
                    return info switch { 0x8 => false, 0x9 => true, _ => null };
                case 0x1:
                {
                    int len = 1 << info;
                    if (len == 16) return ReadUInt(data, pos + 9, 8); // 128 位整数取低 64 位（无符号大数）
                    var v = ReadUInt(data, pos + 1, len);
                    return len == 8 ? (long)v : (long)v;
                }
                case 0x2:
                    return info == 2
                        ? BinaryPrimitives.ReadSingleBigEndian(data.AsSpan(pos + 1))
                        : BinaryPrimitives.ReadDoubleBigEndian(data.AsSpan(pos + 1));
                case 0x3:
                    return BinaryPrimitives.ReadDoubleBigEndian(data.AsSpan(pos + 1)); // 日期，按秒数返回
                case 0x4:
                {
                    var (len, start) = ReadLength(pos, info);
                    return data.AsSpan(start, len).ToArray();
                }
                case 0x5:
                {
                    var (len, start) = ReadLength(pos, info);
                    return Encoding.ASCII.GetString(data, start, len);
                }
                case 0x6:
                {
                    var (len, start) = ReadLength(pos, info);
                    return Encoding.BigEndianUnicode.GetString(data, start, len * 2);
                }
                case 0xA:
                {
                    var (len, start) = ReadLength(pos, info);
                    var list = new List<object?>(Math.Min(len, 1024)); // 不按不可信的长度预分配
                    for (int i = 0; i < len; i++) list.Add(ReadObject(Ref(start + i * refSize), depth + 1));
                    return list;
                }
                case 0xD:
                {
                    var (len, start) = ReadLength(pos, info);
                    var dict = new Dictionary<string, object?>(Math.Min(len, 1024));
                    for (int i = 0; i < len; i++)
                    {
                        var key = ReadObject(Ref(start + i * refSize), depth + 1)?.ToString() ?? "";
                        dict[key] = ReadObject(Ref(start + (len + i) * refSize), depth + 1);
                    }
                    return dict;
                }
                default:
                    return null;
            }
        }

        private int Ref(int pos) => (int)ReadUInt(data, pos, refSize);

        private (int Len, int Start) ReadLength(int pos, int info)
        {
            if (info != 0xF) return (info, pos + 1);
            int intSize = 1 << (data[pos + 1] & 0x0F);
            if (intSize > 8) throw new InvalidDataException("plist 长度无效");
            ulong len = ReadUInt(data, pos + 2, intSize);
            // 长度不可能超过整个数据（防止按恶意长度预分配巨大的列表）
            if (len > (ulong)data.Length) throw new InvalidDataException("plist 长度越界");
            return ((int)len, pos + 2 + intSize);
        }
    }

    private static ulong ReadUInt(byte[] data, int pos, int size)
    {
        ulong v = 0;
        for (int i = 0; i < size; i++) v = (v << 8) | data[pos + i];
        return v;
    }

    // ================= 写入 =================

    public static byte[] Write(object root)
    {
        var objects = new List<object>();
        Flatten(root, objects);
        int refSize = objects.Count < 256 ? 1 : 2;

        var body = new MemoryStream();
        body.Write("bplist00"u8);
        var offsets = new long[objects.Count];
        // 对象按 Flatten 的顺序编号，子对象引用用索引
        var indexOf = new Dictionary<object, int>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < objects.Count; i++) indexOf[objects[i]] = i;

        for (int i = 0; i < objects.Count; i++)
        {
            offsets[i] = body.Position;
            WriteObject(body, objects[i], indexOf, refSize);
        }

        long tableOffset = body.Position;
        int offsetSize = tableOffset < 256 ? 1 : tableOffset < 65536 ? 2 : 4;
        foreach (var o in offsets) WriteUInt(body, (ulong)o, offsetSize);

        Span<byte> trailer = stackalloc byte[32];
        trailer.Clear();
        trailer[6] = (byte)offsetSize;
        trailer[7] = (byte)refSize;
        BinaryPrimitives.WriteInt64BigEndian(trailer[8..], objects.Count);
        BinaryPrimitives.WriteInt64BigEndian(trailer[16..], 0);
        BinaryPrimitives.WriteInt64BigEndian(trailer[24..], tableOffset);
        body.Write(trailer);
        return body.ToArray();
    }

    /// <summary>把对象树展开成列表（每个节点一个对象，值类型装箱后各自独立）。</summary>
    private static void Flatten(object o, List<object> list)
    {
        list.Add(o);
        switch (o)
        {
            case IDictionary<string, object> d:
                // 先放全部 key，再放全部 value，顺序与写入时一致
                foreach (var k in d.Keys) list.Add(new KeyBox(k));
                foreach (var v in d.Values) Flatten(v, list);
                break;
            case System.Collections.IList l when o is not byte[]:
                foreach (var v in l) Flatten(v!, list);
                break;
        }
    }

    private sealed record KeyBox(string Key);

    private static void WriteObject(MemoryStream s, object o, Dictionary<object, int> indexOf, int refSize)
    {
        switch (o)
        {
            case KeyBox k:
                WriteString(s, k.Key);
                break;
            case string str:
                WriteString(s, str);
                break;
            case bool b:
                s.WriteByte(b ? (byte)0x09 : (byte)0x08);
                break;
            case byte[] bytes:
                WriteHeader(s, 0x4, bytes.Length);
                s.Write(bytes);
                break;
            case float or double:
                s.WriteByte(0x23);
                Span<byte> d = stackalloc byte[8];
                BinaryPrimitives.WriteDoubleBigEndian(d, Convert.ToDouble(o));
                s.Write(d);
                break;
            case ulong ul when ul > long.MaxValue:
                s.WriteByte(0x14); // 128 位整数
                WriteUInt(s, 0, 8);
                WriteUInt(s, ul, 8);
                break;
            case sbyte or byte or short or ushort or int or uint or long or ulong:
            {
                long v = Convert.ToInt64(o);
                if (v >= 0 && v < 256) { s.WriteByte(0x10); s.WriteByte((byte)v); }
                else if (v >= 0 && v < 65536) { s.WriteByte(0x11); WriteUInt(s, (ulong)v, 2); }
                else if (v >= 0 && v <= uint.MaxValue) { s.WriteByte(0x12); WriteUInt(s, (ulong)v, 4); }
                else { s.WriteByte(0x13); WriteUInt(s, (ulong)v, 8); }
                break;
            }
            case IDictionary<string, object> dict:
            {
                WriteHeader(s, 0xD, dict.Count);
                // Flatten 顺序：dict 自身之后是 key 盒子，再是各 value 子树
                int self = indexOf[o];
                int keyStart = self + 1;
                for (int i = 0; i < dict.Count; i++) WriteUInt(s, (ulong)(keyStart + i), refSize);
                foreach (var v in dict.Values) WriteUInt(s, (ulong)indexOf[v], refSize);
                break;
            }
            case System.Collections.IList list:
            {
                WriteHeader(s, 0xA, list.Count);
                foreach (var v in list) WriteUInt(s, (ulong)indexOf[v!], refSize);
                break;
            }
            default:
                throw new NotSupportedException($"plist 不支持类型 {o.GetType()}");
        }
    }

    private static void WriteString(MemoryStream s, string str)
    {
        if (str.All(c => c < 128))
        {
            WriteHeader(s, 0x5, str.Length);
            s.Write(Encoding.ASCII.GetBytes(str));
        }
        else
        {
            WriteHeader(s, 0x6, str.Length);
            s.Write(Encoding.BigEndianUnicode.GetBytes(str));
        }
    }

    private static void WriteHeader(MemoryStream s, int type, int len)
    {
        if (len < 15)
        {
            s.WriteByte((byte)((type << 4) | len));
            return;
        }
        s.WriteByte((byte)((type << 4) | 0xF));
        if (len < 256) { s.WriteByte(0x10); s.WriteByte((byte)len); }
        else if (len < 65536) { s.WriteByte(0x11); WriteUInt(s, (ulong)len, 2); }
        else { s.WriteByte(0x12); WriteUInt(s, (ulong)len, 4); }
    }

    private static void WriteUInt(MemoryStream s, ulong v, int size)
    {
        for (int i = size - 1; i >= 0; i--) s.WriteByte((byte)(v >> (i * 8)));
    }

    // ================= 便捷取值 =================

    public static long? GetLong(this Dictionary<string, object?> d, string key) => d.TryGetValue(key, out var v) ? v switch
    {
        long l => l,
        ulong u => unchecked((long)u),
        double x => (long)x,
        bool b => b ? 1 : 0,
        _ => null
    } : null;

    public static ulong? GetULong(this Dictionary<string, object?> d, string key) => d.TryGetValue(key, out var v) ? v switch
    {
        long l => unchecked((ulong)l),
        ulong u => u,
        _ => null
    } : null;

    public static string? GetString(this Dictionary<string, object?> d, string key) =>
        d.TryGetValue(key, out var v) ? v as string : null;

    public static byte[]? GetData(this Dictionary<string, object?> d, string key) =>
        d.TryGetValue(key, out var v) ? v as byte[] : null;
}
