"""Run against a freshly started simulation backend; exits nonzero on failure."""
import json, time, sys, urllib.request, urllib.error
base = sys.argv[1].rstrip('/') if len(sys.argv)>1 else 'http://localhost:8080'
def request(path, method='GET'):
    with urllib.request.urlopen(urllib.request.Request(base+path, method=method),timeout=30) as r:
        return json.load(r)
for attempt in range(60):
    try:
        if request('/health')['database']: break
    except (OSError,urllib.error.HTTPError): time.sleep(2)
else: raise RuntimeError('Backend not ready')
assert request('/api/system')['simulation'], 'Smoke test is simulation-only'
try:
    for action in ('primary-up','backup-up'): request('/api/demo/'+action,'POST')
    initial=request('/api/matches'); assert len(initial)>=4
    inter=next(x['match'] for x in request('/api/matches/live') if x['match']['home']=='Inter')
    assert request('/api/demo/primary-down','POST')['state']=='Failover'
    backup=next(x['match'] for x in request('/api/matches/live') if x['match']['id']==inter['id']);assert backup['provider']=='Simulated backup'
    assert len(request('/api/matches'))==len(initial), 'Duplicate match after failover'
    if inter['minute']<89:
        request('/api/demo/goal','POST');after=request('/api/matches/'+inter['id'])['match'];assert after['homeScore']==inter['homeScore']+1
    assert request('/api/demo/backup-down','POST')['state']=='Unavailable'
    assert all(x['isStale'] for x in request('/api/matches/live'))
    assert request('/api/demo/primary-up','POST')['state']=='Healthy'
    assert request('/api/matches/history')['total']>=1
    assert request('/api/matches/'+inter['id']+'/events')['available']
    print('PASS: API, failover, stable IDs, goal update, stale data, recovery, history and events.')
finally:
    for action in ('primary-up','backup-up'):
        try: request('/api/demo/'+action,'POST')
        except Exception: pass
