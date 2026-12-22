# Compila BenQVolumen.exe con el compilador de C# incluido en Windows (.NET Framework 4.x).
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw "No se encuentra csc.exe en $csc" }
$net = Split-Path $csc
$winmd = Join-Path $env:WINDIR 'System32\WinMetadata'
Get-Process BenQVolumen -ErrorAction SilentlyContinue | Stop-Process -Force
& $csc /nologo /optimize+ /platform:x64 /target:winexe /out:"$PSScriptRoot\BenQVolumen.exe" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll `
    "/r:$winmd\Windows.Foundation.winmd" "/r:$winmd\Windows.Devices.winmd" `
    "/r:$winmd\Windows.Media.winmd" "/r:$winmd\Windows.Storage.winmd" `
    "/r:$net\System.Runtime.dll" "/r:$net\System.Runtime.WindowsRuntime.dll" `
    "/r:$net\System.Runtime.InteropServices.WindowsRuntime.dll" `
    "$PSScriptRoot\BenQVolumen.cs" "$PSScriptRoot\TeleRemote.cs" "$PSScriptRoot\TvAudio.cs"
if ($LASTEXITCODE -eq 0) { "OK: $PSScriptRoot\BenQVolumen.exe" }
