"""Which firmware does an FO48U start? Runs the boot firmware's own decision code from a full 4 MB backup.
python tools/test_fallback.py original_fw/my_backup.bin"""
import sys
from emu51 import Emu
d=bytearray(open(sys.argv[1],'rb').read()); assert len(d)==0x400000
MARK=0x20F8FE
class Jump(Exception): pass
class E(Emu):
    """Adds the flash read port (bank FF78, address FF79/FF7A, data FF7B) the check uses."""
    def __init__(s,f):
        super().__init__(f); e=s; s.reads=[]
        class X(dict):
            def get(x,k,v=0):
                if k==0xFF7B:
                    a=dict.get(x,0xFF78,0)<<16|dict.get(x,0xFF79,0)<<8|dict.get(x,0xFF7A,0); a+=x.n; x.n+=1; e.reads.append(a); return f[a]
                return dict.get(x,k,v)
            def __getitem__(x,k): return x.get(k,0)
            def __setitem__(x,k,v):
                if k==0xFF7A: x.n=0
                dict.__setitem__(x,k,v)
        s.x=X()
def start(f):
    e=E(f)
    def go(m): raise Jump(m.r(7))
    e.hooks[(0,0x6000)]=go             # switches the flash bank and jumps to its address 0
    # start-up does: if the current bank is 0, call 00:FE34
    assert f[0xF251:0xF25A]==bytes.fromhex('90ffffe0700312fe34'),'not the expected boot firmware'
    try: e.call(0,0xFE34); return None,e.reads
    except Jump as j: return j.args[0],e.reads
ok=True
def check(n,c):
    global ok; ok&=c; print('ok  ' if c else 'FAIL',n)
to,r=start(d); check('mark present: jumps to bank %s (main firmware)'%(to is not None and '%02X'%to),to==0x20); check('reads exactly the mark at 20F8FE',r==[MARK,MARK+1])
b=bytearray(d); b[0x200000:0x210000]=b'\xff'*0x10000; to,r=start(b); check('first bank erased: stays in the boot firmware',to is None and r==[MARK,MARK+1])
b=bytearray(d); b[MARK]=0xAB; check('mark damaged: stays in the boot firmware',start(b)[0] is None)
b=bytearray(d); b[0x210000:0x3F0000]=b'\xff'*0x1E0000; check('LIMIT: mark present but the rest erased still jumps',start(b)[0]==0x20)
for p in sys.argv[2:]:
    f=open(p,'rb').read(); check('image has the mark: '+p.replace('\\','/').split('/')[-1],f[0xF8FE:0xF900]==b'\xaa\x55')
print('ALL PASSED' if ok else 'FAILED'); sys.exit(not ok)
