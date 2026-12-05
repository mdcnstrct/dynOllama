# Fake Ollama server for tests: /api/tags, /api/show and /api/chat with images (no real model)
# The answers for boxes and image operations come from JSON files the test writes to the temp folder.
import base64, io, json, os, sys, tempfile, time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from PIL import Image

TMP = tempfile.gettempdir()

VISION = {"qwen3.5:9b", "gemma4:12b", "qwen-fractions", "broken-json", "no-ops", "slow", "repeats"}
TEXT_ONLY = {"llama3.2:latest", "llama3.1:8b"}
TAGS = [
    {"name": "qwen3.5:9b", "size": 6600000000, "details": {"parameter_size": "9.7B"}},
    {"name": "llama3.2:latest", "size": 2000000000, "details": {"parameter_size": "3.2B"}},
    {"name": "gemma4:12b", "size": 8000000000, "details": {"parameter_size": "12B"}},
]


def scaled(values, gemma, fractions):
    """Canonical fractions x, y (pairs) -> model format: 0-1000, Gemma puts y first."""
    if fractions:
        return list(values)
    pairs = [(values[i], values[i + 1]) for i in range(0, len(values), 2)]
    if gemma:
        pairs = [(y, x) for x, y in pairs]
    return [round(v * 1000) for pair in pairs for v in pair]


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def send(self, code, obj):
        body = json.dumps(obj, ensure_ascii=False).encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        if self.path == "/api/tags":
            tags = json.load(open(os.path.join(TMP, "mock_tags.json"))) if os.path.exists(os.path.join(TMP, "mock_tags.json")) else TAGS
            return self.send(200, {"models": tags})
        self.send(404, {"error": "404 page not found"})

    def do_POST(self):
        req = json.loads(self.rfile.read(int(self.headers["Content-Length"])).decode("utf-8"))
        model = req.get("model")
        if self.path == "/api/show":
            if model in VISION:
                return self.send(200, {"capabilities": ["completion", "vision", "tools", "thinking"]})
            if model in TEXT_ONLY:
                return self.send(200, {"capabilities": ["completion", "tools"]})
            return self.send(404, {"error": "model '%s' not found" % model})
        if self.path != "/api/chat":
            return self.send(404, {"error": "404 page not found"})

        message = req["messages"][-1]
        img = Image.open(io.BytesIO(base64.b64decode(message["images"][0])))
        record = {k: v for k, v in req.items() if k != "messages"}
        record.update({"content": message["content"], "image_count": len(message["images"]),
                       "file_format": img.format, "size": list(img.size),
                       "base64_length": len(message["images"][0]),
                       "corner_pixel": list(img.convert("RGB").getpixel((2, 2)))})
        json.dump(record, open(os.path.join(TMP, "last_request.json"), "w", encoding="utf-8"), ensure_ascii=False)
        if model == "slow":
            time.sleep(3)

        props = (req.get("format") or {}).get("properties", {})
        if "objects" in props:
            box_key = list(props["objects"]["items"]["properties"])[0]
            boxes = json.load(open(os.path.join(TMP, "mock_boxes.json"), encoding="utf-8"))
            if model == "repeats":
                boxes = boxes + boxes
            objects = [{box_key: scaled(b["box"], "gemma" in model, model == "qwen-fractions"), "label": b["label"]}
                       for b in boxes]
            content = json.dumps({"objects": objects}, ensure_ascii=False)
        elif "operations" in props:
            op_props = props["operations"]["items"]["properties"]
            box_key = "box_2d" if "box_2d" in op_props else "bbox_2d"
            plan = json.load(open(os.path.join(TMP, "mock_ops.json"), encoding="utf-8"))
            gemma, fractions = "gemma" in model, model == "qwen-fractions"
            operations = []
            for op in plan["operations"]:
                item = {k: v for k, v in op.items() if k not in ("box", "points")}
                if "box" in op:
                    item[box_key] = scaled(op["box"], gemma, fractions)
                if "points" in op:
                    item["points"] = [scaled(p, gemma, fractions) for p in op["points"]]
                operations.append(item)
            content = json.dumps({"plan": plan.get("plan", ""), "operations": [] if model == "no-ops" else operations},
                                 ensure_ascii=False)
        else:
            content = "I see an image of %d x %d px. Question: %s" % (img.size[0], img.size[1], message["content"])
        if model == "broken-json":
            content = content[:25]
        self.send(200, {"model": model, "message": {"role": "assistant", "content": content}, "done": True})


ThreadingHTTPServer(("127.0.0.1", int(sys.argv[1])), Handler).serve_forever()
