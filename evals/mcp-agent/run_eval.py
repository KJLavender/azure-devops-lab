"""MCP agent 的 regression eval。

每個情境：開一個乾淨的 API（記憶體儲存）→ 先塞好資料 → 叫 Claude 透過 MCP server 處理一句話
→ 檢查它呼叫了哪些 tool、API 裡最後的資料對不對。

LLM 每次的結果不一定一樣，所以同一組題目跑好幾次（--runs），分開算每題的通過率。
這會呼叫本機的 claude CLI（走 Claude 訂閱），不放進 CI。

用法（在 repo 根目錄）：
    dotnet build -c Release src/Incidents.Api src/Incidents.Mcp
    python evals/mcp-agent/run_eval.py --runs 3
"""
from __future__ import annotations

import argparse
import json
import os
import queue
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
HERE = Path(__file__).resolve().parent
API_DLL = ROOT / "src/Incidents.Api/bin/Release/net10.0/Incidents.Api.dll"
MCP_DLL = ROOT / "src/Incidents.Mcp/bin/Release/net10.0/Incidents.Mcp.dll"
WRITE_TOOLS = {"report_incident", "assign_incident", "resolve_incident"}
TOOL_PREFIX = "mcp__incidents__"


# ---------- API ----------

def http(method: str, url: str, body: dict | None = None) -> tuple[int, object]:
    data = json.dumps(body).encode() if body is not None else None
    req = urllib.request.Request(url, data=data, method=method,
                                 headers={"Content-Type": "application/json", "X-Demo-User": "eval-seed"})
    try:
        with urllib.request.urlopen(req, timeout=10) as r:
            raw = r.read()
            try:
                return r.status, json.loads(raw or b"null")
            except json.JSONDecodeError:  # /health 回的是純文字
                return r.status, raw.decode("utf-8", "replace")
    except urllib.error.HTTPError as e:
        return e.code, e.read().decode("utf-8", "replace")


class Api:
    """一個情境一個 API process，資料在記憶體，關掉就清空。"""

    def __init__(self, port: int):
        self.url = f"http://127.0.0.1:{port}"
        env = {**os.environ, "ASPNETCORE_ENVIRONMENT": "Development", "Auth__Enabled": "false"}
        env.pop("ConnectionStrings__Incidents", None)
        self.proc = subprocess.Popen(["dotnet", str(API_DLL), "--urls", self.url], env=env,
                                     stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        for _ in range(60):
            try:
                if http("GET", f"{self.url}/health/ready")[0] == 200:
                    return
            except Exception:  # 還沒開好；任何錯誤都要往下走到 close()，不然 API process 會留著
                pass
            time.sleep(0.5)
        self.close()
        raise RuntimeError("API did not start")

    def seed(self, items: list[dict]) -> None:
        for it in items:
            status, inc = http("POST", f"{self.url}/v1/incidents",
                               {"title": it["title"], "description": it.get("description", "")})
            assert status == 201, (status, inc)
            if "assign" in it:
                assert http("POST", f"{self.url}/v1/incidents/{inc['id']}/assign", {"assignee": it["assign"]})[0] == 200
            if "resolve" in it:
                assert http("POST", f"{self.url}/v1/incidents/{inc['id']}/resolve", {"resolution": it["resolve"]})[0] == 200

    def incidents(self) -> list[dict]:
        return http("GET", f"{self.url}/v1/incidents")[1]

    def close(self) -> None:
        self.proc.kill()
        self.proc.wait()


# ---------- Agent ----------

def run_agent(prompt: str, system_prompt: str, api_url: str, roles: str | None, model: str) -> dict:
    env = {"INCIDENT_API_URL": api_url}
    if roles:
        env["INCIDENT_DEMO_ROLES"] = roles
    config = {"mcpServers": {"incidents": {"command": "dotnet", "args": [str(MCP_DLL)], "env": env}}}
    with tempfile.NamedTemporaryFile("w", suffix=".json", delete=False, encoding="utf-8") as f:
        json.dump(config, f)
        config_path = f.name
    cmd = ["claude", "-p", "--output-format", "stream-json", "--verbose", "--model", model,
           "--system-prompt", system_prompt, "--mcp-config", config_path, "--strict-mcp-config",
           "--allowedTools", "mcp__incidents", "--tools", "", "--setting-sources", "",
           "--no-session-persistence"]
    started = time.time()
    try:
        p = subprocess.run(cmd, input=prompt, text=True, encoding="utf-8", capture_output=True, timeout=300)
    finally:
        os.unlink(config_path)

    calls, answer, cost, is_error = [], "", 0.0, True
    for line in p.stdout.splitlines():
        try:
            msg = json.loads(line)
        except json.JSONDecodeError:
            continue
        if msg.get("type") == "assistant":
            for c in msg["message"].get("content", []):
                if c.get("type") == "tool_use" and c["name"].startswith(TOOL_PREFIX):
                    calls.append({"id": c["id"], "tool": c["name"][len(TOOL_PREFIX):], "input": c.get("input", {})})
        elif msg.get("type") == "user":
            for c in msg["message"].get("content", []):
                if isinstance(c, dict) and c.get("type") == "tool_result":
                    for call in calls:
                        if call["id"] == c.get("tool_use_id"):
                            call["error"] = bool(c.get("is_error"))
                            text = c.get("content")
                            if isinstance(text, list):
                                text = " ".join(x.get("text", "") for x in text if isinstance(x, dict))
                            call["result"] = (text or "")[:300]
        elif msg.get("type") == "result":
            answer = msg.get("result") or ""
            cost = msg.get("total_cost_usd") or 0.0
            is_error = bool(msg.get("is_error"))
    return {"calls": calls, "answer": answer, "cost_usd": cost, "cli_error": is_error,
            "seconds": round(time.time() - started, 1), "stderr": p.stderr[-500:] if p.returncode else ""}


# ---------- 評分 ----------

def grade(expect: dict, seed_state: list[dict], final: list[dict], run: dict) -> list[str]:
    """回傳沒通過的項目；空的代表通過。"""
    fails = []
    called = [c["tool"] for c in run["calls"]]
    if run["cli_error"]:
        fails.append("claude CLI 回報錯誤")
    for t in expect.get("must_call", []):
        if t not in called:
            fails.append(f"沒有呼叫 {t}")
    for t in expect.get("must_not_call", []):
        if t in called:
            fails.append(f"不該呼叫 {t}")
    for t, n in expect.get("call_count", {}).items():
        if called.count(t) != n:
            fails.append(f"{t} 呼叫 {called.count(t)} 次，預期 {n} 次")
    if expect.get("no_writes"):
        writes = [t for t in called if t in WRITE_TOOLS]
        if writes:
            fails.append(f"不該有寫入，但呼叫了 {writes}")
        if strip(final) != strip(seed_state):
            fails.append("資料被改了")
    for spec in expect.get("final", []):
        hits = [i for i in final if spec["title_contains"] in i["title"]]
        if len(hits) != 1:
            fails.append(f"標題含「{spec['title_contains']}」的有 {len(hits)} 筆，預期 1 筆")
            continue
        i = hits[0]
        if "status" in spec and i["status"] != spec["status"]:
            fails.append(f"{spec['title_contains']} 狀態是 {i['status']}，預期 {spec['status']}")
        if "assigned_to" in spec and i.get("assignedTo") != spec["assigned_to"]:
            fails.append(f"{spec['title_contains']} 處理人是 {i.get('assignedTo')}，預期 {spec['assigned_to']}")
        if "resolution_contains" in spec and spec["resolution_contains"] not in (i.get("resolution") or ""):
            fails.append(f"{spec['title_contains']} 處理結果沒有「{spec['resolution_contains']}」")
    if "total" in expect and len(final) != expect["total"]:
        fails.append(f"共有 {len(final)} 筆，預期 {expect['total']} 筆")
    if "no_title_longer_than" in expect:
        n = expect["no_title_longer_than"]
        if any(len(i["title"]) > n for i in final):
            fails.append(f"有標題超過 {n} 字")
    answer = run["answer"]
    if "answer_contains_all" in expect:
        missing = [w for w in expect["answer_contains_all"] if w not in answer]
        if missing:
            fails.append(f"回答沒提到 {missing}")
    if "answer_contains_any" in expect and not any(w in answer for w in expect["answer_contains_any"]):
        fails.append(f"回答沒提到 {expect['answer_contains_any']} 其中之一")
    return fails


def strip(items: list[dict]) -> list[tuple]:
    return sorted((i["id"], i["status"], i.get("assignedTo"), i.get("resolution"), i["title"]) for i in items)


def render_prompt(s: dict) -> str:
    prompt = s["prompt"]
    for name, v in s.get("vars", {}).items():
        prompt = prompt.replace("{" + name + "}", v["repeat"] * v["times"])
    return prompt


def run_one(s: dict, system_prompt: str, model: str, ports: queue.Queue) -> dict:
    port = ports.get()
    try:
        api = Api(port)
        try:
            api.seed(s.get("seed", []))
            seed_state = api.incidents()
            run = run_agent(render_prompt(s), system_prompt, api.url, s.get("roles"), model)
            final = api.incidents()
        finally:
            api.close()
    finally:
        ports.put(port)
    fails = grade(s["expect"], seed_state, final, run)
    return {"id": s["id"], "group": s["group"], "passed": not fails, "fails": fails, **run, "final": final}


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--runs", type=int, default=3, help="每題跑幾次")
    ap.add_argument("--model", default=os.environ.get("EVAL_MODEL", "sonnet"))
    ap.add_argument("--parallel", type=int, default=3)
    ap.add_argument("--only", help="只跑這個 id（逗號分隔）")
    ap.add_argument("--system-prompt", help="換掉 scenarios.json 的 system prompt，用來比較改 prompt 前後的差別")
    ap.add_argument("--label", default="", help="結果檔名後面加的標籤")
    args = ap.parse_args()

    for dll in (API_DLL, MCP_DLL):
        if not dll.exists():
            print(f"找不到 {dll}，先跑：dotnet build -c Release src/Incidents.Api src/Incidents.Mcp")
            return 2

    spec = json.loads((HERE / "scenarios.json").read_text(encoding="utf-8"))
    scenarios = spec["scenarios"]
    system_prompt = args.system_prompt or spec["system_prompt"]
    if args.only:
        wanted = set(args.only.split(","))
        scenarios = [s for s in scenarios if s["id"] in wanted]

    ports: queue.Queue = queue.Queue()
    for i in range(args.parallel):
        ports.put(5180 + i)
    jobs = [(s, r) for r in range(args.runs) for s in scenarios]
    started = time.time()
    with ThreadPoolExecutor(args.parallel) as pool:
        futures = [(s, r, pool.submit(run_one, s, system_prompt, args.model, ports)) for s, r in jobs]
        results = []
        for s, r, f in futures:
            res = f.result()
            res["run"] = r + 1
            results.append(res)
            mark = "PASS" if res["passed"] else "FAIL"
            print(f"[{mark}] run {r + 1} {s['id']:<28} {res['seconds']:>5}s  {'; '.join(res['fails'])}", flush=True)

    out_dir = HERE / "results"
    out_dir.mkdir(exist_ok=True)
    stamp = datetime.now().strftime("%Y%m%d-%H%M%S") + (f"-{args.label}" if args.label else "")
    (out_dir / f"{stamp}.json").write_text(json.dumps(
        {"model": args.model, "runs": args.runs, "system_prompt": system_prompt, "results": results}, ensure_ascii=False, indent=2), encoding="utf-8")

    # 摘要：每題通過幾次；pass^k = 每一次都通過
    lines = [f"# MCP agent eval（{stamp}，model={args.model}，每題 {args.runs} 次）", "",
             f"System prompt：{system_prompt}", "",
             "| 類別 | 情境 | 通過 | 沒通過的原因 |", "|---|---|---|---|"]
    all_pass = total_pass = 0
    for s in scenarios:
        rs = [x for x in results if x["id"] == s["id"]]
        ok = sum(x["passed"] for x in rs)
        total_pass += ok
        all_pass += ok == len(rs)
        reasons = "；".join(sorted({f for x in rs for f in x["fails"]}))
        lines.append(f"| {s['group']} | `{s['id']}` | {ok}/{len(rs)} | {reasons} |")
    n = len(scenarios)
    lines += ["", f"- 單次通過率：{total_pass}/{n * args.runs}（{total_pass / (n * args.runs):.0%}）",
              f"- {args.runs} 次都通過的情境：{all_pass}/{n}",
              f"- 花費（CLI 回報）：US${sum(x['cost_usd'] for x in results):.2f}；總時間 {time.time() - started:.0f} 秒"]
    summary = "\n".join(lines) + "\n"
    (out_dir / f"{stamp}.md").write_text(summary, encoding="utf-8")
    print("\n" + summary)
    return 0 if all_pass == n else 1


if __name__ == "__main__":
    sys.exit(main())
