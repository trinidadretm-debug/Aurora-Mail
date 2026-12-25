using AuroraMail.Helpers;
using AuroraMail.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace AuroraMail.Views;

/// <summary>Vista previa de PDF, imágenes y texto sin abrir otro programa. Solo carga ese archivo.</summary>
public sealed class PreviewWindow : Window
{
    public PreviewWindow(string path, Action save)
    {
        Title = Path.GetFileName(path);
        SystemBackdrop = new MicaBackdrop();
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "aurora.ico"));
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1000, 820));
        var web = new WebView2();
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Padding = new Thickness(10, 6, 10, 6) };
        var b = new Button { Content = L.T("Guardar en Descargas") };
        b.Click += (_, _) => save();
        bar.Children.Add(b);
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.Children.Add(bar);
        Grid.SetRow(web, 1);
        root.Children.Add(web);
        Content = root;
        ThemeService.Register(this);
        Closed += (_, _) => web.Close();
        root.Loaded += async (_, _) =>
        {
            try
            {
                await web.EnsureCoreWebView2Async();
                var core = web.CoreWebView2;
                var file = new Uri(path).AbsoluteUri;
                core.Settings.AreDevToolsEnabled = false;
                core.Settings.IsWebMessageEnabled = false;
                Helpers.RemoteContent.Attach(core, () => false); // un PDF no puede avisar de que lo has abierto
                core.NavigationStarting += (_, e) => { if (e.Uri != file) e.Cancel = true; };
                core.NewWindowRequested += (_, e) => e.Handled = true;
                core.Navigate(file);
            }
            catch (Exception ex) { App.Log(ex); root.Children.Add(new TextBlock { Text = L.T("No se pudo mostrar: ") + ex.Message }.Also(t => Grid.SetRow(t, 1))); }
        };
    }
}
