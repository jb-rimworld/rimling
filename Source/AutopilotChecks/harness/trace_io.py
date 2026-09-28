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

def gap(reason, run_id="", **extra):
    """Synthetic trace_gap made by a reader, never by the game. runId lets the run that lost events own the gap."""
    now = dt.datetime.now(dt.timezone.utc).isoformat()
    return {"ev": "trace_gap", "t": now, "utc": now, "runId": run_id or "", "reason": reason, "synthetic": True, **extra}

def decode_line(decoder, line, run_id="", where=""):
    """Decode one physical JSONL line. A line that cannot be decoded (cut by a crash, corrupted, not an object) is a trace gap, not an exception."""
    try:
        event = json.loads(line.decode("utf-8") if isinstance(line, (bytes, bytearray)) else line)
        return decoder.feed(event), None
    except (ValueError, KeyError, TypeError, AttributeError, RecursionError) as exc:
        return [], gap("malformed trace line (" + type(exc).__name__ + ")", run_id, file=where)

class SeqAudit:
    """Finds events that never reached the reader. `seq` counts a session's events in queue/write order, so an interior hole
    means an event was dropped, pruned or cut before it was read. Holes the writer already reported in its own trace_gap
    (droppedEvents) are not reported again. A session whose first event (seq 1) is unknown is skipped: its early segments
    were pruned, or an older build counted seq per process."""
    def __init__(self): self.seqs, self.dropped, self.reported, self.dirty = {}, {}, {}, set()
    def add(self, event):
        sid, seq = event.get("sessionId"), event.get("seq")
        if not isinstance(sid, str) or not sid: return
        if event.get("ev") == "trace_gap" and not event.get("synthetic") and isinstance(event.get("droppedEvents"), (int, float)):
            self.dropped[sid] = self.dropped.get(sid, 0) + int(event["droppedEvents"]); self.dirty.add(sid)
        if isinstance(seq, int) and not isinstance(seq, bool) and seq > 0:
            self.seqs.setdefault(sid, {})[seq] = event.get("runId") or ""; self.dirty.add(sid)
    def gaps(self):
        out = []
        for sid in sorted(self.dirty):
            seen = self.seqs.get(sid)
            if not seen: continue
            order = sorted(seen)
            if order[0] != 1: continue
            missing, last = 0, None
            for a, b in zip(order, order[1:]):
                if b - a > 1: missing += b - a - 1; last = (a, b)
            new = missing - self.dropped.get(sid, 0) - self.reported.get(sid, 0)
            if new > 0:
                self.reported[sid] = self.reported.get(sid, 0) + new
                out.append(gap("seq numbers missing in the session", seen[last[1]] or seen[last[0]], sessionId=sid, droppedEvents=new))
        self.dirty.clear()
        return out
