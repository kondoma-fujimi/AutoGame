import os,cv2,numpy as np
os.chdir(os.path.expanduser('~/Documents/AutoGame/Debug/movetest_20261228'))
fs=sorted(os.listdir('frames'))
def boxes(f):
    g=cv2.imdecode(np.fromfile('frames/'+f,np.uint8),1);b=cv2.resize(g[83:643,134:1130],(1280,720),interpolation=cv2.INTER_CUBIC)
    a=b[180:350,340:940];h=cv2.cvtColor(a,cv2.COLOR_BGR2HSV);m=cv2.inRange(h,(0,0,215),(180,30,255))
    m=cv2.morphologyEx(m,cv2.MORPH_CLOSE,np.ones((5,9),np.uint8))
    n,_,s,_=cv2.connectedComponentsWithStats(m);r=[]
    for i in range(1,n):
        x,y,w,hh,ar=map(int,s[i])
        if w>=150: 
            ed=x<=0 or y<=0 or x+w>=600 or y+hh>=170
            ok=(not ed) and w>=50 and 14<=hh<=70 and w>=hh*2.5 and ar>=w*hh*.85
            r.append(('OK' if ok else 'NG',x,y,w,hh,round(ar/w/hh,2),'edge' if ed else ''))
    return r
for t in ['233230','233231','233249','233252','233300','231704','232511','231857','231941']:
    for f in fs:
        if f.startswith(t): print(f,boxes(f))
