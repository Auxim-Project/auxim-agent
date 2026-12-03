"""Exercise reply previews, History submissions and selectable HTTP errors."""
import base64
import fcntl
import http.server
import json
import os
import pty
import re
import select
import signal
import struct
import tempfile
import termios
import threading
import time
from pathlib import Path

from approval_grid import frame
from context_cli import CLI

KEY = "fixture-configured-key"
ECHOED_KEY = "fixture-echoed-key"
ERROR_END = "末尾🙂 final-error-line"
ERROR_BODY = (f"Payment required\nAuthorization: Bearer {ECHOED_KEY}\nEcho {KEY}\n"
              + "provider 中文🙂 detail-" * 40 + "\n" + ERROR_END)
TURN_REPLY = "saved-history-answer\n---\n```text\nselectable-code\n```"
LONG_REPLY = "\n".join(f"preview detail {index:02} 中文" for index in range(40))


def run(root, context, width, inline):
    home, workspace = root / "home", root / "workspace"
    for path in (home, workspace):
        path.mkdir(parents=True)
    allow_tool, end_cancelled = threading.Event(), threading.Event()
    errors = []

    class Model(http.server.BaseHTTPRequestHandler):
        def log_message(self, *_):
            pass

        def do_POST(self):
            request = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
            messages = request["messages"]
            prompt = next(message["content"] for message in reversed(messages) if message["role"] == "user")
            try:
                if prompt == "error-turn":
                    self.send_response(402)
                    self.send_header("Content-Type", "text/plain; charset=utf-8")
                    self.end_headers()
                    self.wfile.write(ERROR_BODY.encode())
                    return
                self.send_response(200)
                self.send_header("Content-Type", "text/event-stream")
                self.end_headers()

                def delta(value):
                    self.wfile.write(("data: " + json.dumps({"choices": [{"delta": value}]}) + "\n\n").encode())
                    self.wfile.flush()

                if prompt == "seed-turn":
                    delta({"content": "seed-answer\n**seed-second**"})
                elif prompt == "preview-turn":
                    delta({"content": LONG_REPLY})
                elif prompt == "history-turn" and messages[-1]["role"] == "user":
                    delta({"content": "history-live"})
                    assert allow_tool.wait(12)
                    delta({"tool_calls": [{"index": 0, "id": "write-history", "function": {
                        "name": "file_write" if context else "file.write",
                        "arguments": json.dumps({"path": "/workspace/approved.txt", "content": "approved"}),
                    }}]})
                elif prompt == "history-turn":
                    assert messages[-1]["tool_call_id"] == "write-history"
                    assert (workspace / "approved.txt").read_text() == "approved"
                    delta({"content": TURN_REPLY})
                elif prompt == "cancel-turn":
                    delta({"content": "partial-cancel"})
                    assert end_cancelled.wait(12)
                else:
                    raise AssertionError(f"Unexpected prompt: {prompt}")
                self.wfile.write(b"data: [DONE]\n\n")
                self.wfile.flush()
            except OSError:
                if prompt != "cancel-turn":
                    raise
            except Exception as error:
                errors.append(error)
                raise

    env = {name: value for name, value in os.environ.items() if not name.startswith("AUXIM_")}
    env.update(AUXIM_HOME=str(home), AUXIM_WORKSPACE=str(workspace), AUXIM_API_KEY=KEY,
               AUXIM_CLIPBOARD="osc52", TERM="xterm-256color", NO_COLOR="1")
    if inline:
        env["AUXIM_NO_ALT_SCREEN"] = "1"

    data = bytearray()
    with http.server.ThreadingHTTPServer(("127.0.0.1", 0), Model) as server:
        (home / "config.json").write_text(json.dumps({"model": {
            "provider": "openai-compatible", "name": "fixture", "baseUrl": f"http://127.0.0.1:{server.server_port}/v1",
        }}))
        child, fd = pty.fork()
        if child == 0:
            fcntl.ioctl(0, termios.TIOCSWINSZ, struct.pack("HHHH", 24, width, 0, 0))
            os.chdir(workspace)
            os.execvpe("dotnet", ["dotnet", str(CLI), *(["--context"] if context else [])], env)
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()

        def send(text):
            os.write(fd, text.encode())

        def read():
            if select.select([fd], [], [], .03)[0]:
                try:
                    chunk = os.read(fd, 65536)
                except OSError:
                    return
                data.extend(chunk)
                if b"\x1b[6n" in chunk:
                    send("\x1b[23;1R")

        def wait_for(predicate):
            deadline = time.monotonic() + 12
            while not predicate():
                assert not errors, errors
                assert time.monotonic() < deadline, data[-3500:].decode(errors="replace")
                read()

        def output(value, start=0):
            wait_for(lambda: value.encode() in data[start:])

        def grid():
            return frame(data, width, 24)[0]

        def history():
            assert "AUXIM / History" in grid()[0]

        def saved():
            try:
                session = (home / "current_session").read_text().strip()
                return json.loads((home / "sessions" / (session + ".json")).read_text())["messages"]
            except FileNotFoundError:
                return []

        try:
            output("auxim > " if inline else "Ask a question")
            output("\x1b[?2004h")
            if not inline:
                welcome = "\n".join(grid())
                assert all(example in welcome for example in ("Explain recursion.", "Draft a reply.", "Summarize pasted notes."))
                assert "Local echo" not in welcome and "/model set" not in welcome
            start = len(data)
            send("seed-turn\r")
            output("seed-answer")
            wait_for(lambda: len(saved()) == 2)
            if not inline:
                output("done in", start)
                rows = grid()
                assert "Ready" in rows[0]
                heading = next(i for i, line in enumerate(rows) if "Response" in line)
                assert "Activity · Completed" in "\n".join(rows[:heading])
                assert not any("Describe a task" in line or "Explain recursion" in line for line in rows)
                assert rows[heading:heading + 3] == ["Response", "  seed-answer", "  seed-second"]
            start = len(data)
            send("/history\r")
            output("Conversation History", start)
            output("\x1b[?2004h", start)

            start = len(data)
            send("history-turn\r")
            output("history-live", start)
            if not inline:
                history()
                assert any("history-live" in row for row in grid())
            allow_tool.set()
            output("SAFETY REVIEW", start)
            if not inline:
                history()
            send("1\r")
            output("saved-history-answer", start)
            wait_for(lambda: len(saved()) == 4)
            assert saved()[-1]["content"] == TURN_REPLY
            if not inline:
                wait_for(lambda: "Ready" in grid()[0] and any("selectable-code" in row for row in grid()))
                history()
                rows = grid()
                answer = next(i for i, line in enumerate(rows) if "saved-history-answer" in line)
                assert rows[answer + 1] == "  " + "-" * (width - 3)
                assert "[code]" in rows[answer + 2] and "selectable-code" in rows[answer + 3]
            else:
                output("\r\n  " + "-" * (width - 3) + "\r\n  [code]", start)
            assert b"AUXIM / Main" not in data[start:]

            start = len(data)
            send("cancel-turn\r")
            output("partial-cancel", start)
            os.kill(child, signal.SIGINT)
            output("Cancelled current turn" if inline else "Cancelled output", start)
            end_cancelled.set()
            if not inline:
                history()
            assert len(saved()) == 4

            start = len(data)
            send("error-turn\r")
            output("402", start)
            if inline:
                output(ERROR_END, start)
            else:
                history()
                wait_for(lambda: any("HTTP 402" in row for row in grid()))
                assert not any("final-error-line" in row for row in grid())
                for _ in range(4):
                    send("\x1b[6~")
                wait_for(lambda: any("final-error-line" in row for row in grid()))
                row, line = next((i, line) for i, line in enumerate(grid(), 1) if "final-error-line" in line)
                column = len(line) - len(line.lstrip()) + 1
                end = len(line) + 1
                send(f"\x1b[<0;{column};{row}M\x1b[<32;{end};{row}M\x1b[<0;{end};{row}m")
                wait_for(lambda: any("Copy" in line for line in grid()))
                copy_row, copy_column = next((i, line.index("Copy") + 1)
                                             for i, line in enumerate(grid(), 1) if "Copy" in line)
                send(f"\x1b[<0;{copy_column};{copy_row}M\x1b[<0;{copy_column};{copy_row}m")
                copied = re.compile(rb"\x1b\]52;c;([^\x07]+)\x07")
                wait_for(lambda: copied.search(data[start:]))
                match = copied.search(data[start:])
                assert base64.b64decode(match[1]).decode() == ERROR_END
                send("\x1b")  # Clear the selection before navigating.
                wait_for(lambda: not any("Copy" in line for line in grid()))
            assert len(saved()) == 4
            assert KEY.encode() not in data[start:] and ECHOED_KEY.encode() not in data[start:]
            log = (home / "logs" / "agent.log").read_text()
            assert KEY not in log and ECHOED_KEY not in log
            start = len(data)
            send("\x1b")
            output("AUXIM / Main", start)
            if not inline:
                start = len(data)
                send("preview-turn\r")
                wait_for(lambda: len(saved()) == 6)
                output("done in", start)
                rows = grid()
                assert "Ready" in rows[0]
                heading = next(i for i, line in enumerate(rows) if "Response" in line)
                assert rows[heading] == "Response  … /history"
                assert "Activity · Completed" in "\n".join(rows[:heading])
                assert "preview detail 00" in rows[heading + 1] and "preview detail 01" in rows[heading + 2]
                assert not any("preview detail 39" in line for line in rows)
                assert saved()[-1]["content"] == LONG_REPLY
            send("/exit\r")
            exit_code = None

            def exited():
                nonlocal exit_code
                ended, status = os.waitpid(child, os.WNOHANG)
                if ended:
                    exit_code = os.waitstatus_to_exitcode(status)
                return ended != 0

            wait_for(exited)
            read()
            assert exit_code == 0
            assert (b"\x1b[?1049l" in data) == (not inline)
            print(f"PASS {'Context' if context else 'Legacy'} History {'inline' if inline else 'alternate'} {width}", flush=True)
        finally:
            allow_tool.set()
            end_cancelled.set()
            try:
                if os.waitpid(child, os.WNOHANG)[0] == 0:
                    os.kill(child, signal.SIGKILL)
                    os.waitpid(child, 0)
            except ChildProcessError:
                pass
            os.close(fd)
            server.shutdown()
            thread.join()


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(prefix="auxim-history-turns-") as directory:
        for context in (False, True):
            for width, inline in ((80, False), (32, True)):
                run(Path(directory) / f"{context}-{width}-{inline}", context, width, inline)
