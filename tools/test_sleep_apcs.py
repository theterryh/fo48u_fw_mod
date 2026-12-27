"""Test the sleepapcs patch in the emulator: python tools/test_sleep_apcs.py F08.bin"""
import sys,os,random
sys.path.insert(0,os.path.dirname(os.path.abspath(__file__)))
from emu51 import Emu
from patch_f08 import apply
stock=open(sys.argv[1],'rb').read()
only=apply(stock,['sleepapcs']); every=apply(stock,['ddcci_brightness','prompt','asc','sleepapcs','hdr_brightness_restore','dimming_restore'])
assert only[0x1292C6:0x129388]==every[0x1292C6:0x129388]==stock[0x1292C6:0x129388]      # the APCS run itself is untouched
# D8F9: high nibble = current state (0/1 off, 2 on, 3 sleep), low nibble = requested state
def run(img,ev,due,cur=2,outcome='done',count=136,hours=5598,nv=0,pending=0,d180=0,nosig=1):
    e=Emu(img);log=e.log=[];rnd=random.Random(1)
    e.x.update({0xD35E:ev,0xD12D:due,0xD8F9:cur<<4|15,0xD8FA:pending,0xD130:count>>8,0xD131:count&255,
        0xD12E:0,0xD12F:7,0xD13D:hours>>8,0xD13E:hours&255,0xD644:nv,0xD180:d180,0xFE29:0,0xFE1B:1,0xFE1C:1})
    e.ticks=0
    def trash(e):
        for r in range(8):e.sr(r,rnd.randrange(256))
        e.A=rnd.randrange(256);e.DP=rnd.randrange(65536);e.C=rnd.randrange(2)
        e.x[0xD35E]=rnd.randrange(1,40)                     # adversarial: event byte overwritten during the run
    def h(name,arg=False):
        def fn(e):log.append((name,e.r(7)) if arg else name);trash(e)
        return fn
    H=e.hooks
    H[(0x12,0xC08A)]=h('message',1);H[(3,0xFEFC)]=h('panel',1);H[(0x0D,0xF553)]=h('mute');H[(0x12,0xFB46)]=h('start')
    H[(0x12,0xFC60)]=h('save');H[(0x0D,0xE152)]=h('osdclose');H[(5,0xFE63)]=h('nvcount');H[(0x13,0x9859)]=lambda e:None
    H[(0,0x8851)]=h('menu');H[(0x0B,0xFEEE)]=lambda e:log.append(('cancel',e.r(7)));H[(0x0B,0xFEEB)]=H[(0x0B,0xFEEE)]
    H[(4,0xFA90)]=lambda e:setattr(e,'C',nosig)
    H[(0x0B,0xFEE8)]=lambda e:log.append(('timer',e.r(5)))
    def delay(e):
        e.ticks+=1
        if outcome=='done' and e.ticks==900:e.x[0xFE29]=1   # panel reports completion
        for r in range(8):e.sr(r,rnd.randrange(256))
    H[(0x0B,0xFEF1)]=delay
    H[(0x13,0x7EB9)]=lambda e:e.sr(7,2 if outcome=='button' and e.ticks>=300 else 0)
    e.call(0x12,0x9091,limit=3000000)
    x=e.x;return dict(req=x[0xD8F9]&15,cur=x[0xD8F9]>>4,due=x[0xD12D],count=x[0xD130]<<8|x[0xD131],last=x[0xD12E]<<8|x[0xD12F],
        ev=x[0xD35E],power=(x[0xFE1B],x[0xFE1C]),log=log,ticks=e.ticks,sp=e.maxsp)
ran=lambda r:'start' in r['log']
for img in(only,every):
    # not due (incl. only AOCS due): identical to stock, no APCS
    for due in(0,2):
        for cur in(1,2,3):
            for d180 in(0,1):
                for ns in(0,1):
                    a,b=(run(i,6,due,cur,d180=d180,nosig=ns) for i in(stock,img))
                    a.pop('sp');b.pop('sp');assert a==b and not ran(b)
    # stock ignores a due APCS at sleep; patched runs it, then sleeps
    s=run(stock,6,1);assert not ran(s) and s['req']==3 and s['due']==1
    for due in(1,3):
        for count in(136,255):
            for nv in(0,0x5A):
                r=run(img,6,due,count=count,nv=nv);p=run(stock,0x1E,due,count=count,nv=nv)
                assert ran(r) and r['req']==3 and r['due']==due&2 and r['count']==count+1 and r['last']==5598 and r['ev']==0 and r['power']==(0,0),r
                assert ('nvcount' in r['log'])==(nv==0x5A) and r['log'][-1]=='osdclose'
                # same steps, and bookkeeping, as the stock power-button run, which ends in "off"
                assert r['log'][1:-1]==p['log'] and p['req']==1 and all(r[k]==p[k] for k in('due','count','last','power')) and r['ticks']==p['ticks']+1    # + the 5 s pause
    # interrupted or timed out: still due, not counted, sleeps (no loop)
    for o in('button','timeout'):
        r=run(img,6,1,outcome=o);assert ran(r) and r['req']==3 and r['due']==1 and r['count']==136 and r['last']==7
        assert (('timer',0x2C) in r['log'])==(o=='button')
        print(o,'after',r['ticks'],'waits')
    # already sleeping/off, or a real signal is present: never starts
    for cur in(1,3):assert not ran(run(img,6,1,cur))
    assert not ran(run(img,6,1,pending=0x20)) and not ran(run(img,6,1,d180=1,nosig=0))
    # every other event is unchanged
    for ev in(5,7,0x1E,0x1F,0x30):
        for due in(0,1,2,3):
            a,b=(run(i,ev,due) for i in(stock,img));assert a==b,ev
print('steps:',run(only,6,1)['log'],'\nextra stack:',run(only,6,1)['sp']-run(stock,0x1E,1)['sp'])
print('ALL PASSED')
