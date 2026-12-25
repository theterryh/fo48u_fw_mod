"""Differential test: python tools/test_patches.py F08.bin  (stock vs patched, in the emulator)"""
import sys,os,random
sys.path.insert(0,os.path.dirname(os.path.abspath(__file__)))
from emu51 import Emu
from patch_f08 import apply
stock=open(sys.argv[1],'rb').read(); FL=30
new=apply(stock,['ddcci_brightness','prompt','asc'],floor=FL)
def mk(img,hdr,sdrv,hdrv):
    e=Emu(img);e.x[0xD127]=sdrv;e.x[0xD13B]=hdrv;e.bl=[];e.ev=[];e.calls=[]
    def isHDR(e):   # adversarial: trash everything a C51 callee may trash
        for r in range(8):e.sr(r,random.randrange(256))
        e.A=random.randrange(256);e.DP=random.randrange(65536);e.C=hdr
    e.hooks[(0x0D,0xFACB)]=isHDR
    e.hooks[(2,0xFEB4)]=lambda e:e.bl.append(e.r(6)<<8|e.r(7))
    e.hooks[(0x0B,0xFEEB)]=lambda e:e.ev.append(e.r(5))
    return e
def dset(img,hdr,s,h,v):
    e=mk(img,hdr,s,h);e.x[0xCFDA]=3;e.x[0xCFDB]=0x10;e.x[0xCFDC]=0;e.x[0xCFDD]=v
    e.hooks[(0x12,0xDBE9)]=lambda e:setattr(e,'C',1)
    e.call(0x12,0x7BEF);return e.x[0xD127],e.x[0xD13B],e.bl,e.ev
def dget(img,hdr,s,h):
    e=mk(img,hdr,s,h);e.x[0xCFDB]=0x10
    e.hooks[(4,0xF4E6)]=lambda e:None
    got=[]
    def rep(e):got.append([e.r(k) for k in(7,4,5,2,3)])
    e.hooks[(0x0A,0xFE6A)]=rep
    for a in((0x0A,0xFEF7),(0x0A,0xFD8F),(0x0A,0xFE45)):e.hooks[a]=lambda e:None
    e.call(0x12,0x8566);return got
for v in range(256):
    c=v if v<=100 else 75
    assert dset(stock,0,40,90,v)[:3]==(c,90,[c]); assert dset(stock,1,40,90,v)[:3]==(c,90,[c])   # the bug
    assert dset(new,0,40,90,v)==dset(stock,0,40,90,v)
    r=dset(new,1,40,90,v);assert r[:3]==(40,c,[c]) and r[3]==[0x16],r
print('SET 10h ok (stock HDR write lands in the SDR cell; patched one in the HDR cell)')
for s,h in((40,90),(0,100),(100,0)):
    assert dget(stock,0,s,h)==dget(stock,1,s,h)==dget(new,0,s,h)==[[0,0,100,0,s]],dget(stock,0,s,h)
    assert dget(new,1,s,h)==[[0,0,100,0,h]]
print('GET 10h ok')
def restore(img,hdr):
    e=mk(img,hdr,40,90);e.x[0xCFDB]=5
    e.hooks[(0x12,0xDBE9)]=lambda e:setattr(e,'C',1);e.hooks[(0x12,0xF437)]=lambda e:None
    e.call(0x12,0x7BEF);return e.x[0xD127],e.x[0xD13B],e.bl
for h in(0,1):assert restore(stock,h)==restore(new,h)==(75,90,[75])
print('restore-brightness command unchanged')
# OSD-open reinit (0D:EC36) after a DDC write in HDR
for img,name in((stock,'stock'),(new,'patched')):
    e=mk(img,1,40,100);e.x[0xCFDB]=0x10;e.x[0xCFDD]=20;e.hooks[(0x12,0xDBE9)]=lambda e:setattr(e,'C',1)
    e.call(0x12,0x7BEF);e.call(0x0D,0xEC36);print('  %s: DDC=20 in HDR, then open OSD -> backlight'%name,e.bl)
    assert e.bl==([20,100] if img is stock else [20,20])
def prompt(img,hours,last,busy=0):
    e=mk(img,0,0,0);e.x.update({0xD12E:last>>8,0xD12F:last&255,0xD13D:hours>>8,0xD13E:hours&255});sh=[]
    e.hooks[(3,0xFE8B)]=lambda e:setattr(e,'C',busy);e.hooks[(0x12,0xC08A)]=lambda e:sh.append(e.r(7))
    e.call(0x13,0x64A9);return sh==[0x22]
for _ in range(3000):
    l=random.choice([random.randrange(65536),random.randrange(300)]);hr=min(65535,max(0,l+random.randrange(-80,80)))
    assert prompt(stock,hr,l)==((hr-l)&65535>=36); assert prompt(new,hr,l)==(hr-l>=36); assert not prompt(new,hr,l,1)
print('prompt ok; stock shows it when last>hours: ',prompt(stock,10,12),' patched:',prompt(new,10,12))
def asc(img,hdr,b,el,base=0):
    e=mk(img,hdr,b if not hdr else 77,b if hdr else 77);scr=[]
    e.x.update({0xD13F:(base+el)%60,0xD384:base,0xD382:0x12,0xD383:0x34})
    def pic(e):e.sr(6,0x12);e.sr(7,0x34)          # picture unchanged
    e.hooks[(4,0xF96B)]=pic
    e.hooks[(0x13,0x8906)]=lambda e:scr.append(1);e.hooks[(4,0xFDA3)]=lambda e:None;e.hooks[(4,0xFE5F)]=lambda e:None
    e.call(0x0D,0xC236);return ('saver' if scr else e.bl[-1] if e.bl else None),e
import math
mx=0
for base in(0,37,59):
  for hdr in(0,1):
    for b in range(101):
      for el in range(56):
        o,_=asc(stock,hdr,b,el,base) if base==37 or el in(5,10,15) else (0,0)
        if _:
            m={5:.7 if hdr else .5,10:.5 if hdr else .3}.get(el)
            exp='saver' if el>=15 else None if m is None else m*b
            assert o==exp or (isinstance(exp,float) and abs(o-exp)<1.01),(hdr,b,el,o,exp)
        n,e=asc(new,hdr,b,el,base);mx=max(mx,e.maxsp-0x80)
        m={10:.7,20:.5}.get(el);exp='saver' if el>=30 else None if m is None else max(m*b,min(b,FL))
        assert n==exp or (isinstance(exp,float) and abs(n-exp)<1.01 and n>=min(b,FL)),(hdr,b,el,n,exp)
print('ASC ok; e.g. SDR brightness 100/50/25:')
for b in(100,50,25):print('   ',b,'stock',{t:asc(stock,0,b,t)[0] for t in(5,10,15)},'patched',{t:asc(new,0,b,t)[0] for t in(5,10,15,20,30)})
print('ALL PASSED')
