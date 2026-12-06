"""Canonical endpoint matching and executed business evidence; never infer execution from test source."""
import json, re
from pathlib import Path

def canonical(value):
    operation=re.search(r' \[operation=([^]]+)\]$',value)
    if operation:
        value=re.sub(r'\{operation[^}]*\}',operation[1],value[:operation.start()])
    return re.sub(r'\{[^}]+\}','{id}',value).lower()

def evidence(directory):
    rows=[]
    for path in (Path(directory)/'business-cases').glob('*.json'):
        rows.append(json.loads(path.read_text(encoding='utf-8-sig')))
    return rows

if __name__=='__main__':
    import sys
    directory=Path(sys.argv[1]); inventory=json.loads(Path(sys.argv[2]).read_text(encoding='utf-8-sig'))
    rows=evidence(directory)
    covered={canonical(x['endpoint']) for x in rows if x['dimension']=='validBusiness'}
    missing=[x['Id'] for x in inventory if canonical(x['Id']) not in covered]
    print(f'Executed evidence: {len(rows)} assertions. Valid endpoint scenarios: {len(inventory)-len(missing)}/{len(inventory)} (includes FAIL).')
    print('\n'.join(missing))
