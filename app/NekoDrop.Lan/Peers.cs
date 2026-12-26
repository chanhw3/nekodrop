// SPDX-License-Identifier: GPL-2.0-only
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.StaticFiles;

namespace NekoDrop.Lan;

internal sealed record Peer(string Alias, IPAddress Address, int Port, string Fingerprint);

internal sealed class Peers : IDisposable
{
    private const int Port = 53317;
    private const int Capacity = 128;
    private static readonly IPEndPoint Group = new(IPAddress.Parse("224.0.0.167"), Port);
    private static readonly FileExtensionContentTypeProvider ContentTypes = new();
    private readonly IPAddress local;
    private readonly Func<IPAddress, bool> allow;
    private readonly object info;
    private readonly string ownFingerprint;
    private readonly Action<string> log;
    private readonly X509Certificate2? identity;
    private readonly CancellationTokenSource stop = new();
    private readonly Dictionary<IPAddress, (Peer Peer, long Seen)> peers = new();
    // A manual pin survives discovery expiry, but never crosses network sessions.
    private readonly Dictionary<IPAddress, string> pins = new();
    private Socket? udp;

    public Peers(IPAddress local, Func<IPAddress, bool> allow, object info, string ownFingerprint,
        Action<string> log, X509Certificate2? identity = null)
    {
        this.local = local;
        this.allow = allow;
        this.info = info;
        this.ownFingerprint = ownFingerprint;
        this.log = log;
        this.identity = identity;
    }

    private bool Allowed(IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetwork && !address.Equals(local) && allow(address);

    private static string? Field(JsonElement obj, string key)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(key, out var value)
            || value.ValueKind != JsonValueKind.String) return null;
        // JsonDocument may delay decoding invalid UTF-8 or escaped surrogates until GetString.
        try { return value.GetString(); }
        catch (InvalidOperationException) { return null; }
    }

    // Never use a host, URL, or IP supplied in JSON. Only the actual source address is eligible.
    private Peer? Parse(JsonElement data, IPAddress address)
    {
        if (!Allowed(address) || Field(data, "fingerprint") is not { Length: 64 } fp
            || !fp.All(char.IsAsciiHexDigit) || fp.Equals(ownFingerprint, StringComparison.OrdinalIgnoreCase))
            return null;
        if (data.TryGetProperty("protocol", out _) &&
            !string.Equals(Field(data, "protocol"), "https", StringComparison.OrdinalIgnoreCase))
            return null;
        int port = Port;
        if (data.TryGetProperty("port", out var field) &&
            (field.ValueKind != JsonValueKind.Number || !field.TryGetInt32(out port) || port is < 1 or > 65535))
            return null;
        string alias = new((Field(data, "alias") ?? "").Where(c => !char.IsControl(c)
            && char.GetUnicodeCategory(c) is not (System.Globalization.UnicodeCategory.Format
                or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator))
            .Take(64).ToArray());
        return new Peer(string.IsNullOrWhiteSpace(alias) ? "LocalSend" : alias.Trim(), address, port, fp.ToUpperInvariant());
    }

    private void Expire()
    {
        long now = Environment.TickCount64;
        foreach (var key in peers.Keys)
        {
            // IP and QR pairing must remain usable when multicast is blocked.
            long lifetime = pins.ContainsKey(key) ? 600_000 : 60_000;
            if (now - peers[key].Seen >= lifetime) peers.Remove(key);
        }
    }

    private bool Remember(Peer peer, bool manual)
    {
        lock (peers)
        {
            Expire();
            var ip = peer.Address;
            if (pins.TryGetValue(ip, out string? pin) && pin != peer.Fingerprint) return false;
            if (peers.TryGetValue(ip, out var old))
            {
                if (old.Peer.Fingerprint != peer.Fingerprint || old.Peer.Port != peer.Port) return false;
            }
            else if (peers.Count >= Capacity) return false;
            if (manual)
            {
                if (pin == null && pins.Count >= Capacity) return false;
                pins[ip] = peer.Fingerprint;
            }
            peers[ip] = (peer, Environment.TickCount64);
            return true;
        }
    }

    public void Register(JsonElement data, IPAddress address)
    {
        if (Parse(data, address) is { } peer) Remember(peer, false);
    }

    public Peer[] Snapshot()
    {
        lock (peers)
        {
            Expire();
            return peers.Values.Select(x => x.Peer).OrderBy(p => p.Alias).ToArray();
        }
    }

    public void Start()
    {
        if (udp != null) return;
        ObjectDisposedException.ThrowIf(stop.IsCancellationRequested, this);
        try
        {
            var nic = NetworkInterface.GetAllNetworkInterfaces().Select(n => n.GetIPProperties())
                .FirstOrDefault(p => p.UnicastAddresses.Any(a => a.Address.Equals(local)));
            var index = nic?.GetIPv4Properties()?.Index ?? throw new NetworkInformationException();
            var socket = udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
            socket.Bind(new IPEndPoint(IPAddress.Any, Port));
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(Group.Address, local));
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, local.GetAddressBytes());
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 1);
            socket.MulticastLoopback = false;
            var packet = JsonSerializer.SerializeToNode(info)!.AsObject();
            packet["announce"] = true;
            var announce = JsonSerializer.SerializeToUtf8Bytes(packet);
            packet["announce"] = false;
            var reply = JsonSerializer.SerializeToUtf8Bytes(packet);
            _ = AnnounceAsync(socket, announce, stop.Token);
            _ = ListenAsync(socket, index, reply, stop.Token);
        }
        catch (Exception e) when (e is SocketException or NetworkInformationException)
        {
            udp?.Dispose();
            udp = null;
            log("Multicast unavailable. Connect using the other device's IPv4 address.");
        }
    }

    private async Task AnnounceAsync(Socket socket, byte[] packet, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        try
        {
            do { await socket.SendToAsync(packet, SocketFlags.None, Group, ct).ConfigureAwait(false); }
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        catch (SocketException) { log("Unable to advertise on the selected network. Try manual IP."); }
    }

    private async Task ListenAsync(Socket socket, int index, byte[] reply, CancellationToken ct)
    {
        var buffer = new byte[8192];
        long nextReply = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var msg = await socket.ReceiveMessageFromAsync(buffer, SocketFlags.None,
                        new IPEndPoint(IPAddress.Any, 0), ct).ConfigureAwait(false);
                    if (msg.PacketInformation.Interface != index || msg.SocketFlags.HasFlag(SocketFlags.Truncated)) continue;
                    var from = ((IPEndPoint)msg.RemoteEndPoint).Address;
                    if (!Allowed(from)) continue;
                    using var doc = JsonDocument.Parse(buffer.AsMemory(0, msg.ReceivedBytes));
                    var data = doc.RootElement;
                    if (Parse(data, from) is not { } peer || !Remember(peer, false)) continue;
                    // Use the protocol's non-announcing multicast reply instead of initiating
                    // HTTPS connections to arbitrary endpoints advertised in UDP packets.
                    static bool Flag(JsonElement d, string key) => d.TryGetProperty(key, out var v)
                        && v.ValueKind == JsonValueKind.True;
                    if (Environment.TickCount64 >= nextReply && (Flag(data, "announce") || Flag(data, "announcement")))
                    {
                        nextReply = Environment.TickCount64 + 1000;
                        await socket.SendToAsync(reply, SocketFlags.None, Group, ct).ConfigureAwait(false);
                    }
                }
                catch (JsonException) { }
                catch (SocketException e) when (e.SocketErrorCode == SocketError.MessageSize) { }
            }
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        catch (SocketException) { log("Discovery stopped. Try manual IP or reconnect."); }
    }

    private HttpClient Client(IPAddress address, int port, RemoteCertificateValidationCallback verify)
    {
        if (!Allowed(address)) throw new InvalidOperationException("Select a device on this network.");
        var handler = new SocketsHttpHandler
        {
            UseProxy = false, UseCookies = false, AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(8),
            SslOptions = new SslClientAuthenticationOptions
            {
                AllowTlsResume = false,
                ClientCertificates = identity == null ? null : new X509CertificateCollection { identity },
                // LocalSend may advertise only its own issuer. Always use this session's client identity.
                LocalCertificateSelectionCallback = identity == null ? null : (_, _, _, _, _) => identity,
                CertificateChainPolicy = new X509ChainPolicy { DisableCertificateDownloads = true },
                RemoteCertificateValidationCallback = verify
            },
            ConnectCallback = async (_, ct) =>
            {
                if (!Allowed(address)) throw new IOException("The selected network changed.");
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    socket.Bind(new IPEndPoint(local, 0));
                    await socket.ConnectAsync(new IPEndPoint(address, port), ct).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch { socket.Dispose(); throw; }
            }
        };
        return new HttpClient(handler)
        {
            BaseAddress = new Uri($"https://{address}:{port}/api/localsend/v2/"),
            MaxResponseContentBufferSize = 65536, Timeout = Timeout.InfiniteTimeSpan
        };
    }

    // A fixed content length is needed by peers that cannot consume chunked JSON.
    private static ByteArrayContent Json(object value)
    {
        var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(value));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }

    public async Task ProbeAsync(IPAddress address, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, stop.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        string? previous;
        lock (peers)
        {
            Expire();
            if (!pins.TryGetValue(address, out previous) && peers.TryGetValue(address, out var known))
                previous = known.Peer.Fingerprint;
        }
        // Only a user-entered IP can initiate trust on first use. The register
        // response must claim the identical DER hash presented in this handshake.
        byte[]? pin = previous == null ? null : Convert.FromHexString(previous);
        using var client = Client(address, Port, (_, cert, _, _) =>
        {
            if (cert == null) return false;
            byte[] observed = cert.GetCertHash(HashAlgorithmName.SHA256);
            pin ??= observed;
            return CryptographicOperations.FixedTimeEquals(pin, observed);
        });
        using var request = Json(info);
        using var response = await client.PostAsync("register", request, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false));
        if (pin == null || Parse(doc.RootElement, address) is not { } peer || peer.Port != Port
            || !CryptographicOperations.FixedTimeEquals(pin, Convert.FromHexString(peer.Fingerprint))
            || !Remember(peer, true))
            throw new InvalidDataException("Cannot verify this LocalSend device. Check the address and its fingerprint.");
    }

    private static string QueryValue(JsonElement data, string key) =>
        Field(data, key) is { Length: > 0 and <= 1024 } text && !string.IsNullOrWhiteSpace(text)
            ? Uri.EscapeDataString(text) : throw new InvalidDataException("Invalid LocalSend session or file token.");

    private static string Mime(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".heic" => "image/heic",
        ".heif" => "image/heif",
        ".avif" => "image/avif",
        ".dng" => "image/x-adobe-dng",
        ".webp" => "image/webp",
        ".mov" => "video/quicktime",
        ".mp4" => "video/mp4",
        ".m4v" => "video/x-m4v",
        ".m4a" => "audio/mp4",
        _ => ContentTypes.TryGetContentType(path, out var mime) ? mime : "application/octet-stream"
    };

    public async Task SendAsync(Peer peer, string path, IProgress<long> sentBytes, CancellationToken ct)
    {
        using var transfer = CancellationTokenSource.CreateLinkedTokenSource(ct, stop.Token);
        var pin = Convert.FromHexString(peer.Fingerprint);
        lock (peers)
            if (pins.TryGetValue(peer.Address, out var previous)
                && !CryptographicOperations.FixedTimeEquals(pin, Convert.FromHexString(previous)))
                throw new InvalidDataException("This peer's fingerprint changed.");
        using var client = Client(peer.Address, peer.Port, (_, cert, _, _) => cert != null
            && CryptographicOperations.FixedTimeEquals(pin, cert.GetCertHash(HashAlgorithmName.SHA256)));
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        string id = Guid.NewGuid().ToString("N");
        var meta = new { id, fileName = Path.GetFileName(path), size = file.Length, fileType = Mime(path) };
        using var prepare = Json(new { info, files = new Dictionary<string, object> { [id] = meta } });
        transfer.CancelAfter(TimeSpan.FromMinutes(3));
        using var response = await client.PostAsync("prepare-upload", prepare, transfer.Token).ConfigureAwait(false);
        switch (response.StatusCode)
        {
            case HttpStatusCode.NoContent when meta.size == 0: sentBytes.Report(0); return;
            case HttpStatusCode.OK: break;
            case HttpStatusCode.Forbidden: throw new IOException("Transfer declined.");
            case HttpStatusCode.Unauthorized: throw new IOException("This receiver requires a PIN, which is not supported.");
            case HttpStatusCode.Conflict: throw new IOException("The receiver is busy.");
            default: throw new IOException($"The receiver did not accept the file (HTTP {(int)response.StatusCode}).");
        }
        using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(transfer.Token).ConfigureAwait(false));
        string session = QueryValue(doc.RootElement, "sessionId");
        try
        {
            string token = QueryValue(doc.RootElement.GetProperty("files"), id);
            string url = $"upload?sessionId={session}&fileId={id}&token={token}";
            transfer.CancelAfter(TimeSpan.FromMinutes(2));
            using var body = new Upload(file, meta.size, sentBytes, transfer);
            body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var receipt = await client.PostAsync(url, body, transfer.Token).ConfigureAwait(false);
            receipt.EnsureSuccessStatusCode();
        }
        catch
        {
            try
            {
                using var cancel = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                cancel.CancelAfter(TimeSpan.FromSeconds(3));
                using var ignored = await client.PostAsync($"cancel?sessionId={session}", null, cancel.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException or ObjectDisposedException) { }
            throw;
        }
    }

    private sealed class Upload(FileStream source, long size, IProgress<long> progress, CancellationTokenSource transfer) : HttpContent
    {
        protected override bool TryComputeLength(out long length) { length = size; return true; }
        protected override Task SerializeToStreamAsync(Stream target, TransportContext? context) =>
            SerializeToStreamAsync(target, context, transfer.Token);

        protected override async Task SerializeToStreamAsync(Stream target, TransportContext? context, CancellationToken ct)
        {
            byte[] buffer = new byte[65536];
            long done = 0, last = 0;
            while (done < size)
            {
                int n = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, size - done)), ct)
                    .ConfigureAwait(false);
                if (n == 0) throw new EndOfStreamException("The file changed during transfer.");
                await target.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                done += n;
                if (done == size || Environment.TickCount64 - last >= 100)
                {
                    transfer.CancelAfter(TimeSpan.FromMinutes(2));
                    progress.Report(done);
                    last = Environment.TickCount64;
                }
            }
        }
    }

    public void Dispose()
    {
        if (stop.IsCancellationRequested) return;
        stop.Cancel();
        udp?.Dispose();
        stop.Dispose();
    }
}
