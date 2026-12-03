using Moq;
using SyncClipboard.Core.Exceptions;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.RemoteServer.Adapter.WebDavServer;
using SyncClipboard.Core.Utilities.Web;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Shared.Models;
using SyncClipboard.Shared.Profiles;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace SyncClipboard.Test.Client.History;

[TestClass]
public class WebDavHistoryTests
{
    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Token => TestContext.CancellationTokenSource.Token;

    [TestMethod]
    public async Task TwoDevicesUpload100RecordsWithoutSharedIndexOrLostHistory()
    {
        using var dav = new MemoryDav();
        using var clientA = new TestDav(dav);
        using var clientB = new TestDav(dav);
        var a = new WebDavHistoryStore(() => clientA);
        var b = new WebDavHistoryStore(() => clientB);
        await Task.WhenAll(UploadRange(a, 0), UploadRange(b, 50));
        // Read through a third, cold cache to prove the records exist remotely.
        var reader = new WebDavHistoryStore(() => clientA);
        var first = (await reader.GetHistoryAsync(token: Token)).ToArray();
        var second = (await reader.GetHistoryAsync(page: 2, token: Token)).ToArray();
        Assert.AreEqual(50, first.Length);
        Assert.AreEqual(50, second.Length);
        Assert.AreEqual(100, first.Concat(second).Select(r => r.Hash).Distinct().Count());
        Assert.AreEqual(0, (await reader.GetHistoryAsync(page: 3, token: Token)).Count());
        Assert.AreEqual(100, dav.Paths.Count(p => p.EndsWith(".json", StringComparison.Ordinal)));
        Assert.IsTrue(dav.Paths.All(p => p.StartsWith("/history-v1/records/", StringComparison.Ordinal)));
        Assert.AreEqual(0, dav.Overwrites, "Independent events must never overwrite another device's files.");
    }

    private async Task UploadRange(WebDavHistoryStore store, int offset)
    {
        for (var i = 0; i < 50; i++)
        {
            await store.UploadHistoryAsync(Record(offset + i), null, cancellationToken: Token);
        }
    }

    [TestMethod]
    public async Task StarPinDeleteAndOfflineStaleUploadPreserveTombstone()
    {
        using var dav = new MemoryDav();
        using var client = new TestDav(dav);
        var store = new WebDavHistoryStore(() => client);
        var original = Record(1);
        var uploaded = await store.UploadHistoryAsync(original, null, cancellationToken: Token);
        await store.UpdateHistoryAsync(ProfileType.Text, "1", new()
        {
            Starred = true,
            Pinned = true,
            Version = uploaded.Version + 1,
            LastModified = DateTimeOffset.UtcNow
        }, Token);
        var starred = (await store.GetHistoryAsync(starred: true, token: Token)).Single();
        Assert.IsTrue(starred.Pinned);
        await store.UpdateHistoryAsync(ProfileType.Text, "1", new()
        {
            IsDelete = true,
            Version = starred.Version + 1,
            LastModified = DateTimeOffset.UtcNow
        }, Token);
        var tombstone = (await store.GetHistoryAsync(token: Token)).Single();
        Assert.IsTrue(tombstone.IsDeleted);
        await Assert.ThrowsExactlyAsync<RemoteHistoryConflictException>(
            () => store.UploadHistoryAsync(original, null, cancellationToken: Token));
        Assert.IsTrue((await store.GetHistoryByProfileIdAsync("Text-1", Token))!.IsDeleted);
        original.LastAccessed = tombstone.LastModified.AddSeconds(1);
        original.LastModified = original.LastAccessed;
        var restored = await store.UploadHistoryAsync(original, null, cancellationToken: Token);
        Assert.IsFalse(restored.IsDeleted);
        Assert.IsTrue(restored.Version > tombstone.Version);
    }

    [TestMethod]
    public async Task SimultaneousEditsConvergeAndDeletionWinsEqualRevision()
    {
        using var dav = new MemoryDav();
        using var ca = new TestDav(dav);
        using var cb = new TestDav(dav);
        var a = new WebDavHistoryStore(() => ca);
        var b = new WebDavHistoryStore(() => cb);
        var record = await a.UploadHistoryAsync(Record(1), null, cancellationToken: Token);
        var modified = DateTimeOffset.UtcNow;
        await Task.WhenAll(
            a.UpdateHistoryAsync(ProfileType.Text, "1", new() { IsDelete = true, Version = record.Version + 1, LastModified = modified }, Token),
            b.UpdateHistoryAsync(ProfileType.Text, "1", new() { Starred = true, Version = record.Version + 1, LastModified = modified }, Token));
        var fromA = (await a.GetHistorySnapshotAsync(Token)).Single();
        var fromB = (await b.GetHistorySnapshotAsync(Token)).Single();
        Assert.IsTrue(fromA.IsDeleted);
        Assert.IsTrue(fromB.IsDeleted);
        Assert.AreEqual(fromA.Version, fromB.Version);
        Assert.AreEqual(0, dav.Overwrites);
    }

    [TestMethod]
    public async Task AttachmentRoundTripChecksHashAndSurvivesLegacyFileCleanup()
    {
        using var dav = new MemoryDav();
        using var client = new TestDav(dav);
        var store = new WebDavHistoryStore(() => client);
        var path = Path.GetTempFileName();
        var destination = Path.GetTempFileName();
        try
        {
            var bytes = Encoding.UTF8.GetBytes("binary attachment \0 图片");
            await File.WriteAllBytesAsync(path, bytes, Token);
            var hash = Convert.ToHexString(SHA256.HashData(bytes));
            var dto = Record(1);
            dto.Type = ProfileType.Image;
            dto.HasData = true;
            await store.UploadHistoryAsync(dto, new FileHashInfo(path, hash), cancellationToken: Token);
            Assert.IsTrue(dav.Paths.Contains("/history-v1/data/" + hash));
            Assert.IsFalse(dav.Paths.Any(p => p.StartsWith("/file/", StringComparison.Ordinal)));
            Assert.AreEqual(hash, await store.DownloadHistoryDataAsync("Image-1", destination, cancellationToken: Token));
            CollectionAssert.AreEqual(bytes, await File.ReadAllBytesAsync(destination, Token));
            dav.CorruptData = true;
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                store.DownloadHistoryDataAsync("Image-1", destination, cancellationToken: Token));
        }
        finally
        {
            File.Delete(path);
            File.Delete(destination);
        }
    }

    [TestMethod]
    public async Task FailedAttachmentPutNeverPublishesHistoryRecord()
    {
        using var dav = new MemoryDav { FailDataPut = true };
        using var client = new TestDav(dav);
        var store = new WebDavHistoryStore(() => client);
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, "image", Token);
            var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path, Token)));
            var dto = Record(1);
            dto.Type = ProfileType.Image;
            dto.HasData = true;
            await Assert.ThrowsExactlyAsync<HttpRequestException>(() =>
                store.UploadHistoryAsync(dto, new FileHashInfo(path, hash), cancellationToken: Token));
            Assert.AreEqual(0, (await store.GetHistoryAsync(token: Token)).Count());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task PartialEventReadsAreRetriedAndPermanentCorruptionIsNeverMerged()
    {
        using var dav = new MemoryDav { PartialReads = 1 };
        using var client = new TestDav(dav);
        var store = new WebDavHistoryStore(() => client);
        await store.UploadHistoryAsync(Record(1), null, cancellationToken: Token);
        Assert.AreEqual(1, (await store.GetHistorySnapshotAsync(Token)).Count);
        dav.CorruptEvents = true;
        var reader = new WebDavHistoryStore(() => client);
        Assert.IsEmpty(await reader.GetHistorySnapshotAsync(Token));
        Assert.AreEqual(0, dav.Overwrites);
    }

    [TestMethod]
    public async Task UnreadableEventsDoNotBlockOtherRecordsOrUploads()
    {
        using var dav = new MemoryDav();
        using var client = new TestDav(dav);
        var store = new WebDavHistoryStore(() => client);
        await store.UploadHistoryAsync(Record(1), null, cancellationToken: Token);
        PublishRaw(dav, """{"schemaVersion":2,"record":{"hash":"2","type":"Text","text":"newer schema"}}""");
        PublishRaw(dav, """{"schemaVersion":1,"record":{"hash":"3","type":"Video","text":"unknown type"}}""");
        PublishRaw(dav, """{"schemaVersion":1,"record":{"hash":"4","type":"Text"}}""", hashedBody: "other bytes");
        var reader = new WebDavHistoryStore(() => client);
        Assert.AreEqual("1", (await reader.GetHistorySnapshotAsync(Token)).Single().Hash);
        await reader.UploadHistoryAsync(Record(5), null, cancellationToken: Token);
        string[] expected = ["1", "5"];
        CollectionAssert.AreEquivalent(expected, (await reader.GetHistorySnapshotAsync(Token)).Select(r => r.Hash).ToArray());
    }

    [TestMethod]
    public async Task EventsRemovedFromTheServerAreNotKeptAliveByTheCache()
    {
        using var dav = new MemoryDav();
        using var client = new TestDav(dav);
        var store = new WebDavHistoryStore(() => client);
        await store.UploadHistoryAsync(Record(1), null, cancellationToken: Token);
        await store.UploadHistoryAsync(Record(2), null, cancellationToken: Token);
        Assert.HasCount(2, await store.GetHistorySnapshotAsync(Token));

        dav.RemoveEvents(text => text.Contains("\"hash\":\"2\"", StringComparison.Ordinal));
        Assert.AreEqual("1", (await store.GetHistorySnapshotAsync(Token)).Single().Hash);
        // A record missing remotely must really be uploaded again instead of being answered from the cache.
        await store.UploadHistoryAsync(Record(2), null, cancellationToken: Token);
        Assert.HasCount(2, await new WebDavHistoryStore(() => client).GetHistorySnapshotAsync(Token));

        dav.RemoveDirectory("/history-v1");
        await store.UploadHistoryAsync(Record(3), null, cancellationToken: Token);
        Assert.AreEqual("3", (await store.GetHistorySnapshotAsync(Token)).Single().Hash);
    }

    [TestMethod]
    public async Task MissingAccountFolderIsAnErrorRatherThanAnEmptyHistory()
    {
        using var dav = new MemoryDav();
        using var client = new TestDav(dav, "https://dav.test/clipboard/");
        var store = new WebDavHistoryStore(() => client);
        var error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => store.GetHistorySnapshotAsync(Token));
        Assert.AreEqual(HttpStatusCode.NotFound, error.StatusCode);

        // An existing account folder without history-v1 is a legitimately empty history.
        dav.AddDirectory("/clipboard");
        Assert.IsEmpty(await store.GetHistorySnapshotAsync(Token));
    }

    [TestMethod]
    public async Task DeletionWritesNoTextAndRestoreUploadsTheCompleteRecord()
    {
        using var dav = new MemoryDav();
        using var client = new TestDav(dav);
        var store = new WebDavHistoryStore(() => client);
        var original = Record(1);
        var uploaded = await store.UploadHistoryAsync(original, null, cancellationToken: Token);
        await store.UpdateHistoryAsync(ProfileType.Text, "1", new()
        {
            IsDelete = true,
            Version = uploaded.Version + 1,
            LastModified = DateTimeOffset.UtcNow
        }, Token);
        var tombstone = (await store.GetHistorySnapshotAsync(Token)).Single();
        Assert.IsTrue(tombstone.IsDeleted);
        Assert.AreEqual(1, dav.EventTexts.Count(text => text.Contains(original.Text, StringComparison.Ordinal)));

        // The tombstone cannot supply the text, so restoring requires a complete upload.
        var restoredAt = tombstone.LastModified.AddSeconds(1);
        await Assert.ThrowsExactlyAsync<RemoteHistoryNotFoundException>(() => store.UpdateHistoryAsync(
            ProfileType.Text, "1", new()
            {
                IsDelete = false,
                Version = tombstone.Version + 1,
                LastAccessed = restoredAt,
                LastModified = restoredAt
            }, Token));
        original.LastAccessed = restoredAt;
        original.LastModified = restoredAt;
        Assert.IsFalse((await store.UploadHistoryAsync(original, null, cancellationToken: Token)).IsDeleted);
        var cold = new WebDavHistoryStore(() => client);
        Assert.AreEqual(original.Text, (await cold.GetHistorySnapshotAsync(Token)).Single().Text);
    }

    [TestMethod]
    public async Task InterruptedUploadStaysUnpublishedAndDoesNotBlockLaterHistory()
    {
        using var dav = new MemoryDav { InterruptEventPut = true };
        using var client = new TestDav(dav);
        var store = new WebDavHistoryStore(() => client);
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() =>
            store.UploadHistoryAsync(Record(1), null, cancellationToken: Token));
        Assert.AreEqual(0, (await store.GetHistorySnapshotAsync(Token)).Count);
        dav.InterruptEventPut = false;
        await store.UploadHistoryAsync(Record(2), null, cancellationToken: Token);
        Assert.AreEqual("2", (await store.GetHistorySnapshotAsync(Token)).Single().Hash);
    }

    [TestMethod]
    public async Task TimeAndTypeFiltersUseTheSelectedSortField()
    {
        using var dav = new MemoryDav();
        using var client = new TestDav(dav);
        var store = new WebDavHistoryStore(() => client);
        var record = Record(1);
        record.CreateTime = DateTimeOffset.UtcNow.AddDays(-2);
        record.LastAccessed = DateTimeOffset.UtcNow;
        await store.UploadHistoryAsync(record, null, cancellationToken: Token);
        var boundary = DateTimeOffset.UtcNow.AddDays(-1);
        Assert.AreEqual(0, (await store.GetHistoryAsync(after: boundary, token: Token)).Count());
        Assert.AreEqual(1, (await store.GetHistoryAsync(after: boundary, sortByLastAccessed: true, token: Token)).Count());
        Assert.AreEqual(0, (await store.GetHistoryAsync(types: ProfileTypeFilter.Image, token: Token)).Count());
    }

    [TestMethod]
    public async Task RemoteRetentionPropagatesDeletionAndPreservesStarredAndPinnedRecords()
    {
        using var dav = new MemoryDav();
        using var client = new TestDav(dav);
        var limits = new WebDavConfig { MaxHistoryCount = 2, HistoryRetentionMinutes = 60 };
        var store = new WebDavHistoryStore(() => client, () => limits);
        var starred = Record(1);
        starred.Starred = true;
        starred.LastAccessed = DateTimeOffset.UtcNow.AddDays(-2);
        var pinned = Record(2);
        pinned.Pinned = true;
        pinned.LastAccessed = DateTimeOffset.UtcNow.AddDays(-2);
        var expired = Record(3);
        expired.LastAccessed = DateTimeOffset.UtcNow.AddDays(-1);
        foreach (var record in new[] { starred, pinned, expired, Record(4) })
        {
            await store.UploadHistoryAsync(record, null, cancellationToken: Token);
        }
        var snapshot = await store.GetHistorySnapshotAsync(Token);
        CollectionAssert.AreEquivalent(new[] { "1", "2" }, snapshot.Where(r => !r.IsDeleted).Select(r => r.Hash).ToArray());
        Assert.IsTrue(snapshot.Single(r => r.Hash == "3").IsDeleted);
        Assert.IsTrue(snapshot.Single(r => r.Hash == "4").IsDeleted);
        // Expiry tombstones must not write the content again.
        Assert.AreEqual(1, dav.EventTexts.Count(text => text.Contains("text 3", StringComparison.Ordinal)));
        Assert.AreEqual(1, dav.EventTexts.Count(text => text.Contains("text 4", StringComparison.Ordinal)));
        var cold = new WebDavHistoryStore(() => client, () => limits);
        Assert.AreEqual(2, (await cold.GetHistorySnapshotAsync(Token)).Count(r => !r.IsDeleted));
        Assert.AreEqual(0, dav.Overwrites);
    }

    [TestMethod]
    public async Task TagsAndTitlesSyncAndDeletionDoesNotStoreThem()
    {
        using var dav = new MemoryDav();
        using var client = new TestDav(dav);
        var store = new WebDavHistoryStore(() => client);
        Assert.IsTrue(await store.SupportsHistoryTagsAsync(Token));
        Assert.IsTrue(await store.SupportsHistoryTitleAsync(Token));
        var record = Record(1);
        record.Tags = [" work ", "work", "alpha"];
        record.Title = " uploaded title ";
        var uploaded = await store.UploadHistoryAsync(record, null, cancellationToken: Token);
        var cold = (await new WebDavHistoryStore(() => client).GetHistorySnapshotAsync(Token)).Single();
        string[] normalizedTags = ["alpha", "work"];
        CollectionAssert.AreEqual(normalizedTags, cold.Tags);
        Assert.AreEqual("uploaded title", cold.Title);

        var saved = await store.UpdateHistoryAsync(ProfileType.Text, "1", new()
        {
            Tags = ["private-tag"],
            Title = "secret title",
            Version = uploaded.Version + 1,
            LastModified = DateTimeOffset.UtcNow
        }, Token);
        string[] updatedTags = ["private-tag"];
        CollectionAssert.AreEqual(updatedTags, saved!.Tags);
        Assert.AreEqual("secret title", saved.Title);

        // Null tags and title leave the stored values unchanged.
        await store.UpdateHistoryAsync(ProfileType.Text, "1", new()
        {
            Starred = true,
            Version = saved.Version + 1,
            LastModified = DateTimeOffset.UtcNow
        }, Token);
        var starred = (await new WebDavHistoryStore(() => client).GetHistorySnapshotAsync(Token)).Single();
        Assert.IsTrue(starred.Starred);
        Assert.AreEqual("secret title", starred.Title);
        CollectionAssert.AreEqual(updatedTags, starred.Tags);

        await store.UpdateHistoryAsync(ProfileType.Text, "1", new()
        {
            IsDelete = true,
            Version = starred.Version + 1,
            LastModified = DateTimeOffset.UtcNow
        }, Token);
        var tombstone = (await store.GetHistorySnapshotAsync(Token)).Single();
        Assert.IsTrue(tombstone.IsDeleted);
        Assert.IsNull(tombstone.Title);
        Assert.IsNull(tombstone.Tags);
        Assert.IsFalse(dav.EventTexts.Any(text => text.Contains("\"isDeleted\":true", StringComparison.Ordinal)
            && (text.Contains("secret title", StringComparison.Ordinal) || text.Contains("private-tag", StringComparison.Ordinal))));
    }

    [TestMethod]
    public async Task EqualVersionUpdateWinsOverTheEventItReplaces()
    {
        using var dav = new MemoryDav();
        using var client = new TestDav(dav);
        // An event from an older client without tags, named to sort after any later event with equal metadata.
        var modified = DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O");
        PublishRaw(dav, $$$"""{"schemaVersion":1,"record":{"hash":"1","type":"Text","text":"text 1","version":3,"createTime":"{{{modified}}}","lastModified":"{{{modified}}}","lastAccessed":"{{{modified}}}"}}""",
            id: new string('f', 32));
        var store = new WebDavHistoryStore(() => client);
        // A client backfilling tags sends the version it already has.
        var saved = await store.UpdateHistoryAsync(ProfileType.Text, "1", new()
        {
            Tags = ["work"],
            Version = 3,
            LastModified = DateTimeOffset.Parse(modified)
        }, Token);
        Assert.AreEqual(4, saved!.Version);
        string[] expected = ["work"];
        CollectionAssert.AreEqual(expected, (await new WebDavHistoryStore(() => client).GetHistorySnapshotAsync(Token)).Single().Tags);
    }

    [TestMethod]
    [TestCategory("WebDavIntegration")]
    public async Task RealWebDav100RecordsAndAttachmentRoundTripInTemporaryCollection()
    {
        var url = Environment.GetEnvironmentVariable("SYNC_CLIPBOARD_WEBDAV_TEST_URL");
        if (string.IsNullOrEmpty(url))
        {
            Assert.Inconclusive("Set SYNC_CLIPBOARD_WEBDAV_TEST_URL, _USER and _PASSWORD for the opt-in integration test.");
            return;
        }
        var credential = new SyncClipboard.Core.Models.WebDavCredential
        {
            Url = url,
            Username = Environment.GetEnvironmentVariable("SYNC_CLIPBOARD_WEBDAV_TEST_USER") ?? "",
            Password = Environment.GetEnvironmentVariable("SYNC_CLIPBOARD_WEBDAV_TEST_PASSWORD") ?? ""
        };
        var config = Mock.Of<IAppConfig>(c => c.AppStringId == "SyncClipboardHistoryTest/" && c.AppVersion == "1.0");
        using var root = new WebDav(credential, config);
        var folder = "syncclipboard-history-test-" + Guid.NewGuid().ToString("N");
        await root.CreateDirectory(folder, Token);
        var path = Path.GetTempFileName();
        var destination = Path.GetTempFileName();
        try
        {
            credential = credential with { Url = url.TrimEnd('/') + "/" + folder + "/" };
            using var clientA = new WebDav(credential, config);
            using var clientB = new WebDav(credential, config);
            var a = new WebDavHistoryStore(() => clientA);
            var b = new WebDavHistoryStore(() => clientB);
            await Task.WhenAll(UploadRange(a, 0), UploadRange(b, 50));
            var coldReader = new WebDavHistoryStore(() => clientB);
            var snapshot = await coldReader.GetHistorySnapshotAsync(Token);
            Assert.AreEqual(100, snapshot.Count);
            Assert.AreEqual(100, snapshot.Select(r => r.Hash).Distinct().Count());
            var first = snapshot.Single(r => r.Hash == "1");
            await a.UpdateHistoryAsync(ProfileType.Text, "1", new()
            {
                Starred = true,
                Pinned = true,
                Version = first.Version + 1,
                LastModified = DateTimeOffset.UtcNow
            }, Token);
            var updated = await b.GetHistoryByProfileIdAsync("Text-1", Token);
            Assert.IsTrue(updated!.Starred && updated.Pinned);
            await a.UpdateHistoryAsync(ProfileType.Text, "1", new()
            {
                IsDelete = true,
                Version = updated.Version + 1,
                LastModified = DateTimeOffset.UtcNow
            }, Token);
            Assert.IsTrue((await b.GetHistoryByProfileIdAsync("Text-1", Token))!.IsDeleted);
            var bytes = Encoding.UTF8.GetBytes("SyncClipboard WebDAV history integration fixture 图片\0");
            await File.WriteAllBytesAsync(path, bytes, Token);
            var hash = Convert.ToHexString(SHA256.HashData(bytes));
            var image = Record(100);
            image.Type = ProfileType.Image;
            image.HasData = true;
            await a.UploadHistoryAsync(image, new FileHashInfo(path, hash), cancellationToken: Token);
            Assert.AreEqual(hash, await b.DownloadHistoryDataAsync("Image-100", destination, cancellationToken: Token));
            CollectionAssert.AreEqual(bytes, await File.ReadAllBytesAsync(destination, Token));
        }
        finally
        {
            File.Delete(path);
            File.Delete(destination);
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await root.DirectoryDelete(folder, cleanup.Token);
        }
    }

    private static HistoryRecordDto Record(int number) => new()
    {
        Type = ProfileType.Text,
        Hash = number.ToString(),
        Text = "text " + number,
        CreateTime = DateTimeOffset.UtcNow.AddMinutes(-number),
        LastAccessed = DateTimeOffset.UtcNow.AddMinutes(-number)
    };

    // Publishes bytes directly, as another client version or a damaged server could.
    private static void PublishRaw(MemoryDav dav, string body, string? hashedBody = null, string? id = null)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(hashedBody ?? body)));
        dav.AddDirectory("/history-v1");
        dav.AddDirectory("/history-v1/records");
        dav.Write($"/history-v1/records/{id ?? Guid.NewGuid().ToString("N")}-{hash}.json", Encoding.UTF8.GetBytes(body));
    }

    private sealed class TestDav(MemoryDav handler, string baseAddress = "https://dav.test/") : WebDavBase
    {
        protected override IAppConfig AppConfig { get; } = Mock.Of<IAppConfig>();
        protected override string User => "test";
        protected override string Token => "test";
        protected override string BaseAddress => baseAddress;
        protected override bool TrustInsecureCertificate => false;
        protected override HttpClient CreateHttpClient() => new(handler, disposeHandler: false) { BaseAddress = new Uri(BaseAddress) };
    }

    // Deliberately supplies no ETag or conditional update support.
    private sealed class MemoryDav : HttpMessageHandler
    {
        private const string RecordFolder = "/history-v1/records/";
        private readonly Dictionary<string, byte[]> _files = [];
        // The configured account folder ("") exists, as SyncClipboard's legacy files require.
        private readonly HashSet<string> _directories = [""];
        private readonly object _gate = new();
        public bool FailDataPut { get; set; }
        public bool CorruptData { get; set; }
        public bool CorruptEvents { get; set; }
        public bool InterruptEventPut { get; set; }
        public int PartialReads { get; set; }
        public int Overwrites { get; private set; }
        public string[] Paths { get { lock (_gate) { return _files.Keys.ToArray(); } } }

        public string[] EventTexts
        {
            get
            {
                lock (_gate)
                {
                    return _files.Where(f => f.Key.StartsWith(RecordFolder, StringComparison.Ordinal))
                        .Select(f => Encoding.UTF8.GetString(f.Value)).ToArray();
                }
            }
        }

        public void AddDirectory(string folder)
        {
            lock (_gate)
            {
                _directories.Add(folder);
            }
        }

        public void Write(string path, byte[] bytes)
        {
            lock (_gate)
            {
                _files[path] = bytes;
            }
        }

        public void RemoveEvents(Func<string, bool> matchText)
        {
            lock (_gate)
            {
                foreach (var path in _files.Where(f => f.Key.StartsWith(RecordFolder, StringComparison.Ordinal)
                    && matchText(Encoding.UTF8.GetString(f.Value))).Select(f => f.Key).ToArray())
                {
                    _files.Remove(path);
                }
            }
        }

        public void RemoveDirectory(string folder)
        {
            lock (_gate)
            {
                _directories.RemoveWhere(d => d == folder || d.StartsWith(folder + "/", StringComparison.Ordinal));
                foreach (var path in _files.Keys.Where(p => p.StartsWith(folder + "/", StringComparison.Ordinal)).ToArray())
                {
                    _files.Remove(path);
                }
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsByteArrayAsync(token);
            await Task.Yield();
            lock (_gate)
            {
                var path = request.RequestUri!.AbsolutePath;
                var folder = path.TrimEnd('/');
                if (request.Method.Method == "MKCOL")
                {
                    return Response(_directories.Add(folder) ? HttpStatusCode.Created : HttpStatusCode.Forbidden);
                }
                if (request.Method.Method == "PROPFIND")
                {
                    if (!_directories.Contains(folder))
                    {
                        return Response(HttpStatusCode.NotFound);
                    }
                    XNamespace d = "DAV:";
                    var hrefs = _files.Keys.Where(p => p.StartsWith(folder + "/", StringComparison.Ordinal))
                        .Select(p => new XElement(d + "response", new XElement(d + "href", p),
                            new XElement(d + "propstat", new XElement(d + "prop", new XElement(d + "resourcetype")))));
                    var xml = new XElement(d + "multistatus", hrefs).ToString();
                    return new(HttpStatusCode.MultiStatus) { Content = new StringContent(xml) };
                }
                if (request.Method == HttpMethod.Put)
                {
                    if (InterruptEventPut && path.EndsWith(".pending", StringComparison.Ordinal))
                    {
                        _files[path] = body![..(body.Length / 2)];
                        return Response(HttpStatusCode.InternalServerError);
                    }
                    if (FailDataPut && path.StartsWith("/history-v1/data/", StringComparison.Ordinal))
                    {
                        return Response(HttpStatusCode.InsufficientStorage);
                    }
                    if (_files.ContainsKey(path))
                    {
                        Overwrites++;
                    }
                    _files[path] = body!;
                    return Response(HttpStatusCode.Created);
                }
                if (request.Method.Method == "MOVE")
                {
                    var destination = new Uri(request.Headers.GetValues("Destination").Single()).AbsolutePath;
                    Assert.AreEqual("F", request.Headers.GetValues("Overwrite").Single());
                    if (!_files.TryGetValue(path, out var bytes))
                    {
                        return Response(HttpStatusCode.NotFound);
                    }
                    if (!_files.TryAdd(destination, bytes))
                    {
                        return Response(HttpStatusCode.PreconditionFailed);
                    }
                    _files.Remove(path);
                    return Response(HttpStatusCode.Created);
                }
                if (request.Method == HttpMethod.Get)
                {
                    if (!_files.TryGetValue(path, out var bytes))
                    {
                        return Response(HttpStatusCode.NotFound);
                    }
                    var isEvent = path.StartsWith("/history-v1/records/", StringComparison.Ordinal);
                    if (isEvent && (CorruptEvents || PartialReads > 0))
                    {
                        PartialReads = Math.Max(0, PartialReads - 1);
                        bytes = bytes[..(bytes.Length / 2)];
                    }
                    if (!isEvent && CorruptData)
                    {
                        bytes = [0, 1, 2];
                    }
                    return new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
                }
                throw new InvalidOperationException("Unexpected request " + request.Method);
            }
        }

        private static HttpResponseMessage Response(HttpStatusCode status) => new(status);
    }
}
