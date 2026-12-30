"""Measure the guest after running verify.sh."""
from pathlib import Path
from statistics import median
import csv, os, re, subprocess, sys
here=Path(__file__).resolve().parent
if len(sys.argv) == 3:
    runner, guest = map(Path,sys.argv[1:])
else:
    runner, guest = here/'work/runner/ForkLab.dll', here/'work/cost-O2-default.dll'
sizes=[8,64,256,512]
rows=[]
for batch, order in enumerate([sizes,sizes[::-1],[64,512,8,256]],1):
    for size in order:
        env={**os.environ, 'FORKLAB_TIMING':'1', 'FORKLAB_MIB':str(size)}
        run=subprocess.run(['dotnet',str(runner),'run',str(guest),'token'],
                           capture_output=True, text=True, env=env, timeout=60)
        if run.returncode or run.stdout.strip()!='rounds=9 data=51':
            raise ValueError(run.stderr[-1200:])
        copies=re.findall(r'bytes=(\d+) snapshot_ms=([0-9.]+)',run.stderr)
        totals=re.findall(r'elapsed_ms=([0-9.]+)',run.stderr)
        assert len(copies)==len(totals)==9
        for n,((length,copy),total) in enumerate(zip(copies,totals),1):
            assert int(length)==size*1024**2
            rows.append((batch,size,n,n>2,float(copy),float(total)))
        print('finished',batch,size,'MiB',flush=True)
with open(here/'work/timings.csv','w',newline='') as out:
    wr=csv.writer(out)
    wr.writerow(['batch','MiB','iteration','included','allocate_copy_ms','through_wait_ms'])
    wr.writerows(rows)
for size in sizes:
    sample=[r for r in rows if r[1]==size and r[3]]
    print(size,len(sample),*[f'{median(x):.2f} ({min(x):.2f}-{max(x):.2f})'
          for x in ([r[4] for r in sample],[r[5] for r in sample])])
