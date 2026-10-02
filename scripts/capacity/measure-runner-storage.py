#!/usr/bin/env python3
"""Measure storage geometry for synthetic receipt shapes, never launch or grant authority.
These files are samples only: they are not valid/adoptable runner state or launch receipts.
"""
import hashlib, json, os, pathlib, uuid
root = pathlib.Path(__file__).resolve().parents[2]
output = root / 'artifacts' / ('runner-storage-' + uuid.uuid4().hex)
output.mkdir(mode=0o700, parents=True)
session = {'id':'12345678-1234-1234-1234-123456789abc','harness':'copilot-native',
           'project':'synthetic-project','workspace':'/synthetic/project/workspace','expiresAt':1893459600,'status':'active'}
def encoded(value): return json.dumps(value, ensure_ascii=False, separators=(',',':')).encode()
logical=allocated=0
for n in range(256):
    request='synthetic-request-'+str(n)
    directory=output/hashlib.sha256(request.encode()).hexdigest(); directory.mkdir(mode=0o700)
    files={
      'sample-intent.json':{'version':1,'configurationSha256':'A'*64,'requestId':request,'sender':session,
                            'recipients':[session|{'id':'87654321-4321-4321-4321-abcdef123456'}],
                            'expiresAt':1893459600,'policyRevision':100},
      'sample-proof.json':{'version':1,'intentSha256':'B'*64,'fingerprint':'C'*64},
      'sample-launch.json':{'version':1,'intentSha256':'B'*64,'fingerprint':'C'*64,'admittedAt':1893456000},
      'sample-outcome.json':{'version':1,'exitCode':0,'state':'completed'}}
    for name,value in files.items():
        data=encoded(value); path=directory/name
        fd=os.open(path,os.O_CREAT|os.O_EXCL|os.O_WRONLY,0o600)
        with os.fdopen(fd,'wb') as f:f.write(data);f.flush();os.fsync(f.fileno())
        st=path.stat(); logical+=st.st_size;allocated+=st.st_blocks*512
    allocated+=directory.stat().st_blocks*512
per_logical=logical/256;per_allocated=allocated/256
long_intent=files['sample-intent.json']|{'recipients':[session|{'id':str(i),'workspace':'/'+'w'*4095} for i in range(32)]}
report={'syntheticStorageShapesOnly':True,'filesAreValidRunnerState':False,'sampleReceipts':256,
        'filesPerCompletedReceipt':4,'logicalBytes':logical,'allocatedBytesIncludingReceiptDirectories':allocated,
        'inodesIncludingReceiptDirectories':1280,'bytesPerReceipt':per_logical,'allocatedBytesPerReceipt':per_allocated,
        'long32RecipientIntentBytes':len(encoded(long_intent)),'recordByteCeiling':65536,
        'projections':[],'limits':'Filesystem-dependent projection; excludes config, parent directories, logs, backups and filesystem metadata outside st_blocks. Missing/unknown launch receipts are never removed.'}
for receipts_per_worker in (1,2):
    receipts=70*24*30*receipts_per_worker
    report['projections'].append({'receiptsPerWorkerHour':receipts_per_worker,'totalReceipts30Days':receipts,
      'logicalBytesProjected':round(receipts*per_logical),'allocatedBytesProjected':round(receipts*per_allocated),
      'inodesProjected':receipts*5,'singleRoot65536CapDays':65536/(70*receipts_per_worker*24),
      'evenlyDistributed15RootsMaximumReceipts':(receipts+14)//15})
(output/'results.json').write_text(json.dumps(report,indent=2)+'\n')
print(json.dumps(report,indent=2));print('RESULT '+str(output))
