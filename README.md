# Aurora Mail

Cliente de correo nativo para **Windows 11** (C# / WinUI 3), en **español e inglés**: todas tus cuentas en una sola bandeja, sincronización en tiempo real, asistente IA con el proveedor que elijas y una VPN que solo afecta a la app.

**[⬇ Descargar el instalador para Windows](https://github.com/trinidadretm-debug/Aurora-Mail/releases/latest)** (64 bits; no necesita instalar .NET ni permisos de administrador) · [English](#english)

![Bandeja unificada](docs/capturas/bandeja-oscuro.png)

| | |
|:---:|:---:|
| ![Tema claro](docs/capturas/bandeja-claro.png) | ![Redactar](docs/capturas/redactar.png) |
| Tema claro, con adjuntos y etiquetas | Redactar |
| ![Calendario](docs/capturas/calendario.png) | ![VPN](docs/capturas/vpn.png) |
| Calendario | VPN solo para la app |

> El instalador está firmado con un certificado propio, así que Windows SmartScreen puede avisar la primera vez: «Más información › Ejecutar de todas formas».

## Qué hace

**Bandeja**
- Cuentas IMAP/SMTP ilimitadas (Gmail, Outlook, Yahoo, iCloud, Claro RD y otras), juntas o por separado.
- Correo nuevo al instante (IMAP IDLE), notificaciones con acciones e icono en la bandeja del sistema.
- Conversaciones agrupadas, pestañas Principal/Social/Promociones, etiquetas de color, posponer, reglas y filtros.
- Deshacer al borrar, archivar o mover. Búsqueda local y en el servidor.

**Redactar**
- Deshacer envío, envío programado y aviso si no te responden.
- Bandeja de salida que no se pierde: sin conexión, el correo espera y sale cuando vuelve.
- Plantillas, firmas simple y profesional con logo, y aviso si olvidas el adjunto o el asunto.

**Privacidad y seguridad**
- Los correos se muestran sin JavaScript y con las imágenes remotas bloqueadas.
- Aviso ante enlaces engañosos y adjuntos peligrosos.
- Contraseñas, tokens y claves en el Administrador de credenciales de Windows, nunca en texto plano.

**Además**: contactos, calendario local con invitaciones `.ics`, copia de seguridad en un archivo, actualizaciones verificadas por firma, tema claro/oscuro y atajos tipo Gmail.

## VPN solo para Aurora Mail

Se enciende y se apaga a mano, y el resto del PC sigue con su conexión normal. Mientras está encendida, el correo, las imágenes de los mensajes y el asistente IA solo salen por ella; si se cae, esperan. Los enlaces que abras van por tu navegador, sin la VPN.

Para usarla, pulsa **Iniciar sesión con Proton VPN** en Configuración › VPN. Se abre la web oficial de Proton dentro de la app (la contraseña solo la ve Proton); descarga allí el archivo WireGuard del país que quieras y Aurora Mail lo añade solo. El plan gratuito de [Proton VPN](https://protonvpn.com) incluye Países Bajos, Estados Unidos, Canadá, México, Suiza, Noruega, Polonia, Rumanía, Japón y Singapur, con un dispositivo a la vez. Aurora Mail no está afiliada a Proton. **[Guía paso a paso con capturas](docs/guia-vpn/README.md)**.

## Límites

- El calendario se guarda en el equipo: no se sincroniza con Google ni Outlook, ni envía respuestas a las invitaciones.
- Gmail y Outlook usan IMAP (con OAuth o contraseña de aplicación). No hay Exchange EWS ni POP3.
- Las reglas y los envíos programados funcionan mientras la app está abierta o en la bandeja.

## Registrar la app para OAuth

Los Client ID se pegan en **Configuración › Cuentas › Inicio de sesión OAuth**.

### Google (Gmail)

1. Entra en <https://console.cloud.google.com/> y crea un proyecto.
2. *APIs y servicios › Pantalla de consentimiento de OAuth*: tipo «Externo», rellena nombre y correo de soporte, añade el ámbito `https://mail.google.com/` y, mientras la app esté en modo «Prueba», añade tu cuenta como usuario de prueba.
3. *Credenciales › Crear credenciales › ID de cliente de OAuth › Aplicación de escritorio*.
4. Copia el **ID de cliente** y el **secreto de cliente** en Aurora Mail. (En apps de escritorio el «secreto» no es confidencial; Google lo exige igualmente.)

Sin OAuth: activa la verificación en dos pasos y crea una **contraseña de aplicación** en <https://myaccount.google.com/apppasswords>.

### Microsoft (Outlook, Hotmail, Microsoft 365)

Microsoft ya no admite contraseña básica en IMAP/SMTP: hace falta OAuth.

1. Entra en <https://entra.microsoft.com/> › *Identidad › Aplicaciones › Registros de aplicaciones › Nuevo registro*.
2. Tipos de cuenta: «Cuentas de cualquier directorio organizativo y cuentas personales de Microsoft».
3. URI de redirección: plataforma **Aplicación móvil y de escritorio**, valor `http://localhost`.
4. *Autenticación*: activa «Permitir flujos de cliente público».
5. *Permisos de API › Agregar › API que usa mi organización › Office 365 Exchange Online* (o «Microsoft Graph»), permisos delegados `IMAP.AccessAsUser.All`, `SMTP.Send`, más `offline_access`, `openid`, `email`, `profile`.
6. Copia el **Id. de aplicación (cliente)** en Aurora Mail.

En Microsoft 365 de empresa, el administrador debe tener habilitados IMAP y «SMTP autenticado» para el buzón.

## Asistente IA: proveedores

Configuración › **Asistente IA**: activa el asistente, elige proveedor, pega la clave API (se guarda en el Administrador de credenciales) y pulsa «Cargar modelos» / «Probar conexión».

| Proveedor | URL base | Clave |
|---|---|---|
| Groq | `https://api.groq.com/openai/v1` | console.groq.com |
| Google Gemini | `https://generativelanguage.googleapis.com/v1beta/openai` | aistudio.google.com |
| OpenAI | `https://api.openai.com/v1` | platform.openai.com |
| Anthropic (Claude) | `https://api.anthropic.com/v1` | console.anthropic.com |
| OpenRouter | `https://openrouter.ai/api/v1` | openrouter.ai |
| Mistral | `https://api.mistral.ai/v1` | console.mistral.ai |
| DeepSeek | `https://api.deepseek.com/v1` | platform.deepseek.com |
| LM Studio (local) | `http://localhost:1234/v1` | no necesita |
| Ollama (local) | `http://localhost:11434/v1` | no necesita |
| Personalizado | cualquier API compatible con OpenAI | opcional |

Con LM Studio u Ollama el modelo corre en tu PC y el correo no sale del equipo. Con los demás, el texto del correo se envía al proveedor elegido.

## Compilar

Requisitos: Windows 10 1809+ o Windows 11 y [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
dotnet build src\AuroraMail\AuroraMail.csproj -c Release -p:Platform=x64
```

`tools\build-installer.ps1` publica la app, la firma con tu certificado de firma de código y crea el instalador con [Inno Setup 6](https://jrsoftware.org/isinfo.php).

### Pruebas

`tools\start-test-mailserver.ps1` arranca [GreenMail](https://greenmail-mail-test.github.io/greenmail/), un servidor de correo local (requiere Java 8+ y el `.jar` indicado en el script). Con él en marcha, una compilación Debug ejecuta las pruebas de extremo a extremo en un perfil aislado que no toca tus cuentas:

```powershell
$env:AURORA_PROFILE = "prueba"; .\src\AuroraMail\bin\x64\Debug\net10.0-windows10.0.19041.0\win-x64\AuroraMail.exe --selftest
```

El resultado queda en `%LocalAppData%\AuroraMail-prueba\selftest.txt`.

### Traducciones

Los textos están en español en el código y su traducción en `src/AuroraMail/Assets/en.json`.

## Datos

Todo se guarda en `%LocalAppData%\AuroraMail`. Reinstalar o desinstalar conserva las cuentas; el instalador no incluye ninguna.

## English

Aurora Mail is a native Windows 11 email client (C# / WinUI 3) available in **English and Spanish**. The installer asks for the language, and you can change it later in Settings › General.

![Inbox in English](docs/capturas/inbox-english.png)

- Unlimited IMAP/SMTP accounts in a unified inbox, with real-time sync, conversations, tabs, colour labels, snooze, rules and server search.
- Undo send, scheduled send, follow-up reminders, templates, signatures and an outbox that survives restarts and lost connections.
- AI assistant with your own provider (Groq, Gemini, OpenAI, Anthropic, OpenRouter…) or local models with LM Studio / Ollama.
- App-only VPN with your free Proton VPN account: sign in on their site inside the app and the countries you download are added for you. Not affiliated with Proton. [Step-by-step guide](docs/guia-vpn/README.en.md).
- Emails are shown without JavaScript and with remote images blocked. Credentials are kept in Windows Credential Manager.

**[Download](https://github.com/trinidadretm-debug/Aurora-Mail/releases/latest)**. The installer is signed with a self-issued certificate, so SmartScreen may warn you the first time.

## Licencia

[MIT](LICENSE). Incluye [wireproxy](https://github.com/pufferffish/wireproxy) (licencia ISC, en `src/AuroraMail/vpn/wireproxy-LICENSE.txt`).
