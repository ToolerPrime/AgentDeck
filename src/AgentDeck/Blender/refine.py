"""AgentDeck W900 bounded refinement runner. Standard library only."""
import argparse, base64, json, math, os, shutil, socket, subprocess, sys, urllib.request, urllib.parse
from pathlib import Path
HERE=Path(__file__).resolve().parent

def read(path): return json.loads(Path(path).read_text(encoding='utf-8-sig'))
def write(path,data): Path(path).write_text(json.dumps(data,indent=2,allow_nan=False),encoding='utf-8')
def score(metrics,targets): return sum(((metrics[k]-t['value'])/t['tolerance'])**2 for k,t in targets.items())/len(targets)
def gate(base,old,new,targets):
    if new['vertices']!=base['vertices'] or set(new['bounds'])!=set(base['bounds']): return False,'topology or mesh set changed'
    for name,b in base['bounds'].items():
        v=new['bounds'][name]
        if not name.startswith('grille_') and any(abs(x-y)>1e-5 for p,q in zip(b,v) for x,y in zip(p,q)): return False,'protected geometry changed: '+name
        if any(not math.isfinite(z) for p in v for z in p): return False,'nonfinite geometry'
    g=new['bounds']['grille_shell']; b=new['bounds']['bumper']; h=new['bounds']['hood']
    if g[1][0]<b[1][0] or g[1][1]>b[1][1] or max(abs(g[1][0]),abs(g[1][1]))>max(abs(h[1][0]),abs(h[1][1]))*.8: return False,'front envelope exceeded'
    for k,t in targets.items():
        if abs(new['metrics'][k]-t['value'])>abs(old['metrics'][k]-t['value'])+1e-6: return False,'regression: '+k
    if score(new['metrics'],targets)>=score(old['metrics'],targets)-1e-5: return False,'no measurable improvement'
    return True,'passed'

def validate(edit):
    if not isinstance(edit,dict) or set(edit)!={'group','width_scale','height_scale'} or edit['group']!='grille': raise ValueError('invalid proposal schema')
    for k in ('width_scale','height_scale'):
        v=edit[k]
        if type(v) not in (int,float) or not math.isfinite(v) or not .97<=v<=1.03: raise ValueError('invalid scale')
    return edit

def offline(m,t):
    return {'group':'grille', **{n+'_scale':max(.97,min(1.03,t['grille_'+n+'_ratio']['value']/m['grille_'+n+'_ratio'])) for n in ('width','height')}}

class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self,*args,**kwargs): raise ValueError('redirect refused')

def remote(args, cfg, current, metrics):
    endpoint=urllib.parse.urlparse(args.endpoint)
    if endpoint.username or endpoint.password or endpoint.query or endpoint.fragment or not endpoint.hostname: raise ValueError('invalid endpoint')
    if endpoint.scheme!='https' and not(endpoint.scheme=='http' and endpoint.hostname in ('127.0.0.1','localhost','::1')): raise ValueError('HTTPS or localhost tunnel required')
    if not args.allow_remote_images or not args.model: raise ValueError('remote image authorization and explicit model ID required')
    prompt='You are a vehicle reference-matching specialist. Inspect the uploaded reference and two candidate renders. Return only JSON with group="grille", width_scale and height_scale each 0.97 to 1.03. Optimize the supplied measured ratios; do not change other components. Do not emit code. Metrics: '+json.dumps(metrics)+' Targets: '+json.dumps(cfg['targets'])
    parts=[{'type':'text','text':prompt}]
    for p in [Path(cfg['reference']),current.with_name(current.stem+'-cam_front.png'),current.with_name(current.stem+'-cam_ortho_solo.png')]:
        raw=p.read_bytes()
        if len(raw)>20_000_000: raise ValueError('image too large')
        mime='image/png' if p.suffix.lower()=='.png' else 'image/jpeg'
        parts.append({'type':'image_url','image_url':{'url':f'data:{mime};base64,'+base64.b64encode(raw).decode()}})
    payload={'model':args.model,'messages':[{'role':'user','content':parts}],'temperature':0,'max_tokens':300}
    headers={'Content-Type':'application/json'}; key=os.getenv('AGENTDECK_VISION_API_KEY')
    if key: headers['Authorization']='Bearer '+key
    request=urllib.request.Request(args.endpoint,data=json.dumps(payload).encode(),headers=headers)
    with urllib.request.build_opener(NoRedirect()).open(request,timeout=180) as reply: result=json.loads(reply.read(1_000_000))
    if result.get('model')!=args.model: raise ValueError('endpoint did not confirm exact requested model')
    return validate(json.loads(result['choices'][0]['message']['content']))

def worker(args,source,out,edit=None,expected=None):
    report=out.with_suffix('.measure.json'); job=out.with_suffix('.job.json')
    spec={'source':str(source),'output':str(out),'report':str(report),'edit':edit,'render':not args.no_render,'mcp':args.backend=='mcp','expected_open':str(expected)}; write(job,spec)
    if args.backend=='background':
        cmd=[args.blender,'-b',str(source),'-t','4','--disable-autoexec','--python-exit-code','1','-P',str(HERE/'worker.py'),'--',str(job)]
        with out.with_suffix('.log').open('w',encoding='utf-8') as log: subprocess.run(cmd,stdout=log,stderr=subprocess.STDOUT,check=True,timeout=600)
    else:
        # Fixed trusted file and JSON only, never remote model code. Dedicated loopback instance.
        code="import json\nfrom pathlib import Path\nns={'__name__':'agentdeck_worker'}\nexec(compile(Path("+repr(str(HERE/'worker.py'))+").read_text(encoding='utf-8-sig'), 'worker.py','exec'),ns)\nns['run'](json.loads(Path("+repr(str(job))+").read_text(encoding='utf-8-sig')))"
        with socket.create_connection(('127.0.0.1',args.mcp_port),timeout=5) as s:
            s.settimeout(600); s.sendall(json.dumps({'type':'execute','code':code,'strict_json':False}).encode()+b'\0'); res=b''
            while not res.endswith(b'\0'):
                chunk=s.recv(65536)
                if not chunk: raise RuntimeError('MCP disconnected')
                res+=chunk
                if len(res)>2_000_000: raise RuntimeError('MCP response too large')
        out.with_suffix('.log').write_bytes(res.rstrip(b'\0'))
    if not report.is_file() or not out.is_file(): raise RuntimeError('Blender worker did not complete; inspect log')
    return read(report)

def main():
    p=argparse.ArgumentParser();p.add_argument('--source',type=Path,required=True);p.add_argument('--run',type=Path,required=True);p.add_argument('--targets',type=Path,default=HERE/'targets.json');p.add_argument('--blender',default=r'C:\Program Files\Blender Foundation\Blender 5.3\blender.exe');p.add_argument('--backend',choices=['background','mcp'],default='background');p.add_argument('--mcp-port',type=int,default=9877);p.add_argument('--iterations',type=int,default=3);p.add_argument('--endpoint');p.add_argument('--model');p.add_argument('--allow-remote-images',action='store_true');p.add_argument('--no-render',action='store_true');p.add_argument('--prepare-mcp',action='store_true');p.add_argument('--proposal-file',type=Path);args=p.parse_args()
    if not 1<=args.iterations<=10: p.error('iterations must be 1..10')
    if args.endpoint and (args.no_render or not args.allow_remote_images or not args.model): p.error('remote requires renders, explicit model ID and image consent')
    if args.endpoint and args.proposal_file: p.error('choose one proposal source')
    args.source=args.source.resolve(); run=args.run.resolve(); cfg=read(args.targets); targets=cfg['targets']
    if args.prepare_mcp:
        run.mkdir(parents=True,exist_ok=False); shutil.copy2(args.source,run/'isolated-input.blend'); print('Open in dedicated Blender instance: '+str(run/'isolated-input.blend'));return
    isolated=run/'isolated-input.blend'
    if args.backend=='mcp':
        if not isolated.is_file() or (run/'baseline.blend').exists(): p.error('prepare a fresh MCP run first')
    else:
        run.mkdir(parents=True,exist_ok=False); shutil.copy2(args.source,isolated)
    current=run/'baseline.blend'; old=base=worker(args,isolated,current,expected=isolated); expected=current
    history={'source':str(args.source),'backend':args.backend,'proposal_mode':'remote' if args.endpoint else 'file' if args.proposal_file else 'offline','model':args.model,'reference':cfg['annotation'],'initial_metrics':base['metrics'],'initial_score':score(base['metrics'],targets),'iterations':[],'accepted':str(current)}; write(run/'report.json',history)
    for i in range(1,args.iterations+1):
        if all(abs(old['metrics'][k]-t['value'])<=t['tolerance'] for k,t in targets.items()): break
        edit=validate(remote(args,cfg,current,old['metrics']) if args.endpoint else read(args.proposal_file) if args.proposal_file else offline(old['metrics'],targets))
        candidate=run/f'candidate-{i:02d}.blend'; new=worker(args,current,candidate,edit,expected); expected=candidate
        ok,reason=gate(base,old,new,targets); history['iterations'].append({'edit':edit,'metrics':new['metrics'],'score':score(new['metrics'],targets),'accepted':ok,'reason':reason,'file':str(candidate)})
        if ok: current,old=candidate,new
        history.update(accepted=str(current),final_score=score(old['metrics'],targets),final_metrics=old['metrics']); write(run/'report.json',history)
        print(f'Pass {i}: {reason}, score={score(new["metrics"],targets):.5f}',flush=True)
        if not ok: break
    history.update(accepted=str(current),final_score=score(old['metrics'],targets),final_metrics=old['metrics']);write(run/'report.json',history)
    shutil.copy2(current,run/'accepted.blend');print('Accepted: '+str(run/'accepted.blend'))

if __name__=='__main__': main()
