using AuroraMail.Helpers;
using System.Text.Json;
using AuroraMail.Data;
using AuroraMail.Models;
using AuroraMail.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Shapes;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace AuroraMail.Views;

/// <summary>Ventana Redactar: se pueden abrir varias a la vez. Editor enriquecido con WebView2 (contenteditable).</summary>
public sealed partial class ComposeWindow : Window
{
    private static List<(string Name, string Address)>? _contacts;
    private static readonly string DraftDir = System.IO.Path.Combine(AppPaths.DataDir, "drafts");
    /// <summary>Archivos de recuperación de las ventanas Redactar abiertas ahora (no se ofrecen como "sin enviar").</summary>
    private static readonly HashSet<string> OpenRecoveryFiles = new(StringComparer.OrdinalIgnoreCase);

    private readonly Draft _draft;
    private readonly List<Account> _accounts;
    private readonly string _recoveryFile;
    private bool _editorReady, _sent, _closingConfirmed, _busy;
    internal static readonly List<ComposeWindow> OpenWindows = new();
    /// <summary>Avisos de recuperación pospuestos en esta sesión (se cerraron con la X): el borrador no se borra.</summary>
    private static readonly HashSet<string> Postponed = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _autosave = new() { Interval = TimeSpan.FromSeconds(20) };
    private string? _recoverCandidate;

    public ComposeWindow(Draft draft, List<Account> accounts)
    {
        InitializeComponent();
        _draft = draft;
        _accounts = accounts;
        _recoveryFile = System.IO.Path.Combine(DraftDir, Guid.NewGuid().ToString("N") + ".json");

        SystemBackdrop = new Microsoft.UI.Xaml.Media.MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBar);
        AppWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "aurora.ico"));
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        int w = Math.Min(860, area.Width - 40), h = Math.Min(780, area.Height - 40);
        AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - w) / 2 + 40, area.Y + (area.Height - h) / 2, w, h));
        ThemeService.Register(this);
        Root.ActualThemeChanged += (_, _) => _ = ApplyEditorThemeAsync();

        foreach (var a in accounts)
        {
            var item = new ComboBoxItem { Tag = a.Id };
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            sp.Children.Add(new Ellipse { Width = 9, Height = 9, Fill = ThemeService.Brush(a.ColorHex), VerticalAlignment = VerticalAlignment.Center });
            sp.Children.Add(new TextBlock { Text = string.IsNullOrWhiteSpace(a.DisplayName) ? a.Email : $"{a.DisplayName} <{a.Email}>" });
            item.Content = sp;
            FromBox.Items.Add(item);
            if (a.Id == draft.AccountId) FromBox.SelectedItem = item;
        }
        if (FromBox.SelectedIndex < 0 && FromBox.Items.Count > 0) FromBox.SelectedIndex = 0;
        FillSignatureOptions(DetectSignature(draft.Html)); // por defecto: Sin firma

        ToBox.Text = draft.To;
        CcBox.Text = draft.Cc;
        BccBox.Text = draft.Bcc;
        SubjectBox.Text = draft.Subject;
        if (!string.IsNullOrEmpty(draft.Cc) || !string.IsNullOrEmpty(draft.Bcc)) CcToggle_Click(this, new RoutedEventArgs());
        foreach (var p in draft.Attachments) AddAttachmentChip(p);
        UpdateTitle();

        // Borradores no enviados de sesiones anteriores (cierre inesperado). No se ofrecen los de otras
        // ventanas Redactar abiertas; los de más de 90 días se limpian; cerrar el aviso con la X lo deja para la próxima vez.
        lock (OpenRecoveryFiles) OpenRecoveryFiles.Add(_recoveryFile);
        OpenWindows.Add(this);
        Closed += (_, _) => { OpenWindows.Remove(this); _autosave.Stop(); lock (OpenRecoveryFiles) OpenRecoveryFiles.Remove(_recoveryFile); };
        RecoverBar.IsOpen = false;
        if (string.IsNullOrEmpty(draft.Subject) && string.IsNullOrEmpty(draft.Html) && Directory.Exists(DraftDir))
        {
            foreach (var old in Directory.GetFiles(DraftDir, "*.json").Where(f => File.GetLastWriteTime(f) < DateTime.Now.AddDays(-90)))
                try { File.Delete(old); } catch { }
            string[] open;
            lock (OpenRecoveryFiles) open = OpenRecoveryFiles.ToArray();
            _recoverCandidate = Directory.GetFiles(DraftDir, "*.json")
                .Where(f => !open.Contains(f, StringComparer.OrdinalIgnoreCase) && !Postponed.Contains(f))
                .OrderByDescending(File.GetLastWriteTime).FirstOrDefault();
            RecoverBar.IsOpen = _recoverCandidate != null;
            RecoverBar.CloseButtonClick += (_, _) =>
            {
                if (_recoverCandidate != null) Postponed.Add(_recoverCandidate);
                _recoverCandidate = null;
            };
        }

        AppWindow.Closing += AppWindow_Closing;
        _autosave.Tick += async (_, _) => await AutosaveAsync();
        _autosave.Start();
        Root.Loaded += async (_, _) => await InitEditorAsync();
        _ = LoadContactsAsync();
    }

    private Account CurrentAccount =>
        _accounts.FirstOrDefault(a => a.Id == (int)((FromBox.SelectedItem as ComboBoxItem)?.Tag ?? 0)) ?? _accounts[0];

    private void UpdateTitle()
    {
        var t = string.IsNullOrWhiteSpace(SubjectBox.Text) ? L.T("Nuevo mensaje") : SubjectBox.Text;
        WindowTitle.Text = t;
        AppWindow.Title = t + " – Aurora Mail";
    }

    private void SubjectBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateTitle();

    private async void FromBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Cambió la cuenta de envío: se mantiene el tipo de firma si la nueva cuenta lo tiene.
        if (SignatureBox == null || SignatureBox.Items.Count == 0) return;
        FillSignatureOptions(SelectedSignature);
        if (_editorReady) await ApplySignatureAsync();
    }

    /// <summary>¿Qué firma trae ya el HTML? (borrador recuperado, envío deshecho…)</summary>
    private static string DetectSignature(string? html) =>
        html == null ? "none"
        : html.Contains("<div class=\"aurora-signature\"") ? "pro"
        : html.Contains("<p class=\"aurora-signature\"") ? "simple" : "none";

    private void CcToggle_Click(object sender, RoutedEventArgs e)
    {
        CcLabel.Visibility = CcBox.Visibility = BccLabel.Visibility = BccBox.Visibility = Visibility.Visible;
        CcToggle.Visibility = Visibility.Collapsed;
        Grid.SetColumnSpan(ToBox, 2);
    }

    // ---------- Editor ----------

    private async Task InitEditorAsync()
    {
        try
        {
            await Editor.EnsureCoreWebView2Async();
            var core = Editor.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.WebMessageReceived += (s, e) =>
            {
                if (e.TryGetWebMessageAsString() == "send") Send_Click(this, new RoutedEventArgs());
            };
            Helpers.RemoteContent.Attach(core, () => _draft.AllowRemoteImages);
            // Solo navega la propia app (LoadEditorAsync): ni enlaces ni redirecciones del correo citado.
            core.NavigationStarting += (s, e) => { if (_allowNavigation) _allowNavigation = false; else e.Cancel = true; };
            core.NewWindowRequested += (s, e) => e.Handled = true;
            string body = _draft.Html;
            if (string.IsNullOrEmpty(body))
            {
                body = "<p><br></p>"; // sin firma por defecto: se elige con el selector «Firma»
            }
            await LoadEditorAsync(body);
            if (!_draft.AllowRemoteImages && RemoteImg.IsMatch(body)) StatusText.Text = L.T("Imágenes remotas del original bloqueadas por privacidad.");
            await ApplyEditorThemeAsync();
            Editor.Focus(FocusState.Programmatic);
        }
        catch (Exception ex)
        {
            App.Log(ex);
            StatusText.Text = L.T("No se pudo iniciar el editor (WebView2 Runtime).");
        }
    }

    private bool _allowNavigation;
    private static readonly System.Text.RegularExpressions.Regex RemoteImg = new("<img[^>]+src\\s*=\\s*[\"']?https?:", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>Carga el contenido y espera a que el editor esté listo de verdad.</summary>
    private async Task LoadEditorAsync(string body)
    {
        _editorReady = false;
        var done = new TaskCompletionSource<bool>();
        void OnDone(Microsoft.Web.WebView2.Core.CoreWebView2 s, Microsoft.Web.WebView2.Core.CoreWebView2NavigationCompletedEventArgs e) => done.TrySetResult(e.IsSuccess);
        Editor.CoreWebView2.NavigationCompleted += OnDone;
        try
        {
            _allowNavigation = true;
            Editor.CoreWebView2.NavigateToString(EditorHtml(body));
            if (!await done.Task.WaitAsync(TimeSpan.FromSeconds(30))) throw new InvalidOperationException(L.T("El editor no cargó el mensaje."));
            _editorReady = true;
        }
        finally { Editor.CoreWebView2.NavigationCompleted -= OnDone; }
    }

    private string EditorHtml(string body)
    {
        // Política de seguridad: solo se ejecuta nuestro script (el del nonce). El correo citado no puede ejecutar
        // código, enviar datos ni pulsar «Enviar» por su cuenta.
        var nonce = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
        var csp = $"default-src 'none'; script-src 'nonce-{nonce}'; style-src 'unsafe-inline'; img-src data: https: http:; font-src data:; base-uri 'none'; form-action 'none'";
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        return "<!DOCTYPE html><html><head><meta charset=\"utf-8\"><meta http-equiv=\"Content-Security-Policy\" content=\"" + csp + "\"><style id=\"theme\">" + ThemeCss(dark) + "</style><style>" +
               "html,body{margin:0;height:100%;}body{font-family:'Segoe UI Variable Text','Segoe UI',sans-serif;font-size:14px;line-height:1.5;}" +
               "#ed{min-height:calc(100% - 28px);padding:14px 18px;outline:none;overflow-wrap:anywhere;}#ed img{max-width:100%;}" +
               "blockquote{margin:0 0 0 .8ex;padding-left:1ex;border-left:2px solid " + SettingsService.Current.AccentHex + ";}" +
               "::-webkit-scrollbar{width:10px}::-webkit-scrollbar-thumb{background:#8884;border-radius:5px}</style></head>" +
               "<body><div id=\"ed\" contenteditable=\"true\" spellcheck=\"true\">" + body + "</div>" +
               "<script nonce=\"" + nonce + "\">const ed=document.getElementById('ed');ed.focus();" +
               // Parte escrita por el usuario = nodos antes de la cita del mensaje original (y sin la firma «--»)
               "function userNodes(){const out=[];for(const n of Array.from(ed.childNodes)){if(n.nodeType===1&&(n.tagName==='BLOCKQUOTE'||(n.classList&&n.classList.contains('aurora-signature'))||(n.querySelector&&n.querySelector('blockquote,.aurora-signature'))))break;" +
               "const t=(n.textContent||'').trim();if(t.startsWith('--')&&out.length)break;out.push(n);}return out;}" +
               "function setSignature(html){ed.querySelectorAll('.aurora-signature').forEach(s=>{if(!s.closest('blockquote'))s.remove();});" +
               "if(!html)return;let ref=null;for(const n of Array.from(ed.childNodes)){if(n.nodeType===1&&(n.tagName==='BLOCKQUOTE'||(n.querySelector&&n.querySelector('blockquote')))){ref=n;break;}}" +
               "const tmp=document.createElement('div');tmp.innerHTML=html;for(const c of Array.from(tmp.childNodes))ed.insertBefore(c,ref);}" +
               "function userOnly(){return userNodes().map(n=>n.nodeType===1?n.innerText:n.textContent).join('\\n').trim();}" +
               "function userText(){const s=window.getSelection().toString();if(s.trim())return JSON.stringify({sel:true,text:s});" +
               "return JSON.stringify({sel:false,text:userNodes().map(n=>n.nodeType===1?n.innerText:n.textContent).join('\\n').trim()});}" +
               "function replaceUser(html,sel){ed.focus();if(sel){document.execCommand('insertHTML',false,html);return;}" +
               "const nodes=userNodes();const tmp=document.createElement('div');tmp.innerHTML=html;const ref=nodes.length?nodes[nodes.length-1].nextSibling:ed.firstChild;" +
               "nodes.forEach(n=>n.remove());for(const c of Array.from(tmp.childNodes))ed.insertBefore(c,ref);}" +
               "document.addEventListener('drop',e=>{if(e.dataTransfer&&e.dataTransfer.files.length){e.preventDefault();}});" +
               // El WebView se queda con el teclado: Ctrl+Enter (enviar) se reenvía a la app.
               "document.addEventListener('keydown',e=>{if(e.ctrlKey&&e.key==='Enter'){e.preventDefault();window.chrome.webview.postMessage('send');}});</script></body></html>";
    }

    private static string ThemeCss(bool dark) => dark
        // Fondo blanco solo en el editor oscuro para que los logos oscuros se vean (no se envía en el correo).
        ? "body{background:#12151B;color:#E8EAF0;}a{color:#8B9CFF;}#ed img{background:#fff;border-radius:6px;padding:4px;}" +
          "#ed div.aurora-signature{background:#fff;border-radius:10px;padding:10px 14px;display:inline-block}"
        : "body{background:#FFFFFF;color:#151821;}a{color:#1a5fd6;}";

    private async Task ApplyEditorThemeAsync()
    {
        if (!_editorReady) return;
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        Editor.DefaultBackgroundColor = ThemeService.ToColor(dark ? "#12151B" : "#FFFFFF");
        await Exec($"document.getElementById('theme').textContent={JsonSerializer.Serialize(ThemeCss(dark))};");
    }

    private async Task<string> Exec(string script)
    {
        if (!_editorReady) return "";
        try { return await Editor.CoreWebView2.ExecuteScriptAsync(script); } catch { return ""; }
    }

    /// <summary>¿Ha escrito algo el usuario? (sin contar la firma automática ni la cita del original).</summary>
    private async Task<bool> HasUserTextAsync()
    {
        try { return !string.IsNullOrWhiteSpace(JsonSerializer.Deserialize<string>(await Exec("userOnly()"))); }
        catch { return true; } // ante la duda, preguntar antes de perder nada
    }

#if DEBUG
    internal Task<string> TestEval(string js) => Editor.CoreWebView2.ExecuteScriptAsync(js).AsTask();
    internal void TestClose() { _closingConfirmed = true; DeleteRecovery(); Close(); }
    internal bool TestReady => _editorReady;
#endif

    /// <summary>Contenido del editor, o null si no responde (nunca se toma por un mensaje vacío).</summary>
    private async Task<(string html, string text)?> GetContentAsync()
    {
        if (!_editorReady) return null;
        try
        {
            var html = JsonSerializer.Deserialize<string>(await Editor.CoreWebView2.ExecuteScriptAsync("document.getElementById('ed').innerHTML"));
            var text = JsonSerializer.Deserialize<string>(await Editor.CoreWebView2.ExecuteScriptAsync("document.getElementById('ed').innerText"));
            return html == null || text == null ? null : (html, text);
        }
        catch (Exception ex) { App.Log(ex); return null; }
    }

    private async void Format_Click(object sender, RoutedEventArgs e)
    {
        var cmd = (sender as FrameworkElement)?.Tag as string;
        await Exec($"document.getElementById('ed').focus();document.execCommand('{cmd}',false,null);");
    }

    private async void Link_Click(object sender, RoutedEventArgs e)
    {
        var box = new TextBox { PlaceholderText = "https://…" };
        var dlg = new ContentDialog
        {
            XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme, Title = L.T("Insertar enlace"), Content = box,
            PrimaryButtonText = L.T("Insertar"), CloseButtonText = L.T("Cancelar"), DefaultButton = ContentDialogButton.Primary
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(box.Text)) return;
        var url = box.Text.Trim();
        if (!url.Contains("://") && !url.StartsWith("mailto:")) url = "https://" + url;
        await Exec($"document.getElementById('ed').focus();document.execCommand('createLink',false,{JsonSerializer.Serialize(url)});");
    }

    private async void InlineImage_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker();
        foreach (var ext in new[] { ".png", ".jpg", ".jpeg", ".gif", ".webp" }) picker.FileTypeFilter.Add(ext);
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        var file = await picker.PickSingleFileAsync();
        if (file == null) return;
        var bytes = await File.ReadAllBytesAsync(file.Path);
        if (bytes.Length > 5 * 1024 * 1024) { StatusText.Text = L.T("La imagen es demasiado grande para insertarla en línea (máx. 5 MB)."); return; }
        var mime = file.FileType.ToLowerInvariant() switch { ".png" => "image/png", ".gif" => "image/gif", ".webp" => "image/webp", _ => "image/jpeg" };
        var uri = $"data:{mime};base64,{Convert.ToBase64String(bytes)}";
        await Exec($"document.getElementById('ed').focus();document.execCommand('insertImage',false,{JsonSerializer.Serialize(uri)});");
    }

    // ---------- Selector de firma: Sin firma (por defecto) / Simple / Profesional ----------

    private bool _fillingSignatures;

    /// <summary>Rellena el selector según las firmas configuradas en la cuenta elegida en «De».</summary>
    private void FillSignatureOptions(string selected)
    {
        _fillingSignatures = true;
        SignatureBox.Items.Clear();
        var acc = CurrentAccount;
        SignatureBox.Items.Add(new ComboBoxItem { Content = L.T("Sin firma"), Tag = "none" });
        if (Helpers.SignatureHelper.HasSimple(acc)) SignatureBox.Items.Add(new ComboBoxItem { Content = L.T("Firma simple"), Tag = "simple" });
        if (Helpers.SignatureHelper.HasPro(acc)) SignatureBox.Items.Add(new ComboBoxItem { Content = L.T("Firma profesional"), Tag = "pro" });
        SignatureBox.SelectedItem = SignatureBox.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == selected) ?? SignatureBox.Items[0];
        SignatureBox.IsEnabled = SignatureBox.Items.Count > 1;
        ToolTipService.SetToolTip(SignatureBox, SignatureBox.IsEnabled ? L.T("Firma de este mensaje") : L.T("Configura tus firmas en Configuración › Firmas"));
        _fillingSignatures = false;
    }

    private string SelectedSignature => (SignatureBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "none";

    private async void SignatureBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_fillingSignatures || !_editorReady) return;
        await ApplySignatureAsync();
    }

    /// <summary>Quita la firma que haya en el mensaje (no la de la cita) y pone la elegida antes de la cita.</summary>
    private async Task ApplySignatureAsync()
    {
        var html = Helpers.SignatureHelper.Html(CurrentAccount, SelectedSignature);
        await Exec($"setSignature({JsonSerializer.Serialize(html)})");
    }

    // ---------- Asistente IA ----------

    private CancellationTokenSource? _aiCts;

    private void Ai_Click(object sender, RoutedEventArgs e)
    {
        if (!AiService.IsReady(out var reason))
        {
            StatusText.Text = reason;
            App.Main?.OpenSettings("ai");
            return;
        }
        var prompt = new TextBox
        {
            PlaceholderText = L.T("¿Qué quieres escribir? Ej.: «Pide a Laura el presupuesto actualizado para el viernes»"),
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 70, Width = 380
        };
        var tone = new ComboBox { Header = L.T("Tono"), Width = 180 };
        foreach (var t in new[] { L.T("Profesional"), L.T("Cercano"), "Formal", L.T("Breve y directo"), L.T("Persuasivo") }) tone.Items.Add(t);
        tone.SelectedIndex = 0;
        var write = new Button { Content = L.T("Redactar"), Style = (Style)Application.Current.Resources["AccentButtonStyle"], VerticalAlignment = VerticalAlignment.Bottom };
        var rewrite = new StackPanel { Spacing = 2 };
        rewrite.Children.Add(new TextBlock { Text = L.T("Reescribir la selección (o todo tu texto)"), FontSize = 12, Opacity = 0.75, Margin = new Thickness(0, 8, 0, 4) });
        var modes = new Grid { ColumnSpacing = 6, RowSpacing = 6 };
        modes.ColumnDefinitions.Add(new ColumnDefinition()); modes.ColumnDefinitions.Add(new ColumnDefinition());
        var flyout = new Flyout();
        for (int i = 0; i < AiService.RewriteModes.Length; i++)
        {
            if (i % 2 == 0) modes.RowDefinitions.Add(new RowDefinition());
            var mode = AiService.RewriteModes[i];
            var b = new Button { Content = mode.Label, HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = 12 };
            b.Click += async (_, _) => { flyout.Hide(); await AiRewriteAsync(mode.Key); };
            Grid.SetColumn(b, i % 2); Grid.SetRow(b, i / 2);
            modes.Children.Add(b);
        }
        rewrite.Children.Add(modes);
        write.Click += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(prompt.Text)) { prompt.Focus(FocusState.Programmatic); return; }
            flyout.Hide();
            await AiComposeAsync(prompt.Text.Trim(), tone.SelectedItem as string ?? L.T("Profesional"));
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { tone, write } };
        flyout.Content = new StackPanel
        {
            Spacing = 8, Width = 400,
            Children =
            {
                new TextBlock { Text = L.T("Asistente IA · ") + AiService.Provider(SettingsService.Current.AiProvider).Name, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
                prompt, row, rewrite
            }
        };
        flyout.ShowAt(AiButton);
    }

    private async Task<MailMessage?> ReplyContextAsync()
    {
        if (_draft.ReplyToMessageId is not long id) return null;
        using var db = new MailDbContext();
        return await db.Messages.AsNoTracking().FirstOrDefaultAsync(m => m.Id == id);
    }

    private void SetAiBusy(bool busy, string? text = null)
    {
        AiProgress.IsActive = busy;
        AiButton.IsEnabled = !busy;
        SendButton.IsEnabled = !busy;
        if (text != null) StatusText.Text = text;
    }

    private async Task AiComposeAsync(string instructions, string tone)
    {
        _aiCts?.Cancel();
        _aiCts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        SetAiBusy(true, L.T("El asistente está redactando…"));
        try
        {
            string? draftText = null;
            try
            {
                var raw = await Exec("userText()"); // ExecuteScriptAsync devuelve el JSON de userText() codificado otra vez
                draftText = JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Deserialize<string>(raw)!).GetProperty("text").GetString();
            }
            catch { }
            var acc = CurrentAccount;
            var (subject, body) = await AiService.ComposeAsync(instructions, tone, acc.DisplayName, await ReplyContextAsync(), draftText, _aiCts.Token);
            if (string.IsNullOrWhiteSpace(SubjectBox.Text) && !string.IsNullOrWhiteSpace(subject)) SubjectBox.Text = subject;
            var html = AiService.TextToHtml(body);
            await Exec($"replaceUser({JsonSerializer.Serialize(html)},false)");
            StatusText.Text = L.T("Borrador generado por IA · revísalo antes de enviar.");
        }
        catch (Exception ex) { StatusText.Text = L.T("Asistente IA: ") + ex.Message; }
        finally { SetAiBusy(false); }
    }

    private async Task AiRewriteAsync(string mode)
    {
        _aiCts?.Cancel();
        _aiCts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try
        {
            var raw = await Exec("userText()");
            var current = JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Deserialize<string>(raw)!);
            var text = current.GetProperty("text").GetString() ?? "";
            bool sel = current.GetProperty("sel").GetBoolean();
            if (string.IsNullOrWhiteSpace(text)) { StatusText.Text = L.T("Escribe o selecciona algo de texto para reescribirlo."); return; }
            SetAiBusy(true, L.T("El asistente está reescribiendo…"));
            var result = await AiService.RewriteAsync(text, mode, _aiCts.Token);
            await Exec($"replaceUser({JsonSerializer.Serialize(AiService.TextToHtml(result))},{(sel ? "true" : "false")})");
            StatusText.Text = L.T("Texto reescrito por IA · Ctrl+Z para deshacer.");
        }
        catch (Exception ex) { StatusText.Text = L.T("Asistente IA: ") + ex.Message; }
        finally { SetAiBusy(false); }
    }

    // ---------- Destinatarios con autocompletado ----------

    /// <summary>
    /// Sugerencias = solo correos a los que el usuario YA ha escrito (destinatarios de sus enviados y los usados
    /// en Aurora Mail), válidos y sin duplicados. Se muestran como dirección sola (sin nombre).
    /// El nombre se conserva solo para poder buscar escribiendo parte de él.
    /// </summary>
    private static async Task LoadContactsAsync()
    {
        _contacts = await Task.Run(async () =>
        {
            var count = new Dictionary<string, (string Name, int N)>(StringComparer.OrdinalIgnoreCase);
            void Add(string address, string name, int weight)
            {
                address = address.Trim();
                if (!OutboxService.IsValidEmail(address) || address.Contains("noreply", StringComparison.OrdinalIgnoreCase) ||
                    address.Contains("no-reply", StringComparison.OrdinalIgnoreCase)) return;
                var key = address.ToLowerInvariant();
                count[key] = count.TryGetValue(key, out var c) ? (c.Name.Length > 0 ? c.Name : name, c.N + weight) : (name, weight);
            }
            // 1) Usados recientemente en Aurora Mail (más peso a los más recientes)
            var recent = SettingsService.Current.RecentRecipients.ToList();
            for (int i = 0; i < recent.Count; i++) Add(recent[i], "", 1000 - Math.Min(i, 900));
            // 2) Destinatarios de los correos enviados (carpeta Enviados de cada cuenta)
            using var db = new MailDbContext();
            var sentIds = await db.Folders.AsNoTracking().Where(f => f.Kind == Models.FolderKind.Sent).Select(f => f.Id).ToListAsync();
            var rows = await db.Messages.AsNoTracking().Where(m => sentIds.Contains(m.FolderId)).Select(m => m.To + "," + m.Cc).ToListAsync();
            // 3) Agenda de contactos
            foreach (var c in await db.Contacts.AsNoTracking().ToListAsync()) Add(c.Email, c.Name, 50);
            foreach (var r in rows)
                foreach (var mb in OutboxService.ParseRecipients(r).Ok) Add(mb.Address, mb.Name ?? "", 1);
            return count.OrderByDescending(kv => kv.Value.N).Select(kv => (kv.Value.Name, kv.Key)).Take(3000).ToList();
        });
    }

    private static string LastToken(string text)
    {
        var i = Math.Max(text.LastIndexOf(','), text.LastIndexOf(';'));
        return text[(i + 1)..].Trim();
    }

    private void Recipient_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput || _contacts == null) return;
        var token = LastToken(sender.Text);
        if (token.Length < 2) { sender.ItemsSource = null; return; }
        sender.ItemsSource = _contacts
            .Where(c => c.Address.Contains(token, StringComparison.OrdinalIgnoreCase) || c.Name.Contains(token, StringComparison.OrdinalIgnoreCase))
            .Take(8)
            .Select(c => c.Address) // solo la dirección: es lo que se inserta y siempre es válido
            .ToList();
    }

    private void Recipient_SuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        var chosen = args.SelectedItem as string ?? "";
        var text = sender.Text;
        var i = Math.Max(text.LastIndexOf(','), text.LastIndexOf(';'));
        var prefix = i >= 0 ? text[..(i + 1)] + " " : "";
        sender.Text = prefix + chosen + ", ";
    }

    // ---------- Adjuntos ----------

    private async void Attach_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        var files = await picker.PickMultipleFilesAsync();
        foreach (var f in files) AddAttachment(f.Path);
    }

    private void Root_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = L.T("Adjuntar");
        }
    }

    private async void Root_Drop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        foreach (var item in await e.DataView.GetStorageItemsAsync())
            if (item is StorageFile f) AddAttachment(f.Path);
    }

    private void AddAttachment(string path)
    {
        if (_draft.Attachments.Contains(path)) return;
        _draft.Attachments.Add(path);
        AddAttachmentChip(path);
        long total = _draft.Attachments.Sum(p => new FileInfo(p).Length);
        StatusText.Text = total > OutboxService.MaxAttachmentBytes
            ? L.F($"Atención: los adjuntos ocupan {total / 1048576.0:0.0} MB y muchos servidores rechazan más de 25 MB.")
            : "";
    }

    private void AddAttachmentChip(string path)
    {
        var fi = new FileInfo(path);
        var chip = new Button { Padding = new Thickness(10, 4, 6, 4), CornerRadius = new CornerRadius(10) };
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        sp.Children.Add(new FontIcon { Glyph = "", FontSize = 13 });
        sp.Children.Add(new TextBlock { Text = $"{fi.Name}  ·  {(fi.Exists ? fi.Length / 1024.0 : 0):0} KB", FontSize = 12 });
        sp.Children.Add(new FontIcon { Glyph = "", FontSize = 11 });
        chip.Content = sp;
        ToolTipService.SetToolTip(chip, L.T("Quitar adjunto"));
        chip.Click += (_, _) => { _draft.Attachments.Remove(path); AttachPanel.Children.Remove(chip); UpdateAttachVisibility(); };
        AttachPanel.Children.Add(chip);
        UpdateAttachVisibility();
    }

    private void UpdateAttachVisibility() =>
        AttachScroller.Visibility = AttachPanel.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    // ---------- Enviar / guardar / descartar ----------

    /// <summary>Pasa el formulario al borrador. false = no se pudo leer el editor (el texto del borrador no se toca).</summary>
    private async Task<bool> CollectAsync()
    {
        var content = await GetContentAsync();
        _draft.AccountId = CurrentAccount.Id;
        _draft.To = ToBox.Text.Trim().TrimEnd(',');
        _draft.Cc = CcBox.Text.Trim().TrimEnd(',');
        _draft.Bcc = BccBox.Text.Trim().TrimEnd(',');
        _draft.Subject = SubjectBox.Text.Trim();
        if (content is not { } c) return false;
        _draft.Html = c.html;
        _draft.Text = c.text;
        return true;
    }

    private async void Send_Click(object sender, RoutedEventArgs e) => await SendAsync(null);

    private async Task SendAsync(DateTime? sendAtUtc)
    {
        if (_busy || _sent) return; // doble clic o Ctrl+Enter repetido
        _busy = true;
        try
        {
            if (!await CollectAsync()) { StatusText.Text = L.T("El editor no responde: no se ha enviado nada. Espera un momento y vuelve a intentarlo."); return; }
            var error = OutboxService.Validate(_draft);
            if (error != null) { StatusText.Text = error; return; }
            if (string.IsNullOrWhiteSpace(_draft.Subject) && !await AskAsync(L.T("¿Enviar sin asunto?"), null, L.T("Enviar"), true)) return;
            if (_draft.Attachments.Count == 0 && MentionsAttachment(_draft) &&
                !await AskAsync(L.T("¿Olvidaste el adjunto?"), L.T("El texto habla de un archivo adjunto, pero no has añadido ninguno."), L.T("Enviar igualmente"), false)) return;
            try { OutboxService.Queue(_draft, sendAtUtc: sendAtUtc); } // guardado en disco antes de cerrar
            catch (Exception ex)
            {
                App.Log(ex);
                StatusText.Text = L.T("No se pudo poner en la bandeja de salida: ") + ex.Message;
                return;
            }
            _sent = true;
            DeleteRecovery();
            Close();
        }
        finally { _busy = false; }
    }

    private static bool MentionsAttachment(Draft d)
    {
        var own = System.Text.RegularExpressions.Regex.Split(d.Text, "escribió:|wrote:|---------- (?:Mensaje|Forwarded)")[0];
        return System.Text.RegularExpressions.Regex.IsMatch(own, @"\b(adjunto|adjunta|adjuntos|adjuntas|te adjunto|attached|attachment)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    private async Task<bool> AskAsync(string title, string? text, string yes, bool yesIsDefault) => await new ContentDialog
    {
        XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme, Title = title, Content = text, PrimaryButtonText = yes,
        CloseButtonText = "Cancelar", DefaultButton = yesIsDefault ? ContentDialogButton.Primary : ContentDialogButton.Close
    }.ShowAsync() == ContentDialogResult.Primary;

    // ---------- Programar envío y recordatorio ----------

    private void Schedule_Click(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();
        void At(string text, DateTime local) => menu.Items.Add(Item($"{text} · {local:ddd d MMM, HH:mm}", async () => await SendAsync(local.ToUniversalTime())));
        var now = DateTime.Now;
        At(L.T("En una hora"), now.AddHours(1));
        At(L.T("Mañana por la mañana"), now.Date.AddDays(1).AddHours(8));
        int toMonday = ((int)DayOfWeek.Monday - (int)now.DayOfWeek + 7) % 7;
        At(L.T("El lunes"), now.Date.AddDays(toMonday == 0 ? 7 : toMonday).AddHours(8));
        menu.Items.Add(Item(L.T("Elegir fecha y hora…"), async () =>
        {
            if (await Helpers.DateTimePrompt.AskAsync(Root, L.T("Programar envío"), L.T("Aurora Mail debe estar abierta (o en la bandeja) a esa hora; si no, saldrá al abrirla.")) is { } when)
                await SendAsync(when.ToUniversalTime());
        }));
        menu.Items.Add(new MenuFlyoutSeparator());
        var remind = new MenuFlyoutSubItem { Text = L.T("Avisarme si no responden") };
        foreach (var (days, label) in new[] { (0, L.T("No avisar")), (1, L.T("En 1 día")), (3, L.T("En 3 días")), (7, L.T("En 7 días")) })
        {
            var it = new RadioMenuFlyoutItem { Text = label, GroupName = "remind", IsChecked = _draft.RemindDays == days };
            it.Click += (_, _) => { _draft.RemindDays = days; StatusText.Text = days == 0 ? "" : L.F($"Te avisaré si no responden en {days} día{(days == 1 ? "" : "s")}."); };
            remind.Items.Add(it);
        }
        menu.Items.Add(remind);
        menu.ShowAt(ScheduleButton);
    }

    private static MenuFlyoutItem Item(string text, Func<Task> action)
    {
        var i = new MenuFlyoutItem { Text = text };
        i.Click += async (_, _) => await action();
        return i;
    }

    // ---------- Plantillas ----------

    private async void Template_Click(object sender, RoutedEventArgs e)
    {
        List<MailTemplate> all;
        using (var db = new MailDbContext()) all = await db.Templates.AsNoTracking().OrderBy(t => t.Name).ToListAsync();
        var menu = new MenuFlyout();
        foreach (var t in all)
            menu.Items.Add(Item(t.Name, async () =>
            {
                if (string.IsNullOrWhiteSpace(SubjectBox.Text)) SubjectBox.Text = t.Subject;
                await Exec($"ed.focus();document.execCommand('insertHTML',false,{JsonSerializer.Serialize(t.Body)});");
            }));
        if (all.Count > 0) menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Item(L.T("Guardar este texto como plantilla…"), SaveTemplateAsync));
        if (all.Count > 0)
        {
            var del = new MenuFlyoutSubItem { Text = L.T("Eliminar plantilla") };
            foreach (var t in all)
                del.Items.Add(Item(t.Name, async () =>
                {
                    if (!await AskAsync(L.F($"¿Eliminar la plantilla «{t.Name}»?"), null, L.T("Eliminar"), false)) return;
                    using var db = new MailDbContext();
                    await db.Templates.Where(x => x.Id == t.Id).ExecuteDeleteAsync();
                }));
            menu.Items.Add(del);
        }
        menu.ShowAt(TemplateButton);
    }

    private async Task SaveTemplateAsync()
    {
        string html = "";
        try { html = JsonSerializer.Deserialize<string>(await Exec("userNodes().map(n=>n.nodeType===1?n.outerHTML:n.textContent).join('')")) ?? ""; } catch { }
        if (!await HasUserTextAsync()) { StatusText.Text = L.T("Escribe primero el texto de la plantilla."); return; }
        var name = new TextBox { Header = L.T("Nombre de la plantilla"), Text = SubjectBox.Text };
        var dlg = new ContentDialog
        {
            XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme, Title = L.T("Guardar plantilla"), Content = name,
            PrimaryButtonText = L.T("Guardar"), CloseButtonText = L.T("Cancelar"), DefaultButton = ContentDialogButton.Primary
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(name.Text)) return;
        using var db = new MailDbContext();
        db.Templates.Add(new MailTemplate { Name = name.Text.Trim(), Subject = SubjectBox.Text.Trim(), Body = html });
        await db.SaveChangesAsync();
        StatusText.Text = L.T("Plantilla guardada.");
    }

    // ---------- Descartar, cerrar y recuperar ----------

    private async void Discard_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _busy = true;
        try
        {
            if ((await HasUserTextAsync() || _draft.Attachments.Count > 0) &&
                !await AskAsync(L.T("¿Descartar este mensaje?"), L.T("Se perderá lo que has escrito."), L.T("Descartar"), false)) return;
            _closingConfirmed = true;
            DeleteRecovery();
            Close();
        }
        finally { _busy = false; }
    }

    private async void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_sent || _closingConfirmed) return;
        args.Cancel = true;
        if (_busy) return; // ya hay una pregunta en pantalla
        _busy = true;
        _autosave.Stop();
        try
        {
            if (!await CollectAsync())
            {
                // Sin editor no se puede leer el texto: se conserva la última copia automática.
                _closingConfirmed = true;
                Close();
                return;
            }
            var d = _draft;
            bool empty = string.IsNullOrWhiteSpace(d.To) && string.IsNullOrWhiteSpace(d.Subject) &&
                         !await HasUserTextAsync() && d.Attachments.Count == 0;
            if (empty) { _closingConfirmed = true; DeleteRecovery(); Close(); return; }

            var dlg = new ContentDialog
            {
                XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme, Title = L.T("¿Guardar el borrador?"),
                Content = L.T("Se guardará en la carpeta Borradores de la cuenta."),
                PrimaryButtonText = L.T("Guardar"), SecondaryButtonText = L.T("Descartar"), CloseButtonText = L.T("Cancelar"),
                DefaultButton = ContentDialogButton.Primary
            };
            var r = await dlg.ShowAsync();
            if (r == ContentDialogResult.None) { _autosave.Start(); return; }
            if (r == ContentDialogResult.Primary)
            {
                try { await OutboxService.SaveDraftAsync(d); }
                catch (Exception ex)
                {
                    var why = MailConnection.Friendly(ex);
                    if (!await AutosaveAsync())
                    {
                        StatusText.Text = L.F($"No se pudo guardar ni en el servidor ({why}) ni en este equipo. La ventana sigue abierta para que no pierdas el texto.");
                        _autosave.Start();
                        return;
                    }
                    App.Main?.ShowToast(L.F($"Borrador guardado en este equipo, no en el servidor ({why}). Te lo ofreceré al pulsar Redactar."), InfoBarSeverity.Warning);
                    _closingConfirmed = true;
                    Close();
                    return;
                }
            }
            _closingConfirmed = true;
            DeleteRecovery();
            Close();
        }
        finally { _busy = false; }
    }

    /// <summary>Al salir de la app: guarda en disco lo que haya en las ventanas Redactar abiertas.</summary>
    public static async Task SaveAllOpenAsync()
    {
        foreach (var w in OpenWindows.ToList()) await w.AutosaveAsync();
    }

    /// <summary>Guardado automático local cada 20 s (se recupera si la app se cierra de golpe). false = no se pudo guardar.</summary>
    private async Task<bool> AutosaveAsync()
    {
        if (_sent) return true;
        try
        {
            if (!await CollectAsync()) return false;
            var d = _draft;
            if (string.IsNullOrWhiteSpace(d.Subject) && string.IsNullOrWhiteSpace(d.To) && d.Attachments.Count == 0 && !await HasUserTextAsync()) return true;
            if (_sent || _closingConfirmed) return true;
            Directory.CreateDirectory(DraftDir);
            var tmp = _recoveryFile + ".tmp";
            await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(d));
            File.Move(tmp, _recoveryFile, overwrite: true);
            StatusText.Text = L.F($"Borrador guardado {DateTime.Now:HH:mm}");
            return true;
        }
        catch (Exception ex) { App.Log(ex); return false; }
    }

    private void DeleteRecovery()
    {
        try { if (File.Exists(_recoveryFile)) File.Delete(_recoveryFile); } catch { }
    }

    private async void Recover_Click(object sender, RoutedEventArgs e)
    {
        if (_recoverCandidate is not { } file || !_editorReady) return;
        RecoverBar.IsOpen = false;
        try
        {
            var d = JsonSerializer.Deserialize<Draft>(await File.ReadAllTextAsync(file));
            if (d == null) return;
            ToBox.Text = d.To; CcBox.Text = d.Cc; BccBox.Text = d.Bcc; SubjectBox.Text = d.Subject;
            var missing = d.Attachments.Where(p => !File.Exists(p)).Select(System.IO.Path.GetFileName).ToList();
            foreach (var p in d.Attachments.Where(File.Exists)) AddAttachment(p);
            foreach (ComboBoxItem item in FromBox.Items) if ((int)item.Tag == d.AccountId) FromBox.SelectedItem = item;
            FillSignatureOptions(DetectSignature(d.Html));
            _draft.InReplyTo = d.InReplyTo; _draft.References = d.References; _draft.ReplyToMessageId = d.ReplyToMessageId;
            _draft.ReplacesDraftMessageId = d.ReplacesDraftMessageId; _draft.RemindDays = d.RemindDays; _draft.AllowRemoteImages = d.AllowRemoteImages;
            await LoadEditorAsync(d.Html);
            await ApplyEditorThemeAsync();
            if (!string.IsNullOrEmpty(d.Cc) || !string.IsNullOrEmpty(d.Bcc)) CcToggle_Click(this, new RoutedEventArgs());
            if (await AutosaveAsync()) File.Delete(file); // solo cuando ya hay otra copia
            if (missing.Count > 0) StatusText.Text = L.T("Ya no están estos adjuntos: ") + string.Join(", ", missing);
        }
        catch (Exception ex) { App.Log(ex); StatusText.Text = L.T("No se pudo recuperar el borrador; sigue guardado."); }
    }
}
