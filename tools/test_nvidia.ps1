# Tests the NVIDIA code with a simulated driver; no NVIDIA card is needed and nothing is sent to a monitor.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot; $exe = Join-Path $env:TEMP "fo48u_nvtest_$PID.exe"
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /o /platform:x64 "/out:$exe" "$root\utility\Core.cs" "$root\utility\Gpu.cs" "$root\tools\NvidiaTest.cs"
if ($LASTEXITCODE) { throw 'build failed' }
try { & $exe; $code = $LASTEXITCODE } finally { Remove-Item $exe -ErrorAction SilentlyContinue }
exit $code
