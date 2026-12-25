# Tests the flasher on a simulated chip; no USB device is opened.
# -VendorDll: optional path to RFlash.dll (with RtHIDlib.dll beside it) from OSD Sidekick. Its USB calls are redirected to the simulator.
param([Parameter(Mandatory)][string]$Firmware, [string]$VendorDll, [string[]]$Images = @())
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot; $exe = Join-Path $env:TEMP "fo48u_flashtest_$PID.exe"
& "$env:WINDIR\Microsoft.NET\Framework\v4.0.30319\csc.exe" /nologo /o /platform:x86 /main:FlashTest "/out:$exe" "$root\utility\Core.cs" "$root\utility\Gpu.cs" "$root\utility\Isp.cs" "$root\utility\Flash.cs" "$root\tools\FlashTest.cs"
if ($LASTEXITCODE) { throw 'build failed' }
$list = @((Resolve-Path $Firmware).Path)
if ($VendorDll) { $list += (Resolve-Path $VendorDll).Path } elseif ($Images) { throw '-Images needs -VendorDll' }
foreach ($i in $Images) { $list += (Resolve-Path $i).Path }
try { & $exe @list; $code = $LASTEXITCODE } finally { Remove-Item $exe -ErrorAction SilentlyContinue }
exit $code
