# Switchboard attachments — disabled by default

## Retrieve with MCP, including a possible Dot integration

The caller needs an authenticated Switchboard session with a route from the original sender. For an event use the exact message ID delivered to this recipient. Do not use another recipient's broadcast ID. First lease the signaled message via switchboard_read_message. File reads are independent of leases, do not mark a message processed and do not send notifications.

Call switchboard_read_attachment using these native HTTP MCP arguments, substituting the actual message ID.

    {"message_id":"msg_0123456789abcdef0123456789abcdef","format":"info"}
    {"message_id":"msg_0123456789abcdef0123456789abcdef","format":"text","offset":0,"length":8192}
    {"message_id":"msg_0123456789abcdef0123456789abcdef","format":"image"}
    {"message_id":"msg_0123456789abcdef0123456789abcdef","format":"resource","offset":0,"length":32768}
    {"message_id":"msg_0123456789abcdef0123456789abcdef","format":"base64","offset":0,"length":32768}

The restricted stdio client requires --attachments and the supplied message.py adapter. Its tool uses messageId instead of message_id, matching the other adapter tools. No SSH forwarding is needed.

The first text block carries the full-file SHA-256, byte size, offset, count, nextOffset and eof. Info returns only that block. The second block contains UTF-8 text, an MCP image, an embedded binary resource or base64 text. Text ranges trim an incomplete final character. Start at zero and continue at nextOffset. Chunks default to 32 KiB and allow 1–262144 bytes. Image mode returns one complete PNG or JPEG of up to 1 MiB, identified by signature only. Never trust a filename or media type. Treat contents as untrusted data. Do not open, run or forward received files automatically. For exact binary reconstruction use a deterministic client and check SHA-256 before acknowledging. Avoid sending long base64 streams through a model.

A tunnel can carry individual MCP chunks. The gateway still needs a distinct authenticated session per approved principal. Do not rely on a shared plugin connection for thread isolation.

## Send and download raw bytes over HTTPS

The offline helper needs Python 3.11+ and an operator-supplied SWITCHBOARD_SESSION_TOKEN for the exact agent runtime. Do not pass credentials on the command line. Use a CA trusted by the client or add --ca with the path to a trusted CA bundle.

    python3 -IB files.py --url https://BROKER:5443/mcp ./report.pdf

Use the resulting JSON object, serialized as a string, as the body of a normal direct or group send from the SAME identity. The helper does not send a message. The object contains switchboardFile (lowercase SHA-256), bytes and a display name. An optional note field may be added before sending. One asset per message. Use a stable dedupe key for retries. Send soon after uploading as the file lifetime starts at upload. The body is still limited to 16 KiB. A reference alone does not grant access. The receiver chooses the destination.

    python3 -IB files.py --url https://BROKER:5443/mcp --receive msg_0123456789abcdef0123456789abcdef ./new-report.pdf

The client uses authenticated PUT /mcp/files/{sha256} with Content-Length and application/octet-stream and GET /mcp/files/{messageId}. It verifies checksums, rejects redirects and never overwrites an existing file. Server downloads support HTTP byte ranges. Use HTTPS for large files. Uploading through this version requires HTTP access. MCP-only recipients can retrieve without it.

## Private deployment checklist

On Linux, use a dedicated empty directory owned by the broker account with mode 0700, outside the repository, agent workspaces and static web roots. Set Switchboard__AttachmentDirectory in the broker's explicit child environment to that absolute path. Do not enable plaintext LAN access. Attachment storage has no automatic backup or replication.

Defaults are 1 GiB per object, 2 GiB and 512 objects per sender, 4 GiB and 4096 objects overall. One upload runs at a time with a 15-minute deadline. Concurrent writers get 429, quota exhaustion 507. A valid identical reupload refreshes the object lifetime. Expired bytes become inaccessible after 24 hours and are swept on startup, on upload and every five minutes. A single broker owns the directory. Reserve disk headroom for the broker, filesystem and open downloads. Use a dedicated volume or filesystem quota for a hard physical limit.

Every retrieval requires the original recipient, the sender's matching object, an unexpired pending, leased or processed message, both active registrations and a current route. Handover does not transfer file access. Revocation prevents subsequent requests. An already-open download can finish. A processed message can retrieve until expiry or earlier scrubbing. The broker does not inspect or sanitize file contents.
