"""Loopback-only SSH/SFTP fixture. Remote commands are matched, never executed."""
import pathlib
import shlex
import socket
import stat
import subprocess
import sys
import tempfile
import threading
import time

import paramiko


class LogHandle(paramiko.SFTPHandle):
    def read(self, offset, length):
        data = b"Jan  1 00:00:00 fixture postfix/qmgr[1]: FIX1: from=<test@example.invalid>\n"
        return data[offset:offset + length]


class Logs(paramiko.SFTPServerInterface):
    def list_folder(self, path):
        if path != "/var/log":
            return paramiko.SFTP_PERMISSION_DENIED
        files = []
        for name, mode in (("zimbra.log", stat.S_IFREG), ("maillog.1", stat.S_IFLNK),
                           ("unrelated", stat.S_IFREG)):
            entry = paramiko.SFTPAttributes()
            entry.filename = name
            entry.st_mode = mode | 0o400
            entry.st_mtime = 1767225600
            entry.st_size = 75
            files.append(entry)
        return files

    def open(self, path, flags, attr):
        if path != "/var/log/zimbra.log" or flags != 0:
            return paramiko.SFTP_PERMISSION_DENIED
        return LogHandle(flags)


class Fixture(paramiko.ServerInterface):
    def __init__(self, client_key, transport):
        self.client_key = client_key
        self.transport = transport

    def get_allowed_auths(self, username):
        return "publickey"

    def check_auth_publickey(self, username, key):
        if username == "fixture" and key == self.client_key:
            return paramiko.AUTH_SUCCESSFUL
        return paramiko.AUTH_FAILED

    def check_channel_request(self, kind, chanid):
        return paramiko.OPEN_SUCCEEDED if kind == "session" else paramiko.OPEN_FAILED_ADMINISTRATIVELY_PROHIBITED

    def check_channel_exec_request(self, channel, command):
        threading.Thread(target=self.respond, args=(channel, command), daemon=True).start()
        return True

    def respond(self, channel, command):
        try:
            self.send_response(channel, command)
        except (EOFError, OSError):
            pass
        finally:
            channel.close()

    def send_response(self, channel, command):
        args = shlex.split(command.decode("utf-8"))
        assert args[:3] == ["/usr/bin/timeout", "-k", "2s"]
        assert args[3] in ("25s", "120s")
        args = args[4:]
        if args and args[0] == "/usr/bin/sudo":
            args = args[1:]
            if args[0] == "-S":
                assert args[1:3] == ["-p", ""]
                channel.settimeout(3)
                password = channel.makefile("rb").readline()
                if password != b"fixture-sudo\n":
                    channel.sendall_stderr(b"sudo: incorrect password")
                    channel.send_exit_status(1)
                    return
                args = args[3:]
            else:
                assert args[0] == "-n"
                args = args[1:]
            if args[0] == "-k":
                args = args[1:]
            assert args[0] == "-u" and args[1] in ("root", "zimbra") and args[2] == "--"
            args = args[3:]
        status, stdout, stderr = 0, "", ""
        if args == ["hostname", "-f"]:
            stdout = "fixture\n"
        elif args == ["uname", "-sr"]:
            stdout = "Linux fixture\n"
        elif args == ["/opt/zimbra/bin/zmmailbox", "help"]:
            stdout = "fixture commands\n"
        elif args == ["/usr/bin/id", "-u"]:
            stdout = "0\n"
        elif args == ["/opt/zimbra/bin/zmprov", "-l", "gad"]:
            stdout = "example.invalid\n"
        elif args[:1] == ["/usr/bin/find"]:
            assert args[1] in ("/var/log", "/opt/zimbra/log")
            assert args[2:] == ["-maxdepth", "1", "-type", "f", "-printf", "%f\\t%T@\\t%s\\n"]
            stdout = ("maillog\t1767225600.0\t75\n" if args[1] == "/var/log" else
                      "mailbox.log\t1767225600.0\t75\n")
        elif args[:1] == ["/usr/bin/dd"]:
            assert args[1] in ("if=/var/log/maillog", "if=/opt/zimbra/log/mailbox.log")
            assert args[2:4] == ["iflag=nofollow,skip_bytes,count_bytes", "bs=65536"]
            assert args[6:] == ["status=none"]
            start, count = [int(arg.split("=")[1]) for arg in args[4:6]]
            data = "Jan  1 00:00:00 fixture postfix/qmgr[1]: FIX1: from=<test@example.invalid>\n"
            stdout = data[start:start + count]
        elif args == ["/opt/zimbra/common/sbin/postqueue", "-p"]:
            stdout = "Mail queue is empty\n"
        elif args[:3] == ["/opt/zimbra/bin/zmprov", "-l", "ga"]:
            case = args[3].split("@")[0]
            if case == "denied":
                status, stderr = 1, "sudo: permission denied"
            elif case == "missing":
                status, stderr = 127, "command not found"
            elif case == "slow":
                time.sleep(2)
            elif case == "drop":
                self.transport.close()
                return
            else:
                status = 1
        elif args[:5] == ["/opt/zimbra/bin/zmmailbox", "-z", "-m", "mail@example.invalid", "search"]:
            assert args[5:9] == ["-t", "message", "-l", "25"]
            if args[9] == "-v":
                assert args[10:] == ["in:anywhere"]
                stdout = '{"hits":[{"id":"41","sender":{"address":"test@example.invalid"},"subject":"Fixture","date":1767225600000}]}'
            else:
                assert args[9:] == ["in:anywhere subject:\"тема ' \\\" ; |\"" ]
                stdout = "num: 1, more: false\n\n1. 41 mess Example Fixture 01/01/26 00:00\n"
        elif args == ["/opt/zimbra/bin/zmsoap", "-z", "-m", "mail@example.invalid",
                       "GetMsgRequest/m", "@id=41", "@read=0", "@max=1"]:
            stdout = '<GetMsgResponse xmlns="urn:zimbraMail"><m id="41" l="2"/></GetMsgResponse>'
        elif args == ["/opt/zimbra/bin/zmmailbox", "-z", "-m", "mail@example.invalid", "getAllFolders"]:
            stdout = " 2 mess 0 1 /Inbox\n"
        elif args == ["/opt/zimbra/bin/zmmailbox", "-z", "-m", "mail@example.invalid",
                       "getRestURL", "/?id=41&fmt=eml"]:
            stdout = "From: test@example.invalid\r\nSubject: Fixture\r\n\r\nTest\r\n"
        else:
            status = 127
        if stdout:
            channel.sendall(stdout.encode())
        if stderr:
            channel.sendall_stderr(stderr.encode())
        channel.send_exit_status(status)


def serve(listener, host_key, client_key):
    def session(connection):
        with paramiko.Transport(connection) as transport:
            transport.add_server_key(host_key)
            transport.set_subsystem_handler("sftp", paramiko.SFTPServer, Logs)
            try:
                transport.start_server(server=Fixture(client_key, transport))
                channels = []
                while transport.is_active():
                    channel = transport.accept(0.2)
                    if channel is not None:
                        channels.append(channel)
                    channels = [ch for ch in channels if not ch.closed]
            except (OSError, EOFError, paramiko.SSHException):
                pass

    while True:
        try:
            connection, _ = listener.accept()
        except OSError:
            return
        threading.Thread(target=session, args=(connection,), daemon=True).start()


def main():
    with tempfile.TemporaryDirectory() as directory, socket.socket() as listener:
        path = pathlib.Path(directory) / "key"
        subprocess.run(["ssh-keygen", "-q", "-t", "ed25519", "-N", "fixture-passphrase",
                        "-f", str(path)], check=True)
        client_key = paramiko.Ed25519Key.from_private_key_file(str(path), password="fixture-passphrase")
        listener.bind(("127.0.0.1", 0))
        listener.listen()
        host_key = paramiko.RSAKey.generate(2048)
        threading.Thread(target=serve, args=(listener, host_key, client_key), daemon=True).start()
        subprocess.run([*sys.argv[1:], "ssh", str(path), str(listener.getsockname()[1])],
                       check=True, timeout=100)


if __name__ == "__main__":
    main()
