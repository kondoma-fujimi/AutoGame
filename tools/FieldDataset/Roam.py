"""記録中の画面を見ながら歩き、ポケモンにぶつかり、色違いでなければ逃げる。Roam.ps1 から使う。
引数: 秒数 アプリのプロセス番号 記録の親フォルダ [checked] [ways=S-E-N] [known=species.pt] [ride] [area=savanna visits=visits.json]"""
import os,sys,time,ctypes,glob,random,cv2,numpy as np,torch
os.environ.setdefault("RF_HOME","D:/AutoGameAI/models")
from rfdetr import RFDETRSmall
sys.stdout.reconfigure(encoding="utf-8")
PID,DS=int(sys.argv[2]),sys.argv[3]
K=dict(U=[0x57],D=[0x53],L=[0x41],R=[0x44],CL=[0xBB],CR=[0xDD],A=[0x48],B=[0x4A],X=[0x4B],DU=[0x42],DD=[0x56],Y=[0x4C],ZL=[0x49],PLUS=[0x54])
u=ctypes.windll.user32; held=set(); HALT=os.path.join(os.path.dirname(os.path.abspath(__file__)),"Roam.stop")
def log(*a): print(time.strftime("%H:%M:%S"),*a,flush=True)
def hwnd():
    r=[]
    @ctypes.WINFUNCTYPE(ctypes.c_bool,ctypes.c_void_p,ctypes.c_void_p)
    def f(h,_):
        p=ctypes.c_ulong(); u.GetWindowThreadProcessId(ctypes.c_void_p(h),ctypes.byref(p))
        b=ctypes.create_unicode_buffer(99); u.GetWindowTextW(ctypes.c_void_p(h),b,99)
        if p.value==PID and "Game Screen" in b.value: r.append(h)
        return True
    u.EnumWindows(f,None); return r[0]
H=hwnd()
def front():
    u.GetForegroundWindow.restype=ctypes.c_void_p
    p=ctypes.c_ulong(); u.GetWindowThreadProcessId(ctypes.c_void_p(u.GetForegroundWindow()),ctypes.byref(p)); return p.value==PID
def hold(*names):
    want={k for n in names for k in K[n]}
    if want and not front(): want=set()
    for k in held-want: u.keybd_event(k,0,2,0)
    for k in want-held: u.keybd_event(k,0,0,0)
    held.clear(); held.update(want)
def tap(n,ms=120): hold(n); time.sleep(ms/1000); hold()
class Stop(Exception): pass
ses=max(glob.glob(DS+"/*"),key=os.path.getmtime)
if time.time()-os.path.getmtime(ses+"/frames")>5: sys.exit("記録していません "+ses)
log("記録",ses); last=-1
def img(n): return cv2.imread(f"{ses}/frames/{n:06d}.jpg")
def following(wait=3):
    """飛ばさずに、次の 1 枚。"""
    global last
    t=time.time()
    while not os.path.exists(f"{ses}/frames/{last+2:06d}.jpg"):
        if time.time()-t>wait: raise Stop("画面が更新されない")
        time.sleep(.02)
    last+=1; b=img(last)
    return b if b is not None else following(wait)
def frame(wait=3):
    global last
    t=time.time()
    while time.time()-t<wait:
        n=max(int(e.name[:6]) for e in os.scandir(ses+"/frames"))-1 if last<0 else last+1
        while os.path.exists(f"{ses}/frames/{n+2:06d}.jpg"): n+=1
        if n>last and os.path.exists(f"{ses}/frames/{n+1:06d}.jpg"):
            b=cv2.imread(f"{ses}/frames/{n:06d}.jpg")
            if b is not None: last=n; return b
        time.sleep(.02)
    raise Stop("画面が更新されない")
def field(b):
    c=b[598:603,1158:1163].reshape(-1,3).mean(0); return c[2]>200 and c[1]>150 and c[0]<60
def yel(b,x,y,w,h):
    v=cv2.cvtColor(b[y:y+h,x:x+w],cv2.COLOR_BGR2HSV); return ((v[...,0]>=18)&(v[...,0]<=38)&(v[...,1]>=180)&(v[...,2]>=150)).mean()
def star(b):
    """星の、明るい黄色の割合。昼の枯れ草は色相 20〜30 で、星は 28〜38 なので、緑がかった黄色もある時だけ数える。"""
    h=cv2.cvtColor(b,cv2.COLOR_BGR2HSV); q=(h[...,1]>60)&(h[...,2]>=235)
    return ((h[...,0]>=12)&(h[...,0]<=32)&q).mean() if ((h[...,0]>=33)&(h[...,0]<=40)&q).mean()>=.0016 else 0
def edge(b):
    h=cv2.cvtColor(np.vstack([b[:2],b[-2:]]),cv2.COLOR_BGR2HSV); return ((h[...,0]>15)&(h[...,0]<35)&(h[...,1]>190)&(h[...,2]>140)).mean()>.15   # 枯れ草は 190 より薄い
def menu(b): return yel(b,1050,470,90,40)>.5 or yel(b,1130,640,60,50)>.5
def hp(b):
    v=cv2.cvtColor(b[651:654,68:253],cv2.COLOR_BGR2HSV); return (((v[...,1]>=150)&(v[...,2]>=150)).mean(0)>.5).mean()
yy,xx=np.mgrid[540:661,1100:1221]; RR=np.hypot(xx-1160,yy-600); TH=np.degrees(np.arctan2(xx-1160,600-yy))
def wall(b):
    """ミニマップの中の、エリアの間の白い仕切り。いちばん近い所までの距離（点）と向き（正面が 0、右が正）、足元が灰色っぽい割合。無ければ None。"""
    h=cv2.cvtColor(b[540:661,1100:1221],cv2.COLOR_BGR2HSV)
    # 正面の黄色い扇と重なる所は、白も黄色っぽくなる。
    q=((h[...,1]<45)&(h[...,2]>190)|(np.abs(TH)<32)&(h[...,1]<150)&(h[...,2]>218))&(RR<56)&(RR>9)
    lines=cv2.HoughLinesP(q.astype(np.uint8)*255,1,np.pi/90,28,minLineLength=45,maxLineGap=5)
    if lines is None or not len(lines): return None
    near=[]
    for x1,y1,x2,y2 in lines.reshape(-1,4)-60.:
        d=np.array([x2-x1,y2-y1]); t=np.clip(-np.array([x1,y1])@d/(d@d),0,1); x,y=np.array([x1,y1])+t*d
        near.append((float(np.hypot(x,y)),float(np.degrees(np.arctan2(x,-y)))))
    return *min(near),float((h[...,1]<72)[(RR>11)&(RR<17)&(np.abs(TH)>38)].mean())
NY,NX=np.mgrid[490:711,1049:1270]; NR=np.hypot(NX-1159,NY-600)
def north(b):
    """ミニマップのふちの緑の「N」が、画面の上から右回りに何度の所にあるか。読めなければ None。"""
    h=cv2.cvtColor(b[490:711,1049:1270],cv2.COLOR_BGR2HSV); q=(h[...,0]>=58)&(h[...,0]<=75)&(h[...,1]>150)&(h[...,2]>200)&(NR>83)&(NR<104)
    if q.sum()<150: return None
    x,y=((NX-1159)[q]/NR[q]).mean(),((600-NY)[q]/NR[q]).mean()
    return float(np.degrees(np.arctan2(x,y))) if np.hypot(x,y)>.85 else None
def riding(b):
    """コライドンに乗っているか。プレイヤーの下の赤い体で見分ける（乗っている時 0.077 以上、歩いている時 0.059 以下）。"""
    h=cv2.cvtColor(b[440:700,530:750],cv2.COLOR_BGR2HSV); return (((h[...,0]<8)|(h[...,0]>172))&(h[...,1]>95)&(h[...,2]>30)).mean()>.068
def mount_up():
    """メニューのコライドンの欄の下の黄色い線（乗っている時だけ出る）で確かめ、乗っていなければ乗る。"""
    hold(); time.sleep(.2); tap("X"); time.sleep(1.4); b=frame()
    if field(b) or menu(b): return
    on=np.median(cv2.cvtColor(b[711:718,60:390],cv2.COLOR_BGR2HSV)[...,2])>200
    tap("B"); t=time.time()
    while time.time()-t<3:
        b=frame()
        if field(b): break
    log("乗っている" if on else "乗る",last)
    if not on and field(b): time.sleep(.3); tap("PLUS",150); time.sleep(1.5)
def where():
    """地図を開いて、自分の場所を読む。読めなければ None。フィールドにもどってから返る。"""
    from Explore import is_map,locate
    hold(); time.sleep(.3); at=None
    if not field(frame()): return None
    tap("Y"); t=time.time(); n=0
    while time.time()-t<9:
        b=frame()
        if is_map(b):
            at=locate(b)
            if at: break
        elif time.time()-t>2 and field(b): break
        elif time.time()-t>1.8+n and n<4: tap("ZL"); n+=1
    if field(b): return None   # 空中や壁では地図が開かない。B を押すと飛び降りてしまう
    for _ in range(5):
        tap("B"); t=time.time()
        while time.time()-t<2.2:
            b=frame()
            if field(b): return at
            if menu(b): return at   # 開いている間に戦闘が始まった。battle が始まりから見直す
    raise Stop("地図を閉じられない")
WAYS=dict(N=0,NE=45,E=90,SE=135,S=180,SW=225,W=270,NW=315)
battles=0
def fight():
    """逃げられない特性の相手（色違いでないと確かめた後だけ）を、3番目の技で倒す。"""
    log("逃げられないので倒す",last)
    for _ in range(5):
        for _ in range(5):
            b=frame()
            if yel(b,1050,470,90,40)>.5: break
            tap("DD"); frame(); frame()
        tap("A"); time.sleep(1.2); tap("DD"); time.sleep(.4); tap("DD"); time.sleep(.5); tap("A"); t=time.time(); time.sleep(3)
        while time.time()-t<30:
            b=frame()
            if field(b): log("倒した"); return True
            if time.time()-t>6 and menu(b): break
        else: break
        if hp(b)<.3: raise Stop("HPが少ない")
    raise Stop("倒せない")
def battle(b,start):
    """フィールドでなくなった所から。逃げ終わったら返る。"""
    global battles
    global last
    hold(); best=0; intro=0; ended=False
    # 始まりの星を見落とさないように、最後にフィールドだった画面までもどって、1 枚も飛ばさずに見る。
    for n in range(last,max(-1,last-75),-1):
        b=img(n)
        if b is not None and field(b): break
    else: raise Stop("始まりを見られなかったので、色違いでないと言い切れない")
    start=last=n; b=following(); k=0
    while True:
        k+=1
        if field(b): 
            if k<8: return False
            return True
        if menu(b): break
        if not ended:
            if edge(b) and k>5: ended=True
            elif k<20: best=max(best,star(b)); intro+=1
        if best>=.003 : raise Stop(f"色違いの星かもしれない {best:.4f} 枚 {last}")
        if k>150: raise Stop("戦闘でもフィールドでもない画面が続く")
        b=following()
    h=hp(b)
    for _ in range(25):   # 特性の表示などで、HP がまだ出ていないことがある
        if h>=.3: break
        b=frame(); h=hp(b)
    battles+=1; log(f"戦闘{battles} 枚{start}-{last} 明るい黄 {best:.4f} ({intro}枚) HP {h:.2f}")
    if intro<11: raise Stop("始まりを見られなかったので、色違いでないと言い切れない")
    if h<.3: raise Stop("HPが少ない")
    for _ in range(3): b=frame()   # 名前を読むための画面
    return leave(b)
def leave(b):
    for n in range(4):
        if n==2: return fight()
        for _ in range(5):
            if yel(b,1130,640,60,50)>.5: break
            tap("DU"); frame(); frame(); b=frame()
        else: 
            if field(b): return True
            continue
        tap("A"); t=time.time()
        while time.time()-t<12:
            b=frame()
            if field(b): log("にげた"); return True
            if time.time()-t>4 and menu(b): break
    raise Stop("にげられない")
def main(sec,checked=False,ways=(),walk=40,stay=120,known=None,most=4,ride=False,visits=None):
    """ways があれば、その方角へ walk 秒進み、stay 秒探す（most 回戦ったら、そこは切り上げる）、を順にくり返す。進む間は、見えたポケモンを追わない。
    visits があれば、ways の代わりに、まだ探していない所へ順に向かう。ride なら、コライドンに乗って動く。"""
    m=RFDETRSmall(resolution=(576,1024),pretrain_weights="D:/AutoGameAI/models/rf-detr-small.pth")
    if known: from TrainSpecies import Known; known=Known(m,known); skiplog=0
    u.SetForegroundWindow(ctypes.c_void_p(H)); time.sleep(.3)
    if not front(): raise Stop("アプリを前面にできない")
    # 止まっている間はメニューを開いておく（その間はポケモンがぶつかってこない）。記録を始めてから閉じる。
    b=frame()
    if menu(b):
        if not checked: raise Stop("もう戦闘が始まっている。色を目で確かめて、普通の色なら checked を付ける")
        leave(b)
    elif not field(b): tap("B"); time.sleep(1.5)
    t0=time.time(); out=0; old=None; oldt=0; chase=0; ignore=0; turn=None; turnend=0; stuck=0; edgelog=0; seen=t0
    leg=-1; legt=0; legb=0
    foot=0; mount=0; goal=None; at=None; way=0; look=0; gone=0   # gone: 今の行き先へ向かい始めた時刻。探している間は 0
    if visits:
        from Explore import heading; stay=75
        def choose():
            nonlocal goal,gone,look
            goal=visits.next(at); gone=look=time.time()
            if not goal: raise Stop("エリアを全部回った")
            log(f"行き先 {goal} 今 {at[0]:.0f},{at[1]:.0f} 全体 {visits.summary()} 枚{last}")
        at=where() or where()
        if not at: raise Stop("地図で自分の場所が分からない")
        choose(); way=heading(at,goal)
    while time.time()-t0<sec:
        if os.path.exists(HALT): log("止める合図"); break
        b=frame(); now=time.time()
        if not front():
            hold(); log("前面から外れた"); time.sleep(2); u.SetForegroundWindow(ctypes.c_void_p(H)); time.sleep(.3)
            if not front(): raise Stop("アプリを前面にできない")
        if not field(b):
            hold(); out+=1
            if out>=2:
                if battle(b,last) : 
                    d=random.choice(["CL","CR"]); hold("U",d); time.sleep(.9); hold("U"); time.sleep(1.2)
                out=0; old=None; chase=0; turn=None; seen=time.time()
            continue
        out=0
        if ride:
            if riding(b): foot=0
            else: foot+=1
            if foot>=8 and now-mount>20: foot=0; mount_up(); mount=time.time(); old=None; continue
        if visits:
            if gone and now-look>18 or not gone and (now-legt>stay or battles-legb>=most):
                new=where(); look=time.time(); old=None; seen=look
                if not new: log("場所を読めない",last); continue
                moved=np.hypot(new[0]-at[0],new[1]-at[1]); at=new
                if not gone:
                    if np.hypot(at[0]-spot[0],at[1]-spot[1])>6: visits.add("searched",spot,battles=0,session=os.path.basename(ses),frame=last)
                    visits.add("searched",at,battles=battles-legb,session=os.path.basename(ses),frame=last); choose()
                elif np.hypot(at[0]-goal[0],at[1]-goal[1])<11:
                    log("着いた",goal,f"{at[0]:.0f},{at[1]:.0f}",last); gone=0; legt=look; legb=battles; spot=at
                else:
                    visits.add("passed",at)
                    if look-gone>150: log("着けないので、ここで探す",goal,f"{at[0]:.0f},{at[1]:.0f}"); visits.add("failed",goal); gone=0; legt=look; legb=battles; spot=at
                way=heading(at,goal); log(f"場所 {at[0]:.0f},{at[1]:.0f} 動き {moved:.0f} 方角 {way:.0f}"); continue
        with torch.autocast("cuda",torch.float16): p=m.predict(b[...,::-1].copy(),threshold=.15)
        if ways and not visits and (now-legt>walk+stay or battles-legb>=most and now-legt>walk):
            leg+=1; legt=now; legb=battles; log(f"場所を変える: {ways[leg%len(ways)]} へ {walk:.0f} 秒 枚{last}")
        going=gone if visits else ways and now-legt<walk
        if ways and not visits: way=WAYS[ways[leg%len(ways)]]
        n=north(b) if going else None
        c=[]
        for x,s,k in zip(p.xyxy,p.confidence,p.class_id):
            x1,y1,x2,y2=map(float,x); w,h=x2-x1,y2-y1
            if k in(1,27,62,15) or (x1>1000 and y1>470) or w*h<250 or w>900 or h>600: continue
            if x1<660 and x2>620 and y2>600 and y1<560 and h>150: continue  # 自分
            if 565<(x1+x2)/2<715 and y1>300 and h<350: continue  # 自分を、ほかの物とまちがえた枠
            if y2<250: continue
            c.append((h*(.3+s),x1,y1,x2,y2,float(s),int(k)))
        if known and c and not going:   # もう十分集まった種類は追わない
            c=sorted(c,reverse=True)[:8]; seen=now
            old_names=known(b,[x[1:5] for x in c])
            if any(old_names) and now-skiplog>5: skiplog=now; log("追わない",*[n for n in old_names if n])
            c=[x for x,n in zip(c,old_names) if not n]
        move=["U"]
        if going and n is not None and now>ignore:
            off=(n+way+180)%360-180; hold("U"); chase=0
            if abs(off)>12: hold("U","CR" if off>0 else "CL"); time.sleep(min(.35,abs(off)/100)); hold("U")
        elif c and now>ignore and not going:
            seen=now; _,x1,y1,x2,y2,s,k=max(c); dx=(x1+x2)/2-640
            if not chase: chase=now; log(f"枚{last} 見えた x{x1:.0f}-{x2:.0f} y{y1:.0f}-{y2:.0f} {s:.2f} 種{k}")
            if abs(dx)>60: move.append("CR" if dx>0 else "CL"); pulse=min(.19,abs(dx)/640*.37)
            else: pulse=0
            hold(*move)
            if pulse: time.sleep(pulse); hold("U")
            if now-chase>14: ignore=now+6; chase=0; turn=random.choice(["CL","CR"]); turnend=now+1.0
        else:
            chase=0
            if now-seen>8 and now>ignore:   # がけにそって歩き続けないように、大きく向きを変える
                log("何も見えないので向きを変える",last); hold("D",random.choice(["CL","CR"])); time.sleep(random.uniform(.9,1.5)); hold("U"); seen=time.time(); continue
            if turn is None and random.random()<.06: turn=random.choice(["CL","CR"]); turnend=now+random.uniform(.2,.6)
            if turn: move.append(turn)
            if now>turnend: turn=None
            hold(*move)
        w=wall(b)
        if w and w[0]<24:
            away=w[1] if w[2]>.6 else w[1]+180   # 足元がとなりのエリア（灰色っぽい）なら、仕切りの方へもどる
            off=(away+180)%360-180
            if abs(off)>75:
                if now-edgelog>5: log(f"仕切りに近い 距離{w[0]:.0f} 向き{w[1]:.0f} 足元{w[2]:.2f} 枚{last}"); edgelog=now
                hold("U","CR" if off>0 else "CL"); time.sleep(min(1.5,abs(off)/100)); hold("U"); chase=0; ignore=time.time()+1.5; turn=None
                if going and not visits: legt=now-walk
        g=cv2.resize(cv2.cvtColor(b[:420],cv2.COLOR_BGR2GRAY),(80,26)).astype(int)
        if old is None: old,oldt=g,now
        elif now-oldt>1.2:
            if np.abs(g-old).mean()<3.5:
                stuck+=1; log("進まない",last)
                if ride and going and stuck%3: hold("U","B"); time.sleep(.15); hold("U"); time.sleep(3); old=None; continue   # 壁に飛びついて、そのまま登る
                hold("U","B"); time.sleep(.15); hold("U"); time.sleep(.5)
                if stuck%2: turn=turn or random.choice(["CL","CR"]); hold("D"); time.sleep(.4); hold("U",turn); time.sleep(.8); hold("U"); turn=None; chase=0; ignore=time.time()+2
            old,oldt=g,now
if __name__=="__main__":
    opt=dict(a.split("=",1) for a in sys.argv[4:] if "=" in a); visits=None
    if opt.get("area"): from Explore import Visits; visits=Visits(opt["visits"],opt["area"])
    try: main(float(sys.argv[1]),"checked" in sys.argv,[w for a in sys.argv[4:] if a.startswith("ways=") for w in a[5:].split("-") if w in WAYS],known=next((a[6:] for a in sys.argv[4:] if a.startswith("known=") and a[6:]),None),ride="ride" in sys.argv,visits=visits); log("時間になった")
    except Stop as e: log("止めた:",e)
    finally:
        hold()
        try:
            time.sleep(.3)
            if field(frame()): tap("X"); time.sleep(1.5); frame()
        except Stop: pass
        log("戦闘",battles,"最後の枚",last)
