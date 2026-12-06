using System.IO;
using System.Windows;
using BookSplice.Core.Settings;
using BookSplice.Gui.Diagnostics;
using BookSplice.Gui.Notifications;
using BookSplice.Gui.Bootstrap;
using BookSplice.Gui.ViewModels;
using BookSplice.Gui.Views;
using BookSplice.Gui.Updates;
using BookSplice.Updates.Handover;
using BookSplice.Updates.Policy;
using BookSplice.Updates.Windows;

namespace BookSplice.Gui;

[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "OnExit disposes the update composition and lease.")]
public partial class App : Application
{
  private GuiInstanceLease? _lease;
  private UpdateComposition? _updates;
  private ToastRegistrar? _toasts;
  private IDisposable? _toastServer;
  private string _applicationDirectory = AppContext.BaseDirectory;
  private UpdatePreferencesStore? _preferenceStore;
  private UpdatePreferences? _preferences;
  private CrashHandler _crash = null!;
  private string? _dataRoot;

  protected override async void OnStartup(StartupEventArgs e)
  {
    base.OnStartup(e);
    WindowPlacement.RegisterForAllWindows();
    var selfCheck = e.Args is ["--update-self-check", ..];
    var candidate = e.Args is ["--update-candidate", ..];
    _dataRoot = TryResolveDataRoot();
    _crash = new CrashHandler(
      () => _dataRoot is null ? null : new CrashReportStore(CrashReportStore.DirectoryFor(_dataRoot)),
      new WpfCrashUi(ActiveJobRegistry.Shared), ActiveJobRegistry.Shared,
      candidate ? CrashLaunchMode.UpdateCandidate : CrashLaunchMode.Normal, () => PackagedIdentity.Version);
    if (!selfCheck)
    {
      DispatcherUnhandledException += (_, args) =>
      {
        args.Handled = true;
        _crash.HandleDispatcher(args.Exception);
      };
      AppDomain.CurrentDomain.UnhandledException += (_, args) => _crash.HandleAppDomain(args.ExceptionObject);
    }
    if (e.Args.Length != 0 && e.Args[0].StartsWith("--update-", StringComparison.Ordinal))
    {
      try
      {
        if (e.Args is ["--update-self-check", var pipeName, var expectedVersion])
        {
          var isolatedRoot = Environment.GetEnvironmentVariable("BOOKSPLICE_LOCAL_APP_DATA") ?? "";
          if (!System.IO.Path.IsPathFullyQualified(isolatedRoot)) throw new InvalidDataException("Isolated data root is missing.");
          Shutdown(await UpdateSelfCheck.RunAsync(pipeName, expectedVersion, isolatedRoot,
            CancellationToken.None));
          return;
        }
        if (e.Args is ["--update-candidate", var encoded])
        {
          var request = CandidateStartupRequest.Parse(encoded, PackagedIdentity.Matches);
          _dataRoot = request.DataRoot;
          var active = await RestrictedStartup.RunCandidateAsync(request,
            window => { MainWindow = window; window.Show(); },
            lease => _lease = lease, CancellationToken.None);
          _crash.MarkUpdateCommitted();
          CreateUpdates(request.DataRoot);
          AttachUpdates(active);
          active.UseQueue(request.DataRoot);
          MainWindow = active;
          ShutdownMode = ShutdownMode.OnMainWindowClose;
          return;
        }
      }
      catch { Shutdown(1); return; }
      Shutdown(1);
      return;
    }
    try
    {
      var root = LocalRoot();
      var dataRoot = System.IO.Path.Combine(System.IO.Path.GetFullPath(root), "BookSplice");
      CreateUpdates(dataRoot);
      if (_updates!.TryForwardDirectLaunch()) { Shutdown(); return; }
      _lease = GuiStartup.AcquireLease(dataRoot, message =>
        MessageBox.Show(message, "BookSplice", MessageBoxButton.OK, MessageBoxImage.Information));
      if (_lease is null) { Shutdown(); return; }
      var host = new AppHost(root);
      var store = host.Settings;
      var startup = await new StartupService(store, profiles: host.Profiles).LoadAsync();
      if (startup.IsBlocked)
      {
        MessageBox.Show(startup.Message, "BookSplice settings", MessageBoxButton.OK, MessageBoxImage.Error);
        Shutdown(1);
        return;
      }
      var settings = startup.Settings!;
      if (startup.RequiresSetup)
      {
        if (!string.IsNullOrEmpty(startup.Message)) MessageBox.Show(startup.Message, "BookSplice", MessageBoxButton.OK, MessageBoxImage.Information);
        var model = new FirstLaunchViewModel(new FirstLaunchService(store, profiles: host.Profiles), settings, host.Profiles);
        if (new FirstLaunchWindow(model).ShowDialog() != true) { Shutdown(); return; }
        settings = model.SavedSettings!;
      }
      var mediaTools = Environment.GetEnvironmentVariable("BOOKSPLICE_FFMPEG_DIR");
      if (string.IsNullOrWhiteSpace(mediaTools)) mediaTools = System.IO.Path.Combine(AppContext.BaseDirectory, "tools", "ffmpeg");
      var services = await Task.Run(() => host.CreateServices(mediaTools));
      var window = new MainWindow(store, settings, services);
      AttachUpdates(window);
      window.UseHistory(System.IO.Path.Combine(dataRoot, "logs"));
      window.UseQueue(dataRoot);
      MainWindow = window;
      ShutdownMode = ShutdownMode.OnMainWindowClose;
      MainWindow.Show();
      ShowCrashNotice(window, dataRoot);
    }
    catch (Exception exception)
    {
      _crash.HandleStartup(exception);
      MessageBox.Show($"BookSplice could not start. {exception.Message}", "BookSplice", MessageBoxButton.OK, MessageBoxImage.Error);
      Shutdown(1);
    }
  }

  private static string LocalRoot()
  {
    var root = Environment.GetEnvironmentVariable("BOOKSPLICE_LOCAL_APP_DATA");
    return string.IsNullOrWhiteSpace(root) ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) : root;
  }

  private static string? TryResolveDataRoot()
  {
    try { return System.IO.Path.Combine(System.IO.Path.GetFullPath(LocalRoot()), "BookSplice"); }
    catch { return null; }
  }

  private static void ShowCrashNotice(Window owner, string dataRoot)
  {
    try
    {
      var store = new CrashReportStore(CrashReportStore.DirectoryFor(dataRoot));
      var notice = CrashNoticeViewModel.TryCreate(CrashLaunchMode.Normal, store,
        [dataRoot, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), AppContext.BaseDirectory]);
      if (notice is null || new CrashNoticeWindow { Owner = owner }.ShowDialog() != true) return;
      var summary = new CrashSummaryWindow(notice.SummaryText) { Owner = owner };
      summary.Loaded += (_, _) => notice.MarkReviewed();
      summary.ShowDialog();
    }
    catch { }
  }

  private void CreateUpdates(string dataRoot)
  {
    _applicationDirectory = ResolveApplicationDirectory();
    _preferenceStore = new UpdatePreferencesStore(dataRoot);
    _preferences = _preferenceStore.Load();
    _updates = new UpdateComposition(dataRoot, _applicationDirectory, PackagedIdentity.Version,
      new MemoryCheckState { LastSuccess = _preferences.LastSuccess });
  }

  // A launch through a junction or symlink must find the same installation as the real folder.
  private static string ResolveApplicationDirectory() => OperatingSystem.IsWindows() ?
    FinalPath.ResolveDirectory(AppContext.BaseDirectory) : System.IO.Path.GetFullPath(AppContext.BaseDirectory);

  private void AttachUpdates(MainWindow window)
  {
    if (PackagedIdentity.Version is { } version)
    {
      var toasts = _toasts = new ToastRegistrar(ToastRegistration.ForCurrentUser(ToastIdentity.Current),
        Environment.ProcessPath);
      window.UseNotifications(toasts);
      _updates!.BeforeRollbackHandOff = toasts.Retire;
      window.UseUpdates(_updates!, _preferenceStore!, _preferences!, version,
        _applicationDirectory);
      _updates!.RefreshLauncherSoon(launcher => Dispatcher.BeginInvoke(() => UseToastLauncher(window, launcher)));
    }
  }

  // Clicks from the notification list reach this running window through its own class object; with
  // BookSplice closed, Windows starts the stable launcher instead.
  private void UseToastLauncher(MainWindow window, string launcher)
  {
    _toasts!.UseLauncher(launcher);
    if (_toastServer is not null || _toasts.Retired) return;
    try
    {
      var identity = ToastIdentity.Current;
      _toastServer = ToastActivationServer.Start(identity.ActivatorClsid, identity.AppUserModelId,
        token => window.Dispatcher.BeginInvoke(() => window.ShowToastResult(token)));
    }
    catch (Exception error)
    {
      // Without it a click from the list does nothing while BookSplice runs; nothing else depends on it.
      System.Diagnostics.Trace.TraceWarning($"Toast activation server failed: {error.Message}");
    }
  }

  protected override void OnExit(ExitEventArgs e)
  {
    _toastServer?.Dispose();
    _updates?.Dispose();
    _lease?.Dispose();
    base.OnExit(e);
  }
}
