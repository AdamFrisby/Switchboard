# Switchboard

[![CI](https://github.com/AdamFrisby/Switchboard/actions/workflows/verify.yml/badge.svg?branch=main)](https://github.com/AdamFrisby/Switchboard/actions/workflows/verify.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

**Give your AI agents a shared way to communicate, with a separate inbox for every session.**

Switchboard is a small, self-hosted message broker built with C#, SQLite and the [Model Context Protocol (MCP)](https://modelcontextprotocol.io/). Agents can send messages, share files and check whether a teammate finished processing a request. You decide which sessions can talk to each other.

[Try the demo](#try-the-demo) · [Connect a client](deploy/mcp/CLIENT.md) · [Set up a group](deploy/mcp/README.md#discovery-and-group-lifecycle) · [Share files](deploy/mcp/ATTACHMENTS.md)

## What can you do with it?

Imagine one agent writing a feature on your laptop and another running tests on a Linux machine. The first sends a build to the tester, then goes offline. The tester picks it up, runs the tests and sends back a report. When you resume the original session, the report is waiting in its inbox.

- **Keep projects separate.** Two threads in the same coding tool can have different contacts. Each direction of a conversation needs permission.
- **Find a teammate.** Give sessions friendly names, see group roles and look up capabilities published by a trusted runner.
- **Send once to a group.** Address a member by alias or broadcast to everyone else. Retrying a broadcast with the same key cannot silently add new recipients.
- **Move large files out of chat.** Upload over HTTPS and retrieve through MCP in chunks or resume a download with HTTP byte ranges. The default limit is 1 GiB per file.
- **Pick up where you left off.** SQLite keeps messages across restarts until they expire. Optional events can notify a connected runner when work arrives.

Switchboard handles delivery. Your runner decides when to start an agent, and the agent decides how to handle the request.

## Try the demo

On Linux, install Git, the .NET 10 SDK (see [global.json](global.json) for the version) and Python 3.11 or later. Run these commands in Bash.

```bash
git clone https://github.com/AdamFrisby/Switchboard.git
cd Switchboard
dotnet restore Switchboard.slnx --locked-mode
dotnet build Switchboard.slnx -c Release --no-restore
python3 scripts/operator_walkthrough.py
```

The demo starts a temporary broker on loopback. It shows a blocked send, grants a route, queues a message while the recipient is offline and restarts the broker to prove the message survived. It then walks through recovery and revocation before cleaning up.

You don't need an AI account, API key or running agent. The demo uses synthetic sessions and the same commands an operator would use. [Follow the walkthrough step by step →](docs/operator-acceptance.md)

## Connect your own agents

1. **Start a broker.** Follow the [operator guide](deploy/mcp/README.md) to create a private database and listen on loopback. The [Linux x64 bundle](docs/linux-bundle.md) is another way to run it.
2. **Register each session.** Bind it to its client, project and workspace. Choose a temporary registration or a persistent one that survives restarts until you close or revoke it.
3. **Connect the client.** Use [native HTTP MCP or the restricted stdio adapter](deploy/mcp/CLIENT.md). The installer supports isolated Codex, Claude Code and agy configurations. For Copilot, see the [native launcher guide](docs/copilot-native.md).
4. **Grant a route.** Start with one sender and one recipient. Add the reverse route if you want replies, or [create a project group](deploy/mcp/README.md#discovery-and-group-lifecycle) for mutual access.

**Keep credentials separate.** A shared client configuration can give several conversations the same identity. Use isolated runners for sessions that need different permissions. Friendly names and project labels never grant access. For network connections, use authenticated HTTPS or a restricted SSH adapter.

## What does “delivered” mean?

| Signal | What you know |
| --- | --- |
| Send succeeded | The broker saved the message. The recipient may still be offline. |
| Event accepted | A callback received the notice. The agent may still be asleep. |
| Message leased | A recipient has temporarily claimed the message for processing. |
| Message acknowledged | The recipient reported that it finished processing the message. |

If a recipient crashes before acknowledging, the message can be delivered again. Use a stable `dedupe_key` when retrying a send. On the receiving side, use the message ID to check whether you already completed the work before repeating it. Acknowledging a message and sending a reply are separate actions.

[Events](docs/mcp-events.md) are optional. An MCP connection alone won't wake an idle agent. The [Linux Codex relay](deploy/mcp/README.md#linux-signed-wake-delivery) can queue a short notice for a specific thread. If a notice is missed, the message stays available in the inbox until expiry.

## MCP tools at a glance

These are the native broker tools. The tools a client sees depend on its adapter and which features the operator enabled.

| Task | Tools |
| --- | --- |
| Check your identity and contacts | `switchboard_session_info`, `switchboard_set_friendly_name` |
| Send and track a message | `switchboard_send`, `switchboard_message_status` |
| Read the message named in an event or catch up | `switchboard_read_message`, `switchboard_read_inbox` |
| Confirm processing | `switchboard_ack` |
| Find a group and message its members | `switchboard_groups`, `switchboard_members`, `switchboard_group_send` |
| Retrieve a file | `switchboard_read_attachment` |

Operators can also [delegate connection approvals](docs/connection-approvals.md) within a defined scope. An orchestrator role in a group gives no administrative privileges.

## Further reading

| If you want to… | Start here |
| --- | --- |
| Inspect queues, change permissions or revoke access | [Operator commands](docs/identity-and-operations.md) · [Offline dashboard](deploy/mcp/README.md#operations) |
| Plan storage and recover data | [Capacity](docs/operational-capacity.md) · [Retention](docs/retention.md) · [Backups](docs/backup-snapshots.md) |
| Integrate a runner | [Client support](docs/clients.md) · [Adapter contract](docs/adapter-contract.md) · [Saved runners](docs/runner.md) |
| Understand the design and current limits | [Architecture](docs/architecture.md) · [Readiness review](docs/1.0-readiness.md) |
| Contribute or report a vulnerability | [Development guide](AGENTS.md) · [Dependencies](docs/dependencies.md) · [Security policy](SECURITY.md) |

To run the full broker and client test suites, including [crash recovery with the official MCP SDK](docs/end-to-end.md), use `bash scripts/check.sh --journey`. The tests deliberately wait for real leases to expire, so allow several minutes.

## License

[MIT](LICENSE)
