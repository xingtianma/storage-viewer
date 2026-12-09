namespace StorageViewer.Tests;

[CollectionDefinition(nameof(CurrentDirectoryCollection), DisableParallelization = true)]
public class CurrentDirectoryCollection { }

/// <summary>
/// A relative path means "relative to the current folder", which can be anywhere. These run from an
/// ordinary, deletable folder so a relative path would look harmless if the rule were missing.
/// Not run in parallel with other tests, because they change the process's current folder.
/// </summary>
[Collection(nameof(CurrentDirectoryCollection))]
public class RelativePathTests
{
    [Theory]
    [InlineData("relative")]
    [InlineData(@"relative\folder")]
    [InlineData(@".\here")]
    [InlineData(@"..\sibling")]
    [InlineData(@"\rooted-but-no-drive")]
    [InlineData(@"C:drive-relative")]
    public void Relative_paths_are_refused(string path)
    {
        using var t = new TempDir();
        var dir = t.Dir("cwd");
        Directory.CreateDirectory(Path.Combine(dir, path.TrimStart('\\', '.').Replace("C:", "")));
        var previous = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = dir;
            Assert.True(FileDeleter.IsProtected(path), $"'{path}' should be refused");
            Assert.Throws<InvalidOperationException>(() => FileDeleter.EnsureDeletable(path));
        }
        finally { Environment.CurrentDirectory = previous; }
    }
}
