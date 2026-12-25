# Builds both programs with the C# compiler included in Windows.
$ErrorActionPreference = 'Stop'
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
Push-Location $PSScriptRoot
try {
    & $csc /nologo /o /platform:x64 /out:fo48uctl.exe Core.cs Cli.cs; if ($LASTEXITCODE) { throw 'CLI build failed' }
    & $csc /nologo /o /platform:x64 /target:winexe /out:FO48U-Control.exe Core.cs Gui.cs; if ($LASTEXITCODE) { throw 'GUI build failed' }
} finally { Pop-Location }
