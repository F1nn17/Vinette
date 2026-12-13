#!/usr/bin/env python3
"""A stand-in for an identity provider's token check, for the Vinette dev and test mail server.

Dovecot (oauth2 passdb, introspection_mode = auth) calls GET /introspect with `Authorization: Bearer <token>`.
Tokens here are `ok:<address>` (valid, belongs to <address>) or anything else (refused, like an expired or forged token).
Listens on 127.0.0.1 inside the container only; it is not part of Vinette.
"""
import json
from http.server import BaseHTTPRequestHandler, HTTPServer


class Handler(BaseHTTPRequestHandler):
    def do_GET(self):
        header = self.headers.get("Authorization", "")
        token = header[7:] if header.startswith("Bearer ") else ""
        if self.path.startswith("/introspect") and token.startswith("ok:") and "@" in token:
            body = json.dumps({"active": True, "email": token[3:]}).encode()
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
        else:
            body = b'{"active": false}'
            self.send_response(401)
            self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, *args):
        pass


HTTPServer(("127.0.0.1", 8089), Handler).serve_forever()
