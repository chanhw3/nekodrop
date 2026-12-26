// SPDX-License-Identifier: GPL-2.0-only
using NekoDrop.Lan;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

static void Check(bool ok, string error)
{
    if (!ok) throw new Exception(error);
}

AdapterTests.Run();
await MutualTlsTests.Run();
Console.WriteLine("Private LAN boundaries and adapter catalog passed");
string root = Directory.CreateTempSubdirectory("nekodrop-lan-").FullName;
using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
var ct = timeout.Token;
var a = IPAddress.Loopback;
var b = IPAddress.Parse("127.0.0.2");
var pcDir = Path.Combine(root, "pc");
var phoneDir = Path.Combine(root, "phone");
bool approved = false;
int offers = 0;
try
{
    await using var pc = new LanServer(a, IPAddress.IsLoopback, pcDir,
        (_, _) => { offers++; return Task.FromResult(approved); }, Console.WriteLine);
    await using var phone = new LanServer(b, ip => ip.Equals(a), phoneDir,
        (_, _) => Task.FromResult(true), Console.WriteLine);

    await pc.StartAsync(ct);
    await phone.StartAsync(ct);
    using var client = new HttpClient(new HttpClientHandler
    {
        UseProxy = false, AllowAutoRedirect = false,
        ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
            cert?.GetCertHashString(HashAlgorithmName.SHA256) == pc.Fingerprint
    });
    using var browser = new HttpRequestMessage(HttpMethod.Get, new Uri(pc.Address, "/api/localsend/v2/info"));
    browser.Headers.Add("Origin", "https://example.org");
    Check((await client.SendAsync(browser, ct)).StatusCode == HttpStatusCode.Forbidden, "Browser origin admitted");
    await ReceiverTests.Run(pc.Address, client, pcDir, value => approved = value);
    Check(offers == 5, "An invalid offer reached the user");

    await using (var pairing = new Pairing(a, IPAddress.IsLoopback))
    {
        var url = await pairing.StartAsync(ct);
        Check((await client.GetStringAsync(url, ct)).Contains(pairing.CheckCode), "QR check digits missing");
        Check((await pairing.WaitAsync(ct)).Equals(a), "Wrong QR address");
        Check((await client.GetAsync(url, ct)).StatusCode == HttpStatusCode.Gone, "Reused QR code");
        Check((await client.GetAsync(new Uri(new Uri(url), "/api/localsend/v2/info"), ct)).StatusCode ==
            HttpStatusCode.NotFound, "QR endpoint exposed file API");
    }
    await using (var blocked = new Pairing(a, _ => false))
    {
        var url = await blocked.StartAsync(ct);
        Check((await client.GetAsync(url, ct)).StatusCode == HttpStatusCode.Forbidden, "Off-LAN QR accepted");
    }
    Console.WriteLine("One-use QR, origin and address controls passed");

    var insecure = new { alias = "Unencrypted", fingerprint = phone.Fingerprint, protocol = "http" };
    pc.Devices.Register(JsonSerializer.SerializeToElement(insecure), b);
    Check(pc.Devices.Snapshot().Length == 0, "Accepted plaintext discovery");
    await pc.Devices.ProbeAsync(b, ct);
    var toPhone = pc.Devices.Snapshot().Single();
    var toPC = phone.Devices.Snapshot().Single();
    Check(toPhone.Fingerprint == phone.Fingerprint && toPC.Fingerprint == pc.Fingerprint, "Discovery mismatch");

    var payload = RandomNumberGenerator.GetBytes(5 * 1024 * 1024 + 17);
    var name = "相片 01.HEIC";
    var original = Path.Combine(root, name);
    await File.WriteAllBytesAsync(original, payload, ct);
    var sent = new Progress<long>();
    try
    {
        await phone.Devices.SendAsync(toPC with { Fingerprint = new string('F', 64) }, original, sent, ct);
        throw new Exception("Accepted changed certificate");
    }
    catch (HttpRequestException) { }
    Check(offers == 5, "Metadata reached a device with the wrong certificate");
    await pc.Devices.SendAsync(toPhone, original, sent, ct);
    var received = Path.Combine(phoneDir, name);
    Check((await File.ReadAllBytesAsync(received, ct)).SequenceEqual(payload), "Outbound bytes differ");
    await phone.Devices.SendAsync(toPC, received, sent, ct);
    Check((await File.ReadAllBytesAsync(Path.Combine(pcDir, name), ct)).SequenceEqual(payload), "Inbound bytes differ");
    Check(offers == 6, "Missing approval");
    Console.WriteLine("Direct registration, certificate rejection and byte-for-byte HTTPS round trip passed");
}
finally { Directory.Delete(root, recursive: true); }
