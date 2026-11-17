using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.RemoteServer.Adapter;
using SyncClipboard.Server.Core.Models;

namespace SyncClipboard.Core.RemoteServer;

// Reuses the existing real-time clipboard polling, with an independent history transport.
public sealed class HistoryPollingDrivenServer(
    IServiceProvider sp, IStorageBasedServerAdapter adapter, IHistorySyncServer history)
    : PollingDrivenServer(sp, adapter), IHistorySyncServer, IHistorySnapshotServer
{
    public bool RequiresHistoryPolling => true;
    public event Action<HistoryRecordDto>? HistoryChanged
    {
        add => history.HistoryChanged += value;
        remove => history.HistoryChanged -= value;
    }

    public Task<bool> SupportsHistoryTagsAsync(CancellationToken cancellationToken = default)
        => history.SupportsHistoryTagsAsync(cancellationToken);

    public Task<bool> SupportsHistoryTitleAsync(CancellationToken cancellationToken = default)
        => history.SupportsHistoryTitleAsync(cancellationToken);

    public Task<HistoryRecordDto?> GetHistoryByProfileIdAsync(string profileId, CancellationToken cancellationToken = default)
        => history.GetHistoryByProfileIdAsync(profileId, cancellationToken);

    public Task<IEnumerable<HistoryRecordDto>> GetHistoryAsync(
        int page = 1, DateTimeOffset? before = null, DateTimeOffset? after = null, DateTimeOffset? modifiedAfter = null,
        ProfileTypeFilter types = ProfileTypeFilter.All, string? searchText = null, bool? starred = null,
        bool sortByLastAccessed = false, CancellationToken token = default)
        => history.GetHistoryAsync(page, before, after, modifiedAfter, types, searchText, starred, sortByLastAccessed, token);

    public Task<string?> DownloadHistoryDataAsync(string profileId, string localPath,
        IProgress<HttpDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
        => history.DownloadHistoryDataAsync(profileId, localPath, progress, cancellationToken);

    public Task<HistoryRecordUpdateDto?> UpdateHistoryAsync(ProfileType type, string hash, HistoryRecordUpdateDto dto,
        CancellationToken cancellationToken = default)
        => history.UpdateHistoryAsync(type, hash, dto, cancellationToken);

    public Task<HistoryRecordDto> UploadHistoryAsync(HistoryRecordDto dto, FileHashInfo? file,
        IProgress<HttpDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
        => history.UploadHistoryAsync(dto, file, progress, cancellationToken);

    public Task<DateTimeOffset> GetServerTimeAsync(CancellationToken cancellationToken = default)
        => history.GetServerTimeAsync(cancellationToken);

    public Task<string> GetVersionAsync(CancellationToken cancellationToken = default)
        => history.GetVersionAsync(cancellationToken);

    public Task<IReadOnlyList<HistoryRecordDto>> GetHistorySnapshotAsync(CancellationToken token = default)
        => ((IHistorySnapshotServer)history).GetHistorySnapshotAsync(token);
}
