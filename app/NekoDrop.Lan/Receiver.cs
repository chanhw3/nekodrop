// SPDX-License-Identifier: GPL-2.0-only
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace NekoDrop.Lan;

internal sealed record Offer(string Sender, string Address, string[] Names, long Bytes);

internal sealed class Receiver(string folder, Func<Offer, CancellationToken, Task<bool>> approve, Action<string> log)
{
    private const long MaxBytes = 2L << 30;
    private const int MaxFiles = 32;
    private const int MaxJson = 64 * 1024;
    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(2);
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".heic", ".heif", ".avif", ".dng", ".webp", ".gif", ".bmp", ".tif", ".tiff",
        ".mp4", ".mov", ".m4v", ".mkv", ".webm", ".avi", ".mp3", ".m4a", ".aac", ".wav", ".flac", ".ogg",
        ".txt", ".pdf", ".docx", ".xlsx", ".pptx"
    };

    private static bool Printable(string s) => !s.Any(c => char.IsControl(c) ||
        char.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator);

    internal static bool AllowedName(string name)
    {
        // Check Windows rules even when the receiver or tests run on Linux.
        if (name.Length is 0 or > 180 || name[0] == '.' || name.Trim() != name ||
            !Printable(name) || name.IndexOfAny("<>:\"/\\|?*".ToCharArray()) >= 0 ||
            !Extensions.Contains(Path.GetExtension(name))) return false;
        var stem = name[..name.IndexOf('.')].TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") return false;
        return !(stem.Length == 4 && (stem[..3] is "COM" or "LPT") && "0123456789¹²³".Contains(stem[3]));
    }

    private static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    private sealed record Item(string Name, long Size, string? Sha256)
    {
        public string Token { get; } = NewToken();
        public bool Started { get; set; }
    }

    private sealed class Session(IPAddress ip, Dictionary<string, Item> files)
    {
        public readonly string Id = NewToken();
        public readonly Dictionary<string, Item> Files = files;
        public readonly CancellationTokenSource Stop = new(Idle);
        public bool Matches(HttpRequest request) => !Stop.IsCancellationRequested &&
            ip.Equals(request.HttpContext.Connection.RemoteIpAddress) && request.Query["sessionId"] == Id;
    }

    private readonly object gate = new();
    private readonly Queue<long> prompts = new();
    private bool preparing;
    private Session? current;

    public void Map(WebApplication app)
    {
        var api = app.MapGroup("/api/localsend/v2");
        api.MapPost("/prepare-upload", Prepare);
        api.MapPost("/upload", Upload);
        api.MapPost("/cancel", Cancel);
    }

    private static void LimitBody(HttpRequest request, long size)
    {
        if (request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = size;
    }

    private static string? Text(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private async Task<IResult> Prepare(HttpRequest request)
    {
        if (request.HttpContext.Connection.RemoteIpAddress is not { } ip) return Results.StatusCode(403);
        if (request.ContentLength > MaxJson) return Results.StatusCode(413);
        lock (gate)
        {
            if (current?.Stop.IsCancellationRequested == true) EndSession();
            if (preparing || current != null) return Results.Conflict();
            preparing = true;
        }

        try
        {
            LimitBody(request, MaxJson);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(request.HttpContext.RequestAborted);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var doc = await JsonDocument.ParseAsync(request.Body, new() { MaxDepth = 10 }, timeout.Token);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("files", out var entries) ||
                entries.ValueKind != JsonValueKind.Object) return Results.BadRequest();
            var sender = root.TryGetProperty("info", out var info) ? Text(info, "alias") : null;
            if (string.IsNullOrWhiteSpace(sender) || sender.Length > 80 || !Printable(sender)) sender = "LocalSend";

            var files = new Dictionary<string, Item>();
            long total = 0;
            foreach (var entry in entries.EnumerateObject())
            {
                var id = entry.Name;
                var file = entry.Value;
                var name = Text(file, "fileName");
                var hash = Text(file, "sha256");
                if (id.Length is 0 or > 128 || !Printable(id) || (Text(file, "id") ?? id) != id ||
                    name == null || !AllowedName(name) || !file.TryGetProperty("size", out var size) ||
                    size.ValueKind != JsonValueKind.Number || !size.TryGetInt64(out var bytes) || bytes < 0 ||
                    (hash != null && (hash.Length != 64 || !hash.All(char.IsAsciiHexDigit)))) return Results.BadRequest();
                if (files.Count >= MaxFiles || bytes > MaxBytes - total) return Results.StatusCode(413);
                if (!files.TryAdd(id, new(name, bytes, hash))) return Results.BadRequest();
                total += bytes;
            }
            if (files.Count == 0) return Results.BadRequest();

            // Only this prepare request can reach the prompt. Avoid repeated dialogs from a noisy peer.
            var now = Environment.TickCount64;
            while (prompts.TryPeek(out var old) && now - old >= 30_000) prompts.Dequeue();
            if (prompts.Count >= 6) return Results.StatusCode(429);
            prompts.Enqueue(now);
            var offer = new Offer(sender, ip.ToString(), files.Values.Select(f => f.Name).ToArray(), total);
            timeout.CancelAfter(TimeSpan.FromMinutes(1));
            if (!await approve(offer, timeout.Token).WaitAsync(timeout.Token)) return Results.StatusCode(403);
            timeout.Token.ThrowIfCancellationRequested();

            Directory.CreateDirectory(folder);
            var session = new Session(ip, files);
            var tokens = files.ToDictionary(pair => pair.Key, pair => pair.Value.Token);
            lock (gate) current = session;
            return Results.Json(new { sessionId = session.Id, files = tokens });
        }
        catch (JsonException) { return Results.BadRequest(); }
        catch (BadHttpRequestException ex) { return Results.StatusCode(ex.StatusCode); }
        catch (OperationCanceledException) { return Results.StatusCode(408); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log("Cannot open the receiving folder or read the offer.");
            return Results.StatusCode(500);
        }
        finally { lock (gate) preparing = false; }
    }

    // Called under gate. The offer and upload bodies never hold this lock while awaiting I/O.
    private void EndSession()
    {
        current!.Stop.Cancel();
        current.Stop.Dispose();
        current = null;
    }

    private IResult Cancel(HttpRequest request)
    {
        lock (gate)
        {
            if (current?.Matches(request) != true) return Results.StatusCode(403);
            EndSession();
        }
        return Results.Ok();
    }

    private async Task<IResult> Upload(HttpRequest request)
    {
        var id = request.Query["fileId"].ToString();
        Session session;
        Item item;
        CancellationTokenSource upload;
        lock (gate)
        {
            if (current == null || !current.Matches(request) || !current.Files.TryGetValue(id, out var file) ||
                request.Query["token"] != file.Token || file.Started) return Results.StatusCode(403);
            session = current;
            item = file;
            item.Started = true;
            upload = CancellationTokenSource.CreateLinkedTokenSource(session.Stop.Token, request.HttpContext.RequestAborted);
        }

        var temp = Path.Combine(folder, $".{NewToken()}.part");
        var created = false;
        var saved = false;
        try
        {
            if (request.ContentLength is long declared && declared != item.Size) return Results.BadRequest();
            LimitBody(request, item.Size);
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, Options = FileOptions.Asynchronous
            };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var hash = item.Sha256 == null ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var output = new FileStream(temp, options))
            {
                created = true;
                var data = new byte[64 * 1024];
                long remaining = item.Size;
                while (true)
                {
                    upload.CancelAfter(Idle);
                    int count = await request.Body.ReadAsync(data, upload.Token);
                    if (count == 0) break;
                    if (count > remaining) return Results.BadRequest();
                    await output.WriteAsync(data.AsMemory(0, count), upload.Token);
                    remaining -= count;
                    hash?.AppendData(data, 0, count);
                    lock (gate)
                    {
                        if (current != session) return Results.StatusCode(403);
                        session.Stop.CancelAfter(Idle);
                    }
                }
                if (remaining != 0) return Results.BadRequest();
                if (hash != null && !Convert.ToHexString(hash.GetHashAndReset()).Equals(item.Sha256, StringComparison.OrdinalIgnoreCase))
                    return Results.StatusCode(422);
            }
            string name;
            lock (gate)
            {
                upload.Token.ThrowIfCancellationRequested();
                if (current != session) return Results.StatusCode(403);
                name = Commit(temp, item.Name);
                saved = true;
                session.Files.Remove(id);
                if (session.Files.Count == 0) EndSession();
            }
            log($"Saved {name}");
            return Results.Ok();
        }
        catch (OperationCanceledException) { return Results.StatusCode(408); }
        catch (BadHttpRequestException ex) { return Results.StatusCode(ex.StatusCode); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log("Upload interrupted or the file could not be saved.");
            return Results.StatusCode(500);
        }
        finally
        {
            upload.Dispose();
            if (!saved)
            {
                lock (gate) if (current == session) EndSession();
                if (created) File.Delete(temp);
            }
        }
    }

    private string Commit(string temp, string name)
    {
        for (var n = 0; ; n++)
        {
            var candidate = n == 0 ? name : $"{Path.GetFileNameWithoutExtension(name)} ({n}){Path.GetExtension(name)}";
            var destination = Path.Combine(folder, candidate);
            try
            {
                File.Move(temp, destination, overwrite: false);
                return candidate;
            }
            catch (IOException) when (n < 1000 && Path.Exists(destination)) { }
        }
    }
}
