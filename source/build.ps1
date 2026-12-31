param(
    [string]$Out = ""
)
$ErrorActionPreference = "Stop"
if ([string]::IsNullOrWhiteSpace($Out)) {
    $outPath = Join-Path $PSScriptRoot "FileBank.exe"
} elseif ([System.IO.Path]::IsPathRooted($Out)) {
    $outPath = $Out
} else {
    $outPath = [System.IO.Path]::GetFullPath((Join-Path (Get-Location).Path $Out))
}
$outDir = Split-Path -Parent $outPath
if ($outDir -and -not (Test-Path $outDir)) {
    New-Item -ItemType Directory -Path $outDir -Force | Out-Null
}
Push-Location $PSScriptRoot
try {
    & "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /optimize+ /target:winexe "/out:$outPath" /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:Accessibility.dll /r:System.Web.Extensions.dll Shelf.cs Dock.cs Cards.cs Surface.cs Bank.cs Export.cs ConfirmedDropData.cs PictureZoom.cs AppleMusic.cs MusicView.cs ChatPanel.cs TaskUsageView.cs TaskUsage.cs MiniQuota.cs CompletionBubble.cs CodexCompletionWatcher.cs AgentCompletionWatcher.cs
    if ($LASTEXITCODE) { throw "Build failed" }
} finally {
    Pop-Location
}
