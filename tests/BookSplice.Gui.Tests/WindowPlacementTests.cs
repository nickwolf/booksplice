namespace BookSplice.Gui.Tests;

public sealed class WindowPlacementTests
{
  private static readonly PixelRect Work = new(0, 0, 1920, 996);

  [Fact]
  public void TheMainMinimumFitsAFullHdScreenAtTwoHundredPercentWithA48PixelTaskbarByArithmetic()
  {
    var minimum = ReadMainWindowMinimum();
    Assert.True(minimum.Width <= 1920 / 2.0);
    Assert.True(minimum.Height <= (1080 - 48 * 2) / 2.0);
  }

  [Fact]
  public void AWindowThatFitsIsLeftAlone()
  {
    var window = new PixelRect(100, 50, 800, 600);
    Assert.Equal(window, WindowPlacement.Fit(window, Work, 400, 300));
  }

  [Fact]
  public void AWindowTallerThanTheWorkAreaShrinksToItAndMovesUp()
  {
    var fitted = WindowPlacement.Fit(new PixelRect(160, 100, 1400, 1108), Work, 400, 300);
    Assert.Equal(new PixelRect(160, 0, 1400, 996), fitted);
  }

  [Fact]
  public void AWindowAboveTheTopEdgeMovesDownWithItsSizeKept()
  {
    var fitted = WindowPlacement.Fit(new PixelRect(550, -97, 1435, 1190), new PixelRect(0, 0, 1920, 1200), 1120, 840);
    Assert.Equal(new PixelRect(485, 0, 1435, 1190), fitted);
  }

  [Fact]
  public void AWindowPastTheRightEdgeMovesLeft()
  {
    var fitted = WindowPlacement.Fit(new PixelRect(900, 10, 1082, 700), Work, 400, 300);
    Assert.Equal(new PixelRect(838, 10, 1082, 700), fitted);
  }

  [Fact]
  public void AWindowFollowsAWorkAreaThatDoesNotStartAtZero()
  {
    var secondScreen = new PixelRect(-1920, 0, 1920, 1040);
    var fitted = WindowPlacement.Fit(new PixelRect(-2100, 600, 800, 700), secondScreen, 400, 300);
    Assert.Equal(new PixelRect(-1920, 340, 800, 700), fitted);
  }

  [Fact]
  public void ATooLargeWindowShrinksButNeverBelowItsMinimum()
  {
    var fitted = WindowPlacement.Fit(new PixelRect(0, 0, 1400, 1100), new PixelRect(0, 0, 1000, 700), 640, 480);
    Assert.Equal(new PixelRect(0, 0, 1000, 700), fitted);
    var tight = WindowPlacement.Fit(new PixelRect(0, 0, 1400, 1100), new PixelRect(0, 0, 1000, 400), 640, 480);
    Assert.Equal(480, tight.Height);
  }

  [Fact]
  public void AMinimumLargerThanTheWorkAreaPinsTheTopLeftToTheWorkArea()
  {
    var fitted = WindowPlacement.Fit(new PixelRect(300, 200, 1330, 1000), new PixelRect(20, 30, 1000, 400), 1330, 840);
    Assert.Equal(new PixelRect(20, 30, 1330, 840), fitted);
  }

  private static (double Width, double Height) ReadMainWindowMinimum()
  {
    var root = new DirectoryInfo(AppContext.BaseDirectory);
    while (root is not null && !File.Exists(Path.Combine(root.FullName, "BookSplice.slnx"))) root = root.Parent;
    Assert.NotNull(root);
    var xaml = File.ReadAllText(Path.Combine(root.FullName, "src", "BookSplice.Gui", "MainWindow.xaml"));
    var match = System.Text.RegularExpressions.Regex.Match(xaml, "MinWidth=\"(\\d+)\" MinHeight=\"(\\d+)\"");
    Assert.True(match.Success);
    return (double.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), double.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture));
  }
}
