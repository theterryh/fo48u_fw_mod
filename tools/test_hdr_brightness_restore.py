"""Test the hdr_brightness_restore patch in the emulator: python tools/test_hdr_brightness_restore.py F08.bin"""
import sys,os,random
sys.path.insert(0,os.path.dirname(os.path.abspath(__file__)))
from emu51 import Emu
from patch_f08 import apply
stock=open(sys.argv[1],'rb').read()
only=apply(stock,['hdr_brightness_restore']);every=apply(stock,['ddcci_brightness','prompt','asc','sleepapcs','hdr_brightness_restore','dimming_restore'])
# signal kinds as (type, transfer function) in D7ED / D7EF; the firmware works out the picture mode in D7F3 from these
SDR={'none':(0,0),'info says SDR':(1,0)}
KINDS={'HDR10':(1,2),'type 2':(2,2),'HLG':(3,3),'type 3 PQ':(3,2),'type 4':(4,2)}
class Mon:                       # keeps the monitor's memory between events, and the level last sent to the panel
    def __init__(s,img,sdr=50,hdr=100,seed=1,layout=0):       # layout (D8FE): 0 = one picture, 10/20/30/90h = two
        s.img,s.seed,s.rnd,s.level,s.log,s.sp=img,seed,random.Random(),None,[],0
        s.x={0xD127:sdr,0xD13B:hdr,0xD8FE:layout}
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
        e.hooks[(4,0xF29D)]=lambda e:e.sr(7,0)               # picture preset that allows HDR
        def bl(e):s.level=e.r(6)<<8|e.r(7);log.append(('brightness',s.level));trash(e)
        e.hooks[(2,0xFEB4)]=bl
        e.call(bank,addr);s.sp=max(s.sp,e.maxsp);s.log=log
    def mode(s,k,inp=0):         # the signal changes: run the firmware's periodic HDR check, which reacts to it
        t,f={**SDR,**KINDS}[k];s.x[0xD7ED+inp]=t;s.x[0xD7EF+2*inp]=f;s.run(4,0xE4A6,s.x[0xD8FE]+inp)
    def menu(s):s.x[0xD35C]=1;s.run(0x0D,0xEC36)
state=lambda m:{k:v for k,v in m.x.items() if k>=0xC800}      # all memory except the area shared by local variables
first='HDR10';LAYOUTS=(0,0x10,0x20,0x30,0x90)
# the bug: HDR -> SDR -> HDR, with one picture and with two
for k,two in[(k,t) for t in LAYOUTS for k in KINDS]:
    out=[]
    for img in(stock,only,every):
        a=Mon(img,layout=two);a.mode(k);assert a.x[0xD7F3] in(1,2,3,4),a.x[0xD7F3];a.menu();assert a.level==100
        a.mode('none');assert a.x[0xD7F3]==0 and a.level==50
        a.mode(k);out.append(a.level);a.menu();assert a.level==100
    print('%-10s layout %02X: HDR, SDR, HDR again -> panel level: stock %d, patched %d'%(k,two,out[0],out[1]))
    assert out==[50,100,100]
for s_ in range(0,101,20):
    for h in range(101):
        for img in(only,every):
            a=Mon(img,s_,h);a.mode(first);a.mode('none');assert a.level==s_;a.mode(first);assert a.level==h
rnd=random.Random(5);wrong=n=0;every_kind=list(SDR)+list(KINDS)
for t in range(300):
    A,P=(Mon(i,30,80,seed=t,layout=LAYOUTS[t%5]) for i in(stock,every))
    for a in(A,P):a.mode(first);a.menu()
    for k in[rnd.choice(every_kind) for _ in range(12)]:
        old=A.x[0xD7F3];A.mode(k);P.mode(k);want=80 if k in KINDS else 30;n+=1
        assert P.level==want,(k,P.level);wrong+=A.level!=want
        assert P.x[0xD127]==30 and P.x[0xD13B]==80 and state(P)==state(A)            # settings, mode and everything else as stock
        same=[q for q in P.log if q!=('brightness',80)]
        if A.x[0xD7F3]==old:assert P.log==A.log==[]                                 # nothing changed: nothing sent
        elif k in KINDS:assert same==A.log and P.log[-1]==('brightness',80)         # stock steps, plus the brightness
        else:assert P.log==A.log
print('random sequences: patched always right; stock wrong after',wrong,'of',n,'changes')
# two pictures side by side: a second input going HDR must not change an SDR main picture
for l in LAYOUTS[1:]:           # the firmware takes window 0 as the main one
    A,P=Mon(stock,layout=l),Mon(every,layout=l)
    for a in(A,P):a.mode(first,0);a.mode('none',0);a.mode(first,1)
    assert A.level==P.level==50 and P.x[0xD7F4]==1 and state(A)==state(P)
# the firmware's "apply HDR picture settings" run while the main picture is SDR: same calls as stock, brightness left alone
for l in LAYOUTS:
    for kind in list(SDR)+list(KINDS):
        A,P=Mon(stock,30,80,layout=l),Mon(every,30,80,layout=l)
        for a in(A,P):a.mode(kind);a.level=None;a.run(0x13,0x8190,l)
        if kind in SDR:assert P.log==A.log and P.level is None,(l,kind,P.log,A.log)
        else:assert [q for q in P.log if q!=('brightness',80)]==A.log and P.level==80 and A.level is None,(l,kind,P.log)
        assert '13:8DE1' in P.log and state(A)==state(P),(l,kind)
A,P=Mon(stock),Mon(every);[(a.mode(first),a.mode('none'),a.mode(first)) for a in(A,P)];print('deepest stack: stock',A.sp-0x80,'patched',P.sp-0x80)
print('ALL PASSED')
