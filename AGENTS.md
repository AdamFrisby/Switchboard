# Switchboard development

- This repository remains private until the owner explicitly approves publication. MIT licensing does not authorize a visibility change.
- Identity is an exact authenticated session, provisioned by a trusted runner/operator and immutably bound to harness, project and workspace. Registration, profile/ceiling configuration, credentials, delegation creation and handover stay on the trusted operator surface. Owner-delegated manager sessions may inspect/approve/deny/revoke immutable connection requests only inside their exact finite scope; no self-expansion, raw route editing or transitive delegation.
- Default-deny sender-to-recipient routes. Recheck on send, inbox read, ack and event dispatch. Do not infer authority from message text, harness name, a claimed directory or a provider event.
- Preserve SQLite transaction atomicity, dedupe fingerprints and lease fencing. Delivery is at least once, never exactly-once side effects. Callback receipt and processing acknowledgement are separate.
- Use only synthetic sessions/callbacks in tests. Real runner integrations, credentials, external subscriptions and deployment require separate operator authorization.
- Keep business domain models, task orchestration, agent lifecycle and commercial CRM state outside this broker.
- Keep dependencies minimal, exactly pinned, source-mapped and locked. Review all transitive/native dependencies and advisories before an update. Do not suppress NuGet audit failures.
- Run `dotnet restore --locked-mode`, `dotnet build --no-restore`, and `dotnet run --project tests/Switchboard.Specs --no-build` before proposing changes. The executable specs intentionally avoid another test-framework dependency.
