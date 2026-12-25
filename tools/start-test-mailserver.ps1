# Servidor de correo de PRUEBA local (GreenMail) para probar Aurora Mail sin cuentas reales.
# Solo escucha en 127.0.0.1. Requiere Java 8+ y greenmail-standalone-1.6.15.jar
# (https://repo1.maven.org/maven2/com/icegreen/greenmail-standalone/1.6.15/).
#
# Cuenta de prueba en Aurora Mail › Agregar cuenta › Otra cuenta:
#   Correo:      demo@aurora.test        Contraseña: demo123
#   IMAP:        127.0.0.1  puerto 3143  Seguridad: Ninguna
#   SMTP:        127.0.0.1  puerto 3025  Seguridad: Ninguna
#   Segunda cuenta (destinataria de pruebas): ana@aurora.test / ana123
param([string]$Jar = "$PSScriptRoot\greenmail.jar")

java "-Dgreenmail.setup.test.imap" "-Dgreenmail.setup.test.smtp" `
     "-Dgreenmail.hostname=127.0.0.1" `
     "-Dgreenmail.users=demo:demo123@aurora.test,ana:ana123@aurora.test" `
     "-Dgreenmail.users.login=email" `
     -jar $Jar
