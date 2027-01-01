"""Feed the utility's real packets to the stock F08 handlers in the emulator. usage: test_utility.py F08.bin fo48uctl.exe"""
import sys,os,subprocess
sys.path.insert(0,os.path.dirname(os.path.abspath(__file__)))
from emu51 import Emu
img=open(sys.argv[1],'rb').read()
def pkt(*a): return bytes.fromhex(subprocess.check_output([os.path.abspath(sys.argv[2]),'packet',*a],text=True).strip().replace('-',''))
def run(p,x):
    e=Emu(img);e.x.update(x);e.saved=0;e.reply=None
    assert p[0]==0x6E
    ck=0
    for b in p:ck^=b
    assert ck==0
    for i,b in enumerate(p[1:]):e.x[0xCFD8+i]=b      # monitor receives everything after its own address
    def rep(e):e.reply=bytes(e.x.get(0xCF81+i,0) for i in range(11))
    e.hooks[(0x0A,0xFEF7)]=rep
    def save(e):e.saved+=1
    e.hooks[(0x12,0xFC60)]=save
    e.call(0x0C,0x539D);return e
x={0xD13D:0x12,0xD13E:0x34,0xD12D:0,0xD130:1,0xD131:0xDA,0xD132:0,0xD133:6}
for sub,want in(('7F',0x1234),('80',0),('81',474),('82',0),('83',6)):
    r=run(pkt('vget',sub),x).reply;ck=0x50
    for b in r[:10]:ck^=b
    print(sub,r.hex('-'));assert r[:4]==b'\x6e\x88\x02\x00' and r[4]==0xE0 and r[5]==int(sub,16) and r[8]<<8|r[9]==want and ck==r[10]
for fl,s80,s82 in((1,1,0),(2,0,1),(3,1,1)):
    y=dict(x);y[0xD12D]=fl
    assert run(pkt('vget','80'),y).reply[9]==s80 and run(pkt('vget','82'),y).reply[9]==s82
e=run(pkt('apcs'),x);assert (e.x[0xD12D],e.x[0xD35E],e.saved)==(1,0x1E,1)
e=run(pkt('aocs'),x);assert (e.x[0xD12D],e.x[0xD35E],e.saved)==(2,0x1F,1)
assert pkt('set','10','50').hex()=='6e5184031000329a'
# reading the HDR state and the brightness: E0 53 must agree with the firmware's own HDR test (0D:FACB), 10h must be the SDR value even in HDR, and neither may change a setting
g53,g10=pkt('vget','53'),pkt('get','10')
def reads(p,x,at):
    e=Emu(img);e.x.update(x);e.reply=None;e.saved=0;e.bl=0
    for i,b in enumerate(p[1:]):e.x[0xCFD8+i]=b
    before={k:v for k,v in e.x.items() if 0xD100<=k<0xF000}
    e.hooks[(0x0A,0xFEF7)]=lambda e:setattr(e,'reply',bytes(e.x.get(0xCF81+i,0) for i in range(11)))
    e.hooks[(0x12,0xFC60)]=lambda e:setattr(e,'saved',e.saved+1)
    e.hooks[(2,0xFEB4)]=lambda e:setattr(e,'bl',e.bl+1)
    e.call(*at)
    assert not e.saved and not e.bl and {k:v for k,v in e.x.items() if 0xD100<=k<0xF000 and v!=before.get(k,0)}=={},'a read changed something'
    r=e.reply;ck=0x50
    for b in r[:10]:ck^=b
    assert r[:4]==b'\x6e\x88\x02\x00' and ck==r[10];return r[8]<<8|r[9]
for name,t,c in(('SDR',0,0),('SDR with metadata',1,0),('HDR10',1,2),('HDR10, other type',2,2)):
    y={0xD7ED:t,0xD7EF:c};e=Emu(img);e.x.update(y);e.call(0x0D,0xFACB);h=reads(g53,y,(0x0C,0x539D))
    assert h==e.C==(1 if 'HDR' in name else 0),name
    for sdr in(0,40,100):assert reads(g10,y|{0xD127:sdr,0xD13B:90},(0x12,0x8566))==sdr
print('HDR state and brightness reads ok')
print('ALL PASSED')
