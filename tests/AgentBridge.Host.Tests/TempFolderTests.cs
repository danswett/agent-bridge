using Xunit;

// #2558: Windows can still hold a just-exited program's image or a scanner's handle when a test's teardown deletes its
// temp folder, so the delete is retried for a while, and a folder that stays held is left behind rather than failing a
// test that has already passed.
public sealed class TempFolderTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "temp-folder-" + Guid.NewGuid().ToString("N"));

    public TempFolderTests() => Directory.CreateDirectory(root);

    public void Dispose()
    {
        try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void An_unheld_folder_and_its_contents_are_deleted()
    {
        File.WriteAllText(Path.Combine(root, "fixture.txt"), "fixture");
        Assert.True(TempFolder.TryDelete(root, TimeSpan.FromSeconds(1)));
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public void A_transient_delete_failure_is_retried_until_the_folder_is_deleted()
    {
        File.WriteAllText(Path.Combine(root, "held.exe"), "fixture");
        var attempts = 0;
        // Unix permits unlinking open files, so inject the deletion failure on every platform.
        Assert.True(TempFolder.TryDelete(root, TimeSpan.FromSeconds(30), path =>
        {
            if (++attempts == 1) { throw new IOException("The fixture image is still held."); }
            Directory.Delete(path, recursive: true);
        }));
        Assert.Equal(2, attempts);
        Assert.False(Directory.Exists(root));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_delete_that_stays_refused_leaves_the_folder_behind_without_throwing(bool unauthorized)
    {
        Assert.False(TempFolder.TryDelete(root, TimeSpan.FromMilliseconds(400), _ =>
        {
            if (unauthorized) { throw new UnauthorizedAccessException("The fixture folder is inaccessible."); }
            throw new IOException("The fixture image is still held.");
        }));
        Assert.True(Directory.Exists(root));
    }

    [Fact]
    public void A_folder_that_is_already_gone_counts_as_deleted()
    {
        Directory.Delete(root, true);
        Assert.True(TempFolder.TryDelete(root, TimeSpan.FromSeconds(1)));
    }
}
