# Builds the programs into ..\dist with the C# compiler included in Windows.
$ErrorActionPreference = 'Stop'
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$dist = Join-Path (Split-Path $PSScriptRoot) 'dist'
New-Item -ItemType Directory -Force $dist | Out-Null
Push-Location $PSScriptRoot
try {
    & $csc /nologo /o /platform:x64 "/out:$dist\fo48uctl.exe" Core.cs Gpu.cs Cli.cs; if ($LASTEXITCODE) { throw 'CLI build failed' }
    & $csc /nologo /o /platform:x64 /target:winexe "/out:$dist\FO48U-Control.exe" Core.cs Gpu.cs Gui.cs; if ($LASTEXITCODE) { throw 'GUI build failed' }
    & $csc /nologo /o /platform:x64 "/out:$dist\fo48uflash.exe" Core.cs Gpu.cs Isp.cs Flash.cs; if ($LASTEXITCODE) { throw 'Flasher build failed' }
} finally { Pop-Location }
