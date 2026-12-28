"""Exercise an isolated writer upgrade and rollback. Supply two built Ledger assemblies and an empty scratch child."""
import datetime
import json
from pathlib import Path
import secrets
import socket
import subprocess
import sys
import time
import urllib.error
import urllib.request


def exercise(previous, candidate, root, size=5):
    if not previous.is_file() or not candidate.is_file():
        raise ValueError("Both assemblies must exist.")
    root.mkdir(mode=0o700, exist_ok=False)
    read, write, user = (secrets.token_hex(24) for _ in range(3))
    machines = {f"node-{i}": secrets.token_hex(24) for i in range(size)}
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        url = f"http://127.0.0.1:{sock.getsockname()[1]}"
        port = sock.getsockname()[1]
    command = "/api/coordination/v1/"
    config = root / "service.json"
    enrollment = root / "coordination.json"
    client = root / "client.json"
    client.write_text(json.dumps(dict(endpoint=url, token=user)))
    enrollment.write_text(json.dumps(dict(
        initialPolicy=dict(revision=1, machines=[
            dict(id=m, agentSlots=1, buildSlots=1, cpuUnits=4, memoryMiB=4096,
                 capabilities=["test"], allowedCreateProviders=["codex", "claude"]) for m in machines]),
        principals=[dict(id="sessions", role="client", token=user, projects=["sample"], machineId="source")] +
                   [dict(id="host-" + m, role="host", token=t, projects=["sample"], machineId=m)
                    for m, t in machines.items()])))
    config.write_text(json.dumps(dict(port=port, github=False, dataDirectory=str(root / "state"),
        expectedReporters={m: ["report-" + m] for m in machines}, readToken=read, writeToken=write,
        coordinationConfigPath=str(enrollment))))
    http = urllib.request.build_opener(urllib.request.ProxyHandler({}))

    def call(path, token, body=None, build=None):
        headers = {"Authorization": "Bearer " + token, "Content-Type": "application/json"}
        if build:
            headers["X-Ledger-Build"] = build
        request = urllib.request.Request(url + path, data=json.dumps(body).encode() if body else None, headers=headers)
        try:
            with http.open(request, timeout=4) as response:
                return json.load(response)
        except urllib.error.HTTPError as error:
            raise RuntimeError(f"{path} returned {error.code}") from error

    ask = dict(id="fixture", task="Test placement", project="sample", branch="main", commit="a" * 40,
               returnProvider="claude", returnSessionId="fixture-thread", machineId="node-0",
               provider="claude", model="opus", effort="medium")
    order = None
    for phase, binary in enumerate([previous, candidate, previous, candidate]):
        with (root / f"writer-{phase}.log").open("w") as log:
            process = subprocess.Popen(["dotnet", str(binary), "serve", "--config", str(config)],
                                       cwd=root, stdout=log, stderr=log)
            try:
                for _ in range(100):
                    if process.poll() is not None:
                        raise RuntimeError(f"Writer exited during phase {phase}")
                    try:
                        health = call("/api/ledger/v1/health", read)
                        break
                    except urllib.error.URLError:
                        time.sleep(.15)
                else:
                    raise RuntimeError("Writer start timeout")
                assert health["status"] == "ok"
                build = "1.0+" + ("b" * 40) + "/10.0.1/linux-arm64"
                for index, (machine, token) in enumerate(machines.items()):
                    now = datetime.datetime.now(datetime.timezone.utc).isoformat()
                    host = dict(machineId=machine, bootId="boot", observedAtUtc=now, capabilities=["test"],
                                creatableProviders=["codex"], providerBlocks=dict(claude="signed-out"))
                    if phase % 2:
                        # Keep a warning active across rollback to a writer with strict projection validation.
                        host["driveNotResponding"] = index == 0
                    ack = call(command + "hosts", token, host, build if index else None)
                    assert ack["acknowledged"] and ack["acceptsProviderBlocks"]
                    call("/api/ledger/v1/reporters/health", write, dict(machineId=machine, reporterId="report-" + machine,
                         sourceVersion="1", observedAtUtc=now, coverage=[]), build)
                    if phase % 2:
                        assert ack["acceptsDriveStatus"]
                        status = call("/api/ledger/v1/machine-status/" + machine, read)
                        assert status.get("driveNotResponding", False) == (index == 0)
                work = call(command + ("ask/recover" if phase % 2 else "ask"), user, ask)
                assert work["state"] == "queued" and work["blocker"]["code"] == "provider-signed-out"
                if order is None:
                    order = work["order"]
                assert order == work["order"]
                if phase % 2:
                    view = json.loads(subprocess.check_output(["dotnet", str(binary), "doctor", "--config",
                                                               str(client), "--project", "sample"], cwd=root))
                    assert len(view["machines"]) == size and len(view["diagnosis"]["requests"]) == 1
                    assert all(m["agent"] == "healthy" and m["reporter"] == "healthy" for m in view["machines"])
                    assert all(m["reporterBuild"]["commit"] == "b" * 40 for m in view["machines"])
                    assert not view["machines"][0].get("agentBuild")
                    assert view["machines"][1]["agentBuild"]["commit"] == "b" * 40
                print("Writer", phase, health.get("commit"), "retained request", order, flush=True)
            finally:
                process.terminate()
                process.wait(timeout=10)
        try:
            call("/api/ledger/v1/health", read)
        except urllib.error.URLError:
            continue
        raise RuntimeError("Writer still answering after stop")


if __name__ == "__main__":
    if len(sys.argv) != 4 or not __debug__:
        sys.exit("Run with Python assertions enabled and pass previous.dll candidate.dll new-scratch-directory")
    exercise(*(Path(arg).resolve() for arg in sys.argv[1:]))
