import argparse
import http.client
import ssl
from http.server import BaseHTTPRequestHandler
from http.server import ThreadingHTTPServer
from pathlib import Path

ROUTES = {
    ("PUT", "/tika/rmeta/text"): ("tika", 9998, "/rmeta/text"),
    ("POST", "/gotenberg/forms/libreoffice/convert"): (
        "gotenberg",
        3000,
        "/forms/libreoffice/convert",
    ),
    ("POST", "/gotenberg/forms/chromium/convert/html"): (
        "gotenberg",
        3000,
        "/forms/chromium/convert/html",
    ),
    ("POST", "/gotenberg/forms/pdfengines/merge"): (
        "gotenberg",
        3000,
        "/forms/pdfengines/merge",
    ),
}
FORWARDED = (
    "Content-Type",
    "Content-Disposition",
    "Accept",
    "X-Tika-OCRskipOcr",
    "X-Tika-PDFOcrStrategy",
    "X-Correlation-ID",
    "Gotenberg-Trace",
)
MAXIMUM_BYTES = 64 * 1024 * 1024


class Relay(BaseHTTPRequestHandler):
    def log_message(self, *args):
        return

    def do_GET(self):
        if self.path != "/health":
            self.send_error(404)
            return
        status = 200
        for host, port, path in (
            ("tika", 9998, "/version"),
            ("gotenberg", 3000, "/health"),
        ):
            connection = http.client.HTTPConnection(host, port, timeout=3)
            try:
                connection.request("GET", path)
                reply = connection.getresponse()
                if reply.status != 200:
                    status = 503
                reply.read(4096)
            except OSError:
                status = 503
            finally:
                connection.close()
        self.send_response(status)
        self.end_headers()

    def do_PUT(self):
        self.forward()

    def do_POST(self):
        self.forward()

    def forward(self):
        route = ROUTES.get((self.command, self.path))
        if route is None:
            self.send_error(404)
            return
        try:
            length = int(self.headers.get("Content-Length", "-1"))
        except ValueError:
            length = -1
        if not 0 <= length <= MAXIMUM_BYTES or self.headers.get("Transfer-Encoding"):
            self.send_error(413)
            return
        self.connection.settimeout(120)
        body = self.rfile.read(length)
        if len(body) != length:
            self.send_error(400)
            return
        host, port, path = route
        upstream = http.client.HTTPConnection(host, port, timeout=120)
        try:
            headers = {
                name: self.headers[name] for name in FORWARDED if name in self.headers
            }
            upstream.request(self.command, path, body=body, headers=headers)
            reply = upstream.getresponse()
            response = reply.read(MAXIMUM_BYTES + 1)
            if len(response) > MAXIMUM_BYTES:
                self.send_error(502)
                return
            self.send_response(reply.status)
            self.send_header(
                "Content-Type",
                reply.getheader("Content-Type", "application/octet-stream"),
            )
            self.send_header("Content-Length", str(len(response)))
            self.end_headers()
            self.wfile.write(response)
        except (OSError, http.client.HTTPException):
            self.send_error(502)
        finally:
            upstream.close()


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--tls", type=Path, required=True)
    args = parser.parse_args()
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.minimum_version = ssl.TLSVersion.TLSv1_2
    context.load_cert_chain(args.tls / "server.crt", args.tls / "server.key")
    server = ThreadingHTTPServer(("0.0.0.0", 8443), Relay)
    server.socket = context.wrap_socket(server.socket, server_side=True)
    server.serve_forever()
