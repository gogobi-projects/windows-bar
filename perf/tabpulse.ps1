param(
    [Parameter(Mandatory = $true)]
    [string]$Exe,
    [int]$TimeoutSeconds = 30
)

$ErrorActionPreference = "Stop"
$resolvedExe = (Resolve-Path -LiteralPath $Exe).Path
$csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$harnessSource = Join-Path $PSScriptRoot "TabPulseTest.cs"
$tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("fb_tabpulse_" + [System.Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $tempDir -Force | Out-Null

$prevNoRealMusic = $env:FILEBANK_NO_REAL_MUSIC
$prevNoRealWatcher = $env:FILEBANK_NO_REAL_CODEX_WATCHER
$env:FILEBANK_NO_REAL_MUSIC = "1"
$env:FILEBANK_NO_REAL_CODEX_WATCHER = "1"
try {
    $harnessExe = Join-Path $tempDir "TabPulseTest.exe"
    $compileOut = & $csc /nologo /optimize+ /r:System.Drawing.dll /r:System.Windows.Forms.dll "/out:$harnessExe" $harnessSource 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw ("TabPulseTest build failed:`n" + ($compileOut -join "`n"))
    }

    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $harnessExe
    $psi.Arguments = "`"$resolvedExe`""
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.CreateNoWindow = $true

    $proc = New-Object System.Diagnostics.Process
    $proc.StartInfo = $psi
    [void]$proc.Start()

    $stdoutTask = $proc.StandardOutput.ReadToEndAsync()
    $stderrTask = $proc.StandardError.ReadToEndAsync()

    if (-not $proc.WaitForExit($TimeoutSeconds * 1000)) {
        try { $proc.Kill() } catch {}
        try { $proc.WaitForExit(3000) } catch {}
        throw "TabPulseTest timed out after $TimeoutSeconds seconds."
    }

    $stdout = $stdoutTask.GetAwaiter().GetResult()
    $stderr = $stderrTask.GetAwaiter().GetResult()

    if ($stdout) { Write-Output ($stdout.TrimEnd()) }
    if ($stderr) { Write-Output ($stderr.TrimEnd()) }
    if ($proc.ExitCode -ne 0) {
        throw "TabPulseTest failed with exit code $($proc.ExitCode)"
    }
}
finally {
    if ($null -eq $prevNoRealMusic) {
        Remove-Item Env:FILEBANK_NO_REAL_MUSIC -ErrorAction SilentlyContinue
    } else {
        $env:FILEBANK_NO_REAL_MUSIC = $prevNoRealMusic
    }
    if ($null -eq $prevNoRealWatcher) {
        Remove-Item Env:FILEBANK_NO_REAL_CODEX_WATCHER -ErrorAction SilentlyContinue
    } else {
        $env:FILEBANK_NO_REAL_CODEX_WATCHER = $prevNoRealWatcher
    }
    if (Test-Path -LiteralPath $tempDir) {
        Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
