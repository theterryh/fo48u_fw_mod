# Tests the flasher on a simulated chip; no USB device is opened.
# -VendorDll: optional path to RFlash.dll (with RtHIDlib.dll beside it) from OSD Sidekick. Its USB calls are redirected to the simulator.
param([Parameter(Mandatory)][string]$Firmware, [string]$VendorDll, [string[]]$Images = @())
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot; $exe = Join-Path $env:TEMP "fo48u_flashtest_$PID.exe"
& "$env:WINDIR\Microsoft.NET\Framework\v4.0.30319\csc.exe" /nologo /o /platform:x86 /main:FlashTest "/out:$exe" "$root\utility\Isp.cs" "$root\utility\Flash.cs" "$root\tools\FlashTest.cs"
if ($LASTEXITCODE) { throw 'build failed' }
$list = @((Resolve-Path $Firmware).Path)
$list += $(if ($VendorDll) { (Resolve-Path $VendorDll).Path } else { '-' })
foreach ($i in $Images) { $list += (Resolve-Path $i).Path }
# The parts do not depend on each other, so they run side by side
try {
    $jobs = foreach ($part in 'main', 'program', 'writetest', 'faults-all', 'faults-changed', 'faults-twice') {
        $i = [Diagnostics.ProcessStartInfo]::new($exe); foreach ($x in $list + $part) { $i.ArgumentList.Add($x) }
        $i.RedirectStandardOutput = $true; $i.RedirectStandardError = $true; $i.UseShellExecute = $false; $p = [Diagnostics.Process]::Start($i)
        [pscustomobject]@{ P = $p; Out = $p.StandardOutput.ReadToEndAsync(); Err = $p.StandardError.ReadToEndAsync() }
    }
    $code = 0
    foreach ($j in $jobs) { $j.P.WaitForExit(); $j.Out.Result + $j.Err.Result; if ($j.P.ExitCode) { $code = 1 } }
    if ($code) { 'FAILED' } else { 'ALL PASSED' }
} finally { foreach ($j in $jobs) { if (-not $j.P.HasExited) { $j.P.Kill(); $j.P.WaitForExit() } }; Remove-Item $exe -ErrorAction SilentlyContinue }
exit $code
