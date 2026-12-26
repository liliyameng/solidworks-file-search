using Microsoft.Data.Sqlite;
using SwSearch.Contracts;

namespace SwSearch.Indexer.Tests;

/// <summary>
/// RC96: the sidecar FTS candidate window must apply the search mode (file
/// name vs. property) before LIMIT @candidate_limit. Otherwise a term with
/// more than 8,000 property rows silently hides real filename hits.
/// </summary>
public sealed class Rc96ModeScopedFtsCandidateTests
{
    private const int PropertyFloodCount = 8_050;
    private const string SearchTerm = "MODE96";

    [Fact]
    public async Task FileNameMode_FindsFilenameHitBehindAPropertyFlood()
    {
        await using var database = new TemporaryDatabase();
        await using var store = new SqliteIndexStore(database.Path);
        await store.InitializeAsync();
        await WaitForSearchSidecarAsync(database.Path, store.SearchDatabasePath);
        await CreatePropertyFloodFixtureAsync(store.SearchDatabasePath);

        var acceptedSidecarReads = 0;
        store.AfterSearchReadinessAcceptedForTestingAsync = _ =>
        {
            Interlocked.Increment(ref acceptedSidecarReads);
            return ValueTask.CompletedTask;
        };

        try
        {
            var query = new SearchQuery(
                SearchTerm,
                SearchMode.FileName,
                Limit: 50,
                Kinds: [SolidWorksDocumentKind.Part, SolidWorksDocumentKind.Assembly]);

            var hit = Assert.Single(await store.SearchAsync(query, CancellationToken.None));
            Assert.Equal(@"C:\Models\Target-MODE96.SLDPRT", hit.FullPath);
            Assert.Null(hit.MatchedProperty);
            Assert.True(Volatile.Read(ref acceptedSidecarReads) >= 1,
                "The regression must execute the production sidecar FTS path.");
        }
        finally
        {
            store.AfterSearchReadinessAcceptedForTestingAsync = null;
        }
    }

    private static async Task CreatePropertyFloodFixtureAsync(string searchPath)
    {
        await using var connection = await OpenAsync(searchPath, readOnly: false);
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            WITH RECURSIVE n(value) AS (
                SELECT 1
                UNION ALL
                SELECT value+1 FROM n WHERE value<@floodCount)
            INSERT INTO search_files(file_id,path,path_norm,kind)
            SELECT value,
                   printf('C:\Flood\Part-%05d.SLDPRT',value),
                   upper(printf('C:\Flood\Part-%05d.SLDPRT',value)),
                   0
              FROM n;

            INSERT INTO search_documents(
                document_id,file_id,source_kind,configuration_name,file_name,path_norm,
                names_text,values_text,origin_path)
            SELECT file_id,file_id,1,NULL,'','','CODE',@term,NULL
              FROM search_files;

            INSERT INTO search_property_values(
                property_id,file_id,source_kind,configuration_name,origin_path,
                property_name,name_norm,display_value,value_norm)
            SELECT file_id,file_id,1,NULL,NULL,'Code','CODE',@term,@term
              FROM search_files;

            INSERT INTO search_files(file_id,path,path_norm,kind) VALUES
                (@targetId,'C:\Models\Target-MODE96.SLDPRT','C:\MODELS\TARGET-MODE96.SLDPRT',0);
            INSERT INTO search_documents(
                document_id,file_id,source_kind,configuration_name,file_name,path_norm,
                names_text,values_text,origin_path)
            VALUES(@targetId,@targetId,0,NULL,'TARGET-MODE96.SLDPRT','C:\MODELS\TARGET-MODE96.SLDPRT','','',NULL);

            INSERT INTO search_fts(
                document_id,file_id,source_kind,configuration_name,file_name,path_norm,
                names_text,values_text,origin_path)
            SELECT document_id,file_id,source_kind,configuration_name,file_name,path_norm,
                   names_text,values_text,origin_path
              FROM search_documents
             ORDER BY document_id;
            """;
        command.Parameters.AddWithValue("@floodCount", PropertyFloodCount);
        command.Parameters.AddWithValue("@targetId", PropertyFloodCount + 1);
        command.Parameters.AddWithValue("@term", SearchTerm);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    private static async Task WaitForSearchSidecarAsync(string corePath, string searchPath)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                var current = await ReadScalarAsync(
                    corePath,
                    "SELECT current_sequence FROM search_projection_state WHERE singleton_id=1;");
                if (await ReadScalarAsync(searchPath, "SELECT ready FROM search_state WHERE singleton_id=1;") == 1 &&
                    await ReadScalarAsync(searchPath, "SELECT applied_sequence FROM search_state WHERE singleton_id=1;") == current)
                {
                    return;
                }
            }
            catch (SqliteException)
            {
                // The isolated store may still be creating its derived sidecar.
            }

            await Task.Delay(25);
        }

        throw new TimeoutException("RC96 search sidecar did not become ready.");
    }

    private static async Task<long> ReadScalarAsync(string path, string sql)
    {
        await using var connection = await OpenAsync(path, readOnly: true);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task<SqliteConnection> OpenAsync(string path, bool readOnly)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
        }.ToString());
        await connection.OpenAsync();
        return connection;
    }
}
