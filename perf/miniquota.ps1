param(
    [int]$TimeoutSeconds = 60
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$sourceDir = Join-Path $repoRoot "source"
$miniQuotaCs = Join-Path $sourceDir "MiniQuota.cs"
$testCs = Join-Path $PSScriptRoot "MiniQuotaTest.cs"

if (-not (Test-Path -LiteralPath $miniQuotaCs)) {
    throw "MiniQuota.cs not found: $miniQuotaCs"
}
if (-not (Test-Path -LiteralPath $testCs)) {
    throw "MiniQuotaTest.cs not found: $testCs"
}

$csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path -LiteralPath $csc)) {
    $csc = Join-Path $env:WINDIR "Microsoft.NET\Framework\v4.0.30319\csc.exe"
}
if (-not (Test-Path -LiteralPath $csc)) {
    throw "C# 5 compiler not found: $csc"
}

$tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("fb_miniquota_bin_" + [System.Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $tempDir -Force | Out-Null

try {
    # 1. Verify MiniQuota.cs compiles cleanly alongside all existing source/*.cs files
    $allSources = Get-ChildItem -LiteralPath $sourceDir -Filter "*.cs" | Where-Object {
        $_.Name -ne "Test.cs" -and $_.Name -ne "BankTest.cs" -and $_.Name -ne "DropTest.cs"
    } | ForEach-Object { $_.FullName }
    $combinedExe = Join-Path $tempDir "FileBankWithMiniQuota.exe"
    $compileCombined = & $csc /nologo /optimize+ /target:winexe "/out:$combinedExe" /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:Accessibility.dll /r:System.Web.Extensions.dll $allSources 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw ("Combined source build failed:`n" + ($compileCombined -join "`n"))
    }

    # 2. Build and run isolated MiniQuotaTest.exe
    $testExe = Join-Path $tempDir "MiniQuotaTest.exe"
    $compileTest = & $csc /nologo /optimize+ "/out:$testExe" /r:System.Web.Extensions.dll $miniQuotaCs $testCs 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw ("MiniQuotaTest build failed:`n" + ($compileTest -join "`n"))
    }

    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $testExe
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
        throw "MiniQuotaTest timed out after $TimeoutSeconds seconds."
    }

    $stdout = $stdoutTask.GetAwaiter().GetResult()
    $stderr = $stderrTask.GetAwaiter().GetResult()

    if ($stdout) { Write-Output ($stdout.TrimEnd()) }
    if ($stderr) { Write-Output ($stderr.TrimEnd()) }
    if ($proc.ExitCode -ne 0) {
        throw "MiniQuotaTest exited with code $($proc.ExitCode)"
    }
}
finally {
    if (Test-Path -LiteralPath $tempDir) {
        Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
