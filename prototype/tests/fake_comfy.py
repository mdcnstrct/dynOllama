"""Fake ComfyUI: /upload/image, /prompt, /history/<id>, /view, /free."""
import io, json, threading, urllib.parse
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from PIL import Image
def png(w, h, color):
    b = io.BytesIO(); Image.new("RGB", (w, h), color).save(b, "PNG"); return b.getvalue()
STATE = {"uploads": [], "prompts": [], "history_calls": 0, "free": 0}
class H(BaseHTTPRequestHandler):
    def log_message(self, *a): pass
    def send(self, code, body, ctype="application/json"):
        data = body if isinstance(body, bytes) else json.dumps(body).encode()
        self.send_response(code); self.send_header("Content-Type", ctype); self.send_header("Content-Length", str(len(data))); self.end_headers(); self.wfile.write(data)
    def do_POST(self):
        body = self.rfile.read(int(self.headers.get("Content-Length", 0)))
        if self.path == "/upload/image":
            assert self.headers["Content-Type"].startswith("multipart/form-data; boundary=")
            head, _, rest = body.partition(b'filename="'); name = rest.split(b'"')[0].decode()
            img = rest.split(b"\r\n\r\n", 1)[1].rsplit(b"\r\n--", 1)[0]
            assert b'name="type"\r\n\r\ninput' in body
            ctype = rest.split(b"Content-Type: ")[1].split(b"\r\n")[0].decode()
            STATE["uploads"].append((name, len(img), ctype, img[:4])); return self.send(200, {"name": name, "subfolder": "", "type": "input"})
        if self.path == "/prompt":
            prompt = json.loads(body)["prompt"]; STATE["prompts"].append(prompt)
            if any(n["class_type"] == "BadNode" for n in prompt.values()):
                return self.send(400, {"error": {"type": "prompt_outputs_failed_validation", "message": "Prompt outputs failed validation", "details": ""},
                                       "node_errors": {"4": {"errors": [{"message": "Value not in list", "details": "ckpt_name: 'x.safetensors' not in []"}], "class_type": "CheckpointLoaderSimple"}}})
            STATE["history_calls"] = 0; return self.send(200, {"prompt_id": "abc", "number": 1, "node_errors": {}})
        if self.path == "/free":
            STATE["free"] += 1; return self.send(200, b"", "text/plain")
        self.send(404, {"error": "not found"})
    def do_GET(self):
        url = urllib.parse.urlparse(self.path)
        if url.path == "/history/abc":
            STATE["history_calls"] += 1
            if STATE["history_calls"] < 2: return self.send(200, {})          # still running
            prompt = STATE["prompts"][-1]
            if any(n["class_type"] == "FailNode" for n in prompt.values()):
                return self.send(200, {"abc": {"outputs": {}, "status": {"status_str": "error", "completed": False, "messages": [
                    ["execution_start", {"prompt_id": "abc"}], ["execution_error", {"node_id": next(i for i, n in prompt.items() if n["class_type"] == "FailNode"), "node_type": "FailNode", "exception_message": "CUDA out of memory\n"}]]}}})
            if any(n["class_type"] == "NoOutput" for n in prompt.values()):
                return self.send(200, {"abc": {"outputs": {}, "status": {"status_str": "success", "completed": True, "messages": []}}})
            return self.send(200, {"abc": {"outputs": {
                "12": {"images": [{"filename": "preview.png", "subfolder": "", "type": "temp"}]},
                "9": {"images": [{"filename": "ComfyUI_00001_.png", "subfolder": "", "type": "output"},
                                 {"filename": "ComfyUI_00002_.png", "subfolder": "", "type": "output"}]}},
                "status": {"status_str": "success", "completed": True, "messages": []}}})
        if url.path == "/view":
            q = urllib.parse.parse_qs(url.query); assert q["type"][0] == "output", q
            return self.send(200, png(64, 32, "red"), "image/png")
        self.send(404, {"error": "not found"})
def start():
    s = ThreadingHTTPServer(("127.0.0.1", 0), H); threading.Thread(target=s.serve_forever, daemon=True).start()
    return "http://127.0.0.1:%d" % s.server_address[1]
