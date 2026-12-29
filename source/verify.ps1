$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot
New-Item -ItemType Directory -Path work -Force | Out-Null
$csc="$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
& $csc /nologo /out:work\BankTest.exe /r:System.Drawing.dll /r:Accessibility.dll Bank.cs Export.cs BankTest.cs
if ($LASTEXITCODE) { throw "Test build failed" }
.\work\BankTest.exe
if ($LASTEXITCODE) { throw "Bank test failed" }
& $csc /nologo /out:work\UiTest.exe Test.cs
if ($LASTEXITCODE) { throw "UI test build failed" }
.\work\UiTest.exe
if ($LASTEXITCODE) { throw "UI test failed" }
