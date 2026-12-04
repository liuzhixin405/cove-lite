"""Minimal stdlib HTTP client for llama.cpp server probing."""
import json
import time
import urllib.error
import urllib.request


class Resp:
    def __init__(self, status, body, elapsed, error=None):
        self.status = status
        self.body = body  # parsed JSON if possible, else raw text
        self.elapsed = elapsed
        self.error = error

    @property
    def ok(self):
        return self.status == 200 and isinstance(self.body, dict) and self.error is None

    def to_dict(self):
        return {"status": self.status, "elapsed_s": round(self.elapsed, 3), "error": self.error, "body": self.body}


class Client:
    def __init__(self, base_url, timeout=600):
        self.base = base_url.rstrip("/")
        if self.base.endswith("/v1"):
            self.base = self.base[:-3]
        self.timeout = timeout

    def _req(self, method, path, payload=None, timeout=None):
        data = None
        headers = {}
        if payload is not None:
            data = json.dumps(payload).encode("utf-8")
            headers["Content-Type"] = "application/json"
        req = urllib.request.Request(self.base + path, data=data, method=method, headers=headers)
        t0 = time.time()
        try:
            with urllib.request.urlopen(req, timeout=timeout or self.timeout) as r:
                raw = r.read().decode("utf-8", "replace")
                status = r.status
        except urllib.error.HTTPError as e:
            raw = e.read().decode("utf-8", "replace")
            status = e.code
        except Exception as e:  # network / timeout
            return Resp(None, None, time.time() - t0, error=f"{type(e).__name__}: {e}")
        try:
            body = json.loads(raw)
        except Exception:
            body = raw
        return Resp(status, body, time.time() - t0)

    def get(self, path, timeout=None):
        return self._req("GET", path, timeout=timeout)

    def post(self, path, payload, timeout=None):
        return self._req("POST", path, payload, timeout=timeout)

    def chat(self, payload, timeout=None):
        payload = dict(payload)
        payload.setdefault("cache_prompt", True)
        return self.post("/v1/chat/completions", payload, timeout=timeout)

    def apply_template(self, messages, **extra):
        p = {"messages": messages}
        p.update(extra)
        return self.post("/apply-template", p)

    def tokenize(self, content, add_special=False, parse_special=True, with_pieces=False):
        return self.post("/tokenize", {"content": content, "add_special": add_special,
                                       "parse_special": parse_special, "with_pieces": with_pieces})

    def tokens(self, content):
        r = self.tokenize(content)
        if r.ok:
            return r.body.get("tokens", [])
        return None

    def stream_chat(self, payload, stop_after_chunks=None, timeout=None):
        """Stream SSE. Returns dict with chunks (parsed), first_token_s, total_s, closed_early."""
        payload = dict(payload)
        payload["stream"] = True
        payload.setdefault("cache_prompt", True)
        data = json.dumps(payload).encode("utf-8")
        req = urllib.request.Request(self.base + "/v1/chat/completions", data=data, method="POST",
                                     headers={"Content-Type": "application/json"})
        t0 = time.time()
        out = {"chunks": [], "first_token_s": None, "closed_early": False, "status": None, "error": None,
               "done_marker": False}
        try:
            r = urllib.request.urlopen(req, timeout=timeout or self.timeout)
        except urllib.error.HTTPError as e:
            out["status"] = e.code
            out["error"] = e.read().decode("utf-8", "replace")
            out["total_s"] = time.time() - t0
            return out
        except Exception as e:
            out["error"] = f"{type(e).__name__}: {e}"
            out["total_s"] = time.time() - t0
            return out
        out["status"] = r.status
        n_content = 0
        try:
            for line in r:
                line = line.decode("utf-8", "replace").rstrip("\r\n")
                if not line or not line.startswith("data:"):
                    continue
                d = line[5:].strip()
                if d == "[DONE]":
                    out["done_marker"] = True
                    break
                try:
                    j = json.loads(d)
                except Exception:
                    out["chunks"].append({"_unparsed": d})
                    continue
                out["chunks"].append(j)
                ch = j.get("choices") or []
                if ch and ch[0].get("delta"):
                    delta = ch[0]["delta"]
                    if delta.get("content") or delta.get("reasoning_content") or delta.get("tool_calls"):
                        if out["first_token_s"] is None:
                            out["first_token_s"] = time.time() - t0
                        n_content += 1
                if stop_after_chunks and n_content >= stop_after_chunks:
                    out["closed_early"] = True
                    break
        except Exception as e:
            out["error"] = f"{type(e).__name__}: {e}"
        finally:
            try:
                sock = r.fp.raw._sock  # force a TCP close so the server sees the disconnect
                sock.shutdown(2)
                sock.close()
            except Exception:
                pass
            try:
                r.close()
            except Exception:
                pass
        out["total_s"] = time.time() - t0
        return out


def msg_parts(body):
    """(content, reasoning_content, finish_reason, tool_calls) from a chat completion body."""
    try:
        ch = body["choices"][0]
        m = ch.get("message", {}) or {}
        return m.get("content"), m.get("reasoning_content"), ch.get("finish_reason"), m.get("tool_calls")
    except Exception:
        return None, None, None, None


def timings_of(body):
    if not isinstance(body, dict):
        return {}
    t = body.get("timings") or {}
    u = body.get("usage") or {}
    return {
        "cache_n": t.get("cache_n"), "prompt_n": t.get("prompt_n"), "prompt_ms": t.get("prompt_ms"),
        "prompt_per_second": t.get("prompt_per_second"), "predicted_n": t.get("predicted_n"),
        "predicted_ms": t.get("predicted_ms"), "predicted_per_second": t.get("predicted_per_second"),
        "prompt_tokens": u.get("prompt_tokens"), "completion_tokens": u.get("completion_tokens"),
        "cached_tokens": (u.get("prompt_tokens_details") or {}).get("cached_tokens"),
    }
