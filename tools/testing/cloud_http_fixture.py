import http.server
import json
import ssl
import sys
import uuid
import io
from pathlib import Path

ROOT = Path(sys.argv[1])


class Handler(http.server.BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def send(self, status, content, media="application/json", headers=None):
        self.send_response(status)
        self.send_header("Content-Type", media)
        self.send_header("Content-Length", str(len(content)))
        for key, value in (headers or {}).items():
            self.send_header(key, value)
        self.end_headers()
        self.wfile.write(content)

    def do_POST(self):
        length = int(self.headers.get("Content-Length", "0"))
        if not 0 < length <= 4_000_000:
            self.send(413, b"{}")
            return
        content = self.rfile.read(length)
        with (ROOT / "calls.jsonl").open("a") as output:
            output.write(json.dumps({"method": "POST"}) + "\n")
        mode = (ROOT / "mode").read_text().strip()
        if mode == "throttle":
            self.send(429, b"{}", headers={"Retry-After": "2"})
            return
        if mode == "ambiguous":
            self.connection.close()
            return
        operation = str(uuid.uuid4())
        if content.startswith(b"%PDF-"):
            import pikepdf
            with pikepdf.open(io.BytesIO(content)) as pdf:
                pages = len(pdf.pages)
        else:
            from PIL import Image
            with Image.open(io.BytesIO(content)) as image:
                pages = getattr(image, "n_frames", 1)
        from urllib.parse import parse_qs, urlsplit
        selected = parse_qs(urlsplit(self.path).query).get("pages")
        if selected:
            pages = int(selected[0].split("-")[-1])
        (ROOT / (operation + ".json")).write_text(json.dumps({"pages": pages}))
        self.send(202, b"{}", headers={"Operation-Location":
            "https://azure-fixture/documentintelligence/documentModels/prebuilt-read/analyzeResults/"
            + operation + "?api-version=2024-11-30", "Retry-After": "1"})

    def do_GET(self):
        with (ROOT / "calls.jsonl").open("a") as output:
            output.write(json.dumps({"method": "GET", "path": self.path}) + "\n")
        operation = self.path.split("/analyzeResults/")[-1].split("/")[0].split("?")[0]
        if not (ROOT / (operation + ".json")).is_file():
            self.send(404, b"{}")
            return
        mode = (ROOT / "mode").read_text().strip()
        pages = json.loads((ROOT / (operation + ".json")).read_text())["pages"]
        if mode == "unavailable":
            self.send(503, b"{}", headers={"Retry-After": "2"})
        elif "/pdf?" in self.path:
            import pikepdf
            with pikepdf.open(ROOT / "searchable.pdf") as source, pikepdf.Pdf.new() as output:
                for _ in range(pages):
                    output.pages.append(source.pages[0])
                buffer = io.BytesIO()
                output.save(buffer)
            self.send(200, buffer.getvalue(), "application/pdf")
        elif mode == "pending":
            self.send(200, b'{"status":"running"}', headers={"Retry-After": "1"})
        else:
            self.send(200, json.dumps({"status": "succeeded", "analyzeResult": {
                "modelId": "prebuilt-read", "apiVersion": "2024-11-30",
                "content": "\n".join(["Invoice 12345"]*pages), "pages": [{"pageNumber": n} for n in range(1,pages+1)]}}).encode())


server = http.server.ThreadingHTTPServer(("0.0.0.0", 443), Handler)
context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
context.load_cert_chain("/certs/azure-fixture.crt", "/keys/azure-fixture.key")
server.socket = context.wrap_socket(server.socket, server_side=True)
server.serve_forever()
