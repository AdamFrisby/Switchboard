#!/usr/bin/env python3
"""Actual native Copilot -p MCP proof; fake loopback provider and synthetic credentials only."""
import argparse
import json
import os
from pathlib import Path
import queue
import shlex
import signal
import subprocess
import sys
import threading
import time
import uuid

import copilot_guarded_probe as fixture_tools


def final_reply():
    base = {"id":"chatcmpl-native-final", "object":"chat.completion.chunk", "created":0, "model":fixture_tools.MODEL}
    chunks = [{**base,"choices":[{"index":0,"delta":{"role":"assistant","content":"Synthetic native MCP check complete."},"finish_reason":None}]},
              {**base,"choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}]
    return b"".join(b"data: " + fixture_tools.encoded(c) + b"\n\n" for c in chunks) + b"data: [DONE]\n\n"


class NativeChild:
    def __init__(self, command, environment, workspace, descriptor):
        self.process = subprocess.Popen(command, env=environment, cwd=workspace, stdin=subprocess.DEVNULL,
                                        stdout=subprocess.PIPE, stderr=subprocess.PIPE, pass_fds=(descriptor,))
        self.output = bytearray(); self.errors = bytearray()
        self.drains = []
        self.exceeded = False
        for stream, target in ((self.process.stdout,self.output),(self.process.stderr,self.errors)):
            def drain(stream=stream,target=target):
                while block := stream.read(8192):
                    if len(target)+len(block)>1048576:
                        self.exceeded=True
                        if self.process.poll() is None: self.process.kill()
                        return
                    target.extend(block)
            thread=threading.Thread(target=drain,daemon=True); thread.start(); self.drains.append(thread)
    def close(self):
        if self.process.poll() is None:
            self.process.terminate()
            try: self.process.wait(timeout=3)
            except subprocess.TimeoutExpired: self.process.kill(); self.process.wait(timeout=3)
        for thread in self.drains: thread.join(timeout=2)
        self.process.stdout.close(); self.process.stderr.close()


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--copilot",required=True)
    parser.add_argument("--dotnet",default="dotnet")
    parser.add_argument("--server-dll",default="src/Switchboard/bin/Release/net10.0/Switchboard.dll")
    args=parser.parse_args()
    fixture=fixture_tools.Fixture(args,time.monotonic()+55)
    result=None
    previous=signal.getsignal(signal.SIGTERM)
    previous_int=signal.getsignal(signal.SIGINT)
    def stop(*_): raise fixture_tools.Rejected("operator_interrupted")
    signal.signal(signal.SIGTERM,stop)
    def hard_stop():
        for process in [x.process for x in fixture.hosts]+[fixture.broker]:
            if process is not None:
                try: process.kill()
                except Exception: pass
        os._exit(124)
    watchdog=threading.Timer(65,hard_stop); watchdog.daemon=True; watchdog.start()
    read_fd=write_fd=None
    try:
        fixture.setup()
        bridge=fixture_tools.Bridge(); fixture.bridges.append(bridge)
        home=fixture.root/"native-home"; home.mkdir()
        hooks=home/"hooks"; hooks.mkdir()
        hook_log=fixture.root/"native-hooks.jsonl"
        hook=fixture.root/"native-hook.py"
        hook.write_text('import json,sys\np=json.load(sys.stdin)\nr={k:p.get(k) for k in ("sessionId","source","cwd","reason")}\nr["event"]=sys.argv[1]\nwith open(sys.argv[2],"a") as f:f.write(json.dumps(r)+"\\n")\nprint("{}")\n')
        (hooks/"observer.json").write_text(json.dumps({"version":1,"hooks":{e:[{"type":"command","bash":" ".join(shlex.quote(x) for x in [sys.executable,str(hook),e,str(hook_log)]),"timeoutSec":5}] for e in ("sessionStart","sessionEnd")}}))
        identity=str(uuid.uuid4())
        environment={"PATH":os.environ.get("PATH","/usr/bin:/bin"),"HOME":str(home),"COPILOT_HOME":str(home),"COPILOT_OFFLINE":"true",
                     "COPILOT_PROVIDER_BASE_URL":bridge.url,"COPILOT_PROVIDER_TYPE":"openai","COPILOT_PROVIDER_WIRE_API":"completions",
                     "COPILOT_MODEL":fixture_tools.MODEL,"COPILOT_PROVIDER_MAX_PROMPT_TOKENS":"32768","COPILOT_PROVIDER_MAX_OUTPUT_TOKENS":"128","NO_COLOR":"1"}
        config={"mcpServers":{"switchboard":{"type":"http","url":fixture.address+"/mcp","headers":{"Authorization":"Bearer "+fixture.token},"tools":[fixture_tools.TOOL]}}}
        payload=fixture_tools.encoded(config)
        fixture_tools.require(len(payload)<4096,"config_pipe_bound")
        read_fd,write_fd=os.pipe()
        descriptor_path=("/proc/self/fd/" if sys.platform.startswith("linux") else "/dev/fd/")+str(read_fd)
        command=[str(Path(args.copilot).resolve()),"--no-custom-instructions","--no-auto-update","--disable-builtin-mcps",
                 "--available-tools=switchboard/"+fixture_tools.TOOL,"--allow-tool=switchboard","--session-id="+identity,
                 "--additional-mcp-config=@"+descriptor_path,"--output-format=json","-p",fixture_tools.PROMPT]
        child=NativeChild(command,environment,fixture.workspace,read_fd); fixture.hosts.append(child)
        os.close(read_fd); read_fd=None
        os.write(write_fd,payload); os.close(write_fd); write_fd=None
        first=bridge.pending.get(timeout=fixture.remaining(15))
        tool=fixture_tools.discover_tool(fixture_tools.strict_json(first["raw"]))
        fixture_tools.Policy(tool).prepare(first["raw"],True)
        fixture_tools.complete(first,fixture_tools.fake_reply(tool))
        second=bridge.pending.get(timeout=fixture.remaining(10))
        fixture_tools.require(fixture_tools.tool_observed(second["raw"],fixture.workspace,tool),"native_mcp_identity_not_observed")
        fixture_tools.complete(second,final_reply())
        child.process.wait(timeout=fixture.remaining(10))
        child.close()
        fixture_tools.require(child.process.returncode==0 and not child.exceeded,"native_cli_failed")
        events=[json.loads(line) for line in hook_log.read_text().splitlines()]
        start=[e for e in events if e["event"]=="sessionStart"]
        end=[e for e in events if e["event"]=="sessionEnd"]
        fixture_tools.require(len(start)==len(end)==1 and start[0]["sessionId"]==end[0]["sessionId"]==identity and start[0]["source"]=="new" and start[0]["cwd"]==str(fixture.workspace),"native_lifecycle_mismatch")
        token=fixture.token.encode()
        fixture_tools.require(token not in child.output and token not in child.errors,"synthetic_credential_echoed")
        persisted=[]
        for file in home.rglob("*"):
            fixture_tools.require(not file.is_symlink(),"state_scan_symlink_unverifiable")
            if file.is_file():
                previous_bytes=b""
                with file.open("rb") as stream:
                    while block:=stream.read(65536):
                        combined=previous_bytes+block
                        if token in combined: persisted.append(str(file.relative_to(home))); break
                        previous_bytes=combined[-len(token):]
        fixture_tools.require(not persisted,"synthetic_credential_persisted_by_cli")
        fixture_tools.require(bridge.pending.empty(),"unexpected_additional_fake_request")
        result={"outcome":"native_prompt_mcp_verified","requestedSessionIdMatched":True,"freshSessionObserved":True,"boundSyntheticPrincipalObserved":True,
                "mcpConfigDelivery":"inherited_anonymous_pipe","credentialEchoedOrPersisted":False,"fakeProviderRequests":2,"externalModelCalls":0,"providerCredentialsLoaded":False}
    finally:
        signal.signal(signal.SIGTERM,signal.SIG_IGN)
        signal.signal(signal.SIGINT,signal.SIG_IGN)
        try:
            for descriptor in (read_fd,write_fd):
                if descriptor is not None:
                    try:os.close(descriptor)
                    except OSError:pass
            fixture.close()
        finally:
            watchdog.cancel();signal.signal(signal.SIGTERM,previous);signal.signal(signal.SIGINT,previous_int)
    fixture_tools.require(result is not None,"native_result_missing")
    result["ownedResourcesCleaned"]=True
    print(json.dumps(result))


if __name__=="__main__":
    try:main()
    except fixture_tools.Rejected as error:
        print(json.dumps({"outcome":"blocked","reason":str(error),"externalModelCalls":0}));raise SystemExit(1)
    except Exception as error:
        print(json.dumps({"outcome":"blocked","exceptionType":type(error).__name__,"externalModelCalls":0}));raise SystemExit(1)
