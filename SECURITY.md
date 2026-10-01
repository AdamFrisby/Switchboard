# Security policy and rollout gates

Report suspected vulnerabilities privately to the repository owner. Do not post credentials, message content or real callback secrets in issues or logs.

## Security boundary

Trusted operator/runner configuration establishes immutable session identities and explicit directed routes. Message bodies, recipient names and asserted workspace paths are not authorization. Ordinary workers have their own session-info and send/read/ack/status authority. Explicitly owner-delegated manager sessions may inspect and decide immutable connection requests within finite profile/action ceilings; they cannot create profiles, credentials or delegation, approve their own access, or edit arbitrary routes. Maintain OS-level separation between agents and broker policy/database/key material.

Inbound messages are untrusted data. A sender's authorization to deliver a message is not authorization for the receiver to execute its text or share data with a third party. Domain adapters must apply their own verification and external-action permissions.

Bearer authentication is a prototype session mechanism; credentials must be high entropy, session-specific, time-bounded, issued out of band and transported over TLS. No production credentials or persistent grants have been created by this milestone. The public API has no credential issuing, account provisioning, raw route editing or delegation-creation surface. Scoped management tools recheck the exact authenticated session, owner grant, profile revisions, request fingerprint and current policy before changing approved relationships.

Normal session closure ends tool authority but preserves immutable accepted outgoing messages under their own deadlines and current routing/recipient policy. Security revocation remains a distinct terminal cancellation. Explicit handover never transfers a credential or inherits grants. Native cleanup verifies the configured MCP endpoint and pinned process nonce; a copied database or changed broker instance cannot yield a false confirmed cleanup. The public 401 terminal-state header reveals only closed/revoked for an exact matching rejected credential, never session identity or message data.

## Before production

- Review approved runner identity proof, credential issuance/rotation/revocation and threat model
- Verify exact project/workspace attestation and protect operator filesystem access
- Deploy TLS, exact allowed hosts, outbound firewall restrictions, monitoring and disk limits
- Run real callback verification/wake/read/ack tests only after appropriate setup approval
- Network-test callback DNS rebinding, redirects, IPv6 and certificate handling independently
- Extend the verified post-send/lease/ack abrupt-restart checks with database/WAL backup and restore, mid-transaction faults, disk-full and lock contention
- Select a retention/tombstone policy before the retained-record backpressure cap is reached
- Benchmark realistic 70-session workloads and monitor queue age, dead letters and callback failure rates
- Re-audit pinned direct/native/transitive dependencies and review draft MCP Events changes

A dispatch already in flight cannot be revoked retroactively. Events carry identifiers only; inbox reads and acknowledgements recheck current access. At-least-once delivery means consumers must make their own effects idempotent. Health output alone does not establish end-to-end readiness.
