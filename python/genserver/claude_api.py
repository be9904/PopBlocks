"""Minimal Claude client: Messages API over HTTPS (standard library only), or the `claude` CLI.

API backend (default):  needs an API key from https://platform.claude.com
    set ANTHROPIC_API_KEY=sk-ant-...          (Windows: setx ANTHROPIC_API_KEY "sk-ant-...")
CLI backend (fallback): the logged-in `claude` command, like blockstage/gen.py (no API key).

The key is read from the environment or a file and is never logged or sent anywhere except
api.anthropic.com. HTTPS_PROXY / HTTP_PROXY are respected (urllib does that by itself).
"""
import base64
import json
import os
import re
import shutil
import subprocess
import threading
import time
import urllib.error
import urllib.request

DEFAULT_MODEL = "claude-sonnet-5-5"     # fast + good at shape programs; "claude-opus-5-5" for quality
API_VERSION = "2023-06-01"
# Short names: the API needs the full model id; the claude CLI understands the short names itself
# (each resolves to the latest model of that family).
MODEL_ALIASES = {"sonnet": "claude-sonnet-5-5", "opus": "claude-opus-5-5", "haiku": "claude-haiku-5-5",
                 "fable": "claude-fable-5-2"}
RETRY_STATUS = {408, 409, 429, 500, 502, 503, 504, 529}


class ClaudeError(Exception):
    pass


def extract_json(text):
    """First {...} block of a model answer (fences and prose around it are ignored)."""
    m = re.search(r"\{.*\}", text, re.S)
    if not m:
        raise ClaudeError("no JSON in the model output: " + text[:300].replace("\n", " "))
    try:
        return json.loads(m.group(0))
    except json.JSONDecodeError as e:
        raise ClaudeError(f"model output is not valid JSON ({e}): " + m.group(0)[:300].replace("\n", " "))


class ClaudeClient:
    def __init__(self, backend="api", model=DEFAULT_MODEL, effort="medium", api_key=None,
                 api_base="https://api.anthropic.com", timeout=600, max_tokens=16000,
                 cli_path=None, cwd=None, log=print):
        self.backend = backend
        self.model = model
        self.effort = effort or None
        self.api_key = api_key or os.environ.get("ANTHROPIC_API_KEY", "").strip()
        self.api_base = api_base.rstrip("/")
        self.timeout = timeout
        self.max_tokens = max_tokens
        self.cli_path = cli_path or shutil.which("claude")   # resolves claude.cmd / claude.exe on Windows
        self.cwd = cwd
        self.log = log
        self._lock = threading.Lock()
        self.usage = {"input_tokens": 0, "output_tokens": 0, "calls": 0}

    # ------------------------------------------------------------------ status
    def resolve_model(self, model):
        """'sonnet' -> 'claude-sonnet-5-5' for the API; the CLI gets the short name as it is."""
        if not model:
            return model
        model = model.strip()
        return MODEL_ALIASES.get(model.lower(), model) if self.backend == "api" else model

    def available(self):
        if self.backend == "api":
            if not self.api_key:
                return False, "no API key: set ANTHROPIC_API_KEY (or start with --claude-backend cli)"
            return True, f"Claude API, model {self.resolve_model(self.model)}"
        if not self.cli_path:
            return False, "`claude` CLI not found on PATH"
        return True, f"claude CLI at {self.cli_path}"

    # ------------------------------------------------------------------ calls
    def ask_json(self, prompt, max_tokens=None, model=None, images=None):
        return extract_json(self.ask_text(prompt, max_tokens, model, images))

    @property
    def sees_images(self):
        """Image input works with the API backend only."""
        return self.backend == "api"

    def ask_text(self, prompt, max_tokens=None, model=None, images=None):
        """images: optional list of file paths (.jpg / .png) sent before the text (API backend only)."""
        ok, why = self.available()
        if not ok:
            raise ClaudeError(why)
        t0 = time.time()
        if self.backend == "api":
            used = self.resolve_model(model or self.model)
            text = self._api(prompt, max_tokens or self.max_tokens, used, images)
        else:
            if images:
                self.log("  (claude CLI backend: images are not sent, text only)")
            used = self.resolve_model(model or (self.model if self.model != DEFAULT_MODEL else None))
            text = self._cli(prompt, used)
        self.log(f"  (Claude call, {used or 'the claude CLI default model'}, took {time.time() - t0:.0f} s)")
        return text

    @staticmethod
    def _image_block(path):
        ext = os.path.splitext(path)[1].lower()
        media = {".jpg": "image/jpeg", ".jpeg": "image/jpeg", ".png": "image/png", ".webp": "image/webp"}.get(ext)
        if media is None:
            raise ClaudeError(f"unsupported image type: {path}")
        with open(path, "rb") as f:
            data = base64.b64encode(f.read()).decode("ascii")
        return {"type": "image", "source": {"type": "base64", "media_type": media, "data": data}}

    def _api(self, prompt, max_tokens, model, images=None):
        content = prompt
        if images:
            content = [self._image_block(p) for p in images] + [{"type": "text", "text": prompt}]
        body = {"model": model, "max_tokens": max_tokens,
                "messages": [{"role": "user", "content": content}]}
        if self.effort:
            body["output_config"] = {"effort": self.effort}
        data = json.dumps(body).encode("utf-8")
        headers = {"x-api-key": self.api_key, "anthropic-version": API_VERSION,
                   "content-type": "application/json"}
        delay = 3.0
        for attempt in range(5):
            req = urllib.request.Request(self.api_base + "/v1/messages", data=data, headers=headers, method="POST")
            try:
                with urllib.request.urlopen(req, timeout=self.timeout) as res:
                    out = json.loads(res.read().decode("utf-8"))
                break
            except urllib.error.HTTPError as e:
                detail = e.read().decode("utf-8", "replace")[:400]
                if e.code in RETRY_STATUS and attempt < 4:
                    wait = float(e.headers.get("retry-after") or delay)
                    self.log(f"  Claude API {e.code}, retrying in {wait:.0f} s")
                    time.sleep(wait)
                    delay *= 2
                    continue
                if e.code == 401:
                    raise ClaudeError("Claude API 401: the API key is wrong or revoked")
                raise ClaudeError(f"Claude API error {e.code}: {detail}")
            except (urllib.error.URLError, TimeoutError, ConnectionError) as e:
                if attempt < 4:
                    self.log(f"  Claude API not reachable ({e}), retrying in {delay:.0f} s")
                    time.sleep(delay)
                    delay *= 2
                    continue
                raise ClaudeError(f"Claude API not reachable: {e}")
        usage = out.get("usage") or {}
        with self._lock:
            self.usage["calls"] += 1
            self.usage["input_tokens"] += int(usage.get("input_tokens", 0) or 0)
            self.usage["output_tokens"] += int(usage.get("output_tokens", 0) or 0)
        stop = out.get("stop_reason")
        text = "".join(b.get("text", "") for b in out.get("content", []) if b.get("type") == "text")
        if stop == "max_tokens":
            raise ClaudeError("the answer was cut off at max_tokens; raise --max-tokens")
        if stop == "refusal" or not text.strip():
            raise ClaudeError(f"no text in the answer (stop_reason={stop})")
        return text

    def _cli(self, prompt, model):
        cmd = [self.cli_path, "-p", "--output-format", "text"]
        if model:
            cmd += ["--model", model]
        try:
            res = subprocess.run(cmd, input=prompt, capture_output=True, text=True, encoding="utf-8",
                                 errors="replace", cwd=self.cwd, timeout=self.timeout)
        except subprocess.TimeoutExpired:
            raise ClaudeError(f"claude CLI timed out after {self.timeout} s")
        with self._lock:
            self.usage["calls"] += 1
        if res.returncode != 0:
            raise ClaudeError(f"claude CLI failed: {(res.stderr or res.stdout).strip()[:400]}")
        return res.stdout
