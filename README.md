# AORUS FO48U firmware patches, control utility and flasher

Unofficial work on the Gigabyte AORUS FO48U monitor, in three parts:

1. **A small Windows utility** that controls the monitor over the video cable. No firmware change needed.
2. **Experimental patches for firmware F08** that fix HDR brightness resets and two ways the picture gets stuck too dark, soften the static-image dimming, correct a panel-protection prompt, and run APCS when the monitor goes to sleep.
3. **An experimental flasher** that backs up and writes the monitor's firmware over USB.

> [!WARNING]
> **No patched image has ever been flashed to a monitor.** The patches have only been tested in an 8051 emulator. The monitor appears to have a fallback for an interrupted flash (see [Fallback firmware](#fallback-firmware)), but it has never been tried, and it does not protect against a complete image that has a fault. Flashing one could permanently brick your monitor. Not affiliated with or endorsed by Gigabyte.

## Status

| Part | Tested on a real FO48U | Tested in the emulator |
|---|---|---|
| Utility: reading status, brightness, contrast, volume | Yes, on one monitor with an AMD card. Not on NVIDIA | Status, brightness and HDR state replies |
| Utility: changing brightness, contrast, volume | No | Only the packet bytes were checked |
| Utility: starting APCS / AOCS | No | Yes: the stock firmware accepts the command and queues the cycle |
| Firmware patches | **No** | Yes |
| Flasher: identifying the monitor, checksums, restart | Yes, on one monitor (flash chip C8-40-16, GigaDevice 4 MB) | On a simulated flash chip, not the 8051 emulator |
| Flasher: backup | Yes, on that monitor. Its firmware area is byte-identical to stock F08 | On a simulated flash chip |
| Flasher: erasing, writing and reading back an unused bank (`writetest`) | Yes, on that monitor | On a simulated flash chip |
| Flasher: recovering from a broken USB transfer | Yes, on that monitor, in the unused bank, with transfers broken off on purpose (`writetest`, 27 December 2026) | On a simulated flash chip |
| Flasher: writing firmware | **No** | On a simulated flash chip |

## Terms

- **APCS**: the short panel-protection cycle. Due after 4 hours of use since the last run.
- **AOCS**: the long cycle, due at multiples of 1500 hours. The firmware says it takes about an hour.
- **ASC**: dims the screen when the picture is static.

## Control utility

Requirements: Windows, an AMD or NVIDIA graphics card with its driver installed, and the FO48U connected directly to that card. It uses the driver's own interface (`atiadlxx.dll` or `nvapi64.dll`), so it does not work on Intel graphics. **NVIDIA support has only been tested with a simulated driver, not on a real NVIDIA card.** It only talks to a display that identifies itself as an FO48U.

Build it with the C# compiler included in Windows:

```powershell
powershell -ExecutionPolicy Bypass -File utility\build.ps1
```

This creates three programs in `dist/`: `FO48U-Control.exe` (a window with sliders, status and APCS/AOCS buttons), `fo48uflash.exe` (see [Flasher](#flasher)) and `fo48uctl.exe` (command line):

```
fo48uctl status                 panel hours, APCS/AOCS run counts and due flags, brightness
fo48uctl brightness [0-100]     show or set; also contrast, volume
fo48uctl get HH                 read a standard DDC/CI code (hex)
fo48uctl vget HH                read a vendor E0 subcommand (hex)
fo48uctl apcs | aocs            start a cycle (asks first)
fo48uctl packet ...             print the bytes of a command without sending it
```

Do not unplug or switch off the monitor while APCS or AOCS is running. Running AOCS more often than needed may wear the panel.

On stock firmware, brightness set over DDC/CI while in HDR is lost when the menu opens or the monitor wakes. That is the bug the `ddcci_brightness` patch addresses.

## Firmware patches

| Name | Stock F08 | Patched |
|---|---|---|
| `ddcci_brightness` | DDC/CI brightness (VCP 10h) always reads and writes the SDR value, even in HDR | Uses the HDR value while HDR is active |
| `prompt` | The "Please turn off the power for panel protection" message also appears if the stored last-run hour is ahead of the hour counter, because the subtraction wraps around | Message appears only after a real 36 hours without APCS |
| `asc` | After 5 / 10 minutes, dims to 50% / 30% of your setting in SDR, or 70% / 50% in HDR. Screensaver at 15 minutes | Steps at 10 / 20 minutes, screensaver at 30. SDR uses the milder 70% / 50%. Never dims below 30, or below your own setting if that is lower |
| `sleepapcs` | A due APCS runs only when you press the power button. On signal loss the monitor sleeps and leaves it pending | On signal loss, a due APCS runs first, then the monitor sleeps |
| `hdr_brightness_restore` | If the monitor sets up the picture before it knows the signal is HDR, the panel stays at the SDR brightness until the menu opens. Turning HDR off and on in Windows can trigger it | The HDR brightness is set as soon as the monitor switches to HDR |
| `dimming_restore` | If a message is on screen when a dimmed still picture starts to move, the picture stays dimmed until the menu opens | The brightness is restored as soon as the picture moves |

The `prompt` patch fixes one confirmed fault in the code. Whether it is the cause of the prompt some owners see straight after APCS has not been confirmed.

Without the `hdr_brightness_restore` patch, a workaround is to set the SDR brightness to the same value as the HDR one. It has worked so far on the one monitor where it was tried. See [HDR stuck too dark](#hdr-stuck-too-dark). After `hdr_brightness_restore`, a return to HDR also cancels any static-image dimming in progress, as a return to SDR does on stock firmware.

### HDR stuck too dark

Stock F08 has two faults that leave the picture too dark until the menu opens. Both are confirmed in the emulator. The first also fits what was seen on a real monitor, described below:

| Fault | Panel stays at | Fixed by |
|---|---|---|
| The picture is set up before the monitor knows the signal is HDR | the SDR brightness | `hdr_brightness_restore` |
| Static-image dimming does not end. If a menu page or message is on screen when a still picture starts to move, the firmware restarts its timer but does not restore the brightness | 70% or 50% of the HDR brightness (stock) | `dimming_restore` |

Opening the menu restores the brightness first, so it does not cause the second fault. The 36-hour "turn off the power" message, the power-off message and the signal banner can. How often either fault happens in normal use is not known.

`dimming_restore` changes two bytes: they skipped the restore while anything was on screen. Dimming itself is unchanged. The dimming check runs only from the main loop, which waits while APCS or AOCS runs, so the patch cannot send a brightness to the panel during a cycle.

#### Turning HDR off and on in Windows

On one FO48U with stock F08, HDR brightness 100 and SDR brightness 50, turning HDR off and on in Windows leaves the picture too dark after enough tries, but not every time. Opening the menu brings it back. It has not got stuck since the SDR brightness was set to 100. That points to the first fault, because the second does not depend on the SDR brightness.

The emulator shows why it only happens sometimes. The monitor sets up the picture and learns that the signal is HDR in two separate steps, in either order:

| What happens when HDR comes back | Stock F08 | With `hdr_brightness_restore` |
|---|---|---|
| The monitor knows it is HDR before it sets up the picture | HDR brightness | HDR brightness |
| It finds out afterwards | Stuck at the SDR brightness | HDR brightness |
| The signal never drops, only the information changes | Stuck at the SDR brightness | HDR brightness |

In 800 random timings, including repeated drop-outs, stock got stuck in all 238 cases of the last two kinds and in no others. The patched firmware never did. The timing of the real signal has not been measured, and the patch itself has not been tried on a monitor.

### Effects of `sleepapcs`

- If you wake the PC during APCS, the screen stays dark until it finishes, about 5 minutes 20 seconds at most, plus a 5-second pause that keeps the panel's supply from being switched straight back on. By the code, the power button cancels it and the monitor turns back on about 3 seconds later.
- Any signal loss long enough to put the monitor to sleep can start it, including a slow reboot or an unplugged cable.
- If the cycle is interrupted, APCS stays due and is tried again at the next sleep.
- AOCS is not started this way. Neither is APCS when software puts the monitor to sleep with a DDC/CI power command.

### Building a patched image

You need Python 3 (no packages) and your own copy of F08. Firmware is not included in this repository. The patcher accepts only this exact file:

```
FO48U_MP_F08_20221115_r9120_SIDEKICK_USE.bin   (2,031,616 bytes)
MD5     d4324c6c88abea48b1ee896f7e14ee9f
SHA-256 3dd2e95afce675d3b299dc29bffa1bf43aaee5efdad12d88a562442804bfdf5f
```

With that file saved as `F08.bin`:

```
python tools/patch_f08.py F08.bin patched.bin
```

This applies all six patches. `--only`, with names separated by commas, applies just some of them. The dimming is adjustable with `--asc-minutes 10,20,30` and `--asc-floor 30`. The tool checks the original bytes before changing them, prints every change, and will not overwrite an existing file.

With all patches and the default dimming settings, 188 bytes change and the SHA-256 of the result is:

```
9829e14ebd2a8d705aba516d43b083e4f945abba6436e34cadb768feaa4fe165
```

**Do not flash an earlier build** (SHA-256 starting `b12f2de5`). It had patch code at addresses FF00-FFFF, a range that no code bank of F05, F06 or F08 uses. If the processor cannot run code there, the monitor would crash when switching to HDR or going to sleep. The patcher and the emulator now reject code in that range, and `fo48uflash` refuses that build.

The byte-level changes are listed in [`patched/`](patched/).

### Unknown before flashing

- Whether the main firmware checks itself anywhere. No such check was found in the code, and the start-up code that chooses it checks only two bytes, which the patches do not change. Modified firmware does start on a real Gigabyte M28U, a related monitor, without any checksum being corrected ([m28u-smartod](https://github.com/77x7/m28u-smartod)).
- Whether the fallback firmware works in practice after a failed flash.
- Whether the real panel wakes correctly after APCS followed by sleep. In the emulator, the power and panel sequence ends in the same state as on stock firmware, whether the signal returns at once or later.
- Whether a PC that wakes during APCS is noticed right after it. By the code, the sleeping monitor keeps checking its inputs. If it stays dark, press the power button.

## Flasher

`fo48uflash.exe` needs the monitor's USB upstream port connected to the PC. It works with any graphics card. On the one monitor tested, the picture stayed usable during `check` and `backup`. Avoid the monitor's buttons and anything that changes the signal (HDR, resolution, sleep) while they run. For `flash`, use a second screen, because the picture may be lost.

Before each command except `usb`, make sure the monitor is awake and stays awake: turn off the screen saver and the PC's screen and sleep timers, and close programs that control the monitor. On the M28U, reading flash in standby returns only zeros. `fo48uflash` stops if it sees that. The monitor restarts at the end. If the PC has turned the screen off by then, the monitor may stay dark until you press its power button.

```
fo48uflash usb                                   ask the monitor on USB for its model
fo48uflash check  F08.bin                        compare the monitor's firmware with a file
fo48uflash backup my-monitor.bin                 save the whole 4 MB flash (about 35 minutes)
fo48uflash writetest my-monitor.bin              try out writing on one unused bank (about 5 minutes)
fo48uflash flash  NEW.bin --backup my-monitor.bin
```

`usb` is an ordinary DDC/CI read that does not disturb the monitor. The other commands ask the same question first, and stop if the answer is not `FO48U`. `check` and `backup` change no flash contents, but they do stop the monitor's processor and restart it afterwards. Start with `usb`, then `check`, `backup` and `writetest`. Do not share the backup file: it contains your monitor's serial number and possibly other data unique to it.

`writetest` is a real write, but to a part of the flash that nothing uses: bank 37 (370000h-37FFFFh), which is blank in F06, F08 and the patched image, as are the banks on both sides. It releases the write protection, then erases the bank, fills it with a test pattern and reads it back. Then it breaks off pages on purpose, in five different ways, to see whether the flasher can recover from a broken USB transfer on the real chip. After that it breaks off one more and writes the whole bank again, with the same retry that `flash` uses. What the chip did meanwhile is written to the log file. Then it erases the bank again and turns the write protection back on. The rest of the flash is compared with the backup by checksum before and after, so the backup must hold the firmware the monitor has now. If the test fails but the rest is unchanged, the monitor restarts as usual. If it cannot confirm that, it does not restart the monitor and says what to do. Run it before the first `flash`: it shows whether writing works on your monitor while its firmware stays in place. If it was interrupted, run it again with `--resume`. It does not test the fallback firmware or a patched image.

`flash` only starts if the image is stock F06, stock F08 or the fully patched image above (`--sha256` allows another one by its full hash), and the first 2 MB of the backup matches the connected monitor. Flashing never changes that part, so one backup keeps working whatever firmware is installed. The backup is there for safety: `fo48uflash` cannot write it back, and to return to stock you flash the stock F08 file. Only the banks whose checksums differ from the image are written, plus the first bank, which holds the mark that makes the monitor start the main firmware. Going from stock F08 to the patched image means writing 4 of 31 banks. Writing one took about 25 seconds in the write test, so the monitor should have no complete main firmware for about 2 minutes, instead of 12 with all banks. `--all` writes every bank. Each bank is checked after writing and tried up to three times. A USB transfer that fails partway through a page leaves data in the chip's page buffer, which spoils the pages written after it. So before each retry, `fo48uflash` brings the buffer back into step and checks that with test pages. How the chip handles a half-filled buffer is not documented, but the write test showed it: the buffer is a ring of 512 bytes, each page write takes the next 256 whether or not they have arrived, and it never reports that it is full. So `fo48uflash` measures with test pages how far the buffer is out of step and adds exactly the missing bytes. The simulated chip behaves the same way: it returns the same test pages as the real one did. The first two versions of this recovery guessed at the behaviour and failed on the real chip; this one passed. Do not flash unless `writetest` says that the recovery works. Before each erase, the address is read back from the chip, so that a lost transfer does not make it erase the start-up firmware. At the end all 31 banks are read back and compared byte by byte, including those that were not written, because the chip's 8-bit checksum misses about 1 in 256 errors. Then the write protection is turned back on, and the chip is asked whether it is. Expect roughly 20 minutes for the patched image and 30 with `--all`. These are estimates based on the write test, as no real flash has been done yet. Close other programs that control the monitor, such as OSD Sidekick, or the USB device will not open. If it fails, **leave the monitor powered** and run the same command with `--resume`.

The M28U has a related scaler (RTD2718QD) and the same flash chip, with the same ID and protection status. Its owner's [notes](https://github.com/77x7/m28u-smartod/blob/HEAD/notes/FINDINGS.md) report five successful flashes with the same chip commands, over the video cable instead of USB. A first attempt was refused because the chip's write-protect pin was still active; setting bit 2 of register E3 released it. `fo48uflash` does the same, as `RFlash.dll` does, and F08 raises that pin around its own flash commands (`11:9FF8`). The write test has since shown that erasing and writing work on the FO48U too.

What is known about the update process, from `RFlash.dll` in OSD Sidekick (22.06.07). Gigabyte's standalone FO48U updater, `FWUPD`, has a separate build of that library; reading its code shows the same sequence and the same mode (type 2):

- It uses Realtek's programming mode: I2C address 94h, tunnelled through USB HID device 0BDA:1100. The PC drives the flash chip directly while the monitor's processor is stopped.
- The update file is written to flash 200000h-3EFFFFh, first bank erased first and written last. The first 2 MB and the last 64 KB are not touched. The DLL also has a "BootCode" option that writes from address 0 instead.
- OSD Sidekick only checks that the file contains the model name `FO48U`. There is no signature or whole-file checksum on the PC side.
- `FWUPD` identifies the monitor over USB with vendor command E0 5E, which returns the model name. `fo48uflash` uses the same command. `FWUPD` does not check the firmware file's contents.
- Neither updater reads flash back. On a real FO48U, the data port returns a leftover byte in place of the first one after each read command, so `fo48uflash` takes that byte from the result registers. Every 4 KB is compared with the chip's own checksum and the backup stops on a mismatch.

## Tests

```
python tools/test_patches.py F08.bin                             # ddcci_brightness, prompt, asc
python tools/test_sleep_apcs.py F08.bin                          # sleepapcs
python tools/test_sleep_wake.py F08.bin                          # sleepapcs, through the real power code: sleep, wake
python tools/test_hdr_brightness_restore.py F08.bin              # hdr_brightness_restore
python tools/test_hdr_switch.py F08.bin                          # hdr_brightness_restore, turning HDR off and on at 300 random timings
python tools/test_image.py F08.bin patched.bin                   # static checks of a patched image
python tools/test_utility.py F08.bin dist/fo48uctl.exe           # utility packets
python tools/test_dimming_restore.py F08.bin                     # dimming_restore
pwsh tools/test_flash.ps1 -Firmware F08.bin                      # flasher, on a simulated chip
python tools/test_model.py F08.bin F06.bin                       # the flasher's model check (F06 optional)
pwsh tools/test_nvidia.ps1                                       # NVIDIA code, with a simulated driver
```

The flasher test can also take `-VendorDll RFlash.dll` (extracted from OSD Sidekick, with `RtHIDlib.dll` beside it). It then runs the vendor's own code against the simulator and confirms that both produce exactly the same register writes.

The Python tests run the real firmware code in the emulator, comparing stock with patched behaviour or feeding it the utility's packets. The emulator has no peripherals or interrupts, and calls that touch hardware are replaced with stand-ins. Passing shows the logic does what was intended, not that it works on a monitor.

## Technical notes

All of this comes from F08. Other versions may differ.

### Image layout

Realtek scaler with banked 8051 code: 31 banks of 64 KiB, where file offset = bank × 0x10000 + address. Code is in banks 00-13 (hex), and addresses 0000-536B are the same in each of them. Calls between banks go through small stubs in that shared area. Addresses below are written `bank:address`.

### Key addresses

| Address | Meaning |
|---|---|
| `D127` / `D13B` | SDR / HDR brightness |
| `D12D` | bit 0 APCS due, bit 1 AOCS due |
| `D12E-D12F` | panel hour of the last run |
| `D130-D131` / `D132-D133` | APCS / AOCS run counts |
| `D13D-D13E` | panel hours |
| `D35C-D35D` | menu page or message on screen, 0 for none |
| `D8F9` | power state: high half current, low half requested (1 off, 2 on, 3 sleep) |
| `12:7BEF` / `12:8566` | standard DDC/CI set / get |
| `0C:539D` | vendor E0 commands |
| `07:8D45` / `04:B522` | signal state machine / picture set-up steps |
| `0F:ED5E` | brightness at picture set-up: HDR value only if the picture is already known to be HDR |
| `04:E4A6` | periodic HDR check, leads to `13:8190` (HDR settings, no brightness on stock) or `13:782B` (SDR settings and brightness) |
| `0D:C236` | static-image dimming |
| `0D:CA0B` | minute tick: hour counter, 4-hour and 1500-hour checks |
| `13:64A9` | 36-hour prompt |
| `12:9091` | event handler, including APCS (event 1E) and sleep on signal loss (event 06) |

### Vendor DDC/CI commands

Reads, sent to I2C address 6E:

```
51 83 01 E0 <sub> <checksum>
```

The checksum is the XOR of 6E and all preceding bytes. The reply is 11 bytes, and its checksum is the XOR of 50 and all preceding bytes:

```
6E 88 02 00 E0 <sub> <max hi> <max lo> <value hi> <value lo> <checksum>
```

| Sub | Value |
|---|---|
| `53` | 1 while the monitor is in HDR |
| `7F` | panel hours |
| `80` / `81` | APCS due / run count |
| `82` / `83` | AOCS due / run count |

Writes. **These start a cycle immediately, with no confirmation:**

```
51 85 03 E0 80 00 02 DB     start APCS
51 85 03 E0 82 00 02 D9     start AOCS
```

### Built-in debugger

F08 also contains a Realtek debugger that can read any memory address, reached over I2C at address 6A after a switch-on command. The utility does not use it. From the code, it listens only on HDMI 2, normal DDC/CI stops while it is on, and it can write memory as well as read it.

## Repository contents

| Path | Purpose |
|---|---|
| `utility/` | Utility source (`Core.cs`, `Gpu.cs`, `Cli.cs`, `Gui.cs`), flasher source (`Isp.cs`, `Flash.cs`) and build script, which outputs to `dist/` |
| `tools/patch_f08.py` | Patcher |
| `tools/dis51.py`, `tools/analyze.py` | Banked 8051 disassembler; full listing with cross-references (`analyze.py F08.bin outdir`) |
| `tools/emu51.py` | 8051 emulator used by the tests |
| `tools/test_*.py`, `tools/test_*.ps1`, `tools/FlashTest.cs`, `tools/NvidiaTest.cs` | Tests |
| `patched/*.txt` | Byte-level change lists |

## Credits

This started from a Reddit post, [Reverse-engineering the AORUS FO48U firmware](https://www.reddit.com/r/OLED_Gaming/comments/1vec8uk/reverseengineering_the_aorus_fo48u_firmware/), which mapped the image layout, the panel-protection timers and the SDR/HDR brightness split, and listed the fixes owners wanted. The analysis, patches, utility and this README were produced with Claude Code (AI).

## License

[MIT](LICENSE). This covers the code and documentation in this repository, not Gigabyte's firmware.

### Fallback firmware

A backup of one FO48U shows how the 4 MB flash is used:

| Flash address | Contents |
|---|---|
| 000000h-13FFFFh | A complete older firmware, F05 (20210923) |
| 140000h-1EFFFFh | Blank |
| 1F0000h-1FFFFFh | Data for this monitor, such as EDIDs with its serial number |
| 200000h-3EFFFFh | The main firmware, F08. This is the only part an update writes |
| 3F0000h-3FFFFFh | Blank |

The monitor starts in F05. Early in its start-up, F05 reads two bytes at 20F8FEh, in the first bank of the main firmware. If they are `AA 55`, it jumps to the main firmware. If not, F05 keeps running. An update erases that bank first and writes it last, so an interrupted update should leave the monitor starting in F05, ready to be flashed again.

- This comes from the code and from running that code in the emulator (`tools/test_fallback.py my-monitor.bin`). It has never been tried on a monitor.
- Only those two bytes are checked. An image that was written completely but crashes will still be started, so the fallback does not protect against a faulty patch. Programming mode may still work then, because the PC drives the flash chip directly, but that is not confirmed.
- Other monitors may hold a different fallback version. Check your own backup.
