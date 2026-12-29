import os,re,sys
exec(open(os.path.join(os.path.dirname(os.path.abspath(__file__)),'measure.py'),encoding='utf-8').read().split("P=[")[0])
def track(t0,t1):
    k0,k1=t0.replace(':',''),t1.replace(':','')+'_999'
    F=[f for f in fs if k0<=f[:10]<=k1]
    def g(f):
        a=cv2.imdecode(np.fromfile('frames/'+f,np.uint8),0);return cv2.resize(a[83:643,134:1130],(1280,720)).astype(np.float32)
    p=g(F[0]);tot=[0,0];print(F[0])
    for f in F[1:]:
        c=g(f);r=shift(p,c)
        r=[q for q in r if q[0]>.6]
        if r: dx,dy=r[0][1:]
        else: dx=dy=None
        if dx is not None: tot[0]-=dx/30;tot[1]-=dy/30
        print(f[:6],None if dx is None else (-dx,-dy),'累計マス(%.1f, %.1f)'%tuple(tot),r[0][0] if r else '-');p=c
track(sys.argv[1],sys.argv[2])
