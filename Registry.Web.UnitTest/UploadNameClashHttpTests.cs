using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Data;
using Registry.Web.Services.Managers;
using Registry.Web.Test.Support;
using Shouldly;
using Entry = Registry.Ports.DroneDB.Entry;

namespace Registry.Web.Test;

/// <summary>
/// FR-UPL-03, D-040, AC-023 through HTTP: an upload (<c>POST …/obj</c>, a bundle, the chunked upload) of a name that
/// exists in its folder is refused with 409, the "already exists" message, <c>conflictPath</c> and <c>noRetry</c>,
/// before a byte is stored and again at the commit, unless the form field <c>overwrite=true</c> comes before the
/// file; then the file replaces the entry, in the entry's letter case. That holds for a single file with no
/// <c>overwrite</c> field at all too, and the 409 of a single file names <c>overwrite=true</c>. A repeated upload id
/// answers from its receipt. A chunk commit with <c>expectedHash</c> replaces a file only while it has that content.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~UploadNameClashHttpTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class UploadNameClashHttpTests : IDisposable
{
    private const string Owner = "nameclash-owner";
    private const string Org = "nameclash-org";
    private const string Ds = "nameclash-ds";

    private RegistryWebFactory _factory = null!;
    private HttpClient _client = null!;
    private string _folder = null!;
    private readonly List<EntrySummary> _indexed = [];
    private readonly Dictionary<string, Entry> _entries = [];

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _factory = new RegistryWebFactory();
        // A dataset without visibility metadata is private (native ddb throws on a missing key)
        _factory.DdbWrapper.Setup(d => d.MetaGet(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Throws(new DdbException("Key not found"));
        // The index of the dataset: what a test puts in _indexed, one folder at a time
        _factory.DdbWrapper.Setup(d => d.ListEntrySummaries(It.IsAny<string>(), It.Is<EntryQuery>(q => !q.Recursive)))
            .Returns((string _, EntryQuery q) => _indexed
                .Where(e => string.Equals(Parent(e.Path), q.Path ?? string.Empty, StringComparison.Ordinal)).ToList());
        // The entry of a file a test put in _entries, as the commit reads it
        _factory.DdbWrapper.Setup(d => d.GetEntry(It.IsAny<string>(), It.IsAny<string>()))
            .Returns((string _, string path) => _entries.GetValueOrDefault(path));
        // libddb indexes every file it is given
        _factory.DdbWrapper
            .Setup(d => d.AddWithHints(It.IsAny<string>(), It.IsAny<IReadOnlyList<AddItem>>(), It.IsAny<bool>()))
            .Returns((string ddbPath, IReadOnlyList<AddItem> items, bool _) => new BatchAddResult
            {
                Entries = items.Select(i => new BatchAddedEntry
                {
                    Path = Path.GetRelativePath(ddbPath, i.Path).Replace('\\', '/'),
                    Hash = i.Hint?.Sha256 ?? string.Empty,
                    Size = i.Hint?.Size ?? 0,
                    Type = EntryType.Generic,
                    Status = "added"
                }).ToList()
            });
        // Plain files: nothing to build
        _factory.DdbWrapper.Setup(d => d.GetBuildArtifacts(It.IsAny<string>(), It.IsAny<string[]>()))
            .Returns((string _, string[] paths) => paths
                .Select(p => new EntryBuildArtifacts { Path = p, Exists = true, Hash = "h", Type = EntryType.Generic })
                .ToArray());
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var owner = await _factory.CreateUserAsync(Owner);
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
        var org = Seed.Organization(context, Org, ownerId: owner.Id, isPublic: false);
        var ds = Seed.Dataset(context, org, Ds);
        await context.SaveChangesAsync();

        _folder = scope.ServiceProvider.GetRequiredService<IDdbManager>().Get(Org, ds.InternalRef).DatasetFolderPath;
    }

    [SetUp]
    public void SetUp()
    {
        _indexed.Clear();
        _entries.Clear();
    }

    public void Dispose()
    {
        _client?.Dispose();
        _factory?.Dispose();
    }

    [Test]
    public async Task Upload_OfANameThatExists_Is409WithConflictPath_AndKeepsTheFile()
    {
        Existing("single.txt", "old");

        var (status, body) = await SendAsync("/obj", File("single.txt", "new"));

        status.ShouldBe(HttpStatusCode.Conflict);
        body!["detail"]!.GetValue<string>().ShouldBe(
            "A file or folder named 'single.txt' already exists in this folder. To replace a file, send overwrite=true before its file part");
        body["conflictPath"]!.GetValue<string>().ShouldBe("single.txt");
        body["noRetry"]!.GetValue<bool>().ShouldBeTrue();
        Read("single.txt").ShouldBe("old");
        NoTempFiles();
    }

    // A file cannot hold anything, whether the index lists it or not: an upload below one is refused before a byte is
    // stored, with the reason, and no "replace" is offered
    [TestCase(true)]
    [TestCase(false)]
    public async Task Upload_BelowAFile_Is409WithTheReason_AndStoresNothing(bool indexed)
    {
        var holder = indexed ? "holder-indexed.txt" : "holder-loose.txt";
        Existing(holder, "kept", indexed);

        var (status, body) = await SendAsync("/obj", File(holder + "/inside.txt", "new"));

        status.ShouldBe(HttpStatusCode.Conflict);
        body!["detail"]!.GetValue<string>().ShouldBe($"Cannot place '{holder}/inside.txt': '{holder}' is a file, not a folder");
        body["noRetry"]!.GetValue<bool>().ShouldBeTrue();
        body.AsObject().ContainsKey("conflictPath").ShouldBeFalse();
        Read(holder).ShouldBe("kept");
        NoTempFiles();
    }

    [Test]
    public async Task Upload_WithOverwrite_ReplacesTheFile()
    {
        Existing("replaced.txt", "old");

        var (status, body) = await SendAsync("/obj", File("replaced.txt", "new", overwrite: true));

        status.ShouldBe(HttpStatusCode.Created);
        body!["path"]!.GetValue<string>().ShouldBe("replaced.txt");
        Read("replaced.txt").ShouldBe("new");
    }

    // The save of a script that never sends the field is a request like any other: the name exists, so it is refused,
    // and the answer says how to replace the file
    [Test]
    public async Task Upload_OfOneFileWithoutAnOverwriteField_Is409WithConflictPath_AndKeepsTheFile()
    {
        Existing("report.txt", "first");

        var (status, body) = await SendAsync("/obj", File("report.txt", "second", overwrite: null));

        status.ShouldBe(HttpStatusCode.Conflict);
        body!["detail"]!.GetValue<string>().ShouldContain("overwrite=true");
        body["conflictPath"]!.GetValue<string>().ShouldBe("report.txt");
        body["noRetry"]!.GetValue<bool>().ShouldBeTrue();
        Read("report.txt").ShouldBe("first");
        NoTempFiles();
    }

    [Test]
    public async Task Upload_OfOneFileWithoutAnOverwriteField_ThenWithOverwrite_ReplacesTheFile()
    {
        Existing("report-twice.txt", "first");

        var (refused, _) = await SendAsync("/obj", File("report-twice.txt", "second", overwrite: null));
        var (replaced, body) = await SendAsync("/obj", File("report-twice.txt", "second", overwrite: true));

        refused.ShouldBe(HttpStatusCode.Conflict);
        replaced.ShouldBe(HttpStatusCode.Created);
        body!["path"]!.GetValue<string>().ShouldBe("report-twice.txt");
        Read("report-twice.txt").ShouldBe("second");
        NoTempFiles();
    }

    // The path may come after the file: the name is known only at the commit, which refuses it just the same
    [Test]
    public async Task Upload_WithThePathAfterTheFile_OfANameThatExists_Is409AtTheCommit()
    {
        Existing("late-path.txt", "first");
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes("second"));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Add(file, "file", "late-path.txt");
        content.Add(new StringContent("late-path.txt"), "path");

        var (status, body) = await SendAsync("/obj", content);

        status.ShouldBe(HttpStatusCode.Conflict);
        body!["detail"]!.GetValue<string>().ShouldContain("overwrite=true");
        body["conflictPath"]!.GetValue<string>().ShouldBe("late-path.txt");
        Read("late-path.txt").ShouldBe("first");
        NoTempFiles();
    }

    // A client that repeats the id of a refused upload gets the answer it got
    [Test]
    public async Task Upload_RepeatedUploadIdOfARefusedFile_AnswersTheRefusalFromItsReceipt()
    {
        Existing("receipt-refused.txt", "first");

        var (first, firstBody) = await SendAsync("/obj", File("receipt-refused.txt", "second", overwrite: null),
            uploadId: "clash-refused-0001");
        var (again, body) = await SendAsync("/obj", File("receipt-refused.txt", "second", overwrite: null),
            uploadId: "clash-refused-0001");

        first.ShouldBe(HttpStatusCode.Conflict);
        again.ShouldBe(HttpStatusCode.Conflict);
        body!["detail"]!.GetValue<string>().ShouldBe(firstBody!["detail"]!.GetValue<string>());
        body["conflictPath"]!.GetValue<string>().ShouldBe("receipt-refused.txt");
        Read("receipt-refused.txt").ShouldBe("first");
    }

    [Test]
    public async Task Upload_OfOneFileWithoutAnOverwriteField_AndWithNothingToReplace_IsStored()
    {
        var (status, _) = await SendAsync("/obj", File("legacy-new.txt", "fresh", overwrite: null));

        status.ShouldBe(HttpStatusCode.Created);
        Read("legacy-new.txt").ShouldBe("fresh");
    }

    // The explicit "false" of the current Hub is a request not to replace
    [Test]
    public async Task Upload_OfOneFileWithOverwriteFalse_IsRefused()
    {
        Existing("legacy-kept.txt", "old");

        var (status, _) = await SendAsync("/obj", File("legacy-kept.txt", "new", overwrite: false));

        status.ShouldBe(HttpStatusCode.Conflict);
        Read("legacy-kept.txt").ShouldBe("old");
        NoTempFiles();
    }

    // Only a single file part is the legacy save: a bundle without the field refuses its clashing part, stores
    // nothing of it and leaves no temporary file
    [Test]
    public async Task Bundle_WithoutAnOverwriteField_StillRefusesTheClashingPart()
    {
        Existing("legacy-bundle-a.txt", "old");

        var content = new MultipartFormDataContent();
        AddPart(content, "legacy-bundle-a.txt", "new", overwrite: null);
        AddPart(content, "legacy-bundle-b.txt", "fresh", overwrite: null);

        var (status, body) = await SendAsync("/obj", content);

        status.ShouldBe(HttpStatusCode.OK);
        var results = body!.AsArray();
        results[0]!["status"]!.GetValue<int>().ShouldBe(409);
        results[0]!["conflictPath"]!.GetValue<string>().ShouldBe("legacy-bundle-a.txt");
        results[1]!["status"]!.GetValue<int>().ShouldBe(201);
        Read("legacy-bundle-a.txt").ShouldBe("old");
        Read("legacy-bundle-b.txt").ShouldBe("fresh");
        NoTempFiles();
    }

    [Test]
    public async Task Upload_OfANameThatDiffersOnlyInCase_ClashesAndOverwritesTheExistingCase()
    {
        Existing("Case.txt", "old", indexed: true);

        var (refused, problem) = await SendAsync("/obj", File("case.TXT", "new"));
        refused.ShouldBe(HttpStatusCode.Conflict);
        problem!["conflictPath"]!.GetValue<string>().ShouldBe("Case.txt");

        var (replaced, entry) = await SendAsync("/obj", File("case.TXT", "new", overwrite: true));
        replaced.ShouldBe(HttpStatusCode.Created);
        entry!["path"]!.GetValue<string>().ShouldBe("Case.txt");
        Read("Case.txt").ShouldBe("new");
    }

    [Test]
    public async Task Bundle_WithOneClashingPart_RefusesThatPartOnly()
    {
        Existing("bundle-a.txt", "old");

        var content = new MultipartFormDataContent();
        AddPart(content, "bundle-a.txt", "new");
        AddPart(content, "bundle-b.txt", "fresh");

        var (status, body) = await SendAsync("/obj", content);

        status.ShouldBe(HttpStatusCode.OK);
        var results = body!.AsArray();
        results.Count.ShouldBe(2);
        results[0]!["status"]!.GetValue<int>().ShouldBe(409);
        results[0]!["conflictPath"]!.GetValue<string>().ShouldBe("bundle-a.txt");
        results[0]!["error"]!.GetValue<string>().ShouldBe("A file or folder named 'bundle-a.txt' already exists in this folder");
        results[1]!["status"]!.GetValue<int>().ShouldBe(201);
        Read("bundle-a.txt").ShouldBe("old");
        Read("bundle-b.txt").ShouldBe("fresh");
    }

    // The flag belongs to the file part it precedes: it does not reach the next file of the bundle
    [Test]
    public async Task Bundle_OverwriteOfOnePart_DoesNotReachTheNext()
    {
        Existing("bundle-replaced.txt", "old A");
        Existing("bundle-kept.txt", "old B");

        var content = new MultipartFormDataContent();
        AddPart(content, "bundle-replaced.txt", "new A", overwrite: true);
        AddPart(content, "bundle-kept.txt", "new B");

        var (status, body) = await SendAsync("/obj", content);

        status.ShouldBe(HttpStatusCode.OK);
        var results = body!.AsArray();
        results[0]!["status"]!.GetValue<int>().ShouldBe(201);
        results[1]!["status"]!.GetValue<int>().ShouldBe(409);
        results[1]!["conflictPath"]!.GetValue<string>().ShouldBe("bundle-kept.txt");
        Read("bundle-replaced.txt").ShouldBe("new A");
        Read("bundle-kept.txt").ShouldBe("old B");
    }

    [Test]
    public async Task Chunk_FirstChunkOfANameThatExists_Is409_AndStoresNothing()
    {
        Existing("big-old.bin", "keep");

        var (status, body) = await SendAsync("/obj/chunk", Chunk("clash-first-0001", "big-old.bin"));

        status.ShouldBe(HttpStatusCode.Conflict);
        body!["conflictPath"]!.GetValue<string>().ShouldBe("big-old.bin");
        body["noRetry"]!.GetValue<bool>().ShouldBeTrue();
        Directory.Exists(Path.Combine(ChunkedUploadManager.ChunksRoot(Ddb()), "clash-first-0001")).ShouldBeFalse();
        Read("big-old.bin").ShouldBe("keep");
    }

    [Test]
    public async Task Chunk_ANameWrittenBeforeTheCommit_Is409AtTheCommit()
    {
        var (stored, _) = await SendAsync("/obj/chunk", Chunk("clash-late-0001", "late.bin"));
        stored.ShouldBe(HttpStatusCode.OK);

        Existing("late.bin", "other writer");

        var (status, body) = await SendAsync("/obj/chunk/clash-late-0001/commit", null);

        status.ShouldBe(HttpStatusCode.Conflict);
        body!["conflictPath"]!.GetValue<string>().ShouldBe("late.bin");
        body["noRetry"]!.GetValue<bool>().ShouldBeTrue();
        Read("late.bin").ShouldBe("other writer");
    }

    // The refused commit keeps the chunks: once the user chose Replace, the same commit with overwrite adds them
    [Test]
    public async Task Chunk_ARefusedCommit_IsCommittedWithOverwrite_WithoutSendingTheChunksAgain()
    {
        var (stored, _) = await SendAsync("/obj/chunk", Chunk("clash-recommit-0001", "recommit.bin"));
        stored.ShouldBe(HttpStatusCode.OK);
        Existing("recommit.bin", "other writer");

        var (refused, _) = await SendAsync("/obj/chunk/clash-recommit-0001/commit", new MultipartFormDataContent());
        refused.ShouldBe(HttpStatusCode.Conflict);

        var form = new MultipartFormDataContent { { new StringContent("true"), "overwrite" } };
        var (status, body) = await SendAsync("/obj/chunk/clash-recommit-0001/commit", form);

        status.ShouldBe(HttpStatusCode.Created);
        body!["path"]!.GetValue<string>().ShouldBe("recommit.bin");
        Read("recommit.bin").ShouldBe("abcd");
    }

    [Test]
    public async Task Chunk_WithOverwriteInTheFirstChunk_ReplacesAtTheCommit()
    {
        Existing("chunk-replaced.bin", "old");

        var (stored, _) = await SendAsync("/obj/chunk", Chunk("clash-over-0001", "chunk-replaced.bin", overwrite: true));
        stored.ShouldBe(HttpStatusCode.OK);
        var (status, body) = await SendAsync("/obj/chunk/clash-over-0001/commit", null);

        status.ShouldBe(HttpStatusCode.Created);
        body!["path"]!.GetValue<string>().ShouldBe("chunk-replaced.bin");
        Read("chunk-replaced.bin").ShouldBe("abcd");
    }

    [Test]
    public async Task Upload_RepeatedUploadId_AnswersFromItsReceiptBeforeTheNameRule()
    {
        var (first, _) = await SendAsync("/obj", File("receipt.txt", "once"), uploadId: "clash-receipt-0001");
        first.ShouldBe(HttpStatusCode.Created);

        // The name exists now (this upload wrote it): the same request is answered from its receipt, not refused
        var (again, body) = await SendAsync("/obj", File("receipt.txt", "once"), uploadId: "clash-receipt-0001");

        again.ShouldBe(HttpStatusCode.Created);
        body!["path"]!.GetValue<string>().ShouldBe("receipt.txt");
    }

    [Test]
    public async Task Commit_Repeated_AnswersFromItsReceiptBeforeTheNameRule()
    {
        await SendAsync("/obj/chunk", Chunk("clash-commit-0001", "committed.bin"));
        var (first, _) = await SendAsync("/obj/chunk/clash-commit-0001/commit", null);
        first.ShouldBe(HttpStatusCode.Created);

        var (again, body) = await SendAsync("/obj/chunk/clash-commit-0001/commit", null);

        again.ShouldBe(HttpStatusCode.Created);
        body!["path"]!.GetValue<string>().ShouldBe("committed.bin");
    }

    // The file the client read the hash of holds "old"; "gone" is a file that was deleted meanwhile
    [TestCase("equal", "old", true)]
    [TestCase("no-field", null, true)]
    [TestCase("different", "older", false)]
    [TestCase("empty", "", false)]
    [TestCase("gone", "old", false)]
    public async Task Commit_WithAnExpectedHash_ReplacesOnlyTheFileThatHasIt(string name, string? expected,
        bool replaces)
    {
        var path = $"expected-{name}.bin";
        var gone = name == "gone";
        if (!gone)
            Indexed(path, "old");
        var (stored, _) = await SendAsync("/obj/chunk", Chunk($"expected-{name}-0001", path, overwrite: true));
        stored.ShouldBe(HttpStatusCode.OK);
        var form = new MultipartFormDataContent();
        if (expected != null)
            form.Add(new StringContent(expected.Length == 0 ? expected : Sha256(expected)), "expectedHash");

        var (status, body) = await SendAsync($"/obj/chunk/expected-{name}-0001/commit", form);

        if (replaces)
        {
            status.ShouldBe(HttpStatusCode.Created);
            Read(path).ShouldBe("abcd");
            // The response was lost: the same commit again answers from the receipt, not with the new content's hash
            var again = new MultipartFormDataContent { { new StringContent(Sha256("old")), "expectedHash" } };
            (await SendAsync($"/obj/chunk/expected-{name}-0001/commit", again)).Status.ShouldBe(HttpStatusCode.Created);
            return;
        }

        status.ShouldBe(HttpStatusCode.Conflict);
        body!["hashMismatch"]!.GetValue<bool>().ShouldBeTrue();
        body.AsObject().ContainsKey("currentHash").ShouldBeTrue();
        body["currentHash"]?.GetValue<string>().ShouldBe(gone ? null : Sha256("old"));
        body["noRetry"]!.GetValue<bool>().ShouldBeTrue();
        System.IO.File.Exists(Path.Combine(_folder, path)).ShouldBe(!gone);
        if (!gone)
            Read(path).ShouldBe("old");

        // The chunks stay: the client removes them, or commits them under its own conditions
        using var chunks = await _client.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, $"/orgs/{Org}/ds/{Ds}/obj/chunk/expected-{name}-0001").AsUser(Owner));
        chunks.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    // Only the commit of a chunked upload compares the file it replaces: a client that sends the hash here is told, before
    // its file is written or after it, and the file stays
    [TestCase(true)]
    [TestCase(false)]
    public async Task Upload_WithAnExpectedHash_Is400_AndKeepsTheFile(bool beforeTheFile)
    {
        var path = $"expected-single-{beforeTheFile}.txt";
        Indexed(path, "old");
        var content = new MultipartFormDataContent();
        if (beforeTheFile)
            content.Add(new StringContent(Sha256("old")), "expectedHash");
        AddPart(content, path, "new", overwrite: true);
        if (!beforeTheFile)
            content.Add(new StringContent(Sha256("old")), "expectedHash");

        var (status, body) = await SendAsync("/obj", content);

        status.ShouldBe(HttpStatusCode.BadRequest);
        body!["detail"]!.GetValue<string>().ShouldContain("chunked upload");
        Read(path).ShouldBe("old");
        NoTempFiles();
    }

    // A file on disk and its entry, as the index holds a file that did not change since
    private void Indexed(string path, string text)
    {
        Existing(path, text);
        var local = Path.Combine(_folder, path);
        _entries[path] = new Entry
        {
            Path = path, Hash = Sha256(text), Size = text.Length, Type = EntryType.Generic,
            ModifiedTime = WholeSeconds(System.IO.File.GetLastWriteTimeUtc(local))
        };
    }

    // libddb gives the time of an entry in whole seconds
    private static DateTime WholeSeconds(DateTime time) => new(time.Ticks - time.Ticks % TimeSpan.TicksPerSecond, time.Kind);

    private static string Sha256(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private IDDB Ddb()
    {
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
        var ds = context.Datasets.Single(d => d.Slug == Ds);
        return scope.ServiceProvider.GetRequiredService<IDdbManager>().Get(Org, ds.InternalRef);
    }

    private void Existing(string path, string text, bool indexed = false)
    {
        var local = Path.Combine(_folder, path);
        Directory.CreateDirectory(Path.GetDirectoryName(local)!);
        System.IO.File.WriteAllText(local, text);
        if (indexed)
            _indexed.Add(new EntrySummary { Path = path, Hash = "h", Type = EntryType.Generic });
    }

    private string Read(string path) => System.IO.File.ReadAllText(Path.Combine(_folder, path));

    private void NoTempFiles()
    {
        var uploads = Path.Combine(_folder, IDDB.UploadsFolderName);
        if (!Directory.Exists(uploads)) return;
        Directory.EnumerateFiles(uploads, "*" + Registry.Web.Utilities.DatasetUploads.TempFileExtension,
            SearchOption.TopDirectoryOnly).ShouldBeEmpty();
    }

    private async Task<(HttpStatusCode Status, JsonNode? Body)> SendAsync(string route, HttpContent? content,
        string? uploadId = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/orgs/{Org}/ds/{Ds}{route}") { Content = content }
            .AsUser(Owner);
        if (uploadId != null)
            request.Headers.Add("X-Upload-Id", uploadId);
        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        var trimmed = body.TrimStart();
        return (response.StatusCode, trimmed.StartsWith('{') || trimmed.StartsWith('[') ? JsonNode.Parse(body) : null);
    }

    // overwrite: true or false is sent as the field; null sends none (a client from before the field)
    private static MultipartFormDataContent File(string path, string text, bool? overwrite = false)
    {
        var content = new MultipartFormDataContent();
        AddPart(content, path, text, overwrite);
        return content;
    }

    private static void AddPart(MultipartFormDataContent content, string path, string text, bool? overwrite = false)
    {
        content.Add(new StringContent(path), "path");
        if (overwrite is { } flag)
            content.Add(new StringContent(flag ? "true" : "false"), "overwrite");
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(text));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Add(file, "file", Path.GetFileName(path));
    }

    // One chunk of 4 bytes ("abcd") that is the whole file
    private static MultipartFormDataContent Chunk(string fileId, string path, bool overwrite = false)
    {
        var content = new MultipartFormDataContent
        {
            { new StringContent(fileId), "fileId" },
            { new StringContent("0"), "chunkIndex" },
            { new StringContent("1"), "totalChunks" },
            { new StringContent(4.ToString(CultureInfo.InvariantCulture)), "totalFileSize" },
            { new StringContent("4"), "chunkSize" },
            { new StringContent(path), "path" }
        };
        if (overwrite)
            content.Add(new StringContent("true"), "overwrite");
        var chunk = new ByteArrayContent("abcd"u8.ToArray());
        chunk.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Add(chunk, "chunk", "blob");
        return content;
    }

    private static string Parent(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? string.Empty : path[..slash];
    }
}
