using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using CastScreen.Core;

namespace CastScreen.AirPlay.Native;

/// <summary>
/// 音频流（UDP RTP）。数据端口收音频包（RTP 头 12 字节 + AES-CBC 加密负载），
/// 控制端口收同步包（0x54：RTP 时间戳 ↔ 发送端 NTP 时间）和重传包（0x56）。
/// 镜像时的音频格式通常是 AAC-ELD（ct=8，每帧 480 样本，44100Hz 立体声）。
/// </summary>
public sealed class AudioReceiver : IDisposable
{
    private const int SampleRate = 44100;

    private readonly UdpClient _data;
    private readonly UdpClient _control;
    private readonly AudioDecryptor _decryptor;
    private readonly IAirPlaySink _sink;
    private readonly CancellationTokenSource _cts = new();

    private bool _haveSync;
    private uint _syncRtp;
    private long _syncMicros;
    private int _lastSeq = -1;
    private long _packets;
    // 数据端口和控制端口各有一个接收循环，并发执行：共享的序号、同步信息和解密器（Aes 不是线程安全的）都要加锁
    private readonly object _gate = new();
    private bool _disposed;

    public int DataPort { get; }
    public int ControlPort { get; }

    public AudioReceiver(byte[] sessionAesKey, byte[] iv, IAirPlaySink sink)
    {
        _decryptor = new AudioDecryptor(sessionAesKey, iv);
        _sink = sink;
        _data = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        _control = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        _data.Client.ReceiveBufferSize = 1 << 20;
        UdpHelper.IgnoreConnReset(_data);
        UdpHelper.IgnoreConnReset(_control);
        DataPort = ((IPEndPoint)_data.Client.LocalEndPoint!).Port;
        ControlPort = ((IPEndPoint)_control.Client.LocalEndPoint!).Port;
        _ = Loop(_data, false, _cts.Token);
        _ = Loop(_control, true, _cts.Token);
    }

    private async Task Loop(UdpClient udp, bool isControl, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try { r = await udp.ReceiveAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { continue; } // Windows 上 ICMP 不可达会抛异常，忽略

            try
            {
                var p = r.Buffer;
                if (p.Length < 4) continue;
                int type = p[1] & 0x7F;
                // 0x56（重传包）不处理：本接收端从不请求重传，迟到的旧包也无法再插回实时流（时间戳必须递增）
                lock (_gate)
                {
                    if (_disposed) break; // 关闭后才拿到锁的包：解密器已释放，丢弃
                    if (isControl && type == 0x54 && p.Length >= 20) HandleSync(p);
                    else if (!isControl && type == 0x60) HandleAudio(p);
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"AirPlay 音频包处理失败：{ex.Message}");
            }
        }
    }

    private void HandleSync(byte[] p)
    {
        _syncRtp = BinaryPrimitives.ReadUInt32BigEndian(p.AsSpan(4));
        ulong ntp = BinaryPrimitives.ReadUInt64BigEndian(p.AsSpan(8));
        _syncMicros = MirrorReceiver.NtpToMicros(ntp);
        if (!_haveSync) Log.Info("AirPlay 音频已同步");
        _haveSync = true;
    }

    private void HandleAudio(ReadOnlySpan<byte> p)
    {
        if (p.Length <= 12) return;
        int seq = BinaryPrimitives.ReadUInt16BigEndian(p[2..]);
        uint rtp = BinaryPrimitives.ReadUInt32BigEndian(p[4..]);

        // 丢弃重复 / 过期的包（序号回绕按 16 位比较）
        if (_lastSeq >= 0)
        {
            short diff = (short)(seq - _lastSeq);
            if (diff <= 0) return;
        }
        _lastSeq = seq;

        if (!_haveSync) return; // 还没有时间基准，先丢弃
        var frame = _decryptor.Decrypt(p[12..]);
        long micros = _syncMicros + (long)(int)(rtp - _syncRtp) * 1_000_000 / SampleRate;
        _packets++;
        _sink.AudioFrame(frame, micros);
    }

    public void Dispose()
    {
        _cts.Cancel();
        _data.Dispose();
        _control.Dispose();
        lock (_gate)
        {
            _disposed = true;
            _decryptor.Dispose(); // 在锁里：等正在进行的解密结束；之后的包会看到 _disposed 直接丢弃
        }
        Log.Info($"AirPlay 音频连接结束（共 {_packets} 包）");
    }
}

/// <summary>
/// NTP 计时：接收端作为客户端，定期向发送端的 timingPort 发请求（AirPlay 要求，否则发送端可能断开）。
/// 同时也回应发送端发来的计时请求。
/// </summary>
public sealed class NtpTimingClient : IDisposable
{
    private static readonly DateTime NtpEpoch = new(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private readonly UdpClient _udp;
    private readonly IPEndPoint _remote;
    private readonly CancellationTokenSource _cts = new();

    public int LocalPort { get; }

    public NtpTimingClient(IPAddress remote, int remotePort)
    {
        _udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        _remote = new IPEndPoint(remote, remotePort);
        LocalPort = ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
        UdpHelper.IgnoreConnReset(_udp);
        _ = SendLoop(_cts.Token);
        _ = ReceiveLoop(_cts.Token);
    }

    public static ulong NowNtp()
    {
        var t = DateTime.UtcNow - NtpEpoch;
        ulong sec = (ulong)t.TotalSeconds;
        ulong frac = (ulong)((t.TotalSeconds - sec) * 4294967296.0);
        return (sec << 32) | frac;
    }

    private async Task SendLoop(CancellationToken ct)
    {
        int count = 0;
        while (!ct.IsCancellationRequested && _remote.Port > 0)
        {
            var req = new byte[32];
            req[0] = 0x80; req[1] = 0xD2; req[3] = 0x07;
            BinaryPrimitives.WriteUInt64BigEndian(req.AsSpan(24), NowNtp());
            try { await _udp.SendAsync(req, _remote, ct); }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
            catch (OperationCanceledException) { break; }
            try { await Task.Delay(count++ < 8 ? 250 : 3000, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task ReceiveLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try { r = await _udp.ReceiveAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { continue; }

            var p = r.Buffer;
            if (p.Length >= 32 && (p[1] & 0x7F) == 0x52) // 对方发来的计时请求：回应
            {
                var reply = new byte[32];
                reply[0] = 0x80; reply[1] = 0xD3; reply[3] = 0x07;
                p.AsSpan(24, 8).CopyTo(reply.AsSpan(8));          // 原始发送时间
                BinaryPrimitives.WriteUInt64BigEndian(reply.AsSpan(16), NowNtp()); // 接收时间
                BinaryPrimitives.WriteUInt64BigEndian(reply.AsSpan(24), NowNtp()); // 发送时间
                try { await _udp.SendAsync(reply, r.RemoteEndPoint, ct); } catch { }
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _udp.Dispose();
    }
}

internal static class UdpHelper
{
    /// <summary>Windows 上对方端口不可达时，ICMP 会让后续 UDP 接收报错，关掉这个行为。</summary>
    public static void IgnoreConnReset(UdpClient udp)
    {
        const int SIO_UDP_CONNRESET = -1744830452;
        try { udp.Client.IOControl(SIO_UDP_CONNRESET, [0, 0, 0, 0], null); } catch { }
    }
}
