using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;

namespace AuroraMail;

/// <summary>
/// Punto de entrada propio para garantizar UNA sola instancia:
/// si la app ya está en la bandeja, se le redirige la activación y esta instancia termina.
/// </summary>
public static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        // Identidad fija (notificaciones, barra de tareas) antes de cualquier otra cosa.
        AuroraMail.Services.ShellIntegration.SetProcessAppId();

        var mainInstance = AppInstance.FindOrRegisterForKey("AuroraMail.Main" + Data.AppPaths.Suffix);
        if (!mainInstance.IsCurrent)
        {
            var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
            // La redirección no puede esperar en el hilo STA: se hace en otro hilo.
            Task.Run(() => mainInstance.RedirectActivationToAsync(activation).AsTask()).Wait();
            return 0;
        }

        mainInstance.Activated += (_, e) => App.OnRedirectedActivation(e);

        Application.Start(p =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            new App();
        });
        return 0;
    }
}
