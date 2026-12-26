import subprocess,json,os,secrets,hashlib,base64,urllib.parse as u,urllib.request as r,http.server,time
def ps(code,data=''):
 return subprocess.run(['pwsh.exe','-NoProfile','-NonInteractive','-Command',code],input=data,text=True,capture_output=True,check=True).stdout.strip()
c=json.loads(ps("([Net.NetworkCredential]::new('',((Get-Content client.dpapi)|ConvertTo-SecureString))).Password"))['installed']
state=secrets.token_urlsafe(32)
v=secrets.token_urlsafe(64)
scope='https://www.googleapis.com/auth/drive.readonly'
class Handler(http.server.BaseHTTPRequestHandler):
 def log_message(self,*args):pass
 def do_GET(self):
  a=u.parse_qs(u.urlsplit(self.path).query)
  if a.get('state')!=[state]:return self.send_error(400)
  self.server.code=a.get('code',[None])[0]
  self.send_response(303);self.send_header('Location','/done');self.end_headers()
s=http.server.HTTPServer(('127.0.0.1',0),Handler)
s.timeout=900
redirect='http://127.0.0.1:%s/'%s.server_port
url='https://accounts.google.com/o/oauth2/v2/auth?'+u.urlencode(dict(client_id=c['client_id'],redirect_uri=redirect,response_type='code',scope=scope,state=state,access_type='online',code_challenge_method='S256',code_challenge=base64.urlsafe_b64encode(hashlib.sha256(v.encode()).digest()).decode().rstrip('=')))
open('readtest.url.txt','w').write(url)
print('Open readtest.url.txt locally in a browser within 15 minutes.',flush=True)
while not hasattr(s,'code'):
 s.handle_request()
 if not hasattr(s,'code') and time.time()-os.stat('readtest.url.txt').st_mtime>890:quit()
if s.code:
 Handler.do_GET=lambda h:(h.send_response(200),h.end_headers(),h.wfile.write(b'Authorization returned. You can close this tab.'))
 s.timeout=3
 s.handle_request()
s.server_close()
os.unlink('readtest.url.txt')
if not s.code:quit()
data=u.urlencode(dict(client_id=c['client_id'],client_secret=c['client_secret'],code=s.code,code_verifier=v,redirect_uri=redirect,grant_type='authorization_code')).encode()
token=json.load(r.urlopen('https://oauth2.googleapis.com/token',data,timeout=30))
assert token['scope']==scope
ps("[Console]::ReadToEnd()" .replace("[Console]::ReadToEnd()","[Console]::In.ReadToEnd() | ConvertTo-SecureString -AsPlainText -Force | ConvertFrom-SecureString | Set-Content readtest.dpapi"),json.dumps(token))
req=r.Request('https://www.googleapis.com/drive/v3/about?fields=storageQuota',headers={'Authorization':'Bearer '+token['access_token']})
print(json.load(r.urlopen(req,timeout=30)))


