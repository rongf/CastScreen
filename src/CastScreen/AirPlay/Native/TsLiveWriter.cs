using System.IO;

namespace CastScreen.AirPlay.Native;

/// <summary>
/// 实时 MPEG-TS 封装（只含 H.264 视频）。
/// 视频用 TS 而不是 MKV：TS 的 PES 带明确的 PTS/DTS，VLC 不需要自己推算，
/// 延迟不受关键帧间隔影响（MKV 下 VLC 会延迟约一个 GOP，而 iPhone 镜像的关键帧间隔很长）。
/// </summary>
public sealed class TsLiveWriter
{
    private const int VideoPid = 0x100, PmtPid = 0x1000;
    private readonly Stream _out;
    private readonly object _gate = new();
    private int _ccPat, _ccPmt, _ccVideo;
    private long _lastTableMs = long.MinValue;

    public TsLiveWriter(Stream output) => _out = output;

    /// <summary>写一帧。nals 为 AVCC（4 字节长度前缀）格式；关键帧前会自动带上 SPS/PPS。</summary>
    public void WriteVideo(byte[] avccNals, long timeMs, bool keyframe, byte[]? sps, byte[]? pps)
    {
        using var es = new MemoryStream();
        es.Write([0, 0, 0, 1, 0x09, 0xF0]); // AUD：帮助解析器确定帧边界
        if (keyframe && sps != null && pps != null)
        {
            es.Write([0, 0, 0, 1]); es.Write(sps);
            es.Write([0, 0, 0, 1]); es.Write(pps);
        }
        int pos = 0;
        while (pos + 4 <= avccNals.Length)
        {
            int len = (avccNals[pos] << 24) | (avccNals[pos + 1] << 16) | (avccNals[pos + 2] << 8) | avccNals[pos + 3];
            if (len <= 0 || pos + 4 + len > avccNals.Length) break;
            int type = avccNals[pos + 4] & 0x1F;
            if (type != 9) // 去掉原有 AUD
            {
                es.Write([0, 0, 0, 1]);
                es.Write(avccNals, pos + 4, len);
            }
            pos += 4 + len;
        }

        long pts90 = timeMs * 90;
        // PES 头：PTS + DTS（无 B 帧，二者相同）
        using var pes = new MemoryStream();
        pes.Write([0, 0, 1, 0xE0, 0, 0, 0x80, 0xC0, 10]);
        WriteTimestamp(pes, 0x3, pts90);
        WriteTimestamp(pes, 0x1, pts90);
        es.Position = 0;
        es.CopyTo(pes);

        lock (_gate)
        {
            using var ts = new MemoryStream();
            if (_lastTableMs == long.MinValue || timeMs - _lastTableMs >= 100 || keyframe)
            {
                WriteTables(ts);
                _lastTableMs = timeMs;
            }
            // PCR 比 PTS 早 50ms，给解码留一点余量但不过多缓冲
            Packetize(ts, pes.ToArray(), Math.Max(0, pts90 - 90 * 50), keyframe);
            _out.Write(ts.ToArray());
        }
    }

    private static void WriteTimestamp(Stream s, int prefix, long ts)
    {
        s.WriteByte((byte)((prefix << 4) | (int)(((ts >> 30) & 0x07) << 1) | 1));
        s.WriteByte((byte)(ts >> 22));
        s.WriteByte((byte)((((ts >> 15) & 0x7F) << 1) | 1));
        s.WriteByte((byte)(ts >> 7));
        s.WriteByte((byte)(((ts & 0x7F) << 1) | 1));
    }

    private void Packetize(MemoryStream ts, byte[] pes, long pcr90, bool randomAccess)
    {
        int pos = 0;
        bool first = true;
        while (pos < pes.Length)
        {
            var pkt = new byte[188];
            pkt[0] = 0x47;
            pkt[1] = (byte)((first ? 0x40 : 0) | (VideoPid >> 8));
            pkt[2] = VideoPid & 0xFF;

            int headerLen = 4;
            int remaining = pes.Length - pos;
            int adaptLen = -1; // -1：没有自适应字段
            if (first)
            {
                adaptLen = 7; // 标志(1) + PCR(6)
            }
            int space = 188 - headerLen - (adaptLen >= 0 ? adaptLen + 1 : 0);
            if (remaining < space)
            {
                // 用自适应字段填充到 188 字节
                int stuff = space - remaining;
                adaptLen = adaptLen >= 0 ? adaptLen + stuff : stuff - 1;
                space = remaining;
            }

            pkt[3] = (byte)((adaptLen >= 0 ? 0x30 : 0x10) | (_ccVideo++ & 0x0F));
            int p = 4;
            if (adaptLen >= 0)
            {
                pkt[p++] = (byte)adaptLen;
                if (adaptLen > 0)
                {
                    int flagsPos = p++;
                    byte flags = 0;
                    if (first)
                    {
                        flags |= 0x10; // PCR
                        if (randomAccess) flags |= 0x40;
                        long b = pcr90;
                        pkt[p++] = (byte)(b >> 25);
                        pkt[p++] = (byte)(b >> 17);
                        pkt[p++] = (byte)(b >> 9);
                        pkt[p++] = (byte)(b >> 1);
                        pkt[p++] = (byte)(((b & 1) << 7) | 0x7E);
                        pkt[p++] = 0;
                    }
                    pkt[flagsPos] = flags;
                    while (p < 4 + 1 + adaptLen) pkt[p++] = 0xFF;
                }
            }
            Array.Copy(pes, pos, pkt, p, space);
            pos += space;
            ts.Write(pkt);
            first = false;
        }
    }

    private void WriteTables(MemoryStream ts)
    {
        // PAT：节目 1 → PMT
        byte[] pat = [0x00, 0xB0, 0x0D, 0x00, 0x01, 0xC1, 0x00, 0x00, 0x00, 0x01, (byte)(0xE0 | (PmtPid >> 8)), PmtPid & 0xFF];
        ts.Write(Section(0, pat, ref _ccPat));
        // PMT：PCR 在视频 PID，流类型 0x1B（H.264）
        byte[] pmt = [0x02, 0xB0, 0x12, 0x00, 0x01, 0xC1, 0x00, 0x00, (byte)(0xE0 | (VideoPid >> 8)), VideoPid & 0xFF, 0xF0, 0x00,
                      0x1B, (byte)(0xE0 | (VideoPid >> 8)), VideoPid & 0xFF, 0xF0, 0x00];
        ts.Write(Section(PmtPid, pmt, ref _ccPmt));
    }

    private static byte[] Section(int pid, byte[] section, ref int cc)
    {
        var pkt = new byte[188];
        Array.Fill(pkt, (byte)0xFF);
        pkt[0] = 0x47;
        pkt[1] = (byte)(0x40 | (pid >> 8));
        pkt[2] = (byte)pid;
        pkt[3] = (byte)(0x10 | (cc++ & 0x0F));
        pkt[4] = 0; // pointer field
        Array.Copy(section, 0, pkt, 5, section.Length);
        uint crc = Crc32Mpeg(section);
        int c = 5 + section.Length;
        pkt[c] = (byte)(crc >> 24); pkt[c + 1] = (byte)(crc >> 16); pkt[c + 2] = (byte)(crc >> 8); pkt[c + 3] = (byte)crc;
        return pkt;
    }

    private static uint Crc32Mpeg(byte[] data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (var b in data)
        {
            crc ^= (uint)b << 24;
            for (int i = 0; i < 8; i++) crc = (crc & 0x80000000) != 0 ? (crc << 1) ^ 0x04C11DB7 : crc << 1;
        }
        return crc;
    }
}
