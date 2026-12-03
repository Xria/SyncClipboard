using SyncClipboard.Core.Exceptions;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Utilities.Web;
using SyncClipboard.Server.Core.Models;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SyncClipboard.Core.RemoteServer.Adapter.WebDavServer;

// Immutable, content-verified events avoid shared-index lost updates on DAV servers whose
// If-Match/PUT implementation is not atomic. The filename contains a GUID and the body hash.
// Attachments live outside file/, which legacy clients may delete on every clipboard push.
internal sealed class WebDavHistoryStore(
    Func<WebDavBase> getClient, Func<WebDavConfig>? getConfig = null, ILogger? logger = null)
    : IHistorySyncServer, IHistorySnapshotServer
{
    internal const string Root = "history-v1";
    internal const string RecordRoot = Root + "/records";
    private const string DataRoot = Root + "/data";
    private const string LogTag = "WebDavHistory";
    // A rejected event is re-checked after this delay instead of on every poll.
    private static readonly TimeSpan RejectedEventRetryDelay = TimeSpan.FromMinutes(5);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly SemaphoreSlim _readGate = new(1, 1);
    private readonly Dictionary<string, Entry> _events = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _rejectedEvents = new(StringComparer.Ordinal);
    private WebDavBase? _cachedClient;

    public bool RequiresHistoryPolling => true;
    public Task<bool> SupportsHistoryTagsAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
    public Task<bool> SupportsHistoryTitleAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
    public event Action<HistoryRecordDto>? HistoryChanged { add { } remove { } }

    internal sealed class Entry
    {
        public int SchemaVersion { get; set; } = 1;
        public HistoryRecordDto Record { get; set; } = new();
        public string? DataHash { get; set; }
    }

    private static string Id(HistoryRecordDto record) => Profile.GetProfileId(record.Type, record.Hash.ToUpperInvariant());

    private static bool IsEventName(string name) => name.Length == 102 && name.EndsWith(".json", StringComparison.Ordinal)
        && Guid.TryParseExact(name[..32], "N", out _) && name[32] == '-'
        && Utility.IsValidSHA256(name.Substring(33, 64));

    private async Task<Entry> ReadEntryAsync(WebDavBase client, string name, CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            var text = await client.GetText(RecordRoot + "/" + name, token);
            var actual = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
            if (string.Equals(actual, name.Substring(33, 64), StringComparison.OrdinalIgnoreCase))
            {
                var entry = JsonSerializer.Deserialize<Entry>(text, JsonOptions);
                if (entry is null || entry.SchemaVersion != 1 || entry.Record is null
                    || string.IsNullOrWhiteSpace(entry.Record.Hash)
                    || entry.Record.Type is ProfileType.None or ProfileType.Unknown
                    || (entry.DataHash is not null && !Utility.IsValidSHA256(entry.DataHash))
                    || (entry.Record.HasData && entry.DataHash is null))
                {
                    throw new InvalidDataException("Invalid or unsupported WebDAV history event.");
                }
                return entry;
            }
            // A GET may see a PUT still in progress. Never cache or merge unverified bytes.
            if (attempt >= 8)
            {
                throw new InvalidDataException("WebDAV history event SHA-256 mismatch; refusing to merge it.");
            }
            await Task.Delay(TimeSpan.FromMilliseconds(250), token);
        }
    }

    private async Task<List<Entry>> ReadLatestAsync(CancellationToken token)
    {
        await _readGate.WaitAsync(token);
        try
        {
            var client = getClient();
            if (!ReferenceEquals(client, _cachedClient))
            {
                _events.Clear();
                _rejectedEvents.Clear();
                _cachedClient = client;
            }
            List<WebDavNode> nodes;
            try
            {
                nodes = await client.GetFolderSubList(RecordRoot + "/", token);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // Only an existing account folder without history means "no remote history yet". A missing
                // folder (wrong path, storage not mounted) must not make every synced record look deleted.
                if (!await client.DirectoryExist("./", token))
                {
                    throw new HttpRequestException(
                        "The WebDAV folder was not found; remote history is unavailable.", ex, HttpStatusCode.NotFound);
                }
                nodes = [];
            }
            var listed = nodes.Where(n => !n.IsFolder && IsEventName(n.Name))
                .Select(n => n.Name).ToHashSet(StringComparer.Ordinal);
            // The listing is authoritative: forget events that were removed remotely.
            RemoveUnlisted(_events, listed);
            RemoveUnlisted(_rejectedEvents, listed);
            var now = DateTimeOffset.UtcNow;
            foreach (var name in listed.Where(name => !_events.ContainsKey(name)))
            {
                if (_rejectedEvents.TryGetValue(name, out var retryAt) && now < retryAt)
                {
                    continue;
                }
                await LoadEventAsync(client, name, now, token);
            }
            // A deterministic total order makes all devices converge even when offline edits
            // have equal versions/timestamps. A deletion wins a simultaneous stale edit.
            return _events.GroupBy(e => Id(e.Value.Record))
                .Select(g => g.OrderByDescending(e => e.Value.Record.Version)
                    .ThenByDescending(e => e.Value.Record.IsDeleted)
                    .ThenByDescending(e => e.Value.Record.LastModified)
                    .ThenByDescending(e => e.Key, StringComparer.Ordinal).First().Value).ToList();
        }
        finally
        {
            _readGate.Release();
        }
    }

    private async Task LoadEventAsync(WebDavBase client, string name, DateTimeOffset now, CancellationToken token)
    {
        try
        {
            _events.Add(name, await ReadEntryAsync(client, name, token));
            _rejectedEvents.Remove(name);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            // Unverified or unsupported (e.g. newer schema) events are never merged, but one of them
            // must not stop every other record from synchronizing.
            _rejectedEvents[name] = now + RejectedEventRetryDelay;
            logger?.Write(LogTag, $"Skipped WebDAV history event {name}: {ex.Message}");
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // Removed after the listing; the next listing decides whether it still exists.
        }
    }

    private static void RemoveUnlisted<T>(Dictionary<string, T> cache, HashSet<string> listed)
    {
        foreach (var name in cache.Keys.Where(name => !listed.Contains(name)).ToArray())
        {
            cache.Remove(name);
        }
    }

    public async Task<HistoryRecordDto?> GetHistoryByProfileIdAsync(string profileId, CancellationToken cancellationToken = default)
    {
        var records = await ReadLatestAsync(cancellationToken);
        var record = records.FirstOrDefault(e => string.Equals(Id(e.Record), profileId, StringComparison.OrdinalIgnoreCase))?.Record;
        return record is null ? null : Copy(record);
    }

    public async Task<IReadOnlyList<HistoryRecordDto>> GetHistorySnapshotAsync(CancellationToken token = default)
    {
        await _writeGate.WaitAsync(token);
        try
        {
            var entries = await ReadLatestAsync(token);
            var config = getConfig?.Invoke() ?? new WebDavConfig();
            var active = entries.Where(e => !e.Record.IsDeleted).ToArray();
            var unprotected = active.Where(e => !e.Record.Starred && !e.Record.Pinned).ToArray();
            var now = DateTimeOffset.UtcNow;
            var expired = unprotected.Where(e => config.HistoryRetentionMinutes != 0
                && (now - e.Record.LastAccessed).TotalMinutes >= config.HistoryRetentionMinutes).ToHashSet();
            if (config.MaxHistoryCount != 0)
            {
                var excess = Math.Max(0, (long)active.Length - expired.Count - config.MaxHistoryCount);
                foreach (var entry in unprotected.Except(expired)
                    .OrderBy(e => e.Record.LastAccessed > e.Record.LastModified ? e.Record.LastAccessed : e.Record.LastModified)
                    .Take((int)Math.Min(excess, int.MaxValue)))
                {
                    expired.Add(entry);
                }
            }
            foreach (var entry in expired)
            {
                var deleted = Copy(entry.Record);
                RemoveContent(deleted);
                deleted.IsDeleted = true;
                deleted.Version = checked(deleted.Version + 1);
                deleted.LastModified = now;
                await AppendAsync(new Entry { Record = deleted, DataHash = entry.DataHash }, token);
            }
            if (expired.Count != 0)
            {
                entries = await ReadLatestAsync(token);
            }
            return entries.Select(e => Copy(e.Record)).ToArray();
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<IEnumerable<HistoryRecordDto>> GetHistoryAsync(
        int page = 1, DateTimeOffset? before = null, DateTimeOffset? after = null, DateTimeOffset? modifiedAfter = null,
        ProfileTypeFilter types = ProfileTypeFilter.All, string? searchText = null, bool? starred = null,
        bool sortByLastAccessed = false, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        var records = (await ReadLatestAsync(token)).Select(e => e.Record).Where(r =>
            ((int)types & (1 << (int)r.Type)) != 0
            && (!before.HasValue || (sortByLastAccessed ? r.LastAccessed : r.CreateTime) < before)
            && (!after.HasValue || (sortByLastAccessed ? r.LastAccessed : r.CreateTime) >= after)
            && (!modifiedAfter.HasValue || r.LastModified >= modifiedAfter)
            && (!starred.HasValue || r.Starred == starred)
            && (string.IsNullOrEmpty(searchText) || r.Text.Contains(searchText, StringComparison.OrdinalIgnoreCase)));
        // Include tombstones so offline devices learn deletions instead of resurrecting records.
        return records.OrderByDescending(r => sortByLastAccessed ? r.LastAccessed : r.CreateTime)
            .ThenBy(Id, StringComparer.Ordinal).Skip(checked((page - 1) * 50)).Take(50).Select(Copy).ToArray();
    }

    public async Task<HistoryRecordDto> UploadHistoryAsync(
        HistoryRecordDto dto, FileHashInfo? file, IProgress<HttpDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(dto.Hash) || dto.Type is ProfileType.None or ProfileType.Unknown)
        {
            throw new InvalidDataException("Invalid history identity.");
        }
        if (dto.HasData && file is null)
        {
            throw new InvalidDataException("History attachment is missing.");
        }
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            var previous = (await ReadLatestAsync(cancellationToken)).FirstOrDefault(e => Id(e.Record) == Id(dto));
            if (previous is not null)
            {
                if (!previous.Record.IsDeleted)
                {
                    return Copy(previous.Record);
                }
                if (dto.LastAccessed <= previous.Record.LastModified)
                {
                    throw Conflict(previous.Record);
                }
            }
            var client = getClient();
            await client.EnsureDirectory(Root, cancellationToken);
            await client.EnsureDirectory(RecordRoot, cancellationToken);
            if (file is not null)
            {
                await client.EnsureDirectory(DataRoot, cancellationToken);
                // Keep the source read-locked until the exact verified bytes have been uploaded.
                using var source = File.OpenRead(file.Path);
                var actual = Convert.ToHexString(await SHA256.HashDataAsync(source, cancellationToken));
                if (!string.Equals(actual, file.Hash, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("History attachment SHA-256 mismatch.");
                }
                await client.PutHistoryFile(DataPath(actual), file.Path, progress, cancellationToken);
            }
            var record = Copy(dto);
            record.Hash = record.Hash.ToUpperInvariant();
            record.Tags = record.Tags is null ? null : HistoryTags.Normalize(record.Tags);
            record.Title = HistoryTitles.Normalize(record.Title);
            record.Version = Math.Max(dto.Version, (previous?.Record.Version ?? 0) + 1);
            record.HasData = file is not null;
            record.IsDeleted = false;
            await AppendAsync(new Entry { Record = record, DataHash = file?.Hash.ToUpperInvariant() }, cancellationToken);
            return Copy(record);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<HistoryRecordUpdateDto?> UpdateHistoryAsync(ProfileType type, string hash, HistoryRecordUpdateDto dto,
        CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            var entry = (await ReadLatestAsync(cancellationToken)).FirstOrDefault(e => e.Record.Type == type
                && string.Equals(e.Record.Hash, hash, StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                throw new RemoteHistoryNotFoundException("WebDAV history record not found.");
            }
            var record = Copy(entry.Record);
            var version = dto.Version ?? record.Version + 1;
            if (version < record.Version
                || (record.IsDeleted && dto.IsDelete is false && dto.LastAccessed <= record.LastModified))
            {
                throw Conflict(record);
            }
            if (record.IsDeleted && dto.IsDelete is false)
            {
                // Tombstones keep no text, so a restore must upload the complete record again.
                throw new RemoteHistoryNotFoundException("WebDAV history record was deleted; upload it again to restore it.");
            }
            // Null tags or title mean "unchanged", as on the official server.
            if (dto.Tags is not null)
            {
                record.Tags = HistoryTags.Normalize(dto.Tags);
            }
            record.Title = HistoryTitles.Normalize(dto.Title) ?? record.Title;
            record.Starred = dto.Starred ?? record.Starred;
            record.Pinned = dto.Pinned ?? record.Pinned;
            record.IsDeleted = dto.IsDelete ?? record.IsDeleted;
            record.LastAccessed = dto.LastAccessed ?? record.LastAccessed;
            record.LastModified = dto.LastModified ?? DateTimeOffset.UtcNow;
            // An equal version would tie with the event it replaces (e.g. a client backfilling tags or a title
            // without a local edit); publish the next revision so the update wins deterministically.
            record.Version = Math.Max(version, record.Version + 1);
            if (record.IsDeleted)
            {
                // Deleting must not write another copy of the content to the server.
                RemoveContent(record);
            }
            await AppendAsync(new Entry { Record = record, DataHash = entry.DataHash }, cancellationToken);
            return Metadata(record);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task AppendAsync(Entry entry, CancellationToken token)
    {
        var client = getClient();
        // Update operations also need these when a remote folder was removed since the last read.
        await client.EnsureDirectory(Root, token);
        await client.EnsureDirectory(RecordRoot, token);
        var text = JsonSerializer.Serialize(entry, JsonOptions);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        var name = Guid.NewGuid().ToString("N") + "-" + hash + ".json";
        var pendingName = name + ".pending";
        await client.PutText(RecordRoot + "/" + pendingName, text, token);
        // Confirm accepted bytes before reporting upload success. An interrupted PUT cannot
        // replace an older event or cause the sender to mark unverified content as synced.
        var verified = await ReadEntryAsync(client, pendingName, token);
        // Interrupted uploads stay unpublished. Readers ignore .pending files completely.
        await client.MoveHistoryFile(RecordRoot + "/" + pendingName, RecordRoot + "/" + name, token);
        await _readGate.WaitAsync(token);
        try
        {
            if (ReferenceEquals(client, _cachedClient))
            {
                _events[name] = verified;
            }
        }
        finally
        {
            _readGate.Release();
        }
    }

    public async Task<string?> DownloadHistoryDataAsync(string profileId, string localPath,
        IProgress<HttpDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var entry = (await ReadLatestAsync(cancellationToken)).FirstOrDefault(e =>
            string.Equals(Id(e.Record), profileId, StringComparison.OrdinalIgnoreCase));
        if (entry is null || entry.Record.IsDeleted || !Utility.IsValidSHA256(entry.DataHash))
        {
            throw new RemoteHistoryNotFoundException("WebDAV history attachment not found.");
        }
        for (var attempt = 0; ; attempt++)
        {
            await getClient().GetFile(DataPath(entry.DataHash), localPath, progress, cancellationToken);
            using var stream = File.OpenRead(localPath);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
            if (string.Equals(hash, entry.DataHash, StringComparison.OrdinalIgnoreCase))
            {
                return hash;
            }
            if (attempt >= 3)
            {
                throw new InvalidDataException("Downloaded WebDAV history attachment SHA-256 mismatch.");
            }
            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
        }
    }

    private static string DataPath(string hash) => DataRoot + "/" + hash.ToUpperInvariant();
    private static HistoryRecordDto Copy(HistoryRecordDto record)
        => JsonSerializer.Deserialize<HistoryRecordDto>(JsonSerializer.Serialize(record, JsonOptions), JsonOptions)!;

    private static RemoteHistoryConflictException Conflict(HistoryRecordDto record) =>
        new("WebDAV history record changed on another device.", Metadata(record));

    // Tombstones keep identity and metadata only. Null tags and title tell clients to keep their local values.
    private static void RemoveContent(HistoryRecordDto record)
    {
        record.Text = string.Empty;
        record.Title = null;
        record.Tags = null;
    }

    private static HistoryRecordUpdateDto Metadata(HistoryRecordDto record) => new()
    {
        Tags = record.Tags,
        Title = record.Title,
        Starred = record.Starred,
        Pinned = record.Pinned,
        IsDelete = record.IsDeleted,
        Version = record.Version,
        LastModified = record.LastModified,
        LastAccessed = record.LastAccessed
    };

    // Full snapshots are polled; local wall clocks are never used as remote change cursors.
    public Task<DateTimeOffset> GetServerTimeAsync(CancellationToken cancellationToken = default) => Task.FromResult(DateTimeOffset.UtcNow);
    public Task<string> GetVersionAsync(CancellationToken cancellationToken = default) => Task.FromResult("webdav-history-v1");
}
