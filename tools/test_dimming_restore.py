"""Test the dimming_restore patch in the emulator: python tools/test_dimming_restore.py F08.bin

The fault: a still picture has been dimmed, a message is on screen (D35C:D35D not 0), and the picture starts to move. Stock
restarts the still-picture timer without restoring the brightness, so the panel stays dimmed until the menu opens.
The dimming check, the code that draws and closes the messages and the HDR test all run for real; functions in other banks
are recorded and skipped."""
import sys,os,random
from concurrent.futures import ProcessPoolExecutor
sys.path.insert(0,os.path.dirname(os.path.abspath(__file__)))
from emu51 import Emu
from patch_f08 import apply,patches
stock=open(sys.argv[1],'rb').read()
ALL=list(patches((10,20,30),30));OLD=[g for g in ALL if g!='dimming_restore']
only=apply(stock,['dimming_restore']);before=apply(stock,OLD);every=apply(stock,ALL)
assert [i for i in range(len(stock)) if stock[i]!=only[i]]==[0x0DC3B0,0x0DC3B1] and stock[0x0DC3B0:0x0DC3B2]==b'\x70\x1d'
TRAMP={0x0B70+b*0x13:b for b in range(0x14)}
REAL={(0x0D,0xE152),(0x0D,0xFACB),(2,0xFDAA),(4,0xF5FD),(4,0xDD2C)}   # reached through a bank switch, and really run
LEVEL,PICTURE=(2,0xFEB4),(4,0xF96B)
class Mon:
    def __init__(s,img,hdr,sdr=50,hdrb=100,seed=0):
        s.img,s.rnd,s.level,s.log,s.sp,s.pic,s.minute=img,random.Random(seed),hdrb if hdr else sdr,[],0,0x1234,0
        s.x={0xD127:sdr,0xD13B:hdrb,0xD7ED:1 if hdr else 0,0xD7EF:2 if hdr else 0,0xD7F0:2 if hdr else 0,0xD8FE:0,0xD382:0x12,0xD383:0x34}
        def far(e):                                   # at a bank-switch routine, target in DPTR
            t=(TRAMP[e.pc],e.DP)
            if t in REAL:return 'go'
            if t==LEVEL:s.level=e.r(6)<<8|e.r(7);s.log.append(('level',s.level))
            else:s.log.append('%02X:%04X'%t)
            for r in range(8):e.sr(r,s.rnd.randrange(256))
            e.A=s.rnd.randrange(256);e.DP=s.rnd.randrange(65536);e.C=0
            if t==PICTURE:e.sr(6,s.pic>>8);e.sr(7,s.pic&255)
            else:e.sr(7,0)
        s.hooks={(b,t):far for b in range(0x14) for t in TRAMP}
    page=property(lambda s:s.x.get(0xD35C,0)<<8|s.x.get(0xD35D,0))
    def call(s,bank,addr,r7=0):
        e=Emu(s.img);e.x=s.x;e.hooks=s.hooks;e.sr(7,r7);s.log=[]
        e.call(bank,addr);s.sp=max(s.sp,e.maxsp)
    def check(s):s.call(0x0D,0xC236)                  # the firmware does this on every main-loop pass
    def still(s,minutes):
        for _ in range(minutes):s.minute+=1;s.x[0xD13F]=s.minute%60;s.check();s.check()
    def moves(s,n=1):
        for _ in range(n):s.pic=s.pic*5+77&0xFFFF;s.check()
    def menu(s):s.call(0x0D,0xEC36)
    def message(s,kind):
        if kind=='36-hour message':s.call(0x12,0xC08A,0x22)
        elif kind=='power-off message':s.call(0x12,0xC976)
        elif kind=='signal banner':s.x[0xD180]=0;s.call(0x12,0xD967)
        assert s.page,kind
    def close(s,kind):s.call(*((0x13,0x64E8) if kind=='36-hour message' else (0x0D,0xE152)));assert s.page==0
MESSAGES={'36-hour message':0x21,'power-off message':0x19,'signal banner':0x20}
# 2. any state at all: the same memory, calls and levels as before, except one extra "set the user's brightness" in exactly that case
lasting=lambda m:{k:v for k,v in m.x.items() if 0xC800<=k<0xFFFF}      # all memory except the area shared by local variables, and the bank number
def compare(seed):
    rnd=random.Random(seed);a,b=((stock,only),(before,every))[seed%2];extra=0;helpers=set()
    for t in range(3000):
        hdr=rnd.randrange(2);u,h=rnd.randrange(101),rnd.randrange(101);A,B=(Mon(i,hdr,u,h,seed=t) for i in(a,b))
        el=rnd.randrange(60);base=rnd.randrange(60);same=rnd.randrange(3)==0;page=rnd.choice((0,rnd.randrange(256),rnd.choice((0x19,0x20,0x21,0x22,0x23))))
        for m in(A,B):
            m.x.update({0xD384:base,0xD13F:(base+el)%60,0xD35C:0,0xD35D:page,0xD36D:t*37&255})
            m.pic=0x1234 if same else 0x4321;m.level=None;m.check()
        want=not same and el>=5 and page not in(0,0x23);extra+=want       # 23h, the screensaver, is closed first: stock is right there
        assert lasting(A)==lasting(B),(t,page,el)
        if want:
            k=len(A.log);assert B.log[:k]==A.log and A.level is None and B.log[-1]==('level',h if hdr else u),(A.log,B.log)
            helpers|=set(B.log[k:-1])                     # what the firmware's "is this HDR?" test looks up
        else:assert A.log==B.log and A.x==B.x and A.level==B.level
    assert A.sp<=0x80+40 and B.sp<=0x80+40 and helpers<={'04:FE6D','08:FE7F'},helpers
    return 3000,extra
if __name__=='__main__':
    # 1. what the user sees: still picture, dimmed, message, picture moves, message closes, picture keeps moving
    for name,img,steps in(('stock',stock,(5,10)),('dimming_restore only',only,(5,10)),('all other patches',before,(10,20)),('all patches',every,(10,20))):
        fixed=img in(only,every);res={}
        for hdr in(1,0):
            full=100 if hdr else 50
            for step in steps:
                for kind in MESSAGES:
                    m=Mon(img,hdr);m.menu();m.moves(3);assert m.level==full and m.page==0
                    m.still(step);dim=m.level;assert dim<full
                    m.message(kind);assert m.page==MESSAGES[kind],(kind,hex(m.page));assert m.level==dim
                    m.check();m.check();assert m.level==dim          # still picture with the message up: nothing happens yet
                    m.moves();assert m.level==(full if fixed else dim)
                    m.close(kind);m.moves(20);assert m.level==(full if fixed else dim),(name,kind,m.level)
                    res['HDR' if hdr else 'SDR',step]=(full,dim,m.level)
                    m.menu();assert m.level==full                    # opening the menu restores it on every image
                    m.moves();m.still(step);assert m.level==dim      # and dimming still works afterwards
                    m.moves();assert m.level==full                   # without a message it always ended correctly
        print('%-22s'%name,', '.join('%s after %d min: %d -> %d -> %d%s'%(*k,*v,' STUCK' if v[2]<v[0] else '') for k,v in res.items()))
    with ProcessPoolExecutor(4) as pool:n,extra=map(sum,zip(*pool.map(compare,range(8))))
    print(n,'random states: identical apart from the',extra,'where a moving picture had a page or message on screen')
    # 3. the check cannot run inside APCS or AOCS, which must not be sent a brightness: it has one caller, the top of the main loop
    def refs(op,addr):
        p=bytes((op,addr>>8,addr&255));r=[];i=stock.find(p)
        while i>=0:r.append('%02X:%04X'%(i>>16,i&65535));i=stock.find(p,i+1)
        return r
    assert refs(0x12,0x0FB8)==['00:F7A5'] and refs(2,0x0FB8)==[]           # main loop -> 08:E23E, for windows with an active picture
    assert refs(0x12,0x0E56)==['08:FEDE'] and refs(2,0x0E56)==[] and refs(2,0x2980)==['0E:FED1'] and refs(0x12,0x2980)==[]
    assert every[0xF7A5:0xF7A8]==stock[0xF7A5:0xF7A8] and all(bytes((op,0x0F,0xB8)) not in every.replace(bytes((0x12,0x0F,0xB8)),b'',1) for op in(2,0x12))
    print('the dimming check has a single caller, the main loop')
    A,B=Mon(before,1),Mon(every,1)
    for m in(A,B):m.menu();m.moves();m.still(20);m.message('36-hour message');m.moves()
    print('deepest stack: before',A.sp-0x80,'patched',B.sp-0x80);print('ALL PASSED')
