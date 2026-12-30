$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /optimize+ /target:winexe /out:FileBank.exe /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:Accessibility.dll Shelf.cs Dock.cs Cards.cs Surface.cs Bank.cs Export.cs ConfirmedDropData.cs PictureZoom.cs
if ($LASTEXITCODE) { throw "Build failed" }
