using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace STS2AIAgent.Server;

/// <summary>
/// Loopback HTTP/1.1 over a plain TCP socket, used only when the platform listener cannot start.
/// </summary>
/// <remarks>
/// Windows returned ERROR_INVALID_HANDLE from <c>HttpListener.Start()</c> for the GitHub and Workshop
/// build layouts on game v0.113.1 while plain loopback TCP worked in the same process, so the mod
/// needs a transport that does not go through the HTTP Server API at all. This is deliberately a
/// small, strict server for a single local client population: HTTP/1.1 only, one request per
/// connection, a hard cap on header and body bytes, and no support for upgrades, pipelining or
/// ranges. Routing, security checks and payloads stay in <see cref="Router"/>; this class only
/// moves bytes.
/// </remarks>
internal sealed class LocalSocketHttpServer : IDisposable
{
    internal const int MaxHeaderBytes = 32 * 1024;
    internal const int MaxRequestBodyBytes = 2 * 1024 * 1024;
    internal const int MaxConcurrentConnections = 16;
    internal const int MaxConcurrentSseConnections = 16;
    internal const int MaxTrailerLines = 64;
    internal static readonly TimeSpan DefaultReadTimeout = TimeSpan.FromSeconds(15);
    private const int ReadBufferBytes = 8 * 1024;

    private static readonly byte[] CrLf = "\r\n"u8.ToArray();
    private static readonly byte[] LastChunk = "0\r\n\r\n"u8.ToArray();

    private readonly TcpListener _listener;
    private readonly Func<HttpRequestContext, CancellationToken, Task> _handler;
    private readonly TimeSpan _readTimeout;
    private readonly SemaphoreSlim _connectionSlots = new(MaxConcurrentConnections, MaxConcurrentConnections);
    private readonly SemaphoreSlim _sseSlots = new(MaxConcurrentSseConnections, MaxConcurrentSseConnections);
    private readonly CancellationTokenSource _stop = new();
    private Task? _acceptLoop;
    private int _activeTasks;

    public LocalSocketHttpServer(
        int port,
        Func<HttpRequestContext, CancellationToken, Task> handler,
        TimeSpan? readTimeout = null)
        : this(CreateStartedListener(port), handler, readTimeout)
    {
    }

    public LocalSocketHttpServer(
        TcpListener boundListener,
        Func<HttpRequestContext, CancellationToken, Task> handler,
        TimeSpan? readTimeout = null)
    {
        _listener = boundListener;
        _handler = handler;
        _readTimeout = readTimeout ?? DefaultReadTimeout;
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
    }

    private static TcpListener CreateStartedListener(int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        return listener;
    }

    public int Port { get; }

    public void Start()
    {
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_stop.Token));
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await _listener.AcceptSocketAsync(cancellationToken);
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { continue; } // A transient accept failure must not end the loop.

            if (!_connectionSlots.Wait(0))
            {
                _ = RejectOverloadedAsync(client);
                continue;
            }

            var lease = new SlotLease(_connectionSlots, _sseSlots);
            Interlocked.Increment(ref _activeTasks);
            _ = Task.Run(async () =>
            {
                using var connectionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                try
                {
                    await ServeAsync(client, lease, connectionCts, cancellationToken);
                }
                catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
                {
                    // The client went away mid-request; nothing to report.
                }
                finally
                {
                    lease.Dispose();
                    try { client.Dispose(); } catch (Exception) { }
                    Interlocked.Decrement(ref _activeTasks);
                }
            }, CancellationToken.None);
        }
    }

    private static async Task RejectOverloadedAsync(Socket client)
    {
        try
        {
            using (client)
            using (var network = new NetworkStream(client, ownsSocket: false))
            using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
            {
                await WriteBareErrorAsync(network, 503, "Service Unavailable", cts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Best-effort overload rejection.
        }
    }

    private async Task ServeAsync(
        Socket client,
        SlotLease lease,
        CancellationTokenSource connectionCts,
        CancellationToken cancellationToken)
    {
        using var network = new NetworkStream(client, ownsSocket: false);
        var reader = new SocketRequestReader(network, Port, _readTimeout);
        var parsed = await reader.ReadRequestAsync(cancellationToken).ConfigureAwait(false);
        if (parsed == null)
        {
            await WriteBareErrorAsync(network, 400, "Bad Request", cancellationToken).ConfigureAwait(false);
            return;
        }

        var response = new SocketResponseData(client, network, lease.TryPromoteToSse);
        var context = new SocketRequestContext(parsed, response, connectionCts.Token);
        try
        {
            await _handler(context, connectionCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            try { connectionCts.Cancel(); } catch (ObjectDisposedException) { }
            response.Abort();
            return;
        }
        finally
        {
            if (!response.Completed)
            {
                // A handler that threw before writing still owes the client a status line.
                try
                {
                    if (!response.HasStarted)
                    {
                        response.StatusCode = 500;
                    }

                    await response.CompleteAsync().ConfigureAwait(false);
                }
                catch (Exception) { }
            }
        }
    }

    private static async Task WriteBareErrorAsync(Stream stream, int status, string reason, CancellationToken cancellationToken)
    {
        var body = Encoding.UTF8.GetBytes(reason);
        var head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: text/plain; charset=utf-8\r\n" +
                   $"Content-Length: {body.Length}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public bool Stop()
    {
        try { _stop.Cancel(); } catch (Exception) { }
        try { _listener.Stop(); } catch (Exception) { }
        var drained = true;
        try
        {
            if (_acceptLoop != null)
            {
                drained = _acceptLoop.Wait(TimeSpan.FromSeconds(2));
            }
        }
        catch (Exception)
        {
            drained = false;
        }

        return drained && Volatile.Read(ref _activeTasks) == 0;
    }

    public void Dispose()
    {
        var drained = Stop();
        if (drained)
        {
            _connectionSlots.Dispose();
            _sseSlots.Dispose();
            _stop.Dispose();
        }
    }

    private sealed class SlotLease(SemaphoreSlim restSlots, SemaphoreSlim sseSlots) : IDisposable
    {
        private int _isSse;
        private int _released;

        public bool TryPromoteToSse()
        {
            if (Volatile.Read(ref _isSse) == 1 || Volatile.Read(ref _released) == 1) return true;
            if (!sseSlots.Wait(0)) return false;
            if (Interlocked.CompareExchange(ref _isSse, 1, 0) == 0)
            {
                restSlots.Release();
                return true;
            }

            sseSlots.Release();
            return true;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            if (Volatile.Read(ref _isSse) == 1) sseSlots.Release();
            else restSlots.Release();
        }
    }

    /// <summary>One parsed request line and its headers, with a fully buffered bounded body.</summary>
    internal sealed class ParsedRequest
    {
        public required string Method { get; init; }
        public required string Target { get; init; }
        public required string HttpVersion { get; init; }
        public required Uri Url { get; init; }
        public required Dictionary<string, string> Headers { get; init; }
        public required byte[] Body { get; init; }
        public required int Port { get; init; }

        public bool HasBody => Body.Length > 0 || Headers.ContainsKey("transfer-encoding");
    }

    internal readonly record struct ParsedHead(
        string Method,
        string Target,
        string HttpVersion,
        Uri Url,
        Dictionary<string, string> Headers,
        int ContentLength,
        bool Chunked);

    internal static class RequestParser
    {
        /// <summary>
        /// Splits a raw request into its parts. Null means "not a request this server can serve";
        /// callers answer 400 rather than guessing.
        /// </summary>
        public static ParsedRequest? Parse(byte[] head, byte[] body, int port)
        {
            var parsed = ParseHead(head, port);
            if (parsed is not { } p)
            {
                return null;
            }

            return new ParsedRequest
            {
                Method = p.Method,
                Target = p.Target,
                HttpVersion = p.HttpVersion,
                Url = p.Url,
                Headers = p.Headers,
                Body = body,
                Port = port,
            };
        }

        internal static ParsedHead? ParseHead(byte[] head, int port)
        {
            var text = Encoding.Latin1.GetString(head);
            var lines = text.Split("\r\n", StringSplitOptions.None);
            if (lines.Length == 0 || ContainsInvalidControlOrLineBreak(lines[0])) return null;
            var parts = lines[0].Split(' ');
            if (parts.Length != 3 || parts[0].Length == 0 || parts[1].Length == 0 || parts[2] is not ("HTTP/1.0" or "HTTP/1.1")) return null;
            var target = parts[1];
            if (!target.StartsWith('/') || !HasValidPercentEncoding(target) ||
                !Uri.TryCreate($"http://127.0.0.1:{port}{target}", UriKind.Absolute, out var uri)) return null;

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int? contentLength = null;
            var hasTransferEncoding = false;
            for (var i = 1; i < lines.Length; i++)
            {
                var line = lines[i];
                if (line.Length == 0) continue;
                if (ContainsInvalidControlOrLineBreak(line)) return null;
                var colon = line.IndexOf(':');
                if (colon <= 0) return null;
                var key = line[..colon];
                var value = line[(colon + 1)..].Trim();
                if (key.Length == 0 || ContainsInvalidHeaderNameChar(key)) return null;
                if (key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedLen) ||
                        parsedLen < 0 || parsedLen > MaxRequestBodyBytes || (contentLength is { } priorLen && priorLen != parsedLen)) return null;
                    contentLength = parsedLen;
                }
                else if (key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                {
                    if (!value.Equals("chunked", StringComparison.OrdinalIgnoreCase) || hasTransferEncoding) return null;
                    hasTransferEncoding = true;
                }

                headers[key] = headers.TryGetValue(key, out var existing) && existing.Length > 0 ? existing + ", " + value : value;
            }

            if (hasTransferEncoding && contentLength.HasValue) return null; // CL + TE smuggling guard
            if (parts[2] == "HTTP/1.1" && (!headers.TryGetValue("Host", out var hostValue) || string.IsNullOrWhiteSpace(hostValue))) return null;

            return new ParsedHead(
                parts[0].ToUpperInvariant(),
                target,
                parts[2],
                uri,
                headers,
                contentLength ?? 0,
                hasTransferEncoding);
        }

        private static bool HasValidPercentEncoding(string target)
        {
            for (var i = 0; i < target.Length; i++)
            {
                if (target[i] == '%' &&
                    (i + 2 >= target.Length || !Uri.IsHexDigit(target[i + 1]) || !Uri.IsHexDigit(target[i + 2])))
                    return false;
            }
            return true;
        }

        internal static bool ContainsInvalidControlOrLineBreak(string text)
        {
            foreach (var ch in text)
                if ((ch < 0x20 && ch != '\t') || ch == 0x7F) return true;
            return false;
        }

        private static bool ContainsInvalidHeaderNameChar(string key)
        {
            foreach (var ch in key)
                if (ch <= 0x20 || ch >= 0x7F) return true;
            return false;
        }

        internal static bool ContainsCrLfOrNull(string text)
        {
            foreach (var ch in text)
                if (ch is '\r' or '\n' or '\0') return true;
            return false;
        }

        /// <summary>Chunked transfer coding, decoded with the same hard cap as a declared length.</summary>
        public static byte[]? TryDecodeChunked(byte[] raw)
        {
            using var output = new MemoryStream();
            var index = 0;
            while (true)
            {
                var lineEnd = IndexOfCrLf(raw, index);
                if (lineEnd < 0)
                {
                    return null;
                }

                var sizeText = Encoding.ASCII.GetString(raw, index, lineEnd - index).Split(';')[0].Trim();
                if (!int.TryParse(sizeText, System.Globalization.NumberStyles.HexNumber, null, out var size) || size < 0)
                {
                    return null;
                }

                index = lineEnd + 2;
                if (size == 0)
                {
                    return output.ToArray();
                }

                if (index + size + 2 > raw.Length || output.Length + size > MaxRequestBodyBytes)
                {
                    return null;
                }

                if (raw[index + size] != (byte)'\r' || raw[index + size + 1] != (byte)'\n')
                {
                    return null;
                }

                output.Write(raw, index, size);
                index += size + 2;
            }
        }

        private static int IndexOfCrLf(byte[] buffer, int start)
        {
            for (var i = start; i + 1 < buffer.Length; i++)
            {
                if (buffer[i] == (byte)'\r' && buffer[i + 1] == (byte)'\n')
                {
                    return i;
                }
            }

            return -1;
        }

        internal static string? GetQueryValue(string target, string name)
        {
            var question = target.IndexOf('?');
            if (question < 0)
            {
                return null;
            }

            foreach (var pair in target[(question + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var equals = pair.IndexOf('=');
                var key = equals < 0 ? pair : pair[..equals];
                if (!string.Equals(Uri.UnescapeDataString(key), name, StringComparison.Ordinal))
                {
                    continue;
                }

                return equals < 0 ? string.Empty : Uri.UnescapeDataString(pair[(equals + 1)..]);
            }

            return null;
        }
    }

    /// <summary>Reads one request off the socket: head, then a bounded body.</summary>
    internal sealed class SocketRequestReader(Stream stream, int port, TimeSpan readTimeout)
    {
        private readonly byte[] _buffer = new byte[ReadBufferBytes];
        private int _start;
        private int _end;

        public async Task<ParsedRequest?> ReadRequestAsync(CancellationToken cancellationToken)
        {
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            readCts.CancelAfter(readTimeout);
            var readToken = readCts.Token;

            try
            {
                return await ReadRequestCoreAsync(readToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return null;
            }
        }

        private async Task<ParsedRequest?> ReadRequestCoreAsync(CancellationToken readToken)
        {
            var head = new MemoryStream();
            var headerEnd = -1;
            while (headerEnd < 0)
            {
                if (!await FillAsync(readToken).ConfigureAwait(false))
                {
                    return null;
                }

                var prevLen = (int)head.Length;
                var available = _end - _start;
                head.Write(_buffer, _start, available);
                _start = _end;

                var buf = head.GetBuffer();
                var totalLen = (int)head.Length;
                var scanStart = Math.Max(0, prevLen - 3);
                headerEnd = IndexOfHeaderEnd(buf, scanStart, totalLen - scanStart);
                if (headerEnd >= 0)
                {
                    var headLen = headerEnd + 4;
                    var extra = totalLen - headLen;
                    if (extra > 0)
                    {
                        _start = _end - extra;
                    }

                    head.SetLength(headLen);
                }

                if (head.Length > MaxHeaderBytes)
                {
                    return null;
                }
            }

            var headBytes = head.ToArray();
            var parsedHead = RequestParser.ParseHead(headBytes, port);
            if (parsedHead is not { } p)
            {
                return null;
            }

            byte[]? body;
            if (p.Chunked)
            {
                body = await ReadChunkedBodyAsync(readToken).ConfigureAwait(false);
            }
            else if (p.ContentLength > 0)
            {
                body = await ReadExactlyAsync(p.ContentLength, readToken).ConfigureAwait(false);
            }
            else
            {
                body = Array.Empty<byte>();
            }

            if (body == null)
            {
                return null;
            }

            return new ParsedRequest
            {
                Method = p.Method,
                Target = p.Target,
                HttpVersion = p.HttpVersion,
                Url = p.Url,
                Headers = p.Headers,
                Body = body,
                Port = port,
            };
        }

        private async Task<bool> FillAsync(CancellationToken cancellationToken)
        {
            if (_start < _end)
            {
                return true;
            }

            _start = 0;
            _end = await stream.ReadAsync(_buffer, cancellationToken).ConfigureAwait(false);
            return _end > 0;
        }

        private async Task<byte[]?> ReadExactlyAsync(int count, CancellationToken cancellationToken)
        {
            var body = new byte[count];
            var written = 0;
            if (_end > _start)
            {
                var take = Math.Min(count, _end - _start);
                Array.Copy(_buffer, _start, body, 0, take);
                written = take;
                _start += take;
            }

            while (written < count)
            {
                var read = await stream.ReadAsync(body.AsMemory(written, count - written), cancellationToken).ConfigureAwait(false);
                if (read <= 0)
                {
                    return null;
                }

                written += read;
            }

            return body;
        }

        /// <summary>
        /// Decodes chunked framing as it arrives. Reading to end-of-stream instead would wait for a
        /// connection close the client is entitled not to send, which is what a hanging request is.
        /// </summary>
        private async Task<byte[]?> ReadChunkedBodyAsync(CancellationToken cancellationToken)
        {
            using var all = new MemoryStream();
            while (true)
            {
                var line = await ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line == null)
                {
                    return null;
                }

                var sizeText = line.Split(';')[0].Trim();
                if (!int.TryParse(sizeText, System.Globalization.NumberStyles.HexNumber, null, out var size) || size < 0)
                {
                    return null;
                }

                if (size == 0)
                {
                    // Consume the optional trailer section's terminating blank line.
                    var trailerLines = 0;
                    var trailerBytes = 0;
                    while (true)
                    {
                        var trailer = await ReadLineAsync(cancellationToken).ConfigureAwait(false);
                        if (trailer == null)
                        {
                            return null;
                        }

                        if (trailer.Length == 0)
                        {
                            break;
                        }

                        trailerLines++;
                        trailerBytes += trailer.Length + 2;
                        if (trailerLines > MaxTrailerLines || trailerBytes > MaxHeaderBytes ||
                            RequestParser.ContainsInvalidControlOrLineBreak(trailer))
                        {
                            return null;
                        }
                    }

                    return all.ToArray();
                }

                if (all.Length + size > MaxRequestBodyBytes)
                {
                    return null;
                }

                var chunk = await ReadExactlyAsync(size, cancellationToken).ConfigureAwait(false);
                if (chunk == null)
                {
                    return null;
                }

                all.Write(chunk, 0, chunk.Length);
                var crlf = await ReadLineAsync(cancellationToken).ConfigureAwait(false); // CRLF after the chunk
                if (crlf is not { Length: 0 })
                {
                    return null;
                }
            }
        }

        /// <summary>One strict CRLF-terminated line, bounded by the header cap.</summary>
        private async Task<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            using var line = new MemoryStream();
            while (true)
            {
                if (_start >= _end && !await FillAsync(cancellationToken).ConfigureAwait(false))
                {
                    return null;
                }

                var index = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
                if (index < 0)
                {
                    line.Write(_buffer, _start, _end - _start);
                    _start = _end;
                    if (line.Length > MaxHeaderBytes)
                    {
                        return null;
                    }

                    continue;
                }

                line.Write(_buffer, _start, index - _start);
                _start = index + 1;
                if (line.Length > MaxHeaderBytes + 1 || line.Length == 0)
                {
                    return null;
                }

                var buf = line.GetBuffer();
                var len = (int)line.Length;
                if (buf[len - 1] != (byte)'\r')
                {
                    return null; // reject bare LF
                }

                for (var i = 0; i < len - 1; i++)
                {
                    if (buf[i] == (byte)'\r')
                    {
                        return null; // reject bare CR
                    }
                }

                return Encoding.ASCII.GetString(buf, 0, len - 1);
            }
        }

        private static int IndexOfHeaderEnd(byte[] buffer, int start, int count)
        {
            for (var i = start; i + 3 < start + count; i++)
            {
                if (buffer[i] == (byte)'\r' && buffer[i + 1] == (byte)'\n' &&
                    buffer[i + 2] == (byte)'\r' && buffer[i + 3] == (byte)'\n')
                {
                    return i;
                }
            }

            return -1;
        }
    }

    private sealed class SocketRequestContext(
        ParsedRequest request,
        SocketResponseData response,
        CancellationToken requestAborted) : HttpRequestContext
    {
        public override HttpRequestData Request { get; } = new SocketRequest(request);
        public override HttpResponseData Response { get; } = response;
        public override CancellationToken RequestAborted => requestAborted;

        private sealed class SocketRequest(ParsedRequest parsed) : HttpRequestData
        {
            public override string HttpMethod => parsed.Method;
            public override Uri? Url => parsed.Url;
            public override string? GetHeader(string name) => parsed.Headers.TryGetValue(name, out var value) ? value : null;
            public override string? GetQueryValue(string name) => RequestParser.GetQueryValue(parsed.Target, name);
            public override bool IsLocal => true;
            public override bool HasEntityBody => parsed.HasBody;
            public override long ContentLength64 => parsed.Headers.ContainsKey("transfer-encoding") ? -1 : parsed.Body.Length;
            public override Encoding? ContentEncoding => null;
            public override Stream InputStream { get; } = new MemoryStream(parsed.Body, writable: false);
        }
    }

    /// <summary>Writes the response header block on first output, then body bytes as they arrive.</summary>
    private sealed class SocketResponseData : HttpResponseData
    {
        private readonly Stream _stream;
        private readonly Func<bool> _promoteToSse;
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly WriteThroughStream _outputStream;
        private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(15);
        private readonly Socket _socket;
        private int _status = 200;
        private string? _contentType;
        private Encoding? _encoding;
        private long _contentLength = -1;
        private bool _streaming;
        private volatile bool _headWritten;
        private volatile bool _completed;
        private readonly Dictionary<string, string> _headers = new(StringComparer.OrdinalIgnoreCase);

        public SocketResponseData(Socket socket, Stream stream, Func<bool> promoteToSse)
        {
            _socket = socket;
            _stream = stream;
            _promoteToSse = promoteToSse;
            _outputStream = new WriteThroughStream(this);
        }

        public bool Completed => _completed;
        public override bool HasStarted => _headWritten;

        public override int StatusCode { set => _status = value; }
        public override string? ContentType { set => _contentType = value; }
        public override Encoding? ContentEncoding { set => _encoding = value; }
        public override long ContentLength64 { set => _contentLength = value; }
        public override Stream OutputStream => _outputStream;

        public override void SetHeader(string name, string value)
        {
            if (string.IsNullOrWhiteSpace(name) ||
                RequestParser.ContainsCrLfOrNull(name) ||
                RequestParser.ContainsCrLfOrNull(value))
            {
                throw new ArgumentException("Header name and value must not contain CR, LF, or NUL.");
            }

            _headers[name] = value;
        }

        public override void EnableStreaming()
        {
            TryEnableStreaming();
        }

        internal override bool TryEnableStreaming()
        {
            if (!_promoteToSse())
            {
                return false;
            }
            _streaming = true;
            return true;
        }

        public override async Task CompleteAsync()
        {
            if (_completed) return;
            using var writeCts = new CancellationTokenSource(WriteTimeout);
            await _writeLock.WaitAsync(writeCts.Token).ConfigureAwait(false);
            try
            {
                if (_completed) return;
                await WriteHeadIfNeededLockedAsync(writeCts.Token).ConfigureAwait(false);
                if (_streaming) await _stream.WriteAsync(LastChunk, writeCts.Token).ConfigureAwait(false);
                await _stream.FlushAsync(writeCts.Token).ConfigureAwait(false);
                _completed = true;
                _stream.Dispose();
            }
            finally { _writeLock.Release(); }
        }

        public override void Abort()
        {
            _completed = true;
            try { _socket.Shutdown(SocketShutdown.Both); } catch (Exception) { }
            try { _stream.Dispose(); } catch (Exception) { }
            try { _socket.Close(); } catch (Exception) { }
        }

        internal async Task WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            writeCts.CancelAfter(WriteTimeout);
            var token = writeCts.Token;
            await _writeLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await WriteHeadIfNeededLockedAsync(token).ConfigureAwait(false);
                if (buffer.IsEmpty) return;
                if (_streaming)
                {
                    await _stream.WriteAsync(Encoding.ASCII.GetBytes($"{buffer.Length:x}\r\n"), token).ConfigureAwait(false);
                    await _stream.WriteAsync(buffer, token).ConfigureAwait(false);
                    await _stream.WriteAsync(CrLf, token).ConfigureAwait(false);
                    return;
                }

                await _stream.WriteAsync(buffer, token).ConfigureAwait(false);
            }
            finally { _writeLock.Release(); }
        }

        internal async Task FlushAsync(CancellationToken cancellationToken = default)
        {
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            writeCts.CancelAfter(WriteTimeout);
            var token = writeCts.Token;
            await _writeLock.WaitAsync(token).ConfigureAwait(false);
            try { if (!_completed) await _stream.FlushAsync(token).ConfigureAwait(false); }
            finally { _writeLock.Release(); }
        }

        private async Task WriteHeadIfNeededLockedAsync(CancellationToken cancellationToken)
        {
            if (_headWritten)
            {
                return;
            }

            _headWritten = true;
            var builder = new StringBuilder();
            builder.Append("HTTP/1.1 ").Append(_status).Append(' ').Append(Reason(_status)).Append("\r\n");
            if (!string.IsNullOrEmpty(_contentType))
            {
                builder.Append("Content-Type: ").Append(_contentType).Append("\r\n");
            }

            foreach (var header in _headers)
            {
                if (header.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                builder.Append(header.Key).Append(": ").Append(header.Value).Append("\r\n");
            }

            if (_streaming)
            {
                builder.Append("Transfer-Encoding: chunked\r\n");
            }
            else if (_contentLength >= 0)
            {
                builder.Append("Content-Length: ").Append(_contentLength).Append("\r\n");
            }

            builder.Append("Connection: close\r\n\r\n");
            var bytes = Encoding.ASCII.GetBytes(builder.ToString());
            await _stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        }

        private static string Reason(int status) => status switch
        {
            200 => "OK", 201 => "Created", 204 => "No Content", 304 => "Not Modified",
            400 => "Bad Request", 401 => "Unauthorized", 403 => "Forbidden", 404 => "Not Found",
            405 => "Method Not Allowed", 409 => "Conflict", 413 => "Payload Too Large",
            415 => "Unsupported Media Type", 422 => "Unprocessable Entity",
            500 => "Internal Server Error", 501 => "Not Implemented", 503 => "Service Unavailable",
            _ => "Status",
        };
    }

    /// <summary>Adapts <see cref="HttpResponseData.OutputStream"/> to the chunked/content-length writer.</summary>
    private sealed class WriteThroughStream(SocketResponseData owner) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => owner.FlushAsync().GetAwaiter().GetResult();
        public override Task FlushAsync(CancellationToken cancellationToken) => owner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) =>
            owner.WriteAsync(buffer.AsMemory(offset, count)).GetAwaiter().GetResult();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            new(owner.WriteAsync(buffer, cancellationToken));
        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            await owner.WriteAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
    }
}
