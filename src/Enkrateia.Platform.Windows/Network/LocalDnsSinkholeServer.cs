using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Net;
using System.Net.Sockets;
using Enkrateia.Core.DomainParsing;
using Microsoft.Extensions.Logging;

namespace Enkrateia.Platform.Windows.Network;

/// <summary>
/// High-performance, low-memory local DNS sinkhole server listening on 127.0.0.1:53 (UDP + TCP).
/// Features:
/// - Zero-lock FrozenSet blocking for 195,000+ permanent domains + active session domains.
/// - Essential Allowlist override (config/allowlist-domains.json) taking strict precedence over permanent blocklists.
/// - Thread-safe in-memory TTL response cache (ConcurrentDictionary, TTL clamped 30s–300s) for &lt;1 ms repeat lookups.
/// - Concurrent non-blocking UDP/TCP dispatch with 4096-byte EDNS0 buffers and 1 MB kernel socket buffers.
/// - Fast 1500 ms upstream failover across 1.1.1.1, 8.8.8.8, and original ISP DNS (with TCP fallback on TC=1).
/// </summary>
public sealed class LocalDnsSinkholeServer : IAsyncDisposable
{
    /// <summary>Mozilla Firefox DoH canary domain: returning NXDOMAIN instructs Firefox to disable DoH.</summary>
    public const string FirefoxDohCanaryDomain = "use-application-dns.net";
    public const int Edns0BufferSizeBytes = 4096;
    public const int MinCacheTtlSeconds = 30;
    public const int MaxCacheTtlSeconds = 300;
    public const int UpstreamTimeoutMilliseconds = 3000;
    public const int MaxConcurrentUpstreamForwards = 64;
    private const int MaxCacheEntries = 12_000;

    private static readonly IPEndPoint[] DefaultUpstreamResolvers =
    [
        new IPEndPoint(IPAddress.Parse("1.1.1.1"), 53),
        new IPEndPoint(IPAddress.Parse("8.8.8.8"), 53)
    ];

    private readonly record struct DnsCacheKey(string QueryName, ushort QueryType, ushort QueryClass);
    private readonly record struct DnsCacheEntry(byte[] ResponsePacket, long ExpiresAtTickMs);

    private readonly IPEndPoint _listenEndPoint;
    private readonly bool _enableIpv6Loopback;
    private readonly IReadOnlyList<IPEndPoint> _baseUpstreamResolvers;
    private readonly ILogger? _logger;
    private readonly ConcurrentDictionary<DnsCacheKey, DnsCacheEntry> _responseCache = new();
    private readonly SemaphoreSlim _upstreamConcurrencyGate = new(MaxConcurrentUpstreamForwards, MaxConcurrentUpstreamForwards);

    private volatile IPEndPoint[] _effectiveUpstreamResolvers;
    private volatile FrozenSet<string> _allowlistDomains = FrozenSet<string>.Empty;
    private volatile FrozenSet<string> _permanentBlocked = FrozenSet<string>.Empty;
    private volatile FrozenSet<string> _sessionBlocked = FrozenSet<string>.Empty;
    private volatile bool _blockDohCanaries;

    private Socket? _udpSocket;
    private TcpListener? _tcpListener;
    private Socket? _udpV6Socket;
    private TcpListener? _tcpV6Listener;
    private CancellationTokenSource? _cts;
    private Task? _udpLoopTask;
    private Task? _tcpLoopTask;
    private Task? _udpV6LoopTask;
    private Task? _tcpV6LoopTask;

    private long _blockedQueriesCount;
    private long _forwardedQueriesCount;
    private long _cacheHitsCount;
    private long _cacheMissesCount;

    public LocalDnsSinkholeServer(
        IPEndPoint? listenEndPoint = null,
        IReadOnlyList<IPEndPoint>? upstreamResolvers = null,
        IEnumerable<string>? initialAllowlistDomains = null,
        bool enableIpv6Loopback = true,
        ILogger? logger = null)
    {
        _listenEndPoint = listenEndPoint ?? new IPEndPoint(IPAddress.Loopback, 53);
        _enableIpv6Loopback = enableIpv6Loopback;
        _baseUpstreamResolvers = upstreamResolvers is { Count: > 0 } ? upstreamResolvers : DefaultUpstreamResolvers;
        _effectiveUpstreamResolvers = _baseUpstreamResolvers.ToArray();
        _logger = logger;

        if (initialAllowlistDomains is not null)
        {
            UpdateAllowlistDomains(initialAllowlistDomains);
        }
    }

    public bool IsRunning => _udpSocket is not null && _cts is { IsCancellationRequested: false };
    public bool IsIpv6Running => _udpV6Socket is not null && _cts is { IsCancellationRequested: false };
    public int BoundPort { get; private set; }
    public int BoundIpv6Port { get; private set; }
    public long BlockedQueriesCount => Interlocked.Read(ref _blockedQueriesCount);
    public long ForwardedQueriesCount => Interlocked.Read(ref _forwardedQueriesCount);
    public long CacheHitsCount => Interlocked.Read(ref _cacheHitsCount);
    public long CacheMissesCount => Interlocked.Read(ref _cacheMissesCount);
    public int CacheEntryCount => _responseCache.Count;
    public int AllowlistDomainCount => _allowlistDomains.Count;
    public int PermanentDomainCount => _permanentBlocked.Count;
    public int SessionDomainCount => _sessionBlocked.Count;

    /// <summary>
    /// Updates the essential allowlist (e.g., google.com, gemini.google.com, googleapis.com, github.com)
    /// that ALWAYS takes precedence over stevenblack-permanent.txt.
    /// </summary>
    public void UpdateAllowlistDomains(IEnumerable<string> domains)
    {
        ArgumentNullException.ThrowIfNull(domains);
        _allowlistDomains = domains
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Select(d => d.Trim().TrimEnd('.').ToLowerInvariant())
            .ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        _responseCache.Clear();
    }

    /// <summary>
    /// Appends original ISP/router DNS servers (captured before binding 127.0.0.1) as failover upstreams
    /// after the primary fast upstreams (1.1.1.1, 8.8.8.8).
    /// </summary>
    public void SetFallbackIspUpstreamResolvers(IEnumerable<IPAddress> ispDnsAddresses)
    {
        ArgumentNullException.ThrowIfNull(ispDnsAddresses);

        var merged = new List<IPEndPoint>(_baseUpstreamResolvers);
        var seen = new HashSet<IPAddress>(merged.Select(ep => ep.Address));

        foreach (IPAddress ip in ispDnsAddresses)
        {
            if (ip.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any))
            {
                continue;
            }
            if (seen.Add(ip))
            {
                merged.Add(new IPEndPoint(ip, 53));
            }
        }

        _effectiveUpstreamResolvers = merged.ToArray();
    }

    /// <summary>
    /// Atomically swaps the 24/7 permanent domain set (e.g., 195,000+ domains from stevenblack-permanent.txt)
    /// into a zero-lock FrozenSet.
    /// </summary>
    public void UpdatePermanentDomains(IEnumerable<string> domains)
    {
        ArgumentNullException.ThrowIfNull(domains);
        _permanentBlocked = domains.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        _responseCache.Clear();
    }

    /// <summary>
    /// Atomically swaps the active study-session domain set into a zero-lock FrozenSet.
    /// </summary>
    public void UpdateSessionDomains(IEnumerable<string> domains, bool blockDohCanaries = true)
    {
        ArgumentNullException.ThrowIfNull(domains);
        _sessionBlocked = domains.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        _blockDohCanaries = blockDohCanaries;
        _responseCache.Clear();
    }

    public void ClearSessionDomains()
    {
        _sessionBlocked = FrozenSet<string>.Empty;
        _blockDohCanaries = false;
        _responseCache.Clear();
    }

    public void ClearResponseCache() => _responseCache.Clear();

    /// <summary>
    /// Evicts ONLY expired entries from the in-memory TTL response cache to keep RAM lean without disturbing valid entries.
    /// </summary>
    public int EvictExpiredCacheEntries(long? currentTickMsOverride = null)
    {
        long nowTick = currentTickMsOverride ?? Environment.TickCount64;
        int evicted = 0;

        foreach (KeyValuePair<DnsCacheKey, DnsCacheEntry> kvp in _responseCache)
        {
            if (nowTick >= kvp.Value.ExpiresAtTickMs && _responseCache.TryRemove(kvp.Key, out _))
            {
                evicted++;
            }
        }

        return evicted;
    }

    /// <summary>
    /// Checks exact domain match and parent-domain suffix match in O(labels):
    /// 1. Explicit Session blocklist (when active) blocks session distraction domains.
    /// 2. Essential Allowlist ALWAYS overrides the Permanent blocklist (so StevenBlack entries never break Gemini/Google/GitHub).
    /// 3. Permanent 24/7 blocklist blocks all remaining permanent domains.
    /// </summary>
    public bool IsDomainBlocked(string normalizedQueryName)
    {
        if (string.IsNullOrWhiteSpace(normalizedQueryName))
        {
            return false;
        }

        string candidate = normalizedQueryName.TrimEnd('.');
        if (_blockDohCanaries && string.Equals(candidate, FirefoxDohCanaryDomain, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        FrozenSet<string> allowlist = _allowlistDomains;
        FrozenSet<string> permanent = _permanentBlocked;
        FrozenSet<string> session = _sessionBlocked;
        bool isAllowlisted = DomainSuffixMatcher.IsInDomainSetOrParent(candidate, allowlist);

        string current = candidate;
        while (true)
        {
            if (session.Contains(current))
            {
                return true;
            }

            if (!isAllowlisted && permanent.Contains(current))
            {
                return true;
            }

            int dot = current.IndexOf('.');
            if (dot < 0)
            {
                break;
            }

            string parent = current[(dot + 1)..];
            // Stop once only a single TLD label remains (never match bare 'com' or 'org')
            if (parent.IndexOf('.') < 0)
            {
                break;
            }

            current = parent;
        }

        return false;
    }

    public Task<bool> TryStartAsync(CancellationToken cancellationToken = default)
    {
        if (IsRunning)
        {
            return Task.FromResult(true);
        }

        try
        {
            var udp = new Socket(_listenEndPoint.AddressFamily, SocketType.Dgram, ProtocolType.Udp)
            {
                ReceiveBufferSize = 1_048_576,
                SendBufferSize = 1_048_576
            };

            if (OperatingSystem.IsWindows())
            {
                // Prevent ICMP Port Unreachable (SIO_UDP_CONNRESET) from throwing SocketException on Windows UDP sockets
                const int SioUdpConnReset = -1744830452;
                udp.IOControl(SioUdpConnReset, [0], null);
            }
            udp.Bind(_listenEndPoint);
            int actualPort = ((IPEndPoint)udp.LocalEndPoint!).Port;

            var tcp = new TcpListener(new IPEndPoint(_listenEndPoint.Address, actualPort));
            tcp.Start();

            _udpSocket = udp;
            _tcpListener = tcp;
            BoundPort = actualPort;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            _udpLoopTask = Task.Run(() => RunUdpLoopAsync(udp, _cts.Token), CancellationToken.None);
            _tcpLoopTask = Task.Run(() => RunTcpLoopAsync(tcp, _cts.Token), CancellationToken.None);

            // Optional dual-stack IPv6 loopback listener ([::1]:actualPort) to close IPv6 DNS leaks
            if (_enableIpv6Loopback && Socket.OSSupportsIPv6)
            {
                try
                {
                    var udpV6 = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp)
                    {
                        ReceiveBufferSize = 1_048_576,
                        SendBufferSize = 1_048_576
                    };
                    if (OperatingSystem.IsWindows())
                    {
                        const int SioUdpConnReset = -1744830452;
                        udpV6.IOControl(SioUdpConnReset, [0], null);
                    }
                    udpV6.Bind(new IPEndPoint(IPAddress.IPv6Loopback, actualPort));
                    int actualV6Port = ((IPEndPoint)udpV6.LocalEndPoint!).Port;

                    var tcpV6 = new TcpListener(new IPEndPoint(IPAddress.IPv6Loopback, actualV6Port));
                    tcpV6.Start();

                    _udpV6Socket = udpV6;
                    _tcpV6Listener = tcpV6;
                    BoundIpv6Port = actualV6Port;

                    _udpV6LoopTask = Task.Run(() => RunUdpLoopAsync(udpV6, _cts.Token), CancellationToken.None);
                    _tcpV6LoopTask = Task.Run(() => RunTcpLoopAsync(tcpV6, _cts.Token), CancellationToken.None);
                }
                catch (SocketException ex)
                {
                    _logger?.LogDebug(ex, "IPv6 loopback [::1]:{Port} listener unavailable; IPv4 127.0.0.1 remains active.", actualPort);
                }
            }

            _logger?.LogInformation(
                "Enkrateia Local DNS Sinkhole listening on {Address}:{Port}{Ipv6Note} (UDP+TCP, 4096B EDNS0, TTL cache) with {PermanentCount:N0} permanent and {AllowCount} allowlist domains.",
                _listenEndPoint.Address,
                BoundPort,
                IsIpv6Running ? $" & [::1]:{BoundIpv6Port}" : "",
                _permanentBlocked.Count,
                _allowlistDomains.Count);

            return Task.FromResult(true);
        }
        catch (SocketException ex)
        {
            _logger?.LogWarning(
                ex,
                "Could not bind Local DNS Sinkhole on {EndPoint} (SocketError: {Code}). Falling back to hosts-only mode.",
                _listenEndPoint,
                ex.SocketErrorCode);
            CleanupSockets();
            return Task.FromResult(false);
        }
    }

    private async Task RunUdpLoopAsync(Socket udpSocket, CancellationToken token)
    {
        byte[] receiveBuffer = new byte[Edns0BufferSizeBytes];
        EndPoint anyRemote = udpSocket.AddressFamily == AddressFamily.InterNetworkV6
            ? new IPEndPoint(IPAddress.IPv6Any, 0)
            : new IPEndPoint(IPAddress.Any, 0);

        while (!token.IsCancellationRequested)
        {
            SocketReceiveFromResult received;
            try
            {
                received = await udpSocket.ReceiveFromAsync(receiveBuffer, SocketFlags.None, anyRemote, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                continue;
            }

            if (received.ReceivedBytes <= 0)
            {
                continue;
            }

            byte[] packetCopy = receiveBuffer.AsSpan(0, received.ReceivedBytes).ToArray();
            EndPoint clientEndPoint = received.RemoteEndPoint;

            // Dispatch every incoming UDP query concurrently so the receive loop never blocks on upstream I/O
            _ = Task.Run(async () =>
            {
                try
                {
                    byte[]? reply = await ProcessDnsPacketAsync(packetCopy, preferTcpUpstream: false, token).ConfigureAwait(false);
                    if (reply is not null)
                    {
                        await udpSocket.SendToAsync(reply, SocketFlags.None, clientEndPoint, token).ConfigureAwait(false);
                    }
                }
                catch
                {
                    // Individual packet errors must never crash the DNS listener loop.
                }
            }, CancellationToken.None);
        }
    }

    private async Task RunTcpLoopAsync(TcpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }

            _ = Task.Run(() => HandleTcpClientAsync(client, token), CancellationToken.None);
        }
    }

    private async Task HandleTcpClientAsync(TcpClient client, CancellationToken token)
    {
        using (client)
        {
            client.ReceiveTimeout = 3000;
            client.SendTimeout = 3000;

            await using NetworkStream stream = client.GetStream();
            byte[] lenPrefix = new byte[2];

            if (!await ReadExactAsync(stream, lenPrefix, token).ConfigureAwait(false))
            {
                return;
            }

            ushort msgLen = BinaryPrimitives.ReadUInt16BigEndian(lenPrefix);
            if (msgLen < 12 || msgLen > 16384)
            {
                return;
            }

            byte[] queryPacket = new byte[msgLen];
            if (!await ReadExactAsync(stream, queryPacket, token).ConfigureAwait(false))
            {
                return;
            }

            byte[]? reply = await ProcessDnsPacketAsync(queryPacket, preferTcpUpstream: true, token).ConfigureAwait(false);
            if (reply is null)
            {
                return;
            }

            byte[] framedReply = new byte[2 + reply.Length];
            BinaryPrimitives.WriteUInt16BigEndian(framedReply.AsSpan(0, 2), (ushort)reply.Length);
            reply.CopyTo(framedReply.AsSpan(2));
            await stream.WriteAsync(framedReply, token).ConfigureAwait(false);
        }
    }

    internal async Task<byte[]?> ProcessDnsPacketAsync(
        byte[] requestPacket,
        bool preferTcpUpstream,
        CancellationToken token)
    {
        if (!DnsWirePacket.TryParseQuery(requestPacket, out ParsedDnsQuery parsed))
        {
            return null;
        }

        if (IsDomainBlocked(parsed.QueryName))
        {
            Interlocked.Increment(ref _blockedQueriesCount);
            return DnsWirePacket.BuildBlockedResponse(requestPacket, parsed);
        }

        // Fast path: O(1) in-memory TTL response cache (<1 ms local resolution)
        var cacheKey = new DnsCacheKey(parsed.QueryName, parsed.QueryType, parsed.QueryClass);
        long nowTick = Environment.TickCount64;
        if (_responseCache.TryGetValue(cacheKey, out DnsCacheEntry cached))
        {
            if (nowTick < cached.ExpiresAtTickMs)
            {
                Interlocked.Increment(ref _cacheHitsCount);
                return DnsWirePacket.CloneWithTransactionId(cached.ResponsePacket, parsed.TransactionId);
            }

            _responseCache.TryRemove(cacheKey, out _);
        }

        Interlocked.Increment(ref _cacheMissesCount);
        Interlocked.Increment(ref _forwardedQueriesCount);

        byte[]? upstreamReply = await ForwardToUpstreamAsync(requestPacket, preferTcpUpstream, token).ConfigureAwait(false);
        if (upstreamReply is null)
        {
            return DnsWirePacket.BuildServFailResponse(requestPacket, parsed);
        }

        if (DnsWirePacket.TryExtractCacheableTtlSeconds(upstreamReply, out int ttlSec, MinCacheTtlSeconds, MaxCacheTtlSeconds))
        {
            PruneCacheIfOversized(nowTick);
            _responseCache[cacheKey] = new DnsCacheEntry(
                ResponsePacket: upstreamReply,
                ExpiresAtTickMs: nowTick + (ttlSec * 1000L));
        }

        return upstreamReply;
    }

    private void PruneCacheIfOversized(long nowTick)
    {
        if (_responseCache.Count < MaxCacheEntries)
        {
            return;
        }

        foreach (KeyValuePair<DnsCacheKey, DnsCacheEntry> kvp in _responseCache)
        {
            if (nowTick >= kvp.Value.ExpiresAtTickMs)
            {
                _responseCache.TryRemove(kvp.Key, out _);
            }
        }

        if (_responseCache.Count >= MaxCacheEntries)
        {
            _responseCache.Clear();
        }
    }

    private async Task<byte[]?> ForwardToUpstreamAsync(
        byte[] requestPacket,
        bool useTcp,
        CancellationToken token)
    {
        // Cap concurrent upstream forwards to 64 so bursty apps cannot exhaust ephemeral UDP sockets
        await _upstreamConcurrencyGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            IPEndPoint[] upstreams = _effectiveUpstreamResolvers;
            if (upstreams.Length == 0)
            {
                return null;
            }

            // High-latency 4G resilience: parallel race across upstreams with 3000ms timeout + 1 retry on transient drop
            for (int attempt = 0; attempt < 2; attempt++)
            {
                using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                raceCts.CancelAfter(TimeSpan.FromMilliseconds(UpstreamTimeoutMilliseconds));

                var tasks = upstreams
                    .Select(u => QuerySingleUpstreamAsync(requestPacket, u, useTcp, raceCts.Token))
                    .ToList();

                while (tasks.Count > 0)
                {
                    Task<byte[]?> finished = await Task.WhenAny(tasks).ConfigureAwait(false);
                    tasks.Remove(finished);
                    byte[]? reply = await finished.ConfigureAwait(false);
                    if (reply is not null)
                    {
                        await raceCts.CancelAsync().ConfigureAwait(false);
                        return reply;
                    }
                }

                if (token.IsCancellationRequested)
                {
                    break;
                }
            }

            return null;
        }
        finally
        {
            _upstreamConcurrencyGate.Release();
        }
    }

    private static async Task<byte[]?> QuerySingleUpstreamAsync(
        byte[] requestPacket,
        IPEndPoint upstream,
        bool useTcp,
        CancellationToken ct)
    {
        try
        {
            if (!useTcp)
            {
                byte[]? udpResponse = await ForwardUdpSingleAsync(requestPacket, upstream, ct).ConfigureAwait(false);
                if (udpResponse is { Length: >= 12 })
                {
                    ushort flags = BinaryPrimitives.ReadUInt16BigEndian(udpResponse.AsSpan(2, 2));
                    bool isTruncated = (flags & 0x0200) != 0;
                    int rcode = flags & 0x000F;
                    if (rcode is 2 or 5) return null;
                    if (!isTruncated) return udpResponse;
                }
            }

            byte[]? tcpResponse = await ForwardTcpSingleAsync(requestPacket, upstream, ct).ConfigureAwait(false);
            if (tcpResponse is { Length: >= 12 })
            {
                ushort flags = BinaryPrimitives.ReadUInt16BigEndian(tcpResponse.AsSpan(2, 2));
                int rcode = flags & 0x000F;
                if (rcode is 2 or 5) return null;
                return tcpResponse;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (SocketException)
        {
        }
        catch (IOException)
        {
        }

        return null;
    }

    /// <summary>
    /// Probes upstream DNS resolvers (1.1.1.1, 8.8.8.8, saved ISP DNS) for Self-Heal &amp; Diagnostics.
    /// </summary>
    public async Task<(bool Healthy, string Summary)> ProbeUpstreamResolversAsync(CancellationToken cancellationToken = default)
    {
        // Minimal standard A query for 'cloudflare.com'
        byte[] probeQuery =
        [
            0xAB, 0xCD, 0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x0A, (byte)'c', (byte)'l', (byte)'o', (byte)'u', (byte)'d', (byte)'f', (byte)'l', (byte)'a', (byte)'r', (byte)'e',
            0x03, (byte)'c', (byte)'o', (byte)'m', 0x00, 0x00, 0x01, 0x00, 0x01
        ];

        var sw = System.Diagnostics.Stopwatch.StartNew();
        byte[]? reply = await ForwardToUpstreamAsync(probeQuery, useTcp: false, cancellationToken).ConfigureAwait(false);
        sw.Stop();

        if (reply is { Length: >= 12 })
        {
            return (true, $"Upstream DNS reachable ({sw.ElapsedMilliseconds} ms across {_effectiveUpstreamResolvers.Length} resolver(s))");
        }

        return (false, "Upstream DNS probe timed out across all configured resolvers");
    }

    public async Task<bool> RestartAsync(CancellationToken cancellationToken = default)
    {
        await StopListenersAsync().ConfigureAwait(false);
        _responseCache.Clear();
        return await TryStartAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<byte[]?> ForwardUdpSingleAsync(
        byte[] requestPacket,
        IPEndPoint upstream,
        CancellationToken token)
    {
        using var udpClient = new Socket(upstream.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        await udpClient.ConnectAsync(upstream, token).ConfigureAwait(false);
        await udpClient.SendAsync(requestPacket, SocketFlags.None, token).ConfigureAwait(false);

        byte[] buffer = new byte[Edns0BufferSizeBytes];
        int read = await udpClient.ReceiveAsync(buffer, SocketFlags.None, token).ConfigureAwait(false);
        return read > 0 ? buffer.AsSpan(0, read).ToArray() : null;
    }

    private static async Task<byte[]?> ForwardTcpSingleAsync(
        byte[] requestPacket,
        IPEndPoint upstream,
        CancellationToken token)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(upstream.Address, upstream.Port, token).ConfigureAwait(false);
        await using NetworkStream stream = tcp.GetStream();

        byte[] framed = new byte[2 + requestPacket.Length];
        BinaryPrimitives.WriteUInt16BigEndian(framed.AsSpan(0, 2), (ushort)requestPacket.Length);
        requestPacket.CopyTo(framed.AsSpan(2));

        await stream.WriteAsync(framed, token).ConfigureAwait(false);

        byte[] lenPrefix = new byte[2];
        if (!await ReadExactAsync(stream, lenPrefix, token).ConfigureAwait(false))
        {
            return null;
        }

        ushort replyLen = BinaryPrimitives.ReadUInt16BigEndian(lenPrefix);
        byte[] reply = new byte[replyLen];
        return await ReadExactAsync(stream, reply, token).ConfigureAwait(false) ? reply : null;
    }

    private static async Task<bool> ReadExactAsync(Stream stream, Memory<byte> buffer, CancellationToken token)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer[total..], token).ConfigureAwait(false);
            if (read == 0)
            {
                return false;
            }
            total += read;
        }
        return true;
    }

    private void CleanupSockets()
    {
        try { _udpSocket?.Dispose(); } catch { }
        try { _tcpListener?.Stop(); } catch { }
        try { _udpV6Socket?.Dispose(); } catch { }
        try { _tcpV6Listener?.Stop(); } catch { }
        _udpSocket = null;
        _tcpListener = null;
        _udpV6Socket = null;
        _tcpV6Listener = null;
        BoundPort = 0;
        BoundIpv6Port = 0;
    }

    private async Task StopListenersAsync()
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
        }

        CleanupSockets();

        if (_udpLoopTask is not null) { try { await _udpLoopTask.ConfigureAwait(false); } catch { } }
        if (_tcpLoopTask is not null) { try { await _tcpLoopTask.ConfigureAwait(false); } catch { } }
        if (_udpV6LoopTask is not null) { try { await _udpV6LoopTask.ConfigureAwait(false); } catch { } }
        if (_tcpV6LoopTask is not null) { try { await _tcpV6LoopTask.ConfigureAwait(false); } catch { } }

        _cts?.Dispose();
        _cts = null;
        _udpLoopTask = null;
        _tcpLoopTask = null;
        _udpV6LoopTask = null;
        _tcpV6LoopTask = null;
    }

    public async ValueTask DisposeAsync()
    {
        await StopListenersAsync().ConfigureAwait(false);
        _upstreamConcurrencyGate.Dispose();
    }
}
