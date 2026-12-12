# Offline model of the job clock (src/WorkTime.cs, 0.15) - a test aid, not part of the mod.
# It mirrors WorkTime's algorithm (job detection by the day-length scale, the job measured from the world's clock at its
# start plus this game's own clock steps, TimeJumpAsk/JobAnswer, the host's queue, WorldSync's client correction with
# HoldsAhead) on host + clients with network latency, and checks that the world's clock ends where the furthest clock is.
# Run: python3 model.py   (model_0144.py runs some of the same cases on a model of the 0.14.4 logic, for comparison)
import math
TOL=0.05; LONGEST=24.0; CALM=1.5; ANSWER_WAIT=15.0; QUEUED_WAIT=90.0; LOOKBACK=0.3
R0=24.0/4320.0   # game hours per real second at normal speed
DT=1.0/60.0
LAT=0.05

class Net:
    def __init__(s): s.q=[]
    def send(s,t,frm,to,msg,data,chan): s.q.append((t+LAT,frm,to,msg,data))
    def due(s,t,to):
        out=[m for m in s.q if m[0]<=t and m[2]==to]; s.q=[m for m in s.q if not(m[0]<=t and m[2]==to)]
        out.sort(key=lambda m:m[0]); return out

class Game:
    def __init__(s,gid,net,host,ids):
        s.id=gid; s.net=net; s.host=host; s.ids=ids
        s.L=100.0; s.scale_fast=False; s.job_rate=0.0
        s.loading=False
        # WorkTime state
        s.prevL=-1; s.prevAt=0; s.resetPrev=False; s.accel=False; s.calmSince=-1
        s.own=0.0; s.ring=[]; s.nextSample=0; s.lastSetAt=-100
        s.shared=-1; s.hostH=-1; s.hostAt=0
        s.jobOn=False; s.jobBase=0; s.jobStart=0; s.jobSum0=0
        s.pending=False; s.target=0; s.deadline=0; s.askId=0; s.askMin=0
        s.queue=[]; s.log=[]; s.nextTime=0; s.sendNow=False; s.lastHostHours=-1; s.back=0; s.jobs=[]
    # ---------- game clock ----------
    def tick_clock(s,t):
        ov=0.0; rate=0.0
        for (st,secs,r) in s.jobs:
            a=max(t-DT,st); b=min(t,st+secs)
            if b>a: ov+=b-a; rate=r
        s.L += (DT-ov)*R0 + ov*rate
    # ---------- WorldSync ----------
    def world_update(s,t):
        if not s.host: return
        if s.sendNow or t>=s.nextTime:
            s.sendNow=False; s.nextTime=t+1.0
            h=s.L
            if (s.jobOn or s.accel) and s.shared>=0: h=s.shared
            for c in s.ids:
                if c!=s.id: s.net.send(t,s.id,c,'WorldTime',h,'seq')
    def apply_time(s,t,hostH):
        if s.loading: return
        s.HostClock(t,hostH)
        if hostH < s.lastHostHours-0.02 and s.back<5: s.back+=1; return
        s.back=0; s.lastHostHours=hostH
        signed=s.L-hostH
        if abs(signed)<0.05: return
        if signed>0 and s.HoldsAhead(t): return
        s.L=hostH; s.ClockSetBySync()
    # ---------- WorkTime ----------
    def HostClock(s,t,h): s.hostH=h; s.hostAt=t
    def HoldsAhead(s,t):
        if s.loading: return False
        if s.accel or s.jobOn or s.pending: return True
        if s.scale_fast: return True
        return False
    def ClockSetBySync(s): s.prevL=-1
    def pick(s,t):
        if not s.ring: return None
        for smp in reversed(s.ring):
            if smp[0]<=t-LOOKBACK: return smp
        return s.ring[0]
    def push(s,t,force):
        if not force and t<s.nextSample: return
        s.nextSample=t+0.04; s.ring.append((t,s.own,s.shared)); s.ring=s.ring[-40:]
    def update_world(s,t,dt):
        if s.host:
            if not s.jobOn and not s.accel: s.shared=s.L
            elif s.shared<0: s.shared=s.L
            else: s.shared+=dt*R0
        else:
            s.shared = s.hostH+(t-s.hostAt)*R0 if s.hostAt>0 else s.L
    def stop_watching(s): s.accel=False; s.calmSince=-1; s.prevL=-1; s.resetPrev=False; s.ring=[]
    def work_update(s,t):
        if s.loading:
            if s.jobOn: s.finish(t,'loading')
            s.stop_watching()
            if not s.host: s.client_world(t); s.settle(t)
            return
        if s.prevL<0:
            s.resetPrev=False; s.prevL=s.L; s.prevAt=t; s.update_world(t,0); s.push(t,True)
            if s.host: s.run_queue(t)
            else: s.settle(t)
            if s.resetPrev: s.resetPrev=False; s.prevL=-1
            return
        dt=t-s.prevAt; step=s.L-s.prevL; s.own+=step
        fast=s.scale_fast
        if fast:
            if not s.jobOn: s.start(t)
            s.accel=True; s.calmSince=-1
        elif s.accel:
            if s.calmSince<0: s.calmSince=t
            if t-s.calmSince>CALM: s.accel=False
        s.update_world(t,dt)
        if s.jobOn and not s.accel: s.finish(t,'over')
        s.push(t,False)
        if s.host: s.run_queue(t)
        else: s.settle(t)
        if s.resetPrev: s.resetPrev=False; s.prevL=-1
        else: s.prevL=s.L; s.prevAt=t
    def client_world(s,t):
        if s.hostAt>0: s.shared=s.hostH+(t-s.hostAt)*R0
    def start(s,t):
        world=s.shared; sum0=s.own; t0=t
        smp=s.pick(t)
        if smp:
            t0,sum0,sw=smp
            if s.host:
                world = max(sw, s.shared-(t-t0)*R0) if (s.lastSetAt>t0 and s.shared>=0) else sw
                if world>=0: s.shared=world+(t-t0)*R0
            else: world=max(sw, s.shared-(t-t0)*R0)
        if world<0: world=s.L
        if not s.host and s.pending: world=max(world,s.target)
        s.jobOn=True; s.jobBase=world; s.jobSum0=sum0; s.jobStart=t0
        s.log.append((round(t,2),'start',round(world,4)))
    def finish(s,t,why):
        own=s.own-s.jobSum0; target=s.jobBase+own
        jobMin=max(0,(own-(t-s.jobStart)*R0)*60)
        s.jobOn=False; s.accel=False; s.calmSince=-1
        counts=jobMin>=TOL*60
        s.log.append((round(t,2),'finish',why,round(jobMin,1),round(target,4)))
        if s.host: s.host_finish(t,target,jobMin,counts); return
        if not counts: return
        s.client_ask(t,target,jobMin)
    def setclock(s,t,delta):
        s.L+=delta; s.prevL=-1; s.resetPrev=True; s.lastSetAt=t
    def host_finish(s,t,target,jobMin,counts):
        local=s.L; before=s.shared if s.shared>=0 else local
        world=max(before,target)
        if world-before>LONGEST: world=local
        if world-local>0.005: s.setclock(t,world-local)
        elif local-world>TOL: world=local
        s.shared=world; s.sendNow=True
        moved=(world-before)*60
        s.log.append((round(t,2),'host_finish',round(jobMin,1),'moved',round(moved,1)))
    def client_ask(s,t,target,jobMin):
        world=s.shared if s.shared>=0 else s.L
        if target<=world+TOL: s.log.append((round(t,2),'already_past')); return
        if target-world>LONGEST: return
        s.askId+=1
        s.net.send(t,s.id,0,'Ask',(target,jobMin,s.askId),'rel')
        s.pending=True; s.target=target; s.deadline=t+ANSWER_WAIT; s.askMin=jobMin
        s.log.append((round(t,2),'ask',round(target,4)))
    def settle(s,t):
        if not s.pending: return
        if s.shared>=0 and s.shared>=s.target-TOL: s.pending=False; s.log.append((round(t,2),'settled_by_clock'))
        elif t>s.deadline: s.pending=False; s.log.append((round(t,2),'timeout'))
    def on_ask(s,t,frm,data):
        target,mins,aid=data
        if s.loading: s.queue.append((frm,target,mins,aid,t)); s.net.send(t,s.id,frm,'Answer',(aid,3,0,0),'rel'); return
        s.apply_ask(t,frm,target,mins,aid)
    def apply_ask(s,t,frm,target,mins,aid,at=None):
        if at is not None: target += min(max(t-at,0),120)*R0
        busy=s.jobOn or s.accel
        world=s.shared if (busy and s.shared>=0) else s.L
        gain=target-world
        if gain<=TOL: s.net.send(t,s.id,frm,'Answer',(aid,2,world,0),'rel'); s.log.append((round(t,2),'already',frm)); return
        if gain>LONGEST: s.net.send(t,s.id,frm,'Answer',(aid,4,world,0),'rel'); return
        if busy: s.shared=target
        else: s.setclock(t,target-s.L); s.shared=target
        s.sendNow=True
        s.net.send(t,s.id,frm,'Answer',(aid,1,target,gain*60),'rel')
        s.log.append((round(t,2),'moved_for',frm,round(gain*60,1)))
    def run_queue(s,t):
        if not s.queue: return
        q=s.queue; s.queue=[]
        for (frm,target,mins,aid,at) in q: s.apply_ask(t,frm,target,mins,aid,at)
    def on_answer(s,t,data):
        aid,res,world,moved=data
        if not s.pending or aid!=s.askId: s.log.append((round(t,2),'late_answer',res,round(moved,1))); return
        if res in (1,2):
            heard = s.hostH+(t-s.hostAt)*R0 if s.hostAt>0 else world
            if world>heard: s.hostH=world; s.hostAt=t; s.shared=world
            s.pending=False; s.log.append((round(t,2),'answer',res,round(moved,1)))
        elif res==3: s.deadline=t+QUEUED_WAIT
        else: s.pending=False
    def poll(s,t):
        for (_,frm,to,msg,data) in s.net.due(t,s.id):
            if msg=='WorldTime' and not s.host: s.apply_time(t,data)
            elif msg=='Ask' and s.host: s.on_ask(t,frm,data)
            elif msg=='Answer' and not s.host: s.on_answer(t,data)

def run(jobs, n=2, T=40.0, loading=None):
    net=Net(); ids=list(range(n))
    games=[Game(i,net,i==0,ids) for i in ids]
    t=0.0
    W0=None
    while t<T:
        t+=DT
        for g in games:
            # jobs: (game, start, game hours, real seconds)
            g.jobs=[(st,secs,hours/secs) for (gid,st,hours,secs) in jobs if gid==g.id]
            g.scale_fast=any(st<=t<st+secs for (st,secs,r) in g.jobs)
            if loading:
                gid,a,b=loading; g.loading = (g.id==gid and a<=t<b)
            g.tick_clock(t)
            g.poll(t)
            g.world_update(t)
            g.work_update(t)
        if W0 is None and t>2: W0=games[0].L - t*R0  # world at start minus normal progress
    return games, W0, t

def report(name, jobs, expect_h, **kw):
    games,W0,t=run(jobs,**kw)
    normal=(t)*R0
    host=games[0]
    moved=host.L-100.0-normal
    ok=abs(moved-expect_h)<0.5/60
    clients=[round(g.L-host.L,4) for g in games[1:]]
    print(f"{'OK ' if ok else 'BAD'} {name}: world moved {moved*60:.2f} min (expected {expect_h*60:.2f}); clients-host {clients}")
    if not ok or kw.get('verbose'):
        for g in games: print('   game',g.id,g.log)
    return ok

allok=True
allok&=report("host reads 1h", [(0,5,1.0,3)], 1.0-3*R0)
allok&=report("client reads 1h", [(1,5,1.0,3)], 1.0-3*R0)
allok&=report("both read 1h at once", [(0,5,1.0,3),(1,5,1.0,3)], 1.0-3*R0)
allok&=report("host 1h + client 2h at once", [(0,5,1.0,3),(1,5,2.0,5)], 2.0-5*R0)
allok&=report("host 2h + client 1h at once", [(0,5,2.0,5),(1,5,1.0,3)], 2.0-5*R0)
allok&=report("client 2h + host 1h, host ends later", [(0,5,1.0,8),(1,5,2.0,3)], 2.0-3*R0)
allok&=report("two clients 1h at once (3 games)", [(1,5,1.0,3),(2,5,1.0,3)], 1.0-3*R0, n=3)
allok&=report("host + two clients 1h at once (3 games)", [(0,5,1.0,3),(1,5.2,1.0,3),(2,5.1,1.0,4)], 1.0-3*R0, n=3)
allok&=report("4 players, 1h/2h/30min/1h", [(0,5,1.0,3),(1,5,2.0,6),(2,5,0.5,2),(3,6,1.0,3)], 2.0-6*R0, n=4)
allok&=report("client 3 breakdowns of 30 min, 1 s apart", [(1,5,0.5,2),(1,8.6,0.5,2),(1,12.2,0.5,2)], 1.5-6*R0)
allok&=report("client 3 breakdowns of 30 min, 0.5 s apart (one job)", [(1,5,0.5,2),(1,7.5,0.5,2),(1,10,0.5,2)], 1.5-6*R0)
allok&=report("host 3 breakdowns of 30 min, 1 s apart", [(0,5,0.5,2),(0,8.6,0.5,2),(0,12.2,0.5,2)], 1.5-6*R0)
allok&=report("client 1h after host's 2h ended", [(0,5,2.0,3),(1,12,1.0,3)], 3.0-6*R0)
allok&=report("client job while host loads (queued)", [(1,5,1.0,3)], 1.0-3*R0, loading=(0,6,20), T=50)
allok&=report("client job ends right before its own loading", [(1,5,1.0,3)], 1.0-3*R0, loading=(1,8.6,15), T=40)
allok&=report("client 1h starts 1s after host 3h started", [(0,5,3.0,6),(1,6,1.0,3)], 3.0-6*R0)
allok&=report("client 1h starts after host 1h ended (sequential)", [(0,5,1.0,3),(1,10,1.0,3)], 2.0-6*R0)
allok&=report("client 4h then client2 1h overlapping (3 games)", [(1,5,4.0,6),(2,7,1.0,3)], 4.0-6*R0, n=3)
allok&=report("short job 2 min (not counted)", [(1,5,2/60,1)], 0.0)
print("ALL OK" if allok else "SOME FAILED")
print("--- slower host jobs (0.15)")
allok=True
allok&=report("host 1h/10s + client 1h/2s at once (client clock furthest)", [(0,5,1.0,10),(1,5,1.0,2)], 1.0-2*R0)
allok&=report("host 2h/10s + client 1h/2s at once", [(0,5,2.0,10),(1,5,1.0,2)], 2.0-10*R0)
allok&=report("client 1h/2s, then 3 s later host 1h/8s (same game hour: union)", [(1,5,1.0,2),(0,8,1.0,8)], 1.0-2*R0)
allok&=report("client 1h/2s, then 5 s later host 1h/8s (after the jump)", [(1,5,1.0,2),(0,10,1.0,8)], 2.0-10*R0)
allok&=report("client 2h/3s + host 1h/10s (host ends later)", [(0,5,1.0,10),(1,5,2.0,3)], 2.0-3*R0)
print("ALL OK" if allok else "SOME FAILED")
