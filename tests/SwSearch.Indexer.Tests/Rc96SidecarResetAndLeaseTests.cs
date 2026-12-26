using Microsoft.Data.Sqlite;
using SwSearch.Contracts;

namespace SwSearch.Indexer.Tests;

/// <summary>
/// RC96 regression tests for SEARCH_SIDECAR_RESET_REQUIRED self-healing and
/// active-lease protection during search candidate promotion.
/// </summary>
public sealed class Rc96SidecarResetAndLeaseTests
{
    [Fact]
    public async Task SearchSidecar_RecoversAutomaticallyWhenCoreIdentityOrSchemaRequiresReset()
    {
        await using var database = new TemporaryDatabase();
        var file = new FileCandidate(
            @"C:\RC96\SidecarResetPart.SLDPRT",
            SolidWorksDocumentKind.Part,
            128,
            new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));

        await using (var firstStore = new SqliteIndexStore(database.Path))
        {
            await firstStore.InitializeAsync();
            await firstStore.ApplyDiscoverySnapshotAsync(AsyncFiles.From([file]), CancellationToken.None);
            await firstStore.UpsertMetadataAsync(
                new DocumentMetadata(
                    file,
                    [new DocumentProperty("DrawingNo", "RESET96", "RESET96", PropertyScope.Document, null, MetadataSource.NoApi)],
                    [],
                    MetadataSource.NoApi,
                    file.LastWriteTimeUtc),
                CancellationToken.None);
            await WaitForSidecarReadyAsync(database.Path, firstStore.SearchDatabasePath);

            // Corrupt search_state.core_instance_id so the next store session
            // hits EnsureSearchSidecarAsync -> SEARCH_SIDECAR_RESET_REQUIRED.
            await using var sidecarConn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = firstStore.SearchDatabasePath,
                Mode = SqliteOpenMode.ReadWrite,
                Cache = SqliteCacheMode.Private,
                Pooling = false,
            }.ToString());
            await sidecarConn.OpenAsync();
            await using var tamper = sidecarConn.CreateCommand();
            tamper.CommandText = "UPDATE search_state SET core_instance_id='foreign-instance-id' WHERE singleton_id=1;";
            await tamper.ExecuteNonQueryAsync();
        }

        await using var reopened = new SqliteIndexStore(database.Path);
        await reopened.InitializeAsync();
        await WaitForSidecarReadyAsync(database.Path, reopened.SearchDatabasePath);

        var sidecarUsed = 0;
        reopened.AfterSearchReadinessAcceptedForTestingAsync = _ =>
        {
            Interlocked.Increment(ref sidecarUsed);
            return ValueTask.CompletedTask;
        };
        try
        {
            var hit = Assert.Single(await reopened.SearchAsync(
                new SearchQuery("RESET96", SearchMode.Property),
                CancellationToken.None));
            Assert.Equal(file.FullPath, hit.FullPath);
            Assert.Equal("DrawingNo", hit.MatchedProperty);
            Assert.Equal("RESET96", hit.MatchedValue);
            Assert.True(Volatile.Read(ref sidecarUsed) >= 1,
                "Sidecar must recover from SEARCH_SIDECAR_RESET_REQUIRED back to ready.");
        }
        finally
        {
            reopened.AfterSearchReadinessAcceptedForTestingAsync = null;
        }
    }

    [Fact]
    public async Task EnqueueSearchCandidates_DoesNotClobberActiveWorkerLeaseOnPreviouslyFailedRow()
    {
        await using var database = new TemporaryDatabase();
        await using var store = new SqliteIndexStore(database.Path);
        await store.InitializeAsync();

        var file = new FileCandidate(
            @"C:\RC96\ActiveLeasePart.SLDPRT",
            SolidWorksDocumentKind.Part,
            256,
            DateTimeOffset.UtcNow);
        await store.ApplyDiscoverySnapshotAsync(AsyncFiles.From([file]), CancellationToken.None);

        // Attempt 1 fails transiently so failure_count > 0.
        var firstLease = Assert.Single(await store.LeaseMetadataAsync(1, TimeSpan.FromSeconds(5), "worker-1"));
        await store.CompleteMetadataLeaseAsync(
            firstLease.FileId,
            firstLease.LeaseOwner,
            succeeded: false,
            errorCode: "TRANSIENT",
            retryDelay: TimeSpan.Zero);
        // SQLite's DatabaseUtcTicksSql has 1 ms granularity while C# UtcTicks
        // has 100 ns granularity; cross one millisecond boundary deterministically.
        await Task.Delay(5);

        // Attempt 2 is now actively leased by worker-2 (with failure_count == 1).
        var activeLease = Assert.Single(await store.LeaseMetadataAsync(1, TimeSpan.FromMinutes(5), "worker-2"));
        Assert.Equal("worker-2", activeLease.LeaseOwner);

        // Concurrent user search promotes candidates matching "ActiveLeasePart".
        _ = await store.EnqueueSearchCandidatesAsync(
            new SearchQuery("ActiveLeasePart", SearchMode.FileName));

        // Another worker polling the queue MUST NOT steal the row while worker-2's lease is active,
        // and worker-2 MUST still be able to commit its completion.
        Assert.Empty(await store.LeaseMetadataAsync(1, TimeSpan.FromMinutes(1), "contender-worker"));
        await store.CompleteMetadataLeaseAsync(
            activeLease.FileId,
            activeLease.LeaseOwner,
            succeeded: true);
    }

    private static async Task WaitForSidecarReadyAsync(string corePath, string searchPath)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(12);
        while (DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                await using var core = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = corePath,
                    Mode = SqliteOpenMode.ReadOnly,
                    Cache = SqliteCacheMode.Private,
                    Pooling = false,
                }.ToString());
                await core.OpenAsync();
                await using var coreCmd = core.CreateCommand();
                coreCmd.CommandText = "SELECT current_sequence,rebuild_required FROM search_projection_state WHERE singleton_id=1;";
                await using var coreReader = await coreCmd.ExecuteReaderAsync();
                Assert.True(await coreReader.ReadAsync());
                var currentSeq = coreReader.GetInt64(0);
                var rebuildReq = coreReader.GetInt32(1);

                await using var sidecar = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = searchPath,
                    Mode = SqliteOpenMode.ReadOnly,
                    Cache = SqliteCacheMode.Private,
                    Pooling = false,
                }.ToString());
                await sidecar.OpenAsync();
                await using var sidecarCmd = sidecar.CreateCommand();
                sidecarCmd.CommandText = "SELECT ready,applied_sequence,core_instance_id FROM search_state WHERE singleton_id=1;";
                await using var sidecarReader = await sidecarCmd.ExecuteReaderAsync();
                if (await sidecarReader.ReadAsync() &&
                    rebuildReq == 0 &&
                    sidecarReader.GetInt32(0) == 1 &&
                    sidecarReader.GetInt64(1) == currentSeq &&
                    !string.Equals(sidecarReader.GetString(2), "foreign-instance-id", StringComparison.Ordinal))
                {
                    return;
                }
            }
            catch (SqliteException)
            {
            }

            await Task.Delay(30);
        }

        throw new TimeoutException("Sidecar did not recover to ready within 12 seconds.");
    }
}
