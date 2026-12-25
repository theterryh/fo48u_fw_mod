"""Minimal banked 8051 disassembler for the FO48U image. Bank n = file offset n*0x10000."""
import sys
F=['NOP','AJMP a','LJMP L','RR A','INC A','INC d','INC @R0','INC @R1']+['INC R%d'%i for i in range(8)]
T={}
def row(h,first,alu=None):pass
def R(base,fmt):
    for i in range(8):T[base+8+i]=fmt.replace('Rn','R%d'%i)
    for i in range(2):T[base+6+i]=fmt.replace('Rn','@R%d'%i)
for h in range(16):
    T[h*16+1]='AJMP a' if h%2==0 else 'ACALL a'
R(0x00,'INC Rn');R(0x10,'DEC Rn')
for b,n in((0x20,'ADD'),(0x30,'ADDC'),(0x40,'ORL'),(0x50,'ANL'),(0x60,'XRL'),(0x90,'SUBB')):
    R(b,n+' A,Rn');T[b+4]=n+' A,#i';T[b+5]=n+' A,d'
R(0x70,'MOV Rn,#i');R(0x80,'MOV d,Rn');R(0xA0,'MOV Rn,d');R(0xB0,'CJNE Rn,#i,r')
R(0xC0,'XCH A,Rn');R(0xD0,'DJNZ Rn,r');R(0xE0,'MOV A,Rn');R(0xF0,'MOV Rn,A')
T.update({0:'NOP',2:'LJMP L',3:'RR A',4:'INC A',5:'INC d',0x10:'JBC b,r',0x12:'LCALL L',0x13:'RRC A',0x14:'DEC A',0x15:'DEC d',
0x20:'JB b,r',0x22:'RET',0x23:'RL A',0x30:'JNB b,r',0x32:'RETI',0x33:'RLC A',0x40:'JC r',0x42:'ORL d,A',0x43:'ORL d,#i',
0x50:'JNC r',0x52:'ANL d,A',0x53:'ANL d,#i',0x60:'JZ r',0x62:'XRL d,A',0x63:'XRL d,#i',0x70:'JNZ r',0x72:'ORL C,b',0x73:'JMP @A+DPTR',
0x74:'MOV A,#i',0x75:'MOV d,#i',0x80:'SJMP r',0x82:'ANL C,b',0x83:'MOVC A,@A+PC',0x84:'DIV AB',0x85:'MOV d2,d1',
0x90:'MOV DPTR,#L',0x92:'MOV b,C',0x93:'MOVC A,@A+DPTR',0xA0:'ORL C,/b',0xA2:'MOV C,b',0xA3:'INC DPTR',0xA4:'MUL AB',0xA5:'DB 0A5h',
0xB0:'ANL C,/b',0xB2:'CPL b',0xB3:'CPL C',0xB4:'CJNE A,#i,r',0xB5:'CJNE A,d,r',0xC0:'PUSH d',0xC2:'CLR b',0xC3:'CLR C',0xC4:'SWAP A',0xC5:'XCH A,d',
0xD0:'POP d',0xD2:'SETB b',0xD3:'SETB C',0xD4:'DA A',0xD5:'DJNZ d,r',0xD6:'XCHD A,@R0',0xD7:'XCHD A,@R1',
0xE0:'MOVX A,@DPTR',0xE2:'MOVX A,@R0',0xE3:'MOVX A,@R1',0xE4:'CLR A',0xE5:'MOV A,d',0xF0:'MOVX @DPTR,A',0xF2:'MOVX @R0,A',0xF3:'MOVX @R1,A',0xF4:'CPL A',0xF5:'MOV d,A'})
import re
TOK={k:re.findall(r'(?<![A-Za-z0-9@])(?:d2|d1|[dbriaL])(?![A-Za-z0-9])|#i|#L',v) for k,v in T.items()}
SFR={0x81:'SP',0x82:'DPL',0x83:'DPH',0xD0:'PSW',0xE0:'ACC',0xF0:'B',0xA8:'IE',0xB8:'IP',0x88:'TCON',0x89:'TMOD',0x90:'P1',0x80:'P0',0xA0:'P2',0xB0:'P3'}
def ln(o):
    n=1
    for t in TOK[o]:n+=2 if t in('L','#L') else 1
    return n
LEN=[ln(o) for o in range(256)]
def dn(x):return SFR.get(x,'%02Xh'%x)
def one(m,pc):
    """m: 64K bank bytes. returns (len,text,target or None)"""
    o=m[pc];n=LEN[o];b=m[pc:pc+n]
    if len(b)<n:return 1,'DB',None
    s=T[o];p=1;tg=None
    if TOK[o]==['d2','d1'] :return 3,'MOV %s,%s'%(dn(b[2]),dn(b[1])),None
    for t in TOK[o]:
        if t in('L','#L'):
            v=b[p]<<8|b[p+1];p+=2
            if t=='L':tg=v
            r='%04X'%v if t=='L' else '#%04X'%v
        else:
            v=b[p];p+=1
            if t=='r':v=(pc+n+(v^128)-128)&0xffff;tg=v;r='%04X'%v
            elif t=='a':v=((pc+n)&0xF800)|((o&0xE0)<<3)|v;tg=v;r='%04X'%v
            elif t=='#i':r='#%02X'%v
            elif t=='d':r=dn(v)
            elif t=='b':r=('%02Xh.%d'%(0x20+v//8,v%8)) if v<128 else '%s.%d'%(dn(v&0xF8),v&7)
        s=re.sub(r'(?<![A-Za-z0-9@])'+re.escape(t)+r'(?![A-Za-z0-9])',lambda _:r,s,count=1)
    return n,s,tg
def dis(d,bk,a,e):
    m=d[bk*65536:bk*65536+65536]
    while a<e:
        n,s,t=one(m,a);print('%02X:%04X  %-9s %s'%(bk,a,m[a:a+n].hex(),s));a+=n
if __name__=='__main__':
    d=open(sys.argv[1],'rb').read();dis(d,int(sys.argv[2],16),int(sys.argv[3],16),int(sys.argv[4],16))
