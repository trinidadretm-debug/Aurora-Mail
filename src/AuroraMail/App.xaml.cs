using AuroraMail.Data;
using AuroraMail.Services;
using H.NotifyIcon;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;

namespace AuroraMail;

public partial class App : Application
{
    public static MainWindow? Main { get; private set; }
    public static DispatcherQueue UI { get; private set; } = null!;
    /// <summary>true solo cuando el usuario elige "Salir por completo".</summary>
    public static bool IsExiting { get; private set; }

    public App()
    {
        // WebView2 necesita una carpeta con permisos de escritura (la app puede estar en Archivos de programa).
        Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", Path.Combine(AppPaths.DataDir, "WebView2"));
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            Log(e.Exception);
            e.Handled = true; // un error puntual no debe cerrar el cliente de correo
        };
        TaskScheduler.UnobservedTaskException += (_, e) => { Log(e.Exception); e.SetObserved(); };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        UI = DispatcherQueue.GetForCurrentThread();
        BackupService.ApplyPendingRestore(); // antes de abrir la base de datos y los ajustes
        SettingsService.Load();
        Helpers.L.Init(SettingsService.ResolveLanguage());
        AppPaths.CleanTemp();
        MailDbContext.Initialize();
        NotificationService.Register();
        // Después de registrar: el acceso directo lleva la AUMID y el activador COM de las notificaciones
        // (sin él Windows no muestra los banners ni entrega los clics en sus botones).
        ShellIntegration.EnsureStartMenuShortcut();
        StartupService.Apply(SettingsService.Current.StartWithWindows);

        ThemeService.ApplyAccent(SettingsService.Current.AccentHex); // antes de crear la ventana
        Main = new MainWindow();
        TrayService.Initialize(Main);

        bool startInTray = Environment.GetCommandLineArgs().Contains("--tray");
        var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
        if (activation.Kind == ExtendedActivationKind.AppNotification &&
            activation.Data is AppNotificationActivatedEventArgs notif)
        {
            startInTray = false;
            NotificationService.HandleLaunchActivation(notif);
        }

        if (!startInTray) Main.Activate();
        else if (!SettingsService.Current.BackgroundSync) _ = MailService.SetPausedAsync(true); // empieza en pausa hasta abrir la ventana
        MailService.StartAll();
        OutboxService.Start();
        MetaService.StartReminders();
#if DEBUG
        if (Environment.GetCommandLineArgs().Contains("--selftest")) _ = Task.Run(SelfTest.RunAsync);
        if (Environment.GetCommandLineArgs().Contains("--uitest")) _ = UiTest.RunAsync();
#endif
    }

    /// <summary>Alguien volvió a abrir la app: traemos al frente la instancia que ya está en la bandeja.</summary>
    public static void OnRedirectedActivation(AppActivationArguments e) =>
        UI?.TryEnqueue(() => Main?.ShowAndFocus());

    /// <summary>Volver a abrir la app al cerrarla (restaurar copia, cambiar de idioma).</summary>
    public static bool RestartOnExit { get; set; }

    public static async void ExitApp()
    {
        if (IsExiting) return;
        IsExiting = true;
        try
        {
            // Nada de lo escrito o pendiente se pierde: lo que no dé tiempo a enviar queda en disco para el próximo arranque.
            await Views.ComposeWindow.SaveAllOpenAsync().WaitAsync(TimeSpan.FromSeconds(4));
            Main?.Hide();
            if (Main != null) await Main.VM.CommitDeferredAsync().WaitAsync(TimeSpan.FromSeconds(4));
            await OutboxService.FlushOnExitAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception ex) { Log(ex); }
        TrayService.Dispose();
        NotificationService.Unregister();
        try { await MailService.StopAllAsync().WaitAsync(TimeSpan.FromSeconds(4)); } catch { }
        VpnService.Shutdown();
        if (RestartOnExit) { AppInstance.Restart(""); return; }
        Main?.Close();
        Current.Exit();
    }

    /// <summary>Registro de diagnóstico (%LocalAppData%\AuroraMail\aurora.log, se recorta a ~1 MB).</summary>
    public static void Trace(string message)
    {
        try
        {
            var path = Path.Combine(AppPaths.DataDir, "aurora.log");
            if (File.Exists(path) && new FileInfo(path).Length > 1_000_000) File.Delete(path);
            File.AppendAllText(path, $"[{DateTime.Now:HH:mm:ss}] {message}\n");
        }
        catch { }
    }

    public static void Log(Exception ex)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            File.AppendAllText(Path.Combine(AppPaths.DataDir, "error.log"), $"[{DateTime.Now:u}] {ex}\n\n");
        }
        catch { }
    }
}
