$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot
New-Item -ItemType Directory -Path work -Force | Out-Null
$prevNoRealMusic = $env:FILEBANK_NO_REAL_MUSIC
$env:FILEBANK_NO_REAL_MUSIC = "1"
try {
    & .\build.ps1
    $csc="$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
    & $csc /nologo /out:work\BankTest.exe /r:System.Drawing.dll /r:Accessibility.dll Bank.cs Export.cs BankTest.cs
    if ($LASTEXITCODE) { throw "Bank test build failed" }
    .\work\BankTest.exe
    if ($LASTEXITCODE) { throw "Bank test failed" }
    & $csc /nologo /out:work\UiTest.exe /r:System.Drawing.dll /r:System.Windows.Forms.dll Test.cs
    if ($LASTEXITCODE) { throw "UI test build failed" }
    .\work\UiTest.exe
    if ($LASTEXITCODE) { throw "UI test failed" }
    & $csc /nologo /out:work\DropTest.exe /r:System.Windows.Forms.dll ConfirmedDropData.cs DropTest.cs
    if ($LASTEXITCODE) { throw "Drop test build failed" }
    .\work\DropTest.exe
    if ($LASTEXITCODE) { throw "Drop test failed" }
} finally {
    if ($null -eq $prevNoRealMusic) {
        Remove-Item Env:FILEBANK_NO_REAL_MUSIC -ErrorAction SilentlyContinue
    } else {
        $env:FILEBANK_NO_REAL_MUSIC = $prevNoRealMusic
    }
}
