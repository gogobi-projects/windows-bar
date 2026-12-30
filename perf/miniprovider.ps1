param(
    [int]$TimeoutSeconds = 60
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$sourceDir = Join-Path $repoRoot "source"
$miniProviderCs = Join-Path $sourceDir "MiniProvider.cs"
$testCs = Join-Path $PSScriptRoot "MiniProviderTest.cs"

if (-not (Test-Path -LiteralPath $miniProviderCs)) {
    throw "MiniProvider.cs not found: $miniProviderCs"
}
if (-not (Test-Path -LiteralPath $testCs)) {
    throw "MiniProviderTest.cs not found: $testCs"
}

$csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path -LiteralPath $csc)) {
    $csc = Join-Path $env:WINDIR "Microsoft.NET\Framework\v4.0.30319\csc.exe"
}
if (-not (Test-Path -LiteralPath $csc)) {
    throw "C# 5 compiler not found: $csc"
}

$tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("fb_miniprovider_bin_" + [System.Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $tempDir -Force | Out-Null

try {
    # 1. Verify MiniProvider.cs compiles cleanly as a library with build.ps1's exact references
    $libDll = Join-Path $tempDir "MiniProvider.dll"
    $compileLib = & $csc /nologo /optimize+ /target:library "/out:$libDll" /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:Accessibility.dll $miniProviderCs 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw ("MiniProvider library build failed:`n" + ($compileLib -join "`n"))
    }

    # 2. Build and run isolated MiniProviderTest.exe
    $testExe = Join-Path $tempDir "MiniProviderTest.exe"
    $compileTest = & $csc /nologo /optimize+ "/out:$testExe" $miniProviderCs $testCs 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw ("MiniProviderTest build failed:`n" + ($compileTest -join "`n"))
    }

    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $testExe
    $psi.Arguments = '"' + $csc + '"'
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
        throw "MiniProviderTest timed out after $TimeoutSeconds seconds."
    }

    $stdout = $stdoutTask.GetAwaiter().GetResult()
    $stderr = $stderrTask.GetAwaiter().GetResult()

    if ($stdout) { Write-Output ($stdout.TrimEnd()) }
    if ($stderr) { Write-Output ($stderr.TrimEnd()) }
    if ($proc.ExitCode -ne 0) {
        throw "MiniProviderTest exited with code $($proc.ExitCode)"
    }
}
finally {
    if (Test-Path -LiteralPath $tempDir) {
        Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
