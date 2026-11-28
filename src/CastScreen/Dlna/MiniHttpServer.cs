using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using CastScreen.Core;

namespace CastScreen.Dlna;

public sealed class HttpRequest
{
    public required string Method { get; init; }
    public required string Path { get; init; }
    public required Dictionary<string, string> Headers { get; init; }
    public required byte[] Body { get; init; }
    public required IPEndPoint Remote { get; init; }
    public required IPEndPoint Local { get; init; }

    public string BodyText => Encoding.UTF8.GetString(Body);
    public string? Header(string name) => Headers.TryGetValue(name, out var v) ? v : null;
}

public sealed class HttpResponse
{
    public int Status { get; set; } = 200;
    public string Reason { get; set; } = "OK";
    public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
    public byte[] Body { get; set; } = [];

    public static HttpResponse Xml(string xml, int status = 200)
    {
        var r = new HttpResponse { Status = status, Reason = status == 200 ? "OK" : "Internal Server Error", Body = Encoding.UTF8.GetBytes(xml) };
        r.Headers["Content-Type"] = "text/xml; charset=\"utf-8\"";
        return r;
    }

    public static HttpResponse Empty(int status, string reason) => new() { Status = status, Reason = reason };
}

/// <summary>
/// 极简 HTTP/1.1 服务器（每个连接处理一个请求）。DLNA 只需要描述文件、SOAP 和订阅，够用；
/// 用 TcpListener 而不是 HttpListener，避免需要管理员权限注册 URL ACL。
/// </summary>
public sealed class MiniHttpServer : IDisposable
{
    private readonly Func<HttpRequest, Task<HttpResponse>> _handler;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;

    public int Port { get; private set; }

    public MiniHttpServer(Func<HttpRequest, Task<HttpResponse>> handler) => _handler = handler;

    public void Start(int preferredPort)
    {
        _cts = new CancellationTokenSource();
        try
        {
            _listener = new TcpListener(IPAddress.Any, preferredPort);
            _listener.Start();
        }
        catch (SocketException)
        {
            Log.Warn($"端口 {preferredPort} 被占用，改用随机端口");
            _listener = new TcpListener(IPAddress.Any, 0);
            _listener.Start();
        }
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptLoop(_listener, _cts.Token);
    }

    private async Task AcceptLoop(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(ct); }
            catch { break; }
            _ = Task.Run(() => HandleClient(client, ct), ct);
        }
    }

    private async Task HandleClient(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 10000;
                client.SendTimeout = 10000;
                var stream = client.GetStream();
                // ReceiveTimeout 对异步读取无效：读请求时用带超时的取消令牌，防止慢速客户端一直占着连接
                HttpRequest? req;
                using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    readCts.CancelAfter(TimeSpan.FromSeconds(15));
                    req = await ReadRequest(stream, client, readCts.Token);
                }
                if (req == null) return;

                HttpResponse resp;
                try { resp = await _handler(req); }
                catch (Exception ex)
                {
                    Log.Error($"处理 {req.Method} {req.Path} 出错：{ex.Message}");
                    resp = HttpResponse.Empty(500, "Internal Server Error");
                }
                await WriteResponse(stream, resp, req.Method == "HEAD", ct);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
            {
                // 客户端断开 / 超时，忽略
            }
            catch (Exception ex)
            {
                Log.Warn($"HTTP 请求处理异常：{ex.Message}");
            }
        }
    }

    /// <summary>请求体最大长度（DLNA 的 SOAP 请求只有几 KB）。</summary>
    private const int MaxBody = 4 * 1024 * 1024;

    private static async Task<HttpRequest?> ReadRequest(NetworkStream stream, TcpClient client, CancellationToken ct)
    {
        // 读取请求头（直到 \r\n\r\n）
        var buffer = new MemoryStream();
        var one = new byte[4096];
        int headerEnd = -1;
        while (headerEnd < 0)
        {
            int n = await stream.ReadAsync(one, ct);
            if (n == 0) return null;
            buffer.Write(one, 0, n);
            headerEnd = IndexOf(buffer.GetBuffer(), (int)buffer.Length, "\r\n\r\n"u8);
            if (buffer.Length > 64 * 1024) return null;
        }

        var all = buffer.ToArray();
        var headerText = Encoding.UTF8.GetString(all, 0, headerEnd);
        var lines = headerText.Split("\r\n");
        var first = lines[0].Split(' ');
        if (first.Length < 2) return null;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            int c = line.IndexOf(':');
            if (c > 0) headers[line[..c].Trim()] = line[(c + 1)..].Trim();
        }

        var body = new MemoryStream();
        body.Write(all, headerEnd + 4, all.Length - headerEnd - 4);

        if (headers.TryGetValue("Transfer-Encoding", out var te) && te.Contains("chunked", StringComparison.OrdinalIgnoreCase))
        {
            // 读到结尾 0 块为止，再解码
            while (IndexOf(body.GetBuffer(), (int)body.Length, "0\r\n\r\n"u8) < 0)
            {
                if (body.Length > MaxBody) return null; // 和 Content-Length 一样最多 4 MB
                int n = await stream.ReadAsync(one, ct);
                if (n == 0) break;
                body.Write(one, 0, n);
            }
            body = DecodeChunked(body.ToArray());
        }
        else if (headers.TryGetValue("Content-Length", out var clText) && int.TryParse(clText, out var cl))
        {
            cl = Math.Clamp(cl, 0, MaxBody);
            while (body.Length < cl)
            {
                int n = await stream.ReadAsync(one.AsMemory(0, (int)Math.Min(one.Length, cl - body.Length)), ct);
                if (n == 0) break;
                body.Write(one, 0, n);
            }
        }

        var path = first[1];
        if (path.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(path, UriKind.Absolute, out var abs)) return null;
            path = abs.PathAndQuery;
        }

        return new HttpRequest
        {
            Method = first[0].ToUpperInvariant(),
            Path = path,
            Headers = headers,
            Body = body.ToArray(),
            Remote = (IPEndPoint)client.Client.RemoteEndPoint!,
            Local = (IPEndPoint)client.Client.LocalEndPoint!
        };
    }

    private static MemoryStream DecodeChunked(byte[] data)
    {
        var result = new MemoryStream();
        int pos = 0;
        while (pos < data.Length)
        {
            int lineEnd = data.AsSpan(pos).IndexOf("\r\n"u8);
            if (lineEnd < 0) break;
            var sizeText = Encoding.ASCII.GetString(data, pos, lineEnd).Split(';')[0];
            if (!int.TryParse(sizeText, System.Globalization.NumberStyles.HexNumber, null, out var size) || size <= 0) break;
            pos += lineEnd + 2;
            result.Write(data, pos, Math.Min(size, data.Length - pos));
            pos += size + 2;
        }
        return result;
    }

    private static async Task WriteResponse(NetworkStream stream, HttpResponse resp, bool headOnly, CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {resp.Status} {resp.Reason}\r\n");
        resp.Headers["Content-Length"] = resp.Body.Length.ToString();
        resp.Headers["Connection"] = "close";
        resp.Headers["Server"] = DlnaDescriptions.ServerHeader;
        resp.Headers["Date"] = DateTime.UtcNow.ToString("R");
        foreach (var (k, v) in resp.Headers) sb.Append($"{k}: {v}\r\n");
        sb.Append("\r\n");
        await stream.WriteAsync(Encoding.UTF8.GetBytes(sb.ToString()), ct);
        if (!headOnly && resp.Body.Length > 0) await stream.WriteAsync(resp.Body, ct);
        await stream.FlushAsync(ct);
    }

    private static int IndexOf(byte[] haystack, int length, ReadOnlySpan<byte> needle) =>
        haystack.AsSpan(0, length).IndexOf(needle);

    public void Dispose()
    {
        _cts?.Cancel();
        try { _listener?.Stop(); } catch { }
    }
}
