"""End-to-end power test of the sleepapcs patch in the emulator: python tools/test_sleep_wake.py F08.bin

Runs the firmware's own event handler, power state machine and panel power sequence:
no signal -> (APCS) -> sleep -> signal returns -> on. The result is compared with what stock firmware does for a plain sleep
and for its own APCS at power-off. Functions outside the power code are recorded and skipped."""
import sys,os,random
sys.path.insert(0,os.path.dirname(os.path.abspath(__file__)))
from emu51 import Emu
from patch_f08 import apply
ALL=['ddcci_brightness','prompt','asc','sleepapcs','hdr_brightness_restore','dimming_restore']
stock=open(sys.argv[1],'rb').read();only=apply(stock,['sleepapcs']);every=apply(stock,ALL)
TRAMP={0x0B70+b*0x13:b for b in range(0x14)}
# functions in other banks that really run; everything else reached through a bank switch is recorded and skipped
REAL={(3,0xF344),(3,0xEAD5),(3,0xFEFC),(0x10,0xB9E7),(0x10,0xC40F),(0x10,0xFE29),(0x10,0xFEB2),(0x12,0x92C6),(0x13,0x98B0),(0x13,0x75FC),
      (0x13,0x9859),(4,0xF987),(4,0xFA5D)}
OFF,ON,SLEEP=1,2,3
class Mon:
    def __init__(s,img,due,finish=900,seed=0):
        s.img,s.finish,s.rnd,s.timers,s.now,s.log,s.sp,s.cut,s.offtime=img,finish,random.Random(seed),{},0,[],0,None,1e9
        s.x={0xD8F9:0x2F,0xD8FA:0,0xD904:3,0xD911:0x13,0xFE0B:0,0xFE1B:1,0xFE1C:1,0xD12D:due,0xD131:136,0xD13E:200,0xD127:50,0xD13B:100,0xFF09:255,0xFF0A:255}   # no key pressed
    state=property(lambda s:s.x[0xD8F9]>>4)
    panel=property(lambda s:s.x[0xD911]&7)
    power=property(lambda s:(s.x[0xFE1B],s.x[0xFE1C]))
    def call(s,bank,addr,r7=0):
        e=Emu(s.img);e.x=s.x;e.sr(7,r7);e.sd(0xB0,0xFF);s.apcs=0
        def far(e):                                   # at a bank-switch routine, target in DPTR
            t=(TRAMP[e.pc],e.DP)
            if t in REAL:return 'go'
            ms=e.r(6)<<8|e.r(7)
            if t==(0x0B,0xFEF1):s.wait(e,ms)
            elif t in((0x0B,0xFEE8),(0x0B,0xFEEB),(7,0xC9CF)):s.timers[t[0],e.r(5)]=s.now+ms
            elif t in((0x0B,0xFEEE),(7,0xF1F2)):s.timers.pop((t[0],e.r(7)),None)
            else:s.log.append('%02X:%04X(%02X)'%(*t,e.r(7)) if t in((9,0xF809),(9,0xFABF),(9,0xFAEB),(9,0xFE09),(9,0xFEB0)) else '%02X:%04X'%t)
            for r in range(8):e.sr(r,s.rnd.randrange(256))
            e.A=s.rnd.randrange(256);e.DP=s.rnd.randrange(65536);e.C=0;e.sr(7,0)
        for b in range(0x14):
            for t in TRAMP:e.hooks[b,t]=far
        class X(dict):                                # notes how long the panel's supply (FE1B) stays off
            def __setitem__(x,k,v):
                if k==0xFE1B and v!=x.get(k):
                    if v==0:s.cut=s.now
                    elif s.cut is not None:s.offtime=min(s.offtime,s.now-s.cut)
                dict.__setitem__(x,k,v)
        s.x=e.x=X(s.x)
        e.call(bank,addr,limit=3000000);s.sp=max(s.sp,e.maxsp)
    def wait(s,e,ms):
        s.now+=ms;s.apcs+=1
        if s.x[0xFE1B]==1 and s.finish and s.apcs==s.finish:s.x[0xFE29]=1         # the panel reports that APCS is complete
    def loop(s):                                      # one pass of the main loop: power, then events
        s.call(3,0xC098);s.call(0x12,0x9091)
    def later(s,ms):                                  # time passes; the panel-off timer (07:A907) fires when due
        s.now+=ms
        if s.timers.get((7,0x36),1e9)<=s.now:del s.timers[7,0x36];s.call(7,0xA907)
    def sleep(s):s.x[0xD35E]=6;s.loop();s.loop()
    def poweroff(s):s.x[0xD35E]=0x1E;s.loop();s.loop()
    def signal(s):                                    # 04:CB2A: every main loop pass asks for "on" while an input has a signal
        if s.state!=ON:s.x[0xD8F9]=s.x[0xD8F9]&0xF0|ON
        s.loop()
    def panel_on(s):s.call(3,0xFEFC,2)                # what the display code requests once the picture is stable
KEYS=(0xD8F9,0xD8FA,0xD911,0xFE1B,0xFE1C,0xFE04,0xFE07,0xFE0B,0xD35E)
pick=lambda m:{hex(k):m.x.get(k) for k in KEYS}
for img in(only,every):
    for gap in(0,1000,60000):                         # signal returns at once, during the panel's 3.5 s off delay, or much later
        for finish in(900,None):                      # APCS completes, or never reports completion
            m,plain,off=Mon(img,1,finish),Mon(stock,0),Mon(stock,1,finish)
            m.sleep();plain.sleep();off.poweroff()
            assert m.apcs is not None and (m.state,plain.state,off.state)==(SLEEP,SLEEP,OFF),(m.state,plain.state,off.state)
            assert m.x[0xD12D]==(0 if finish else 1) and m.x[0xD131]==(137 if finish else 136)
            assert off.x[0xD12D]==m.x[0xD12D] and off.x[0xD131]==m.x[0xD131]
            assert m.panel==plain.panel==off.panel==0 and m.power==off.power and m.x[0xFE1C]==0 and plain.x[0xFE1C]==0
            for a in(m,plain,off):
                a.later(gap);a.signal();a.signal();assert a.state==ON
                a.panel_on();a.later(4000)
                if a.panel==0:a.panel_on()
                assert a.panel==3 and a.power==(1,1),(gap,a.panel,a.power)
            assert m.offtime>=5000,m.offtime          # the supply is never switched straight back on
            assert pick(m)==pick(plain)==pick(off),(pick(m),pick(plain),pick(off))
    # nothing due: exactly what stock does
    a,b=Mon(stock,0),Mon(img,0);a.sleep();b.sleep();assert a.log==b.log and a.x==b.x and a.timers==b.timers
    # after waking, a second signal loss just sleeps
    m=Mon(img,1);m.sleep();m.later(60000);m.signal();m.panel_on();t=m.now;m.sleep();assert m.state==SLEEP and m.now-t<1000
m,o=Mon(only,1),Mon(stock,1);m.sleep();o.poweroff();assert m.sp<=o.sp+16
print('APCS at sleep vs at power-off:',m.now//1000,'s vs',o.now//1000,'s; stack depth',m.sp-0x80,'vs',o.sp-0x80)
print('ALL PASSED')
