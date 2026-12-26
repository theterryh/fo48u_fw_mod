"""Small banked 8051 emulator (no peripherals/interrupts) used to test the F08 patches."""
from dis51 import LEN
class Emu:
    def __init__(s, img): s.f=img; s.x={}; s.i=[0]*256; s.s=[0]*128; s.hooks={}; s.n=0
    # register helpers
    A=property(lambda s:s.s[0x60],lambda s,v:s.s.__setitem__(0x60,v&255))
    C=property(lambda s:s.s[0x50]>>7,lambda s,v:s.s.__setitem__(0x50,s.s[0x50]&127|(bool(v)<<7)))
    DP=property(lambda s:s.s[3]<<8|s.s[2],lambda s,v:(s.s.__setitem__(3,v>>8&255),s.s.__setitem__(2,v&255)))
    def rb(s): return s.s[0x50]&0x18
    def r(s,n): return s.i[s.rb()+n]
    def sr(s,n,v): s.i[s.rb()+n]=v&255
    def d(s,a): return s.i[a] if a<128 else s.s[a-128]
    def sd(s,a,v):
        if a<128:s.i[a]=v&255
        else:s.s[a-128]=v&255
    def bit(s,b): a=0x20+b//8 if b<128 else b&0xF8; return s.d(a)>>(b&7)&1
    def sbit(s,b,v): a=0x20+b//8 if b<128 else b&0xF8; s.sd(a,s.d(a)&~(1<<(b&7))|(bool(v)<<(b&7)))
    def push(s,v): s.s[1]=s.s[1]+1&255; s.i[s.s[1]]=v&255
    def pop(s): v=s.i[s.s[1]]; s.s[1]=s.s[1]-1&255; return v
    bank=property(lambda s:s.x.get(0xFFFF,0))
    def code(s,a): return s.f[(s.bank<<16)+(a&0xffff)]
    def ret(s): h=s.pop(); s.pc=h<<8|s.pop()
    def call(s,bank,addr,limit=200000):
        s.x[0xFFFF]=bank; s.i[0x52]=bank; s.s[1]=0x80; s.push(0xEE);s.push(0xEE); s.pc=addr; n=0; s.maxsp=0
        while s.pc!=0xEEEE:
            h=s.hooks.get((s.bank,s.pc))
            if h and h(s)!='go': s.ret(); continue
            s.step(); n+=1; s.maxsp=max(s.maxsp,s.s[1])
            assert n<limit,'runaway at %02X:%04X'%(s.bank,s.pc)
        assert s.s[1]==0x80,'stack imbalance'
        s.n=n
    def add(s,v,c):
        a=s.A;t=a+v+c;s.C=t>255;s.s[0x50]=s.s[0x50]&~4|(4 if (~(a^v)&(a^t)&128) else 0);s.A=t
    def sub(s,v):
        a=s.A;t=a-v-s.C;s.C=t<0;s.s[0x50]=s.s[0x50]&~4|(4 if ((a^v)&(a^t)&128) else 0);s.A=t
    def step(s):
        pc=s.pc;o=s.code(pc);n=LEN[o]
        assert pc+n<=0xFF00,'code above FEFF at %02X:%04X (stock firmware never has any there)'%(s.bank,pc)
        b=[s.code(pc+k) for k in range(n)];s.pc=pc+n&0xffff
        h,l=o>>4,o&15
        def J(v): s.pc=s.pc+(v^128)-128&0xffff
        if l==1:
            t=(s.pc&0xF800)|((o&0xE0)<<3)|b[1]
            if h&1:s.push(s.pc&255);s.push(s.pc>>8)
            s.pc=t;return
        if l>=6 or l==5 or l==4:   # operand-column instructions
            def g():
                return s.r(l-8) if l>=8 else s.i[s.r(l-6)] if l>=6 else s.d(b[1]) if l==5 else b[1]
            def p(v):
                if l>=8:s.sr(l-8,v)
                elif l>=6:s.i[s.r(l-6)]=v&255
                elif l==5:s.sd(b[1],v)
                else:s.A=v
            if h in(0,1): k=1 if h==0 else -1; (p((g() if l!=4 else s.A)+k));return
            if h==2:return s.add(g(),0)
            if h==3:return s.add(g(),s.C)
            if h==4:s.A|=g();return
            if h==5:s.A&=g();return
            if h==6:s.A^=g();return
            if h==7:p(b[-1]);return
            if h==8:
                if l==4:
                    B=s.d(0xF0);a=s.A;s.C=0
                    if B:s.A=a//B;s.sd(0xF0,a%B)
                    return
                if l==5:s.sd(b[2],s.d(b[1]));return
                s.sd(b[1],g());return
            if h==9:return s.sub(g())
            if h==10:
                if l==4:t=s.A*s.d(0xF0);s.A=t;s.sd(0xF0,t>>8);s.C=0;return
                if l==5:raise Exception('A5 at %02X:%04X'%(s.bank,pc))
                p(s.d(b[1]));return
            if h==11:
                x,y=(s.A,b[1]) if l==4 else (s.A,s.d(b[1])) if l==5 else (g(),b[1])
                s.C=x<y
                if x!=y:J(b[2])
                return
            if h==12:
                if l==4:s.A=(s.A<<4|s.A>>4);return
                t=g();a=s.A;p(a);s.A=t;return
            if h==13:
                if l>=8:t=g()-1&255;p(t);(t and J(b[1]));return
                if l==5:t=s.d(b[1])-1&255;s.sd(b[1],t);(t and J(b[2]));return
                raise Exception('unsup %02x'%o)
            if h==14:
                s.A=0 if l==4 else g();return
            if h==15:
                if l==4:s.A=s.A^255
                else:p(s.A)
                return
        if o==0:return
        if o==2:s.pc=b[1]<<8|b[2];return
        if o==0x12:s.push(s.pc&255);s.push(s.pc>>8);s.pc=b[1]<<8|b[2];return
        if o in(0x22,0x32):s.ret();return
        if o==0x03:s.A=s.A>>1|(s.A&1)<<7;return
        if o==0x13:a=s.A;c=s.C;s.C=a&1;s.A=a>>1|c<<7;return
        if o==0x23:s.A=s.A<<1|s.A>>7;return
        if o==0x33:a=s.A;c=s.C;s.C=a>>7;s.A=a<<1|c;return
        if o in(0x10,0x20,0x30):
            v=s.bit(b[1])
            if o==0x10 and v:s.sbit(b[1],0)
            if v==(o!=0x30):J(b[2])
            return
        if o in(0x40,0x50):(s.C==(o==0x40)) and J(b[1]);return
        if o in(0x60,0x70):((s.A==0)==(o==0x60)) and J(b[1]);return
        if o==0x80:J(b[1]);return
        if o in(0x42,0x43,0x52,0x53,0x62,0x63):
            v=s.A if l==2 else b[2];q=s.d(b[1]);s.sd(b[1],q|v if h==4 else q&v if h==5 else q^v);return
        if o==0x72:s.C|=s.bit(b[1]);return
        if o==0xA0:s.C|=1-s.bit(b[1]);return
        if o==0x82:s.C&=s.bit(b[1]);return
        if o==0xB0:s.C&=1-s.bit(b[1]);return
        if o==0x73:s.pc=s.A+s.DP&0xffff;return
        if o==0x83:s.A=s.code(s.A+s.pc);return
        if o==0x93:s.A=s.code(s.A+s.DP);return
        if o==0x90:s.DP=b[1]<<8|b[2];return
        if o==0xA3:s.DP=s.DP+1&0xffff;return
        if o==0x92:s.sbit(b[1],s.C);return
        if o==0xA2:s.C=s.bit(b[1]);return
        if o==0xB2:s.sbit(b[1],1-s.bit(b[1]));return
        if o==0xB3:s.C=1-s.C;return
        if o==0xC0:s.push(s.d(b[1]));return
        if o==0xD0:s.sd(b[1],s.pop());return
        if o==0xC2:s.sbit(b[1],0);return
        if o==0xD2:s.sbit(b[1],1);return
        if o==0xC3:s.C=0;return
        if o==0xD3:s.C=1;return
        if o==0xE0:s.A=s.x.get(s.DP,0);return
        if o==0xF0:s.x[s.DP]=s.A;return
        raise Exception('unsup %02x at %02X:%04X'%(o,s.bank,pc))
