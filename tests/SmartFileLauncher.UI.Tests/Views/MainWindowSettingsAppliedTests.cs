using System.Reflection;
using SmartFileLauncher.Core.Application.Settings;
using SmartFileLauncher.UI.Views;
using Xunit;

namespace SmartFileLauncher.UI.Tests.Views;

public sealed partial class MainWindowSearchRefreshTests
{
    [Fact]
    public Task SavedSettingsAreAnnouncedToServicesOutsideTheWindow() => RunSta(() =>
    {
        using var fixture = new Fixture();
        var applied = new List<AppSettings>();
        fixture.Window.SettingsApplied += (_, settings) => applied.Add(settings);
        var saved = new AppSettings
        {
            SearchEvaluationLogEnabled = true,
            AnimationsEnabled = false,
            ThumbnailPreviewsEnabled = false
        };

        typeof(MainWindow).GetMethod("OnSettingsChanged", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(fixture.Window, [null, saved]);

        Assert.Same(saved, Assert.Single(applied));
        return Task.CompletedTask;
    });
}
