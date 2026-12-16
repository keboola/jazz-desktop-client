using JazzCapture;
using System.IO;

namespace JazzCaptureHostTests;

public sealed class EntraUserStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "jazz-entra-user-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void NoFileGivesNoName()
    {
        Assert.Null(new EntraUserStore(_root).Read());
    }

    [Fact]
    public void WrittenNameIsReadByANewStore()
    {
        new EntraUserStore(_root).Write("jana.novak@contoso.com");

        Assert.Equal("jana.novak@contoso.com", new EntraUserStore(_root).Read());
    }

    [Fact]
    public void LaterNameReplacesTheEarlierOne()
    {
        var store = new EntraUserStore(_root);
        store.Write("jana.novak@contoso.com");
        store.Write("jana.dvorak@contoso.com");

        Assert.Equal("jana.dvorak@contoso.com", store.Read());
        Assert.Equal(new[] { EntraUserStore.FileName }, Directory.GetFiles(_root).Select(Path.GetFileName));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
