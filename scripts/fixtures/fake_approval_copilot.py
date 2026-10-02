#!/usr/bin/python3
"""Deterministic test client, not an agent or model. Only accepts this fixture's local MCP config."""
import ipaddress
import json
import os
import sys
import urllib.parse
import urllib.request

args = sys.argv[1:]
mode = json.loads(args[args.index('-p') + 1])['mode']
assert mode in ('manager', 'worker')
path = next(value.split('=@', 1)[1] for value in args if value.startswith('--additional-mcp-config=@'))
with open(path, encoding='utf-8') as stream:
    server = json.load(stream)['mcpServers']['switchboard']
address = urllib.parse.urlsplit(server['url'])
assert address.scheme == 'http' and ipaddress.ip_address(address.hostname).is_loopback
assert address.path == '/mcp' and not address.query and not address.fragment and not address.username
token = server['headers']['Authorization'][7:]
assert token.startswith('synthetic-only-')
assert not any(name in os.environ for name in ('GH_TOKEN', 'GITHUB_TOKEN', 'COPILOT_PROVIDER_API_KEY', 'COPILOT_PROVIDER_BEARER_TOKEN'))
assert os.environ['COPILOT_OFFLINE'] == 'true'
expected = {'switchboard_send', 'switchboard_read_inbox', 'switchboard_ack', 'switchboard_message_status', 'switchboard_session_info'}
if mode == 'manager':
    expected |= {'switchboard_management_scopes', 'switchboard_approval_requests', 'switchboard_decide_connection', 'switchboard_revoke_connection'}
assert set(server['tools']) == expected


def call(name, arguments):
    assert name in expected
    params = {'name': name, 'arguments': arguments, '_meta': {
        'io.modelcontextprotocol/protocolVersion': '2026-07-28',
        'io.modelcontextprotocol/clientCapabilities': {},
        'io.modelcontextprotocol/clientInfo': {'name': 'synthetic-approval-walkthrough', 'version': '1'}}}
    body = json.dumps({'jsonrpc': '2.0', 'id': 1, 'method': 'tools/call', 'params': params}).encode()
    request = urllib.request.Request(server['url'], data=body, headers={
        'Authorization': 'Bearer ' + token, 'Content-Type': 'application/json',
        'Accept': 'application/json, text/event-stream', 'MCP-Protocol-Version': '2026-07-28',
        'Mcp-Method': 'tools/call', 'Mcp-Name': name})
    # Never inherit a proxy or follow an unexpected redirect, even for synthetic data.
    class NoRedirect(urllib.request.HTTPRedirectHandler):
        def redirect_request(self, req, fp, code, msg, headers, newurl):
            return None
    with urllib.request.build_opener(urllib.request.ProxyHandler({}), NoRedirect()).open(request, timeout=5) as response:
        raw = response.read(131073)
        assert len(raw) <= 131072
        text = raw.decode()
        if response.headers.get_content_type() == 'text/event-stream':
            text = next(line[5:].strip() for line in text.splitlines() if line.startswith('data:'))
    result = json.loads(text)['result']
    assert not result.get('isError', False)
    return json.loads(result['content'][0]['text'])


if mode == 'manager':
    scopes = call('switchboard_management_scopes', {})
    assert len(scopes) == 1
    scope = scopes[0]['scope']['id']
    requests = call('switchboard_approval_requests', {'scope_id': scope})
    assert len(requests) == 1
    request = requests[0]
    decision = call('switchboard_decide_connection', {'scope_id': scope, 'request_id': request['id'],
        'fingerprint': request['fingerprint'], 'policy_revision': request['policyRevision'], 'approve': True})
    assert decision['state'] == 'approved'
    print('SYNTHETIC_MANAGER_APPROVED', flush=True)
else:
    info = call('switchboard_session_info', {})
    assert len(info['recipients']) == 1
    call('switchboard_send', {'recipient': info['recipients'][0]['id'], 'dedupe_key': 'synthetic-approved-work',
        'body': 'Synthetic approved worker message', 'ttl_seconds': 600})
    print('SYNTHETIC_WORKER_SENT', flush=True)
