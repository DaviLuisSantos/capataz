import subprocess,re,math,sys,collections,random,statistics as st
R=sys.argv[1]
def git(*a): return subprocess.run(["git","-C",R,"-c","core.quotepath=false",*a],capture_output=True).stdout.decode("utf8","replace")
EXT=(".cs",".ts",".tsx",".js",".jsx",".py")
IGN={"bin","obj","node_modules","dist",".git","vendor"}
BIN={".png",".jpg",".jpeg",".gif",".bmp",".ico",".webp",".svg",".pdf",".zip",".gz",".dll",".exe",".pdb",".lock",".woff",".woff2",".ttf"}
def istest(p):
    ps=p.lower().split("/"); n=ps[-1]
    return any("tests" in s or s in("test","__tests__") for s in ps[:-1]) or "tests." in n or ".test." in n or ".spec." in n
def ok(p): 
    return p.endswith(EXT) and not istest(p) and not any(s in IGN for s in p.split("/")[:-1]) and "wwwroot" not in p and "Migrations" not in p
p=subprocess.Popen(["git","-C",R,"cat-file","--batch"],stdin=subprocess.PIPE,stdout=subprocess.PIPE)
blob={}
WORD=re.compile(r"[A-Za-z_][A-Za-z0-9_]{2,}")
CAMEL=re.compile(r"[A-Z]+(?![a-z])|[A-Z]?[a-z]+|[0-9]+")
STOP=set("the and for with that this from into not are was when where que para com uma dos das por nao mais sem var new return public private static using namespace string null true false int bool await async get set class sealed record summary capataz core".split())
def toks(t):
    out=[]
    for w in WORD.findall(t):
        l=w.lower()
        if l not in STOP: out.append(l)
        parts=[c.lower() for c in CAMEL.findall(w)]
        if len(parts)>1: out+= [c for c in parts if len(c)>2 and c not in STOP]
    return out
DECL=re.compile(r"^\s*(?:public|internal)\s+(?:(?:static|sealed|abstract|partial|readonly|unsafe|file)\s+)*(?:class|interface|record\s+struct|record|enum|struct)\s+(\w+)|^export\s+(?:default\s+)?(?:async\s+)?(?:class|interface|enum|type|function\*?|const)\s+(\w+)",re.M)
def load(sha):
    if sha not in blob:
        p.stdin.write((sha+"\n").encode()); p.stdin.flush()
        h=p.stdout.readline().split(); d=p.stdout.read(int(h[2])); p.stdout.read(1)
        t=d.decode("utf8","replace"); 
        blob[sha]=(collections.Counter(toks(t)),[a or b for a,b in DECL.findall(t)][:12],set(WORD.findall(t)))
    return blob[sha]
commits=[l.split() for l in git("log","--no-merges","--reverse","--format=%H %P").splitlines()]
commits=[c for c in commits if len(c)==2]
def bm25(q,files,tf,k1=1.2,b=.75):
    N=len(files); dl={f:sum(tf[f].values()) for f in files}; av=sum(dl.values())/max(1,N)
    s=dict.fromkeys(files,0.0)
    for w in set(q):
        have=[f for f in files if w in tf[f]]
        if not have: continue
        idf=math.log(1+(N-len(have)+.5)/(len(have)+.5))
        for f in have:
            x=tf[f][w]; s[f]+=idf*x*(k1+1)/(x+k1*(1-b+b*dl[f]/av))
    return s
def rank(s,tie): return sorted(s,key=lambda f:(-s[f],tie[f]))
def rrf(rs,k=60):
    s=collections.defaultdict(float)
    for r,w in rs:
        for i,f in enumerate(r): s[f]+=w/(k+i+1)
    return s
def ppr(files,out,seed,d=.85,it=25):
    z=sum(seed.values()) or 1; s0={f:seed.get(f,0)/z for f in files}; r=dict(s0)
    for _ in range(it):
        n={f:(1-d)*s0[f] for f in files}; dang=0
        for f in files:
            o=out[f]
            if not o: dang+=r[f]; continue
            W=sum(o.values())
            for g,w in o.items(): n[g]+=d*r[f]*w/W
        for f in files: n[f]+=d*dang*s0[f]
        r=n
    return r
VIS=[]; res=collections.defaultdict(list); n=0; over=0; capped=0; nsy=[]; sizes=[]; co=collections.defaultdict(collections.Counter); hist=collections.Counter(); pairs=[]
for c,par in commits:
    changed=[l.split("\t") for l in git("diff-tree","-r","--no-renames","--name-status",par,c).splitlines()]
    src=[x[1] for x in changed if ok(x[1])]
    tree=[l for l in git("ls-tree","-r",par).splitlines()]
    tree=[(l.split("\t")[1],l.split()[2]) for l in tree]
    files=[f for f,_ in tree if ok(f)]; sha=dict(tree)
    gold=[x[1] for x in changed if ok(x[1]) and x[0]=="M"]
    if 1<=len(gold)<=8 and len(files)>=40:
        msg=git("log","-1","--format=%s%n%b",c); msg="\n".join(l for l in msg.splitlines() if not re.match(r"(Co-Authored|Capataz-|Job|Signed)",l,re.I))
        n+=1; sizes.append(len(files))
        # listing size as RepoMap does (all non binary files)
        g=collections.defaultdict(list)
        for f,_ in tree:
            if any(s in IGN for s in f.split("/")[:-1]) or any(f.lower().endswith(b) for b in BIN): continue
            g[f.rsplit("/",1)[0] if "/" in f else "."].append(f.rsplit("/",1)[-1])
        L=sum(len(d)+3+len(", ".join(v)) for d,v in g.items()); over+= L>=12000
        data={f:load(sha[f]) for f in files}; GG=g; TOT=L
        order={f:i for i,f in enumerate(sorted(files))}
        owners=collections.defaultdict(list); full=collections.defaultdict(list)
        for f in sorted(files):
            for s in data[f][1]:
                if len(s)<3: continue
                full[s].append(f)
                if s in owners or len(owners)<300: owners[s].append(f)
        nsy.append(len(full)); capped+= len(full)>300
        def refs(ow):
            r=collections.Counter()
            for s,fs in ow.items():
                k=sum(1 for f in files if s in data[f][2] and f not in fs)
                for f in fs: r[f]+=k
            return r
        low=msg.lower().replace("\\","/"); words=set(re.findall(r"[a-z0-9_]+",low))
        def boost(f):
            name=f.rsplit("/",1)[-1].lower(); stem=name.rsplit(".",1)[0]
            b=1000 if f.lower() in low or name in low or (len(stem)>=3 and stem in words) else 0
            return max(b,500 if any(s.lower() in words for s in data[f][1]) else 0)
        B={f:boost(f) for f in files}; R1=refs(owners); R2=refs(full)
        cur=sorted(files,key=lambda f:(-B[f],-R1[f],order[f])); unc=sorted(files,key=lambda f:(-B[f],-R2[f],order[f]))
        tf={f:data[f][0]+collections.Counter(toks(f.replace("/"," ").replace("."," "))*3) for f in files}
        bs=bm25(toks(msg),files,tf); bm=rank(bs,order)
        ment=[f for f in cur if B[f]>0]
        fus=rrf([(bm,1),(ment,1)]); fr=sorted(files,key=lambda f:(-fus.get(f,0),order[f]))
        out={f:collections.Counter() for f in files}
        for s,fs in full.items():
            if len(fs)>2: continue
            for f in files:
                if s in data[f][2]:
                    for h in fs:
                        if h!=f: out[f][h]+=1
        seed={f:1/(i+1) for i,f in enumerate(fr[:10])}
        pr=ppr(files,out,seed); prr=rank(pr,order)
        hr=sorted(files,key=lambda f:(-hist[f],order[f]))[:50]
        cs=collections.Counter()
        for i,f in enumerate(fr[:3]):
            for h,k in co[f].items():
                if h in B and hist[f]: cs[h]+=k/(hist[f]+2)/(i+1)
        cr=[f for f,_ in cs.most_common(20)]
        M={"atual":cur,"atual_sem_teto":unc,"bm25":bm,"bm25+mencoes":fr,"+ppr":sorted(files,key=lambda f:-rrf([(fr,1),(prr,.5)])[f]) if False else None,
           "+historico":None,"+cochange":None}
        def mk(*rs):
            s=rrf(rs); return sorted(files,key=lambda f:(-s.get(f,0),order[f]))
        M["+ppr"]=mk((bm,1),(ment,1),(prr,.5)); M["+historico"]=mk((bm,1),(ment,1),(hr,.5)); M["+cochange"]=mk((bm,1),(ment,1),(cr,.5))
        G=set(gold)
        def isT(d): return d!="." and any("tests" in x.lower() or x.lower() in("test","__tests__") for x in d.split("/"))
        def vis(score,testlast=True):
            J=lambda d,f: f if d=="." else d+"/"+f
            ds=sorted(GG,key=lambda d:(isT(d),-max(score(J(d,f)) for f in GG[d]),d)); used=0; seen=set()
            for d in ds:
                x=len(d)+2+len(", ".join(GG[d]))+1
                if used+x>12000: break
                used+=x; seen|={J(d,f) for f in GG[d]}
            return seen
        def b2(f):
            name=f.rsplit("/",1)[-1].lower(); stem=name.rsplit(".",1)[0]
            return 1000 if name in low or (len(stem)>=3 and stem in words) else 0
        v1=vis(b2); fs_={f:1/(i+1) for i,f in enumerate(fr)}; v2=vis(lambda f:fs_.get(f,0))
        # mapa proposto: ate 4000 chars de top arquivos BM25 (caminho+simbolos), resto listagem
        VIS.append((TOT>=12000,len(G&v1)/len(G),len(G&v2)/len(G)))
        for k,r in M.items():
            pos=[i for i,f in enumerate(r) if f in G]
            res[k].append((pos[0]==0,pos[0]<5,len([x for x in pos if x<10])/len(G),1/(pos[0]+1),len([x for x in pos if x<20])/len(G)))
    if len(src)<=15:
        for f in src: hist[f]+=1
        for f in src:
            for h in src:
                if f!=h: co[f][h]+=1
print("commits",n,"files median",st.median(sizes),"min/max",min(sizes),max(sizes),"listagem>=12000:",over,"simbolos>300:",capped,"simbolos mediana",st.median(nsy),"max",max(nsy))
print("%-16s top1  hit@5 rec@10 MRR  rec@20"%"metodo")
for k,v in res.items(): print("%-16s"%k," ".join("%.3f"%(sum(x[i] for x in v)/len(v)) for i in range(5)))
rng=random.Random(1)
def ci(a,b,i):
    d=[x[i]-y[i] for x,y in zip(res[a],res[b])]; m=sorted(sum(rng.choice(d) for _ in d)/len(d) for _ in range(4000)); return "%.3f [%.3f, %.3f]"%(sum(d)/len(d),m[100],m[3899])
for a,b in [("bm25+mencoes","atual"),("atual_sem_teto","atual"),("+ppr","bm25+mencoes"),("+historico","bm25+mencoes"),("+cochange","bm25+mencoes")]:
    print(a,"-",b,"hit@5",ci(a,b,1),"rec@10",ci(a,b,2),"rec@20",ci(a,b,4))

for lab,sel in (("todos",VIS),("listagem>=12000",[v for v in VIS if v[0]])):
    print(lab,len(sel),"arquivos-alvo visiveis no mapa: atual %.3f; diretorios por bm25 %.3f"%(sum(v[1] for v in sel)/len(sel),sum(v[2] for v in sel)/len(sel)))
h=len(res["atual"])//2
for k in("atual","bm25","bm25+mencoes"):
    v=res[k][h:]; print("metade recente",k," ".join("%.3f"%(sum(x[i] for x in v)/len(v)) for i in range(5)))
