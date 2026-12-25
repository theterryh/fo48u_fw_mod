"""Run the flasher's model request through the real F06/F08 command handlers. usage: test_model.py F08.bin [F06.bin]"""
import sys,os,hashlib
sys.path.insert(0,os.path.dirname(os.path.abspath(__file__)))
from emu51 import Emu
HANDLER={'3dd2e95a':(0x0C,0x539D),'3ac6f4c0':(0x02,0xE386)}      # by start of SHA-256: F08, F06
for path in sys.argv[1:]:
    img=open(path,'rb').read();h=HANDLER[hashlib.sha256(img).hexdigest()[:8]]
    for ck in(0x6D,0x03):      # Gigabyte's checksum, standard checksum
        e=Emu(img)
        for i,b in enumerate(bytes((0x51,0x83,1,0xE0,0x5E,ck))):e.x[0xCFD8+i]=b
        e.call(*h);r=bytes(e.x.get(0xCF81+i,0) for i in range(13));x=0x50
        for b in r[:12]:x^=b
        print(os.path.basename(path),r.hex('-'));assert r[:12]==bytes.fromhex('6e8a0200e05eff')+b'FO48U' and x==r[12]
print('ALL PASSED')
