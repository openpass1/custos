using System.Globalization;
using Custos.Mac.Gui;

namespace Custos.Mac.Tests;

public sealed class DesktopPreferencesTests
{
    [Theory]
    [InlineData("ru-RU")]
    [InlineData("en-US")]
    public void Journal_includes_the_full_local_date_on_each_side_of_midnight(string culture)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            var midnight = DateTime.Today;
            foreach (DateTime time in new[] { midnight.AddSeconds(-1), midnight.AddSeconds(1) })
            {
                Assert.Equal(time.ToString("G", CultureInfo.CurrentCulture), Describe.LogTime(new DateTimeOffset(time)));
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData("1.5.3", "1.5.4", true)]
    [InlineData("1.5.3", "1.5.3", false)]
    [InlineData("1.5.4", "1.5.3", false)]
    [InlineData(null, "1.5.4", false)]
    public void Launch_agent_restores_only_a_visible_window_after_an_upgrade(string? visibleVersion, string installed, bool expected) =>
        Assert.Equal(expected, GuiProgram.ShouldReopen(visibleVersion, installed));
}
