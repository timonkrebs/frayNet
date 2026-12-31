#!/usr/bin/env python3
"""mutations.py <list> <part>/<parts>: deliberate mistakes, each in a copy of the working tree, and whether the tests notice them.
Each entry of the list: (name, target version, test filter, file below dotnet/, [(old, new)...]). Survivors do not fail the job; mistakes that do not fit do."""
import ast, os, queue, re, shutil, signal, subprocess, sys, time
from concurrent.futures import ThreadPoolExecutor, as_completed
ROOT=os.path.dirname(os.path.dirname(os.path.abspath(__file__))); OUT=os.environ.get('OUT',ROOT+'/experiments/out/mutations'); N=int(os.environ.get('WORKERS','4')); C=os.environ.get('CONFIG','Debug')
def sh(d,*a,t=600):
    p=subprocess.Popen(a,cwd=d+'/dotnet',stdout=subprocess.PIPE,stderr=subprocess.STDOUT,text=True,errors='replace',start_new_session=True)
    try: o,_=p.communicate(timeout=t)
    except subprocess.TimeoutExpired:
        os.killpg(p.pid,signal.SIGKILL); p.wait(); p.stdout.close(); raise
    return subprocess.CompletedProcess(a,p.returncode,o)
def build(d,T,file=''):
    if not file.startswith('src/Fray/'): return sh(d,'dotnet','build','tests/Fray.Tests','-f',T,'-c',C,'--nologo','-v','q')
    B=T if T!='net11.0' else 'net10.0' # Only the library, which the tests load from their own directory.
    r=sh(d,'dotnet','build','src/Fray/Fray.csproj','-f',B,'-c',C,'--nologo','-v','q','--no-restore')
    if r.returncode==0:
        for x in ('Fray.dll','Fray.pdb'): shutil.copy2(f'{d}/dotnet/src/Fray/bin/{C}/{B}/{x}',f'{d}/dotnet/tests/Fray.Tests/bin/{C}/{T}/{x}')
    return r
part,parts=map(int,sys.argv[2].split('/')); ms=ast.literal_eval(open(sys.argv[1]).read())[part-1::parts]
start=time.time(); versions=sorted({m[1] for m in ms}); free={T:queue.Queue() for T in versions}; dirty=set()
per={T:max(1,round(N*sum(m[1]==T for m in ms)/len(ms))) for T in versions}
def tree(x):
    T,i=x; d=f'{OUT}/{T}-{i}'; shutil.copytree(ROOT+'/dotnet',d+'/dotnet',ignore=shutil.ignore_patterns('bin','obj'))
    r=build(d,T); assert r.returncode==0,r.stdout[-3000:]
    free[T].put(d)
with ThreadPoolExecutor(N) as p: list(p.map(tree,[(T,i) for T in versions for i in range(per[T])]))
print(f'{len(ms)} mistakes, trees built after {time.time()-start:.0f} s: {per}',flush=True)
def run(m):
    name,T,tests,file,changes=m; d=free[T].get()
    try:
        p=f'{d}/dotnet/{file}'; original=open(p,newline='').read(); s=original
        for old,new in changes:
            if old not in s: return m,'NOT FOUND',[old[:80]]
            s=s.replace(old,new)
        try:
            if file.startswith('src/Fray/') and d in dirty:
                b=build(d,T); assert b.returncode==0,b.stdout[-2000:]
                dirty.discard(d)
            if not file.startswith('src/Fray/'): dirty.add(d)
            open(p,'w',newline='').write(s); b=build(d,T,file)
            if b.returncode: return m,'BUILD FAILED',sorted({l[:300] for l in b.stdout.splitlines() if ' error ' in l})[:3]
            try: o=sh(d,'dotnet','vstest',f'tests/Fray.Tests/bin/{C}/{T}/Fray.Tests.dll','--TestCaseFilter:'+tests,'--','xUnit.StopOnFail=true',t=int(os.environ.get('LIMIT','900'))).stdout
            except subprocess.TimeoutExpired: return m,'caught (hung)',[]
            failed=sorted({re.sub(r'.*Tests\.','',l).strip() for l in o.splitlines() if re.match(r'\s+Failed ',l)})
            if failed: return m,'caught',failed
            return m,('caught (crashed)' if 'Test Run Aborted' in o or 'crashed' in o.lower() else 'SURVIVED' if re.search(r'^Passed!',o,re.M) else 'UNCLEAR '+o[-300:]),[]
        finally: open(p,'w',newline='').write(original)
    finally: free[T].put(d)
def safe(m):
    try: return run(m)
    except Exception as e: return m,'ERROR '+repr(e)[:300],[]
c={}; bad=0
with ThreadPoolExecutor(sum(per.values())) as p:
    for r_ in as_completed([p.submit(safe,m) for m in ms]):
        t=time.time(); m,r,f=r_.result(); k=r.split(' ')[0]; c[k]=c.get(k,0)+1; bad+=k not in ('caught','SURVIVED')
        print(f'{t-start:5.0f} s {m[0]:26} {m[1]:8} {r}'+(f' by {f[0][:110]}' if f and r=='caught' else ' '+' | '.join(f) if f else ''),flush=True)
print('MUTATIONS',c,f'{time.time()-start:.0f} s'); sys.exit(bad>0)
