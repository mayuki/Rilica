import csv, os, statistics, subprocess
modes=['host','isolated','none','legacy','yes']
# Rotate the starting position and repeat in reverse order.
runs=2*len(modes)
rows=[]
env=dict(os.environ, DOTNET_TieredCompilation='0')
signature=None
for run in range(runs):
    order=modes[run%len(modes):] + modes[:run%len(modes)]
    for variant in (order if run<len(modes) else order[::-1]):
        command=(['dotnet',f'work/ordinary-{variant}.dll'] if variant in ('host','isolated') else
                 ['./lab','run',f'work/{variant}.dll'])
        text=subprocess.check_output(command,text=True,env=env,timeout=60)
        lines=[list(map(int,l.split())) for l in text.splitlines()]
        assert len(lines)==9
        for line in lines:
            if signature is None: signature=line[4:]
            assert line[4:]==signature
            rows.append([run,variant,*line])
with open('work/ordinary.csv','w') as out:
    w=csv.writer(out)
    w.writerow('run variant round leaf_ns hot_ns zlib_ns a b checksum'.split())
    w.writerows(rows)
for idx,label in enumerate(('leaf','hot','zlib'),3):
    for mode in modes:
        samples=[statistics.median(r[idx]/1e6 for r in rows if r[0]==i and r[1]==mode and r[2]>=2) for i in range(runs)]
        median=statistics.median(samples)
        if mode in ('host','none'): base=median
        print(label, mode, '%.3f ms (%+.1f%%)'%(median,100*(median/base-1)),[round(x,2) for x in samples])
