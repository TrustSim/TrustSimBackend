"""Report endpoint coverage honestly: transport/auth is not valid business coverage."""
import json, sys, html, re
import xml.etree.ElementTree as ET
from business_coverage import canonical, evidence
from pathlib import Path
p = Path(sys.argv[1])
def read(name, default):
    file=p/name
    return json.loads(file.read_text(encoding='utf-8-sig')) if file.exists() else default
def redact(message):
    message=re.sub(r'(?i)(password|pin|token|secret|signature)=\S+',r'\1=[REDACTED]',message)
    message=re.sub(r'https?://\S+\?(?:X-Amz|AWSAccessKeyId)\S+', '[SIGNED_URL_REDACTED]', message)
    return message[:4000]
findings=[]; totals={}; executed=[]
ns={'t':'http://microsoft.com/schemas/VisualStudio/TeamTest/2010'}
for trx in sorted(p.glob('*.trx')):
    root=ET.parse(trx).getroot(); results=root.findall('.//t:UnitTestResult',ns)
    executed.extend({'test':x.get('testName'),'outcome':x.get('outcome')} for x in results)
    totals[trx.name]={key:sum(x.get('outcome')==key for x in results) for key in ('Passed','Failed','NotExecuted')}
    summary=root.find('t:ResultSummary',ns)
    totals[trx.name]['runOutcome']=summary.get('outcome') if summary is not None else 'UNKNOWN'
    for result in results:
        if result.get('outcome')!='Failed': continue
        node=result.find('t:Output/t:ErrorInfo/t:Message',ns)
        findings.append({'test':result.get('testName'),'suite':trx.name,'status':'FAIL','message':redact(node.text or '') if node is not None else ''})
inventory=read('endpoints.json',[]); auth=read('security-results.json',[]); invalid=read('invalid-results.json',[])
business=evidence(p)
def normalize(endpoint):
    return canonical(endpoint)
def cases(endpoint,dimension):
    entries=[]
    for row in business:
        if normalize(row['endpoint'])==normalize(endpoint) and row['dimension']==dimension:
            entries.append({'case':row['scenario'],'status':'PASS' if row['passed'] else 'FAIL', 'expected':row['expected'],'actual':row['actual'],'stateAssertion':row['stateAssertion'],'level':row['level'],'provider':row['provider']})
    return entries or 'MISSING'
coverage=[]
for endpoint in inventory:
    eid=endpoint['Id']
    security=[x for x in auth if x['endpoint']==eid]
    neg=[x for x in invalid if x['endpoint']==eid]
    coverage.append({'endpoint':eid,'controller':endpoint['Controller'],'auth':security or 'NOT_APPLICABLE_OR_NOT_RUN','invalidTransport':neg or 'NOT_APPLICABLE_OR_NOT_RUN',**{key:cases(eid,key) for key in ('validBusiness','invalidBusiness','invalidContract','ownership','replay')}})
(p/'coverage-matrix.json').write_text(json.dumps(coverage,ensure_ascii=False,indent=2),encoding='utf-8')
(p/'findings.json').write_text(json.dumps(findings,ensure_ascii=False,indent=2),encoding='utf-8')
lines=['# Backend API test report','',f'Runtime endpoint/method cases (including route operation variants): {len(inventory)}.',f'Authorization assertions: {len(auth)}. Invalid JSON assertions: {len(invalid)}.','', '| Suite | Passed | Failed | NotExecuted | Run outcome |','| --- | ---: | ---: | ---: | --- |']
for suite,counts in totals.items(): lines.append(f"| {suite} | {counts['Passed']} | {counts['Failed']} | {counts['NotExecuted']} | {counts['runOutcome']} |")
lines+=['','Aborted runs are incomplete: unreported tests are not passes or skips. Check Sequence.xml and runner logs for hangs.','Only executed BusinessCase assertions count toward endpoint scenario coverage. FAIL counts as exercised, never as a functional pass. Input contract validation remains separate from invalid business/state scenarios. See coverage-gate.json for missing obligations and reviewed N/A.','Fixture uses PostgreSQL/Redis and real HTTP/business/crypto code with isolated provider adapters and the supported offline AI engine. Live providers and production infrastructure are outside this run.','', '## Failures','']
for finding in findings: lines += [f"### {finding['test']}",'',finding['message'].replace('\r',''),'']
if not findings: lines+=['No failed assertions in the recorded suites. Missing/blocked coverage is not a pass.']
(p/'SUMMARY.md').write_text('\n'.join(lines),encoding='utf-8')
(p/'SUMMARY.html').write_text('<!doctype html><meta charset="utf-8"><title>API test report</title><pre>'+html.escape('\n'.join(lines))+'</pre>',encoding='utf-8')
print(json.dumps({'totals':totals,'endpoints':len(inventory),'authorizationAssertions':len(auth),'invalidAssertions':len(invalid),'failedTests':len(findings)},ensure_ascii=False))
