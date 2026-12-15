import os,re,collections,subprocess,statistics as st
import sys; os.chdir(sys.argv[1])
def rd(p): return open(p,encoding='utf8',errors='replace').read()
def walk(r): return [os.path.join(d,f).replace('\\','/') for d,_,fs in os.walk(r) for f in fs if f.endswith('.cs') and not re.search(r'[\\/](obj|bin|Migrations)([\\/]|$)',d)]
src,tst=walk('src'),walk('tests')
T={p:rd(p) for p in src+tst}
decl=collections.defaultdict(set)
for p in src+tst:
    for m in re.finditer(r'\b(?:class|interface|record\s+struct|record|enum|struct)\s+(\w{3,})',T[p]): decl[m.group(1)].add(p)
ids={p:set(re.findall(r'[A-Za-z_]\w{2,}',re.sub(r'//[^\n]*','',T[p]))) for p in T}
# extension methods: static classes' public static methods with "this"
for p in src:
    for m in re.finditer(r'static\s+[\w<>\[\],.? ]+\s+(\w+)\s*(?:<[^>]*>)?\(\s*this\s',T[p]): decl[m.group(1)].add(p)
uses={p:{q for s in ids[p] if s in decl and len(decl[s])<=2 for q in decl[s] if q!=p} for p in T}
rev=collections.defaultdict(set)
for p,qs in uses.items():
    for q in qs: rev[q].add(p)
tests={}
names=set()
for p in tst:
    n=len(re.findall(r'\[(?:Fact|Theory)\b',T[p])); 
    if n: tests[p]=n
    ns=(re.findall(r'^namespace\s+([\w.]+)',T[p],re.M) or [''])[0]
    for c in re.findall(r'\bclass\s+(\w+)',T[p]) if n else []: names.add((ns+'.'+c).lower())
tot=sum(tests.values())
def reach(p,depth):
    seen={p};fr={p}
    for _ in range(depth):
        fr={x for q in fr for x in rev[q]}-seen; seen|=fr
    return {x for x in seen if x in tests}
methods=collections.defaultdict(set)
print('classes de teste(arquivos)',len(tests),'fatos',tot,'fontes',len(src))
base=lambda p:os.path.basename(p)[:-3].lower()
full={ }
for p in tests:
    ns=(re.findall(r'^namespace\s+([\w.]+)',T[p],re.M) or [''])[0]; cls=re.findall(r'\bclass\s+(\w+)',T[p]); meth=re.findall(r'public\s+(?:async\s+)?[\w<>]+\s+(\w+)\(',T[p]); full[p]=' '.join(f'{ns}.{c}' for c in cls).lower()+' '+' '.join(meth).lower()
nm=lambda p:{t for t in tests if base(p) in full[t]}
for lab,fn in [('nome',nm),('refs prof.1',lambda p:reach(p,1)),('refs prof.2',lambda p:reach(p,2)),('refs transitivo',lambda p:reach(p,50))]:
    r=[fn(p) for p in src]; print('%-16s sem teste: %d (%.0f%%)  fatos selecionados: mediana %.1f%% p90 %.1f%%'%(lab,sum(not x for x in r),100*sum(not x for x in r)/len(r),100*st.median(sum(tests[t] for t in x) for x in r)/tot,100*sorted(sum(tests[t] for t in x) for x in r)[int(.9*len(r))]/tot))
# por commit: arquivos .cs que ainda existem
def git(*a): return subprocess.run(['git',*a],capture_output=True).stdout.decode('utf8','replace')
vac=tot_c=novo=0; sel=collections.defaultdict(list); vs=collections.Counter()
for c in git('log','--no-merges','--format=%H').split():
    fs=[l.split('\t') for l in git('diff-tree','-r','--root','--no-commit-id','--name-status','--no-renames',c).splitlines()]
    cs=[f for s,f in fs if f.endswith('.cs') and s!='D']
    s_=[f for f in cs if f in T and f.startswith('src/')]
    if not s_: continue
    # testes existentes modificados nao estreitam o filtro; testes novos sim
    newt=[f for s,f in fs if s=='A' and f.startswith('tests/') and f in T]
    tot_c+=1
    u=lambda fn:set().union(*[fn(f) for f in s_])|{f for f in newt if f in tests}
    for lab,fn in [('nome',nm),('refs1',lambda p:reach(p,1)),('refs2',lambda p:reach(p,2))]:
        x=u(fn); vs[lab]+= not x; sel[lab].append(sum(tests[t] for t in x)/tot)
        touched={f for s,f in fs if s=='M' and f in tests}
        if touched: sel['cob_'+lab].append(len(touched&(x))/len(touched))
print('commits com .cs em src',tot_c,{k:(v,round(v/tot_c,3)) for k,v in vs.items()})
for k,v in sel.items(): print(k,'n',len(v),'media %.3f mediana %.3f'%(sum(v)/len(v),st.median(v)))
