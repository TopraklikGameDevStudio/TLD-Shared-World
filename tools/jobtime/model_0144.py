# Model of the 0.14.4 WorkTime logic (base), on the harness of model.py, to show what 0.15 changed. Run: python3 model_0144.py
import model as sim
from model import *
JUMPWAIT=10.0; GIVEUP=8.0
class Old(Game):
    def __init__(s,*a):
        super().__init__(*a); s.allowSnap=False; s.waitForSync=False; s.asked=0
    def HoldsAhead(s,t):
        if s.allowSnap: s.allowSnap=False; return False
        if s.loading: return False
        if s.scale_fast: s.accel=True
        return s.accel or s.pending
    def ClockSetBySync(s):
        s.prevL=-1; s.waitForSync=False
        s.accel=False
    def world_update(s,t):
        if not s.host: return
        if s.sendNow or t>=s.nextTime:
            s.sendNow=False; s.nextTime=t+1.0
            h=s.L
            if s.accel and s.shared>=0:
                back=h-s.shared
                if 0<back<=GIVEUP: h=s.shared
            for c in s.ids:
                if c!=s.id: s.net.send(t,s.id,c,'WorldTime',h,'seq')
    def work_update(s,t):
        if s.loading: s.accel=False; s.prevL=-1; s.shared=-1; s.pending=False; return
        local=s.L
        if s.prevL<0:
            s.prevL=local; s.prevAt=t
            if s.shared<0 or s.host: s.shared=local
            return
        dt=t-s.prevAt
        fast=s.scale_fast
        was=s.accel
        if fast: s.accel=True; s.calmSince=-1
        elif s.accel:
            if s.calmSince<0: s.calmSince=t
            if t-s.calmSince>CALM: s.accel=False
        if s.host:
            if not was and not s.accel: s.shared=local
            else: s.shared+=dt*R0
        elif s.hostAt>0: s.shared=s.hostH+(t-s.hostAt)*R0
        ahead=local-s.shared
        if s.waitForSync and ahead<=TOL: s.waitForSync=False
        if s.pending:
            if ahead<=TOL: s.pending=False; s.log.append((round(t,2),'done'))
            elif t-s.asked>JUMPWAIT: s.pending=False; s.allowSnap=True; s.waitForSync=True; s.log.append((round(t,2),'refused'))
        elif not s.accel and not s.waitForSync and ahead>TOL:
            if ahead<GIVEUP:
                if s.host: s.shared=local; s.sendNow=True; s.log.append((round(t,2),'host jump',round(ahead*60,1)))
                else:
                    s.net.send(t,s.id,0,'Ask',(local,ahead*60,0),'rel'); s.pending=True; s.asked=t; s.log.append((round(t,2),'ask',round(ahead*60,1)))
            elif not s.host: s.allowSnap=True
            else: s.shared=local
        s.prevL=s.L; s.prevAt=t
    def on_ask(s,t,frm,data):
        h,mins,_=data
        if s.loading: s.log.append((round(t,2),'ask lost (loading)')); return
        gain=h-s.L
        if gain<=TOL: return
        if gain>GIVEUP: return
        s.L=h; s.prevL=-1
        if s.shared>=0: s.shared=max(s.shared,h)
        s.sendNow=True; s.log.append((round(t,2),'jumped for',frm,round(gain*60,1)))
    def on_answer(s,t,data): pass
sim.Game=Old
import importlib
cases=[("both read 1h at once",[(0,5,1.0,3),(1,5,1.0,3)],2,40,None,1.0-3*R0),
("host 1h + client 2h at once",[(0,5,1.0,3),(1,5,2.0,5)],2,40,None,2.0-5*R0),
("host 2h + client 1h at once",[(0,5,2.0,5),(1,5,1.0,3)],2,40,None,2.0-5*R0),
("client 3 breakdowns of 30 min, 1 s apart",[(1,5,0.5,2),(1,8.6,0.5,2),(1,12.2,0.5,2)],2,40,None,1.5-6*R0),
("client job while host loads",[(1,5,1.0,3)],2,50,(0,6,20),1.0-3*R0),
("two clients 1h at once (3 games)",[(1,5,1.0,3),(2,5,1.0,3)],3,40,None,1.0-3*R0)]
for (name,jobs,n,T,ld,exp) in cases:
    games,W0,t=run(jobs,n=n,T=T,loading=ld)
    moved=games[0].L-100.0-t*R0
    print(f"0.14.4 {name}: world moved {moved*60:.1f} min (right: {exp*60:.1f}); clients-host {[round((g.L-games[0].L)*60,1) for g in games[1:]]} min")
more=[("host 1h/10s + client 1h/2s at once",[(0,5,1.0,10),(1,5,1.0,2)],2,40,None,1.0-10*R0),
("host 2h/10s + client 1h/2s at once",[(0,5,2.0,10),(1,5,1.0,2)],2,40,None,2.0-10*R0),
("client 1h/2s, then 3 s later host 1h/8s",[(1,5,1.0,2),(0,8,1.0,8)],2,40,None,2.0-10*R0),
("client 2h/3s + host 1h/10s (host ends later)",[(0,5,1.0,10),(1,5,2.0,3)],2,40,None,2.0-3*R0)]
print("--- slower host jobs")
for (name,jobs,n,T,ld,exp) in more:
    games,W0,t=run(jobs,n=n,T=T,loading=ld)
    moved=games[0].L-100.0-t*R0
    print(f"0.14.4 {name}: world moved {moved*60:.1f} min (right: {exp*60:.1f}); clients-host {[round((g.L-games[0].L)*60,1) for g in games[1:]]} min")
