import csv, statistics as st, sys
rows=list(csv.DictReader(open('results.tsv'),delimiter='\t'))
from collections import defaultdict
g=defaultdict(list)
for r in rows: g[(r['parallel'],r['variant'],r['maxAttempts'])].append(r)
order={'base':0,'lt50':1,'lt200':2,'lt500':3,'lock':4}
print("| параллельно | вариант | maxAttempts | прогонов | сдались 409, % (мин–макс) | повторов | дедлоков | 55P03 | пер./с | p50 | p95 | p99 мс | сумма |")
print("|---|---|---|---|---|---|---|---|---|---|---|---|---|")
for k in sorted(g,key=lambda k:(-int(k[0]),order[k[1]],int(k[2]))):
    rs=g[k]; f=lambda c: [float(r[c]) for r in rs]
    gp=[x/20 for x in f('gaveup')]
    med=lambda c: st.median(f(c))
    print(f"| {k[0]} | {k[1]} | {k[2]} | {len(rs)} | {st.mean(gp):.1f} ({min(gp):.1f}–{max(gp):.1f}) | {med('retried'):.0f} | {med('deadlocks'):.0f} | {med('locktimeouts'):.0f} | {med('per_s'):.0f} | {med('p50'):.0f} | {med('p95'):.0f} | {med('p99'):.0f} | {'OK' if all(r['sum']=='OK' for r in rs) else 'MISMATCH'} |")
