// SPDX-License-Identifier: GPL-2.0-only
using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace NekoDrop.Lan;

// A Safari visit supplies only the phone address. The QR route never exposes
// file operations or credentials and cannot grant transfer approval.
internal sealed class Pairing(IPAddress local, Func<IPAddress, bool> allow) : IAsyncDisposable
{
    readonly WebApplication app = LanServer.Listen(local, 0, allow);
    readonly string path = "/" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    readonly TaskCompletionSource<IPAddress> found = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly CancellationTokenSource expiry = new(TimeSpan.FromMinutes(2));
    int consumed;
    public string CheckCode { get; } = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
    public async Task<string> StartAsync(CancellationToken ct)
    {
        app.MapGet(path, (HttpContext ctx) =>
        {
            if (expiry.IsCancellationRequested || Interlocked.Exchange(ref consumed, 1) != 0)
                return Results.StatusCode(410);
            var ip = ctx.Connection.RemoteIpAddress!;
            ctx.Response.OnCompleted(() => { found.TrySetResult(ip); return Task.CompletedTask; });
            ctx.Response.Headers["Content-Security-Policy"] = "default-src 'none'; style-src 'unsafe-inline'; frame-ancestors 'none'; base-uri 'none'";
            ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
            return Results.Content($"""
                <!doctype html><html lang="en"><meta charset="utf-8">
                <meta name="viewport" content="width=device-width,initial-scale=1">
                <title>NekoDrop LAN</title>
                <body style="font:18px/1.6 system-ui;margin:12% 8%;color:#102c47">
                <strong style="color:#00685b">NekoDrop LAN</strong>
                <h1 style="line-height:1.12">Check your PC</h1>
                <p>Match these digits with the Windows screen.</p>
                <strong style="font-size:36px;letter-spacing:4px">{CheckCode}</strong>
                <p>Open <b>LocalSend</b> on this iPhone and keep it open. Then click <b>Connect</b> on the PC.</p>
                <p>This page only shares the local address. Approve files separately in LocalSend.</p></body></html>
                """, "text/html; charset=utf-8");
        });
        await app.StartAsync(ct);
        return app.Urls.Single().TrimEnd('/') + path;
    }
    public async Task<IPAddress> WaitAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, expiry.Token);
        return await found.Task.WaitAsync(timeout.Token);
    }
    public async ValueTask DisposeAsync()
    {
        expiry.Cancel();
        expiry.Dispose();
        await app.DisposeAsync();
    }
}
