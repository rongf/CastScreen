using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using CastScreen.Core;

namespace CastScreen.AirPlay.Native;

/// <summary>
/// 屏幕镜像视频流（TCP）。每个包 = 128 字节头 + 负载：
///   头[0..4) 负载长度（小端），头[4] 类型，头[8..16) 发送端 NTP 时间戳（小端，高 32 位秒、低 32 位小数）。
///   类型 0：加密的 H.264 帧（AVCC，4 字节长度前缀），AES-CTR 流跨包连续；
///   类型 1：明文 SPS/PPS（avcC 结构），头[56..64) 是画面宽高（float）；
///   类型 2：心跳；类型 5：统计报告（bplist）。
/// </summary>
public sealed class MirrorReceiver : IDisposable
{
    private readonly TcpListener _listener;
    private readonly AesCtr _cipher;
    private readonly IAirPlaySink _sink;
    private readonly CancellationTokenSource _cts = new();
    private TcpClient? _client;
    private bool _warnedBadNal;
    private long _frames;

    public int Port { get; }

    public MirrorReceiver(byte[] sessionAesKey, ulong streamConnectionId, IAirPlaySink sink)
    {
        var (key, iv) = AirPlayKeys.MirrorKeys(sessionAesKey, streamConnectionId);
        _cipher = new AesCtr(key, iv);
        _sink = sink;
        _listener = new TcpListener(IPAddress.Any, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptAndRead(_cts.Token);
    }

    private async Task AcceptAndRead(CancellationToken ct)
    {
        try
        {
            _client = await _listener.AcceptTcpClientAsync(ct);
            _client.NoDelay = true;
            _listener.Stop(); // 每个会话只接一路视频连接
            var stream = _client.GetStream();
            var header = new byte[128];

            while (!ct.IsCancellationRequested)
            {
                await stream.ReadExactlyAsync(header, ct);
                int size = BinaryPrimitives.ReadInt32LittleEndian(header);
                int type = header[4];
                if (size < 0 || size > 32 * 1024 * 1024) throw new InvalidDataException($"镜像包长度异常：{size}");
                var payload = new byte[size];
                if (size > 0) await stream.ReadExactlyAsync(payload, ct);

                lock (_gate)
                {
                    if (_disposed) break; // 关闭后才处理到的包：解密器已释放，丢弃
                    switch (type)
                    {
                        case 0:
                            HandleVideo(header, payload);
                            break;
                        case 1:
                            HandleCodec(header, payload);
                            break;
                        // 2：心跳，5：统计报告，其余忽略
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or EndOfStreamException or OperationCanceledException or ObjectDisposedException)
        {
            // 连接结束
        }
        catch (Exception ex)
        {
            Log.Error($"AirPlay 视频流出错：{ex.Message}");
        }
        finally
        {
            Log.Info($"AirPlay 视频连接结束（共 {_frames} 帧）");
            _sink.MirrorStreamClosed();
        }
    }

    private void HandleVideo(byte[] header, byte[] payload)
    {
        _cipher.TransformInPlace(payload);
        ulong ntp = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(8));

        // 检查 NAL 长度能否首尾衔接（解密是否正确），顺便判断是否关键帧
        bool keyframe = false, valid = true;
        int pos = 0;
        while (pos + 4 <= payload.Length)
        {
            int len = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(pos));
            if (len <= 0 || pos + 4 + len > payload.Length) { valid = false; break; }
            int nalType = payload[pos + 4] & 0x1F;
            if (nalType == 5) keyframe = true;
            pos += 4 + len;
        }
        if (pos != payload.Length) valid = false;

        if (!valid)
        {
            if (!_warnedBadNal)
            {
                Log.Warn("AirPlay 视频数据无法解析（可能是解密密钥不对），已丢弃");
                _warnedBadNal = true;
            }
            return;
        }
        _frames++;
        _sink.VideoFrame(payload, NtpToMicros(ntp), keyframe);
    }

    private void HandleCodec(byte[] header, byte[] payload)
    {
        if (payload.Length < 8) return;
        // 头里的画面尺寸（float，小端）
        float w = BinaryPrimitives.ReadSingleLittleEndian(header.AsSpan(56));
        float h = BinaryPrimitives.ReadSingleLittleEndian(header.AsSpan(60));
        if (w <= 0 || h <= 0)
        {
            w = BinaryPrimitives.ReadSingleLittleEndian(header.AsSpan(16));
            h = BinaryPrimitives.ReadSingleLittleEndian(header.AsSpan(20));
        }

        // payload 就是 avcC：版本、profile、兼容性、level、0xFF、0xE1、SPS 长度(2)、SPS、PPS 个数(1)、PPS 长度(2)、PPS
        int spsLen = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(6));
        if (8 + spsLen + 3 > payload.Length) return;
        int ppsLen = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(8 + spsLen + 1));
        int total = 8 + spsLen + 3 + ppsLen;
        if (total > payload.Length) return;

        var sps = payload.AsSpan(8, spsLen).ToArray();
        var pps = payload.AsSpan(8 + spsLen + 3, ppsLen).ToArray();
        Log.Info($"AirPlay 画面参数：{(int)w}×{(int)h}");
        _sink.VideoCodec(payload[..total], sps, pps, (int)w, (int)h);
    }

    /// <summary>NTP 64 位时间（高 32 位秒、低 32 位小数）转微秒。</summary>
    public static long NtpToMicros(ulong ntp) =>
        (long)(ntp >> 32) * 1_000_000 + (long)(((ntp & 0xFFFFFFFF) * 1_000_000) >> 32);

    // 解密 / 处理和 Dispose 可能在不同线程：用锁保证不会用到已释放的解密器
    private readonly object _gate = new();
    private bool _disposed;

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        _client?.Dispose();
        lock (_gate)
        {
            _disposed = true;
            _cipher.Dispose();
        }
    }
}
