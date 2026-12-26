// SPDX-License-Identifier: GPL-2.0-only
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

namespace NekoDrop.Lan;

internal static class ReceiverTests
{
    public static async Task Run(Uri root, HttpClient client, string folder, Action<bool> setApproval)
    {
        var api = new Uri(root, "/api/localsend/v2/");
        var prepare = new Uri(api, "prepare-upload");
        var bytes = "hello"u8.ToArray();
        var digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }
        async Task<JsonElement> Expect(Task<HttpResponseMessage> result, int code)
        {
            using var response = await result;
            Check((int)response.StatusCode == code, $"Receiver expected {code}, got {(int)response.StatusCode}");
            if (code == 200 && response.RequestMessage!.RequestUri == prepare)
                return await response.Content.ReadFromJsonAsync<JsonElement>();
            return default;
        }
        Task<JsonElement> OfferFile(string name, long size, int status) =>
            Expect(client.PostAsJsonAsync(prepare, new
            {
                info = new { alias = "Test phone" },
                files = new { first = new { id = "first", fileName = name, size, sha256 = digest } }
            }), status);
        Uri Endpoint(JsonElement session, string id = "first", bool cancel = false)
        {
            var sid = session.GetProperty("sessionId").GetString();
            if (cancel) return new Uri(api, $"cancel?sessionId={sid}");
            var token = session.GetProperty("files").GetProperty(id).GetString();
            return new Uri(api, $"upload?sessionId={sid}&fileId={id}&token={token}");
        }
        Task<JsonElement> Post(Uri url, byte[] data, int code) =>
            Expect(client.PostAsync(url, new ByteArrayContent(data)), code);

        foreach (var name in new[] { "相片.HEIC", "photo.heif", "IMG_1234.MOV", "demo.txt", "résumé 1.pdf" })
            Check(Receiver.AllowedName(name), $"Rejected supported filename {name}");
        foreach (var name in new[] { "../escape.jpg", @"..\escape.jpg", @"C:\x.txt", "x:ads.txt", "NUL.txt",
            "COM¹.jpg", "lpt2 .report.pdf", "report\u202egpj.exe", "line\nbreak.png", "photo.jpg.lnk",
            "input.cmd", "input.ps1", "hidden.url", "invoice.pdf.exe", ".txt", "invalid.txt " })
            Check(!Receiver.AllowedName(name), $"Allowed invalid filename {name}");

        Directory.CreateDirectory(folder);
        var testName = $"test-{Guid.NewGuid():N}.txt";
        var path = Path.Combine(folder, testName);
        setApproval(false);
        await OfferFile("../escape.jpg", 1, 400);
        await OfferFile("file.bat", 1, 400);
        await OfferFile(testName, -1, 400);
        await OfferFile(testName, (2L << 30) + 1, 413);
        await OfferFile(testName, 5, 403);
        Check(!File.Exists(path), "Declined offer wrote a file");

        setApproval(true);
        var cancelled = await OfferFile(testName, 5, 200);
        await OfferFile(testName, 5, 409);
        await Post(Endpoint(cancelled, cancel: true), [], 200);
        await Post(Endpoint(cancelled), bytes, 403);
        var corrupt = await OfferFile(testName, 5, 200);
        await Post(Endpoint(corrupt), "other"u8.ToArray(), 422);
        var incomplete = await OfferFile(testName, 5, 200);
        await Post(Endpoint(incomplete), bytes[..2], 400);
        Check(!File.Exists(path) && !Directory.EnumerateFiles(folder, "*.part").Any(), "Rejected files left on disk");

        await File.WriteAllTextAsync(path, "keep this");
        var session = await Expect(client.PostAsJsonAsync(prepare, new
        {
            info = new { alias = "Test phone" },
            files = new
            {
                first = new { fileName = testName, size = bytes.Length, sha256 = digest },
                second = new { fileName = testName, size = 1 }
            }
        }), 200);
        var url = Endpoint(session);
        await Post(new Uri(url.AbsoluteUri + "wrong"), bytes, 403);
        await Post(url, bytes, 200);
        await Post(url, bytes, 403);
        await Post(Endpoint(session, "second"), [42], 200);
        await Post(Endpoint(session, "second"), [42], 403);
        string Stem(int n) => Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(testName)} ({n}).txt");
        Check(await File.ReadAllTextAsync(path) == "keep this", "Original file overwritten");
        Check((await File.ReadAllBytesAsync(Stem(1))).SequenceEqual(bytes), "First received file incorrect");
        Check((await File.ReadAllBytesAsync(Stem(2))).SequenceEqual(new byte[] { 42 }), "Second received file incorrect");
        Check(!Directory.EnumerateFiles(folder, "*.part").Any(), "Successful upload left temporary files");
        Console.WriteLine("LocalSend receiver checks passed");
    }
}
