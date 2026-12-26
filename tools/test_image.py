"""Static checks of a patched image: python tools/test_image.py F08.bin PATCHED.bin"""
import sys,os
sys.path.insert(0,os.path.dirname(os.path.abspath(__file__)))
from dis51 import LEN
from patch_f08 import patches,apply,LAST,H
old=open(sys.argv[1],'rb').read();new=open(sys.argv[2],'rb').read()
P=[(g,b,a,H(o),H(n)) for g,l in patches((10,20,30),30).items() for b,a,o,n in l]
assert len(old)==len(new)==31*65536 and new==apply(old,list(patches((10,20,30),30)))
diff=[i for i in range(len(old)) if old[i]!=new[i]]
inside=lambda i:any(b*65536+a<=i<b*65536+a+len(n) for _,b,a,_,n in P)
assert all(map(inside,diff));print(len(diff),'bytes differ, all inside the listed patches')
# the area shared by all code banks, the start-up code and the mark checked by the boot firmware are untouched
assert all(old[b*65536:b*65536+0x536C]==new[b*65536:b*65536+0x536C]==new[:0x536C] for b in range(0x14)) and old[:0x10000]==new[:0x10000] and new[0xF8FE:0xF900]==b'\xaa\x55'
print('bank 00, the shared area and the start mark are unchanged')
# no stock code bank uses FF00-FFFF, so neither may the patches
top=max(a&0xFFFF for a in range(0x14*65536) if old[a]!=0xFF);assert top==LAST and max(i&0xFFFF for i in diff)<=LAST and all(set(new[b*65536+0xFF00:b*65536+0x10000])=={0xFF} for b in range(0x14))
print('highest address used in any code bank: stock %04X, patched %04X'%(top,max(a&0xFFFF for a in range(0x14*65536) if new[a]!=0xFF)))
# whole instructions, and every absolute call or jump goes to a patch or to an address stock code in that bank also calls or jumps to
new_code={(b,a) for _,b,a,_,n in P for a in range(a,a+len(n))};n_calls=0
for g,b,a,o,n in P:
    if len(n)<3 or g=='asc' and a in(0xC313,):continue      # single operands and parameter bytes
    i=0
    while i<len(n):
        op=n[i];assert op!=0xA5
        if op in(2,0x12):
            t=n[i+1]<<8|n[i+2];pat=bytes(n[i+1:i+3]);n_calls+=1
            bank=old[b*65536:b*65536+0x10000]
            # stock reaches functions with a direct call, or from another bank through a stub 90 hi lo 02 <switch to bank b>
            stub=b'\x90'+pat+bytes((2,))+(0x0B70+b*0x13).to_bytes(2,'big')
            known=(b,t) in new_code or t==0x8666 or any(bytes((c,))+pat in bank for c in(2,0x12)) or stub in old[:0x536C]      # 8666: rejoins stock code
            if t<0x536C:            # a stub in the shared area works from every bank: it must start here and be used by stock
                known=old[t]==0x90 and old[t+3]==2 and any(b'\x12'+pat in old[k*65536:k*65536+0x10000] for k in range(0x14))
            if op==2 and t in(0x0B70+0x12*0x13,0x0B70+0x13*0x13):known=n[i-3]==0x90      # the bank switch itself, target in DPTR, checked below
            assert known,(g,hex(a+i),hex(t))
        i+=LEN[op]
    assert i==len(n),('ends inside an instruction',g,hex(a))
# the bank switches in the patches go to code that starts there
assert bytes.fromhex('9098b0020cd9')==new[0x129154:0x12915A] and new[0x1398B0]==0x90 and bytes.fromhex('9092c6020cc6')==new[0x1398D5:0x1398DB] and new[0x1292C6:0x1292CB]==bytes.fromhex('7f1e12936b')
print(n_calls,'calls and jumps in the patches go to known targets');print('ALL PASSED')
