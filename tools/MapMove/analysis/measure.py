# カーソルの札が読めた画面で、地図の他の画面との位相相関から実際の位置関係を測る
import os,re,cv2,numpy as np
os.chdir(os.path.expanduser('~/Documents/AutoGame/Debug/movetest_20261228'))
fs=sorted(os.listdir('frames'))
def load(t):
    f=[x for x in fs if x[:10]<=t.replace(':','')+'_999'][-1]
    g=cv2.imdecode(np.fromfile('frames/'+f,np.uint8),0)
    return f,cv2.resize(g[83:643,134:1130],(1280,720)).astype(np.float32)
def shift(a,b):
    # b の中の地図が a に対して動いた量。札とカーソルを避けたテンプレートで照合する
    out=[]
    for (x,y) in [(260,190),(760,190),(260,440),(760,440),(500,450)]:
        t=a[y:y+110,x:x+190]
        if t.std()<12: continue
        r=cv2.matchTemplate(b[140:580,240:1110],t,cv2.TM_CCOEFF_NORMED);_,s,_,p=cv2.minMaxLoc(r)
        out.append((round(s,2),p[0]+240-x,p[1]+140-y))
    return sorted(out,reverse=True)[:3]
P=[('西(札)','23:25:11'),('西門(札)','23:26:14'),('東(札)','23:18:57'),('リーグ(札)','23:19:41')]
fr={n:load(t) for n,t in P}
base=fr['西(札)'][1]
for n,(f,g) in fr.items(): print(n,f,[(s,round(-dx/30,1),round(-dy/30,1)) for s,dx,dy in shift(base,g)])
