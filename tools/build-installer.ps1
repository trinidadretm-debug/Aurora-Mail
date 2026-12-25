# Genera el instalador firmado de Aurora Mail:  dist\AuroraMail-Setup-<versión>-x64.exe
#   1) publica la app (Release, x64, autocontenida, ReadyToRun)
#   2) firma AuroraMail.exe / AuroraMail.dll con el certificado «Dual Service Electronic»
#   3) compila el instalador con Inno Setup y firma instalador + desinstalador (con sello de tiempo)
#
# Uso:   powershell -ExecutionPolicy Bypass -File tools\build-installer.ps1
#        (opcional) -Thumbprint <huella>   para usar otro certificado de firma de código
param(
    [string]$Thumbprint = "",
    [string]$TimestampUrl = "http://timestamp.digicert.com"
)
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot
Set-Location $root

# Certificado: por defecto el de "Dual Service Electronic" del almacén personal
if (-not $Thumbprint) {
    $cert = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert |
        Where-Object { $_.Subject -like "CN=Dual Service Electronic*" -and $_.NotAfter -gt (Get-Date) } |
        Sort-Object NotAfter -Descending | Select-Object -First 1
    if (-not $cert) { throw "No se encontró el certificado 'Dual Service Electronic' en Cert:\CurrentUser\My." }
    $Thumbprint = $cert.Thumbprint
}
$signtool = Get-ChildItem "$env:USERPROFILE\.nuget\packages\microsoft.windows.sdk.buildtools" -Recurse -Filter signtool.exe |
    Where-Object FullName -match '\\x64\\' | Select-Object -First 1 -ExpandProperty FullName
$iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe") |
    Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $signtool) { throw "No se encontró signtool.exe (ejecuta antes un 'dotnet restore')." }
if (-not $iscc) { throw "No se encontró Inno Setup 6 (winget install JRSoftware.InnoSetup)." }

Write-Host "1/3 Publicando…" -ForegroundColor Cyan
Get-Process AuroraMail -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$root\publish\*" } | Stop-Process -Force
Remove-Item publish\win-x64 -Recurse -Force -ErrorAction SilentlyContinue
dotnet publish src\AuroraMail\AuroraMail.csproj -c Release -p:Platform=x64 -r win-x64 -o publish\win-x64
if ($LASTEXITCODE) { throw "Falló dotnet publish" }

Write-Host "2/3 Firmando la aplicación…" -ForegroundColor Cyan
& $signtool sign /sha1 $Thumbprint /s My /fd SHA256 /tr $TimestampUrl /td SHA256 /d "Aurora Mail" `
    publish\win-x64\AuroraMail.exe publish\win-x64\AuroraMail.dll
if ($LASTEXITCODE) { throw "Falló la firma de la aplicación" }

Write-Host "3/3 Compilando y firmando el instalador…" -ForegroundColor Cyan
$sign = "$signtool sign /sha1 $Thumbprint /s My /fd SHA256 /tr $TimestampUrl /td SHA256 /d `$qAurora Mail`$q `$f"
& $iscc /Q /DSIGNTOOL "/Ssigntool=$sign" installer\AuroraMail.iss
if ($LASTEXITCODE) { throw "Falló Inno Setup" }

$setup = Get-ChildItem dist\AuroraMail-Setup-*.exe | Sort-Object LastWriteTime -Descending | Select-Object -First 1
$sig = Get-AuthenticodeSignature $setup.FullName
Write-Host ("Listo: {0} ({1:N1} MB) · firmado por {2}" -f $setup.FullName, ($setup.Length / 1MB), $sig.SignerCertificate.Subject) -ForegroundColor Green
