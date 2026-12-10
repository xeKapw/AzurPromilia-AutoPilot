namespace Apap.Launcher.Tests;

public sealed class RuntimeInventoryTests
{
    [Fact]
    public void CurrentDesktopAndAspNetRuntimesAllowStartup()
    {
        var status = RuntimeInventory.Parse("""
            Microsoft.NETCore.App 8.0.29 [C:\Program Files\dotnet\shared\Microsoft.NETCore.App]
            Microsoft.NETCore.App 10.0.12 [C:\Program Files\dotnet\shared\Microsoft.NETCore.App]
            Microsoft.WindowsDesktop.App 10.0.11 [C:\Program Files\dotnet\shared\Microsoft.WindowsDesktop.App]
            Microsoft.AspNetCore.App 10.0.12 [C:\Program Files\dotnet\shared\Microsoft.AspNetCore.App]
            """);

        Assert.True(status.DesktopAvailable);
        Assert.True(status.AspNetAvailable);
        Assert.True(status.IsReady);
        Assert.Equal(new Version(10, 0, 11), status.Desktop);
    }

    [Fact]
    public void InstalledDesktopReportsTheMissingAspNetComponentSeparately()
    {
        var status = RuntimeInventory.Parse("""
            Microsoft.NETCore.App 10.0.12 [C:\dotnet\core]
            Microsoft.WindowsDesktop.App 10.0.12 [C:\dotnet\desktop]
            Microsoft.AspNetCore.App 10.0.15-preview.1 [C:\dotnet\preview]
            Microsoft.AspNetCore.App 11.0.1 [C:\dotnet\next]
            """);

        Assert.True(status.DesktopAvailable);
        Assert.False(status.AspNetAvailable);
        Assert.False(status.IsReady);
        Assert.Null(status.AspNet);
    }

    [Fact]
    public void RejectsTheLatestInstalledDesktopPatchWhenItsCoreIsMissing()
    {
        var status = RuntimeInventory.Parse("""
            Microsoft.NETCore.App 10.0.11 [C:\dotnet\core]
            Microsoft.WindowsDesktop.App 10.0.10 [C:\dotnet\desktop]
            Microsoft.WindowsDesktop.App 10.0.13 [C:\dotnet\desktop]
            Microsoft.AspNetCore.App 10.0.11 [C:\dotnet\aspnet]
            Microsoft.AspNetCore.App garbage [C:\dotnet\bad]
            """);

        Assert.Equal(new Version(10, 0, 13), status.Desktop);
        Assert.Equal(new Version(10, 0, 11), status.AspNet);
        Assert.False(status.DesktopAvailable);
        Assert.True(status.AspNetAvailable);
        Assert.False(status.IsReady);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Microsoft.WindowsDesktop.App 10.0.12 [C:\\dotnet\\desktop]")]
    [InlineData("Microsoft.NETCore.App 8.0.34 [C:\\dotnet\\core]")]
    public void CannotStartWithoutTheRequiredCoreAndSharedFrameworks(string listing)
    {
        Assert.False(RuntimeInventory.Parse(listing).IsReady);
    }
}
