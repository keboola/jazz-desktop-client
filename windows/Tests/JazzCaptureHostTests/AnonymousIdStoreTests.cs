using JazzCapture;
using JazzCaptureCore;
using System.IO;

namespace JazzCaptureHostTests;

public sealed class AnonymousIdStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "jazz-anonymous-id-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void AnIdIsCreatedOnceAndKeptForTheProfile()
    {
        string first = new AnonymousIdStore(_root).ReadOrCreate();

        Assert.True(AnonymousRecordingId.IsValid(first));
        Assert.Equal(first, new AnonymousIdStore(_root).ReadOrCreate());
        Assert.Equal(first, File.ReadAllText(Path.Combine(_root, AnonymousIdStore.FileName)));
        Assert.Equal(new[] { AnonymousIdStore.FileName }, Directory.GetFiles(_root).Select(Path.GetFileName));
    }

    [Fact]
    public void AnotherProfileGetsAnotherId()
    {
        string other = Path.Combine(_root, "other");

        Assert.NotEqual(new AnonymousIdStore(_root).ReadOrCreate(), new AnonymousIdStore(other).ReadOrCreate());
    }

    [Fact]
    public void ReadDoesNotCreateAnId()
    {
        Assert.Null(new AnonymousIdStore(_root).Read());
        Assert.False(Directory.Exists(_root));
    }

    [Fact]
    public void AnInvalidFileIsReplacedWithANewId()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, AnonymousIdStore.FileName), "jana.novak@contoso.com");

        string id = new AnonymousIdStore(_root).ReadOrCreate();

        Assert.True(AnonymousRecordingId.IsValid(id));
        Assert.Equal(id, File.ReadAllText(Path.Combine(_root, AnonymousIdStore.FileName)));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
