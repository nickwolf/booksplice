using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using BookSplice.Core.Analysis;
using BookSplice.Core.Execution;
using BookSplice.Core.Metadata;
using BookSplice.Core.Presets;
using BookSplice.Core.Settings;
using BookSplice.Gui.ViewModels;
using BookSplice.Gui.Views;

namespace BookSplice.Gui.Tests;

[Collection("WPF")]
public sealed class DialogKeyboardTests
{
  public static TheoryData<string> DialogNames => new()
  {
    "MetadataEditor", "EditCopy", "BookGroupPreview", "ImportChoice", "PresetName", "PresetExport", "CrashSummary", "CrashNotice", "Settings"
  };

  [Theory]
  [MemberData(nameof(DialogNames))]
  public void EveryDialogHasOneCancelButtonAndNoTwoAccessKeysClash(string name) => DispatcherTestHost.Run(_ =>
  {
    var root = Directory.CreateTempSubdirectory("booksplice-dialog-keys-").FullName;
    try
    {
      var window = Create(name, root);
      window.ShowInTaskbar = false;
      window.WindowStartupLocation = WindowStartupLocation.Manual;
      window.Left = -10000;
      window.Top = -10000;
      try
      {
        window.Show();
        window.UpdateLayout();
        var buttons = Descendants<Button>(window).ToArray();
        Assert.Single(buttons, button => button.IsCancel);
        Assert.Contains(buttons, button => button.IsDefault);
        Assert.True(buttons.Single(button => button.IsCancel).IsEnabled);
        var keys = AccessKeys(window).ToArray();
        Assert.Equal(keys.Length, keys.Distinct().Count());
      }
      finally { window.Close(); }
    }
    finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    return Task.CompletedTask;
  });

  [Fact]
  public void TheSelectedBooksCancelButtonHasAnAccessKeyAndIsReachableByTab() => DispatcherTestHost.Run(async _ =>
  {
    var root = Directory.CreateTempSubdirectory("booksplice-cancel-key-").FullName;
    try
    {
      var window = new MainWindow(new JsonSettingsStore(root), AppSettings.Defaults)
      { DataContext = new MainWindowViewModel(new QueueTests.Analyzer(), new NoConversion(), AppSettings.Defaults), ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000, Top = -10000 };
      try
      {
        window.Show();
        var model = (MainWindowViewModel)window.DataContext;
        await model.AddAsync(Path.GetFullPath("running"));
        var item = model.Items[0];
        await model.ResolveOrderAsync(item, BookSplice.Core.Ordering.OrderCandidateId.NaturalPath);
        ((ListBox)window.FindName("Queue")).SelectedItem = item;
        item.IsBusy = true;
        window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
        window.UpdateLayout();
        try
        {
          var cancel = (Button)window.FindName("CancelSelectedButton");
          Assert.True(cancel.IsVisible);
          Assert.Equal("Cance_l", cancel.Content);
          Assert.True(cancel.Focusable);
          Assert.True(cancel.IsTabStop);
          Assert.True(cancel.IsEnabled);
          Assert.True(AccessKeyManager.IsKeyRegistered(null, "L"));
        }
        finally { item.IsBusy = false; }
      }
      finally { window.Close(); }
    }
    finally { try { Directory.Delete(root, true); } catch (IOException) { } }
  });

  private static Window Create(string name, string root) => name switch
  {
    "MetadataEditor" => new MetadataEditorWindow("Made Up Tale", []),
    "EditCopy" => new EditCopyWindow("Made Up Tale", new EditCopyViewModel(Path.Combine(root, "book.m4b"), Probe(), [new(0, "One")], MetadataProfiles.GenericMp4)),
    "BookGroupPreview" => new BookGroupPreviewWindow(new BookGroupPreviewViewModel(root)),
    "ImportChoice" => new ImportChoiceWindow([Path.Combine(root, "01.mp3")]),
    "PresetName" => new PresetNameWindow("Save", "Name", "", offerOptional: true),
    "PresetExport" => new PresetExportWindow(new PresetsViewModel(new PresetStore(Path.Combine(root, PresetStore.FileName))), []),
    "CrashSummary" => new CrashSummaryWindow("summary"),
    "CrashNotice" => new CrashNoticeWindow(),
    "Settings" => new FirstLaunchWindow(new FirstLaunchViewModel(new FirstLaunchService(new JsonSettingsStore(root)), AppSettings.Defaults)),
    _ => throw new ArgumentOutOfRangeException(nameof(name))
  };

  private sealed class NoConversion : IConversionService
  {
    public Task<ConversionServiceResult> ConvertAsync(ConversionRequest request, CancellationToken cancellationToken, IProgress<ConversionProgress>? progress = null) => throw new NotSupportedException();
  }

  private static MediaProbeResult Probe() => new([], [], [], new TagCollection(new Dictionary<string, string> { ["title"] = "Made Up Tale" }), new Dictionary<string, string>(), []);

  private static IEnumerable<string> AccessKeys(Window window)
  {
    foreach (var element in Descendants<DependencyObject>(window))
    {
      var label = element switch { HeaderedContentControl headered => headered.Header, ContentControl content => content.Content, _ => null };
      if (label is string text && text.IndexOf('_', StringComparison.Ordinal) is var at and >= 0 && at + 1 < text.Length)
        yield return char.ToUpperInvariant(text[at + 1]).ToString();
    }
  }

  private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
  {
    foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
    {
      if (child is T match) yield return match;
      foreach (var descendant in Descendants<T>(child)) yield return descendant;
    }
  }
}
