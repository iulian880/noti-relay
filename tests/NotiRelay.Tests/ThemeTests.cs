using System.Globalization;
using System.Xml.Linq;
using Xunit;

namespace NotiRelay.Tests;

public class ThemeTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void BothThemesDefineTheSameBrushes()
    {
        // A key missing from one theme would leave the other theme's colour on screen.
        Assert.Equal(Load("Light").Keys.Order(), Load("Dark").Keys.Order());
    }

    [Theory]
    // Text on every surface it is used on. 4.5:1 is the WCAG AA minimum for body text.
    [InlineData("InkBrush", "WindowBrush", "SidebarBrush", "CardBrush", "ControlBrush", "ControlHoverBrush",
        "FieldBrush", "NavHoverBrush", "SegmentBrush", "RowHoverBrush")]
    [InlineData("MutedBrush", "WindowBrush", "SidebarBrush", "CardBrush", "RowHoverBrush")]
    [InlineData("PlaceholderBrush", "FieldBrush")]
    [InlineData("SuccessBrush", "CardBrush")]
    [InlineData("WarningBrush", "CardBrush")]
    [InlineData("DangerBrush", "CardBrush", "DangerFillBrush", "DangerFillHoverBrush")]
    [InlineData("OnAccentBrush", "AccentBrush", "AccentHoverBrush")]
    public void TextIsReadable(string text, params string[] surfaces)
    {
        foreach (string theme in new[] { "Light", "Dark" })
        {
            Dictionary<string, string> colours = Load(theme);
            foreach (string surface in surfaces)
            {
                double contrast = Contrast(colours[text], colours[surface]);
                Assert.True(contrast >= 4.5, $"{theme}: {text} on {surface} is {contrast:0.00}:1");
            }
        }
    }

    [Theory]
    // Parts of controls that carry meaning need 3:1 against what is around them.
    [InlineData("AccentTextBrush", "WindowBrush", "SidebarBrush", "CardBrush")]
    public void FocusRingIsVisible(string ring, params string[] surfaces)
    {
        foreach (string theme in new[] { "Light", "Dark" })
        {
            Dictionary<string, string> colours = Load(theme);
            Assert.All(surfaces, surface => Assert.True(Contrast(colours[ring], colours[surface]) >= 3));
        }
    }

    private static Dictionary<string, string> Load(string theme) =>
        XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Themes", theme + ".xaml"))
            .Root!.Elements()
            .ToDictionary(brush => brush.Attribute(X + "Key")!.Value, brush => brush.Attribute("Color")?.Value ?? "");

    private static double Contrast(string first, string second)
    {
        double a = Luminance(first), b = Luminance(second);
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    private static double Luminance(string colour)
    {
        Assert.Matches("^#[0-9A-F]{6}$", colour);
        double[] linear = Enumerable.Range(0, 3)
            .Select(part => int.Parse(colour.AsSpan(1 + part * 2, 2), NumberStyles.HexNumber) / 255.0)
            .Select(value => value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4))
            .ToArray();
        return 0.2126 * linear[0] + 0.7152 * linear[1] + 0.0722 * linear[2];
    }
}
