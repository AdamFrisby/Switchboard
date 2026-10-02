#!/usr/bin/env python3
"""Arithmetic projection from recorded synthetic measurements; no authority or database writes."""
import argparse,json,pathlib,sqlite3
p=argparse.ArgumentParser();p.add_argument('--measurement',required=True);p.add_argument('--receipt-measurement',required=True);p.add_argument('--event-sample',required=True);p.add_argument('--output',required=True);a=p.parse_args()
r=json.loads(pathlib.Path(a.measurement).read_text());fleet=r['records'][-1]
receipts=json.loads(pathlib.Path(a.receipt_measurement).read_text())
with sqlite3.connect(pathlib.Path(a.event_sample).resolve().as_uri()+'?mode=ro',uri=True) as db:
    completion=db.execute("SELECT max(24+length(CAST(action||subject||detail AS BLOB))) FROM audit WHERE action='event.received'").fetchone()[0]
    subscription=db.execute("SELECT max(24+length(CAST(action||subject||detail AS BLOB))) FROM audit WHERE action='subscription.verified'").fetchone()[0]
if completion is None or subscription is None:raise SystemExit('Need actual synthetic completion/subscription audit samples')
hours=720;arrival_messages=70*4;arrival_requests=70*2
approval_rows=arrival_requests*169*8;inbox_rows=arrival_messages*193*4
subscriptions=arrival_messages*hours+15*8*30
base_audit=fleet['storage']['counters']['audit_bytes']['used']/fleet['completedHours']*hours
completion_audit=(arrival_requests*8+arrival_messages*4)*hours*completion
subscription_audit=subscriptions*subscription
projected_audit=base_audit+completion_audit+subscription_audit
result={'projectionOnly':True,'sourceMeasurements':{'fleet':a.measurement,'receipts':a.receipt_measurement,'auditSamples':a.event_sample},
 'scenario':{'hours':hours,'activeWorkers':70,'newWorkersPerHour':70,'requestsPerWorkerHour':2,'messagesPerWorkerHour':4,
             'approvalCallbacks':8,'inboxCallbacks':4,'deliveryAttemptsPerEvent':1,'managerRefresh':'daily with15 scopes and120 callbacks'},
 'retentionAssumption':'Explicit hourly whole-conversation pruning after original expiry plus7 days; all relevant participants terminal. No automatic permission or physical erasure.',
 'rows':{'messagesAccepted':arrival_messages*hours,'messagesRetainedUpper':arrival_messages*193,
         'requestsRetainedUpper':arrival_requests*169,'approvalOutboxRetained':approval_rows,'inboxOutboxRetained':inbox_rows,
         'outboxTotal':approval_rows+inbox_rows,'sessionTombstones':70*hours+30,'bindings':70*hours,'retainedSubscriptions':subscriptions},
 'logicalBytes':{'maxSize16KiBMessageBodies':arrival_messages*193*16384,
                 'observedNoCallbackAuditExtrapolated':round(base_audit),'completionAuditBytesPerObservedEvent':completion,
                 'subscriptionAuditBytesPerObservedSample':subscription,'callbackCompletionAuditProjected':completion_audit,
                 'subscriptionAuditProjected':subscription_audit,'combinedAuditProjected':round(projected_audit)},
 'findings':{'256MiBAuditAdmissionCapReachedAtProjectedDays':round(30*256*1024**2/projected_audit,2),
             'eightAttemptsPerEventWouldAddAuditBytes':completion_audit*7,
             'twoReceiptsPerWorkerHourFileAllocationProjected':receipts['projections'][1]['allocatedBytesProjected'],
             'auditReserveNoOpExhaustionResolved':False,'fullFanoutThirtyDaySimulationExecuted':False,
             'productionFleetPresetValidated':False}}
path=pathlib.Path(a.output)
with path.open('x') as f:json.dump(result,f,indent=2);f.write('\n')
print(json.dumps(result,indent=2))
