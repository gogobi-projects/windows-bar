param(
    [int]$TimeoutSeconds = 60
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$sourceDir = Join-Path $repoRoot "source"
$watcherCs = Join-Path $sourceDir "AgentCompletionWatcher.cs"
$codexWatcherCs = Join-Path $sourceDir "CodexCompletionWatcher.cs"
$testCs = Join-Path $PSScriptRoot "AgentCompletionWatcherTest.cs"

if (-not (Test-Path -LiteralPath $watcherCs)) {
    throw "AgentCompletionWatcher.cs not found: $watcherCs"
}
if (-not (Test-Path -LiteralPath $codexWatcherCs)) {
    throw "CodexCompletionWatcher.cs not found: $codexWatcherCs"
}
if (-not (Test-Path -LiteralPath $testCs)) {
    throw "AgentCompletionWatcherTest.cs not found: $testCs"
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

$tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("fb_agentwatcher_bin_" + [System.Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $tempDir -Force | Out-Null

try {
    # 1. Verify AgentCompletionWatcher.cs compiles standalone as a C# 5 library
    $libDll = Join-Path $tempDir "AgentCompletionWatcher.dll"
    $compileLib = & $csc /nologo /optimize+ /target:library "/out:$libDll" $watcherCs 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw ("AgentCompletionWatcher standalone library build failed:`n" + ($compileLib -join "`n"))
    }

    # 2. Verify AgentCompletionWatcher.cs compiles cleanly alongside all existing source/*.cs files
    $allSources = Get-ChildItem -LiteralPath $sourceDir -Filter "*.cs" | Where-Object {
        $_.Name -ne "Test.cs" -and $_.Name -ne "BankTest.cs" -and $_.Name -ne "DropTest.cs"
    } | ForEach-Object { $_.FullName }
    $combinedExe = Join-Path $tempDir "FileBankWithAgentWatcher.exe"
    $compileCombined = & $csc /nologo /optimize+ /target:winexe "/out:$combinedExe" /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:Accessibility.dll /r:System.Web.Extensions.dll $allSources 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw ("Combined source build with AgentCompletionWatcher.cs failed:`n" + ($compileCombined -join "`n"))
    }

    # 3. Verify AgentCompletionWatcher binds cleanly to an Action<string,string> CodexCompletionWatcher shape
    $stubCs = Join-Path $tempDir "CodexStubProbe.cs"
    @'
using System;
using System.IO;
using System.Threading;

internal sealed class CodexCompletionWatcher : IDisposable
{
    static Action<string, string> lastCallback;
    public CodexCompletionWatcher(Action<string, string> completed) { lastCallback = completed; }
    internal CodexCompletionWatcher(Action<string, string> completed, string codexHomeOverride) { lastCallback = completed; }
    public static void Fire(string p, string prev) { if (lastCallback != null) lastCallback(p, prev); }
    public void Dispose() { lastCallback = null; }
}

class ProbeMain
{
    static int Main()
    {
        string gotProvider = null;
        string gotPreview = null;
        ManualResetEventSlim hit = new ManualResetEventSlim(false);
        string missingDb = Path.Combine(Path.GetTempPath(), "fb_missing_" + Guid.NewGuid().ToString("N") + "\\statev2.sqlite");
        using (AgentCompletionWatcher w = new AgentCompletionWatcher(delegate(string p, string prev)
        {
            gotProvider = p;
            gotPreview = prev;
            hit.Set();
        }, missingDb, "dummy-codex-home"))
        {
            CodexCompletionWatcher.Fire("Codex", "Stub 2-arg callback");
            if (!hit.Wait(2000)) throw new Exception("Timed out waiting for 2-arg CodexCompletionWatcher binding");
            if (gotProvider != "Codex" || gotPreview != "Stub 2-arg callback")
                throw new Exception("Unexpected payload: " + gotProvider + " / " + gotPreview);
        }
        return 0;
    }
}
'@ | Set-Content -LiteralPath $stubCs -Encoding ASCII

    $stubExe = Join-Path $tempDir "CodexStubProbe.exe"
    $compileStub = & $csc /nologo /optimize+ "/out:$stubExe" $watcherCs $stubCs 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw ("2-arg CodexCompletionWatcher binding probe failed:`n" + ($compileStub -join "`n"))
    }
    Invoke-ProcessWithTimeout $stubExe 20
    Write-Output "PASS: TwoArgCodexWatcherReflectionProbe"

    # 4. Build and run full isolated AgentCompletionWatcherTest.exe against real CodexCompletionWatcher.cs + synthetic fixtures
    $testExe = Join-Path $tempDir "AgentCompletionWatcherTest.exe"
    $compileTest = & $csc /nologo /optimize+ "/out:$testExe" $watcherCs $codexWatcherCs $testCs 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw ("AgentCompletionWatcherTest build failed:`n" + ($compileTest -join "`n"))
    }

    Invoke-ProcessWithTimeout $testExe $TimeoutSeconds
}
finally {
    if (Test-Path -LiteralPath $tempDir) {
        Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
