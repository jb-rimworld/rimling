#!/usr/bin/env python3
"""Fake local AI server for the Rimling in-game probe. Listens on 127.0.0.1 only; makes no outside connection.

  GET  /v1/models              canned model list (two chat models, one embedding model)
  POST /v1/chat/completions    the answer depends on the "model" field of the request: ok | s401 | s402 | s404 | s429 | s500 | empty | slow
  GET  /__log                  JSON list of the requests so far (not logged itself)
  GET  /__reset                clears the log

usage: fake_ai_server.py PORT [PORT ...]   (one server per port, same behaviour)
"""
import json, sys, threading, time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

LOG = []
LOCK = threading.Lock()


class H(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *a):
        pass

    def _send(self, code, body, ctype="application/json"):
        data = body if isinstance(body, bytes) else json.dumps(body).encode()
        self.send_response(code)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(data)))
        self.send_header("Connection", "close")
        self.end_headers()
        try:
            self.wfile.write(data)
        except Exception:
            pass

    def _note(self, extra=""):
        with LOCK:
            LOG.append({"t": time.time(), "m": self.command, "p": self.path, "port": self.server.server_port, "x": extra})

    def do_GET(self):
        if self.path.startswith("/__log"):
            with LOCK:
                return self._send(200, LOG)
        if self.path.startswith("/__reset"):
            with LOCK:
                LOG.clear()
            return self._send(200, {"ok": True})
        self._note()
        if self.path.rstrip("/").endswith("/v1/models"):
            return self._send(200, {"object": "list", "data": [
                {"id": "fake-chat-small", "object": "model"},
                {"id": "fake-chat-large", "object": "model"},
                {"id": "fake-embed-text", "object": "model"}]})
        self._send(404, {"error": {"message": "not found"}})

    def do_POST(self):
        n = int(self.headers.get("Content-Length") or 0)
        raw = self.rfile.read(n) if n else b""
        try:
            model = json.loads(raw or b"{}").get("model", "")
        except Exception:
            model = ""
        self._note(model)
        if not self.path.rstrip("/").endswith("/chat/completions"):
            return self._send(404, {"error": {"message": "not found"}})
        if model == "slow":
            time.sleep(70)
        code = {"s401": 401, "s402": 402, "s404": 404, "s429": 429, "s500": 500}.get(model)
        if code:
            return self._send(code, {"error": {"message": "canned " + str(code), "code": code}})
        content = "" if model == "empty" else "ok"
        self._send(200, {"id": "chatcmpl-fake", "object": "chat.completion", "model": "fake-" + (model or "x"),
                         "choices": [{"index": 0, "message": {"role": "assistant", "content": content}, "finish_reason": "stop"}],
                         "usage": {"prompt_tokens": 5, "completion_tokens": 1, "total_tokens": 6}})


def main():
    servers = []
    for p in sys.argv[1:]:
        s = ThreadingHTTPServer(("127.0.0.1", int(p)), H)
        s.daemon_threads = True
        threading.Thread(target=s.serve_forever, daemon=True).start()
        servers.append(s)
    print("fake AI server on", sys.argv[1:], flush=True)
    try:
        while True:
            time.sleep(1)
    except KeyboardInterrupt:
        pass


main()
