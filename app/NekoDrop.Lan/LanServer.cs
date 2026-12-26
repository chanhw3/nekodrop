// SPDX-License-Identifier: GPL-2.0-only
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;

namespace NekoDrop.Lan;

// Use an explicit listen address. Do not load URLs, certificates or middleware
// from appsettings files in the directory where a downloaded EXE is launched.
internal sealed class LanServer : IAsyncDisposable
{
    public const int Port = 53317;
    readonly WebApplication app;
    readonly X509Certificate2 identity;
    public Peers Devices { get; }
    public string Fingerprint { get; }
    public string Name { get; }
    public Uri Address => new(app.Urls.Single());

    static X509Certificate2 NewIdentity(IPAddress ip)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=NekoDrop LAN", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(ip);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        var now = DateTimeOffset.UtcNow;
        using var cert = request.CreateSelfSigned(now.AddMinutes(-10), now.AddDays(7));
        // Windows Schannel needs a named key handle. A temporary user key is
        // removed on disposal. Never install a root or add trust to Windows.
        byte[] pfx = cert.Export(X509ContentType.Pfx);
        try { return new X509Certificate2(pfx, (string?)null, X509KeyStorageFlags.UserKeySet); }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }

    internal static WebApplication Listen(IPAddress ip, int port, Func<IPAddress, bool> allow,
        X509Certificate2? certificate = null)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(LanServer).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory
        });
        builder.Logging.ClearProviders(); // request URLs may contain transfer tokens
        builder.WebHost.UseKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxConcurrentConnections = 32;
            k.Limits.MaxRequestBodySize = 65536;
            k.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            k.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(20);
            k.Listen(ip, port, listener =>
            {
                listener.Protocols = HttpProtocols.Http1;
                if (certificate != null) listener.UseHttps(certificate);
            });
        });
        builder.Services.AddRouting();
        var server = builder.Build();
        server.Use(async (context, next) =>
        {
            if (context.Connection.RemoteIpAddress is not { } remote || !allow(remote)
                || context.Request.Headers.ContainsKey("Origin"))
            {
                context.Response.StatusCode = 403;
                return;
            }
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            await next();
        });
        return server;
    }

    public LanServer(IPAddress local, Func<IPAddress, bool> allow, string folder,
        Func<Offer, CancellationToken, Task<bool>> approve, Action<string> log, int port = Port)
    {
        identity = NewIdentity(local);
        Fingerprint = identity.GetCertHashString(HashAlgorithmName.SHA256);
        Name = "NekoDrop " + Fingerprint[..4];
        object info = new
        {
            alias = Name, version = "2.1", deviceModel = "Windows", deviceType = "desktop",
            fingerprint = Fingerprint, download = false, port, protocol = "https"
        };
        Devices = new Peers(local, allow, info, Fingerprint, log, identity);
        app = Listen(local, port, allow, identity);
        app.MapGet("/api/localsend/v2/info", () => Results.Json(info));
        app.MapPost("/api/localsend/v2/register", async (HttpContext ctx) =>
        {
            try
            {
                using var data = await JsonDocument.ParseAsync(ctx.Request.Body,
                    new JsonDocumentOptions { MaxDepth = 8 }, ctx.RequestAborted);
                if (data.RootElement.ValueKind != JsonValueKind.Object) return Results.BadRequest();
                Devices.Register(data.RootElement, ctx.Connection.RemoteIpAddress!);
                return Results.Json(info);
            }
            catch (JsonException) { return Results.BadRequest(); }
        });
        new Receiver(folder, approve, log).Map(app);
    }

    public async Task StartAsync(CancellationToken ct) => await app.StartAsync(ct);

    public async ValueTask DisposeAsync()
    {
        Devices.Dispose();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await app.StopAsync(timeout.Token); }
        finally
        {
            await app.DisposeAsync();
            identity.Dispose();
        }
    }
}
