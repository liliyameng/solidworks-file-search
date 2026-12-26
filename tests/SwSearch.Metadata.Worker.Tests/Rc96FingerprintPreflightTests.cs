using SwSearch.Contracts;
using SwSearch.Metadata.Worker;

namespace SwSearch.Metadata.Worker.Tests;

/// <summary>
/// RC96: Everything-discovered rows carry no file identity, so the queued
/// fingerprint has an empty identity segment. The worker preflight must accept
/// that form (exactly as the Broker's own FingerprintMatches does) instead of
/// rejecting every first attempt as FileChanged.
/// </summary>
public sealed class Rc96FingerprintPreflightTests
{
    private static readonly DateTimeOffset WriteTime = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private static MetadataFileEvidence Evidence(long size = 1234) => new(
        @"C:\Models\part.SLDPRT",
        @"C:\Models\part.SLDPRT",
        SolidWorksDocumentKind.Part,
        size,
        WriteTime,
        "0000ABCD:0000000000001234");

    [Fact]
    public void FullIdentityFingerprint_Matches()
    {
        var evidence = Evidence();
        Assert.True(MetadataFilePipeline.FingerprintMatches(
            MetadataFilePipeline.Fingerprint(evidence, 7), evidence, 7));
    }

    [Fact]
    public void EmptyIdentityFingerprint_FromEverythingDiscovery_Matches()
    {
        var evidence = Evidence();
        Assert.True(MetadataFilePipeline.FingerprintMatches(
            $"1234:{WriteTime.UtcTicks}::7", evidence, 7));
    }

    [Fact]
    public void ChangedSizeOrExtractor_StillRejected()
    {
        var evidence = Evidence(size: 99);
        Assert.False(MetadataFilePipeline.FingerprintMatches(
            $"1234:{WriteTime.UtcTicks}::7", evidence, 7));
        Assert.False(MetadataFilePipeline.FingerprintMatches(
            $"99:{WriteTime.UtcTicks}::6", evidence, 7));
    }
}
