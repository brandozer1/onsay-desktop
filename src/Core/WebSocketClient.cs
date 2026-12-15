// WebSocketClient.cs - a small WebSocket client (RFC 6455) over a TCP connection, with TLS 1.2 for wss. Written here
// because .NET Framework's own ClientWebSocket needs Windows 8, and Onsay runs on Windows 7.
//
// 1. ConnectAsync(url, headers)   opens the connection and does the handshake. Throws WebSocketRefused with the
//                                 server's status and message when it answers anything but 101
// 2. SendTextAsync(text)          one text message. Safe from any thread
// 3. ReceiveTextAsync()           the next text message, or null once the server closes. Answers pings by itself
// 4. Dispose()                    closes the connection
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;

namespace Onsay.Desktop;

sealed class WebSocketRefused : Exception
{
    public readonly int Status;
    public WebSocketRefused(int status, string message) : base(message) { Status = status; }
}

sealed class WebSocketClient : IDisposable
{
    const string HandshakeGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    const byte OpContinuation = 0x0, OpText = 0x1, OpBinary = 0x2, OpClose = 0x8, OpPing = 0x9, OpPong = 0xA;
    const int MaxMessageBytes = 16 * 1024 * 1024;

    readonly TcpClient tcp = new();
    readonly SemaphoreSlim writeLock = new(1, 1);
    Stream stream = Stream.Null;

    ////////// 1. CONNECTING //////////

    // 1.
    public async Task ConnectAsync(Uri url, IDictionary<string, string> headers)
    {
        var secure = url.Scheme == "wss";
        var port = url.IsDefaultPort ? (secure ? 443 : 80) : url.Port;
        await tcp.ConnectAsync(url.Host, port);
        tcp.NoDelay = true;
        stream = tcp.GetStream();
        if (secure)
        {
            var tls = new SslStream(stream, false);
            await tls.AuthenticateAsClientAsync(url.Host, null, SslProtocols.Tls12, checkCertificateRevocation: false);
            stream = tls;
        }

        var handshakeKey = Convert.ToBase64String(RandomBytes(16));
        var request = new StringBuilder()
            .Append($"GET {url.PathAndQuery} HTTP/1.1\r\n")
            .Append($"Host: {url.Authority}\r\n")
            .Append("Upgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Version: 13\r\n")
            .Append($"Sec-WebSocket-Key: {handshakeKey}\r\n");
        foreach (var header in headers) request.Append($"{header.Key}: {header.Value}\r\n");
        var requestBytes = Encoding.ASCII.GetBytes(request.Append("\r\n").ToString());
        await stream.WriteAsync(requestBytes, 0, requestBytes.Length);

        var (status, responseHeaders, leftover) = await ReadHandshakeResponse();
        if (status != 101)
        {
            var body = Encoding.UTF8.GetString(leftover);
            var message = System.Text.RegularExpressions.Regex.Match(body, "\"error\"\\s*:\\s*\"([^\"]*)\"") is { Success: true } found ? found.Groups[1].Value : $"Onsay answered {status}";
            throw new WebSocketRefused(status, message);
        }
        using var sha = SHA1.Create();
        var expectedAccept = Convert.ToBase64String(sha.ComputeHash(Encoding.ASCII.GetBytes(handshakeKey + HandshakeGuid)));
        if (!responseHeaders.TryGetValue("sec-websocket-accept", out var accept) || accept != expectedAccept) throw new IOException("Onsay's answer to opening the connection didn't check out");
    }

    // The status line and headers, up to the blank line, and whatever body bytes came with them.
    async Task<(int Status, Dictionary<string, string> Headers, byte[] Leftover)> ReadHandshakeResponse()
    {
        var received = new List<byte>();
        var buffer = new byte[1024];
        int headerEnd;
        while ((headerEnd = IndexOfBlankLine(received)) < 0)
        {
            var read = await stream.ReadAsync(buffer, 0, buffer.Length);
            if (read == 0) throw new IOException("Onsay closed the connection while it was opening");
            received.AddRange(buffer.Take(read));
            if (received.Count > 64 * 1024) throw new IOException("Onsay's answer to opening the connection was too long");
        }
        var lines = Encoding.ASCII.GetString(received.Take(headerEnd).ToArray()).Split(new[] { "\r\n" }, StringSplitOptions.None);
        var status = int.TryParse(lines[0].Split(' ').ElementAtOrDefault(1), out var code) ? code : 0;
        var headers = new Dictionary<string, string>();
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon > 0) headers[line.Substring(0, colon).Trim().ToLowerInvariant()] = line.Substring(colon + 1).Trim();
        }
        var leftover = received.Skip(headerEnd + 4).ToList();
        // A refusal's body, when the server says how long it is and it hasn't all arrived yet.
        if (status != 101 && headers.TryGetValue("content-length", out var lengthText) && int.TryParse(lengthText, out var length))
        {
            while (leftover.Count < Math.Min(length, 64 * 1024))
            {
                var read = await stream.ReadAsync(buffer, 0, buffer.Length);
                if (read == 0) break;
                leftover.AddRange(buffer.Take(read));
            }
        }
        return (status, headers, leftover.ToArray());
    }

    static int IndexOfBlankLine(List<byte> bytes)
    {
        for (int i = 0; i + 3 < bytes.Count; i++)
            if (bytes[i] == '\r' && bytes[i + 1] == '\n' && bytes[i + 2] == '\r' && bytes[i + 3] == '\n') return i;
        return -1;
    }

    ////////// 2. SENDING //////////

    // 2.
    public Task SendTextAsync(string text) => SendFrameAsync(OpText, Encoding.UTF8.GetBytes(text));

    // A client masks every frame it sends, as the protocol requires.
    async Task SendFrameAsync(byte opcode, byte[] payload)
    {
        var header = new List<byte> { (byte)(0x80 | opcode) };
        if (payload.Length < 126) header.Add((byte)(0x80 | payload.Length));
        else if (payload.Length <= ushort.MaxValue)
        {
            header.Add(0x80 | 126);
            header.Add((byte)(payload.Length >> 8));
            header.Add((byte)payload.Length);
        }
        else
        {
            header.Add(0x80 | 127);
            for (int shift = 56; shift >= 0; shift -= 8) header.Add((byte)((long)payload.Length >> shift));
        }
        var mask = RandomBytes(4);
        header.AddRange(mask);
        var frame = new byte[header.Count + payload.Length];
        header.CopyTo(frame);
        for (int i = 0; i < payload.Length; i++) frame[header.Count + i] = (byte)(payload[i] ^ mask[i % 4]);

        await writeLock.WaitAsync();
        try { await stream.WriteAsync(frame, 0, frame.Length); }
        finally { writeLock.Release(); }
    }

    ////////// 3. RECEIVING //////////

    // 3. A message may come in several frames; pings in between are answered as they arrive.
    public async Task<string?> ReceiveTextAsync()
    {
        var message = new MemoryStream();
        while (true)
        {
            var head = await ReadExactly(2);
            var isFinal = (head[0] & 0x80) != 0;
            var opcode = (byte)(head[0] & 0x0F);
            var isMasked = (head[1] & 0x80) != 0;
            long length = head[1] & 0x7F;
            if (length == 126) length = (await ReadExactly(2)).Aggregate(0L, (sum, b) => (sum << 8) | b);
            else if (length == 127) length = (await ReadExactly(8)).Aggregate(0L, (sum, b) => (sum << 8) | b);
            if (length > MaxMessageBytes) throw new IOException("A message from Onsay was too big");
            var mask = isMasked ? await ReadExactly(4) : null;
            var payload = await ReadExactly((int)length);
            if (mask is not null) for (int i = 0; i < payload.Length; i++) payload[i] ^= mask[i % 4];

            switch (opcode)
            {
                case OpPing: await SendFrameAsync(OpPong, payload); continue;
                case OpPong: continue;
                case OpClose: return null;
                case OpText or OpBinary or OpContinuation:
                    message.Write(payload, 0, payload.Length);
                    if (message.Length > MaxMessageBytes) throw new IOException("A message from Onsay was too big");
                    if (isFinal) return Encoding.UTF8.GetString(message.ToArray());
                    continue;
            }
        }
    }

    async Task<byte[]> ReadExactly(int count)
    {
        var bytes = new byte[count];
        for (int filled = 0; filled < count;)
        {
            var read = await stream.ReadAsync(bytes, filled, count - filled);
            if (read == 0) throw new IOException("Onsay closed the connection");
            filled += read;
        }
        return bytes;
    }

    static byte[] RandomBytes(int count)
    {
        var bytes = new byte[count];
        using var random = RandomNumberGenerator.Create();
        random.GetBytes(bytes);
        return bytes;
    }

    ////////// 4. CLOSING //////////

    // 4.
    public void Dispose()
    {
        try { stream.Dispose(); } catch (Exception) { }
        try { tcp.Close(); } catch (Exception) { }
    }
}
