import base64
import hashlib
import json
import os
import pathlib
import posixpath
import socket
import stat
import sys
import threading
import time

import paramiko

BASE = pathlib.Path(sys.argv[1])
ROOT = BASE / "lab"
ROOT.mkdir(exist_ok=True)
STARTED = time.monotonic()
PASSWORD = "fixture-password"
CHANNELS = set()
FIFO_PATH = "/mixed-tree/updates.pipe"
CHANGED_TYPE_PATH = "/changed-tree/was-regular.txt"
CLIENT_KEY = paramiko.RSAKey.generate(2048)
CLIENT_KEY.write_private_key_file(str(ROOT / "client.pem"), password=PASSWORD)


class RegularFileHandle(paramiko.SFTPHandle):
    def stat(self):
        return paramiko.SFTPAttributes.from_stat(os.fstat(self.readfile.fileno()))

class ResumeHandle(RegularFileHandle):
    def __init__(self, flags, transport):
        super().__init__(flags)
        self.transport = transport

    def disconnect_once(self, offset, direction):
        marker = ROOT / ("cut-" + direction)
        if offset >= 1024 * 1024 and marker.exists():
            marker.unlink()
            self.transport.close()
            return True
        return False

    def read(self, offset, length):
        if self.disconnect_once(offset, "read"):
            return paramiko.SFTP_FAILURE
        return super().read(offset, length)

    def write(self, offset, data):
        if self.disconnect_once(offset, "write"):
            return paramiko.SFTP_FAILURE
        return super().write(offset, data)

class SequentialResumeHandle(ResumeHandle):
    def stat(self):
        return paramiko.SFTP_OP_UNSUPPORTED


class Files(paramiko.SFTPServerInterface):
    def __init__(self, server, *args, **kwargs):
        super().__init__(server, *args, **kwargs)
        self.root = server.root.resolve()
        self.name = server.name
        self.transport = server.transport

    def local(self, value):
        path = posixpath.normpath("/" + value.lstrip("/"))
        parts = path.strip("/").split("/") if path != "/" else []
        if any("\\" in part or ":" in part for part in parts):
            raise PermissionError("invalid name")
        target = self.root.joinpath(*parts).resolve()
        target.relative_to(self.root)
        return target

    def canonicalize(self, path):
        if path == "/test-alias":
            return "/alias-target"
        return posixpath.normpath("/" + path.lstrip("/"))

    def failure(self, error):
        return paramiko.SFTPServer.convert_errno(getattr(error, "errno", None) or 13)

    def list_folder(self, path):
        try:
            with (ROOT / f"{self.name}.listings").open("a", encoding="utf-8") as log:
                log.write("list\n")
            if path == "/mixed-tree/denied" and not (ROOT / "allow-mixed-list").exists():
                return paramiko.SFTP_PERMISSION_DENIED
            result = []
            if path == "/":
                link = paramiko.SFTPAttributes()
                link.filename = "test-alias"
                link.st_mode = stat.S_IFLNK | 0o777
                result.append(link)
            for entry in self.local(path).iterdir():
                attr = paramiko.SFTPAttributes.from_stat(entry.lstat(), entry.name)
                if posixpath.join(path, entry.name) == FIFO_PATH:
                    attr.st_mode = stat.S_IFIFO | 0o600
                result.append(attr)
            return result
        except OSError as error:
            return self.failure(error)

    def stat(self, path):
        try:
            attr = paramiko.SFTPAttributes.from_stat(self.local(path).stat())
            if path in (FIFO_PATH, CHANGED_TYPE_PATH):
                attr.st_mode = stat.S_IFIFO | 0o600
            return attr
        except OSError as error:
            return self.failure(error)

    lstat = stat

    def chattr(self, path, attr):
        try:
            if posixpath.dirname(path) == "/deny-time" and attr.st_mtime is not None:
                return paramiko.SFTP_PERMISSION_DENIED
            paramiko.SFTPServer.set_file_attr(str(self.local(path)), attr)
            return paramiko.SFTP_OK
        except OSError as error:
            return self.failure(error)

    def open(self, path, flags, attr):
        try:
            if path in (FIFO_PATH, CHANGED_TYPE_PATH):
                (ROOT / "attempted-special-open").touch()
                return paramiko.SFTP_FAILURE
            descriptor = os.open(self.local(path), flags | os.O_BINARY, 0o600)
            mode = "r+b" if flags & os.O_RDWR else "wb" if flags & os.O_WRONLY else "rb"
            stream = os.fdopen(descriptor, mode)
            # Exercise both full SFTP file handles and servers that omit FSTAT.
            handle = paramiko.SFTPHandle(flags) if path == "/no-seek.log" else RegularFileHandle(flags)
            if path.startswith("/resume/"):
                handle_type = SequentialResumeHandle if path == "/resume/stream.bin" else ResumeHandle
                handle = handle_type(flags, self.transport)
            handle.readfile = stream
            handle.writefile = stream
            return handle
        except OSError as error:
            return self.failure(error)

    def mkdir(self, path, attr):
        try:
            self.local(path).mkdir()
            return paramiko.SFTP_OK
        except OSError as error:
            return self.failure(error)

    def remove(self, path):
        try:
            if posixpath.dirname(path) == "/retain-backup" and path.endswith(".part.original"):
                return paramiko.SFTP_PERMISSION_DENIED
            self.local(path).unlink()
            return paramiko.SFTP_OK
        except OSError as error:
            return self.failure(error)

    def rmdir(self, path):
        try:
            self.local(path).rmdir()
            return paramiko.SFTP_OK
        except OSError as error:
            return self.failure(error)

    def rename(self, oldpath, newpath):
        try:
            if oldpath.endswith(".part") and newpath == "/reject-save.conf":
                return paramiko.SFTP_PERMISSION_DENIED
            if oldpath.endswith(".part") and newpath in {"/concurrent/same.txt", "/drafts/raced-at-rename.txt"}:
                self.local(newpath).write_bytes(b"other writer")
                return paramiko.SFTP_FAILURE
            self.local(oldpath).rename(self.local(newpath))
            return paramiko.SFTP_OK
        except OSError as error:
            return self.failure(error)

    def posix_rename(self, oldpath, newpath):
        try:
            if newpath == "/deny-atomic.txt":
                return paramiko.SFTP_PERMISSION_DENIED
            self.local(oldpath).replace(self.local(newpath))
            return paramiko.SFTP_OK
        except OSError as error:
            return self.failure(error)


class Host(paramiko.ServerInterface):
    def __init__(self, name, root):
        self.name = name
        self.root = root
        self.restricted = False

    def get_allowed_auths(self, username):
        return "password,publickey"

    def check_auth_password(self, username, password):
        self.restricted = username == "restricted"
        return paramiko.AUTH_SUCCESSFUL if username in {"tester", "restricted"} and password == PASSWORD else paramiko.AUTH_FAILED

    def check_auth_publickey(self, username, key):
        return paramiko.AUTH_SUCCESSFUL if username == "tester" and key == CLIENT_KEY else paramiko.AUTH_FAILED

    def check_channel_request(self, kind, chanid):
        return paramiko.OPEN_SUCCEEDED if kind == "session" else paramiko.OPEN_FAILED_ADMINISTRATIVELY_PROHIBITED

    def check_channel_pty_request(self, channel, term, width, height, pixelwidth, pixelheight, modes):
        return not self.restricted

    def check_channel_window_change_request(self, channel, width, height, pixelwidth, pixelheight):
        return True

    def check_channel_shell_request(self, channel):
        if self.restricted:
            return False
        threading.Thread(target=self.shell, args=(channel,), daemon=True).start()
        return True

    def shell(self, channel):
        prompt = f"\x1b[32mtester@{self.name}\x1b[0m:~$ "
        try:
            channel.send(f"\r\n{self.name} · SSH/SFTP integration fixture\r\n{prompt}".encode())
            text = b""
            while data := channel.recv(4096):
                for byte in data:
                    if byte in (10, 13):
                        command = text.decode(errors="replace").strip()
                        text = b""
                        if command == "exit":
                            channel.send_exit_status(0)
                            channel.close()
                            return
                        response = command[5:] if command.startswith("echo ") else "/" if command == "pwd" else self.name if command == "hostname" else ""
                        channel.send(f"\r\n{response}\r\n{prompt}".encode())
                    elif byte in (8, 127):
                        text = text[:-1]
                        channel.send(b"\b \b")
                    elif len(text) < 4096:
                        text += bytes([byte])
                        channel.send(bytes([byte]))
        except (OSError, EOFError):
            return

    def check_channel_exec_request(self, channel, command):
        if self.restricted:
            return False
        payload = command.decode()
        if "[[CPU]]" in payload:
            seconds = max(1, int(time.monotonic() - STARTED))
            log = ROOT / f"{self.name}.samples"
            with open(log, "a", encoding="utf-8") as file:
                file.write("fast\n")
            output = f"""[[HOST]]
{self.name}
Linux 6.8.0-test
[[CPU]]
cpu {500 + seconds * 100} 5 {105 + seconds * 35} {12000 + seconds * 400} 14 2 3 1
cpu0 1 2 3 4
cpu1 1 2 3 4
[[MEM]]
MemTotal: 8388608 kB
MemAvailable: {4900000 + (seconds % 8) * 20000} kB
SwapTotal: 1048576 kB
SwapFree: 1024000 kB
[[LOAD]]
0.24 0.16 0.12 1/100 100
[[UP]]
{200000 + seconds}.11 23000.00
[[NET]]
eth0: {100000 + seconds * 192840} 1 0 0 0 0 0 0 {200000 + seconds * 84210} 0 0 0 0 0 0 0
lo: 10 1 0 0 0 0 0 0 10 1 0 0 0 0 0 0
[[END]]
"""
        elif "df -Pk -l" in payload:
            output = "Filesystem 1024-blocks Used Available Capacity Mounted on\n/dev/test 62914560 22112000 40802560 36% /\n/dev/data 10485760 2097152 8388608 20% /data\n"
        else:
            return False

        def finish():
            time.sleep(0.025)
            try:
                channel.sendall(output.encode())
                channel.send_exit_status(0)
                channel.shutdown_write()
                channel.close()
            except (OSError, EOFError):
                pass

        threading.Thread(target=finish, daemon=True).start()
        return True


class PosixRenameServer(paramiko.SFTPServer):
    def _send_server_version(self):
        kind, data = self._read_packet()
        if kind != paramiko.sftp.CMD_INIT:
            raise ValueError("Expected SFTP init")
        version = paramiko.Message()
        version.add_int(3)
        version.add_string("posix-rename@openssh.com")
        version.add_string("1")
        self._send_packet(paramiko.sftp.CMD_VERSION, version)
        return int.from_bytes(data[:4], "big")


def client_loop(sock, key, name, root):
    transport = paramiko.Transport(sock)
    transport.add_server_key(key)
    transport.set_subsystem_handler("sftp", PosixRenameServer if name == "db-01" else paramiko.SFTPServer, Files)
    channels = []
    try:
        host = Host(name, root)
        host.transport = transport
        transport.start_server(server=host)
        while transport.is_active():
            channel = transport.accept(0.5)
            if channel is not None:
                channels.append(channel)
            channels = [item for item in channels if not item.closed]
    except (OSError, EOFError, paramiko.SSHException):
        pass
    finally:
        transport.close()


def listener(sock, key, name, root):
    while True:
        client, _ = sock.accept()
        threading.Thread(target=client_loop, args=(client, key, name, root), daemon=True).start()


config = {}
for name in ("web-01", "db-01"):
    root = ROOT / name
    root.mkdir(exist_ok=True)
    (root / "alias-target").write_text("fixture", encoding="utf-8")
    key = paramiko.RSAKey.generate(2048)
    server_socket = socket.socket()
    server_socket.bind(("127.0.0.1", 0))
    server_socket.listen()
    config[name] = {"port": server_socket.getsockname()[1],
                    "fingerprint": "SHA256:" + base64.b64encode(hashlib.sha256(key.asbytes()).digest()).decode().rstrip("=")}
    threading.Thread(target=listener, args=(server_socket, key, name, root), daemon=True).start()

(ROOT / "lab-info.json").write_text(json.dumps(config), encoding="utf-8")
(ROOT / "ready").touch()
threading.Event().wait()

