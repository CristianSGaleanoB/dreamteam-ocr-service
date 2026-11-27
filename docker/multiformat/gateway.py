"""Internal conversion TLS gateway. Security draft: requires responsible review.

Uses the qualification relay's four routes and headers, with bounded concurrent
requests and request/response sizes. No credentials are generated or logged.
"""
import argparse
import http.client
import ssl
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

ROUTES = {
    ('PUT', '/tika/rmeta/text'): ('tika', 9998, '/rmeta/text'),
    ('POST', '/gotenberg/forms/libreoffice/convert'): ('gotenberg', 3000, '/forms/libreoffice/convert'),
    ('POST', '/gotenberg/forms/chromium/convert/html'): ('gotenberg', 3000, '/forms/chromium/convert/html'),
    ('POST', '/gotenberg/forms/pdfengines/merge'): ('gotenberg', 3000, '/forms/pdfengines/merge'),
    ('POST', '/gotenberg/forms/pdfengines/convert'): ('gotenberg', 3000, '/forms/pdfengines/convert'),
}
HEADERS = ('Content-Type', 'Content-Disposition', 'Accept', 'X-Tika-OCRskipOcr',
           'X-Tika-PDFOcrStrategy', 'X-Correlation-ID', 'Gotenberg-Trace')
MAXIMUM_BYTES = 64 * 1024 * 1024


class BoundedServer(ThreadingHTTPServer):
    daemon_threads = True

    def __init__(self, *args, **kwargs):
        self.slots = threading.BoundedSemaphore(4)
        super().__init__(*args, **kwargs)

    def process_request(self, request, address):
        if not self.slots.acquire(blocking=False):
            self.shutdown_request(request)
            return
        try:
            super().process_request(request, address)
        except BaseException:
            self.slots.release()
            raise

    def process_request_thread(self, request, address):
        try:
            super().process_request_thread(request, address)
        finally:
            self.slots.release()


class Relay(BaseHTTPRequestHandler):
    def setup(self):
        self.request.settimeout(120)
        super().setup()

    def log_message(self, *args):
        # Documents, headers and TLS material must not enter deployment logs.
        pass

    def do_GET(self):
        if self.path != '/health':
            self.send_error(404)
            return
        status = 200
        for host, port, path in [('tika', 9998, '/version'), ('gotenberg', 3000, '/health')]:
            connection = http.client.HTTPConnection(host, port, timeout=3)
            try:
                connection.request('GET', path)
                reply = connection.getresponse()
                if reply.status != 200:
                    status = 503
                reply.read(4096)
            except (OSError, http.client.HTTPException):
                status = 503
            finally:
                connection.close()
        self.send_response(status)
        self.send_header('Content-Length', '0')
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
        lengths = self.headers.get_all('Content-Length', [])
        try:
            length = int(lengths[0]) if len(lengths) == 1 else -1
        except ValueError:
            length = -1
        if not 0 <= length <= MAXIMUM_BYTES or self.headers.get('Transfer-Encoding'):
            self.send_error(413)
            return
        body = self.rfile.read(length)
        if len(body) != length:
            self.send_error(400)
            return
        host, port, path = route
        connection = http.client.HTTPConnection(host, port, timeout=120)
        try:
            connection.request(self.command, path, body=body,
                               headers={name: self.headers[name] for name in HEADERS if name in self.headers})
            reply = connection.getresponse()
            response = reply.read(MAXIMUM_BYTES + 1)
            if len(response) > MAXIMUM_BYTES:
                self.send_error(502)
                return
            self.send_response(reply.status)
            self.send_header('Content-Type', reply.getheader('Content-Type', 'application/octet-stream'))
            self.send_header('Content-Length', str(len(response)))
            self.end_headers()
            self.wfile.write(response)
        except (OSError, http.client.HTTPException):
            self.send_error(502)
        finally:
            connection.close()


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--tls', type=Path, required=True)
    args = parser.parse_args()
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.minimum_version = ssl.TLSVersion.TLSv1_2
    context.load_cert_chain(args.tls / 'server.crt', args.tls / 'server.key')
    server = BoundedServer(('0.0.0.0', 8443), Relay)
    server.socket = context.wrap_socket(server.socket, server_side=True, do_handshake_on_connect=False)
    server.serve_forever()
