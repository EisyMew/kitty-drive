import json,subprocess,urllib.request as r,urllib.parse as u
t=json.loads(subprocess.check_output(['pwsh.exe','-NoProfile','-Command',"([Net.NetworkCredential]::new('',((Get-Content readtest.dpapi)|ConvertTo-SecureString))).Password"]))
assert t['scope'].endswith('/drive.readonly')
import time,concurrent.futures as cf
def get(*args,**kwargs):
 for i in range(5):
  try:return fetch(*args,**kwargs)
  except (OSError,ValueError):
   if i==4:raise
   time.sleep(2**i)
def fetch(path,**params):
 req=r.Request('https://www.googleapis.com/drive/v3/'+path+'?'+u.urlencode(params),headers={'Authorization':'Bearer '+t['access_token']})
 return json.load(r.urlopen(req,timeout=22))
import sys,hashlib,re
if sys.argv[1:]==['quota']:
 q=get('about',fields='storageQuota')['storageQuota']; print(q['usage'],q['limit']);quit()
if len(sys.argv)>1:
 fid,md5,size=sys.argv[1:]
 assert re.fullmatch('[a-zA-Z0-9_-]+',fid)
 req=r.Request('https://www.googleapis.com/drive/v3/files/'+fid+'?alt=media',headers={'Authorization':'Bearer '+t['access_token']})
 with r.urlopen(req,timeout=25) as response:
  data=response.read(int(size)+1)
  assert response.status==200 and len(data)==int(size) and hashlib.md5(data).hexdigest()==md5
 sys.stdout.buffer.write(data)
else:
 folder="application/vnd.google-apps.folder"
 roots=get('files',q="trashed=false and name='kitty' and mimeType='"+folder+"'",fields='files(id)')['files']
 assert len(roots)==1
 queue=[roots[0]['id']]
 for _ in range(12):
  if not queue:break
  ids,queue=queue[:15],queue[15:]
  q="trashed=false and name!='.tmp.driveupload' and ("+' or '.join("'"+i+"' in parents" for i in ids)+')'
  rows=get('files',q=q,pageSize=1000,fields='files(id,parents,name,mimeType,size,md5Checksum,capabilities(canDownload))')['files']
  skip={f['parents'][0] for f in rows if f['name'].lower().endswith('.cryptomator')}
  for f in rows:
   if f['parents'][0] in skip:continue
   if f['mimeType']==folder:queue.append(f['id'])
   elif f['mimeType'] in ['image/png','image/jpeg','audio/mpeg','image/webp','image/gif'] and 65536<int(f.get('size',0))<4194304 and f.get('md5Checksum') and f['capabilities']['canDownload']:
    print(f['id'],f['md5Checksum'],f['size']);quit()
 raise RuntimeError('no sample')

