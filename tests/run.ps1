$ErrorActionPreference = 'Stop'
$project = Split-Path $PSScriptRoot
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe'
$output = Join-Path $project 'artifacts\monitor-tests'
New-Item -ItemType Directory -Path $output -Force | Out-Null

$quota = @('CodexUsageClient.cs', 'QuotaResetDetection.cs')
$announcements = @('ResetAnnouncements.cs', 'ResetForecastTime.cs')
$suites = [ordered]@{
    QuotaResetDetectionTests = $quota
    QuotaFullDetectionTests = $quota + @('QuotaFullDetection.cs', 'QuotaCountdownCli.cs')
    ResetAnnouncementsTests = $announcements
    ResetForecastTimeTests = $announcements
    ResetMonitorStateTests = $quota + $announcements + @('QuotaFullDetection.cs', 'ResetMonitorState.cs')
    ResetPopupTests = @('ResetPopup.cs')
}

foreach ($suite in $suites.GetEnumerator()) {
    $exe = Join-Path $output ($suite.Key + '.exe')
    $files = @($suite.Value | ForEach-Object { Join-Path $project "src\$_" })
    $files += Join-Path $PSScriptRoot ($suite.Key + '.cs')
    & $compiler /nologo /target:exe /optimize+ /codepage:65001 /warnaserror+ /reference:System.Runtime.Serialization.dll `
        /reference:System.Windows.Forms.dll /reference:System.Drawing.dll "/out:$exe" @files
    if ($LASTEXITCODE) { throw "$($suite.Key) build failed." }
    & $exe
    if ($LASTEXITCODE) { throw "$($suite.Key) failed." }
}
