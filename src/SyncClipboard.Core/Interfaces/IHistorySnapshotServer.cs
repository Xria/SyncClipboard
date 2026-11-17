using SyncClipboard.Server.Core.Models;

namespace SyncClipboard.Core.Interfaces;

// Backends with a single index can return one atomic view instead of racing paginated GETs.
public interface IHistorySnapshotServer
{
    Task<IReadOnlyList<HistoryRecordDto>> GetHistorySnapshotAsync(CancellationToken token = default);
}
