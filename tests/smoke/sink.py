#!/usr/bin/env python3
# Webhook sink for the smoke run: appends each POST body as one line to the file named on the
# command line and answers 200. With a third argument, a file holding a status code, it answers
# that instead while the file has content, with a Location header for a 3xx, and keeps nothing.
# The redirect target itself always accepts, so a hop that keeps the POST can be seen to arrive.
# Usage: sink.py PORT FILE [STATUSFILE]
import os, sys
from http.server import BaseHTTPRequestHandler, HTTPServer

port, path = int(sys.argv[1]), sys.argv[2]
status_file = sys.argv[3] if len(sys.argv) > 3 else None

class Hook(BaseHTTPRequestHandler):
    def do_POST(self):
        body = self.rfile.read(int(self.headers.get('Content-Length', 0)))
        status = 200
        if status_file and os.path.exists(status_file):
            with open(status_file) as f:
                wanted = f.read().strip()
            if wanted and self.path != '/moved':
                status = int(wanted)
        if status < 300:
            with open(path, 'ab') as f:
                f.write(body.replace(b'\n', b' ') + b'\n')
        self.send_response(status)
        if 300 <= status < 400:
            self.send_header('Location', 'http://127.0.0.1:%d/moved' % port)
        self.end_headers()

    def log_message(self, *args):
        pass

HTTPServer(('127.0.0.1', port), Hook).serve_forever()
