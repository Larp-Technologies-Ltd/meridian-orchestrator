"""Run on the Docker host. --live sends synthetic questions to paid providers."""
import argparse
import json
import subprocess
import urllib.request
import urllib.error

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("--live", action="store_true")
args = parser.parse_args()
base = "http://127.0.0.1:18082"
key = subprocess.check_output(["docker", "compose", "exec", "-T", "api",
                               "printenv", "Sites__tech"], text=True).strip()


def check(path, status, payload=None, auth=True):
    headers = {"Content-Type": "application/json"}
    if auth:
        headers["X-Agent-Key"] = key
    req = urllib.request.Request(base + path, headers=headers,
                                 data=json.dumps(payload).encode() if payload else None)
    try:
        response = urllib.request.urlopen(req, timeout=190)
    except urllib.error.HTTPError as error:
        response = error
    with response:
        print(path, response.status, flush=True)
        if response.status != status:
            raise RuntimeError(f"expected HTTP {status}")
        body = response.read()
        return json.loads(body) if body else None


check("/health", 200, auth=False)
check("/health/ready", 200, auth=False)
assert check("/api/agents/status", 200, auth=False)["status"] == "ready"
ask = "/api/orchestrator/ask"
check(ask, 401, {"site": "tech"}, False)
check(ask, 403, {"site": "law"})
check(ask, 400, {"site": "tech", "question": "test", "target": "unknown"})
if args.live:
    for target, question in [
        ("auto", "What is a CPU? Give a short technical definition."),
        ("hygiene", "Give one tip for keeping a password safe."),
        ("law", "What does Article 1 of the Constitution of Ukraine say?"),
    ]:
        result = check(ask, 200, dict(site="tech", target=target, question=question, country="UA"))
        assert result["agent"] == ("tech" if target == "auto" else target)
        assert result["result"]
        print("OK", result["agent"])
