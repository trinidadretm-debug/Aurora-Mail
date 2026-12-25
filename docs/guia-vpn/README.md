# Conectar la VPN en Aurora Mail

[English](README.en.md) · [PDF](Guia-VPN-Aurora-Mail.pdf)

La VPN funciona solo dentro de Aurora Mail; el resto del PC sigue con su conexión normal. Necesitas una cuenta de Proton: la gratis sirve. En cada captura, lo que hay que pulsar o mirar está marcado en rojo.

## 1. Abre la ventana de Proton

En Aurora Mail entra en **Configuración › VPN** y pulsa **Iniciar sesión con Proton VPN**. La primera vez, «Países listos» estará vacío: es normal.

![Abre la ventana de Proton](1-abrir.jpg)

## 2. Inicia sesión y ve a las descargas

Entra con tu cuenta de Proton y pulsa **Ir a las descargas**, arriba. No descargues los programas de Android, Windows, etc.: no hacen falta.

![Inicia sesión y ve a las descargas](2-descargas.jpg)

## 3. Baja y ponle un nombre

Baja con la rueda del ratón hasta **Configuración de WireGuard** y escribe un nombre fácil de reconocer, por ejemplo **AuroraMail-EEUU**.

![Baja y ponle un nombre](3-nombre.jpg)

## 4. Elige Windows y pulsa Crear

Marca **Windows** y deja marcado **Configuraciones del servidor gratuito**. Proton propone un servidor; en la captura, **US-FREE#106** (Estados Unidos). Si es el país que quieres, pulsa **Crear**. Para otro país, baja un poco más, ábrelo en la lista y crea la configuración desde la columna **Acción**.

![Elige Windows y pulsa Crear](4-crear.jpg)

## 5. Descarga la configuración

Pulsa **Descargar**. No tienes que buscar ni abrir ningún archivo: Aurora Mail lo añade solo. La clave está tapada aquí porque es privada; no la compartas.

![Descarga la configuración](5-descargar.jpg)

## 6. Conecta

Arriba aparece «Listo» con el nombre del país. Pulsa **Conectar**.

![Conecta](6-conectar.jpg)

## 7. Comprueba que está encendida

Debe decir **Conectada** y, arriba, **VPN** con el país. Para volver a tu conexión normal, pulsa **Apagar la VPN**.

![Comprueba que está encendida](7-conectada.jpg)

## Los días siguientes

No hay que repetir todo esto. Usa el botón **VPN** de arriba para encenderla, apagarla o cambiar entre los países que ya añadiste.

## Si algo no sale

- **No veo dónde descargar:** pulsa **Ir a las descargas** y baja hasta «Configuración de WireGuard».
- **Dice que no es un archivo WireGuard:** has pulsado la descarga de un programa. Usa la del paso 5.
- **Gmail u Outlook piden confirmar que eres tú:** puede pasar al cambiar de país. Confírmalo solo si acabas de conectar la VPN.
- **El correo no llega con la VPN encendida:** si la VPN se cae, el correo espera. Pulsa **Reconectar** o apaga la VPN.
- **Dejó de conectar después de un año:** la configuración caduca. Proton muestra la fecha al crearla; repite los pasos 1 a 6.

Aurora Mail no está afiliada a Proton.
