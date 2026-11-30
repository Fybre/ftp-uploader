"""Loopback-only FTP/FTPS/SFTP servers for the C# integration checks.

Requires pyftpdlib, pyopenssl, paramiko, cryptography. Never use these test
credentials or ephemeral certificates outside this harness.
"""
import base64
import datetime
import hashlib
import json
import logging
import os
from pathlib import Path
import socket
import sys
import threading
import time

from cryptography import x509
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import rsa
from cryptography.x509.oid import NameOID
import paramiko
from pyftpdlib.authorizers import DummyAuthorizer
from pyftpdlib.handlers import FTPHandler, TLS_FTPHandler
from pyftpdlib.ioloop import IOLoop
from pyftpdlib.servers import FTPServer

logging.basicConfig(level=logging.WARNING)
root = Path(sys.argv[1]).resolve()
root.mkdir(parents=True, exist_ok=True)
key = rsa.generate_private_key(public_exponent=65537, key_size=2048)
name = x509.Name([x509.NameAttribute(NameOID.COMMON_NAME, "localhost")])
now = datetime.datetime.now(datetime.timezone.utc)
cert = (x509.CertificateBuilder().subject_name(name).issuer_name(name).public_key(key.public_key())
        .serial_number(x509.random_serial_number()).not_valid_before(now - datetime.timedelta(days=1))
        .not_valid_after(now + datetime.timedelta(days=2)).sign(key, hashes.SHA256()))
cert_path = root / "certificate.pem"
cert_path.write_bytes(cert.public_bytes(serialization.Encoding.PEM) + key.private_bytes(
    serialization.Encoding.PEM, serialization.PrivateFormat.TraditionalOpenSSL, serialization.NoEncryption()))
authorizer = DummyAuthorizer()
authorizer.add_user("relay-test", "local-test-only", str(root), perm="elradfmwMT")

class Plain(FTPHandler):
    pass
Plain.authorizer = authorizer
class Explicit(TLS_FTPHandler):
    pass
Explicit.authorizer = authorizer
Explicit.certfile = str(cert_path)
Explicit.tls_control_required = True
Explicit.tls_data_required = True
class Implicit(Explicit):
    def handle(self):
        self.secure_connection(self.ssl_context)
        super().handle()

manifest = {"password": "local-test-only", "tls": cert.fingerprint(hashes.SHA256()).hex(":")}
servers = []
for protocol, handler in [("Ftp", Plain), ("FtpsExplicit", Explicit), ("FtpsImplicit", Implicit)]:
    loop = IOLoop()
    server = FTPServer(("127.0.0.1", 0), handler, ioloop=loop)
    servers.append(server)
    manifest[protocol] = server.socket.getsockname()[1]
    threading.Thread(target=server.serve_forever, kwargs={"timeout": 0.1, "handle_exit": False}, daemon=True).start()

host_key = paramiko.RSAKey.generate(2048)
manifest["ssh"] = "ssh-rsa 2048 " + base64.b64encode(hashlib.sha256(host_key.asbytes()).digest()).decode().rstrip("=")

class Auth(paramiko.ServerInterface):
    def check_auth_password(self, username, password):
        return paramiko.AUTH_SUCCESSFUL if username == "relay-test" and password == manifest["password"] else paramiko.AUTH_FAILED
    def get_allowed_auths(self, username):
        return "password"
    def check_channel_request(self, kind, chanid):
        return paramiko.OPEN_SUCCEEDED if kind == "session" else paramiko.OPEN_FAILED_ADMINISTRATIVELY_PROHIBITED

class SFTP(paramiko.SFTPServerInterface):
    def local(self, path):
        result = (root / path.lstrip("/")).resolve()
        if not result.is_relative_to(root):
            raise PermissionError("Outside test root")
        return result
    def canonicalize(self, path):
        return "/" + self.local(path).relative_to(root).as_posix().strip(".")
    def list_folder(self, path):
        try:
            result = []
            for file in self.local(path).iterdir():
                attr = paramiko.SFTPAttributes.from_stat(file.stat())
                attr.filename = file.name
                result.append(attr)
            return result
        except OSError as exc:
            return paramiko.SFTPServer.convert_errno(exc.errno)
    def stat(self, path):
        try:
            return paramiko.SFTPAttributes.from_stat(self.local(path).stat())
        except OSError as exc:
            return paramiko.SFTPServer.convert_errno(exc.errno)
    lstat = stat
    def open(self, path, flags, attr):
        try:
            fd = os.open(self.local(path), flags | getattr(os, "O_BINARY", 0), 0o600)
            mode = "r+b" if flags & os.O_RDWR else "wb" if flags & os.O_WRONLY else "rb"
            stream = os.fdopen(fd, mode)
            handle = paramiko.SFTPHandle(flags)
            handle.readfile = stream
            handle.writefile = stream
            return handle
        except OSError as exc:
            return paramiko.SFTPServer.convert_errno(exc.errno)
    def remove(self, path):
        try:
            self.local(path).unlink()
            return paramiko.SFTP_OK
        except OSError as exc:
            return paramiko.SFTPServer.convert_errno(exc.errno)
    def rename(self, oldpath, newpath):
        try:
            os.replace(self.local(oldpath), self.local(newpath))
            return paramiko.SFTP_OK
        except OSError as exc:
            return paramiko.SFTPServer.convert_errno(exc.errno)
    posix_rename = rename
    def mkdir(self, path, attr):
        try:
            self.local(path).mkdir()
            return paramiko.SFTP_OK
        except OSError as exc:
            return paramiko.SFTPServer.convert_errno(exc.errno)
    def chattr(self, path, attr):
        return paramiko.SFTP_OK

listener = socket.socket()
listener.bind(("127.0.0.1", 0))
listener.listen(10)
manifest["Sftp"] = listener.getsockname()[1]
def serve_ssh(client):
    transport = paramiko.Transport(client)
    try:
        transport.add_server_key(host_key)
        transport.set_subsystem_handler("sftp", paramiko.SFTPServer, SFTP)
        transport.start_server(server=Auth())
        while transport.is_active():
            time.sleep(0.05)
    finally:
        transport.close()
def accept_ssh():
    while True:
        client, _ = listener.accept()
        threading.Thread(target=serve_ssh, args=(client,), daemon=True).start()
threading.Thread(target=accept_ssh, daemon=True).start()
(root / "servers.json").write_text(json.dumps(manifest))
print("Loopback test servers ready", flush=True)
try:
    while not (root / "stop").exists():
        time.sleep(0.1)
finally:
    for server in servers:
        server.close_all()
    listener.close()
