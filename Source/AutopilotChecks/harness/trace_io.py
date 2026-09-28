"""Schema-4 physical trace decoding. Private provider fields never leave this boundary."""
import base64
import datetime as dt
import json
import re

PRIVATE = ("thinking", "reasoning", "analysis", "signature", "encrypted")
SECRET = {"authorization", "apikey", "openrouterkey", "customtextkey", "customsttkey", "customttskey", "clicompatkey", "token", "agenttoken", "accesstoken", "refreshtoken", "password", "secret", "cookie", "credentials", "headers"}
TAGS = re.compile(r"<(think|thinking|analysis|reasoning)\b[^>]*>[\s\S]*?(?:</\1\s*>|$)", re.I)
def private(key):
    k = str(key).replace("_", "").replace("-", "").lower()
    return any(p in k for p in PRIVATE) or k.startswith("raw") or "envelope" in k
def sanitize(value):
    if isinstance(value, dict):
        if any(private(value.get(k, "")) for k in ("type", "role", "channel")):
            return None
        out = {}
        for k, v in value.items():
            if private(k): continue
            if k.replace("_", "").replace("-", "").lower() in SECRET: out[k] = "[redacted]"; continue
            clean = sanitize(v)
            if clean is not None: out[k] = clean
        return out
    if isinstance(value, list): return [c for v in value if (c := sanitize(v)) is not None]
    if isinstance(value, str):
        if value.lstrip().startswith(("{", "[")):
            try: return json.dumps(sanitize(json.loads(value)), ensure_ascii=False)
            except (ValueError, RecursionError): pass
        return TAGS.sub("[private content omitted]", value)
    return value

class TraceDecoder:
    def __init__(self): self.parts = {}
    def feed(self, event):
        if private(event.get("ev", "")): return []
        if event.get("ev") != "trace_part":
            cleaned = sanitize(event)
            return [cleaned] if cleaned is not None else []
        rid, index, total = event["recordId"], event["part"], event["parts"]
        if not isinstance(index, int) or not isinstance(total, int) or not 0 <= index < total <= 16384:
            raise ValueError("Invalid trace part numbering")
        if rid not in self.parts and len(self.parts) >= 32: raise ValueError("Too many incomplete trace records")
        state = self.parts.setdefault(rid, {"total": total, "chunks": {}})
        if state["total"] != total: raise ValueError("Trace part count changed")
        chunk = base64.b64decode(event["contentB64"], validate=True)
        if index in state["chunks"] and state["chunks"][index] != chunk: raise ValueError("Conflicting duplicate trace part")
        state["chunks"][index] = chunk
        if sum(len(c) for s in self.parts.values() for c in s["chunks"].values()) > 32 * 1024 * 1024: raise ValueError("Trace record exceeds decoder memory limit")
        if len(state["chunks"]) != total: return []
        del self.parts[rid]
        record = json.loads(b"".join(state["chunks"][i] for i in range(total)))
        if record.get("ev") == "trace_part": raise ValueError("Nested trace parts forbidden")
        return self.feed(record)
    def incomplete(self):
        return {"ev": "trace_gap", "t": dt.datetime.now(dt.timezone.utc).isoformat(),
                "reason": "incomplete rotated record", "droppedEvents": len(self.parts)} if self.parts else None
