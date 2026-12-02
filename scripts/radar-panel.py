#!/usr/bin/env python3
"""Tiny local control panel for Biboot Radar (start / stop / status)."""
from __future__ import annotations

import json
import os
import subprocess
import sys
import threading
import webbrowser
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import urlparse

ROOT = Path(__file__).resolve().parents[1]
CTL = ROOT / "scripts" / "radar-ctl.sh"
HOST = "127.0.0.1"
PORT = 5099
BUSY = threading.Lock()
LAST_ACTION = {"ok": True, "message": "Ready"}

HTML = r"""<!doctype html>
<html lang="ar" dir="rtl">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1" />
  <title>Biboot Radar Control</title>
  <style>
    :root {
      --bg0: #0f1419;
      --bg1: #172029;
      --card: #1c2733;
      --line: #2c3b4c;
      --text: #e8eef5;
      --muted: #93a4b8;
      --ok: #3dd68c;
      --bad: #ff6b6b;
      --warn: #f0b429;
      --accent: #4da3ff;
      --accent2: #1f6feb;
    }
    * { box-sizing: border-box; }
    body {
      margin: 0;
      min-height: 100vh;
      font-family: "SF Pro Text", "Segoe UI", system-ui, sans-serif;
      color: var(--text);
      background:
        radial-gradient(900px 420px at 10% -10%, #1a3a5c 0%, transparent 55%),
        radial-gradient(700px 380px at 100% 0%, #163528 0%, transparent 50%),
        linear-gradient(160deg, var(--bg0), var(--bg1));
      display: grid;
      place-items: center;
      padding: 24px;
    }
    .shell {
      width: min(520px, 100%);
      background: color-mix(in srgb, var(--card) 92%, black);
      border: 1px solid var(--line);
      border-radius: 18px;
      padding: 22px;
      box-shadow: 0 24px 60px rgba(0,0,0,.35);
    }
    h1 {
      margin: 0 0 4px;
      font-size: 1.35rem;
      letter-spacing: -.02em;
    }
    .sub { color: var(--muted); margin: 0 0 18px; font-size: .92rem; }
    .grid {
      display: grid;
      grid-template-columns: 1fr 1fr;
      gap: 10px;
      margin-bottom: 16px;
    }
    .pill {
      border: 1px solid var(--line);
      border-radius: 12px;
      padding: 12px 14px;
      background: rgba(255,255,255,.02);
    }
    .pill span { display:block; color: var(--muted); font-size: .78rem; margin-bottom: 4px; }
    .pill strong { font-size: 1rem; }
    .on { color: var(--ok); }
    .off { color: var(--bad); }
    .actions {
      display: grid;
      grid-template-columns: 1fr 1fr;
      gap: 10px;
      margin-bottom: 12px;
    }
    button {
      appearance: none;
      border: 0;
      border-radius: 12px;
      padding: 14px 12px;
      font-size: 1rem;
      font-weight: 650;
      cursor: pointer;
      color: white;
      transition: transform .12s ease, opacity .12s ease;
    }
    button:active { transform: scale(.98); }
    button:disabled { opacity: .55; cursor: wait; }
    .start { background: linear-gradient(180deg, #3aa56a, #2a7a4d); }
    .stop { background: linear-gradient(180deg, #d45353, #a53535); }
    .restart { background: linear-gradient(180deg, #3f7fd1, var(--accent2)); grid-column: 1 / -1; }
    .links {
      display: flex;
      gap: 10px;
      flex-wrap: wrap;
      margin-bottom: 12px;
    }
    .links a {
      color: var(--accent);
      text-decoration: none;
      border: 1px solid var(--line);
      border-radius: 999px;
      padding: 8px 12px;
      font-size: .88rem;
      background: rgba(77,163,255,.08);
    }
    .msg {
      min-height: 1.4em;
      color: var(--muted);
      font-size: .9rem;
      white-space: pre-wrap;
    }
    .msg.ok { color: var(--ok); }
    .msg.err { color: var(--bad); }
    .hint {
      margin-top: 14px;
      padding-top: 12px;
      border-top: 1px solid var(--line);
      color: var(--muted);
      font-size: .82rem;
      line-height: 1.45;
    }
  </style>
</head>
<body>
  <main class="shell">
    <h1>Biboot Radar</h1>
    <p class="sub">تشغيل / إيقاف سريع للنظام المحلي</p>

    <div class="grid" id="status">
      <div class="pill"><span>API</span><strong class="off">…</strong></div>
      <div class="pill"><span>Worker</span><strong class="off">…</strong></div>
      <div class="pill"><span>Dashboard</span><strong class="off">…</strong></div>
      <div class="pill"><span>Postgres / Redis</span><strong class="off">…</strong></div>
    </div>

    <div class="actions">
      <button class="start" id="btnStart" onclick="act('start')">تشغيل</button>
      <button class="stop" id="btnStop" onclick="act('stop')">إيقاف</button>
      <button class="restart" id="btnRestart" onclick="act('restart')">إعادة تشغيل</button>
    </div>

    <div class="links">
      <a id="dashLink" href="http://127.0.0.1:5173" target="_blank" rel="noopener">فتح الداشبورد</a>
      <a href="http://127.0.0.1:5080/api/health" target="_blank" rel="noopener">API Health</a>
      <a href="#" onclick="refresh(); return false;">تحديث الحالة</a>
    </div>

    <div class="msg" id="msg">جاهز</div>
    <p class="hint">
      إغلاق الحاسبة يوقف كل شيء تلقائياً. بعد إعادة التشغيل: افتح
      <b>Radar Control.command</b> ثم اضغط «تشغيل».
      Postgres و Redis يبقيان كخدمات نظام (brew services).
    </p>
  </main>
  <script>
    const els = {
      status: document.getElementById('status'),
      msg: document.getElementById('msg'),
      start: document.getElementById('btnStart'),
      stop: document.getElementById('btnStop'),
      restart: document.getElementById('btnRestart'),
    };

    function setBusy(on) {
      [els.start, els.stop, els.restart].forEach(b => b.disabled = on);
    }

    function paint(s) {
      const rows = [
        ['API', s.api],
        ['Worker', s.worker],
        ['Dashboard', s.dashboard],
        ['Postgres / Redis', s.postgres && s.redis],
      ];
      els.status.innerHTML = rows.map(([label, ok]) => `
        <div class="pill">
          <span>${label}</span>
          <strong class="${ok ? 'on' : 'off'}">${ok ? 'ON' : 'OFF'}</strong>
        </div>`).join('');
    }

    async function refresh() {
      try {
        const r = await fetch('/api/status');
        const s = await r.json();
        paint(s);
        if (s.message) {
          els.msg.textContent = s.message;
          els.msg.className = 'msg ' + (s.ok === false ? 'err' : 'ok');
        }
      } catch (e) {
        els.msg.textContent = 'تعذر قراءة الحالة';
        els.msg.className = 'msg err';
      }
    }

    async function act(cmd) {
      setBusy(true);
      els.msg.className = 'msg';
      els.msg.textContent = cmd === 'start' ? 'جارٍ التشغيل…' : cmd === 'stop' ? 'جارٍ الإيقاف…' : 'جارٍ إعادة التشغيل…';
      try {
        const r = await fetch('/api/' + cmd, { method: 'POST' });
        const s = await r.json();
        paint(s);
        els.msg.textContent = s.message || 'تم';
        els.msg.className = 'msg ' + (s.ok ? 'ok' : 'err');
      } catch (e) {
        els.msg.textContent = String(e);
        els.msg.className = 'msg err';
      } finally {
        setBusy(false);
        refresh();
      }
    }

    refresh();
    setInterval(refresh, 4000);
  </script>
</body>
</html>
"""


def run_ctl(*args: str) -> subprocess.CompletedProcess[str]:
    return subprocess.run(
        [str(CTL), *args],
        cwd=str(ROOT),
        capture_output=True,
        text=True,
        check=False,
    )


def status_payload(extra_message: str | None = None, ok: bool = True) -> dict:
    proc = run_ctl("status", "--json")
    try:
        data = json.loads(proc.stdout.strip() or "{}")
    except json.JSONDecodeError:
        data = {
            "api": False,
            "worker": False,
            "dashboard": False,
            "postgres": False,
            "redis": False,
        }
    data["ok"] = ok
    data["message"] = extra_message if extra_message is not None else LAST_ACTION.get("message", "")
    data["ctlExit"] = proc.returncode
    if proc.returncode != 0 and not extra_message:
        data["message"] = (proc.stderr or proc.stdout or "status failed").strip()
        data["ok"] = False
    return data


class Handler(BaseHTTPRequestHandler):
    def log_message(self, fmt: str, *args) -> None:  # quieter
        sys.stderr.write("[panel] " + (fmt % args) + "\n")

    def _send(self, code: int, body: bytes, content_type: str) -> None:
        self.send_response(code)
        self.send_header("Content-Type", content_type)
        self.send_header("Cache-Control", "no-store")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self) -> None:  # noqa: N802
        path = urlparse(self.path).path
        if path in ("/", "/index.html"):
            self._send(200, HTML.encode("utf-8"), "text/html; charset=utf-8")
            return
        if path == "/api/status":
            payload = status_payload()
            self._send(200, json.dumps(payload).encode("utf-8"), "application/json")
            return
        self._send(404, b'{"ok":false,"message":"not found"}', "application/json")

    def do_POST(self) -> None:  # noqa: N802
        path = urlparse(self.path).path
        cmd = path.removeprefix("/api/")
        if cmd not in {"start", "stop", "restart"}:
            self._send(404, b'{"ok":false,"message":"not found"}', "application/json")
            return

        if not BUSY.acquire(blocking=False):
            payload = status_payload("أمر آخر قيد التنفيذ…", ok=False)
            self._send(409, json.dumps(payload).encode("utf-8"), "application/json")
            return

        try:
            proc = run_ctl(cmd)
            ok = proc.returncode == 0
            message = (proc.stdout or proc.stderr or "").strip() or ("OK" if ok else "failed")
            # keep last lines short for UI
            lines = [ln for ln in message.splitlines() if ln.strip()]
            short = "\n".join(lines[-6:]) if lines else message
            LAST_ACTION.update({"ok": ok, "message": short})
            payload = status_payload(short, ok=ok)
            self._send(200 if ok else 500, json.dumps(payload).encode("utf-8"), "application/json")
        finally:
            BUSY.release()


def main() -> int:
    if not CTL.exists():
        print(f"Missing control script: {CTL}", file=sys.stderr)
        return 1
    os.chmod(CTL, 0o755)

    server = ThreadingHTTPServer((HOST, PORT), Handler)
    url = f"http://{HOST}:{PORT}"
    print(f"Radar Control Panel → {url}")
    print("Press Ctrl+C to close the panel (Radar processes keep running).")
    try:
        webbrowser.open(url)
    except Exception:
        pass
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        print("\nPanel closed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
