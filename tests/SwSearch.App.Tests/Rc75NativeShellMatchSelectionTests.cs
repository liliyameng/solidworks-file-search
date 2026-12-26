using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SwSearch.Contracts;
using SwSearch.WebUi;

namespace SwSearch.App.Tests;

[TestClass]
public sealed class Rc75NativeShellMatchSelectionTests
{
    [TestMethod]
    public void NativeShellSearchPage_CarriesMatchEntriesForEveryFirstSeenPath()
    {
        var matchEntries = new[]
        {
            new NativeShellMatchEntry(@"C:\Design\bracket.SLDPRT", null, null),
            new NativeShellMatchEntry(@"C:\Design\housing.SLDASM", "材料", "铝合金"),
            new NativeShellMatchEntry(@"C:\Design\bracket.SLDPRT", "图号", "BRK-001"),
        };
        var page = new NativeShellSearchPage(
            1,
            0,
            new[] { @"C:\Design\bracket.SLDPRT", @"C:\Design\housing.SLDASM" },
            matchEntries,
            false,
            false,
            false,
            new RuntimeCapability(CapabilityState.Available, "INDEX_READY", "索引服务正常"));

        Assert.AreEqual(2, page.Paths.Count);
        var bracketEntry = page.MatchEntries[0];
        Assert.AreEqual(@"C:\Design\bracket.SLDPRT", bracketEntry.Path);
        Assert.IsNull(bracketEntry.MatchedProperty);
        Assert.IsNull(bracketEntry.MatchedValue);
        var housingEntry = page.MatchEntries[1];
        Assert.AreEqual(@"C:\Design\housing.SLDASM", housingEntry.Path);
    }

    [TestMethod]
    public void NativeShellSearchPage_EmptyPagesProduceEmptyMatchEntries()
    {
        var completed = NativeShellSearchPage.Completed(1, 0);
        Assert.AreEqual(0, completed.MatchEntries.Count);
        var reset = NativeShellSearchPage.ResetRequired(1, 0,
            new RuntimeCapability(CapabilityState.Available, "OK", "ok"));
        Assert.AreEqual(0, reset.MatchEntries.Count);
        var unavailable = NativeShellSearchPage.Unavailable(1, 0,
            new RuntimeCapability(CapabilityState.Unavailable, "DOWN", "down"));
        Assert.AreEqual(0, unavailable.MatchEntries.Count);
    }

    [TestMethod]
    public void NativeShellMatchEntry_PreservesNullPropertyAndValue()
    {
        var entry = new NativeShellMatchEntry(@"C:\test.SLDPRT", null, null);
        Assert.AreEqual(@"C:\test.SLDPRT", entry.Path);
        Assert.IsNull(entry.MatchedProperty);
        Assert.IsNull(entry.MatchedValue);
    }

    [TestMethod]
    public void NativeShellMatchEntry_DisplayFallbackForFileNameOnlyHits()
    {
        // Filename-only hits (null MatchedProperty/MatchedValue) still produce entries.
        var entry = new NativeShellMatchEntry(@"C:\Design\bracket.SLDPRT", null, null);
        Assert.IsNotNull(entry);
        Assert.AreEqual(@"C:\Design\bracket.SLDPRT", entry.Path);
        // Consumers should display "命中属性：文件名 · 命中值：—" for this entry.
    }

    [TestMethod]
    public void NativeShellMatchEntry_CarriesKindAndConfigurationIntoTheResultRow()
    {
        var entry = new NativeShellMatchEntry(
            @"C:\Design\housing.SLDASM",
            "材料",
            "铝合金",
            SolidWorksDocumentKind.Assembly,
            "默认");

        var row = NativeResultRow.From(entry);

        Assert.AreEqual("housing.SLDASM", row.FileName);
        Assert.AreEqual(@"C:\Design", row.DirectoryPath);
        Assert.AreEqual(SolidWorksDocumentKind.Assembly, row.Kind);
        Assert.AreEqual("材料", NativeResultsListView.FormatMatchedProperty(UiLanguage.Chinese, row));
        Assert.AreEqual("铝合金  [默认]", NativeResultsListView.FormatMatchedValue(UiLanguage.Chinese, row));
        Assert.AreEqual("装配体", NativeResultsListView.FormatKind(UiLanguage.Chinese, row.Kind));
        var hit = row.ToSearchHit();
        Assert.AreEqual("材料", hit.MatchedProperty);
        Assert.AreEqual("铝合金", hit.MatchedValue);
        Assert.AreEqual("默认", hit.OriginConfiguration);
    }

    [TestMethod]
    public void FileNameOnlyHit_ShowsFileNameWhenQueryActiveAndDashWhenQueryEmpty()
    {
        var row = NativeResultRow.From(new NativeShellMatchEntry(@"C:\Design\bracket.SLDPRT", null, null));

        Assert.AreEqual("文件名", NativeResultsListView.FormatMatchedProperty(UiLanguage.Chinese, row, hasActiveQuery: true));
        Assert.AreEqual("—", NativeResultsListView.FormatMatchedProperty(UiLanguage.Chinese, row, hasActiveQuery: false));
        Assert.AreEqual("—", NativeResultsListView.FormatMatchedValue(UiLanguage.Chinese, row));
        Assert.AreEqual("File name", NativeResultsListView.FormatMatchedProperty("en", row, hasActiveQuery: true));
        Assert.AreEqual("—", NativeResultsListView.FormatMatchedProperty("en", row, hasActiveQuery: false));
        Assert.AreEqual("零件", NativeResultsListView.FormatKind(UiLanguage.Chinese, row.Kind));
    }

    [TestMethod]
    public void DesktopWebBridge_MainToolbarSkipsResultDtoSerialization_AndPreferencesReadyDoesNotClobberToolbar()
    {
        using var viewModel = new MainViewModel(new EmptySearchClient(), new NoOpActions());
        viewModel.Results.ReplaceAll([
            new SearchResultItem(new SearchHit(
                @"C:\Design\PartA.SLDPRT",
                SolidWorksDocumentKind.Part,
                "PartA.SLDPRT",
                "材料",
                "45钢",
                null,
                1,
                false)),
        ]);
        using var bridge = new DesktopWebBridge(viewModel, new UnavailableUserPreferencesRepository("test"));
        var publishedCount = 0;
        bridge.StateReady += _ => publishedCount++;

        bridge.HandleMessage("ready", JsonSerializer.SerializeToElement(new { view = "maintoolbar" }));
        Assert.AreEqual(1, publishedCount);
        Assert.AreEqual(0L, bridge.PublishedResultDtoCount,
            "The 48px maintoolbar WebView has no result grid and must not serialize result DTOs.");

        bridge.HandleMessage("ready", JsonSerializer.SerializeToElement(new { view = "preferences" }));
        Assert.AreEqual(1, publishedCount,
            "Opening preferences must not force a redundant full toolbar state broadcast.");
    }

    private sealed class EmptySearchClient : ISearchClient
    {
        public ValueTask<SearchClientResult> SearchAsync(SearchQuery query, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new SearchClientResult([], new RuntimeCapability(CapabilityState.Available, "OK", "ok")));
    }

    private sealed class NoOpActions : IFileActions
    {
        public void Open(string fullPath) { }
        public void Reveal(string fullPath) { }
        public void CopyPath(string fullPath) { }
        public void ViewProperties(string fullPath) { }
    }
}