"""Fail full runs on missing executed scenarios; failed product assertions remain visible.

This gate measures reviewed endpoint scenarios, not all input combinations or code branches.
N/A decisions are checked in per endpoint. New routes cannot inherit a silent exemption.
"""
import json, sys
from pathlib import Path
from business_coverage import canonical, evidence

directory = Path(sys.argv[1])
policy = json.loads((Path(__file__).parent/'endpoint-obligations.json').read_text(encoding='utf-8'))
inventory = json.loads((directory/'endpoints.json').read_text(encoding='utf-8-sig'))
if not inventory:
    raise SystemExit('Runtime inventory is empty; coverage cannot pass.')
auth = json.loads((directory/'security-results.json').read_text(encoding='utf-8-sig'))
business = evidence(directory)
rows=[]

def status(cases):
    return 'MISSING' if not cases else 'PASS' if all(x['passed'] for x in cases) else 'FAIL'

for endpoint in inventory:
    eid=canonical(endpoint['Id']); review=policy.get(eid)
    cases=[x for x in business if canonical(x['endpoint'])==eid]
    valid=[x for x in cases if x['dimension']=='validBusiness']
    semantic=[x for x in cases if x['dimension'] in ('invalidBusiness','replay')]
    contract=[x for x in cases if x['dimension']=='invalidContract']
    owner=[x for x in cases if x['dimension']=='ownership']
    security=[x for x in auth if canonical(x['endpoint'])==eid]
    required_modes={'anonymous'} if endpoint['Protected'] else set()
    if endpoint['Protected'] and endpoint['Roles'] and 'USER' not in [x.upper() for x in endpoint['Roles']]:
        required_modes.add('wrong-role')
    missing_modes=required_modes-{x['caseId'] for x in security}
    obligations={'valid':status(valid), 'negative':status(semantic+owner),
                 'auth':status(security) if endpoint['Protected'] else 'N/A',
                 'ownership':status(owner) if review and review['ownership']=='required' else 'N/A'}
    if missing_modes: obligations['auth']='MISSING'
    reasons={}
    if not review:
        obligations['policy']='MISSING'
    elif obligations['negative']=='MISSING' and review.get('negativeNa'):
        obligations['negative']='N/A'; reasons['negative']=review['negativeNa']
    if review and review['ownership']!='required': reasons['ownership']=review['ownership']
    rows.append({'endpoint':endpoint['Id'], **obligations, 'naReasons':reasons, 'missingAuthModes':sorted(missing_modes),
                 'invalidBusinessAssertions':len(semantic),'invalidContractAssertions':len(contract),
                 'ownershipAssertions':len(owner), 'validAssertions':len(valid)})

missing=[{'endpoint':r['endpoint'],'dimension':k} for r in rows for k,v in r.items() if v=='MISSING']
result={'definition':'Executed endpoint scenario coverage; FAIL is exercised but fails functional tests. Not exhaustive business branches, code coverage or live-provider certification.',
        'endpoints':len(rows),'missing':missing,'complete':not missing,
        'counts':{d:{s:sum(r.get(d)==s for r in rows) for s in ('PASS','FAIL','MISSING','N/A')} for d in ('valid','negative','auth','ownership')},'matrix':rows}
(directory/'coverage-gate.json').write_text(json.dumps(result,ensure_ascii=False,indent=2),encoding='utf-8')
lines=['# Executed endpoint coverage','',result['definition'],'',f"Endpoints: {len(rows)}. Missing obligations: {len(missing)}.",'','| Endpoint | Valid | Negative | Auth | Ownership | Business negative assertions | Contract negative assertions | N/A reason |','| --- | --- | --- | --- | --- | ---: | ---: | --- |']
for r in rows:
    reason='; '.join(f'{k}: {v}' for k,v in r['naReasons'].items()).replace('|','/')
    lines.append(f"| `{r['endpoint']}` | {r['valid']} | {r['negative']} | {r['auth']} | {r['ownership']} | {r['invalidBusinessAssertions']} | {r['invalidContractAssertions']} | {reason} |")
(directory/'COVERAGE.md').write_text('\n'.join(lines)+'\n',encoding='utf-8')
print(json.dumps({k:v for k,v in result.items() if k!='matrix'},ensure_ascii=False))
sys.exit(1 if missing else 0)
