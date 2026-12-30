param(
    [Parameter(Mandatory = $true)]
    [string]$Exe,
    [int]$TimeoutSeconds = 60
)

$ErrorActionPreference = "Stop"

if (-not (Test-Path -LiteralPath $Exe)) {
    throw "Target executable not found: $Exe"
}
$resolvedExe = (Resolve-Path -LiteralPath $Exe).Path

$csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path -LiteralPath $csc)) {
    $csc = Join-Path $env:WINDIR "Microsoft.NET\Framework\v4.0.30319\csc.exe"
}
if (-not (Test-Path -LiteralPath $csc)) {
    throw "C# 5 compiler not found: $csc"
}

$harnessSource = Join-Path $PSScriptRoot "Reveal.cs"
$tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("fb_reveal_bin_" + [System.Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $tempDir -Force | Out-Null

$prevNoRealMusic = $env:FILEBANK_NO_REAL_MUSIC
$env:FILEBANK_NO_REAL_MUSIC = "1"
try {
    $harnessExe = Join-Path $tempDir "Reveal.exe"
    $compileOut = & $csc /nologo /optimize+ /r:System.Drawing.dll /r:System.Windows.Forms.dll "/out:$harnessExe" $harnessSource 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw ("Reveal harness build failed:`n" + ($compileOut -join "`n"))
    }

    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $harnessExe
    $psi.Arguments = '"' + $resolvedExe + '"'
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
        throw "Reveal harness timed out after $TimeoutSeconds seconds."
    }

    $stdout = $stdoutTask.GetAwaiter().GetResult()
    $stderr = $stderrTask.GetAwaiter().GetResult()

    if ($proc.ExitCode -ne 0) {
        throw ("Reveal harness exited with code $($proc.ExitCode)`n$stderr`n$stdout")
    }

    Write-Output "exe=$resolvedExe"
    Write-Output ($stdout.TrimEnd())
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
