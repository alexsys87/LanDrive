"""Test FTP/FTPS server for CI (pyftpdlib): python ftpd.py <root> <port> plain|tls [certfile]."""
import sys
from pyftpdlib.authorizers import DummyAuthorizer
from pyftpdlib.handlers import FTPHandler, TLS_FTPHandler
from pyftpdlib.servers import ThreadedFTPServer

root, port, mode = sys.argv[1], int(sys.argv[2]), sys.argv[3]
authorizer = DummyAuthorizer()
authorizer.add_user("ftpuser", "ftppass", root, perm="elradfmwMT")
handler = TLS_FTPHandler if mode == "tls" else FTPHandler
if mode == "tls":
    handler.certfile = sys.argv[4]
handler.authorizer = authorizer
handler.passive_ports = range(30000 + (100 if mode == "tls" else 0), 30100 + (100 if mode == "tls" else 0))
ThreadedFTPServer(("127.0.0.1", port), handler).serve_forever()
