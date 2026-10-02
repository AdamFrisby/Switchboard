#!/usr/bin/env python3
"""Build an explicitly experimental source export; never edit production defaults."""
import argparse, hashlib, io, json, pathlib, re, shutil, subprocess, tarfile
ROOT = pathlib.Path(__file__).resolve().parents[1]
BASE = '25918eaa42939ed80fb9bcbeff0bdd965d93c3de'
parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('--output-name', default='capacity-prototype')
parser.add_argument('--without-message-indexes', action='store_true')
options = parser.parse_args()
if not re.fullmatch(r'capacity-prototype(?:-[a-z0-9]+)*', options.output_name):
    raise SystemExit('Choose a fresh capacity-prototype-* name under ignored artifacts')
OUT = ROOT / 'artifacts' / options.output_name
if OUT.exists():
    raise SystemExit('Refusing existing prototype directory; preserve prior evidence and choose a fresh reviewed run')
if shutil.disk_usage(ROOT).free < 8 * 1024**3:
    raise SystemExit('This experiment requires at least 8 GiB free before admission')
archive = subprocess.check_output(['git', 'archive', BASE], cwd=ROOT)
OUT.mkdir(parents=True)
with tarfile.open(fileobj=io.BytesIO(archive)) as bundle:
    bundle.extractall(OUT, filter='data')
changes = []
def replace(name, old, new, count=1):
    path = OUT / name
    data = path.read_text()
    if data.count(old) != count:
        raise SystemExit('Prototype patch baseline mismatch: ' + name)
    path.write_text(data.replace(old, new))
    changes.append(name)
replace('src/Switchboard/QueueStore.cs', '        migration.Commit();', '        InitializePrototypeCapacity(db, migration);\n        migration.Commit();')
replace('src/Switchboard/QueueStore.cs', 'Run(db, null, "PRAGMA synchronous=FULL;");', 'Run(db, null, "PRAGMA synchronous=FULL; PRAGMA max_page_count=524288;");')
for old, new in [('>= 10000', '>= 65536'), ('>= 256', '>= 16384'), ('>= 4096', '>= 32768')]:
    replace('src/Switchboard/ApprovalStore.cs', old, new)
replace('src/Switchboard/ApprovalStore.cs', 'const long maximum = 16 * 1024 * 1024;', 'const long maximum = 64 * 1024 * 1024;')
replace('src/Switchboard/ApprovalStore.cs', 'SELECT COALESCE(sum(length(CAST(body AS BLOB))),0) FROM (SELECT body FROM worker_profiles UNION ALL SELECT body FROM manager_scopes UNION ALL SELECT body FROM connection_requests)', "SELECT used FROM prototype_usage WHERE name='policy_bytes'")
replace('src/Switchboard/ApprovalEventStore.cs', '>= 65536', '>= 262144')
replace('src/Switchboard/ApprovalEventStore.cs', 'SELECT count(*) FROM outbox WHERE approval_request_id IS NOT NULL', "SELECT used FROM prototype_usage WHERE name='approval_events'")
replace('src/Switchboard/EventStore.cs', '>= 64)', '>= 256)')
replace('src/Switchboard/EventStore.cs', 'if (count >= 4)', 'if (count >= 128)')
replace('src/Switchboard/EventStore.cs', 'Maximum 64 retained', 'Experimental maximum 256 retained')
replace('src/Switchboard/EventStore.cs', 'Maximum four callbacks', 'Experimental maximum 128 callbacks')
# Reject a fifth inbox subscription before it can make sends impossible. Approval subscriptions
# have their separate per-request trigger during both enqueue and seeding/refresh.
replace('src/Switchboard/EventStore.cs', '        string? previous = null;', '''        if (scopeId is null && Scalar<long>(db, tx, "SELECT count(*) FROM subscriptions WHERE owner=$o AND event_name='inbox.message_available' AND active=1 AND expires_at>$now AND id<>$id", ("$o", owner), ("$now", Now), ("$id", id)) >= 4)
            throw new SwitchboardException("prototype_inbox_fanout", "Experimental inbox fan-out is limited to four");
        string? previous = null;''')
runner = OUT / 'src/Switchboard.Standalone/RunnerState.cs'
data = runner.read_text()
a = data.index('        string? after = null;', data.index('private ConnectionApproval? FindMatching'))
b = data.index('    private void SaveProof', a)
data = data[:a] + '''        var found = store.PrototypeFindConnectionRequest(intent.RequestId);
        if (found is null) return null;
        if (found.Sender != intent.Sender || found.SenderProfile != Configuration.Profile.Profile.Id || found.PolicyRevision != intent.PolicyRevision ||
            found.ExpiresAt != intent.ExpiresAt || !found.Recipients.OrderBy(x => x.Id, StringComparer.Ordinal).SequenceEqual(intent.Recipients.OrderBy(x => x.Id, StringComparer.Ordinal)))
            throw Error("runner_request_changed", "Existing request differs from the immutable saved preparation");
        return found;
    }
''' + data[b:]
data = data.replace('.Take(4096).Count() >= 4096', '.Take(65536).Count() >= 65536').replace('Runner retains4096', 'Experimental runner retains65536')
runner.write_text(data)
replace('tests/Switchboard.Standalone.Specs/Program.cs', 'var passed = 0;', '''if (args is ["--prototype-runner"])
{
    var prototypeChecks = 0;
    await RunnerCases.RunAsync((ok, label) => { if (!ok) throw new Exception(label); prototypeChecks++; Console.WriteLine("PASS " + label); });
    Console.WriteLine($"{prototypeChecks} prototype runner checks passed"); return;
}
var passed = 0;''')
replace('tests/Switchboard.Standalone.Specs/RunnerCases.cs', '            var f = new Fixture(root, "basic");', '''            var large = new Fixture(root, "large"); var largeRunner = large.Configure();
            var target = large.Prepare(largeRunner, "zz-target");
            for (var i = 0; i < 4300; i++)
                large.Store.RequestConnections(new("000-filler-" + i.ToString("D4"), target.Sender.Id,
                    target.Recipients.Select(x => x.Id).ToArray(), target.ExpiresAt, target.PolicyRevision));
            Check(largeRunner.Status("zz-target").Readiness is { Ready: false, BlockedBy: "pending" },
                "experimental exact reconciliation finds a saved request beyond4200 earlier rows");
            Check(large.Prepare(RunnerState.Open(large.State), "zz-target").Fingerprint == target.Fingerprint,
                "experimental exact preparation retry preserves its fingerprint at growing retained size");
            var f = new Fixture(root, "basic");''')
partial = (ROOT / 'scripts/capacity/PrototypeCapacity.cs').read_text()
if options.without_message_indexes:
    partial = '\n'.join(line for line in partial.split('\n') if not any(name in line for name in [
        'prototype_message_state_expiry', 'prototype_message_sender_time',
        'prototype_request_state_scope', 'prototype_managed_route_expiry']))
(OUT / 'src/Switchboard/PrototypeCapacity.cs').write_text(partial)
project = OUT / 'tests/Switchboard.CapacityPrototype'
project.mkdir()
shutil.copy2(OUT / 'tests/Switchboard.Specs/Switchboard.Specs.csproj', project / 'Switchboard.CapacityPrototype.csproj')
shutil.copy2(OUT / 'tests/Switchboard.Specs/packages.lock.json', project / 'packages.lock.json')
shutil.copy2(ROOT / 'scripts/capacity/Program.cs', project / 'Program.cs')
manifest = {'experimental': True, 'base': BASE, 'productionDefaultsChanged': False, 'messageIndexes': not options.without_message_indexes,
            'network': False, 'pageCapPerDatabase': 524288, 'requiredFreeBytes': 8*1024**3,
            'inputs': {str(p.relative_to(ROOT)): hashlib.sha256(p.read_bytes()).hexdigest()
                       for p in [pathlib.Path(__file__), *sorted((ROOT/'scripts/capacity').glob('*.cs'))]}}
(OUT / 'EXPERIMENT.json').write_text(json.dumps(manifest, indent=2)+'\n')
print(OUT)
