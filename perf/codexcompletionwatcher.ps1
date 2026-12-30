param(
    [int]$TimeoutSeconds = 60
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$sourceDir = Join-Path $repoRoot "source"
$watcherCs = Join-Path $sourceDir "CodexCompletionWatcher.cs"
$testCs = Join-Path $PSScriptRoot "CodexCompletionWatcherTest.cs"

if (-not (Test-Path -LiteralPath $watcherCs)) {
    throw "CodexCompletionWatcher.cs not found: $watcherCs"
}
if (-not (Test-Path -LiteralPath $testCs)) {
    throw "CodexCompletionWatcherTest.cs not found: $testCs"
}

$csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path -LiteralPath $csc)) {
    $csc = Join-Path $env:WINDIR "Microsoft.NET\Framework\v4.0.30319\csc.exe"
}
if (-not (Test-Path -LiteralPath $csc)) {
    throw "C# 5 compiler not found: $csc"
}

$tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("fb_codexwatcher_bin_" + [System.Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $tempDir -Force | Out-Null

try {
    # 1. Verify CodexCompletionWatcher.cs compiles cleanly as a standalone library under C# 5
    $libDll = Join-Path $tempDir "CodexCompletionWatcher.dll"
    $compileLib = & $csc /nologo /optimize+ /target:library "/out:$libDll" $watcherCs 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw ("CodexCompletionWatcher library build failed:`n" + ($compileLib -join "`n"))
    }

    # 2. Verify CodexCompletionWatcher.cs compiles cleanly alongside all existing source/*.cs files
    $allSources = Get-ChildItem -LiteralPath $sourceDir -Filter "*.cs" | Where-Object {
        $_.Name -ne "Test.cs" -and $_.Name -ne "BankTest.cs" -and $_.Name -ne "DropTest.cs"
    } | ForEach-Object { $_.FullName }
    $combinedExe = Join-Path $tempDir "FileBankWithWatcher.exe"
    $compileCombined = & $csc /nologo /optimize+ /target:winexe "/out:$combinedExe" /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:Accessibility.dll /r:System.Web.Extensions.dll $allSources 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw ("Combined source build with CodexCompletionWatcher.cs failed:`n" + ($compileCombined -join "`n"))
    }

    # 3. Build and run isolated CodexCompletionWatcherTest.exe
    $testExe = Join-Path $tempDir "CodexCompletionWatcherTest.exe"
    $compileTest = & $csc /nologo /optimize+ "/out:$testExe" $watcherCs $testCs 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw ("CodexCompletionWatcherTest build failed:`n" + ($compileTest -join "`n"))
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
        throw "CodexCompletionWatcherTest timed out after $TimeoutSeconds seconds."
    }

    $stdout = $stdoutTask.GetAwaiter().GetResult()
    $stderr = $stderrTask.GetAwaiter().GetResult()

    if ($stdout) { Write-Output ($stdout.TrimEnd()) }
    if ($stderr) { Write-Output ($stderr.TrimEnd()) }
    if ($proc.ExitCode -ne 0) {
        throw "CodexCompletionWatcherTest exited with code $($proc.ExitCode)"
    }
}
finally {
    if (Test-Path -LiteralPath $tempDir) {
        Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
