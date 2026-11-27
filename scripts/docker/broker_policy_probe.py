import json
import os
import socket
import ssl
import sys


def read_response(stream):
    line = stream.readline(4097)
    if not line.endswith(b"\r\n") or len(line) > 4096:
        raise RuntimeError("Invalid broker metadata response")
    kind, value = line[:1], line[1:-2]
    if kind == b"-":
        raise RuntimeError("Broker metadata command rejected")
    if kind == b"+":
        return value.decode("utf-8")
    if kind == b":":
        return int(value)
    count = int(value)
    if count == -1:
        return None
    if not 0 <= count <= 10000:
        raise RuntimeError("Broker metadata response exceeds limit")
    if kind == b"$":
        data = stream.read(count)
        if len(data) != count or stream.read(2) != b"\r\n":
            raise RuntimeError("Truncated broker metadata response")
        return data.decode("utf-8")
    if kind == b"*":
        return [read_response(stream) for _ in range(count)]
    raise RuntimeError("Unsupported broker metadata response")


def metadata(stream, request_stream):
    def command(*parts):
        parts = [p if isinstance(p, bytes) else str(p).encode() for p in parts]
        stream.write(
            b"*"
            + str(len(parts)).encode()
            + b"\r\n"
            + b"".join(
                b"$" + str(len(p)).encode() + b"\r\n" + p + b"\r\n" for p in parts
            )
        )
        stream.flush()
        return read_response(stream)

    password = sys.stdin.buffer.readline(1025).strip()
    if not password or len(password) > 1024:
        raise RuntimeError("Invalid broker probe credential")
    if command("AUTH", "policy_probe", password) != "OK":
        raise RuntimeError("Broker probe authentication failed")
    exists = command("EXISTS", request_stream)
    return {
        "EXISTS": exists,
        "XLEN": command("XLEN", request_stream) if exists else 0,
        "XINFO": command("XINFO", "GROUPS", request_stream) if exists else [],
    }


def main():
    context = ssl.create_default_context(cafile="/ca.pem")
    with (
        socket.create_connection(("g5-broker", 6379), timeout=8) as raw,
        context.wrap_socket(raw, server_hostname="g5-broker") as tls,
        tls.makefile("rwb") as stream,
    ):
        result = metadata(stream, os.environ["REQUEST_STREAM"])
    print(json.dumps(result))


if __name__ == "__main__":
    try:
        main()
    except (OSError, RuntimeError, ValueError, KeyError):
        sys.stderr.write("Broker metadata probe failed; private output suppressed\n")
        sys.exit(2)
