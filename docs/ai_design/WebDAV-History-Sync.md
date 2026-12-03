# WebDAV history synchronization

Implementation date: 2026-10-28
Upstream base: Jeric-X/SyncClipboard fd25fd62409967a69cec842cabaec2c00adf901d (version 3.3.3).
Ported on 2026-12-03 to v3.3.5 (dc6102769d2298ed63750e2a959a96c95400b72b); the branch webdav-history is rebased onto each
new release. The previous 3.3.3 state is kept as tag patch-v3.3.3.

## Behavior

WebDAV accounts now expose the existing history-sync capability through IHistorySyncServer.
IOfficialSyncServer inherits that interface for compatibility; official adapters retain their existing behavior.
Members upstream adds to the official history interface (for example the 3.3.5 tag and title capabilities and the
metadata returned by UpdateHistoryAsync) belong in IHistorySyncServer so that WebDAV implements them as well.
HistoryPollingDrivenServer retains PollingDrivenServer's current-clipboard transport and adds the WebDAV history transport.
The existing history switch, filters, transfer queue, content controls, and local database are reused.
S3 remains unchanged.

When history synchronization is enabled, clients poll a full merged history snapshot every 15 seconds, retrying after errors.
Only new event documents are downloaded after the initial scan. A directory listing is still needed on each scan.
A full-snapshot interface prevents pagination from assembling different index generations during synchronization.

## Wire format

Within the configured WebDAV folder:

- history-v1/records/{guid:N}-{SHA256(body)}.json: published immutable event.
- history-v1/records/{guid:N}-{SHA256(body)}.json.pending: staging upload, ignored by readers.
- history-v1/data/{SHA256(transfer-data)}: image/file/group transfer data, separate from the legacy file/ cleanup folder.

Each event contains schemaVersion=1, the existing HistoryRecordDto, and an optional transfer-data hash.
An upload writes a unique pending file, verifies its downloaded body, then publishes it with WebDAV MOVE and Overwrite:F.
Interrupted staging writes cannot hide existing records or block future synchronization. Unpublished staging files may remain.
Published event bodies are checked against their filenames before being cached or merged.
An event that fails this check, or uses an unsupported schema or profile type, is skipped and logged instead of failing
the whole read, and is re-checked after five minutes. One bad event therefore cannot stop every other record or upload.
The event cache follows the latest directory listing: events removed from the server are forgotten, not merged from memory.
Readers merge by profile identity (type plus normalized hash) and select a deterministic winner by
version descending, deletion flag descending, modification time descending, and event filename descending.
Identical-revision concurrent deletion wins a stale edit. New copies after deletion use a higher revision.
An accepted update is published at max(requested version, current version + 1). A client that backfills tags or a title
sends the version it already has; publishing that version again would tie with the event it replaces.

Tags and titles (3.3.5) are stored in each event and normalized with the shared HistoryTags/HistoryTitles rules.
As on the official server, null tags or title in an update mean "unchanged" and an empty tag list clears the tags.
UpdateHistoryAsync returns the saved metadata, which the client applies.
Deleting a record appends a tombstone so an offline device does not resurrect it.
Tombstones, including retention expiries, store no text, so deleting does not write the content to the server again.
Because a tombstone cannot supply the content, an update that would restore a deleted record returns NotFound and the
client uploads the complete record again. Clients ignore a tombstone's empty text instead of copying it locally.
Updates and uploads copy DTOs rather than mutating cached or caller-owned objects.

## Why no shared index

An initial compare-and-swap index design passed simulated conditional-PUT tests but lost 15 of 100 records in a real two-client test.
The configured DAV implementation accepted conditional headers without providing atomic read-modify-write semantics under concurrency.
It also briefly exposed partial PUT bodies and emitted weak ETags for newly written resources.
The shipped design therefore does not rely on ETags, server clocks, or shared-file overwrites.

## Required WebDAV operations

GET, PUT, PROPFIND (Depth:1), MKCOL, and MOVE within the same configured folder.
Directory requests end in '/' to avoid redirect-related loss of the Authorization header.
Existing-collection MKCOL status 403/405 is accepted only after PROPFIND confirms the collection exists.
A missing history-v1/records collection means an empty history only when the configured account folder exists.
If the account folder itself returns 404 (wrong path, storage not mounted), the read fails instead of reporting an empty
history, which would otherwise turn every synced record local-only and upload it again.
All other HTTP failures remain errors. Attachment PUT failures cannot publish a history event.
Downloaded transfer data must pass SHA-256 verification before being accepted.

## Retention

The WebDAV account has MaxHistoryCount=100 and HistoryRetentionMinutes=10080 by default.
Both are editable through the existing generated account settings UI; zero disables the corresponding limit.
Full snapshot synchronization applies logical deletion to expired or excess records. Starred/pinned records are protected.
All participating devices should use the same settings; any active client can apply its configured limits to the shared history.
As on the official server, protected records may cause the active count to exceed the configured limit.

Deletion is logical, not secure erasure. Immutable earlier events, tombstones, staging files, and old attachment blobs are not
physically compacted in this first version. Storage can grow over time despite the visible record limit.
Safe event compaction and blob garbage collection require a separate synchronization protocol; do not manually remove individual
published events while clients are running, because that can discard tombstones or reveal an older revision.
The existing content is not end-to-end encrypted by this feature.

## Compatibility

Builds from before 2026-12-03 copy a tombstone's text into the local record and restore deleted records from the tombstone.
3.3.3-based builds do not know tags or titles: when they rewrite a record (for example to star it), the new event has
no tags or title, so the record loses them on every device.
Mixed with later builds, they can blank the text of a record restored around the time it was deleted, so update every
device together.

## Validation


- Full core test suite after implementation: 987 passed, 48 skipped, 0 failed.
  The opt-in real WebDAV test is included in those skips when credentials are absent.
- Real WebDAV integration test, run separately with explicit process environment credentials: passed.
  Two independent clients uploaded 100 synthetic records; a third cold reader observed all 100 distinct records.
  Star, pin, delete, and binary attachment SHA-256 round trips also passed.
  Test collections were uniquely named and deleted in finally blocks. No real clipboard entries were uploaded for testing.
- New unit tests cover independent concurrent writes without ETags, simultaneous edits, tombstones, intentional restoration,
  corrupted/partial reads, failed attachment uploads, interrupted staging uploads, filters, and protected-record retention.
- Windows WinUI3 x64 self-contained publish is built from this tree.
- 2026-12-03 robustness changes (skipped unreadable events, cache following the listing, missing account folder as an
  error, text-free tombstones): full core suite 934 passed, 47 skipped, 0 failed. Each new test fails on the previous code.
  The real WebDAV integration test was not rerun.
- 2026-12-03 port to v3.3.5 with tag and title synchronization: full core suite 1524 passed, 54 skipped, 0 failed.
  The new tag/title tests fail without the store change. The real WebDAV integration test was not rerun.
- No live GUI launch or long-duration user workload was performed. The installed running client was not replaced.

## Reproduction

Build: dotnet publish src/SyncClipboard.WinUI3/SyncClipboard.WinUI3.csproj -c Release -r win-x64 -p:Platform=x64 -p:WindowsAppSDKSelfContained=true --self-contained true
Tests: dotnet test src/SyncClipboard.Test/SyncClipboard.Test.csproj -p:Platform=x64
Opt-in integration: set SYNC_CLIPBOARD_WEBDAV_TEST_URL, SYNC_CLIPBOARD_WEBDAV_TEST_USER, SYNC_CLIPBOARD_WEBDAV_TEST_PASSWORD,
then filter TestCategory=WebDavIntegration. The test creates/deletes only a unique synthetic collection.
