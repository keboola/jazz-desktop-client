using JazzCapture;

namespace JazzCaptureHostTests;

public sealed class LanguagePolicyStoreTests
{
    [Fact]
    public void NoValueAnywhereMeansNoPolicy()
    {
        LanguagePolicyRead read = new LanguagePolicyStore((_, _, _) => null).Read();

        Assert.Null(read.Language);
        Assert.Null(read.Detail);
    }

    [Fact]
    public void TheMachinePolicyWinsOverTheUserPolicy()
    {
        var store = new LanguagePolicyStore((hive, key, value) =>
        {
            Assert.Equal(LanguagePolicyStore.ValueName, value);
            return hive == LanguagePolicyStore.ManagedHive ? "sk" : "cs";
        });

        Assert.Equal("sk", store.Read().Language);
    }

    [Fact]
    public void TheUserPolicyIsReadUnderTheJazzPolicyKey()
    {
        var store = new LanguagePolicyStore((hive, key, _) =>
            hive == LanguagePolicyStore.UserHive && key == @"Software\Keboola\Jazz\Policy" ? " CS " : null);

        LanguagePolicyRead read = store.Read();

        Assert.Equal("cs", read.Language);
        Assert.Null(read.Detail);
    }

    [Fact]
    public void TheMachinePolicyIsReadUnderTheManagedPolicyKey()
    {
        var store = new LanguagePolicyStore((hive, key, _) =>
            hive == LanguagePolicyStore.ManagedHive && key == @"Software\Policies\Keboola\Jazz" ? "en" : null);

        Assert.Equal("en", store.Read().Language);
    }

    [Fact]
    public void AnUnknownMachineValueIsIgnoredWithoutEchoingIt()
    {
        var store = new LanguagePolicyStore((hive, _, _) => hive == LanguagePolicyStore.ManagedHive ? "klingon" : null);

        LanguagePolicyRead read = store.Read();

        Assert.Null(read.Language);
        Assert.Contains(LanguagePolicyStore.ValueName, read.Detail);
        Assert.DoesNotContain("klingon", read.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnknownMachineValueFallsThroughToAValidUserValue()
    {
        var store = new LanguagePolicyStore((hive, _, _) => hive == LanguagePolicyStore.ManagedHive ? "de" : "sk");

        LanguagePolicyRead read = store.Read();

        Assert.Equal("sk", read.Language);
        Assert.Null(read.Detail);
    }

    [Fact]
    public void AnUnreadableKeyCountsAsNoValue()
    {
        var store = new LanguagePolicyStore((hive, _, _) =>
            hive == LanguagePolicyStore.ManagedHive ? throw new UnauthorizedAccessException() : (string?)null);

        LanguagePolicyRead read = store.Read();

        Assert.Null(read.Language);
        Assert.Contains(nameof(UnauthorizedAccessException), read.Detail);
    }
}
