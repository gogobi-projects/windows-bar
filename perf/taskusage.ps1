param(
    [int]$TimeoutSeconds = 60
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$sourceDir = Join-Path $repoRoot "source"
$taskUsageCs = Join-Path $sourceDir "TaskUsage.cs"
$testCs = Join-Path $PSScriptRoot "TaskUsageTest.cs"

if (-not (Test-Path -LiteralPath $taskUsageCs)) {
    throw "TaskUsage.cs not found: $taskUsageCs"
}
if (-not (Test-Path -LiteralPath $testCs)) {
    throw "TaskUsageTest.cs not found: $testCs"
}

$csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path -LiteralPath $csc)) {
    $csc = Join-Path $env:WINDIR "Microsoft.NET\Framework\v4.0.30319\csc.exe"
}
if (-not (Test-Path -LiteralPath $csc)) {
    throw "C# 5 compiler not found: $csc"
}

function Invoke-ProcessWithTimeout([string]$exePath, [int]$timeoutSec) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $exePath
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.CreateNoWindow = $true

    $proc = New-Object System.Diagnostics.Process
    $proc.StartInfo = $psi
    [void]$proc.Start()

    $stdoutTask = $proc.StandardOutput.ReadToEndAsync()
    $stderrTask = $proc.StandardError.ReadToEndAsync()

    if (-not $proc.WaitForExit($timeoutSec * 1000)) {
        try { $proc.Kill() } catch {}
        throw "$exePath timed out after $timeoutSec seconds."
    }

    $stdout = $stdoutTask.GetAwaiter().GetResult()
    $stderr = $stderrTask.GetAwaiter().GetResult()

    if ($stdout) { Write-Output ($stdout.TrimEnd()) }
    if ($stderr) { Write-Output ($stderr.TrimEnd()) }
    if ($proc.ExitCode -ne 0) {
        throw "$exePath exited with code $($proc.ExitCode)"
    }
}

$tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("fb_taskusage_bin_" + [System.Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $tempDir -Force | Out-Null

try {
    # 1. Verify TaskUsage.cs compiles standalone as a C# 5 library
    $libDll = Join-Path $tempDir "TaskUsage.dll"
    $compileLib = & $csc /nologo /optimize+ /target:library "/out:$libDll" /r:System.Web.Extensions.dll $taskUsageCs 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw ("TaskUsage standalone library build failed:`n" + ($compileLib -join "`n"))
    }

    # 2. Verify TaskUsage.cs compiles cleanly alongside all existing source/*.cs files
    $allSources = Get-ChildItem -LiteralPath $sourceDir -Filter "*.cs" | Where-Object {
        $_.Name -ne "Test.cs" -and $_.Name -ne "BankTest.cs" -and $_.Name -ne "DropTest.cs"
    } | ForEach-Object { $_.FullName }
    $combinedExe = Join-Path $tempDir "FileBankWithTaskUsage.exe"
    $compileCombined = & $csc /nologo /optimize+ /target:winexe "/out:$combinedExe" /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:Accessibility.dll /r:System.Web.Extensions.dll $allSources 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw ("Combined source build with TaskUsage.cs failed:`n" + ($compileCombined -join "`n"))
    }

    # 3. Build and run isolated TaskUsageTest.exe against synthetic SQLite fixtures
    $testExe = Join-Path $tempDir "TaskUsageTest.exe"
    $compileTest = & $csc /nologo /optimize+ "/out:$testExe" /r:System.Web.Extensions.dll $taskUsageCs $testCs 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw ("TaskUsageTest build failed:`n" + ($compileTest -join "`n"))
    }

    Invoke-ProcessWithTimeout $testExe $TimeoutSeconds
}
finally {
    if (Test-Path -LiteralPath $tempDir) {
        Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
