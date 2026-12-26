// SPDX-License-Identifier: GPL-2.0-only
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Logging;

namespace NekoDrop.Lan;

internal static class MutualTlsTests
{
    private static X509Certificate2 Certificate(IPAddress address)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={address}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(address);
        request.CertificateExtensions.Add(san.Build());
        var now = DateTimeOffset.UtcNow;
        using var cert = request.CreateSelfSigned(now.AddMinutes(-5), now.AddHours(1));
        var pfx = cert.Export(X509ContentType.Pfx);
        try { return new X509Certificate2(pfx, (string?)null, X509KeyStorageFlags.UserKeySet); }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }

    // Model an independent LocalSend v2 peer requiring a client certificate for every connection.
    public static async Task Run()
    {
        var pc = IPAddress.Loopback;
        var phone = IPAddress.Parse("127.0.0.2");
        using var clientCert = Certificate(pc);
        using var serverCert = Certificate(phone);
        var clientPin = clientCert.GetCertHashString(HashAlgorithmName.SHA256);
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(k => k.Listen(phone, 0, endpoint =>
        {
            endpoint.Protocols = HttpProtocols.Http1;
            endpoint.UseHttps(https =>
            {
                https.ServerCertificate = serverCert;
                https.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
                https.ClientCertificateValidation = (cert, _, _) =>
                    cert.GetCertHashString(HashAlgorithmName.SHA256) == clientPin;
            });
        }));
        await using var app = builder.Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var payload = RandomNumberGenerator.GetBytes(123456);
        const string name = "IMG_001.HEIC";
        var session = Guid.NewGuid().ToString();
        var token = Guid.NewGuid().ToString();
        string? id = null;
        byte[]? received = null;
        app.MapPost("/api/localsend/v2/prepare-upload", async (HttpRequest request) =>
        {
            using var doc = await JsonDocument.ParseAsync(request.Body, cancellationToken: ct);
            var info = doc.RootElement.GetProperty("info");
            var file = doc.RootElement.GetProperty("files").EnumerateObject().Single();
            var connection = request.HttpContext.Connection;
            if (!pc.Equals(connection.RemoteIpAddress) ||
                connection.ClientCertificate?.GetCertHashString(HashAlgorithmName.SHA256) != clientPin ||
                info.GetProperty("fingerprint").GetString() != clientPin ||
                info.GetProperty("protocol").GetString() != "https" ||
                file.Value.GetProperty("id").GetString() != file.Name ||
                file.Value.GetProperty("fileName").GetString() != name ||
                file.Value.GetProperty("fileType").GetString() != "image/heic" ||
                file.Value.GetProperty("size").GetInt64() != payload.Length)
                return Results.BadRequest();
            id = file.Name;
            return Results.Json(new { sessionId = session, files = new Dictionary<string, string> { [id] = token } });
        });
        app.MapPost("/api/localsend/v2/upload", async (HttpRequest request) =>
        {
            if (id == null || request.Query["sessionId"] != session || request.Query["fileId"] != id ||
                request.Query["token"] != token ||
                request.HttpContext.Connection.ClientCertificate?.GetCertHashString(HashAlgorithmName.SHA256) != clientPin)
                return Results.StatusCode(403);
            using var body = new MemoryStream();
            await request.Body.CopyToAsync(body, ct);
            received = body.ToArray();
            return Results.Ok();
        });

        await app.StartAsync(ct);
        var port = new Uri(app.Urls.Single()).Port;
        var peer = new Peer("Mock phone", phone, port, serverCert.GetCertHashString(HashAlgorithmName.SHA256));
        var metadata = new { alias = "Test PC", version = "2.1", protocol = "https", port = 53317, fingerprint = clientPin };
        using var sender = new Peers(pc, ip => ip.Equals(phone), metadata, clientPin, Console.WriteLine, clientCert);
        var dir = Directory.CreateTempSubdirectory("nekodrop-mtls-");
        try
        {
            var file = Path.Combine(dir.FullName, name);
            await File.WriteAllBytesAsync(file, payload, ct);
            await sender.SendAsync(peer, file, new Progress<long>(), ct);
            if (received == null || !payload.SequenceEqual(received))
                throw new InvalidOperationException("mTLS peer did not receive the exact HEIC payload");
            Console.WriteLine("LocalSend mTLS client identity, metadata and upload passed");
        }
        finally
        {
            dir.Delete(recursive: true);
            await app.StopAsync(ct);
        }
    }
}
