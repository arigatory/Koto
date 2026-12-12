#!/bin/bash
# Consistency of withdrawals between us and the partner.
cd "$(dirname "$0")"
ours=$(./q.sh 'select sum("Balance") from "Accounts"')
partner=$(DB=partner ./q.sh "select coalesce(sum(points) filter (where status='credited'),0) from credits")
echo "ours=$ours partner_credited=$partner total=$((ours+partner)) (expected 20000)"
echo "withdrawals by status: $(./q.sh 'select string_agg("Status"||'"'"'='"'"'||n, '"'"', '"'"') from (select "Status", count(*) n from "Withdrawals" group by 1) x')"
echo "partner rows: $(DB=partner ./q.sh "select string_agg(status||'='||n, ', ') from (select status, count(*) n from credits group by 1) x"); requests: $(DB=partner ./q.sh "select string_agg(kind||':'||answer||'='||n, ', ') from (select kind, answer, count(*) n from requests group by 1,2 order by 1,2) x")"
docker exec probe5-b-pg psql -U postgres -d partner -At -c "\copy (select key, status from credits) to stdout" > /tmp/p5b-partner.txt 2>/dev/null || true
docker exec probe5-b-pg psql -U postgres -d bonus -At -F'|' -c "select 'withdrawal-'||\"Id\", \"Status\" from \"Withdrawals\"" > logs/ours.txt
docker exec probe5-b-pg psql -U postgres -d partner -At -F'|' -c "select key, status from credits" > logs/theirs.txt
python3 - <<'PY'
ours=dict(l.strip().split('|') for l in open('logs/ours.txt') if l.strip())
theirs=dict(l.strip().split('|') for l in open('logs/theirs.txt') if l.strip())
bad=[]
for k,s in ours.items():
    t=theirs.get(k)
    if s=='Credited' and t!='credited': bad.append((k,s,t))
    if s=='Refused' and t=='credited': bad.append((k,s,t))
extra=[k for k in theirs if k.startswith('withdrawal-') and k not in ours]
print(f"mismatches={len(bad)} partner_keys_unknown_to_us={len(extra)} awaiting={sum(1 for s in ours.values() if s=='AwaitingPartner')}")
for b in bad[:10]: print('  ',b)
PY
echo "dead letters: $(./q.sh 'select string_agg(message_type||'"'"'='"'"'||n, '"'"', '"'"') from (select message_type, count(*) n from wolverine.wolverine_dead_letters group by 1) x')"
