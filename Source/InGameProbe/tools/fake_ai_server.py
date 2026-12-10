#!/usr/bin/env python3
"""Fake local AI server for the Rimling in-game probe. Listens on 127.0.0.1 only; makes no outside connection.

  GET  /v1/models              canned model list (two chat models, one embedding model)
  POST /v1/chat/completions    the answer depends on the "model" field of the request: ok | s401 | s402 | s404 | s429 | s500 | empty | slow
                               and the tool modes (0.3.0):
                                 tools-structured  real tool_calls        tools-hermes  <tool_call>{json}</tool_call> in the text
                                 tools-gemma       ```tool_code python``` tools-never   only ever talks
                                 ctx-overflow      400 "tokens to keep ... greater than the context length" (LM Studio wording)
                                 ctx-small         like tools-structured, but /api/v0/models says 8192 tokens are loaded
                                 notools           400 "... does not support tools" (Ollama wording)
                                 ollama-cold       like tools-structured; not in /api/v0/models, but Ollama's /api/show knows it
                                                   and /api/ps lists nothing (not loaded yet / unloaded after keep-alive)
                               tools-never answers small talk to "hello"/"thanks" and otherwise writes a call of a tool
                               that was not offered (build_wall), which Rimling cannot run.
                               A tool mode calls rimling_ping when it is offered (Test connection), else
                               invoke_tool {tool: set_time_speed, args: {speed: fast|superfast|normal}}; once a tool result is
                               in the conversation it answers in words.
  GET  /api/v0/models          LM Studio style model list with loaded_context_length and capabilities
  POST /api/show, GET /api/ps  Ollama style facts for the ollama-* models (404 for the others, empty /api/ps)
  GET  /__log                  JSON list of the requests so far (not logged itself)
  GET  /__reset                clears the log

usage: fake_ai_server.py PORT [PORT ...]   (one server per port, same behaviour)
"""
import json, sys, threading, time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

LOG = []
LOCK = threading.Lock()
TOOL_MODES = ["tools-structured", "tools-hermes", "tools-gemma", "tools-never", "ctx-overflow", "ctx-small", "notools", "ollama-cold"]
LMSTUDIO_LISTED = [m for m in TOOL_MODES if not m.startswith("ollama-")]


def text_of(m):
    c = m.get("content")
    if isinstance(c, list):
        return " ".join(p.get("text", "") for p in c if isinstance(p, dict))
    return c or ""


def pylit(v):
    if isinstance(v, dict):
        return "{" + ", ".join("%r: %s" % (k, pylit(x)) for k, x in v.items()) + "}"
    if isinstance(v, str):
        return "'" + v.replace("\\", "\\\\").replace("'", "\\'") + "'"
    return repr(v)


def measure(raw, body):
    """Sizes of a chat request: what Rimling's base (instructions + tools) costs in context. Bytes, not secrets."""
    try:
        sys_bytes = sum(len(text_of(m).encode()) for m in body.get("messages") or [] if m.get("role") == "system")
        tools = body.get("tools") or []
        return {"bytes": len(raw), "sys_bytes": sys_bytes, "tools": len(tools),
                "tools_bytes": len(json.dumps(tools, separators=(",", ":")).encode()),
                "msgs": len(body.get("messages") or []), "roles": [m.get("role") for m in body.get("messages") or []],
                "tool_calls_sent": sum(1 for m in body.get("messages") or [] if m.get("tool_calls")), "max_tokens": body.get("max_tokens") or body.get("max_completion_tokens")}
    except Exception:
        return None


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

    def _note(self, extra="", info=None):
        with LOCK:
            e = {"t": time.time(), "m": self.command, "p": self.path, "port": self.server.server_port, "x": extra}
            if info:
                e["i"] = info
            LOG.append(e)

    def _reply(self, model, content, calls=None):
        msg = {"role": "assistant", "content": content}
        if calls:
            msg["tool_calls"] = calls
        self._send(200, {"id": "chatcmpl-fake", "object": "chat.completion", "model": model,
                         "choices": [{"index": 0, "message": msg, "finish_reason": "tool_calls" if calls else "stop"}],
                         "usage": {"prompt_tokens": 5, "completion_tokens": 1, "total_tokens": 6}})

    def _tools(self, model, body):
        if model == "ctx-overflow":
            return self._send(400, {"error": "The number of tokens to keep from the initial prompt is greater than the context length. "
                                             "Try to load the model with a larger context length, or provide a shorter input"})
        if model == "notools":
            return self._send(400, {"error": {"message": "registry.ollama.ai/library/notools:latest does not support tools", "type": "api_error"}})
        offered = [t.get("function", {}).get("name") for t in body.get("tools") or []]
        msgs = body.get("messages") or []
        answered = any(m.get("role") == "tool" or (m.get("role") == "user" and "<tool_response" in text_of(m)) for m in msgs)
        if model == "tools-never":
            last = text_of(next((m for m in reversed(msgs) if m.get("role") == "user"), {})).lower()
            if "hello" in last or "thanks" in last:
                return self._reply(model, "Hello! The colony looks calm right now.")
            return self._reply(model, "I'll do that now.\n<tool_call>\n" + json.dumps({"name": "build_wall", "arguments": {"around": "base"}}) + "\n</tool_call>")
        if answered or not offered:
            return self._reply(model, "Done. The game runs at the new speed now.")
        if "rimling_ping" in offered:
            name, args = "rimling_ping", {"text": "ok"}
        elif "invoke_tool" in offered:
            speed = {"tools-structured": "fast", "ctx-small": "fast", "ollama-cold": "fast", "tools-hermes": "superfast", "tools-gemma": "normal"}[model]
            name, args = "invoke_tool", {"tool": "set_time_speed", "args": {"speed": speed}}
        else:
            return self._reply(model, "I have no tool for that.")
        if model in ("tools-structured", "ctx-small", "ollama-cold"):
            return self._reply(model, "", [{"id": "call_fake_1", "type": "function", "function": {"name": name, "arguments": json.dumps(args)}}])
        if model == "tools-hermes":
            return self._reply(model, "On it.\n<tool_call>\n" + json.dumps({"name": name, "arguments": args}) + "\n</tool_call>")
        py = ", ".join("%s=%s" % (k, pylit(v)) for k, v in args.items())
        return self._reply(model, "Let me do that.\n```tool_code\nprint(default_api.%s(%s))\n```" % (name, py))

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
        if self.path.rstrip("/").endswith("/api/ps"):
            return self._send(200, {"models": []})
        if self.path.rstrip("/").endswith("/api/v0/models"):
            data = []
            for name in LMSTUDIO_LISTED:
                data.append({"id": name, "object": "model", "type": "llm", "state": "loaded",
                             "max_context_length": 131072, "loaded_context_length": 8192 if name == "ctx-small" else 131072,
                             "capabilities": [] if name in ("tools-never", "notools") else ["tool_use"]})
            return self._send(200, {"object": "list", "data": data})
        self._send(404, {"error": {"message": "not found"}})

    def do_POST(self):
        n = int(self.headers.get("Content-Length") or 0)
        raw = self.rfile.read(n) if n else b""
        try:
            body = json.loads(raw or b"{}")
            model = body.get("model", "")
        except Exception:
            body, model = {}, ""
        self._note(model, measure(raw, body))
        if self.path.rstrip("/").endswith("/api/show"):
            if not model.startswith("ollama-"):
                return self._send(404, {"error": "model '%s' not found" % model})
            return self._send(200, {"capabilities": ["completion", "tools"], "parameters": "temperature 1",
                                    "model_info": {"general.architecture": "gemma3", "gemma3.context_length": 131072}})
        if not self.path.rstrip("/").endswith("/chat/completions"):
            return self._send(404, {"error": {"message": "not found"}})
        if model in TOOL_MODES:
            return self._tools(model, body)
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
