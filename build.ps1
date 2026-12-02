param([switch] $Package)

$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe'
$src = Join-Path $PSScriptRoot 'src'
$dist = Join-Path $PSScriptRoot 'dist'
$exe = Join-Path $dist 'CodexResetMonitor.exe'
$manifest = Join-Path $src 'CodexResetMonitor.manifest'
$files = @(Get-ChildItem -LiteralPath $src -Filter '*.cs' -File | ForEach-Object FullName)
New-Item -ItemType Directory -Path $dist -Force | Out-Null
& $compiler /nologo /target:winexe /optimize+ /warnaserror+ /codepage:65001 `
    /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.Runtime.Serialization.dll `
    "/win32manifest:$manifest" "/out:$exe" @files
if ($LASTEXITCODE -ne 0) { throw "Build failed with exit code $LASTEXITCODE." }
Write-Output $exe

if ($Package) {
    $zip = Join-Path $dist 'CodexResetMonitor-windows.zip'
    $contents = @($exe, (Join-Path $PSScriptRoot 'README.md'), (Join-Path $PSScriptRoot 'LICENSE'))
    Compress-Archive -LiteralPath $contents -DestinationPath $zip -Force
    Get-FileHash -LiteralPath $zip -Algorithm SHA256
}
