"""Recursive banked disassembly -> listing files + xref database. usage: analyze.py fw.bin outdir"""
import sys,os,pickle
from collections import defaultdict
sys.path.insert(0,os.path.dirname(os.path.abspath(__file__)))
from dis51 import one
d=open(sys.argv[1],'rb').read();out=sys.argv[2]
COMMON=0x536c
stubs={}
for i in range(0xd00,0x4000):
    if d[i]==0x90 and d[i+3]==2:
        t=d[i+4]<<8|d[i+5]
        if 0xB70<=t<=0xDC0 and (t-0xB70)%0x13==0: stubs[i]=((t-0xB70)//0x13,d[i+1]<<8|d[i+2])
ccase=set()
for i in range(0x3000,0x5000):  # ?C?CCASE: POP DPH POP DPL ...
    if d[i:i+4]==bytes.fromhex('d083d082'): ccase.add(i)
def run():
    code={};calls=defaultdict(set);funcs=set();jt={}
    work=[(b,a) for s,(b,a) in stubs.items()]+[(0,0),(0,3),(0,0xb),(0,0x13),(0,0x1b),(0,0x2b),(0,0x43),(0,0x5b),(0,6)]
    funcs|=set(work)
    while work:
        b,a=work.pop()
        while True:
            if a<COMMON:b=0
            if (b,a) in code or b>19:break
            m=d[b*65536:b*65536+65536]
            n,s,t=one(m,a);code[(b,a)]=(n,s)
            op=m[a]
            if t is not None:
                tb=0 if t<COMMON else b
                if t in stubs and tb==0:
                    tb,tt=stubs[t];calls[(tb,tt)].add((b,a));code[(b,a)]=(n,s+'   ; -> %02X:%04X'%(tb,tt))
                    if op!=0x12 and (op&0x1f)!=0x11 and op!=2: pass
                else:
                    calls[(tb,t)].add((b,a))
                    if op==0x12 or op&0x1f==0x11: funcs.add((tb,t))
                    if not(op==0x12 and t in ccase): work.append((tb,t))
                    if op==0x12 and t in ccase:
                        p=a+n;tab=[]
                        while p<65530 and len(tab)<300:
                            h=m[p]<<8|m[p+1]
                            if h==0:
                                df=m[p+2]<<8|m[p+3];tab.append(('def',df));p+=4;break
                            tab.append((m[p+2],h));p+=3
                        jt[(b,a)]=tab
                        for v,h in tab:work.append((b,h));calls[(b,h)].add((b,a))
                        break
            if op==0x73:  # JMP @A+DPTR: table of LJMP (3 byte) or AJMP (2 byte) entries
                w=m[max(a-24,0):a];i=w.rfind(b'\x90')
                while i>=0:
                    tb_=w[i+1]<<8|w[i+2] if i+2<len(w) else 0
                    if tb_ and tb_>a-600 and tb_<a+64 and m[tb_]==2:
                        p=tb_;tab=[]
                        while m[p]==2 and len(tab)<256:
                            h=m[p+1]<<8|m[p+2];tab.append((len(tab),h));p+=3
                        jt[(b,a)]=tab
                        for v,h in tab:
                            hb,ht=stubs[h] if h in stubs else ((0 if h<COMMON else b),h)
                            work.append((hb,ht));calls[(hb,ht)].add((b,a))
                        break
                    i=w.rfind(b'\x90',0,i)
            if op in(0x22,0x32,0x73,2,0x80) or op&0x1f==1:break
            a+=n
            if a>65535:break
    return code,calls,funcs,jt
if __name__=='__main__':
    code,calls,funcs,jt=run()
    os.makedirs(out,exist_ok=True)
    print('stubs',len(stubs),'ccase',[hex(x) for x in ccase],'insns',len(code),'funcs',len(funcs),'jt',len(jt))
    for b in range(20):
        with open(out+'/b%02X.lst'%b,'w') as f:
            pe=None
            for a in sorted(x for bb,x in code if bb==b):
                n,s=code[(b,a)]
                if (b,a) in funcs or (b,a) in calls:
                    x=sorted(calls.get((b,a),()));isf=(b,a) in funcs
                    f.write('%s%02X:%04X  xrefs: %s\n'%('\nFUNC ' if isf else ' L ',b,a,' '.join('%02X:%04X'%y for y in x[:12])+(' +%d'%(len(x)-12) if len(x)>12 else '')))
                f.write('%02X:%04X  %-7s %s\n'%(b,a,d[b*65536+a:b*65536+a+n].hex(),s))
                if (b,a) in jt:f.write('     SWITCH '+' '.join('%s:%04X'%(v if v=='def' else '%02X'%v,h) for v,h in jt[(b,a)])+'\n')
    pickle.dump((code,dict(calls),funcs,jt,stubs),open(out+'/db.pkl','wb'))
