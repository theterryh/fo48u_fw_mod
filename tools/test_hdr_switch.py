"""Turn HDR off and on at many different timings in the emulator: python tools/test_hdr_switch.py F08.bin [trials]

Windows usually restarts the signal when HDR is switched, and the monitor learns "this is HDR" separately from the picture. This runs
the firmware's own main-loop steps in their real order (signal state machine, timers, set-up, HDR check, panel switch) with random gaps,
delays and repeated drop-outs. Measuring the signal and everything that touches hardware is replaced with stand-ins."""
import sys,os,random
from multiprocessing import Pool
sys.path.insert(0,os.path.dirname(os.path.abspath(__file__)))
from emu51 import Emu
from patch_f08 import apply
SDR,HDR=0,2                      # the transfer function in the packet that says what kind of picture this is
PACKET=0xD072                    # where the received one is kept; the firmware compares it with its own copy in D7EF at every check
WIN=0xD88D                       # picture window 0: +1 bit 0 signal present, +2 state (4 = picture active)
# firmware routines that run for real although they are reached through a bank stub; every other stub target does nothing
REAL={(7,0x8D45),(4,0xB522),(4,0xE4A6),(7,0xA835),(4,0xB11A),(4,0xD04C),(4,0xBB9B),(0x13,0x8D3D),(4,0x9BF7),(4,0xE6D4),(3,0xFEFC),(4,0xD176),(4,0xD5D2),
      (4,0xDE15),(4,0xF7A1),(4,0xFEF3),(4,0xFD61),(4,0xFD32),(4,0xFDDF),(4,0xFE7F),(4,0xFDD6),(4,0xFE6D),(8,0xFE7F),(0,0xFDDB),(0,0xFE18),
      (0xF,0xED5E),(0xD,0xFACB),(4,0xF5FD),(4,0xDD2C),(4,0xFDC3),(0x10,0xC40F),(0x10,0xFE29),(2,0xFDAA),(0x13,0x8190),(0x13,0x782B),
      (0x13,0x8951),(4,0xFAF2),(4,0xFE98)}
def stubs(d):                    # the shared area's "MOV DPTR,#address / LJMP bank switch" entries
    for i in range(0xD00,0x4000):
        t=(d[i+4]<<8|d[i+5])-0xB70
        if d[i]==0x90 and d[i+3]==2 and 0<=t<=0x250 and t%0x13==0:yield t//0x13,d[i+1]<<8|d[i+2]
class Mon:
    def __init__(s,img,was,step,sdr=50,hdr=100):
        s.img,s.step,s.t,s.log=img,step,0,[]
        s.timers=[None]*21;s.present=True;s.sdr_on=0;s.seen=was==HDR;s.level=hdr if was==HDR else sdr
        s.x={0xD127:sdr,0xD13B:hdr,0xD911:3|2<<3,0xD904:3,0xD8F9:0x22,WIN+1:1,WIN+2:4,0xD123:1,0xD7ED:1,PACKET:was,0xD7EF:was,0xD7F3:int(was==HDR)}
        s.hooks=s.stand_ins()
    def stand_ins(s):
        nop=lambda e:None;H={k:nop for k in stubs(s.img) if k not in REAL}
        def gives(r7=None,c=None):
            def f(e):
                if r7 is not None:e.sr(7,r7)
                if c is not None:e.C=c
            return f
        find=lambda ev:next((i for i,q in enumerate(s.timers) if q and q[0]==ev),None)
        def start(again):        # C9CF leaves a running timer alone, C7BC restarts it
            def f(e):
                i=find(e.r(5))
                if i is None:i=s.timers.index(None)
                elif not again:return
                s.timers[i]=(e.r(5),s.t+(e.r(6)<<8|e.r(7)))
            return f
        def cancel(e):
            i=find(e.r(7))
            if i is not None:s.timers[i]=None
        def remaining(e):
            i=find(e.r(7));r=0 if i is None else max(0,s.timers[i][1]-s.t);e.sr(6,r>>8);e.sr(7,r)
        def brightness(e):s.level=e.r(6)<<8|e.r(7);s.log.append((s.t,'brightness',s.level))
        def panel(e):s.log.append((s.t,'panel',e.r(7)));return 'go'
        def set_up(e):s.seen=s.x[0xD7F3]!=0;return 'go'      # was it known to be HDR when the picture was set up?
        def sdr_on(e):s.sdr_on+=1;return 'go'
        H.update({(7,0xC9CF):start(False),(7,0xC7BC):start(True),(7,0xF1F2):cancel,(7,0xFBB8):cancel,(7,0xCE4A):remaining,
            (7,0xF381):lambda e:setattr(e,'C',find(e.r(7)) is not None),
            (2,0xFEB4):brightness,(0x10,0xC40F):panel,(0xF,0xED5E):set_up,
            (0x10,0xC4F1):sdr_on,                                           # panel switched on from off: always sets the SDR brightness
            (7,0xA06A):lambda e:setattr(e,'C',s.present or not s.x[WIN+1]&1),  # "signal still there?"
            (3,0xEAD5):gives(2),                                            # power is on
            (4,0xE9F9):gives(c=1),(0xF,0xFAF7):gives(c=0),(0xF,0xFEB9):gives(c=0),(0,0xFABF):gives(0),  # timing measured, nothing pending
            (4,0x9D83):gives(0),(4,0xC87B):gives(0),(2,0xFE80):gives(0),(0xF,0xF626):gives(0),(4,0xF29D):gives(0),(0xF,0xDB41):gives(0),
            (4,0xFADA):gives(0),(7,0xEBD6):gives(0x20,1),(4,0xBAF1):lambda e:'go'})
        for a in((4,0xCA9A),(4,0xEAF8),(4,0xF824),(4,0xB21E),(4,0xFDCD),(4,0xD6D8),(0x13,0x903A),(0x13,0x9203),(0x13,0x902C),(0x13,0x8DE1),
                 (0x13,0x9033),(0x13,0x9049),(0x13,0x9044)):H[a]=nop        # picture processing and panel messages
        return H
    def run(s,bank,addr,r7=0):e=Emu(s.img);e.x,e.hooks=s.x,s.hooks;e.sr(7,r7);e.call(bank,addr)
    # what happens to the signal
    def info(s,k):s.x[PACKET]=k                                           # the "HDR" or "SDR" information arrives
    def lost(s,keep):
        s.present=False
        if not keep:s.x[PACKET]=SDR                                       # the old information may or may not survive the drop
    def back(s):s.present=True;s.x[WIN+1]|=1
    def loop(s):                 # one pass of the main loop at 00:F782
        s.x[0xD905]=s.x.get(0xD905,0)&~6                                 # the modules left out acknowledge the last state change
        s.run(7,0x8D45)
        for i,q in enumerate(s.timers):
            if q and q[1]<=s.t:s.timers[i]=None;s.run(7,0xA835,q[0])
        s.run(4,0xB522)
        if s.x[WIN+2]==4:s.run(4,0xE4A6)
    def go(s,events,end):
        events=sorted(events,key=lambda q:q[0]);same=0;old=None
        while s.t<end:
            while events and events[0][0]<=s.t:
                _,what,*a=events.pop(0);getattr(s,what)(*a)
            s.loop();s.t+=s.step;new=(s.memory(),list(s.timers));same=same+1 if new==old else 0;old=new
            if same>=3:          # nothing changes any more: skip whole passes, up to just before the next timer or event
                n=(min([q[1] for q in s.timers if q]+[q[0] for q in events[:1]]+[end])-s.t)//s.step-2;s.t+=max(n,0)*s.step;same=0
    def memory(s):return {k:v for k,v in s.x.items() if k>=0xC800}        # all but the area shared by local variables
def images():
    stock=open(sys.argv[1],'rb').read();fix='hdr_brightness_restore'
    return stock,apply(stock,[fix]),apply(stock,['ddcci_brightness','prompt','asc','sleepapcs',fix,'dimming_restore'])
def start(*imgs):global IMGS;IMGS=imgs
def trial(seed):
    r=random.Random(seed);kind,was=(HDR,SDR) if r.random()<.75 else (SDR,HDR);step=r.choice([3,7,15,30]);t=200;drops=[]
    aim=seed%2                   # every second trial drops the signal again just as the 3.5 s the panel stays off are over
    for i in range(max(2*aim,r.choice([0,1,1,1,2,3]))):
        gap=r.randrange(30,3300) if aim and i==0 else r.choice([r.randrange(30,600),r.randrange(600,3600),r.randrange(3300,3700),r.randrange(3600,5000)])
        drops.append((t,t+gap,t+gap+r.choice([-20,0,r.randrange(1,120),r.randrange(100,4500)])))
        t=t+3500+r.randrange(-40,90) if aim and i==0 else t+gap+r.choice([r.randrange(20,800),r.randrange(800,4200)])
    ev=[] if drops else [(t,'info',kind)]                                 # no drop: only the information changes
    for i,(lost,back,info) in enumerate(drops):
        ev+=[(lost,'lost',r.random()<.5),(back,'back')]
        if i+1==len(drops) or info<drops[i+1][0]:ev.append((info,'info',kind))
    out=[]
    for img in IMGS:m=Mon(img,was,step);m.go(ev,max(q[0] for q in ev)+7000);out.append(m)
    A,*P=out;want=100 if kind==HDR else 50;case=(seed,kind==HDR,step,ev)
    for m in out:
        assert (m.x[0xD911]&7,m.x[0xD904]&15,m.x[WIN+2])==(3,3,4),('the picture did not come back',case)
        assert m.sdr_on==0,('the panel was switched on with the SDR brightness',case)
    for m in P:
        assert m.level==want,('patched: wrong brightness',m.level,case)
        assert m.memory()==A.memory() and [q for q in m.log if q[1]=='panel']==[q for q in A.log if q[1]=='panel'],('more than the brightness differs',case)
    late=kind==HDR and not A.seen;assert A.level==(50 if late else want),('stock: not stuck exactly when the information is late',A.level,late,case)
    return kind==HDR,bool(drops),late
if __name__=='__main__':
    n=int(sys.argv[2]) if len(sys.argv)>2 else 300
    with Pool(min(8,os.cpu_count() or 1),start,images()) as p:res=p.map(trial,range(n),chunksize=5)
    for name,c in(('to HDR, information before the picture',(True,True,False)),('to HDR, information after the picture',(True,True,True)),
                  ('to HDR, signal never drops',(True,False,True)),('to SDR, signal drops',(False,True,False)),('to SDR, signal never drops',(False,False,False))):
        k=res.count(c);assert k or n<300,name
        print('%-40s %4d trials: stock stuck in %d, patched in 0'%(name,k,k if c[2] else 0))
    print('ALL PASSED')
