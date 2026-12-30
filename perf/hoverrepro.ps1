param(
    [Parameter(Mandatory = $true)]
    [string]$Exe
)

$ErrorActionPreference = "Stop"
$resolvedExe = (Resolve-Path -LiteralPath $Exe).Path
$csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$harnessSource = Join-Path $PSScriptRoot "HoverRepro.cs"
$tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("fb_hoverrepro_" + [System.Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $tempDir -Force | Out-Null

$prevNoRealMusic = $env:FILEBANK_NO_REAL_MUSIC
$env:FILEBANK_NO_REAL_MUSIC = "1"
try {
    $harnessExe = Join-Path $tempDir "HoverRepro.exe"
    & $csc /nologo /optimize+ /r:System.Drawing.dll /r:System.Windows.Forms.dll "/out:$harnessExe" $harnessSource
    if ($LASTEXITCODE -ne 0) { throw "HoverRepro build failed" }
    & $harnessExe $resolvedExe
    if ($LASTEXITCODE -ne 0) { throw "HoverRepro failed with exit code $LASTEXITCODE" }
}
finally {
    if ($null -eq $prevNoRealMusic) {
        Remove-Item Env:FILEBANK_NO_REAL_MUSIC -ErrorAction SilentlyContinue
    } else {
        $env:FILEBANK_NO_REAL_MUSIC = $prevNoRealMusic
    }
    if (Test-Path -LiteralPath $tempDir) {
        Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
