"""Test the hdr_brightness_restore patch in the emulator: python tools/test_hdr_brightness_restore.py F08.bin"""
import sys,os,random
sys.path.insert(0,os.path.dirname(os.path.abspath(__file__)))
from emu51 import Emu
from patch_f08 import apply
stock=open(sys.argv[1],'rb').read()
only=apply(stock,['hdr_brightness_restore']);every=apply(stock,['ddcci_brightness','prompt','asc','sleepapcs','hdr_brightness_restore'])
# signal kinds as (type, transfer function) in D7ED / D7EF; the firmware works out the picture mode in D7F3 from these
SDR={'none':(0,0),'info says SDR':(1,0)}
KINDS={'HDR10':(1,2),'type 2':(2,2),'HLG':(3,3),'type 3 PQ':(3,2),'type 4':(4,2)}
class Mon:                       # keeps the monitor's memory between events, and the level last sent to the panel
    def __init__(s,img,sdr=50,hdr=100,main=0,seed=1):
        s.img,s.seed,s.rnd,s.level,s.log,s.sp=img,seed,random.Random(),None,[],0
        s.x={0xD127:sdr,0xD13B:hdr,0xD146:main,0xD8FE:1}
    def run(s,bank,addr,r7=0):
        e=Emu(s.img);e.x=s.x;e.sr(7,r7);log=[]
        s.n=getattr(s,'n',0)+1;s.rnd.seed(s.seed*1000+s.n)      # same junk values for stock and patched
        def trash(e):
            for r in range(8):e.sr(r,s.rnd.randrange(256))
            e.A=s.rnd.randrange(256);e.DP=s.rnd.randrange(65536);e.C=s.rnd.randrange(2)
        def stub(n):
            def f(e):log.append(n);trash(e)
            return f
        # picture processing and panel messages: recorded, not executed
        for a in((4,0xD6D8),(2,0xFDD4),(4,0xADF5),(4,0xE0B8),(4,0xC9EA),(4,0xF225),(4,0xE949),(4,0xE9A1),(4,0xC7C2),(2,0xFE27),
                 (0x13,0x8DE1),(0x13,0x9203),(0x13,0x903A),(0x13,0x9033),(0x13,0x9049),(0x13,0x902C),(0x13,0x9044),(0x12,0xE013),
                 (2,0xF276),(0x12,0xF28D),(4,0xFDA3),(4,0xFE5F),(0x0D,0xE152)):e.hooks[a]=stub('%02X:%04X'%a)
        e.hooks[(4,0xFE7F)]=lambda e:e.sr(7,2)
        for a in((4,0x9D83),(4,0xBFDA)):e.hooks[a]=lambda e:e.sr(7,0)   # no metadata change
        e.hooks[(0x0F,0xF626)]=lambda e:e.sr(7,0)
        e.hooks[(2,0xFDAA)]=lambda e:e.sr(7,s.x[0xD146])
        e.hooks[(4,0xF29D)]=lambda e:e.sr(7,0)               # picture preset that allows HDR
        def bl(e):s.level=e.r(6)<<8|e.r(7);log.append(('brightness',s.level));trash(e)
        e.hooks[(2,0xFEB4)]=bl
        e.call(bank,addr);s.sp=max(s.sp,e.maxsp);s.log=log
    def mode(s,k,inp=0):         # the signal changes: run the firmware's periodic HDR check, which reacts to it
        t,f={**SDR,**KINDS}[k];s.x[0xD7ED+inp]=t;s.x[0xD7EF+2*inp]=f;s.run(4,0xE4A6,inp)
    def menu(s):s.x[0xD35C]=1;s.run(0x0D,0xEC36)
first='HDR10'
# the bug: HDR -> SDR -> HDR
for k in KINDS:
    out=[]
    for img in(stock,only,every):
        a=Mon(img);a.mode(k);assert a.x[0xD7F3] in(1,2,3,4),a.x[0xD7F3];a.menu();assert a.level==100
        a.mode('none');assert a.x[0xD7F3]==0 and a.level==50
        a.mode(k);out.append(a.level);a.menu();assert a.level==100
    print('%-10s HDR, SDR, HDR again -> panel level: stock %d, patched %d'%(k,out[0],out[1]))
    assert out==[50,100,100]
for s_ in range(0,101,20):
    for h in range(101):
        for img in(only,every):
            a=Mon(img,s_,h);a.mode(first);a.mode('none');assert a.level==s_;a.mode(first);assert a.level==h
rnd=random.Random(5);wrong=n=0;every_kind=list(SDR)+list(KINDS)
for t in range(300):
    A,P=Mon(stock,30,80,seed=t),Mon(every,30,80,seed=t)
    for a in(A,P):a.mode(first);a.menu()
    for k in[rnd.choice(every_kind) for _ in range(12)]:
        old=A.x[0xD7F3];A.mode(k);P.mode(k);want=80 if k in KINDS else 30;n+=1
        assert P.level==want,(k,P.level);wrong+=A.level!=want
        assert P.x[0xD127]==30 and P.x[0xD13B]==80 and P.x[0xD7F3]==A.x[0xD7F3]     # settings and mode as stock
        same=[q for q in P.log if q!=('brightness',80)]
        if A.x[0xD7F3]==old:assert P.log==A.log==[]                                 # nothing changed: nothing sent
        elif k in KINDS:assert same==A.log and P.log[-1]==('brightness',80)         # stock steps, plus the brightness
        else:assert P.log==A.log
print('random sequences: patched always right; stock wrong after',wrong,'of',n,'changes')
# two pictures side by side: a second input going HDR must not change an SDR main picture
for main in(0,1):
    A,P=Mon(stock,main=main),Mon(every,main=main)
    for a in(A,P):a.mode(first,main);a.mode('none',main);a.mode(first,1-main)
    assert A.level==P.level==50 and A.x[0xD7F3+1-main]==1
A,P=Mon(stock),Mon(every);[(a.mode(first),a.mode('none'),a.mode(first)) for a in(A,P)];print('deepest stack: stock',A.sp-0x80,'patched',P.sp-0x80)
print('ALL PASSED')
