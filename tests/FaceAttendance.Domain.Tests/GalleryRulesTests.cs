using FaceAttendance.Domain;

namespace FaceAttendance.Domain.Tests;

// Versi galeri harus ditentukan oleh ISI saja: Edge memakainya sebagai ETag untuk memutuskan perlu
// mengunduh ulang atau tidak.
public class GalleryRulesTests
{
    private static GalleryEntry Entry(string nrp, byte fill) =>
        new(nrp, "frontal", Enumerable.Repeat(fill, GalleryRules.EmbeddingBytes).ToArray());

    [Fact]
    public void ComputeVersion_EmptyGallery_IsEmpty()
    {
        Assert.Equal(GalleryRules.EmptyVersion, GalleryRules.ComputeVersion([]));
    }

    [Fact]
    public void ComputeVersion_SameContent_SameVersion()
    {
        var first = GalleryRules.ComputeVersion([Entry("3123600025", 1), Entry("3123600021", 2)]);
        var second = GalleryRules.ComputeVersion([Entry("3123600025", 1), Entry("3123600021", 2)]);

        Assert.Equal(first, second);
        Assert.Matches("^g-[0-9a-f]{16}$", first);
    }

    [Fact]
    public void ComputeVersion_OneByteChanged_NewVersion()
    {
        var before = GalleryRules.ComputeVersion([Entry("3123600025", 1)]);
        var after = GalleryRules.ComputeVersion([Entry("3123600025", 2)]);

        Assert.NotEqual(before, after);
    }
}
