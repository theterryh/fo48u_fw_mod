"""Build a patched FO48U F08 image. EXPERIMENTAL: emulator-tested only, never run on a monitor.

  python tools/patch_f08.py IN.bin OUT.bin [--only ddcci_brightness,prompt,asc,sleepapcs,hdr_brightness_restore,dimming_restore]
         [--asc-minutes 10,20,30] [--asc-floor 30]

ddcci_brightness        DDC/CI VCP 10h reads and writes the HDR brightness while HDR is active (stock: always SDR)
prompt                  no "please turn off the power" prompt when the last-run hour is ahead of the hour counter
asc                     gentler static-image dimming: later steps, SDR uses the milder HDR curve, brightness floor
sleepapcs               when the monitor goes to sleep after losing the signal and APCS is due, run APCS first, then sleep
hdr_brightness_restore  when the picture goes back to HDR, set the HDR brightness (stock: stays at the SDR one)
dimming_restore         end static-image dimming when the picture moves, even with a message on screen (stock: stays dimmed)
"""
import argparse, hashlib
LAST = 0xFEFF     # no F05, F06 or F08 bank has code above this address, so the chip may not run code there
SHA = '3dd2e95afce675d3b299dc29bffa1bf43aaee5efdad12d88a562442804bfdf5f'
H = bytes.fromhex

def patches(minutes, floor):
    m1, m2, m3 = minutes
    return {
    # (bank, address, original bytes, new bytes)
    'ddcci_brightness': [
        # SET 10h: C=HDR? -> F885 (HDR setter used by the OSD) else F068 (SDR setter). Both clamp to 0..100.
        (0x12, 0x7E0F, '12d1594003744bf090cfdde0ff7e0002f068',
                       '12297a' '90cfdd' 'e0' 'ff' '7e00' '4003' '02f068' '02f885'),
        # "restore factory brightness" jumped into the middle of the code above; retarget to LJMP F068
        (0x12, 0x7DC4, '8056', '8055'),
        # GET 10h: load D127 (SDR) or D13B (HDR), then rejoin the stock reply code at 8666
        (0x12, 0x8657, '90d127e0fb7a00', '12297a02fef400'),
        (0x12, 0xFEF4, 'ff' * 11, '90d127' '5003' '90d13b' '028666'),
    ],
    'prompt': [
        # hours - last_run: bail out on borrow instead of treating it as ~65535 hours
        (0x13, 0x64BE, 'c3ef9424ee940050030265ac', '4017' 'ef9424ee9400' '400f' '0000'),
    ],
    'asc': [
        (0x0D, 0xC2BC, '940f', '94%02x' % m3),                # screensaver
        (0x0D, 0xC2EC, '640a', '64%02x' % m2),                 # second dim step
        (0x0D, 0xC324, '6405', '64%02x' % m1),                 # first dim step
        (0x0D, 0xC313, '7b9a7a997999783e', '7b007a007900783f'),  # SDR second step x0.3 -> x0.5
        # SDR first step x0.5 -> x0.7 (share the HDR constant)
        (0x0D, 0xC338, '500712c11c7433800790d12712c11fe4', '500512c11c800690d12712c11f743300'),
        # floor: never dim below min(user brightness, floor)
        (0x0D, 0xC3DE, '122a04', '02fedb'),
        (0x0D, 0xFEDB, 'ff' * 35,
            'c007' '12facb' 'd007' '90d127' '5003' '90d13b' 'e0' 'b4%02x00' '4002' '74%02x'
            'cf' 'c3' '9f' '4002' '2f' 'ff' '7e00' '022a04' % (floor, floor)),
    ],
    'sleepapcs': [
        # event 6 "no signal -> sleep". Same steps as stock, written shorter to make room for a jump to bank 13.
        (0x12, 0x9148, '7002800a' '7f01' '122e6c' '400302934f' '122b0c' '7f0302934c',
                       '6007'     '7f01' '122e6c' '50e4'       '122b0c' '9098b0020cd9' '00000000'),
        (0x13, 0x98B0, 'ff' * 43,
            '90d12d' 'e0' '30e013'          # APCS not due -> sleep
            '120e86' 'bf020d'               # power state is not "on" -> sleep
            '1298d5'                        # run the stock power-button APCS (12:92C6), which ends by requesting "off"
            '7f88' '7e13' '12292c'          # that cut the panel's supply: wait 5 s, in case a signal turns it on again at once
            '122b0c'                        # close the APCS message
            '7f03' '122932' 'e490d35ef0' '22'   # request "sleep" instead, clear the event (as stock 12:934C)
            '9092c6020cc6'),                # call into bank 12
    ],
    'hdr_brightness_restore': [
        # end of "apply HDR picture settings" (13:8190). The SDR version (13:782B) sets the brightness, this one does not.
        (0x13, 0x81FF, '028de1', '029890'),
        (0x13, 0x9890, 'ff' * 19,
            '128de1'                        # the stock tail call
            '12297a' '500a'                 # main picture not HDR -> leave the brightness alone
            '90d13b' 'e0' 'ff' '7e00' '022a04' '22'),
    ],
    'dimming_restore': [
        # the picture moved after 5 minutes or more: stock jumps over "set the user's brightness" if a menu page or message is
        # on screen (D35C:D35D not 0), but still restarts the timer, so nothing ends the dimming later. Never jump.
        (0x0D, 0xC3B0, '701d', '0000'),
    ]}

def apply(img, groups, minutes=(10, 20, 30), floor=30, log=None):
    img = bytearray(img)
    for g in groups:
        for bank, addr, old, new in patches(minutes, floor)[g]:
            old, new = H(old), H(new); o = bank * 65536 + addr
            assert len(old) == len(new), (g, hex(addr), len(old), len(new))
            assert addr + len(new) - 1 <= LAST, (g, hex(addr))
            assert img[o:o+len(old)] == old, '%s: unexpected bytes at %02X:%04X: %s' % (g, bank, addr, img[o:o+len(old)].hex())
            img[o:o+len(new)] = new
            if log: log('%-22s %02X:%04X (file 0x%06X)  %s -> %s' % (g, bank, addr, o, old.hex(), new.hex()))
    return bytes(img)

if __name__ == '__main__':
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument('input'); p.add_argument('output')
    p.add_argument('--only', default='ddcci_brightness,prompt,asc,sleepapcs,hdr_brightness_restore,dimming_restore', help='default: all')
    p.add_argument('--asc-minutes', default='10,20,30'); p.add_argument('--asc-floor', type=int, default=30)
    a = p.parse_args()
    d = open(a.input, 'rb').read()
    if hashlib.sha256(d).hexdigest() != SHA: p.error('input is not the known F08 image')
    mins = tuple(int(x) for x in a.asc_minutes.split(','))
    # elapsed time is computed modulo 60, and undimming only happens after >= 5 minutes
    if len(mins) != 3 or not 5 <= mins[0] < mins[1] < mins[2] <= 55: p.error('need 5 <= m1 < m2 < m3 <= 55')
    if not 1 <= a.asc_floor <= 100: p.error('floor must be 1..100')
    r = apply(d, a.only.split(','), mins, a.asc_floor, print)
    open(a.output, 'xb').write(r)
    print('sha256', hashlib.sha256(r).hexdigest())
