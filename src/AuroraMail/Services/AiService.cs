using AuroraMail.Helpers;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AuroraMail.Models;

namespace AuroraMail.Services;

/// <summary>Proveedor de modelos de IA (todos con API compatible con OpenAI /chat/completions).</summary>
public record AiProvider(string Id, string Name, string BaseUrl, string DefaultModel, bool NeedsKey, string Hint);

/// <summary>
/// Asistente IA: redactar correos, reescribir texto, resumir hilos y sugerir respuestas.
/// Usa cualquier endpoint compatible con OpenAI: Groq, Gemini, OpenAI, Anthropic, OpenRouter, Mistral,
/// DeepSeek, o modelos locales con LM Studio / Ollama (el correo no sale del equipo).
/// </summary>
public static class AiService
{
    public static readonly AiProvider[] Providers =
    {
        new("groq", "Groq", "https://api.groq.com/openai/v1", "llama-3.3-70b-versatile", true, L.T("Clave en console.groq.com › API Keys. Muy rápido.")),
        new("gemini", "Google Gemini", "https://generativelanguage.googleapis.com/v1beta/openai", "gemini-2.5-flash", true, L.T("Clave en aistudio.google.com › Get API key.")),
        new("openai", "OpenAI", "https://api.openai.com/v1", "gpt-4o-mini", true, L.T("Clave en platform.openai.com › API keys.")),
        new("anthropic", "Anthropic (Claude)", "https://api.anthropic.com/v1", "claude-sonnet-5-5", true, L.T("Clave en console.anthropic.com › API Keys.")),
        new("openrouter", "OpenRouter", "https://openrouter.ai/api/v1", "openrouter/auto", true, L.T("Una clave para cientos de modelos: openrouter.ai › Keys.")),
        new("mistral", "Mistral", "https://api.mistral.ai/v1", "mistral-small-latest", true, L.T("Clave en console.mistral.ai.")),
        new("deepseek", "DeepSeek", "https://api.deepseek.com/v1", "deepseek-chat", true, L.T("Clave en platform.deepseek.com.")),
        new("lmstudio", "LM Studio (local)", "http://localhost:1234/v1", "", false, L.T("Abre LM Studio › Developer › Start Server y carga un modelo. Todo se queda en tu PC.")),
        new("ollama", "Ollama (local)", "http://localhost:11434/v1", "llama3.2", false, L.T("Instala Ollama y ejecuta «ollama pull llama3.2». Todo se queda en tu PC.")),
        new("custom", L.T("Personalizado (compatible OpenAI)"), "http://localhost:8000/v1", "", false, L.T("Cualquier servidor con API /v1/chat/completions (vLLM, LocalAI, Jan…).")),
    };

    private static readonly HttpClient Http = VpnService.CreateHttp(TimeSpan.FromSeconds(180));

    public static AiProvider Provider(string id) => Providers.FirstOrDefault(p => p.Id == id) ?? Providers[0];

    public static string? GetKey(string providerId) => CredentialService.Get(0, "ai-key-" + providerId);
    public static void SetKey(string providerId, string key)
    {
        if (string.IsNullOrWhiteSpace(key)) CredentialService.Remove(0, "ai-key-" + providerId);
        else CredentialService.Save(0, "ai-key-" + providerId, key.Trim());
    }

    public static bool IsReady(out string reason)
    {
        var s = SettingsService.Current;
        reason = "";
        if (!s.AiEnabled) { reason = L.T("Activa el asistente en Configuración › Asistente IA."); return false; }
        var p = Provider(s.AiProvider);
        if (string.IsNullOrWhiteSpace(s.AiBaseUrl)) { reason = L.T("Falta la URL del proveedor de IA."); return false; }
        if (string.IsNullOrWhiteSpace(s.AiModel) && p.Id != "lmstudio") { reason = L.T("Elige un modelo en Configuración › Asistente IA."); return false; }
        if (p.NeedsKey && string.IsNullOrEmpty(GetKey(p.Id))) { reason = L.F($"Falta la clave API de {p.Name}."); return false; }
        return true;
    }

    // ---------- Llamadas básicas ----------

    private static HttpRequestMessage Request(HttpMethod method, string path, string baseUrl, string providerId)
    {
        var req = new HttpRequestMessage(method, baseUrl.TrimEnd('/') + path);
        var key = GetKey(providerId);
        if (!string.IsNullOrEmpty(key)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (providerId == "openrouter")
        {
            req.Headers.TryAddWithoutValidation("X-Title", "Aurora Mail");
            req.Headers.TryAddWithoutValidation("HTTP-Referer", "https://github.com/aurora-mail");
        }
        return req;
    }

    public static async Task<string> ChatAsync(string system, string user, CancellationToken ct, double temperature = 0.5)
    {
        var s = SettingsService.Current;
        var payload = new Dictionary<string, object?>
        {
            ["messages"] = new object[]
            {
                new { role = "system", content = system },
                new { role = "user", content = user }
            },
            ["temperature"] = temperature,
            ["stream"] = false,
        };
        if (!string.IsNullOrWhiteSpace(s.AiModel)) payload["model"] = s.AiModel.Trim();
        else payload["model"] = "local-model"; // LM Studio usa el modelo cargado

        using var req = Request(HttpMethod.Post, "/chat/completions", s.AiBaseUrl, s.AiProvider);
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        HttpResponseMessage resp;
        try { resp = await Http.SendAsync(req, ct); }
        catch (HttpRequestException ex) when (Provider(s.AiProvider).Id is "lmstudio" or "ollama" or "custom")
        {
            throw new InvalidOperationException(L.F($"No se pudo conectar con el servidor local ({s.AiBaseUrl}). ¿Está iniciado? {ex.Message}"));
        }
        using (resp)
        {
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode) throw new InvalidOperationException(L.F($"El proveedor de IA respondió {(int)resp.StatusCode}: {ExtractError(body)}"));
            using var doc = JsonDocument.Parse(body);
            var content = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content");
            var text = content.ValueKind == JsonValueKind.String ? content.GetString() ?? ""
                : string.Concat(content.EnumerateArray().Select(p => p.TryGetProperty("text", out var t) ? t.GetString() : ""));
            // Algunos modelos de razonamiento incluyen <think>…</think>: se elimina.
            return Regex.Replace(text, "<think>.*?</think>", "", RegexOptions.Singleline).Trim();
        }
    }

    private static string ExtractError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement[0] : doc.RootElement;
            if (root.TryGetProperty("error", out var e))
                return e.ValueKind == JsonValueKind.String ? e.GetString()! : e.TryGetProperty("message", out var m) ? m.GetString()! : e.ToString();
        }
        catch { }
        return body.Length > 300 ? body[..300] : body;
    }

    /// <summary>Lista de modelos del proveedor (GET /models), para el desplegable de Configuración.</summary>
    public static async Task<List<string>> ListModelsAsync(string providerId, string baseUrl, CancellationToken ct)
    {
        using var req = Request(HttpMethod.Get, "/models", baseUrl, providerId);
        using var resp = await Http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"{(int)resp.StatusCode}: {ExtractError(body)}");
        using var doc = JsonDocument.Parse(body);
        var arr = doc.RootElement.TryGetProperty("data", out var d) ? d : doc.RootElement.TryGetProperty("models", out var m) ? m : doc.RootElement;
        return arr.EnumerateArray()
            .Select(x => x.TryGetProperty("id", out var id) ? id.GetString() : x.TryGetProperty("name", out var n) ? n.GetString() : null)
            .Where(x => !string.IsNullOrEmpty(x)).Select(x => x!.Replace("models/", ""))
            .OrderBy(x => x).ToList();
    }

    // ---------- Tareas de correo ----------

    private static string Base(string? senderName) =>
        "Eres el asistente de correo de Aurora Mail. Escribes correos claros, naturales y bien estructurados. " +
        "Responde siempre en el mismo idioma que use el usuario en sus instrucciones (o el del correo original si responde a uno), salvo que pida otro. " +
        "No inventes datos concretos (cifras, fechas, nombres) que no te hayan dado: si faltan, usa marcadores como [fecha]. " +
        (string.IsNullOrWhiteSpace(senderName) ? "" : $"El remitente se llama {senderName}. ") +
        (string.IsNullOrWhiteSpace(SettingsService.Current.AiExtraInstructions) ? "" : "Preferencias del usuario: " + SettingsService.Current.AiExtraInstructions);

    public static string MessageContext(MailMessage m)
    {
        var body = m.BodyText;
        if (string.IsNullOrWhiteSpace(body)) body = HtmlToText(m.BodyHtml ?? m.Preview);
        if (body.Length > 12000) body = body[..12000] + "\n[…]";
        return $"De: {m.FromName} <{m.FromAddress}>\nPara: {m.To}\nFecha: {m.Date.LocalDateTime:f}\nAsunto: {m.Subject}\n\n{body}";
    }

    public static string HtmlToText(string html)
    {
        var t = Regex.Replace(html, "<(script|style)[^>]*>.*?</\\1>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        t = Regex.Replace(t, "<br\\s*/?>|</p>|</div>|</li>|</tr>", "\n", RegexOptions.IgnoreCase);
        t = Regex.Replace(t, "<[^>]+>", "");
        t = WebUtility.HtmlDecode(t);
        return Regex.Replace(t, "\n{3,}", "\n\n").Trim();
    }

    /// <summary>Redacta un correo nuevo (o una respuesta) a partir de unas instrucciones.</summary>
    public static async Task<(string Subject, string Body)> ComposeAsync(string instructions, string tone, string? senderName,
        MailMessage? replyingTo, string? currentDraft, CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Instrucciones del usuario: {instructions}");
        sb.AppendLine($"Tono: {tone}.");
        if (replyingTo != null) sb.AppendLine("\nEstás redactando la RESPUESTA a este correo:\n---\n" + MessageContext(replyingTo) + "\n---");
        if (!string.IsNullOrWhiteSpace(currentDraft)) sb.AppendLine("\nBorrador actual del usuario (tenlo en cuenta):\n" + currentDraft);
        sb.AppendLine("\nDevuelve SOLO un JSON con esta forma, sin texto adicional: {\"subject\": \"…\", \"body\": \"…\"}. " +
                      "En \"body\" usa saltos de línea \\n entre párrafos, incluye saludo y despedida, y NO incluyas firma.");
        var raw = await ChatAsync(Base(senderName), sb.ToString(), ct, 0.6);
        return ParseCompose(raw);
    }

    private static (string, string) ParseCompose(string raw)
    {
        var json = raw;
        var start = raw.IndexOf('{');
        var end = raw.LastIndexOf('}');
        if (start >= 0 && end > start) json = raw[start..(end + 1)];
        try
        {
            using var doc = JsonDocument.Parse(json);
            var subject = doc.RootElement.TryGetProperty("subject", out var s) ? s.GetString() ?? "" : "";
            var body = doc.RootElement.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
            if (!string.IsNullOrWhiteSpace(body)) return (subject.Trim(), body.Trim());
        }
        catch { }
        // El modelo no devolvió JSON: usamos el texto tal cual.
        var text = raw.Trim().Trim('`');
        var m = Regex.Match(text, "^(?:Asunto|Subject):\\s*(.+)$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
        if (m.Success) return (m.Groups[1].Value.Trim(), text.Remove(m.Index, m.Length).Trim());
        return ("", text);
    }

    public static readonly (string Key, string Label, string Instruction)[] RewriteModes =
    {
        ("improve", L.T("Mejorar redacción"), "Mejora la redacción: más claro, fluido y profesional, manteniendo el significado y el idioma."),
        ("shorter", L.T("Hacer más breve"), "Hazlo más breve y directo, sin perder información importante."),
        ("longer", L.T("Desarrollar más"), "Desarróllalo un poco más, con más detalle y cortesía."),
        ("formal", L.T("Tono más formal"), "Reescríbelo con un tono más formal."),
        ("friendly", L.T("Tono más cercano"), "Reescríbelo con un tono más cercano y amable."),
        ("fix", L.T("Corregir ortografía"), "Corrige solo ortografía, gramática y puntuación. No cambies el estilo."),
        ("en", L.T("Traducir al inglés"), "Tradúcelo al inglés de forma natural."),
        ("es", L.T("Traducir al español"), "Tradúcelo al español de forma natural."),
    };

    public static async Task<string> RewriteAsync(string text, string modeKey, CancellationToken ct)
    {
        var mode = RewriteModes.First(m => m.Key == modeKey);
        var result = await ChatAsync(Base(null) + " " + mode.Instruction,
            "Texto:\n---\n" + text + "\n---\nDevuelve SOLO el texto reescrito, sin comillas ni comentarios.", ct, 0.4);
        return result.Trim().Trim('"');
    }

    public static Task<string> SummarizeAsync(MailMessage m, CancellationToken ct) =>
        ChatAsync(Base(null) + L.T(" Resume correos de forma muy concisa."),
            L.T("Resume este correo en 3–5 viñetas cortas (usa «• »). Si pide algo al destinatario o tiene una fecha límite, indícalo al final con «Acción: …».\n\n") + MessageContext(m), ct, 0.3);

    public static Task<string> SuggestReplyAsync(MailMessage m, string? senderName, CancellationToken ct) =>
        ChatAsync(Base(senderName),
            "Escribe una respuesta breve y adecuada a este correo (2–5 frases), con saludo y despedida, sin firma. Devuelve solo el texto.\n\n" + MessageContext(m), ct, 0.6);

    /// <summary>Texto plano → HTML simple (párrafos y saltos de línea) para el editor.</summary>
    public static string TextToHtml(string text) =>
        string.Join("", text.Replace("\r", "").Split("\n\n").Select(p => "<p>" + WebUtility.HtmlEncode(p.Trim()).Replace("\n", "<br>") + "</p>"));
}
