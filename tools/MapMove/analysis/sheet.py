import os,sys
from PIL import Image,ImageDraw
os.chdir(os.path.expanduser('~/Documents/AutoGame/Debug/movetest_20261228'))
fs=sorted(os.listdir('frames'));ims=[]
for t in sys.argv[2:]:
    f=[x for x in fs if x[:10]<=t.replace(':','')+'_999'][-1]
    i=Image.open('frames/'+f).crop((134,83,1130,643)).resize((640,360));ImageDraw.Draw(i).text((5,5),f+' '+t,fill='red');ims.append(i)
s=Image.new('RGB',(1290,365*((len(ims)+1)//2)))
for n,i in enumerate(ims): s.paste(i,((n%2)*645,(n//2)*365))
s.save(os.environ['TEMP']+'/agshots/'+sys.argv[1])
