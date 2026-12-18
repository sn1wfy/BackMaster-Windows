#!/usr/bin/env python3
"""
BackMaster check-in server - a small reference dashboard for a teacher.

Each classroom PC's BackMaster service POSTs a check-in here every minute (turn it on in
policy.json: set reporting.enabled true and reporting.url to this server, e.g.
"http://192.168.1.10:8080/checkin"). This server remembers the last time it heard from each
PC and shows a live list: a PC that stops checking in - because BackMaster was stopped,
deleted or the whole PC was taken off - turns red, so a student who removes it is noticed
instead of getting away with it.

It is deliberately tiny and has no database: the list is kept in memory and resets when you
restart it. It uses only the Python standard library.

    python3 checkin_server.py            # listen on 0.0.0.0:8080
    python3 checkin_server.py 9000       # listen on port 9000

Open http://<this-machine>:8080/ in a browser during a lesson. Run it on the teacher PC and
make sure the classroom PCs can reach it (same network; allow the port through the firewall).

This server only LISTENS. It cannot control or reach into the PCs; it is a place to see which
ones have gone quiet. It stores only the machine name and status each PC sends, nothing about
who is signed in.
"""
import json
import sys
import threading
import html
from datetime import datetime, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

# How long a PC may be silent before it is shown as missing (seconds). A bit over two
# check-in intervals (default 60s), so one lost packet does not flip it red.
MISSING_AFTER = 150

_lock = threading.Lock()
_seen = {}  # machine -> {"last": datetime, "data": dict}


def _now():
    return datetime.now(timezone.utc)


def _record(payload):
    machine = str(payload.get("Machine") or payload.get("machine") or "unknown")
    with _lock:
        _seen[machine] = {"last": _now(), "data": payload}


def _snapshot():
    now = _now()
    rows = []
    with _lock:
        for machine, entry in sorted(_seen.items()):
            age = (now - entry["last"]).total_seconds()
            rows.append({
                "machine": machine,
                "age": int(age),
                "missing": age > MISSING_AFTER,
                "data": entry["data"],
            })
    return rows


PAGE = """<!doctype html>
<html lang="en"><head>
<meta charset="utf-8"><title>BackMaster - classroom check-in</title>
<meta http-equiv="refresh" content="10">
<style>
  body {{ font: 15px/1.5 system-ui, sans-serif; margin: 2rem; color: #1a1a1a; }}
  h1 {{ font-size: 1.3rem; }}
  .muted {{ color: #666; font-size: .85rem; }}
  table {{ border-collapse: collapse; margin-top: 1rem; min-width: 640px; }}
  th, td {{ text-align: left; padding: .5rem .8rem; border-bottom: 1px solid #eee; }}
  th {{ font-size: .8rem; text-transform: uppercase; letter-spacing: .04em; color: #888; }}
  .ok {{ color: #137333; font-weight: 600; }}
  .missing {{ color: #c5221f; font-weight: 700; }}
  tr.missing-row {{ background: #fce8e6; }}
  .pill {{ display: inline-block; padding: .1rem .5rem; border-radius: 1rem; font-size: .8rem; }}
  .on {{ background: #e6f4ea; color: #137333; }}
  .off {{ background: #f1f3f4; color: #5f6368; }}
</style></head><body>
<h1>BackMaster classroom check-in</h1>
<p class="muted">{count} PC(s) known &middot; a PC turns <span class="missing">red</span> when it
has not checked in for {missing}s (BackMaster stopped, removed, or PC off). Page refreshes every 10s.</p>
<table>
  <tr><th>PC</th><th>Status</th><th>Enforcing now</th><th>Last check-in</th><th>Reason</th></tr>
  {rows}
</table>
</body></html>"""


def _render():
    rows = _snapshot()
    missing = sum(1 for r in rows if r["missing"])
    body_rows = []
    for r in rows:
        d = r["data"]
        status = ('<span class="missing">MISSING</span>' if r["missing"]
                  else '<span class="ok">ok</span>')
        enforce = d.get("Enforce")
        pill = ('<span class="pill on">blocking</span>' if enforce
                else '<span class="pill off">idle</span>')
        reason = html.escape(str(d.get("Reason", "")))
        mode = html.escape(str(d.get("Mode", "")))
        last = f'{r["age"]}s ago'
        cls = ' class="missing-row"' if r["missing"] else ""
        body_rows.append(
            f"<tr{cls}><td><strong>{html.escape(r['machine'])}</strong></td>"
            f"<td>{status}</td><td>{pill} <span class='muted'>{mode}</span></td>"
            f"<td>{last}</td><td class='muted'>{reason}</td></tr>")
    if not body_rows:
        body_rows.append('<tr><td colspan="5" class="muted">No check-ins yet.</td></tr>')
    return PAGE.format(count=len(rows), missing=MISSING_AFTER,
                       rows="\n  ".join(body_rows)).encode("utf-8")


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass  # keep the console quiet

    def do_POST(self):
        if self.path.rstrip("/") != "/checkin":
            self.send_error(404)
            return
        try:
            length = int(self.headers.get("Content-Length", 0))
            payload = json.loads(self.rfile.read(length) or b"{}")
            if not isinstance(payload, dict):
                raise ValueError("expected a JSON object")
        except (ValueError, json.JSONDecodeError):
            self.send_error(400, "expected a JSON object")
            return
        _record(payload)
        self.send_response(204)
        self.end_headers()

    def do_GET(self):
        if self.path.rstrip("/") in ("", "/"):
            body = _render()
            self.send_response(200)
            self.send_header("Content-Type", "text/html; charset=utf-8")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)
        elif self.path.rstrip("/") == "/api/status":
            body = json.dumps(_snapshot(), default=str).encode("utf-8")
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)
        else:
            self.send_error(404)


def main():
    port = int(sys.argv[1]) if len(sys.argv) > 1 else 8080
    server = ThreadingHTTPServer(("0.0.0.0", port), Handler)
    print(f"BackMaster check-in server on http://0.0.0.0:{port}/  (Ctrl+C to stop)")
    print(f"Point each PC's policy.json reporting.url at http://<this-ip>:{port}/checkin")
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        print("\nStopping.")
        server.shutdown()


if __name__ == "__main__":
    main()
