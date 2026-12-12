import json, re, sys
T, V, M, SEED, PAR, D, LTO = sys.argv[1:]
send = open(f'runs/send-{T}.out').read(); ver = open(f'runs/verify-{T}.out').read()
st = json.load(open(f'runs/stats-{T}.json')); m = st['metrics']
rate = re.search(r'in ([\d.,]+) s, (\d+)/s', send)
codes = dict(re.findall(r'([\w.\-()]+):(\d+)', re.search(r'answers by code: (.*)', ver).group(1)))
lat = re.search(r'p50=(\d+) p95=(\d+) p99=(\d+) max=(\d+)', ver)
summ = 'OK' if 'OK' in re.search(r'SUM.*', ver).group(0) else 'MISMATCH'
retried = int(sum(v for k, v in m.items() if k.startswith('koto.conflicts') and 'retried' in k))
gaveup_m = int(sum(v for k, v in m.items() if k.startswith('koto.conflicts') and 'gave-up' in k))
ok = codes.get('(success)', '0'); gave = codes.get('general.aggregate.conflict', '0')
dup = re.search(r'debit dupes=(\d+) credit dupes=(\d+) debit w/o credit=(\d+) credit w/o debit=(\d+)', ver).groups()
other = {k: v for k, v in codes.items() if k not in ('(success)', 'general.aggregate.conflict', 'points.account.frozen', 'points.account.not-enough-points')}
print('\t'.join(map(str, [V, M, SEED, PAR, ok, gave, retried, D, LTO, rate.group(2), rate.group(1), *lat.groups(), summ, ','.join(dup), json.dumps(st['attemptsHistogram'], separators=(',', ':')), json.dumps(other) if other else ''])))
